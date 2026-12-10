// The Microsoft account F&O Studio signs in with. VS Code remembers the account an extension chose and reuses it
// silently, so a wrong first choice needs a way back: Switch Account clears that preference and shows the account picker.
import * as vscode from 'vscode';
import { resolveDataverseUrl, validateDataverseUrl } from './core';
import { selectedEnvironmentUrl } from './environment';

export const SwitchAccountAction = 'Use Another Account';

let account: string | undefined;
let lastResource: string | undefined;
const accountChanged = new vscode.EventEmitter<string | undefined>();
export const onDidChangeAccount = accountChanged.event;

/** The account of the last sign-in in this window, when there was one. */
export function signedInAccount(): string | undefined {
    return account;
}

function remember(session: vscode.AuthenticationSession | undefined): void {
    const label = session?.account.label;
    if (label !== account) {
        account = label;
        accountChanged.fire(account);
    }
}

function scopes(resource: string): string[] {
    const result = [`${resource}/.default`];
    const clientId = vscode.workspace.getConfiguration('xpp').get<string>('auth.clientId');
    if (clientId) {
        result.push(`VSCODE_CLIENT_ID:${clientId}`);
    }
    return result;
}

/** A session for a resource (Dataverse org); `choose` drops the remembered account so VS Code shows the account picker. */
export async function microsoftSession(resource: string, mode: 'interactive' | 'silent' | 'choose'): Promise<vscode.AuthenticationSession | undefined> {
    const options: vscode.AuthenticationGetSessionOptions = mode === 'silent' ? { silent: true }
        : mode === 'choose' ? { clearSessionPreference: true, createIfNone: true } : { createIfNone: true };
    const session = mode === 'silent'
        ? await vscode.authentication.getSession('microsoft', scopes(resource), options).then(s => s, () => undefined)
        : await vscode.authentication.getSession('microsoft', scopes(resource), options);
    lastResource = resource;
    if (session || mode !== 'silent') {
        remember(session);
    }
    return session;
}

/** Whether an error looks like the signed-in account has no access (wrong account or tenant, cancelled sign-in). */
export function isAccountError(error: unknown): boolean {
    const message = error instanceof Error ? error.message : String(error);
    return /returned 40[13]\b|not a member of the organi[sz]ation|not signed in|AADSTS\d+|unauthori[sz]ed|forbidden|access (is )?denied|user (is )?disabled|does not have (any )?(privilege|permission|security role)|did not consent/i
        .test(message);
}

/**
 * F&O Studio: Switch Account — shows VS Code's account picker (existing accounts and "sign in to another account") and
 * makes the choice the account F&O Studio uses from now on. True when an account was chosen.
 */
export async function switchAccount(dataverseUrl?: string): Promise<boolean> {
    let url = typeof dataverseUrl === 'string' && dataverseUrl ? dataverseUrl : selectedEnvironmentUrl() ?? lastResource;
    if (!url) {
        url = await vscode.window.showInputBox({
            title: 'Switch account',
            prompt: 'The Dataverse URL of the environment to sign in to',
            placeHolder: 'https://yourorg.crm.dynamics.com',
            ignoreFocusOut: true,
            validateInput: validateDataverseUrl,
        });
        if (!url) {
            return false;
        }
    }
    const resource = await resolveDataverseUrl(url);
    const before = account;
    const session = await microsoftSession(resource, 'choose');
    if (!session) {
        return false;
    }
    void vscode.window.showInformationMessage(before && before !== session.account.label
        ? `F&O Studio now signs in as ${session.account.label} (was ${before}).`
        : `F&O Studio signs in as ${session.account.label}.`);
    return true;
}

/** For an error message: which account was used, when the error looks like an account problem. */
export function accountHint(error: unknown): string {
    return account && isAccountError(error) ? ` (signed in as ${account})` : '';
}

/** Keeps the account shown in the status bar current when the user signs in or out in VS Code's Accounts menu. */
export function trackAccount(): vscode.Disposable {
    return vscode.authentication.onDidChangeSessions(e => {
        if (e.provider.id === 'microsoft' && lastResource) {
            void microsoftSession(lastResource, 'silent').then(session => {
                if (!session) {
                    remember(undefined);
                }
            });
        }
    });
}
