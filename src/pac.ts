import { exec, execFile } from 'child_process';
import { promises as fs } from 'fs';
import * as path from 'path';
import * as vscode from 'vscode';
import { DeployState } from './deployState';
import { packageOf } from './build';
import { prepareProjectReferences } from './dotnetReferences';
import { convertPackagePdbs } from './portablePdb';
import { orgName, readActiveEnvironment, selectedEnvironmentUrl, XppEnvironment } from './environment';
import { readProject } from './project';
import { builtPackages, DbSync, DeployPackage, deployPackages, syncUdeDatabase } from './udeDeploy';

/**
 * Deploy and database sync for unified developer environments, as Visual Studio does them: the packages built on this
 * machine go to the environment through Dataverse (udeDeploy.ts). The Power Platform CLI commands (sign in, initialize
 * a pac solution) stay for those who deploy with pac themselves. Cloud-hosted and VHD environments have their own AOS
 * and database: no deploy, and the database is synchronized with SyncEngine.
 */
export class PacCommands {
    /** pdb2pdb: the shipped Pdb2Pdb.exe, to convert the PDBs of referenced assemblies refreshed before a deploy. */
    constructor(private readonly pdb2pdb?: string) { }
    async initSolution(): Promise<void> {
        if (await this.local()) {
            return;
        }
        const root = this.workspaceRoot();
        const project = await readProject();
        const model = await vscode.window.showInputBox({ title: 'Model(s) for the deployment solution', value: project?.model ?? '', prompt: 'Comma-separated model names' });
        if (!root || !model) {
            return;
        }
        await this.run('Initialize erp solution', ['package', 'init', '--package-type', 'erp', '--model', model, '--outputDirectory', root]);
    }

    /** One named profile per environment, so environments in other tenants keep their own account. */
    async signIn(): Promise<void> {
        if (await this.local()) {
            return;
        }
        const url = selectedEnvironmentUrl()
            || await vscode.window.showInputBox({ title: 'Dataverse environment URL', placeHolder: 'https://yourorg.crm.dynamics.com' });
        if (!url) {
            return;
        }
        if (await this.selectProfile(url)) {
            const choice = await vscode.window.showInformationMessage(`pac uses its profile ${profileName(url)} for ${orgName(url)}.`, 'Sign In Again');
            if (choice !== 'Sign In Again') {
                return;
            }
            await this.run('Remove profile', ['auth', 'delete', '--name', profileName(url)]);
        }
        await this.run('Sign in', ['auth', 'create', '--name', profileName(url), '--environment', url]);
    }

