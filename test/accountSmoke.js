// Smoke test of Switch Account in a real extension host, with VS Code's Microsoft sign-in replaced by a stub: a sign-in
// with the wrong account fails, the error offers Use Another Account, the account picker is shown (clearSessionPreference)
// and the check runs again with the new account. Nothing is signed in and no environment is changed.
// Run: node scripts/run-smoke.js accountSmoke; results go to XPP_SMOKE_OUT (default %TEMP%\xpp-account.json).
const vscode = require('vscode');
const fs = require('fs');
const os = require('os');
const path = require('path');

const FakeUrl = 'https://xvsfake.crm.dynamics.com';
const WrongTenant = 'AADSTS50020: User account \'wrong@other.example\' from identity provider does not exist in tenant \'Contoso\'.';

async function run() {
    const results = {};
    const out = process.env.XPP_SMOKE_OUT || path.join(os.tmpdir(), 'xpp-account.json');
    const save = () => fs.writeFileSync(out, JSON.stringify(results, null, 2));
    const check = async (name, fn) => {
        try { results[name] = { ok: true, value: await fn() }; }
        catch (err) { results[name] = { ok: false, error: String(err && err.stack || err) }; }
        save();
    };
    const assert = (condition, message) => { if (!condition) throw new Error(message); };

    const w = vscode.window;
    const original = { getSession: vscode.authentication.getSession, info: w.showInformationMessage, error: w.showErrorMessage, input: w.showInputBox };
    const calls = [];
    const messages = [];
    let chosen;
    let answerError;
    const session = label => ({ id: label, accessToken: 'fake-token', account: { id: label, label }, scopes: [] });
    vscode.authentication.getSession = async (provider, scopes, options = {}) => {
        calls.push({ provider, scopes, options });
        if (options.clearSessionPreference) {
            chosen = 'right@contoso.example';
            return session(chosen);
        }
        if (options.silent) {
            return chosen ? session(chosen) : undefined;
        }
        if (!chosen) {
            throw new Error(WrongTenant);
        }
        return session(chosen);
    };
    w.showInformationMessage = async (message, ...items) => { messages.push({ kind: 'info', message, items }); return undefined; };
    w.showErrorMessage = async (message, ...items) => {
        messages.push({ kind: 'error', message, items });
        const answer = answerError;
        answerError = undefined;
        return answer;
    };
    w.showInputBox = async () => FakeUrl;

    try {
        await vscode.extensions.getExtension('MNazmi.xpp-vscode').activate();

        await check('wrongAccountOffersSwitchAndRetries', async () => {
            answerError = 'Use Another Account';
            await vscode.commands.executeCommand('xpp.checkEnvironment');
            const first = messages.find(m => m.kind === 'error');
            assert(first && first.items.includes('Use Another Account'), `the failure offers Use Another Account: ${JSON.stringify(first)}`);
            const interactive = calls.filter(c => !c.options.silent);
            assert(interactive.length >= 3, `sign-in, account picker, sign-in again: ${JSON.stringify(interactive.map(c => c.options))}`);
            assert(interactive[1].options.clearSessionPreference && interactive[1].options.createIfNone, 'the account picker clears the remembered account');
            assert(interactive[1].scopes[0] === `${FakeUrl}/.default`, `the picker signs in to the environment: ${interactive[1].scopes[0]}`);
            assert(!interactive[2].options.clearSessionPreference, 'the retry uses the chosen account');
            const info = messages.find(m => m.kind === 'info' && /right@contoso\.example/.test(m.message));
            assert(info, `the new account is named: ${JSON.stringify(messages)}`);
            return messages.map(m => `${m.kind}: ${String(m.message).slice(0, 120)}`);
        });

        await check('switchAccountCommand', async () => {
            calls.length = 0;
            messages.length = 0;
            const switched = await vscode.commands.executeCommand('xpp.switchAccount', FakeUrl);
            assert(switched === true, 'Switch Account reports the choice');
            assert(calls.length === 1 && calls[0].options.clearSessionPreference, `one account picker: ${JSON.stringify(calls.map(c => c.options))}`);
            return messages.map(m => m.message);
        });
    } finally {
        vscode.authentication.getSession = original.getSession;
        w.showInformationMessage = original.info;
        w.showErrorMessage = original.error;
        w.showInputBox = original.input;
    }
    results.finished = true;
    save();
}

module.exports = { run };
