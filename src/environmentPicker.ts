import { existsSync } from 'fs';
import * as path from 'path';
import * as vscode from 'vscode';
import { createConfiguration, readRegistryValue, validateConfigurationName } from './core';
import { ToolNode, ToolsContribution } from './d365Tools';
import {
    EnvironmentConfig, hasWorkspaceEnvironment, listConfigurations, listEnvironments, MetadataConfiguration, notifyEnvironmentChanged, onDidChangeEnvironment,
    orgName, readActiveEnvironment, selectedConfigFile, selectedEnvironmentUrl, useConfiguration, useDefaultEnvironment, useEnvironment, XppEnvironment,
} from './environment';
import { resolveDataverseUrl, validateDataverseUrl, normalizeDataverseUrl } from './ude';
import { onDidChangeSetup, PhaseState, setupStatus } from './setup';
import { onDidChangeAccount, signedInAccount } from './account';
import { VersionGuard } from './versionGuard';

type EnvironmentItem = vscode.QuickPickItem & { env?: EnvironmentConfig; action?: 'connect' | 'default' };

const ConfigurationSources: Record<XppEnvironment['configurationSource'], string> = {
    workspace: 'chosen for this workspace',
    registry: 'Visual Studio\'s active configuration',
    environment: 'the environment\'s own',
    local: '',
};

/** F&O Studio: Select Environment — switches this workspace to another environment connected on this machine. */
export async function selectEnvironment(): Promise<void> {
    const current = selectedEnvironmentUrl();
    const currentOrg = current ? orgName(current) : undefined;
    const environments = await listEnvironments();
    const items: EnvironmentItem[] = environments.map(env => ({
        label: `$(server-environment) ${env.org}`,
        description: env.org === currentOrg ? `${env.applicationVersion} (current)` : env.applicationVersion,
        detail: env.finOpsUrl,
        env,
    }));
    items.push({ label: '', kind: vscode.QuickPickItemKind.Separator },
        { label: '$(plug) Connect to Another Environment…', action: 'connect' });
    if (hasWorkspaceEnvironment()) {
        const fallback = vscode.workspace.getConfiguration('xpp').get<string>('environmentUrl');
        items.push({ label: '$(discard) Use the Default Environment', description: fallback ? orgName(fallback) : 'machine-wide configuration', action: 'default' });
    }
    const picked = await vscode.window.showQuickPick(items, {
        title: vscode.workspace.workspaceFolders?.length ? 'Environment for this workspace' : 'Default environment',
        placeHolder: environments.length ? `Current: ${currentOrg ?? 'machine-wide configuration'}` : 'No environment is connected on this machine yet.',
        matchOnDescription: true,
        matchOnDetail: true,
    });
    if (picked?.action === 'connect') {
        await vscode.commands.executeCommand('xpp.connectEnvironment');
        return;
    }
    if (picked?.action === 'default') {
        await useDefaultEnvironment();
        return;
    }
    if (!picked?.env || picked.env.org === currentOrg) {
        return;
    }
    const dataverseUrl = await dataverseUrlOf(picked.env);
    if (!dataverseUrl) {
        return;
    }
    await useEnvironment(dataverseUrl);
    vscode.window.setStatusBarMessage(`$(server-environment) X++ environment: ${picked.env.org} (${picked.env.applicationVersion})`, 5000);
}

type ConfigurationItem = vscode.QuickPickItem & { config?: MetadataConfiguration; action?: 'new' | 'automatic' };

/**
 * F&O Studio: Select Configuration — which metadata configuration of the environment this workspace uses. One environment
 * can have several (one per code workspace, each with its own custom metadata folder); Visual Studio lists the same files.
 */