    /**
     * Deploys the packages as built on this machine, as Visual Studio does (no recompile, so the debugger finds the build's
     * symbols). Returns the deployed models, or undefined when nothing was deployed. dbSync skips the questions (tasks).
     */
    async deploy(options?: { dbSync?: string }): Promise<string[] | undefined> {
        if (await this.local()) {
            return undefined;
        }
        const env = await readActiveEnvironment();
        const built = await builtPackages(env.modelStoreFolder);
        if (!built.length) {
            throw new Error(`Nothing to deploy: no package in ${env.modelStoreFolder} has been built. Build your model first.`);
        }
        const project = await readProject().catch(() => undefined);
        const projectPackage = project?.model ? (await packageOf(env.modelStoreFolder, project.model)).toLowerCase() : undefined;
        let packages: DeployPackage[];
        if (options?.dbSync !== undefined) {
            packages = built.filter(p => p.name.toLowerCase() === projectPackage);
            if (!packages.length) {
                throw new Error(project?.model ? `The package of ${project.model} has not been built.` : 'Open a D365FO project first: the task deploys the package of its model.');
            }
        } else {
            const picked = await vscode.window.showQuickPick(
                built.map(p => ({ label: p.name, description: p.folder, picked: p.name.toLowerCase() === projectPackage, pkg: p })),
                { title: 'Packages to deploy (as built on this machine)', canPickMany: true });
            if (!picked?.length) {
                return undefined;
            }
            packages = picked.map(p => p.pkg);
        }
        const sync = normalizeDbSync(options?.dbSync) ?? (await vscode.window.showQuickPick([
            { label: 'None' as DbSync, description: 'No database sync' },
            { label: 'Module' as DbSync, description: `Synchronize ${packages.map(p => p.name).join(', ')} (runs as a full sync on UDEs for now)` },
            { label: 'Full' as DbSync, description: 'Synchronize the whole database (slow)' },
        ], { title: 'Database sync after deploy' }))?.label;
        if (!sync) {
            return undefined;
        }
        const output = this.output();
        output.show(true);
        const projectPackageFolder = project ? packages.find(p => p.name.toLowerCase() === projectPackage)?.folder : undefined;
        output.appendLine(`Deploying ${packages.map(p => p.name).join(', ')} to ${selectedEnvironmentUrl() ?? 'the selected environment'} (database sync: ${sync})…`);
        await vscode.window.withProgress(
            { location: vscode.ProgressLocation.Notification, title: `Deploying ${packages.map(p => p.name).join(', ')}`, cancellable: true },
            async (progress, token) => {
                // The package carries the C# projects and assemblies the X++ project references, as built now (Visual Studio copies them at build).
                if (project && projectPackageFolder && !await prepareProjectReferences({
                    projectFile: project.file,
                    packageFolder: projectPackageFolder,
                    platformBin: env.binDirectory,
                    msbuildPath: vscode.workspace.getConfiguration('xpp').get<string>('build.msbuildPath') || undefined,
                    log: line => output.appendLine(line),
                    token,
                })) {
                    throw new Error('Deploy stopped: building or copying the projects and assemblies the X++ project references failed. See the X++ deploy output.');
                }
                if (projectPackageFolder && this.pdb2pdb) {
                    // The UDE debugger reads portable PDBs only, as after a build.
                    const converted = await convertPackagePdbs(this.pdb2pdb, path.join(projectPackageFolder, 'bin'));
                    converted.failed.forEach(f => output.appendLine(`Warning: ${path.basename(f.file)} was not converted to a portable PDB: ${f.error}`));
                }
                await deployPackages(packages, sync, { line: line => output.appendLine(line) }, { report: message => progress.report({ message }) }, token);
            });
        output.appendLine('Deployed.');
        vscode.window.showInformationMessage(`Deployed ${packages.map(p => p.name).join(', ')}.`);
        return modelsOf(packages);
    }

    /** mode and modules skip the questions (tasks). */
    async syncDatabase(options?: { mode?: string; modules?: string }): Promise<void> {
        const env = await readActiveEnvironment().catch(() => undefined);
        if (env?.local) {
            await this.syncLocalDatabase(env);
            return;
        }
        const mode = options?.mode ?? await vscode.window.showQuickPick(['Full', 'Module'], { title: 'Database synchronization' });
        if (mode !== 'Full' && mode !== 'Module') {
            return;
        }
        let modules: string[] = [];
        if (mode === 'Module') {
            const project = await readProject().catch(() => undefined);
            const value = options?.modules ?? (options?.mode ? project?.model : undefined)
                ?? await vscode.window.showInputBox({ title: 'Modules to synchronize', value: project?.model ?? '' });
            if (!value) {
                return;
            }
            modules = value.split(',').map(m => m.trim()).filter(Boolean);
        }
        const output = this.output();
        output.show(true);
        output.appendLine(`Synchronizing the database (${mode}${modules.length ? `: ${modules.join(', ')}` : ''})…`);
        await vscode.window.withProgress(
            { location: vscode.ProgressLocation.Notification, title: 'Synchronizing the database', cancellable: true },
            (progress, token) => syncUdeDatabase(mode, modules, { line: line => output.appendLine(line) }, { report: message => progress.report({ message }) }, token));
        output.appendLine('Database synchronized.');
    }

