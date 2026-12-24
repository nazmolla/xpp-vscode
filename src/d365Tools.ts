import { ErdPanel } from './erd';
import { promises as fs } from 'fs';
import * as path from 'path';
import * as vscode from 'vscode';
import { baseElementOf, CodeExtensionFunctions, CodeTypes, elementOpenCommand, ExtensionTypes, intrinsicReference, listModels, ModelLocation, typeLabel, typeName } from './aot';
import { methodUri, objectUri } from './codeView';
import { dependencyDiagram, DiagramNode, DiagramPanel, hierarchyDiagram, MetadataDocuments, MetadataScheme, referencesDiagram } from './diagrams';
import { confirmExtensionOwnership, ensurePackageReference, ownershipWriteFlags } from './ownershipUi';
import { renameElementEverywhere } from './refactor';
import { readActiveEnvironment, selectedEnvironmentUrl } from './environment';
import { findActiveProject, readProject } from './project';
import { XppServerClient } from './serverClient';
import { importTaskRecording } from './taskRecording';
import { compilerLineToDocumentLine } from './xppSource';

/** An Application Explorer element, a project item, or a model node passed by a tree context menu. */
export type TreeArg = {
    objectType?: string;
    entry?: { name: string };
    item?: { objectType: string; objectName: string };
    model?: { name: string };
    /** A field or method of the element (designer nodes): Find References searches that member. */
    memberName?: string;
    /** Designer nodes: the node's name and the X++ naming it. */
    xppName?: string;
    xppIntrinsic?: string;
};

export interface ToolNode {
    label: string;
    icon: string;
    command?: string;
    commandArgs?: unknown[];
    description?: string;
    tooltip?: string;
    children?: ToolNode[];
    /** Children computed when the node is expanded (e.g. the Code Intelligence switches). */
    dynamicChildren?: () => ToolNode[];
    /** Shows a checkbox bound to this state; toggling calls onToggle. */
    checked?: boolean;
    onToggle?: (checked: boolean) => void;
    /** Only for unified developer environments (pac, Dataverse); hidden on cloud-hosted and VHD environments. */
    udeOnly?: boolean;
    /** Groups start collapsed unless this is set. */
    expanded?: boolean;
    /** A placeholder replaced by the contributions with this slot. */
    slot?: string;
}

/** Extra top-level nodes contributed by other parts of the extension, with a change event to refresh them. */
export interface ToolsContribution {
    nodes(): ToolNode[];
    onDidChange: vscode.Event<void>;
    hides?(node: ToolNode): boolean;
    /** Where the nodes go: the placeholder with this slot; before Options when not set. */
    slot?: string;
}

/** The Dynamics 365 menu of Visual Studio, grouped by task. */
const ToolsMenu: ToolNode[] = [
    { label: '', icon: '', slot: 'environment' },
    {
        label: 'Create', icon: 'add', children: [
            { label: 'New Element…', icon: 'add', command: 'xpp.newElement' },
            { label: 'New Batch Job…', icon: 'sparkle', command: 'xpp.newSysOperationJob' },
            { label: 'New Report…', icon: 'sparkle', command: 'xpp.newReport' },
            { label: 'New Approval Workflow…', icon: 'sparkle', command: 'xpp.newWorkflow' },
            { label: 'New Custom Service…', icon: 'sparkle', command: 'xpp.newService' },
            { label: 'New Table with Form…', icon: 'sparkle', command: 'xpp.newTableWithForm' },
            { label: 'New Form from Pattern…', icon: 'sparkle', command: 'xpp.newFormFromPattern' },
            { label: 'New Data Entity…', icon: 'sparkle', command: 'xpp.newDataEntity' },
            { label: 'New Business Event…', icon: 'sparkle', command: 'xpp.newBusinessEvent' },
            { label: 'Add Number Sequence…', icon: 'sparkle', command: 'xpp.addNumberSequence' },
            { label: 'New Feature…', icon: 'sparkle', command: 'xpp.newFeature' },
            { label: 'Create Model…', icon: 'library', command: 'xpp.tools.createModel' },
        ],
    },
    {
        label: 'Build and check', icon: 'tools', expanded: true, children: [
            { label: 'Build Project', icon: 'play', command: 'xpp.buildProject' },
            { label: 'Build Models…', icon: 'tools', command: 'xpp.build' },
            { label: 'Best Practice Checks', icon: 'checklist', command: 'xpp.bestPractice' },
            { label: 'Review My Changes', icon: 'git-pull-request', command: 'xpp.reviewChanges' },
            { label: 'Pre-Deploy Checklist', icon: 'tasklist', command: 'xpp.preDeployChecklist' },
            { label: 'Upgrade Readiness…', icon: 'versions', command: 'xpp.upgradeReadiness' },
            { label: 'Standard Code Drift…', icon: 'diff', command: 'xpp.standardCodeDrift', description: 'wrapped methods' },
            { label: 'Run Tests', icon: 'beaker', command: 'xpp.runTests', udeOnly: true },
            { label: 'Verify in the Running App', icon: 'eye', command: 'xpp.verifyInRunningApp', description: 'Copilot' },
        ],
    },
    {
        label: 'Deploy', icon: 'cloud-upload', children: [
            { label: 'Create Deployment Package…', icon: 'package', command: 'xpp.tools.createPackage' },
            { label: 'Deploy Models to Online Environment…', icon: 'cloud-upload', command: 'xpp.pac.deploy', description: 'pac', udeOnly: true },
            { label: 'Synchronize Database', icon: 'database', command: 'xpp.pac.dbSync', description: 'pac', udeOnly: true },
            { label: 'Synchronize Tables…', icon: 'sync', command: 'xpp.syncTables' },
            { label: 'Initialize Deployment Solution…', icon: 'new-folder', command: 'xpp.pac.init', description: 'pac', udeOnly: true },
            { label: 'Link Work Item…', icon: 'link', command: 'xpp.devops.linkWorkItem', description: 'Azure Boards' },
            { label: 'Open Pipelines', icon: 'rocket', command: 'xpp.devops.openPipelines' },
        ],
    },
    { label: '', icon: '', slot: 'data' },
    {
        label: 'Analyze', icon: 'pulse', children: [
            { label: 'Analyze Performance…', icon: 'dashboard', command: 'xpp.analyzePerformance' },
            { label: 'Analyze Trace…', icon: 'graph-line', command: 'xpp.analyzeTrace' },
            { label: 'Telemetry Queries…', icon: 'graph', command: 'xpp.telemetryQueries' },
            { label: 'Export Data Dictionary…', icon: 'book', command: 'xpp.exportDataDictionary', description: 'BI / Fabric' },
            { label: 'Plan Fabric / Synapse Link…', icon: 'cloud-upload', command: 'xpp.planFabricLink', description: 'tables & views' },
            { label: 'Assess BYOD & Entity Store Migration…', icon: 'checklist', command: 'xpp.assessBiMigration', description: 'to Fabric' },
            { label: 'Generate Semantic Model (TMDL)…', icon: 'symbol-structure', command: 'xpp.generateSemanticModel', description: 'Power BI / Fabric' },
            { label: 'Draft BI Row-Level Security…', icon: 'shield', command: 'xpp.draftBiSecurity', description: 'RLS / XDS' },
            { label: 'Run Reconciliation Suite…', icon: 'beaker', command: 'xpp.database.reconcileSuite', description: 'BI vs AxDB' },
        ],
    },
    {
        label: 'Find', icon: 'search', children: [
            { label: 'Open Element…', icon: 'go-to-file', command: 'xpp.openObject' },
            { label: 'Find References…', icon: 'references', command: 'xpp.findReferences' },
            { label: 'Search Code…', icon: 'search-fuzzy', command: 'xpp.searchCode', description: 'all packages' },
            { label: 'Find Message Source…', icon: 'search', command: 'xpp.findMessageSource', description: 'error text to code' },
            { label: 'Find Similar Standard Implementations…', icon: 'lightbulb', command: 'xpp.findExamples' },
            { label: 'Find Tag References…', icon: 'tag', command: 'xpp.tools.findTagReferences' },
        ],
    },
    {
        label: 'Security', icon: 'shield', children: [
            { label: 'Find Security Gaps…', icon: 'checklist', command: 'xpp.security.findGaps' },
            { label: 'Segregation of Duties…', icon: 'law', command: 'xpp.security.checkSod' },
            { label: 'Security Report…', icon: 'file-text', command: 'xpp.security.report' },
            { label: 'Who Can Access…', icon: 'person', command: 'xpp.security.whoCanAccess' },
            { label: 'Analyze License…', icon: 'credit-card', command: 'xpp.security.analyzeLicense' },
            { label: 'Edit Segregation of Duties Rules', icon: 'edit', command: 'xpp.security.editSodRules' },
        ],
    },
    {
        label: 'Labels', icon: 'symbol-string', children: [
            { label: 'Find Labels…', icon: 'search', command: 'xpp.tools.findLabels' },
            { label: 'Translate Missing Labels…', icon: 'globe', command: 'xpp.translateMissingLabels' },
            { label: 'Find Unused Labels…', icon: 'trash', command: 'xpp.findUnusedLabels' },
            { label: 'Export Labels…', icon: 'export', command: 'xpp.exportLabels' },
            { label: 'Import Labels…', icon: 'cloud-upload', command: 'xpp.importLabels' },
        ],
    },
    {
        label: 'Model and project', icon: 'project', children: [
            { label: 'Open Project…', icon: 'folder-opened', command: 'xpp.selectProject' },
            { label: 'Open Recent Project…', icon: 'history', command: 'xpp.openRecentProject' },
            { label: 'Open Team Repository…', icon: 'repo-clone', command: 'xpp.openTeamRepository' },
            { label: 'Show Changed Elements', icon: 'git-compare', command: 'xpp.showChangedElements' },
            { label: 'Export Project…', icon: 'export', command: 'xpp.tools.exportProject' },
            { label: 'Import Project…', icon: 'cloud-download', command: 'xpp.tools.importProject' },
            { label: 'Import Task Recording…', icon: 'record', command: 'xpp.tools.importTaskRecording', description: 'SysTest class' },
            { label: 'Update Model Parameters…', icon: 'settings', command: 'xpp.tools.updateModel' },
            { label: 'View Model Dependencies…', icon: 'type-hierarchy', command: 'xpp.tools.modelDependencies' },
            { label: 'Refresh Models', icon: 'refresh', command: 'xpp.refreshAot' },
        ],
    },
    {
        label: 'Copilot', icon: 'copilot', children: [
            { label: 'Start Checkpoint', icon: 'history', command: 'xpp.agent.startCheckpoint', tooltip: 'Every element Copilot changes from now on can be reverted' },
            { label: 'Revert Copilot Changes…', icon: 'discard', command: 'xpp.agent.revertCheckpoint' },
            { label: 'Set Copilot Scope…', icon: 'lock', command: 'xpp.agent.setScope', tooltip: 'The elements Copilot may change' },
            { label: 'Create Team Rules for Copilot', icon: 'law', command: 'xpp.createTeamRules' },
            { label: 'Copilot Activity', icon: 'pulse', command: 'xpp.activity.focus' },
        ],
    },
    {
        label: 'Debug', icon: 'debug-alt', children: [
            { label: 'Launch Debugger', icon: 'debug-start', command: 'xpp.debug.start' },
            { label: 'Infolog', icon: 'output', command: 'xpp.infolog.focus' },
        ],
    },
    {
        label: 'View and run', icon: 'eye', children: [
            { label: 'View Hierarchy…', icon: 'type-hierarchy-sub', command: 'xpp.viewHierarchy' },
            { label: 'View References…', icon: 'references', command: 'xpp.viewReferences' },
            { label: 'View Dependencies…', icon: 'type-hierarchy-sub', command: 'xpp.viewDependencies' },
            { label: 'Compare Code…', icon: 'diff', command: 'xpp.compare' },
            { label: 'Compare Metadata…', icon: 'diff-multiple', command: 'xpp.compareMetadata' },
            { label: 'Open in Browser…', icon: 'globe', command: 'xpp.openInBrowser' },
            { label: 'Open Table Browser…', icon: 'table', command: 'xpp.openTableBrowser' },
        ],
    },
    // Contributions without a slot (Code Intelligence) go here, before Options.
    { label: 'Report a Problem…', icon: 'report', command: 'xpp.reportProblem' },
    { label: 'Options…', icon: 'gear', command: 'xpp.tools.options' },
];

