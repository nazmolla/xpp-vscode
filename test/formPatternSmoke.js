// Smoke test of form patterns as templates in a real extension host: New Form from Pattern with scripted answers (model testcust,
// SimpleList, table XvsDemoGroup, the preselected fields), then Apply Form Pattern on the new form, which must find nothing missing.
// node test/runInDownloadedCode.js test/formPatternSmoke.js; results go to XPP_SMOKE_OUT (default %TEMP%\xpp-formpattern.json).
const vscode = require('vscode');
const fs = require('fs');
const os = require('os');
const path = require('path');
const { execSync, spawn } = require('child_process');

const sleep = ms => new Promise(r => setTimeout(r, ms));
const Form = 'XvsSmokePatForm';

/** Runs one bridge action on a short-lived server (cleanup outside the extension). */
function bridge(exe, config, action, body) {
    return new Promise(resolve => {
        const child = spawn(exe, ['--config', config], { windowsHide: true });
        const timer = setTimeout(() => { child.kill(); resolve(undefined); }, 180000);
        let buf = '';
        child.stdout.on('data', d => {
            buf += d;
            for (const line of buf.split('\n').slice(0, -1)) {
                const m = line.trim() && JSON.parse(line);
                if (m && m.id === 2) { clearTimeout(timer); child.kill(); resolve(m.result); }
            }
            buf = buf.split('\n').pop();
        });
        child.stdin.write(JSON.stringify({ jsonrpc: '2.0', id: 1, method: 'initialize', params: {} }) + '\n');
        child.stdin.write(JSON.stringify({ jsonrpc: '2.0', id: 2, method: 'xpp/bridge', params: { action, body } }) + '\n');
    });
}

async function run() {
    const results = {};
    const out = process.env.XPP_SMOKE_OUT || path.join(os.tmpdir(), 'xpp-formpattern.json');
    const save = () => fs.writeFileSync(out, JSON.stringify(results, null, 2));
    const check = async (name, fn) => {
        const t0 = Date.now();
        try { results[name] = { ok: true, value: await fn(), ms: Date.now() - t0 }; }
        catch (err) { results[name] = { ok: false, error: String(err && err.stack || err), ms: Date.now() - t0 }; }
        save();
    };

    const reg = execSync('reg query "HKCU\\Software\\Microsoft\\Dynamics\\AX7\\Development\\Configurations" /v CurrentMetadataConfig', { encoding: 'utf8' });
    const config = /CurrentMetadataConfig\s+REG_SZ\s+(.+)/.exec(reg)[1].trim();
    const store = JSON.parse(fs.readFileSync(config, 'utf8')).ModelStoreFolder;
    const formFile = path.join(store, 'testcust', 'testcust', 'AxForm', `${Form}.xml`);
    const ext = vscode.extensions.getExtension('MNazmi.xpp-vscode');
    const exe = path.join(ext.extensionPath, 'server', 'bin', 'XppVsCode.Server.exe');
    await bridge(exe, config, 'delete_object', { objectType: 'AxForm', objectName: Form });

    // Scripted answers for the wizard's prompts; every prompt and message is recorded.
    const log = [];
    const w = vscode.window;
    w.showQuickPick = async (items, options) => {
        const list = await items;
        const title = options?.title ?? '';
        log.push('pick: ' + title);
        if (/: model$/.test(title)) return list.find(i => i.label === 'testcust');
        if (/: pattern$|^Apply form pattern to/.test(title)) return list.find(i => i.pattern?.name === 'SimpleList');
        if (options?.canPickMany) {
            const picked = list.filter(i => i.picked);
            return picked.length ? picked : list.filter(i => i.field === 'XvsDemoGroupId' || i.field === 'Description');
        }
        return undefined;
    };
    w.showInputBox = async options => { log.push('input: ' + (options?.title ?? '')); return /data source/.test(options?.title ?? '') ? 'XvsDemoGroup' : undefined; };
    w.createInputBox = () => {
        const on = { change: [], accept: [], hide: [] };
        const sub = list => f => { list.push(f); return { dispose() { } }; };
        const box = {
            value: '', title: '', prompt: '', ignoreFocusOut: false, busy: false, validationMessage: undefined,
            onDidChangeValue: sub(on.change), onDidAccept: sub(on.accept), onDidHide: sub(on.hide),
            show() {
                log.push('name: ' + box.title);
                setTimeout(async () => { box.value = Form; on.change.forEach(f => f(Form)); await sleep(2000); on.accept.forEach(f => f()); }, 50);
            },
            hide() { on.hide.forEach(f => f()); }, dispose() { },
        };
        return box;
    };
    const messages = [];
    const record = kind => async (message, ...rest) => { messages.push(kind + ': ' + message); log.push(kind + ': ' + message); return undefined; };
    w.showInformationMessage = record('info');
    w.showWarningMessage = record('warning');
    w.showErrorMessage = record('error');

    await ext.activate();
    await sleep(3000);

    await check('commands registered', async () => {
        const all = await vscode.commands.getCommands(true);
        const missing = ['xpp.newFormFromPattern', 'xpp.applyFormPattern'].filter(c => !all.includes(c));
        if (missing.length) { throw new Error('missing: ' + missing.join(', ')); }
        return 'registered';
    });
    await check('New Form from Pattern creates a SimpleList form that passes the pattern check', async () => {
        await vscode.commands.executeCommand('xpp.newFormFromPattern');
        const created = messages.find(m => m.includes(`Created ${Form}`));
        if (!created) { throw new Error('no result message; prompts: ' + log.join(' | ')); }
        if (!/pattern check passes/.test(created)) { throw new Error(created); }
        const xml = fs.readFileSync(formFile, 'utf8');
        for (const part of [/<Pattern[^>]*>SimpleList<\/Pattern>/, /QuickFilterControl/, /<DataField[^>]*>XvsDemoGroupId<\/DataField>/, /<Table[^>]*>XvsDemoGroup<\/Table>/]) {
            if (!part.test(xml)) { throw new Error(`${part} missing in ${formFile}`); }
        }
        return created;
    });
    await check('Apply Form Pattern on the new form finds nothing missing', async () => {
        messages.length = 0;
        await vscode.commands.executeCommand('xpp.applyFormPattern', { item: { objectType: 'AxForm', objectName: Form } });
        const done = messages.find(m => /already has everything/.test(m));
        if (!done) { throw new Error(messages.join(' | ') || 'no message; prompts: ' + log.slice(-5).join(' | ')); }
        return done;
    });
    await check('cleanup', async () => {
        const r = await bridge(exe, config, 'delete_object', { objectType: 'AxForm', objectName: Form });
        if (fs.existsSync(formFile)) { throw new Error('form still there: ' + JSON.stringify(r)); }
        return 'deleted';
    });

    results.finished = true;
    save();
}

module.exports = { run };