    /**
     * What xpp_deploy will do for this input, resolved the same way the run resolves it, so the confirmation the user
     * approves describes exactly what runs. Throws when the input can't run.
     */
    async planForAgent(input: DeployToolInput): Promise<AgentDeployPlan> {
        const env = await readActiveEnvironment();
        const sync: DbSync = normalizeDbSync(input.dbSync ?? 'Module') ?? 'Module';
        if (input.syncOnly && sync === 'None') {
            throw new Error('syncOnly needs dbSync "Module" or "Full".');
        }
        if (env.local) {
            // A local AOS runs packages from disk; its database sync is always SyncEngine's full sync.
            return { env, kind: input.syncOnly || sync !== 'None' ? 'localSync' : 'localNothing', sync, packages: [], modules: [] };
        }
        const project = await readProject().catch(() => undefined);
        const requested = (input.models ?? []).map(m => m.trim()).filter(Boolean);
        if (input.syncOnly) {
            const mode: DbSync = sync === 'Full' ? 'Full' : 'Module';
            let modules: string[] = [];
            if (mode === 'Module') {
                const rawNames = requested.length ? requested : (project?.model ? [project.model] : []);
                if (!rawNames.length) {
                    throw new Error('Pass models (or open a D365FO project) for Module database synchronization, or pass dbSync="Full".');
                }
                const resolved = new Set<string>();
                for (const name of rawNames) {
                    resolved.add(await packageOf(env.modelStoreFolder, name));
                }
                modules = [...resolved];
            }
            return { env, kind: 'udeSync', sync: mode, packages: [], modules };
        }
        return { env, kind: 'udeDeploy', sync, packages: await this.selectPackages(env, project, requested), modules: [], project };
    }

    private async selectPackages(env: XppEnvironment, project: Awaited<ReturnType<typeof readProject>> | undefined, requested: string[]): Promise<DeployPackage[]> {
        const built = await builtPackages(env.modelStoreFolder);
        if (!built.length) {
            throw new Error(`Nothing to deploy: no package in ${env.modelStoreFolder} has been built yet. Run xpp_build first.`);
        }
        if (requested.length) {
            const wantedNames = new Set<string>();
            for (const name of requested) {
                wantedNames.add((await packageOf(env.modelStoreFolder, name)).toLowerCase());
                wantedNames.add(name.toLowerCase());
            }
            const packages = built.filter(p => wantedNames.has(p.name.toLowerCase()));
            if (!packages.length) {
                throw new Error(`Requested model/package (${requested.join(', ')}) has not been built in ${env.modelStoreFolder}. Built packages: ${built.map(b => b.name).join(', ')}. Run xpp_build first.`);
            }
            // Check if any requested model resolved to an unbuilt package.
            for (const name of requested.filter(n => !packages.some(p => p.name.toLowerCase() === n.toLowerCase()))) {
                const pkgName = await packageOf(env.modelStoreFolder, name);
                if (!packages.some(p => p.name.toLowerCase() === pkgName.toLowerCase())) {
                    throw new Error(`Package '${pkgName}' (for model '${name}') has not been built yet. Run xpp_build on '${name}' first.`);
                }
            }
            return packages;
        }
        if (project?.model) {
            const projectPackage = (await packageOf(env.modelStoreFolder, project.model)).toLowerCase();
            const packages = built.filter(p => p.name.toLowerCase() === projectPackage);
            if (!packages.length) {
                throw new Error(`Package '${projectPackage}' (for active project model '${project.model}') has not been built yet. Run xpp_build first.`);
            }
            return packages;
        }
        if (built.length === 1) {
            return built;
        }
        throw new Error(`Multiple built packages exist (${built.map(b => b.name).join(', ')}) and no D365FO project is active. Pass models=[...] to specify which to deploy.`);
    }