export class ToolsTreeProvider implements vscode.TreeDataProvider<ToolNode> {
    private readonly changed = new vscode.EventEmitter<void>();
    readonly onDidChangeTreeData = this.changed.event;

    constructor(private readonly contributions: ToolsContribution[] = []) {
        for (const c of contributions) {
            c.onDidChange(() => this.changed.fire());
        }
    }

    getTreeItem(node: ToolNode): vscode.TreeItem {
        const hasChildren = !!node.children || !!node.dynamicChildren;
        const item = new vscode.TreeItem(node.label, hasChildren
            ? (node.expanded ? vscode.TreeItemCollapsibleState.Expanded : vscode.TreeItemCollapsibleState.Collapsed)
            : vscode.TreeItemCollapsibleState.None);
        item.iconPath = new vscode.ThemeIcon(node.icon);
        item.description = node.description;
        item.tooltip = node.tooltip;
        // Stable ids keep the expanded state when the tree refreshes.
        item.id = node.label + '|' + (node.command ?? '') + '|' + (node.checked === undefined ? '' : 'cb');
        if (node.checked !== undefined) {
            item.checkboxState = node.checked ? vscode.TreeItemCheckboxState.Checked : vscode.TreeItemCheckboxState.Unchecked;
        }
        if (node.command) {
            item.command = { command: node.command, title: node.label, arguments: node.commandArgs };
        }
        return item;
    }

    getChildren(node?: ToolNode): ToolNode[] {
        const nodes = !node
            ? ToolsMenu.flatMap(n => n.slot ? this.contributions.filter(c => c.slot === n.slot).flatMap(c => c.nodes())
                : n === ToolsMenu[ToolsMenu.length - 1] ? [...this.contributions.filter(c => !c.slot).flatMap(c => c.nodes()), n] : [n])
            : node.dynamicChildren ? node.dynamicChildren() : node.children ?? [];
        return nodes.filter(n => !this.contributions.some(c => c.hides?.(n)));
    }
}

/** Registers the Dynamics 365 tools and the Application Explorer context actions. */
export function registerTools(
    context: vscode.ExtensionContext,
    server: XppServerClient,
    refreshTrees: () => void,
    command: (id: string, handler: (...args: any[]) => unknown) => void,
    contributions: ToolsContribution[] = [],
): void {
    const view = vscode.window.createTreeView('xpp.tools', { treeDataProvider: new ToolsTreeProvider(contributions) });
    context.subscriptions.push(view, view.onDidChangeCheckboxState(e => {
        for (const [node, state] of e.items) {
            node.onToggle?.(state === vscode.TreeItemCheckboxState.Checked);
        }
    }));

    command('xpp.tools.options', () => vscode.commands.executeCommand('workbench.action.openSettings', '@ext:MNazmi.xpp-vscode'));
    command('xpp.tools.createModel', () => createModel(server, refreshTrees));
    command('xpp.tools.updateModel', (arg?: TreeArg) => updateModel(server, arg?.model?.name));
    command('xpp.tools.modelDependencies', (arg?: TreeArg) => modelDependencies(arg?.model?.name));
    command('xpp.tools.createPackage', () => createDeploymentPackage());
    command('xpp.tools.findLabels', () => findLabels(server));
    command('xpp.addToProject', (arg?: TreeArg) => addToProject(server, arg));
    command('xpp.deleteObject', (arg?: TreeArg) => deleteObject(server, arg, refreshTrees));
    command('xpp.excludeFromProject', (arg?: TreeArg) => excludeFromProject(server, arg));
    command('xpp.createExtension', (arg?: TreeArg) => createExtension(server, arg, refreshTrees));
    command('xpp.createCodeExtension', (arg?: TreeArg) => createCodeExtension(server, arg, refreshTrees));
    command('xpp.findReferences', (arg?: TreeArg) => findReferences(server, arg));
    command('xpp.duplicateObject', (arg?: TreeArg) => duplicateObject(server, arg, refreshTrees));
    command('xpp.copyName', (arg?: TreeArg) => copyText(arg?.xppName ?? elementOf(arg)?.objectName));
    command('xpp.copyReference', (arg?: TreeArg) => {
        const element = elementOf(arg);
        return copyText(arg?.xppIntrinsic ?? (element ? intrinsicReference(element.objectType, element.objectName) : undefined));
    });
    command('xpp.openInBrowser', (arg?: TreeArg) => openInBrowser(arg, false, server));
    command('xpp.openTableBrowser', (arg?: TreeArg) => openInBrowser(arg ?? { objectType: 'AxTable' }, true, server));
    command('xpp.tools.exportProject', () => exportProject(server));
    command('xpp.tools.importProject', () => importProject(server, refreshTrees));
    command('xpp.tools.importTaskRecording', () => importTaskRecording(server, refreshTrees));
    command('xpp.tools.findTagReferences', () => findTagReferences(server));
    command('xpp.compare', (arg?: TreeArg) => compareElements(server, arg, false));
    command('xpp.compareMetadata', (arg?: TreeArg) => compareElements(server, arg, true));
    command('xpp.viewHierarchy', async (arg?: TreeArg) => {
        const element = elementOf(arg) ?? await pickElement(server, 'View hierarchy', ['AxClass', 'AxTable']);
        if (element) {
            await hierarchyDiagram(server, element.objectType, element.objectName);
        }
    });
    command('xpp.viewErd', async (arg?: TreeArg) => {
        const element = elementOf(arg) ?? await pickElement(server, 'Entity relationship diagram', ['AxTable']);
        if (element) {
            await ErdPanel.show(server, element.objectName);
        }
    });
    command('xpp.exportDataDictionary', async (arg?: TreeArg & { tables?: string[]; entities?: string[] }) => {
        await exportDataDictionary(server, arg);
    });
    command('xpp.planFabricLink', async (arg?: TreeArg) => {
        await planFabricLink(server, arg);
    });
    command('xpp.assessBiMigration', async (arg?: TreeArg) => {
        await assessBiMigration(server, arg);
    });
    command('xpp.generateSemanticModel', async (arg?: TreeArg) => {
        await generateSemanticModel(server, arg);
    });
    command('xpp.draftBiSecurity', async (arg?: TreeArg) => {
        await draftBiSecurity(server, arg);
    });
    command('xpp.viewReferences', async (arg?: TreeArg) => {
        const element = elementOf(arg) ?? await pickElement(server, 'View references');
        if (element) {
            await referencesDiagram(server, element.objectType, element.objectName, openReference);
        }
    });
    command('xpp.viewDependencies', async (arg?: TreeArg) => {
        const element = elementOf(arg) ?? await pickElement(server, 'View dependencies');
        if (element) {
            await dependencyDiagram(server, element.objectType, element.objectName);
        }
    });
    command('xpp.renameElement', async (arg?: TreeArg) => {
        const element = elementOf(arg) ?? await pickElement(server, 'Rename element');
        if (element) {
            await renameElementEverywhere(server, element.objectType, element.objectName);
        }
    });
    context.subscriptions.push(vscode.workspace.registerTextDocumentContentProvider(MetadataScheme, new MetadataDocuments(server)));
}

