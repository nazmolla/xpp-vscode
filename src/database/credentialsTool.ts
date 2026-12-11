import * as vscode from 'vscode';
import { publicAddress } from '../core';
import { readActiveEnvironment } from '../environment';
import { DatabaseAccess } from './connection';
import { SqlRole } from './credentials';

interface RequestCredentialsInput {
    reason: string;
    role?: SqlRole;
}

/**
 * xpp_request_database_credentials: just-in-time SQL credentials for the active unified environment, so xpp_query_data and
 * xpp_reconcile_data can run. The user confirms the reason and role; the credentials stay in VS Code's secret storage.
 */
export function registerCredentialsTool(context: vscode.ExtensionContext, access: DatabaseAccess): void {
    context.subscriptions.push(vscode.lm.registerTool<RequestCredentialsInput>('xpp_request_database_credentials', {
        prepareInvocation: async options => {
            const env = await readActiveEnvironment();
            const role = roleOf(options.input);
            const writer = role === 'Writer' ? '\n\n**Writer** can change data; changes made in SQL skip X++ business logic.' : '';
            return {
                invocationMessage: `Requesting ${role} database credentials for ${env.name}`,
                confirmationMessages: {
                    title: `Request ${role} database credentials for ${env.name}`,
                    message: new vscode.MarkdownString(`Reason (recorded with the request): ${options.input.reason ?? ''}\n\nAllowed address: this machine's public IPv4 address.${writer}`),
                },
            };
        },
        invoke: async options => {
            const reason = (options.input.reason ?? '').trim();
            if (reason.length < 5) {
                throw new Error('Give the reason for the access in a few words (it is recorded with the request).');
            }
            const env = await readActiveEnvironment();
            if (env.local) {
                return text(`${env.name}'s database is on this machine and uses Windows authentication: no credentials needed. Use xpp_query_data.`);
            }
            const addresses = await publicAddress();
            if (!addresses) {
                throw new Error('Could not find this machine\'s public IPv4 address. Ask the user to run "F&O Studio: Request Database Credentials" and enter it.');
            }
            const target = await access.requestWith({ reason, addresses, role: roleOf(options.input) });
            const until = target.credentials?.expiration ? ` until ${target.credentials.expiration}` : '';
            return text(`Database credentials (${target.credentials?.role}) for ${target.environment}${until}. xpp_query_data and xpp_reconcile_data can run now.`);
        },
    }));
}

function roleOf(input: RequestCredentialsInput): SqlRole {
    return input.role === 'Writer' ? 'Writer' : 'Reader';
}

function text(value: string): vscode.LanguageModelToolResult {
    return new vscode.LanguageModelToolResult([new vscode.LanguageModelTextPart(value)]);
}