export async function selectConfiguration(): Promise<void> {
    const env = await readActiveEnvironment().catch(() => undefined);
    if (env?.local) {
        vscode.window.showInformationMessage('A cloud-hosted or VHD environment has one configuration: its local AOS and PackagesLocalDirectory.');
        return;
    }
    const selected = selectedEnvironmentUrl();
    const org = selected ? orgName(selected) : env?.name;
    if (!org) {
        if (await vscode.window.showInformationMessage('Select or connect an environment first.', 'Select Environment') === 'Select Environment') {
            await vscode.commands.executeCommand('xpp.selectEnvironment');
        }
        return;
    }
    const configs = await listConfigurations(org);
    const registered = await readRegistryValue('CurrentMetadataConfig');
    const current = env && (env.dataverseUrl || !selected) ? env.configFile : undefined;
    const same = (a?: string, b?: string) => !!a && !!b && a.toLowerCase() === b.toLowerCase();
    const items: ConfigurationItem[] = configs.map(config => ({
        label: `$(file-code) ${config.name}`,
        description: [config.applicationVersion, same(config.configFile, current) && 'current', same(config.configFile, registered) && 'Visual Studio\'s active', config.canonical && 'environment\'s own']
            .filter(Boolean).join(' · '),
        detail: config.modelStoreFolder ? `Models: ${config.modelStoreFolder}` : undefined,
        config,
    }));
    items.push({ label: '', kind: vscode.QuickPickItemKind.Separator }, { label: '$(add) New Configuration…', action: 'new' });
    if (selectedConfigFile()) {
        items.push({ label: '$(discard) Choose Automatically', description: 'Visual Studio\'s active configuration of this environment, else its own', action: 'automatic' });
    }
    const picked = await vscode.window.showQuickPick(items, {
        title: `Configuration of ${org} for this workspace`,
        placeHolder: configs.length ? `Current: ${env?.configurationName ?? 'none'}` : `${org} has no configuration on this machine yet.`,
        matchOnDescription: true,
        matchOnDetail: true,
    });
    if (picked?.action === 'new') {
        await newConfiguration();
    } else if (picked?.action === 'automatic') {
        await useConfiguration(undefined);
    } else if (picked?.config && !same(picked.config.configFile, current)) {
        await switchTo(picked.config.org, picked.config.configFile);
        vscode.window.setStatusBarMessage(`$(file-code) X++ configuration: ${picked.config.name} (${picked.config.applicationVersion})`, 5000);
    }
}

/**
 * F&O Studio: New Configuration — another configuration of the active environment for another code workspace: its own
 * custom metadata folder and runtime package links, the same metadata and (by default) cross-reference database.
 */