export function elementOf(arg: TreeArg | undefined): { objectType: string; objectName: string } | undefined {
    if (arg?.item) {
        return { objectType: arg.item.objectType, objectName: arg.item.objectName };
    }
    if (arg?.objectType && arg.entry) {
        return { objectType: arg.objectType, objectName: arg.entry.name };
    }
    return undefined;
}

/** Asks for an element when a command runs from the palette or the tools view rather than a tree node. */
export async function pickElement(server: XppServerClient, title: string, types?: string[]): Promise<{ objectType: string; objectName: string } | undefined> {
    const name = await vscode.window.showInputBox({ title, prompt: 'Element name (or part of it)', ignoreFocusOut: true });
    if (!name || name.trim().length < 3) {
        return undefined;
    }
    const result = await server.bridge('find_object', { objectName: name.trim(), maxResults: 50 });
    const matches: any[] = (result.matches ?? []).filter((o: any) => !types || types.includes(o.objectType));
    if (matches.length === 0) {
        vscode.window.showInformationMessage(`No element matching '${name}'.`);
        return undefined;
    }
    const picked = await vscode.window.showQuickPick(
        matches.map(o => ({ label: o.objectName, description: typeLabel(o.objectType), detail: o.modelName, element: o })),
        { title, matchOnDescription: true });
    return picked ? { objectType: picked.element.objectType, objectName: picked.label } : undefined;
}

async function customModels(): Promise<ModelLocation[]> {
    return (await listModels()).filter(m => m.isCustom);
}

/** The model new objects go to: the project's model, else one the user picks. */
export async function targetModel(title: string): Promise<string | undefined> {
    const project = await readProject().catch(() => undefined);
    if (project?.model) {
        return project.model;
    }
    const picked = await vscode.window.showQuickPick((await customModels()).map(m => ({ label: m.name, description: m.displayName })), { title: `${title}: model` });
    return picked?.label;
}

export async function addCreatedToProject(server: XppServerClient, objectType: string, objectName: string): Promise<void> {
    if (await findActiveProject()) {
        await server.bridge('add_to_project', { objectType, objectName });
    }
}

/** Label file IDs with their languages, read from the models' AxLabelFile folders. */
export async function listLabelFiles(customOnly = false): Promise<Map<string, Set<string>>> {
    const files = new Map<string, Set<string>>();
    for (const model of await listModels()) {
        if (customOnly && !model.isCustom) {
            continue;
        }
        const names = await fs.readdir(path.join(model.folder, 'AxLabelFile')).catch(() => [] as string[]);
        for (const file of names.filter(n => n.toLowerCase().endsWith('.xml'))) {
            const match = /^(.+)_([a-z]{2}(-[A-Za-z]+)?)\.xml$/i.exec(file);
            if (match) {
                const languages = files.get(match[1]) ?? new Set<string>();
                languages.add(match[2]);
                files.set(match[1], languages);
            }
        }
    }
    return files;
}

// ── Model management ──

const ModelDescriptionPrompt = 'What belongs in this model (e.g. abstract core contracts vs sales implementation — helps Copilot place changes)';
const FriendPackagesPlaceholder = 'Packages allowed to access internal classes and methods of this model (leave unchecked for none)';

interface PackageItem {
    name: string;
    models: string[];
}

async function loadPackages(server: XppServerClient): Promise<PackageItem[]> {
    const result = await server.bridge('list_packages', {});
    if (!result.success) {
        throw new Error(result.message);
    }
    return (result.packages ?? []) as PackageItem[];
}

async function packagePicker(
    packages: PackageItem[],
    selected: string[],
    title: string,
    options: { excludePackage?: string; placeHolder?: string } = {},
): Promise<string[] | undefined> {
    const chosen = new Set((selected ?? []).map(s => s.toLowerCase()));
    const excluded = options.excludePackage?.toLowerCase();
    const picked = await vscode.window.showQuickPick(
        packages
            .filter(p => !excluded || String(p.name).toLowerCase() !== excluded)
            .map(p => ({ label: p.name, description: (p.models ?? []).join(', '), picked: chosen.has(String(p.name).toLowerCase()) })),
        { title, placeHolder: options.placeHolder, canPickMany: true, matchOnDescription: true, ignoreFocusOut: true });
    return picked?.map(p => p.label);
}

async function createModel(server: XppServerClient, refreshTrees: () => void): Promise<void> {
    const name = await vscode.window.showInputBox({
        title: 'Create model (1/6)', prompt: 'Model name', ignoreFocusOut: true,
        validateInput: v => /^[A-Za-z][A-Za-z0-9_]*$/.test(v) ? undefined : 'Letters, digits and underscores, starting with a letter.',
    });
    if (!name) {
        return;
    }
    const publisher = await vscode.window.showInputBox({ title: 'Create model (2/6)', prompt: 'Publisher', ignoreFocusOut: true });
    if (publisher === undefined) {
        return;
    }
    const description = await vscode.window.showInputBox({
        title: 'Create model (3/6): description',
        prompt: ModelDescriptionPrompt,
        placeHolder: 'Optional — press Enter to skip',
        ignoreFocusOut: true,
    });
    if (description === undefined) {
        return;
    }
    const layer = await vscode.window.showQuickPick(['USR', 'CUS', 'VAR', 'ISV'], { title: 'Create model (4/6): layer', ignoreFocusOut: true });
    if (!layer) {
        return;
    }
    const packages = await loadPackages(server);
    const references = await packagePicker(packages, ['ApplicationPlatform', 'ApplicationFoundation', 'ApplicationSuite'], 'Create model (5/6): referenced packages', { excludePackage: name });
    if (!references) {
        return;
    }
    const internalsVisibleTo = await packagePicker(packages, [], 'Create model (6/6): friend packages (InternalsVisibleTo)', {
        excludePackage: name,
        placeHolder: FriendPackagesPlaceholder,
    });
    if (!internalsVisibleTo) {
        return;
    }
    const sortedFriends = [...internalsVisibleTo].sort((a, b) => a.localeCompare(b, undefined, { sensitivity: 'base' }));
    const result = await server.bridge('create_model', {
        name,
        displayName: name,
        publisher,
        description,
        layer,
        references,
        internalsVisibleTo: sortedFriends,
    });
    if (!result.success) {
        throw new Error(result.message);
    }
    refreshTrees();
    vscode.window.showInformationMessage(`${result.message} Create a project for it with F&O Studio: Create D365FO Project, or add objects to it from the agent tools.`);
}

