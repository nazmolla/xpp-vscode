import * as vscode from 'vscode';
import { BridgeResult } from '../bridgeContract';
import { addCreatedToProject, elementOf, pickElement, targetModel, TreeArg } from '../d365Tools';
import { ElementDesigner } from '../elementDesigner';
import { XppServerClient } from '../serverClient';
import { askFreeName } from './newElement';
import { NamePattern } from './xpp';

interface FormPattern { name: string; version: string; friendlyName: string; structure: string }
interface PatternSlot { control: string; type: string; part: string; accepts: ('fields' | 'fieldGroups')[]; bound: string[] }
export interface PatternBinding { control: string; fields?: string[]; fieldGroups?: string[] }
interface TableFields { fields: { name: string; type: string; label?: string }[]; fieldGroups: string[]; fieldGroupFields?: Record<string, string[]> }

// The patterns most forms use, offered first.
const CommonPatterns = ['SimpleList', 'SimpleListDetails', 'DetailsMaster', 'DetailsTransaction', 'ListPage', 'TableOfContents', 'Dialog', 'Workspace'];

let output: vscode.OutputChannel | undefined;

async function pickPattern(server: XppServerClient, title: string, current?: string): Promise<FormPattern | undefined> {
    const list = await server.bridge('list_form_patterns', {});
    if (!list.success) {
        throw new Error(list.message ?? 'The form patterns could not be read.');
    }
    const patterns = (list.patterns ?? []) as FormPattern[];
    const rank = (p: FormPattern) => p.name === current ? -1 : (i => i < 0 ? 100 : i)(CommonPatterns.findIndex(c => p.name.startsWith(c)));
    const sorted = [...patterns].sort((a, b) => rank(a) - rank(b) || a.friendlyName.localeCompare(b.friendlyName));
    const item = (p: FormPattern) => ({
        label: p.friendlyName, description: `${p.name} ${p.version}${p.name === current ? ' · the form\'s pattern: add what it is missing' : ''}`,
        detail: p.structure, pattern: p,
    });
    const common = sorted.filter(p => rank(p) < 100);
    const picked = await vscode.window.showQuickPick([
        ...common.map(item),
        { label: 'All patterns', kind: vscode.QuickPickItemKind.Separator },
        ...sorted.filter(p => rank(p) >= 100).map(item),
    ], { title, placeHolder: 'Form pattern: the controls it requires are created for you', matchOnDescription: true, matchOnDetail: true, ignoreFocusOut: true });
    return (picked as { pattern?: FormPattern } | undefined)?.pattern;
}

/** Asks, slot by slot, which fields or field groups of the data source go where. Esc leaves a slot empty. */
async function mapSlots(server: XppServerClient, formName: string, slots: PatternSlot[], table: string | undefined): Promise<PatternBinding[] | undefined> {
    if (!table || slots.length === 0) {
        return [];
    }
    const read = await server.bridge('get_table_fields', { tableName: table });
    if (!read.success) {
        throw new Error(read.message ?? `Table ${table} not found.`);
    }
    const info = read as unknown as TableFields;
    const overview = info.fieldGroups.find(g => /^(Overview|AutoReport)$/i.test(g));
    const overviewFields = overview ? info.fieldGroupFields?.[overview] ?? [] : [];
    const bindings: PatternBinding[] = [];
    let first = true;
    for (const slot of slots.filter(s => s.bound.length === 0)) {
        const isGrid = slot.type === 'Grid';
        const isFilter = /filter/i.test(slot.part) || /filter/i.test(slot.control);
        type Item = vscode.QuickPickItem & { group?: string; field?: string };
        const items: Item[] = [];
        if (slot.accepts.includes('fieldGroups')) {
            items.push({ label: 'Field groups', kind: vscode.QuickPickItemKind.Separator },
                ...info.fieldGroups.map(g => ({ label: `$(symbol-structure) ${g}`, description: 'field group', group: g, picked: !isFilter && first && g === overview })));
        }
        if (slot.accepts.includes('fields')) {
            items.push({ label: 'Fields', kind: vscode.QuickPickItemKind.Separator },
                ...info.fields.map(f => ({ label: f.name, description: [f.type, f.label].filter(Boolean).join(' · '), field: f.name,
                    picked: isGrid && overviewFields.includes(f.name) })));
        }
        const picked = await vscode.window.showQuickPick(items, {
            title: `${formName}: ${slot.part || slot.control} (${slot.control})`,
            placeHolder: `What goes into this ${slot.type.toLowerCase()}? Esc leaves it empty.`,
            canPickMany: true, matchOnDescription: true, ignoreFocusOut: true,
        });
        if (picked?.length) {
            const fields = picked.filter(p => p.field).map(p => p.field!);
            const fieldGroups = picked.filter(p => p.group).map(p => p.group!);
            bindings.push({ control: slot.control, ...(fields.length ? { fields } : {}), ...(fieldGroups.length ? { fieldGroups } : {}) });
            if (!isGrid && !isFilter) {
                first = false;
            }
        }
    }
    return bindings;
}

