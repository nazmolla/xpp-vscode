import * as vscode from 'vscode';
import { MaxReconcileChecks, ReconcileCheck, reconcileMeasures } from '../core';
import { withAbortSignal } from '../coreHost';
import { DatabaseAccess } from './connection';
import { DataService } from './dataService';

interface ReconcileToolInput {
    checks: ReconcileCheck[];
}

const NoAccess = 'NO DATABASE ACCESS: the environment\'s database needs temporary credentials. Call xpp_request_database_credentials (reason, role Reader) first, then run this again.';

/**
 * xpp_reconcile_data: compares BI / Power BI / Fabric measure values against authoritative read-only AxDB queries
 * (SELECT only, rolled back, confirmed by the user; credentials stay in the extension).
 */
export function registerReconcileTool(context: vscode.ExtensionContext, access: DatabaseAccess, data: DataService): void {
    context.subscriptions.push(vscode.lm.registerTool<ReconcileToolInput>('xpp_reconcile_data', {
        prepareInvocation: options => {
            const checks = options.input.checks ?? [];
            // Every query is shown before it runs; more than the maximum are refused without running any.
            const list = checks.slice(0, MaxReconcileChecks).map(c => `- **${c.name}** (target: ${c.expectedValue}):\n\n  \`\`\`sql\n  ${c.fnoSql.replace(/\s+/g, ' ')}\n  \`\`\``).join('\n');
            return {
                invocationMessage: `Reconciling ${checks.length} measure(s) against F&O AxDB`,
                confirmationMessages: {
                    title: `Run ${checks.length} read-only reconciliation query(ies) on AxDB`,
                    message: new vscode.MarkdownString(checks.length > MaxReconcileChecks
                        ? `${checks.length} checks is more than ${MaxReconcileChecks}: nothing will run.`
                        : `Every query runs read-only (SELECT only, rolled back).\n\n${list}`),
                },
            };
        },
        invoke: async (options, token) => {
            const suite = await withAbortSignal(token, signal =>
                reconcileMeasures(data.client, () => access.current(), options.input.checks ?? [], { noAccessMessage: NoAccess, signal }));
            return new vscode.LanguageModelToolResult([new vscode.LanguageModelTextPart(suite.markdown)]);
        },
    }));
}

/** Runs a `.fno-reconcile.json` reconciliation suite from the workspace and opens the Markdown report. */
export async function runReconciliationSuiteCommand(access: DatabaseAccess, data: DataService): Promise<void> {
    const picked = await vscode.window.showOpenDialog({
        canSelectFiles: true,
        canSelectFolders: false,
        canSelectMany: false,
        filters: { 'Reconciliation Suite': ['json'] },
        openLabel: 'Run Reconciliation Suite',
    });
    if (!picked?.[0]) return;
    const raw = Buffer.from(await vscode.workspace.fs.readFile(picked[0])).toString('utf8');
    const parsed = JSON.parse(raw);
    const checks: ReconcileCheck[] = Array.isArray(parsed) ? parsed : (parsed.checks ?? []);
    if (checks.length === 0) {
        vscode.window.showWarningMessage('No reconciliation checks found in the selected JSON file.');
        return;
    }
    const target = await access.require();
    if (!target) return;

    const suite = await vscode.window.withProgress(
        { location: vscode.ProgressLocation.Notification, title: `Reconciling ${checks.length} measure(s) against ${target.database}…` },
        () => reconcileMeasures(data.client, async () => target, checks, { noAccessMessage: NoAccess }),
    );
    const doc = await vscode.workspace.openTextDocument({ language: 'markdown', content: suite.markdown });
    await vscode.window.showTextDocument(doc, { preview: false });
}
