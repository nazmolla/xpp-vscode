import * as vscode from 'vscode';
import { accountHint, isAccountError, microsoftSession, signedInAccount, switchAccount, SwitchAccountAction } from './account';
import { checkUdeConnection, resolveDataverseUrl, TokenProvider, validateDataverseUrl } from './core';
import { orgName, selectedEnvironmentUrl, useEnvironment } from './environment';
import { showReportableError } from './reportProblem';

export { ClientAssets, getAssetDownloadUrl, httpFetch, normalizeDataverseUrl, readUdeEnvironment, resolveDataverseUrl, validateDataverseUrl } from './core';
export type { UdeEnvironment } from './core';

/** Access token for the Dataverse org, via VS Code's Microsoft account (optionally with a custom app registration). */
export async function getDataverseToken(dataverseUrl: string): Promise<string> {
    return (await microsoftSession(dataverseUrl, 'interactive'))!.accessToken;
}

/** The core's sign-in: VS Code's Microsoft account, interactive (may show a sign-in) or silent. */
export const dataverseTokens: TokenProvider = {
    getToken: (resource, { interactive }) => interactive ? getDataverseToken(resource) : getDataverseTokenSilently(resource),
};

/** The token when VS Code already has a session for the org; never shows a sign-in. */
export async function getDataverseTokenSilently(dataverseUrl: string): Promise<string | undefined> {
    return (await microsoftSession(dataverseUrl, 'silent'))?.accessToken;
}

/** F&O Studio: Check Environment Connection — sign in and run every read-only step of the setup. */
export async function checkEnvironmentConnection(log: vscode.OutputChannel, retryUrl?: string): Promise<void> {
    const input = retryUrl ?? await vscode.window.showInputBox({
        title: 'Dataverse environment URL',
        prompt: 'The Dataverse URL of your unified developer environment',
        placeHolder: 'https://yourorg.crm.dynamics.com',
        value: selectedEnvironmentUrl(),
        ignoreFocusOut: true,
        validateInput: validateDataverseUrl,
    });
    if (!input) {
        return;
    }
    log.show(true);
    let dataverseUrl: string;
    try {
        dataverseUrl = await resolveDataverseUrl(input);
    } catch (err) {
        vscode.window.showErrorMessage((err as Error).message);
        return;
    }
    log.appendLine(`--- Checking ${dataverseUrl}`);

    try {
        const ok = await checkUdeConnection(dataverseUrl, dataverseTokens, { line: line => log.appendLine(line) });
        log.appendLine(`Account: ${signedInAccount() ?? 'unknown'} (F&O Studio: Switch Account changes it).`);
        if (!ok) {
            return;
        }
        // A check is not a switch: only the first environment is selected by it.
        const selected = selectedEnvironmentUrl();
        if (!selected) {
            await useEnvironment(dataverseUrl);
        } else if (orgName(selected) !== orgName(dataverseUrl)
            && await vscode.window.showInformationMessage(`${orgName(dataverseUrl)} is reachable. This window works with ${orgName(selected)}.`, 'Use This Environment') === 'Use This Environment') {
            await useEnvironment(dataverseUrl);
        }
    } catch (err) {
        log.appendLine(`FAILED: ${(err as Error).message}${accountHint(err)}`);
        if (isAccountError(err)) {
            const choice = await vscode.window.showErrorMessage(`Environment check failed: ${(err as Error).message}${accountHint(err)}`, SwitchAccountAction, 'Show Log');
            if (choice === SwitchAccountAction && await switchAccount(dataverseUrl)) {
                await checkEnvironmentConnection(log, dataverseUrl);
            } else if (choice === 'Show Log') {
                log.show(true);
            }
            return;
        }
        showReportableError('checkEnvironment', err, 'Environment check failed: ');
    }
}