async function askTable(server: XppServerClient, title: string): Promise<string | null | undefined> {
    const value = await vscode.window.showInputBox({
        title, prompt: 'The table the form shows (its data source). Leave empty for a form without one, such as a dialog.',
        placeHolder: 'ABCVehicleGroup', ignoreFocusOut: true,
        validateInput: v => !v.trim() || NamePattern.test(v.trim()) ? undefined : 'A table name.',
    });
    if (value === undefined) {
        return undefined;
    }
    const table = value.trim();
    if (!table) {
        return null;
    }
    const read = await server.bridge('get_table_fields', { tableName: table });
    if (!read.success) {
        throw new Error(read.message ?? `Table ${table} not found.`);
    }
    return read.table ?? table;
}

function report(result: BridgeResult): void {
    output ??= vscode.window.createOutputChannel('X++ Form Patterns');
    output.appendLine(`${new Date().toLocaleTimeString()} ${result.message}`);
    for (const change of result.changes ?? []) {
        output.appendLine(`  ${change}`);
    }
    for (const finding of result.remaining ?? []) {
        output.appendLine(`  ! ${finding}`);
    }
    output.appendLine('');
}

async function apply(server: XppServerClient, body: Record<string, unknown>): Promise<BridgeResult> {
    const result = await vscode.window.withProgress({ location: vscode.ProgressLocation.Notification, title: `Applying the pattern to ${body.objectName}…` },
        () => server.bridge('apply_form_pattern', { objectType: 'AxForm', ...body }));
    if (!result.success) {
        throw new Error(result.message ?? 'The pattern could not be applied.');
    }
    report(result);
    return result;
}

async function done(result: BridgeResult, formName: string, created: boolean): Promise<void> {
    const remaining = (result.remaining ?? []) as string[];
    const added = ((result.changes ?? []) as string[]).filter(c => c.startsWith('+ ')).length;
    const text = `${created ? 'Created' : 'Updated'} ${formName} with ${result.pattern} ${result.version}: ${added} control(s) added. `
        + (remaining.length ? `The pattern check still reports ${remaining.length} finding(s); see the X++ Form Patterns output.` : 'The pattern check passes.');
    const choice = await (remaining.length ? vscode.window.showWarningMessage : vscode.window.showInformationMessage)(text, 'Open Designer', 'Show Changes');
    if (choice === 'Open Designer') {
        await vscode.commands.executeCommand('xpp.openDesigner', 'AxForm', formName);
    } else if (choice === 'Show Changes') {
        output?.show(true);
    }
}