async function chooseCustomModel(title: string, name?: string): Promise<string | undefined> {
    if (name) {
        return name;
    }
    const picked = await vscode.window.showQuickPick((await customModels()).map(m => ({ label: m.name, description: m.displayName })), { title });
    return picked?.label;
}

async function updateModel(server: XppServerClient, name?: string): Promise<void> {
    const modelName = await chooseCustomModel('Update model parameters', name);
    if (!modelName) {
        return;
    }
    const model = await server.bridge('get_model', { name: modelName });
    if (!model.success) {
        throw new Error(model.message);
    }
    if (!model.isCustom) {
        throw new Error(`${modelName} is not one of your models.`);
    }
    const displayName = await vscode.window.showInputBox({ title: `${modelName}: display name`, value: model.displayName, ignoreFocusOut: true });
    if (displayName === undefined) {
        return;
    }
    const description = await vscode.window.showInputBox({
        title: `${modelName}: description`,
        prompt: ModelDescriptionPrompt,
        value: model.description ?? '',
        ignoreFocusOut: true,
    });
    if (description === undefined) {
        return;
    }
    const packages = await loadPackages(server);
    const excludePackage = String(model?.package ?? model?.packageName ?? model?.module ?? '');
    const references = await packagePicker(packages, model.references ?? [], `${modelName}: referenced packages`, { excludePackage });
    if (!references) {
        return;
    }
    const internalsVisibleTo = await packagePicker(packages, model.internalsVisibleTo ?? [], `${modelName}: friend packages (InternalsVisibleTo)`, {
        excludePackage,
        placeHolder: FriendPackagesPlaceholder,
    });
    if (!internalsVisibleTo) {
        return;
    }
    const sortedFriends = [...internalsVisibleTo].sort((a, b) => a.localeCompare(b, undefined, { sensitivity: 'base' }));
    const result = await server.bridge('update_model', {
        name: modelName,
        displayName,
        description,
        references,
        internalsVisibleTo: sortedFriends,
    });
    if (!result.success) {
        throw new Error(result.message);
    }
    vscode.window.showInformationMessage(result.message ?? '');
}

/** Packages a model references (outgoing) and the models that reference its package (incoming). */
async function modelDependencies(name?: string): Promise<void> {
    const models = await listModels();
    const modelName = name ?? (await vscode.window.showQuickPick(models.map(m => ({ label: m.name, description: m.displayName })), { title: 'View model dependencies' }))?.label;
    const model = models.find(m => m.name === modelName);
    if (!model) {
        return;
    }
    const references = new Map<string, string[]>();
    await Promise.all(models.map(async m => references.set(m.name, await descriptorReferences(m))));
    const outgoing = references.get(model.name) ?? [];
    const incoming = models.filter(m => m.name !== model.name && (references.get(m.name) ?? []).some(r => r.toLowerCase() === model.packageName.toLowerCase()));
    const roots: DiagramNode[] = [
        { label: `References (${outgoing.length})`, children: outgoing.map(r => ({ label: r, description: 'package' })) },
        { label: `Referenced by (${incoming.length})`, children: incoming.map(m => ({ label: m.displayName, description: m.name })) },
    ];
    DiagramPanel.show(`Dependencies of ${model.displayName} [${model.name}], package ${model.packageName}`, roots);
}

async function descriptorReferences(model: ModelLocation): Promise<string[]> {
    const descriptor = path.join(path.dirname(model.folder), 'Descriptor', `${model.name}.xml`);
    const text = await fs.readFile(descriptor, 'utf8').catch(() => '');
    const block = /<ModuleReferences[^>]*>([\s\S]*?)<\/ModuleReferences>/.exec(text)?.[1] ?? '';
    return [...block.matchAll(/<[\w:]*string>([^<]+)<\/[\w:]*string>/g)].map(m => m[1].trim());
}

// ── Deploy ──