    /** Non-interactive deploy and/or database sync for the xpp_deploy agent tool (after user confirmation of the same plan). */
    async deployForAgent(input: DeployToolInput, deployState: DeployState, token?: vscode.CancellationToken): Promise<string> {
        const started = Date.now();
        const plan = await this.planForAgent(input);
        const { env, sync } = plan;
        const output = this.output();
        const logLine = (line: string) => output.appendLine(line);

        if (plan.kind === 'localSync') {
            await this.syncLocalDatabase(env);
            return 'Local AOS environment: packages run directly from disk after xpp_build; local database fully synchronized with SyncEngine (fullall).';
        }
        if (plan.kind === 'localNothing') {
            return 'Local AOS environment: packages run directly from disk once built with xpp_build (no cloud upload needed).';
        }

        if (plan.kind === 'udeSync') {
            const mode = sync === 'Full' ? 'Full' : 'Module';
            const modules = plan.modules;
            const target = selectedEnvironmentUrl() ?? 'the selected unified developer environment';
            logLine(`Synchronizing database on ${target} (${mode}${modules.length ? `: ${modules.join(', ')}` : ''})…`);
            await vscode.window.withProgress(
                { location: vscode.ProgressLocation.Notification, title: `Synchronizing database (${mode})`, cancellable: true },
                (progress, uiToken) => syncUdeDatabase(mode, modules, { line: logLine }, { report: message => progress.report({ message }) }, token ?? uiToken));
            const elapsed = Math.round((Date.now() - started) / 1000);
            const summary = `DATABASE SYNC SUCCEEDED (${mode}${modules.length ? `: ${modules.join(', ')}` : ''}) on ${target} in ${elapsed}s.`;
            logLine(summary);
            return summary;
        }

        const packages = plan.packages;
        const project = plan.project;
        const projectPackageName = project?.model ? (await packageOf(env.modelStoreFolder, project.model)).toLowerCase() : undefined;
        const projectPackageFolder = project ? packages.find(p => p.name.toLowerCase() === projectPackageName)?.folder : undefined;
        const target = selectedEnvironmentUrl() ?? 'the selected unified developer environment';
        logLine(`Deploying ${packages.map(p => p.name).join(', ')} to ${target} (database sync: ${sync})…`);

        await vscode.window.withProgress(
            { location: vscode.ProgressLocation.Notification, title: `Deploying ${packages.map(p => p.name).join(', ')}`, cancellable: true },
            async (progress, uiToken) => {
                const effectiveToken = token ?? uiToken;
                if (project && projectPackageFolder && !await prepareProjectReferences({
                    projectFile: project.file,
                    packageFolder: projectPackageFolder,
                    platformBin: env.binDirectory,
                    msbuildPath: vscode.workspace.getConfiguration('xpp').get<string>('build.msbuildPath') || undefined,
                    log: logLine,
                    token: effectiveToken,
                })) {
                    throw new Error('Deploy stopped: building or copying the C# projects and assemblies referenced by the X++ project failed.');
                }
                if (this.pdb2pdb) {
                    for (const pkg of packages) {
                        const converted = await convertPackagePdbs(this.pdb2pdb, path.join(pkg.folder, 'bin'));
                        converted.failed.forEach(f => logLine(`Warning: ${path.basename(f.file)} was not converted to a portable PDB: ${f.error}`));
                    }
                }
                await deployPackages(packages, sync, { line: logLine }, { report: message => progress.report({ message }) }, effectiveToken);
            });

        const deployedModels = await modelsOf(packages);
        if (deployedModels.length) {
            await deployState.deployed(deployedModels);
        }
        const elapsed = Math.round((Date.now() - started) / 1000);
        const summary = `DEPLOY SUCCEEDED: deployed package(s) ${packages.map(p => p.name).join(', ')} (models: ${deployedModels.join(', ')}) to ${target} with database sync '${sync}' in ${elapsed}s.`;
        logLine(summary);
        return summary;
    }

    private channel?: vscode.OutputChannel;

    private output(): vscode.OutputChannel {
        return this.channel ??= vscode.window.createOutputChannel('X++ Deploy');
    }