/** F&O Studio: New Form from Pattern: a form with every control its pattern requires, and the table's fields mapped into it. */
export async function newFormFromPattern(server: XppServerClient): Promise<void> {
    const model = await targetModel('New form from pattern');
    const name = model && await askFreeName(server, 'AxForm', model);
    const pattern = name && await pickPattern(server, `New form ${name}: pattern`);
    if (!model || !name || !pattern) {
        return;
    }
    const table = await askTable(server, `New form ${name}: data source`);
    if (table === undefined) {
        return;
    }
    const preview = await server.bridge('apply_form_pattern', { objectType: 'AxForm', objectName: name, pattern: pattern.name, dataSource: table ?? undefined, checkOnly: true });
    if (!preview.success) {
        throw new Error(preview.message ?? 'The pattern could not be applied.');
    }
    const bindings = await mapSlots(server, name, preview.slots ?? [], table ?? undefined);
    if (!bindings) {
        return;
    }
    const created = await server.bridge('create_object', { objectType: 'AxForm', objectName: name, modelName: model });
    if (!created.success) {
        throw new Error(created.message ?? `Form ${name} could not be created.`);
    }
    try {
        const result = await apply(server, { objectName: name, pattern: pattern.name, dataSource: table ?? undefined, bindings });
        await addCreatedToProject(server, 'AxForm', name);
        await done(result, name, true);
    } catch (err) {
        await server.bridge('delete_object', { objectType: 'AxForm', objectName: name }).catch(() => undefined);
        throw err;
    }
}

/** F&O Studio: Apply Form Pattern: adds what a pattern requires to an existing form of your model, then maps fields into it. */
export async function applyFormPattern(server: XppServerClient, arg?: TreeArg): Promise<void> {
    const fromTree = elementOf(arg);
    const element = fromTree?.objectType === 'AxForm' ? fromTree
        : ElementDesigner.activeElement?.objectType === 'AxForm' && !arg ? ElementDesigner.activeElement
        : await pickElement(server, 'Apply form pattern: form', ['AxForm']);
    if (!element) {
        return;
    }
    const formName = element.objectName;
    const own = await server.bridge('apply_form_pattern', { objectType: 'AxForm', objectName: formName, checkOnly: true });
    const pattern = await pickPattern(server, `Apply form pattern to ${formName}`, own.success ? own.pattern : undefined);
    if (!pattern) {
        return;
    }
    const preview = pattern.name === own.pattern && own.success ? own
        : await server.bridge('apply_form_pattern', { objectType: 'AxForm', objectName: formName, pattern: pattern.name, checkOnly: true });
    if (!preview.success) {
        throw new Error(preview.message ?? 'The pattern could not be applied.');
    }
    report(preview);
    const changes = (preview.changes ?? []) as string[];
    const added = changes.filter(c => c.startsWith('+ ')).length;
    const emptySlots = ((preview.slots ?? []) as PatternSlot[]).filter(s => s.bound.length === 0);
    const tableName: string | undefined = preview.dataSourceTable ?? undefined;
    if (changes.length === 0 && emptySlots.length === 0) {
        vscode.window.showInformationMessage(`${formName} already has everything ${pattern.friendlyName} requires.`
            + ((preview.remaining ?? []).length ? ' The pattern check reports other findings; see the X++ Form Patterns output.' : ''));
        return;
    }
    const actions = ['Apply', ...(emptySlots.length && tableName ? ['Apply and Map Fields'] : []), 'Show Changes'];
    let choice = await vscode.window.showInformationMessage(
        `Apply ${pattern.friendlyName} to ${formName}? ${added} control(s) to add, ${changes.length - added} other change(s); existing controls are kept.`,
        { modal: true }, ...actions);
    if (choice === 'Show Changes') {
        output?.show(true);
        choice = await vscode.window.showInformationMessage(`Apply ${pattern.friendlyName} to ${formName}?`, { modal: true }, ...actions.filter(a => a !== 'Show Changes'));
    }
    if (!choice || choice === 'Show Changes') {
        return;
    }
    const bindings = choice === 'Apply and Map Fields' ? await mapSlots(server, formName, emptySlots, tableName) : [];
    const result = await apply(server, { objectName: formName, pattern: pattern.name, bindings });
    ElementDesigner.refreshElement('AxForm', formName);
    await done(result, formName, false);
}