export async function newConfiguration(): Promise<void> {
    const env = await readActiveEnvironment().catch(() => undefined);
    if (!env || env.local || !env.runtimePackagesDirectory || !env.applicationVersion) {
        vscode.window.showInformationMessage('New Configuration needs a unified developer environment connected on this machine (Connect to Environment).');
        return;
    }
    const folder = path.dirname(env.configFile);
    const name = await vscode.window.showInputBox({
        title: `New configuration of ${env.name} (1/4): name`,
        prompt: 'A name for the code workspace, for example its repository',
        ignoreFocusOut: true,
        validateInput: v => validateConfigurationName(v)
            ?? (existsSync(path.join(folder, `${v.trim()}___${env.applicationVersion}.json`)) ? `${v.trim()}___${env.applicationVersion}.json already exists.` : undefined),
    });
    if (!name) {
        return;
    }
    const models = await vscode.window.showQuickPick([
        { label: '$(folder-opened) Choose a Folder…', description: 'for example the Metadata folder of a repository', choose: true },
        { label: '$(new-folder) New Empty Folder', description: 'C:\\CustomXppMetadata<random>', choose: false },
    ], { title: `New configuration ${name} (2/4): custom metadata folder (ModelStoreFolder)`, ignoreFocusOut: true });
    if (!models) {
        return;
    }
    let modelStoreFolder: string | undefined;
    if (models.choose) {
        const uri = await vscode.window.showOpenDialog({
            canSelectFolders: true, canSelectFiles: false, canSelectMany: false, openLabel: 'Use as Custom Metadata Folder',
            defaultUri: vscode.workspace.workspaceFolders?.[0]?.uri,
        });
        if (!uri?.length) {
            return;
        }
        modelStoreFolder = uri[0].fsPath;
    }
    const xref = await vscode.window.showQuickPick([
        { label: '$(database) Share the Cross-Reference Database', description: env.crossReferencesDatabaseName, detail: 'Recommended: one database per environment, as Visual Studio does', share: true },
        { label: '$(edit) Use Another Database…', detail: 'An existing database on the same SQL Server', share: false },
    ], { title: `New configuration ${name} (3/4): cross-reference database`, ignoreFocusOut: true });
    if (!xref) {
        return;
    }
    let crossReferencesDatabaseName: string | undefined;
    if (!xref.share) {
        crossReferencesDatabaseName = await vscode.window.showInputBox({
            title: 'Cross-reference database name', value: env.crossReferencesDatabaseName, ignoreFocusOut: true,
            validateInput: v => /^[\w-]+$/.test(v.trim()) ? undefined : 'Use letters, digits, "_" and "-".',
        });
        if (!crossReferencesDatabaseName) {
            return;
        }
    }
    const scope = await vscode.window.showQuickPick([
        { label: '$(window) This Workspace', detail: 'Visual Studio keeps its active configuration', setCurrent: false },
        { label: '$(vs) This Workspace and Visual Studio', detail: 'Also makes it Visual Studio\'s active configuration (CurrentMetadataConfig)', setCurrent: true },
    ], { title: `New configuration ${name} (4/4): use it in`, ignoreFocusOut: true });
    if (!scope) {
        return;
    }
    const created = await vscode.window.withProgress({ location: vscode.ProgressLocation.Notification, title: `Creating configuration ${name}…` },
        () => createConfiguration({ source: env.configFile, name, modelStoreFolder, crossReferencesDatabaseName, setCurrent: scope.setCurrent }));
    await switchTo(env.name, created.configFile);
    vscode.window.showInformationMessage(`Configuration ${name} created (${path.basename(created.configFile)}); this workspace uses it. Models: ${created.modelStoreFolder}`);
}

/** Makes a configuration this workspace's, selecting its environment too when none is selected (one reload). */
async function switchTo(org: string, configFile: string): Promise<void> {
    const before = selectedEnvironmentUrl();
    let dataverseUrl = before && orgName(before) === org ? before : undefined;
    if (!dataverseUrl) {
        dataverseUrl = await dataverseUrlOf({ org, applicationVersion: '', configFile });
        if (!dataverseUrl) {
            return;
        }
    }
    await useConfiguration(configFile, { notify: false });
    await useEnvironment(dataverseUrl);
    if (before === dataverseUrl) {
        notifyEnvironmentChanged();
    }
}

/** A configuration only names the org; its Dataverse host is found by region, or asked for. */
async function dataverseUrlOf(env: EnvironmentConfig): Promise<string | undefined> {
    try {
        return await vscode.window.withProgress({ location: vscode.ProgressLocation.Window, title: `Finding ${env.org}…` },
            () => resolveDataverseUrl(`https://${env.org}.operations.dynamics.com`));
    } catch {
        const input = await vscode.window.showInputBox({
            title: `Dataverse URL of ${env.org}`,
            prompt: 'The Dataverse URL from the Power Platform admin center',
            value: `https://${env.org}.crm.dynamics.com`,
            ignoreFocusOut: true,
            validateInput: v => validateDataverseUrl(v) ?? (orgName(v) === env.org ? undefined : `The URL must start with https://${env.org}.`),
        });
        return input ? normalizeDataverseUrl(input) : undefined;
    }
}

