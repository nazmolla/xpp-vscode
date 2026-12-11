import * as vscode from 'vscode';
import * as core from './core';
import { withAbortSignal } from './coreHost';
import { selectedDataverse } from './dataverse';

/**
 * Deploy and database sync of the selected unified developer environment. The work is in @fno-studio/core (deploy.ts):
 * packages go up as built on this machine, through Dataverse, the way Visual Studio deploys them.
 */

export { builtPackages, moduleDefinition, packageVersion, zipName, zipPackage } from './core';
export type { DbSync, DeployPackage } from './core';

export async function deployPackages(packages: core.DeployPackage[], dbSync: core.DbSync, log: core.Log, progress?: core.Progress, token?: vscode.CancellationToken): Promise<void> {
    const dv = await selectedDataverse();
    await withAbortSignal(token, signal => core.deployPackages(dv, packages, dbSync, { log, progress, signal }));
}

/** Database sync of the environment (Full, or Module for the given modules), without a deploy. */
export async function syncUdeDatabase(mode: 'Full' | 'Module', modules: string[], log: core.Log, progress?: core.Progress, token?: vscode.CancellationToken): Promise<void> {
    const dv = await selectedDataverse();
    await withAbortSignal(token, signal => core.syncDatabase(dv, mode, modules, { log, progress, signal }));
}

/** xpp_environment_status: read-only READY/BUSY, state, running and recent deploy/sync operations of the selected environment. */
export function registerEnvironmentStatusTool(context: vscode.ExtensionContext): void {
    context.subscriptions.push(vscode.lm.registerTool<Record<string, never>>('xpp_environment_status', {
        prepareInvocation: () => ({ invocationMessage: 'Reading the environment status' }),
        invoke: async (_options, token) => {
            let text: string;
            try {
                const dv = await selectedDataverse();
                text = core.formatEnvironmentStatus(await withAbortSignal(token, signal => core.readEnvironmentStatus(dv, signal)));
            } catch (err) {
                text = `STATUS UNAVAILABLE: ${(err as Error).message}`;
            }
            return new vscode.LanguageModelToolResult([new vscode.LanguageModelTextPart(text)]);
        },
    }));
}
