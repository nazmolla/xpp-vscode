import * as vscode from 'vscode';
import { checkPrerequisites, installPrerequisites, PrerequisiteStatus } from './core';
import { withAbortSignal } from './coreHost';

function serverExe(context: vscode.ExtensionContext): string {
    return context.asAbsolutePath('server/bin/XppVsCode.Server.exe');
}

function describe(p: PrerequisiteStatus): string {
    const size = p.downloadMb ? `, about ${p.downloadMb} MB download` : '';
    return p.fix === 'install' ? `• ${p.label}: ${p.detail.toLowerCase()} (F&O Studio installs it${size})`
        : p.fix === 'start' ? `• ${p.label}: ${p.detail} (F&O Studio starts it)`
            : `• ${p.label}: ${p.detail}`;
}

/**
 * Checks everything Connect to Environment needs. When something is missing that F&O Studio can install or start, it
 * asks once, then downloads Microsoft's installers and runs them (Windows asks for administrator permission). Returns
 * false when something is still missing; interactive: also reports when everything is there.
 */
export async function ensurePrerequisites(context: vscode.ExtensionContext, log: vscode.OutputChannel, interactive = false): Promise<boolean> {
    const check = () => checkPrerequisites({ serverExe: serverExe(context) });
    let status = await vscode.window.withProgress({ location: vscode.ProgressLocation.Window, title: 'Checking prerequisites' }, check);
    log.appendLine(`${new Date().toLocaleTimeString()} Prerequisites:`);
    status.forEach(p => log.appendLine(`   ${p.ok ? 'OK     ' : 'MISSING'} ${p.label}: ${p.detail}`));
    let missing = status.filter(p => !p.ok);
    if (!missing.length) {
        if (interactive) {
            vscode.window.showInformationMessage('Everything F&O Studio needs is on this machine.');
        }
        return true;
    }
    const manual = missing.filter(p => !p.fix);
    if (manual.length) {
        vscode.window.showErrorMessage(`This machine can't be set up yet:\n${missing.map(describe).join('\n')}`, { modal: true });
        return false;
    }
    const installs = missing.some(p => p.fix === 'install');
    for (;;) {
        const choice = await vscode.window.showWarningMessage(
            installs ? 'F&O Studio needs a few things on this machine first' : 'SQL Server Express LocalDB is not running',
            {
                modal: true,
                detail: `${missing.map(describe).join('\n')}\n\n`
                    + (installs ? 'F&O Studio downloads them from Microsoft and installs them; Windows asks for administrator permission. '
                        + 'By installing you accept Microsoft\'s licence terms for them.' : 'F&O Studio creates and starts your MSSQLLocalDB instance.'),
            },
            installs ? 'Install' : 'Start', ...installs ? ['View Licence Terms'] : []);
        if (choice === 'View Licence Terms') {
            for (const url of new Set(missing.map(p => p.infoUrl).filter((u): u is string => !!u))) {
                await vscode.env.openExternal(vscode.Uri.parse(url));
            }
            continue;
        }
        if (!choice) {
            return false;
        }
        break;
    }
    try {
        const { restartNeeded } = await vscode.window.withProgress(
            { location: vscode.ProgressLocation.Notification, title: 'F&O Studio prerequisites', cancellable: true },
            (progress, token) => withAbortSignal(token, signal => installPrerequisites(missing, {
                serverExe: serverExe(context),
                signal,
                progress: { report: message => { log.appendLine(`${new Date().toLocaleTimeString()} ${message}`); progress.report({ message }); } },
            })));
        if (restartNeeded) {
            vscode.window.showWarningMessage('Prerequisites installed. Restart Windows, then run Connect to Environment again.', { modal: true });
            return false;
        }
        status = await check();
        missing = status.filter(p => !p.ok);
        if (missing.length) {
            throw new Error(`Still missing after installing:\n${missing.map(describe).join('\n')}`);
        }
        log.appendLine(`${new Date().toLocaleTimeString()} Prerequisites installed.`);
        if (interactive) {
            vscode.window.showInformationMessage('Prerequisites installed. Everything F&O Studio needs is on this machine.');
        }
        return true;
    } catch (err) {
        const message = (err as Error).message;
        log.appendLine(`${new Date().toLocaleTimeString()} FAILED: ${message}`);
        const pick = await vscode.window.showErrorMessage(`Installing prerequisites failed: ${message}`, 'Retry', 'Show Log');
        if (pick === 'Retry') {
            return ensurePrerequisites(context, log, interactive);
        }
        if (pick === 'Show Log') {
            log.show(true);
        }
        return false;
    }
}