/** The environment in the status bar and in the Dynamics 365 view; both switch environments. */
export class EnvironmentStatus implements ToolsContribution, vscode.Disposable {
    private readonly item = vscode.window.createStatusBarItem('xpp.environment', vscode.StatusBarAlignment.Left, 0);
    private readonly changed = new vscode.EventEmitter<void>();
    private readonly subscription: vscode.Disposable;
    private current: XppEnvironment | undefined;
    readonly onDidChange = this.changed.event;
    readonly slot = 'environment';

    constructor(private readonly guard: VersionGuard) {
        this.item.name = 'X++ Environment';
        this.item.command = 'xpp.environment.menu';
        this.subscription = vscode.Disposable.from(onDidChangeEnvironment(() => void this.update()), onDidChangeSetup(() => this.changed.fire()),
            guard.onDidChange(() => void this.update()), onDidChangeAccount(() => void this.update()));
        void this.update();
    }

    nodes(): ToolNode[] {
        const setup = setupStatus();
        if (setup) {
            const icons: Record<PhaseState, string> = { pending: 'circle-outline', running: 'sync~spin', done: 'pass', failed: 'error' };
            return [{
                label: 'Environment', icon: 'server-environment', expanded: true,
                description: setup.running ? `Connecting ${orgName(setup.dataverseUrl)}…` : setup.error ? 'setup failed' : `${orgName(setup.dataverseUrl)} connected`,
                children: [
                    ...setup.phases.map(p => ({ label: p.label, icon: icons[p.state], description: p.detail, tooltip: `${p.label}: ${p.state}${p.detail ? `\n${p.detail}` : ''}` })),
                    ...setup.running ? [] : [
                        ...setup.error ? [
                            { label: 'Retry', icon: 'debug-restart', command: 'xpp.connectEnvironment', commandArgs: [setup.dataverseUrl] },
                            { label: 'Use Another Account…', icon: 'account', command: 'xpp.switchAccount', commandArgs: [setup.dataverseUrl], description: signedInAccount() },
                        ] : [],
                        { label: 'Done', icon: 'check', command: 'xpp.environment.clearSetup' },
                    ],
                ],
            }];
        }
        const drift = this.guard.drift;
        return [{
            label: 'Environment', icon: drift ? 'warning' : 'server-environment', description: drift ? `${this.label()} · ${drift.remote} available` : this.label(),
            tooltip: this.tooltip(), expanded: !this.current || !!drift,
            children: [
                ...drift ? [{ label: `Update Metadata to ${drift.remote}…`, icon: 'cloud-download', command: 'xpp.connectEnvironment', commandArgs: [drift.dataverseUrl], description: `this machine: ${drift.local}` }] : [],
                { label: 'Select Environment…', icon: 'arrow-swap', command: 'xpp.selectEnvironment' },
                { label: 'Select Configuration…', icon: 'file-code', command: 'xpp.selectConfiguration', description: this.current?.configurationName, udeOnly: true },
                { label: 'Connect to Environment…', icon: 'plug', command: 'xpp.connectEnvironment' },
                { label: 'Check Prerequisites', icon: 'checklist', command: 'xpp.checkPrerequisites' },
                { label: 'Check Environment Connection', icon: 'pulse', command: 'xpp.checkEnvironment' },
                { label: 'Switch Account…', icon: 'account', command: 'xpp.switchAccount', description: signedInAccount(), udeOnly: true },
                { label: 'Show Active Configuration', icon: 'info', command: 'xpp.showEnvironment' },
                { label: 'Clean Up Old Versions…', icon: 'trash', command: 'xpp.cleanUpOldVersions', udeOnly: true },
                { label: 'Sign In (pac)', icon: 'account', command: 'xpp.pac.signIn', udeOnly: true },
            ],
        }];
    }

    hides(node: ToolNode): boolean {
        return !!node.udeOnly && !!this.current?.local;
    }