    /** Full synchronization of the local business database, as the metadata server's build does. */
    private async syncLocalDatabase(env: XppEnvironment): Promise<void> {
        const connection = `Data Source=${env.databaseServer ?? 'localhost'};Initial Catalog=${env.businessDatabaseName ?? 'AxDB'};Integrated Security=True;Enlist=True;Application Name=SyncEngine`;
        const syncEngine = path.join(env.binDirectory, 'SyncEngine.exe');
        // No shell, so the connection string reaches SyncEngine as one argument.
        await this.runTask('Synchronize database', new vscode.ProcessExecution(syncEngine, [
            '-syncmode=fullall',
            `-metadatabinaries=${env.frameworkDirectory}`,
            `-connect=${connection}`,
            '-fallbacktonative=False',
        ]), exitCode => `SyncEngine failed (exit ${exitCode}). It needs VS Code running as administrator; see the terminal output.`);
    }

    /** Tells the user that deploying does not apply to a cloud-hosted or VHD environment. */
    private async local(): Promise<boolean> {
        const local = !!(await readActiveEnvironment().catch(() => undefined))?.local;
        if (local) {
            vscode.window.showInformationMessage('This is a cloud-hosted or VHD environment: your models run on the local AOS once they are built, so there is nothing to deploy.');
        }
        return local;
    }

    /** Makes the environment's profile from Sign In active. */
    private selectProfile(url: string): Promise<boolean> {
        const pac = this.pac();
        const args = ['auth', 'select', '--name', profileName(url)];
        const options = { windowsHide: true, timeout: 60_000 };
        return new Promise(resolve => pac === 'pac' || /\.(cmd|bat)$/i.test(pac)
            // pac from PATH may be a .cmd shim, which needs a shell; pac() has no quotes and the name is a host name ([a-z0-9-]).
            ? exec(`"${pac}" ${args.join(' ')}`, options, err => resolve(!err))
            : execFile(pac, args, options, err => resolve(!err)));
    }

    private pac(): string {
        const configured = vscode.workspace.getConfiguration('xpp').get<string>('pacPath') || 'pac';
        return configured.includes('"') ? 'pac' : configured;
    }

    private workspaceRoot(): string | undefined {
        const root = vscode.workspace.workspaceFolders?.[0]?.uri.fsPath;
        if (!root) {
            vscode.window.showErrorMessage('Open a workspace folder first.');
        }
        return root;
    }

    /** Runs pac (a .cmd, so through a shell) as a visible task. */
    private run(name: string, args: string[]): Promise<void> {
        return this.runTask(name, new vscode.ShellExecution(this.pac(), args), exitCode =>
            `pac ${args.slice(0, 2).join(' ')} failed (exit ${exitCode}). Is the Power Platform CLI installed and signed in? See the terminal output.`);
    }

    /** Runs a visible task and resolves when it finishes; rejects on a non-zero exit. */
    private async runTask(name: string, execution: vscode.ShellExecution | vscode.ProcessExecution, failure: (exitCode: number | undefined) => string): Promise<void> {
        const task = new vscode.Task({ type: 'xpp', task: name }, vscode.TaskScope.Workspace, name, 'X++', execution);
        task.presentationOptions = { reveal: vscode.TaskRevealKind.Always, panel: vscode.TaskPanelKind.Shared, clear: false };
        const running = await vscode.tasks.executeTask(task);
        const exitCode = await new Promise<number | undefined>(resolve => {
            const listener = vscode.tasks.onDidEndTaskProcess(e => {
                if (e.execution === running) {
                    listener.dispose();
                    resolve(e.exitCode);
                }
            });
        });
        if (exitCode !== 0) {
            throw new Error(failure(exitCode));
        }
    }
}

/** pac profile names are at most 30 characters. */
function profileName(url: string): string {
    return orgName(url).slice(0, 30);
}


