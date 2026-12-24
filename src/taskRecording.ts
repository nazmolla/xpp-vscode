import * as vscode from 'vscode';
import { listModels } from './aot';
import { objectUri } from './codeView';
import { ensurePackageReference } from './ownershipUi';
import { readProject } from './project';
import { XppServerClient } from './serverClient';

const ClassNamePattern = /^[A-Za-z][A-Za-z0-9_]{0,80}$/;

/** Visual Studio's Dynamics 365 > Import Task Recording: a SysTest class generated from a Task Recorder recording. */
export async function importTaskRecording(server: XppServerClient, refreshTrees: () => void): Promise<void> {
    const title = 'Import Task Recording';
    const files = await vscode.window.showOpenDialog({
        title, canSelectMany: false, openLabel: 'Import',
        filters: { 'Task recording (developer recording .xml, RSAT package .axtr)': ['xml', 'axtr'] },
    });
    if (!files?.[0]) {
        return;
    }
    const recordingPath = files[0].fsPath;

    const projectModel = (await readProject().catch(() => undefined))?.model;
    const models = (await listModels()).filter(m => m.isCustom)
        .sort((a, b) => Number(b.name === projectModel) - Number(a.name === projectModel) || a.name.localeCompare(b.name));
    if (models.length === 0) {
        throw new Error('There is no custom model to create the test in. Create a model first (F&O Studio: Create Model).');
    }
    const model = await vscode.window.showQuickPick(
        models.map(m => ({ label: m.name, description: m.name === projectModel ? 'active project' : m.displayName })),
        { title: `${title}: model for the test class`, ignoreFocusOut: true });
    if (!model) {
        return;
    }
    const company = await vscode.window.showInputBox({
        title: `${title}: company`, prompt: 'Company the test runs in (SysTestCaseDataDependency)', value: 'USMF', ignoreFocusOut: true,
        validateInput: v => /^[A-Za-z0-9_]{1,8}$/.test(v.trim()) ? undefined : 'A company ID, e.g. USMF.',
    });
    if (company === undefined) {
        return;
    }

    const request = { recordingPath, modelName: model.label, company: company.trim() };
    let className: string | undefined;
    let onConflict = 'cancel';
    // Like Visual Studio's import conflict dialog: merge (only into a class generated from a recording), rename, or cancel.
    for (;;) {
        const inspected = await server.bridge('inspect_task_recording', { ...request, className });
        if (!inspected.success) {
            throw new Error(inspected.message);
        }
        className = String(inspected.className);
        if (!inspected.exists && !inspected.nameTakenBy) {
            break;
        }
        const choices = inspected.exists && inspected.allowMerge ? ['Merge', 'Rename'] : ['Rename'];
        const choice = await vscode.window.showWarningMessage(inspected.message ?? `${className} already exists.`, {
            modal: true,
            detail: inspected.exists && inspected.allowMerge
                ? 'Merge replaces the generated methods and keeps the methods added by hand. Rename creates a new class.'
                : 'Pick another name for the test class.',
        }, ...choices);
        if (!choice) {
            return;
        }
        if (choice === 'Merge') {
            onConflict = 'merge';
            break;
        }
        const name = await vscode.window.showInputBox({
            title: `${title}: class name`, value: inspected.suggestedName || `${className}2`, ignoreFocusOut: true,
            validateInput: v => ClassNamePattern.test(v.trim()) ? undefined : 'A letter, then letters, digits or underscores.',
        });
        if (!name) {
            return;
        }
        className = name.trim();
    }

    const result = await vscode.window.withProgress({ location: vscode.ProgressLocation.Notification, title: `Generating ${className}…` }, () =>
        server.bridge('import_task_recording', { ...request, objectType: 'AxClass', objectName: className, className, onConflict }));
    if (!result.success) {
        throw new Error(result.message);
    }
    refreshTrees();
    const created = (result.classes as any[] ?? []).map(c => String(c.name));
    if (created[0]) {
        await vscode.commands.executeCommand('vscode.open', objectUri('AxClass', created[0]));
    }

    const missing: string[] = result.missingReferences ?? [];
    const targetModel = String(result.modelName ?? model.label);
    if (missing.length > 0) {
        const add = await vscode.window.showWarningMessage(
            `${created.join(', ')} uses ${missing.join(', ')}, which model ${targetModel} doesn't reference yet: it doesn't compile until it does.`,
            'Add References');
        if (add) {
            for (const reference of missing) {
                await ensurePackageReference(server, targetModel, reference);
            }
            refreshTrees();
            vscode.window.showInformationMessage(`Model ${targetModel} now references ${missing.join(', ')}.`);
        }
        return;
    }
    const next = await vscode.window.showInformationMessage(
        `${result.merged ? 'Merged' : 'Created'} ${created.join(', ')} in ${targetModel}. Build, deploy, then run it from the Test Explorer.`, 'Build Project');
    if (next) {
        await vscode.commands.executeCommand('xpp.buildProject');
    }
}