    /** Everything about the environment in one menu (the status bar item). */
    async menu(): Promise<void> {
        const drift = this.guard.drift;
        const items = [
            ...drift ? [{ label: `$(cloud-download) Update Metadata to ${drift.remote}…`, command: 'xpp.connectEnvironment', args: [drift.dataverseUrl] }] : [],
            { label: '$(arrow-swap) Select Environment…', command: 'xpp.selectEnvironment' },
            ...this.current?.local ? [] : [{ label: '$(file-code) Select Configuration…', description: this.current?.configurationName, command: 'xpp.selectConfiguration' }],
            { label: '$(plug) Connect to Environment…', command: 'xpp.connectEnvironment' },
            { label: '$(checklist) Check Prerequisites', command: 'xpp.checkPrerequisites' },
            { label: '$(pulse) Check Environment Connection', command: 'xpp.checkEnvironment' },
            ...this.current?.local ? [] : [
                { label: '$(account) Switch Account…', description: signedInAccount(), command: 'xpp.switchAccount' },
                { label: '$(versions) Check Application Version', command: 'xpp.checkVersion' },
                { label: '$(trash) Clean Up Old Versions…', command: 'xpp.cleanUpOldVersions' },
                { label: '$(account) Sign In (pac)', command: 'xpp.pac.signIn' },
            ],
            { label: '$(database) Database…', command: 'xpp.database.menu' },
            { label: '$(info) Show Active Configuration', command: 'xpp.showEnvironment' },
        ] as { label: string; command: string; args?: unknown[] }[];
        const picked = await vscode.window.showQuickPick(items, { title: this.current ? `Environment ${this.current.name}${this.current.applicationVersion ? ` (${this.current.applicationVersion})` : ''}` : 'Environment' });
        if (picked) {
            await vscode.commands.executeCommand(picked.command, ...(picked.args ?? []));
        }
    }

    dispose(): void {
        this.subscription.dispose();
        this.item.dispose();
        this.changed.dispose();
    }

    private async update(): Promise<void> {
        this.current = await readActiveEnvironment().catch(() => undefined);
        void vscode.commands.executeCommand('setContext', 'xpp.localEnvironment', !!this.current?.local);
        if (this.current) {
            this.item.text = `$(${this.mismatch() || this.guard.drift ? 'warning' : 'server-environment'}) ${this.label()}`;
            this.item.tooltip = this.tooltip();
            this.item.show();
        } else {
            this.item.hide();
        }
        this.changed.fire();
    }

    /** The environment, with the configuration's name when it is not the environment's own (another code workspace). */
    private label(): string | undefined {
        const env = this.current;
        return env && !env.local && env.configurationName.toLowerCase() !== env.name ? `${env.name} · ${env.configurationName}` : env?.name;
    }

    /** The selected environment has no metadata on this machine, so the X++ tools use another environment's. */
    private mismatch(): string | undefined {
        const selected = selectedEnvironmentUrl();
        return selected && this.current && !this.current.dataverseUrl ? selected : undefined;
    }

    private tooltip(): string | undefined {
        const env = this.current;
        if (!env) {
            return undefined;
        }
        const mismatch = this.mismatch();
        const drift = this.guard.drift;
        return [
            `X++ environment: ${env.name}`,
            env.applicationVersion && `Application ${env.applicationVersion}`,
            drift && `The environment now runs ${drift.remote}: update the metadata (Dynamics 365 view > Environment).`,
            env.finOpsUrl,
            !env.local && signedInAccount() && `Signed in as ${signedInAccount()} (Switch Account changes it)`,
            `Configuration: ${env.configurationName}${ConfigurationSources[env.configurationSource] ? ` (${ConfigurationSources[env.configurationSource]})` : ''}`,
            env.modelStoreFolder && `Models: ${env.modelStoreFolder}`,
            mismatch
                ? `${mismatch} has no metadata on this machine; this is the machine-wide configuration. Connect to Environment downloads it.`
                : env.local ? 'Cloud-hosted or VHD environment (local AOS and PackagesLocalDirectory)'
                : !env.dataverseUrl && 'Machine-wide configuration (shared with Visual Studio)',
            'Click for the environment menu.',
        ].filter(Boolean).join('\n');
    }
}
