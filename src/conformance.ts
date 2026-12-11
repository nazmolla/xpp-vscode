import * as vscode from 'vscode';
import { readProject } from './project';
import { Finding, ResultsView, ResultSection, worst } from './results';
import { XppServerClient } from './serverClient';

interface ConformanceFinding {
    objectType: string;
    objectName: string;
    rule: string;
    severity: 'error' | 'warning';
    path: string;
    message: string;
    standard?: string;
    fix?: string;
    safeFix: boolean;
}

export interface ConformanceReport {
    model: string;
    errors: number;
    warnings: number;
    safeFixes: number;
    objects: number;
    findings: ConformanceFinding[];
    total: number;
}

const MaxFindings = 500;

/** Runs the server's model conformance check on a model (no platform validators: the build runs those). */
export async function checkConformance(server: XppServerClient, model: string): Promise<ConformanceReport> {
    const result = await server.bridge('check_conformance', { modelName: model, maxFindings: MaxFindings });
    if (!result.success) {
        throw new Error(result.message ?? 'The conformance check failed.');
    }
    return {
        model, errors: result.summary.errors, warnings: result.summary.warnings, safeFixes: result.summary.safeFixes,
        objects: result.objectsChecked, findings: result.findings ?? [], total: result.total,
    };
}

/**
 * F&O Studio: Check Model Conformance: the active project's model against how Microsoft builds the same element types
 * (including defects older F&O Studio versions saved), in the Results view, with Fix Safe Issues after confirmation.
 */
export async function checkModelConformance(server: XppServerClient, results: ResultsView): Promise<void> {
    const project = await readProject();
    if (!project?.model) {
        throw new Error('Open a D365FO project first.');
    }
    const model = project.model;
    const report = await vscode.window.withProgress({ location: { viewId: 'xpp.results' }, title: `Checking ${model} against the standard…` },
        () => checkConformance(server, model));

    const byRule = new Map<string, ConformanceFinding[]>();
    for (const f of report.findings) {
        byRule.set(f.rule, [...byRule.get(f.rule) ?? [], f]);
    }
    const sections: ResultSection[] = [...byRule.entries()].map(([rule, list]) => {
        const findings: Finding[] = list.map(f => ({
            label: `${f.objectName}: ${f.message}`,
            description: f.safeFix ? 'safe fix' : 'manual',
            tooltip: [`${f.objectType} ${f.objectName} (${f.path})`, f.message, f.standard ? `Standard: ${f.standard}` : '', `Fix: ${f.fix ?? ''}`].filter(Boolean).join('\n'),
            severity: f.severity,
            command: { command: 'xpp.results.goToElement', title: 'Open', arguments: [f.objectName] },
        }));
        return { title: rule, severity: worst(findings), description: `${list.length}`, findings };
    });
    if (!sections.length) {
        sections.push({ title: 'No findings', severity: 'pass', description: `${report.objects} element(s) match the standard`, findings: [] });
    }
    const summary = `${report.objects} element(s): ${report.errors} error(s), ${report.warnings} warning(s), ${report.safeFixes} safe fix(es)`;
    const markdown = [
        `# Model conformance: ${model}`, '', summary, '',
        ...report.findings.map(f => `- **${f.severity}** ${f.rule} ${f.objectType} ${f.objectName} (${f.path}): ${f.message}\n  - Standard: ${f.standard ?? '-'}\n  - Fix: ${f.fix ?? '-'}`),
        ...report.total > report.findings.length ? ['', `(${report.total - report.findings.length} more not shown)`] : [],
    ].join('\n');
    await results.show({ title: `Model Conformance: ${model}`, time: new Date(), summary, sections, markdown, rerun: { command: 'xpp.checkConformance' } });

    if (report.safeFixes > 0) {
        const choice = await vscode.window.showInformationMessage(
            `${report.safeFixes} finding(s) in ${model} have a safe fix (standard grants, licenses, *Permissions, workflow outcomes, reference identities).`,
            'Fix Safe Issues…');
        if (choice) {
            await fixSafeIssues(server, results, model, report.safeFixes);
        }
    }
}

async function fixSafeIssues(server: XppServerClient, results: ResultsView, model: string, count: number): Promise<void> {
    const confirm = await vscode.window.showWarningMessage(
        `Apply ${count} safe fix(es) to the elements of ${model}? The elements are saved through the metadata API; findings that change data meaning are left for you.`,
        { modal: true }, 'Fix');
    if (confirm !== 'Fix') {
        return;
    }
    const result = await vscode.window.withProgress({ location: vscode.ProgressLocation.Notification, title: `Fixing ${model}…` },
        () => server.bridge('fix_conformance', { modelName: model, select: 'safe' }));
    if (!result.success) {
        throw new Error(result.message ?? 'The fixes could not be applied.');
    }
    const skipped: { objectName: string; reason: string }[] = result.skipped ?? [];
    void vscode.window.showInformationMessage(result.message + (skipped.length ? ` First skipped: ${skipped[0].objectName}: ${skipped[0].reason}` : ''));
    await checkModelConformance(server, results);
}