function normalizeDbSync(value: string | undefined): DbSync | undefined {
    if (value === undefined) {
        return undefined;
    }
    // Incremental needed an argument file with pac; the closest sync for the deployed packages is Module.
    return value === 'Full' ? 'Full' : value === 'None' ? 'None' : 'Module';
}

/** The models in deployed packages (their descriptors), so the deploy state of each model is updated. */
async function modelsOf(packages: DeployPackage[]): Promise<string[]> {
    const models: string[] = [];
    for (const pkg of packages) {
        const descriptors = await fs.readdir(path.join(pkg.folder, 'Descriptor')).catch(() => [] as string[]);
        const names = descriptors.filter(f => f.toLowerCase().endsWith('.xml')).map(f => f.slice(0, -4));
        models.push(...(names.length ? names : [pkg.name]));
    }
    return models;
}

export interface DeployToolInput {
    models?: string[];
    dbSync?: 'Module' | 'None' | 'Full';
    syncOnly?: boolean;
}

export interface AgentDeployPlan {
    env: XppEnvironment;
    kind: 'localSync' | 'localNothing' | 'udeSync' | 'udeDeploy';
    sync: DbSync;
    packages: DeployPackage[];
    modules: string[];
    project?: Awaited<ReturnType<typeof readProject>>;
}

/** The confirmation of an xpp_deploy call: describes the resolved plan, or nothing to confirm when nothing will run. */
export function describeDeployPlan(plan: AgentDeployPlan, target: string): { invocationMessage: string; confirmationMessages?: { title: string; message: string } } {
    switch (plan.kind) {
        case 'localNothing':
            return { invocationMessage: 'Local AOS environment: nothing to deploy' };
        case 'localSync':
            return {
                invocationMessage: 'Synchronizing the local database (SyncEngine full sync)',
                confirmationMessages: {
                    title: 'Synchronize the local D365FO database',
                    message: `This is a local AOS environment: nothing is uploaded. Run a full database synchronization (SyncEngine -syncmode=fullall) of ${plan.env.businessDatabaseName ?? 'AxDB'}? It needs VS Code running as administrator.`,
                },
            };
        case 'udeSync': {
            const scope = plan.sync === 'Full' ? 'all modules' : plan.modules.join(', ');
            return {
                invocationMessage: `Synchronizing database (${plan.sync}: ${scope}) on ${target}`,
                confirmationMessages: { title: 'Synchronize D365FO database on the environment', message: `Run ${plan.sync} database synchronization of ${scope} on ${target}?` },
            };
        }
        case 'udeDeploy': {
            const names = plan.packages.map(p => p.name).join(', ');
            return {
                invocationMessage: `Deploying ${names} to ${target} (database sync: ${plan.sync})`,
                confirmationMessages: { title: 'Deploy X++ package(s) to the environment', message: `Upload the locally built package(s) ${names} to ${target} and run database sync '${plan.sync}'?` },
            };
        }
    }
}

/** xpp_deploy: deploys locally built custom packages and/or synchronizes the database on the connected unified developer environment. */
export function registerDeployTool(context: vscode.ExtensionContext, pac: PacCommands, deployState: DeployState): void {
    context.subscriptions.push(vscode.lm.registerTool<DeployToolInput>('xpp_deploy', {
        prepareInvocation: async options => {
            const target = selectedEnvironmentUrl() ?? 'the connected unified developer environment';
            try {
                return describeDeployPlan(await pac.planForAgent(options.input ?? {}), target);
            } catch (err) {
                // Nothing runs: invoke reports the same error.
                return { invocationMessage: `xpp_deploy can't run: ${(err as Error).message}` };
            }
        },
        invoke: async (options, token) => {
            try {
                const summary = await pac.deployForAgent(options.input ?? {}, deployState, token);
                return new vscode.LanguageModelToolResult([new vscode.LanguageModelTextPart(summary)]);
            } catch (err) {
                return new vscode.LanguageModelToolResult([new vscode.LanguageModelTextPart(`DEPLOY FAILED: ${(err as Error).message}`)]);
            }
        },
    }));
}