/** Runs the same script Visual Studio uses for Dynamics 365 > Deploy > Create Deployment Package. */
async function createDeploymentPackage(): Promise<void> {
    const env = await readActiveEnvironment();
    const picked = await vscode.window.showQuickPick((await customModels()).map(m => ({ label: m.packageName, description: m.displayName })), {
        title: 'Create deployment package: packages', canPickMany: true,
    });
    if (!picked?.length) {
        return;
    }
    const version = await vscode.window.showInputBox({ title: 'Package version', value: '1.0.0.0', validateInput: v => /^\d+(\.\d+){3}$/.test(v) ? undefined : 'Use a version like 1.0.0.0' });
    if (!version) {
        return;
    }
    const folder = await vscode.window.showOpenDialog({ canSelectFiles: false, canSelectFolders: true, title: 'Output folder for the deployable package', openLabel: 'Create package here' });
    if (!folder?.[0]) {
        return;
    }
    const script = path.join(env.binDirectory, 'RunPackageCreationAll.ps1');
    const names = picked.map(p => `'${p.label.replace(/'/g, "''")}'`).join(',');
    const quote = (p: string) => `'${p.replace(/'/g, "''")}'`;
    const commandLine = `& ${quote(script)} -packageNames @(${names}) -metadataDir ${quote(env.modelStoreFolder)} -modelDir ${quote(env.modelStoreFolder)} -binDir ${quote(env.binDirectory)} -packageVersion ${quote(version)} -outputDir ${quote(folder[0].fsPath)}`;
    const task = new vscode.Task({ type: 'xpp', task: 'createPackage' }, vscode.TaskScope.Workspace, 'Create deployment package', 'X++',
        new vscode.ProcessExecution('powershell.exe', ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-Command', commandLine]));
    await vscode.tasks.executeTask(task);
}

// ── Labels ──

async function findLabels(server: XppServerClient): Promise<void> {
    const files = await listLabelFiles();
    const fileId = await vscode.window.showQuickPick([...files.keys()].sort((a, b) => a.localeCompare(b)), { title: 'Find labels: label file' });
    if (!fileId) {
        return;
    }
    const languages = [...(files.get(fileId) ?? [])].sort();
    const language = languages.includes('en-US') ? 'en-US' : languages[0];
    const text = await vscode.window.showInputBox({ title: `Find labels in ${fileId} (${language})`, prompt: 'Text to search for' });
    if (!text) {
        return;
    }
    const result = await server.bridge('read_label', { labelFileId: fileId, language, searchText: text, maxResults: '100' });
    if (!result.success) {
        throw new Error(result.message);
    }
    const reference = (id: string) => id.startsWith('@') ? id : `@${fileId}:${id}`;
    const picked = await vscode.window.showQuickPick(
        (result.labels as { id: string; text: string }[]).map(l => ({ label: l.text, description: reference(l.id) })),
        { title: `${result.labels.length} label(s) — select one to insert or copy its reference`, matchOnDescription: true });
    if (!picked?.description) {
        return;
    }
    const editor = vscode.window.activeTextEditor;
    if (editor && !editor.document.isUntitled && editor.document.uri.scheme === 'xpp') {
        await editor.edit(edit => edit.replace(editor.selection, `"${picked.description}"`));
    } else {
        await vscode.env.clipboard.writeText(picked.description);
        vscode.window.showInformationMessage(`Copied ${picked.description}.`);
    }
}

// ── Application Explorer actions ──

async function addToProject(server: XppServerClient, arg?: TreeArg): Promise<void> {
    const element = elementOf(arg) ?? await pickElement(server, 'Add to project');
    if (!element) {
        return;
    }
    if (!await findActiveProject()) {
        await vscode.commands.executeCommand('xpp.selectProject');
        if (!await findActiveProject()) {
            return;
        }
    }
    const result = await server.bridge('add_to_project', element);
    if (!result.success) {
        throw new Error(result.message);
    }
    await vscode.commands.executeCommand('xpp.refreshProject');
    vscode.window.showInformationMessage(`Added ${element.objectName} to the project.`);
}

/** Visual Studio's Delete: removes the object from its model (only your own models) and from the project. */
async function deleteObject(server: XppServerClient, arg: TreeArg | undefined, refreshTrees: () => void): Promise<void> {
    const element = elementOf(arg);
    if (!element) {
        return;
    }
    const confirm = await vscode.window.showWarningMessage(
        `Delete ${typeLabel(element.objectType)} '${element.objectName}' from its model? The metadata file is removed.`, { modal: true }, 'Delete');
    if (confirm !== 'Delete') {
        return;
    }
    let result = await server.tool('xpp_delete_object', element);
    if (result.isError && /still referenced/.test(result.text)) {
        const force = await vscode.window.showWarningMessage(result.text, { modal: true }, 'Delete Anyway');
        if (force !== 'Delete Anyway') {
            return;
        }
        result = await server.tool('xpp_delete_object', { ...element, force: true });
    }
    if (result.isError) {
        throw new Error(result.text);
    }
    refreshTrees();
    vscode.window.showInformationMessage(result.text.split('\n')[0]);
}

/** Visual Studio's Exclude From Project: the object stays in the model. */
async function excludeFromProject(server: XppServerClient, arg: TreeArg | undefined): Promise<void> {
    const element = elementOf(arg);
    if (!element) {
        return;
    }
    const result = await server.bridge('remove_from_project', element);
    if (!result.success) {
        throw new Error(result.message);
    }
    await vscode.commands.executeCommand('xpp.refreshProject');
}

async function createExtension(server: XppServerClient, arg: TreeArg | undefined, refreshTrees: () => void): Promise<void> {
    const element = elementOf(arg) ?? await pickElement(server, 'Create extension', Object.keys(ExtensionTypes));
    if (!element) {
        return;
    }
    const extensionType = ExtensionTypes[element.objectType];
    if (!extensionType) {
        throw new Error(`${typeLabel(element.objectType)} can't be extended this way.`);
    }
    const model = await targetModel('Create extension');
    if (!model) {
        return;
    }
    const ownership = await confirmExtensionOwnership(server, {
        objectType: element.objectType,
        objectName: element.objectName,
        modelName: model,
        extensionKind: 'metadata',
    });
    if (!ownership.proceed) {
        return;
    }
    const name = await vscode.window.showInputBox({
        title: 'Create extension', prompt: 'Extension name', value: `${element.objectName}.${model}`,
        validateInput: v => v.startsWith(`${element.objectName}.`) ? undefined : `The name must start with '${element.objectName}.'`,
    });
    if (!name) {
        return;
    }
    if (ownership.addPackageReference) {
        await ensurePackageReference(server, model, ownership.addPackageReference);
    }
    const result = await server.bridge('create_object', {
        objectType: extensionType,
        objectName: name,
        modelName: model,
        ...ownershipWriteFlags(ownership),
    });
    if (!result.success) {
        throw new Error(result.message);
    }
    await addCreatedToProject(server, extensionType, name);
    refreshTrees();
    await vscode.commands.executeCommand('xpp.openDesigner', extensionType, name);
}

/** A Chain of Command class for the element, like Visual Studio's Create code extension. */
async function createCodeExtension(server: XppServerClient, arg: TreeArg | undefined, refreshTrees: () => void): Promise<void> {
    const element = elementOf(arg) ?? await pickElement(server, 'Create code extension', Object.keys(CodeExtensionFunctions));
    if (!element) {
        return;
    }
    const intrinsic = CodeExtensionFunctions[element.objectType];
    if (!intrinsic) {
        throw new Error(`${typeLabel(element.objectType)} can't have a code extension.`);
    }
    const model = await targetModel('Create code extension');
    if (!model) {
        return;
    }
    const ownership = await confirmExtensionOwnership(server, {
        objectType: element.objectType,
        objectName: element.objectName,
        modelName: model,
        extensionKind: 'coc',
    });
    if (!ownership.proceed) {
        return;
    }
    const name = await vscode.window.showInputBox({
        title: 'Create code extension', prompt: 'Class name (must end with _Extension)', value: `${element.objectName}_${model}_Extension`,
        validateInput: v => /^[A-Za-z_]\w*_Extension$/.test(v) ? undefined : 'Use a valid class name ending with _Extension.',
    });
    if (!name) {
        return;
    }
    if (ownership.addPackageReference) {
        await ensurePackageReference(server, model, ownership.addPackageReference);
    }
    const declaration = `[ExtensionOf(${intrinsic}(${element.objectName}))]\nfinal class ${name}\n{\n}`;
    const result = await server.bridge('create_object', {
        objectType: 'AxClass',
        objectName: name,
        modelName: model,
        declaration,
        formatCode: false,
        ...ownershipWriteFlags(ownership),
    });
    if (!result.success) {
        throw new Error(result.message);
    }
    await addCreatedToProject(server, 'AxClass', name);
    refreshTrees();
    await vscode.commands.executeCommand('vscode.open', objectUri('AxClass', name));
}

async function findReferences(server: XppServerClient, arg?: TreeArg): Promise<void> {
    const element = elementOf(arg) ?? await pickElement(server, 'Find references');
    if (!element) {
        return;
    }
    const member = arg?.memberName;
    const target = member ? `${element.objectName}.${member}` : element.objectName;
    const result = await vscode.window.withProgress({ location: vscode.ProgressLocation.Notification, title: `Finding references to ${target}…` },
        () => server.bridge('where_used', { ...element, ...(member ? { memberName: member } : {}), maxResults: '1000' }));
    if (!result.success) {
        throw new Error(result.message);
    }
    const refs: any[] = result.references;
    if (refs.length === 0) {
        vscode.window.showInformationMessage(`No references to ${target} from other elements.`);
        return;
    }
    const picked = await vscode.window.showQuickPick(
        refs.map(r => ({ label: `${r.objectName}`, description: `${r.member} · line ${r.line} · ${r.kind}`, detail: `${typeLabel(r.objectType ?? '')} · ${r.module}`, ref: r })),
        { title: `${refs.length}${result.more ? '+' : ''} reference(s) to ${target}`, matchOnDescription: true, matchOnDetail: true });
    if (picked) {
        await openReference(picked.ref);
    }
}

/** Visual Studio's Duplicate: a copy of the element under a new name in your model, added to the project. */
async function duplicateObject(server: XppServerClient, arg: TreeArg | undefined, refreshTrees: () => void): Promise<void> {
    const element = elementOf(arg);
    if (!element) {
        return;
    }
    const model = await targetModel('Duplicate');
    if (!model) {
        return;
    }
    const base = baseElementOf(element.objectType, element.objectName);
    const name = await vscode.window.showInputBox({
        title: `Duplicate ${element.objectName}`, prompt: `Name of the new ${typeName(element.objectType).toLowerCase()} in ${model}`,
        value: base ? `${base.objectName}.${model}` : `${element.objectName}Copy`,
        validateInput: v => base
            ? (new RegExp(`^${base.objectName}\\.[A-Za-z_][A-Za-z0-9_]*$`).test(v) && v !== element.objectName ? undefined : `Use ${base.objectName}.<Suffix> with a new suffix.`)
            : (/^[A-Za-z_][A-Za-z0-9_]*$/.test(v) ? undefined : 'Use letters, digits and underscores, starting with a letter.'),
    });
    if (!name) {
        return;
    }
    const result = await server.bridge('duplicate_object', { ...element, newName: name, modelName: model });
    if (!result.success) {
        throw new Error(result.message);
    }
    await addCreatedToProject(server, element.objectType, name);
    refreshTrees();
    vscode.window.setStatusBarMessage(result.message ?? '', 8000);
    const open = elementOpenCommand(element.objectType, name);
    await vscode.commands.executeCommand(open.command, ...(open.arguments ?? []));
}

async function copyText(text: string | undefined): Promise<void> {
    if (text) {
        await vscode.env.clipboard.writeText(text);
        vscode.window.setStatusBarMessage(`Copied ${text}`, 3000);
    }
}

export async function openReference(ref: { objectType?: string; objectName: string; memberPath: string[]; line: number }): Promise<void> {
    if (!ref.objectType) {
        return;
    }
    const path = ref.memberPath ?? [];
    const nested = path.length > 2 && path[path.length - 2] === 'Methods';
    if (nested) {
        await vscode.window.showTextDocument(methodUri(ref.objectType, ref.objectName, path));
        return;
    }
    if (!CodeTypes.has(ref.objectType)) {
        await vscode.commands.executeCommand('xpp.openDesigner', ref.objectType, ref.objectName);
        return;
    }
    const document = await vscode.workspace.openTextDocument(objectUri(ref.objectType, ref.objectName));
    const line = ref.line > 0 ? compilerLineToDocumentLine(document.getText(), ref.line) : 0;
    const position = new vscode.Position(Math.min(line, document.lineCount - 1), 0);
    await vscode.window.showTextDocument(document, { selection: new vscode.Range(position, position) });
}

/** The web client URL for an element: menu items, class runner and table browser, like Visual Studio's startup object. */
export async function openInBrowser(arg: TreeArg | undefined, tableBrowser: boolean, server: XppServerClient): Promise<void> {
    let element = elementOf(arg) ?? (tableBrowser
        ? await pickTable()
        : undefined);
    if (!element) {
        if (!tableBrowser) {
            vscode.window.showInformationMessage('Right-click a form, menu item, class or table in Application Explorer and choose Open in Browser.');
        }
        return;
    }
    if (element.objectType === 'AxForm' && !tableBrowser) {
        element = await menuItemForForm(server, element.objectName);
        if (!element) {
            return;
        }
    }
    const baseUrl = await financeAndOperationsUrl();
    if (!baseUrl) {
        return;
    }
    const name = encodeURIComponent(element.objectName);
    let query: string;
    switch (tableBrowser ? 'AxTable' : element.objectType) {
        case 'AxMenuItemDisplay': query = `mi=${name}`; break;
        case 'AxMenuItemOutput': query = `mi=output:${name}`; break;
        case 'AxMenuItemAction': query = `mi=action:${name}`; break;
        case 'AxClass': query = `mi=SysClassRunner&cls=${name}`; break;
        case 'AxTable': query = `mi=SysTableBrowser&tableName=${name}`; break;
        default: throw new Error(`${typeLabel(element.objectType)} can't be opened in the browser.`);
    }
    await vscode.env.openExternal(vscode.Uri.parse(`${baseUrl}/?${query}`));
}

async function pickTable(): Promise<{ objectType: string; objectName: string } | undefined> {
    const name = await vscode.window.showInputBox({ title: 'Open table browser', prompt: 'Table name', validateInput: v => /^\w+$/.test(v) ? undefined : 'Enter a table name.' });
    return name ? { objectType: 'AxTable', objectName: name } : undefined;
}

/** The web client of the active environment; xpp.financeAndOperationsUrl when its configuration has none. */
async function financeAndOperationsUrl(): Promise<string | undefined> {
    const env = await readActiveEnvironment().catch(() => undefined);
    // A selected environment without metadata here runs on another environment's configuration, which names the wrong web client.
    if (env?.finOpsUrl && (env.dataverseUrl || !selectedEnvironmentUrl())) {
        return env.finOpsUrl;
    }
    const config = vscode.workspace.getConfiguration('xpp');
    let url = config.get<string>('financeAndOperationsUrl');
    if (!url) {
        url = await vscode.window.showInputBox({
            title: 'Finance and operations URL', prompt: 'URL of your environment\'s web client', placeHolder: 'https://yourorg.operations.dynamics.com',
            validateInput: v => /^https:\/\/[^\s/]+/.test(v) ? undefined : 'Enter an https URL.', ignoreFocusOut: true,
        });
        if (!url) {
            return undefined;
        }
        await config.update('financeAndOperationsUrl', url, vscode.ConfigurationTarget.Global);
    }
    return url.replace(/\/+$/, '');
}

/** A form opens in the web client through a display menu item that references it. */
async function menuItemForForm(server: XppServerClient, form: string): Promise<{ objectType: string; objectName: string } | undefined> {
    const result = await server.bridge('where_used', { objectType: 'AxForm', objectName: form, maxResults: '500' });
    const items = result.success
        ? [...new Set((result.references as any[]).filter(r => r.objectType === 'AxMenuItemDisplay').map(r => String(r.objectName)))]
        : [];
    if (items.length === 0) {
        vscode.window.showWarningMessage(`No display menu item opens ${form}. Create one, then open it in the browser.`);
        return undefined;
    }
    const name = items.length === 1 ? items[0] : await vscode.window.showQuickPick(items, { title: `Display menu items that open ${form}` });
    return name ? { objectType: 'AxMenuItemDisplay', objectName: name } : undefined;
}

// ── Export / import project (.axpp, Visual Studio's format) ──

async function exportProject(server: XppServerClient): Promise<void> {
    const projectFile = await findActiveProject();
    if (!projectFile) {
        throw new Error('Select a D365FO project first (F&O Studio: Open D365FO Project).');
    }
    const project = await readProject(projectFile);
    const target = await vscode.window.showSaveDialog({
        title: `Export project ${project?.name ?? ''}`, filters: { 'Dynamics 365 project export': ['axpp'] },
        defaultUri: vscode.Uri.file(path.join(path.dirname(projectFile), `${project?.name ?? 'project'}.axpp`)),
    });
    if (!target) {
        return;
    }
    const result = await server.bridge('export_project', { projectFile, outputFile: target.fsPath });
    if (!result.success) {
        throw new Error(result.message);
    }
    vscode.window.showInformationMessage(result.message ?? '');
}

async function importProject(server: XppServerClient, refreshTrees: () => void): Promise<void> {
    const files = await vscode.window.showOpenDialog({ title: 'Import project', filters: { 'Dynamics 365 project export': ['axpp'] }, canSelectMany: false });
    if (!files?.[0]) {
        return;
    }
    const file = files[0].fsPath;
    const info = await server.bridge('inspect_project_package', { file });
    if (!info.success) {
        throw new Error(info.message);
    }
    const existing = (info.items as any[]).filter(i => i.exists).length;
    const summary = `${info.project}: ${info.items.length} element(s) for model ${info.model}${info.modelExists ? '' : ' (the model will be created)'}.`
        + (existing ? ` ${existing} already exist.` : '');
    const choice = await vscode.window.showInformationMessage(summary, { modal: true }, ...(existing ? ['Import and overwrite', 'Import new only'] : ['Import']));
    if (!choice) {
        return;
    }
    const folder = await vscode.window.showOpenDialog({ title: 'Folder for the project', canSelectFiles: false, canSelectFolders: true, openLabel: 'Import here' });
    if (!folder?.[0]) {
        return;
    }
    const result = await server.bridge('import_project', { file, targetFolder: folder[0].fsPath, overwrite: String(choice === 'Import and overwrite') });
    if (!result.success) {
        throw new Error(result.message);
    }
    refreshTrees();
    if (await vscode.window.showInformationMessage(result.message ?? '', 'Open This Project')) {
        await vscode.commands.executeCommand('xpp.openProject', result.projectFile);
    }
}

// ── Tags, compare ──

async function findTagReferences(server: XppServerClient): Promise<void> {
    const filter = await vscode.window.showInputBox({ title: 'Find tag references', prompt: 'Tag (or part of it)' });
    if (filter === undefined) {
        return;
    }
    const tags = await server.bridge('list_tags', { filter });
    if (!tags.success) {
        throw new Error(tags.message);
    }
    const list = tags.tags as string[];
    const tag = list.length === 1 ? list[0] : await vscode.window.showQuickPick(list, { title: list.length ? 'Tags' : 'No tags found' });
    if (!tag) {
        return;
    }
    const result = await server.bridge('tag_references', { tag });
    if (!result.success) {
        throw new Error(result.message);
    }
    const picked = await vscode.window.showQuickPick(
        (result.references as any[]).map(r => ({ label: String(r.objectName), description: r.member, detail: `${typeLabel(r.objectType ?? '')} · ${r.module}`, ref: r })),
        { title: `${result.references.length} element(s) tagged '${tag}'`, matchOnDescription: true });
    if (picked?.ref.objectType) {
        await vscode.commands.executeCommand('xpp.openDesigner', picked.ref.objectType, picked.ref.objectName);
    }
}

/** Compare the code (or metadata) of two elements in the diff editor. */
async function compareElements(server: XppServerClient, arg: TreeArg | undefined, metadata: boolean): Promise<void> {
    const left = elementOf(arg) ?? await pickElement(server, metadata ? 'Compare metadata: first element' : 'Compare code: first element');
    if (!left) {
        return;
    }
    const right = await pickElement(server, `Compare ${left.objectName} with`, [left.objectType]);
    if (!right) {
        return;
    }
    const useCode = !metadata && CodeTypes.has(left.objectType);
    const uri = (e: { objectType: string; objectName: string }) => useCode ? objectUri(e.objectType, e.objectName) : MetadataDocuments.uri(e.objectType, e.objectName);
    await vscode.commands.executeCommand('vscode.diff', uri(left), uri(right), `${left.objectName} ↔ ${right.objectName}${useCode ? '' : ' (metadata)'}`);
}

/** Generates a client-ready reporting Data Dictionary (Markdown or CSV) for selected tables, data entities, or a model. */
async function exportDataDictionary(server: XppServerClient, arg?: TreeArg & { tables?: string[]; entities?: string[] }): Promise<void> {
    let tables: string[] = arg?.tables ? [...arg.tables] : [];
    let entities: string[] = arg?.entities ? [...arg.entities] : [];
    let modelName: string | undefined;

    if (tables.length === 0 && entities.length === 0) {
        const element = elementOf(arg);
        if (element?.objectType === 'AxTable') {
            tables = [element.objectName];
        } else if (element?.objectType === 'AxDataEntityView') {
            entities = [element.objectName];
        } else if (arg?.model?.name) {
            modelName = arg.model.name;
        } else {
            const scope = await vscode.window.showQuickPick([
                { label: 'Table(s)', description: 'Comma-separated table names (e.g. CustTable, SalesLine)', value: 'tables' },
                { label: 'Data Entity(ies)', description: 'Comma-separated data entity names', value: 'entities' },
                { label: 'Model', description: 'All tables and data entities in a model (up to 50)', value: 'model' },
            ], { title: 'Export Data Dictionary: what to document?' });
            if (!scope) {
                return;
            }
            if (scope.value === 'tables') {
                const input = await vscode.window.showInputBox({ title: 'Export Data Dictionary', prompt: 'Table name(s), comma-separated', placeHolder: 'CustTable, CustInvoiceJour, CustInvoiceTrans', ignoreFocusOut: true });
                if (!input?.trim()) {
                    return;
                }
                tables = input.split(',').map(s => s.trim()).filter(Boolean);
            } else if (scope.value === 'entities') {
                const input = await vscode.window.showInputBox({ title: 'Export Data Dictionary', prompt: 'Data entity name(s), comma-separated', placeHolder: 'CustCustomerV3Entity', ignoreFocusOut: true });
                if (!input?.trim()) {
                    return;
                }
                entities = input.split(',').map(s => s.trim()).filter(Boolean);
            } else {
                const models = await server.bridge('list_models', {});
                const list = ((models.models as any[]) ?? []).map(m => ({ label: String(m.name), description: m.isCustom ? 'custom' : 'standard' }));
                const picked = await vscode.window.showQuickPick(list, { title: 'Pick model for Data Dictionary' });
                if (!picked) {
                    return;
                }
                modelName = picked.label;
            }
        }
    }

    const fmt = await vscode.window.showQuickPick([
        { label: 'Markdown', description: 'Client-ready tables with enums and relationships', value: 'markdown' },
        { label: 'CSV', description: 'Flat column table for Excel / BI teams', value: 'csv' },
    ], { title: 'Data Dictionary format' });
    if (!fmt) {
        return;
    }

    const language = await vscode.window.showInputBox({ title: 'Label language', value: 'en-US', prompt: 'Language code for resolved business names and descriptions (e.g. en-US, fr-CA)', ignoreFocusOut: true });
    if (language === undefined) {
        return;
    }

    const result = await vscode.window.withProgress(
        { location: vscode.ProgressLocation.Notification, title: 'Generating F&O Data Dictionary…' },
        () => server.bridge('generate_data_dictionary', { tables, entities, modelName, language: language.trim() || 'en-US', format: fmt.value }),
    );
    if (!result.success) {
        throw new Error(result.message);
    }

    const doc = await vscode.workspace.openTextDocument({ language: fmt.value === 'csv' ? 'csv' : 'markdown', content: String(result.content ?? '') });
    await vscode.window.showTextDocument(doc, { preview: false });
}

/** Plans table-first Link to Microsoft Fabric or Synapse Link sync (physical tables, inheritance base tables, custom fields, SQL views). */
async function planFabricLink(server: XppServerClient, arg?: TreeArg): Promise<void> {
    let tables: string[] = [];
    let entities: string[] = [];
    let forms: string[] = [];
    let measurements: string[] = [];
    let models: string[] = [];

    const element = elementOf(arg);
    if (element?.objectType === 'AxTable') {
        tables = [element.objectName];
    } else if (element?.objectType === 'AxDataEntityView') {
        entities = [element.objectName];
    } else if (element?.objectType === 'AxForm') {
        forms = [element.objectName];
    } else if (arg?.model?.name) {
        models = [arg.model.name];
    } else {
        const scope = await vscode.window.showQuickPick([
            { label: 'Physical Table(s)', description: 'Preferred for reporting: comma-separated table names', value: 'tables' },
            { label: 'Data Entity(ies)', description: 'Decompose BYOD/OData entities to physical tables + SQL views', value: 'entities' },
            { label: 'Entity Store Measurement(s)', description: 'Decompose Power BI Embedded AxAggregateMeasurement(s) to tables', value: 'measurements' },
            { label: 'Form(s)', description: 'Include tables used by form data sources', value: 'forms' },
            { label: 'Model', description: 'All tables, table extensions, entities & measurements in a model', value: 'models' },
        ], { title: 'Plan Fabric / Synapse Link: what to include?' });
        if (!scope) {
            return;
        }
        if (scope.value === 'models') {
            const list = ((await server.bridge('list_models', {})).models as any[] ?? []).map(m => ({ label: String(m.name), description: m.isCustom ? 'custom' : 'standard' }));
            const picked = await vscode.window.showQuickPick(list, { title: 'Pick model for Fabric / Synapse Link plan' });
            if (!picked) {
                return;
            }
            models = [picked.label];
        } else {
            const input = await vscode.window.showInputBox({ title: 'Plan Fabric / Synapse Link', prompt: `${scope.label}, comma-separated`, ignoreFocusOut: true });
            if (!input?.trim()) {
                return;
            }
            const items = input.split(',').map(s => s.trim()).filter(Boolean);
            if (scope.value === 'tables') tables = items;
            else if (scope.value === 'entities') entities = items;
            else if (scope.value === 'measurements') measurements = items;
            else forms = items;
        }
    }

    const target = await vscode.window.showQuickPick([
        { label: 'Link to Microsoft Fabric', description: 'Recommended: no-copy Delta Parquet in OneLake', value: 'fabric' },
        { label: 'Azure Synapse Link for Dataverse', description: 'Export to ADLS Gen2 / external data warehouse', value: 'synapse' },
    ], { title: 'Target integration' });
    if (!target) {
        return;
    }

    const result = await vscode.window.withProgress(
        { location: vscode.ProgressLocation.Notification, title: 'Planning Fabric / Synapse Link tables and views…' },
        () => server.bridge('plan_fabric_link', { tables, entities, forms, measurements, models, target: target.value, includeViews: true }),
    );
    if (!result.success) {
        throw new Error(result.message);
    }

    const doc = await vscode.workspace.openTextDocument({ language: 'markdown', content: String(result.markdown ?? '') });
    await vscode.window.showTextDocument(doc, { preview: false });
}

/** Assesses BYOD (Data Entities) and Entity Store (Aggregate Measurements, Power BI Embedded only) for migration to Microsoft Fabric. */
async function assessBiMigration(server: XppServerClient, arg?: TreeArg): Promise<void> {
    let models: string[] = arg?.model?.name ? [arg.model.name] : [];
    let entities: string[] = [];
    let measurements: string[] = [];

    if (models.length === 0) {
        const scope = await vscode.window.showQuickPick([
            { label: 'All custom models', description: 'Inventory all custom BYOD data entities and Entity Store measurements', value: 'custom' },
            { label: 'Specific model…', description: 'Choose a custom or standard model', value: 'model' },
            { label: 'Specific entities / measurements…', description: 'Comma-separated names', value: 'specific' },
        ], { title: 'Assess BYOD & Entity Store Migration (to Fabric)' });
        if (!scope) {
            return;
        }
        if (scope.value === 'model') {
            const list = ((await server.bridge('list_models', {})).models as any[] ?? []).map(m => ({ label: String(m.name), description: m.isCustom ? 'custom' : 'standard' }));
            const picked = await vscode.window.showQuickPick(list, { title: 'Pick model to assess' });
            if (!picked) {
                return;
            }
            models = [picked.label];
        } else if (scope.value === 'specific') {
            const eIn = await vscode.window.showInputBox({ title: 'BYOD Data Entities (optional)', prompt: 'Comma-separated AxDataEntityView names (leave empty to skip)', ignoreFocusOut: true });
            if (eIn === undefined) return;
            entities = eIn.split(',').map(s => s.trim()).filter(Boolean);
            const mIn = await vscode.window.showInputBox({ title: 'Entity Store Measurements (optional)', prompt: 'Comma-separated AxAggregateMeasurement names (leave empty to skip)', ignoreFocusOut: true });
            if (mIn === undefined) return;
            measurements = mIn.split(',').map(s => s.trim()).filter(Boolean);
        }
    }

    const fmt = await vscode.window.showQuickPick([
        { label: 'Markdown', description: 'Two-track migration assessment report (BYOD vs Entity Store)', value: 'markdown' },
        { label: 'CSV', description: 'Spreadsheet-ready inventory and effort table', value: 'csv' },
    ], { title: 'Assessment output format' });
    if (!fmt) {
        return;
    }

    const result = await vscode.window.withProgress(
        { location: vscode.ProgressLocation.Notification, title: 'Assessing BYOD & Entity Store migration to Fabric…' },
        () => server.bridge('assess_bi_migration', { models, entities, measurements, format: fmt.value }),
    );
    if (!result.success) {
        throw new Error(result.message);
    }

    const doc = await vscode.workspace.openTextDocument({ language: fmt.value === 'csv' ? 'csv' : 'markdown', content: String(result.content ?? '') });
    await vscode.window.showTextDocument(doc, { preview: false });
}

/** Generates a standard PBIP/TMDL semantic model folder from F&O tables, entities or Entity Store measurements. */
async function generateSemanticModel(server: XppServerClient, arg?: TreeArg): Promise<void> {
    const modelName = await vscode.window.showInputBox({ title: 'Generate Semantic Model (TMDL)', value: 'FnOSemanticModel', prompt: 'Semantic model name', ignoreFocusOut: true });
    if (!modelName?.trim()) return;

    let tables: string[] = [];
    let entities: string[] = [];
    const measurements: string[] = [];
    const element = elementOf(arg);
    if (element?.objectType === 'AxTable') tables = [element.objectName];
    else if (element?.objectType === 'AxDataEntityView') entities = [element.objectName];
    else {
        const input = await vscode.window.showInputBox({ title: 'Tables for Semantic Model', prompt: 'Comma-separated F&O physical table names (preferred table-first Fabric Link path)', placeHolder: 'CustTable, CustInvoiceJour, CustInvoiceTrans', ignoreFocusOut: true });
        if (!input?.trim()) return;
        tables = input.split(',').map(s => s.trim()).filter(Boolean);
    }

    const mode = await vscode.window.showQuickPick([
        { label: 'Direct Lake (Fabric OneLake)', description: 'Recommended for Link to Microsoft Fabric', value: 'directLake' },
        { label: 'Import (SQL Analytics Endpoint)', description: 'Power Query M import partitions', value: 'import' },
    ], { title: 'Storage mode' });
    if (!mode) return;

    const language = await vscode.window.showInputBox({ title: 'Label language', value: 'en-US', prompt: 'Language for business display names and descriptions', ignoreFocusOut: true });
    if (language === undefined) return;

    const result = await vscode.window.withProgress(
        { location: vscode.ProgressLocation.Notification, title: `Generating TMDL semantic model ${modelName.trim()}…` },
        () => server.bridge('generate_semantic_model', { modelName: modelName.trim(), tables, entities, measurements, language: language.trim() || 'en-US', mode: mode.value, includeEnumTables: true }),
    );
    if (!result.success) {
        throw new Error(result.message);
    }

    const saveChoice = await vscode.window.showQuickPick([
        { label: 'Save TMDL files to a folder…', description: `Write ${result.fileCount} .tmdl file(s) ready for PBIP / Power BI Authoring MCP`, value: 'save' },
        { label: 'Open summary only', description: 'Preview generated model summary in an editor tab', value: 'preview' },
    ], { title: `Semantic model '${result.modelName}' generated (${result.fileCount} files)` });

    if (saveChoice?.value === 'save') {
        const picked = await vscode.window.showOpenDialog({ canSelectFolders: true, canSelectFiles: false, canSelectMany: false, openLabel: 'Save TMDL here' });
        if (picked?.[0]) {
            const root = vscode.Uri.joinPath(picked[0], safePathSegment(String(result.modelName)));
            const count = await saveTmdlFiles(root, (result.files as Record<string, string>) ?? {});
            vscode.window.showInformationMessage(`Saved ${count} TMDL file(s) to ${root.fsPath}`);
        }
    }

    const doc = await vscode.workspace.openTextDocument({ language: 'markdown', content: String(result.summary ?? '') });
    await vscode.window.showTextDocument(doc, { preview: false });
}

/** A file or folder name from the server, refused when it could leave the chosen folder. */
function safePathSegment(segment: string): string {
    if (!segment || segment === '.' || segment === '..' || /[\\/:*?"<>|\u0000-\u001f]/.test(segment) || segment !== segment.trim()) {
        throw new Error(`Refusing to write the unsafe path segment '${segment}'.`);
    }
    return segment;
}

/** Writes generated TMDL files (paths relative, '/'-separated) under root; every path is checked before anything is written. */
async function saveTmdlFiles(root: vscode.Uri, files: Record<string, string>): Promise<number> {
    const targets = Object.entries(files).map(([rel, body]) => ({ uri: vscode.Uri.joinPath(root, ...rel.split('/').map(safePathSegment)), body }));
    for (const t of targets) {
        await vscode.workspace.fs.createDirectory(vscode.Uri.joinPath(t.uri, '..'));
        await vscode.workspace.fs.writeFile(t.uri, Buffer.from(t.body, 'utf8'));
    }
    return targets.length;
}

/** Drafts Power BI TMDL roles and Fabric Warehouse SQL Row-Level Security from F&O roles and XDS policies. */
async function draftBiSecurity(server: XppServerClient, arg?: TreeArg): Promise<void> {
    const element = elementOf(arg);
    const defaultRoles = element?.objectType === 'AxSecurityRole' ? element.objectName : '';
    const rolesIn = await vscode.window.showInputBox({ title: 'Draft BI Row-Level Security (RLS)', value: defaultRoles, prompt: 'Comma-separated F&O security role names', placeHolder: 'CustCollectionsAgent, SalesClerk', ignoreFocusOut: true });
    if (!rolesIn?.trim()) return;
    const roles = rolesIn.split(',').map(s => s.trim()).filter(Boolean);

    const defaultTables = element?.objectType === 'AxTable' ? element.objectName : '';
    const tablesIn = await vscode.window.showInputBox({ title: 'Tables to secure (optional)', value: defaultTables, prompt: 'Comma-separated physical table names', placeHolder: 'CustTable, CustInvoiceJour, SalesLine', ignoreFocusOut: true });
    if (tablesIn === undefined) return;
    const tables = tablesIn.split(',').map(s => s.trim()).filter(Boolean);

    const target = await vscode.window.showQuickPick([
        { label: 'Both (TMDL Roles + Fabric Warehouse SQL RLS)', value: 'both' },
        { label: 'Power BI / TMDL Roles only', value: 'tmdl' },
        { label: 'Fabric Warehouse / SQL Analytics Endpoint RLS only', value: 'fabricSql' },
    ], { title: 'Target security output' });
    if (!target) return;

    // TMDL roles name tables by their labels: use the language and storage mode of the semantic model they go into.
    let language = 'en-US';
    let mode = 'directLake';
    if (target.value !== 'fabricSql') {
        const lang = await vscode.window.showInputBox({ title: 'Label language of the semantic model', value: 'en-US', prompt: 'The language the semantic model was generated in (table names are labels)', ignoreFocusOut: true });
        if (lang === undefined) return;
        language = lang.trim() || 'en-US';
        const pickedMode = await vscode.window.showQuickPick([
            { label: 'Direct Lake (Fabric OneLake)', value: 'directLake' },
            { label: 'Import (SQL Analytics Endpoint)', value: 'import' },
        ], { title: 'Storage mode of the semantic model' });
        if (!pickedMode) return;
        mode = pickedMode.value;
    }

    const result = await vscode.window.withProgress(
        { location: vscode.ProgressLocation.Notification, title: 'Drafting BI Row-Level Security from F&O roles & XDS…' },
        () => server.bridge('draft_bi_security', { roles, tables, target: target.value, language, mode }),
    );
    if (!result.success) {
        throw new Error(result.message);
    }

    const files = (result.tmdlFiles as Record<string, string>) ?? {};
    if (Object.keys(files).length > 0) {
        const save = await vscode.window.showQuickPick([
            { label: 'Save TMDL roles into a semantic model folder…', description: 'The folder of a model generated by Generate Semantic Model', value: 'save' },
            { label: 'Open summary only', value: 'preview' },
        ], { title: 'Draft BI security generated' });
        if (save?.value === 'save') {
            const picked = await vscode.window.showOpenDialog({ canSelectFolders: true, canSelectFiles: false, canSelectMany: false, openLabel: 'Save into this semantic model' });
            if (picked?.[0]) {
                const count = await saveTmdlFiles(picked[0], files);
                vscode.window.showInformationMessage(`Saved ${count} TMDL file(s) to ${picked[0].fsPath}`);
            }
        }
    }

    const doc = await vscode.workspace.openTextDocument({ language: 'markdown', content: String(result.markdown ?? '') });
    await vscode.window.showTextDocument(doc, { preview: false });
}
