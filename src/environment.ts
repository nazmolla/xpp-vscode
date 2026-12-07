import * as path from 'path';
import * as vscode from 'vscode';
import { dynamics365Folder, loadEnvironment, XppEnvironment } from './core';

export { dynamics365Folder, findEnvironment, listConfigurations, listEnvironments, orgName } from './core';
export type { EnvironmentConfig, MetadataConfiguration, XppEnvironment } from './core';

const WorkspaceEnvironmentKey = 'xpp.environmentUrl';
const WorkspaceConfigurationKey = 'xpp.configFile';

let workspaceState: vscode.Memento | undefined;
let storageFolder: string | undefined;
const changed = new vscode.EventEmitter<void>();

/** Fires when this window switches to another environment. */
export const onDidChangeEnvironment = changed.event;

/** The active configuration was rewritten (Connect to Environment): reload everything that shows metadata. */
export function notifyEnvironmentChanged(): void {
    changed.fire();
}

/** Remembers the environment per workspace; the user setting xpp.environmentUrl is the default of every window. */
export function initEnvironmentSelection(context: vscode.ExtensionContext): void {
    workspaceState = context.workspaceState;
    storageFolder = context.globalStorageUri.fsPath;
    context.subscriptions.push(changed, changed.event(() => active = undefined), vscode.workspace.onDidChangeConfiguration(e => {
        if (e.affectsConfiguration('xpp.environmentUrl') && !workspaceState?.get<string>(WorkspaceEnvironmentKey)) {
            changed.fire();
        }
    }));
    watchActiveConfiguration(context);
}

/** What the servers are started with: a change in it needs a restart. */
export function configurationSignature(env: XppEnvironment): string {
    return [env.configFile, env.modelStoreFolder, env.runtimePackagesDirectory, env.frameworkDirectory, ...env.referencePackagesPaths,
        env.crossReferencesDbServerName, env.crossReferencesDatabaseName].join('|').toLowerCase();
}

/**
 * The active configuration can change outside F&O Studio: its file is edited (ModelStoreFolder), or Visual Studio makes
 * another configuration the active one (CurrentMetadataConfig). Reload when either changes what the servers use.
 */
function watchActiveConfiguration(context: vscode.ExtensionContext): void {
    // Last configuration read successfully; a failed read (a file caught mid-write) keeps it, so the read after it
    // compares against what the servers actually use.
    let last: string | undefined;
    let unreadable = false;
    let timer: NodeJS.Timeout | undefined;
    const check = async () => {
        active = undefined;
        const signature = await readActiveEnvironment().then(configurationSignature, () => undefined);
        if (signature === undefined) {
            unreadable = true;
            return;
        }
        // Changed, or readable again after the first read failed (the servers couldn't start with it).
        const fire = last !== undefined ? signature !== last : unreadable;
        last = signature;
        unreadable = false;
        if (fire) {
            changed.fire();
        }
    };
    const schedule = () => {
        clearTimeout(timer);
        timer = setTimeout(() => void check(), 1000);
    };
    void check();
    const watcher = vscode.workspace.createFileSystemWatcher(new vscode.RelativePattern(vscode.Uri.file(path.join(dynamics365Folder(), 'XPPConfig')), '*.json'));
    context.subscriptions.push(watcher, watcher.onDidChange(schedule), watcher.onDidCreate(schedule), watcher.onDidDelete(schedule),
        // The registry has no change event; Visual Studio's choice is picked up when the window gets focus back.
        vscode.window.onDidChangeWindowState(e => e.focused ? schedule() : undefined),
        changed.event(() => void readActiveEnvironment().then(env => last = configurationSignature(env), () => undefined)),
        { dispose: () => clearTimeout(timer) });
}

/** Dataverse URL of the environment this window works with. */
export function selectedEnvironmentUrl(): string | undefined {
    return workspaceState?.get<string>(WorkspaceEnvironmentKey)
        || vscode.workspace.getConfiguration('xpp').get<string>('environmentUrl')?.trim()
        || undefined;
}

/** The metadata configuration this workspace chose for its environment (Select Configuration); undefined: chosen automatically. */
export function selectedConfigFile(): string | undefined {
    return workspaceState?.get<string>(WorkspaceConfigurationKey) || process.env.XPP_TEST_CONFIG?.trim() || undefined;
}

/**
 * Makes a configuration of the selected environment the one this workspace works with, or (undefined) returns to the
 * automatic choice: Visual Studio's CurrentMetadataConfig when it is one of the environment's, else its own. Everything
 * that shows metadata reloads (onDidChangeEnvironment).
 */
export async function useConfiguration(configFile: string | undefined, options: { notify?: boolean } = {}): Promise<void> {
    if (!workspaceState) {
        return;
    }
    const before = selectedConfigFile();
    await workspaceState.update(WorkspaceConfigurationKey, configFile);
    if (options.notify !== false && (before ?? '').toLowerCase() !== (configFile ?? '').toLowerCase()) {
        changed.fire();
    }
}

/** True when this workspace chose its own environment instead of the default (xpp.environmentUrl). */
export function hasWorkspaceEnvironment(): boolean {
    return !!workspaceState?.get<string>(WorkspaceEnvironmentKey);
}

/**
 * Makes an environment the one this window works with. With a folder open the choice belongs to the workspace and is
 * kept out of its settings files, since every developer has an environment of their own. The first environment also
 * becomes the default.
 */
export async function useEnvironment(dataverseUrl: string): Promise<void> {
    const config = vscode.workspace.getConfiguration('xpp');
    const before = selectedEnvironmentUrl();
    const perWorkspace = !!workspaceState && !!vscode.workspace.workspaceFolders?.length;
    if (perWorkspace) {
        await workspaceState!.update(WorkspaceEnvironmentKey, dataverseUrl);
    }
    if (!perWorkspace || !config.inspect<string>('environmentUrl')?.globalValue) {
        await config.update('environmentUrl', dataverseUrl, vscode.ConfigurationTarget.Global);
    }
    // A setting change fires through onDidChangeConfiguration; a workspace choice does not.
    if (perWorkspace && before !== dataverseUrl) {
        changed.fire();
    }
}

/** Returns this workspace to the default environment (xpp.environmentUrl). */
export async function useDefaultEnvironment(): Promise<void> {
    const before = selectedEnvironmentUrl();
    await workspaceState?.update(WorkspaceEnvironmentKey, undefined);
    if (before !== selectedEnvironmentUrl()) {
        changed.fire();
    }
}

// Many callers ask at once (status bar, trees, MCP); a short cache spares rereading every configuration.
const ActiveEnvironmentTtl = 5000;
let active: { url: string | undefined; configFile: string | undefined; time: number; environment: Promise<XppEnvironment> } | undefined;

/**
 * The metadata configuration of the selected environment: the one this workspace chose (Select Configuration), else
 * Visual Studio's CurrentMetadataConfig when it is one of the environment's, else the environment's own. Without a
 * selection, or when the selected environment has no configuration on this machine, the machine-wide one shared with
 * Visual Studio, or else the local AOS of a cloud-hosted or VHD environment.
 */
export function readActiveEnvironment(): Promise<XppEnvironment> {
    const url = selectedEnvironmentUrl();
    const configFile = selectedConfigFile();
    if (!active || active.url !== url || active.configFile !== configFile || Date.now() - active.time > ActiveEnvironmentTtl) {
        const entry = { url, configFile, time: Date.now(), environment: loadEnvironment(url, { localConfigFolder: storageFolder, configFile }) };
        entry.environment.catch(() => active === entry ? active = undefined : undefined);
        active = entry;
    }
    return active.environment;
}
