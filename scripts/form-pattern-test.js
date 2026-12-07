// Applies every form pattern to a new form on XvsDemoGroup, builds testcust and reports the build errors per form; cleans up.
const { spawn } = require('child_process');
const path = require('path');
const { resolveTestConfig } = require('./test-config');
const repo = 'C:\\Users\\Mohamed Nazmi\\source\\repos\\xpp-vscode';
const rawArgs = process.argv.slice(2);
const configIdx = rawArgs.indexOf('--config');
const config = resolveTestConfig(configIdx >= 0 ? rawArgs[configIdx + 1] : undefined);
const project = 'C:\\Users\\Mohamed Nazmi\\source\\repos\\XvsDemo\\XvsDemo.rnrproj';
const only = configIdx >= 0 ? rawArgs.filter((_, i) => i !== configIdx && i !== configIdx + 1) : rawArgs;
const keep = only.includes('--keep');
const child = spawn(path.join(repo, 'server', 'bin', 'XppVsCode.Server.exe'), ['--config', config, '--project', project], { windowsHide: true });
const killer = setTimeout(() => { console.log('TIMEOUT'); child.kill(); process.exit(3); }, 900000);
let buf = ''; const pending = new Map(); let id = 1;
child.stdout.on('data', d => { buf += d; const ls = buf.split('\n'); buf = ls.pop(); for (const l of ls) if (l.trim()) { const m = JSON.parse(l); pending.get(m.id)?.(m); pending.delete(m.id); } });
const rpc = (method, params) => new Promise(r => { const i = id++; pending.set(i, r); child.stdin.write(JSON.stringify({ jsonrpc: '2.0', id: i, method, params }) + '\n'); });
const bridge = async (action, body) => { const r = await rpc('xpp/bridge', { action, body }); const v = r.result ?? r.error; return typeof v === 'string' ? JSON.parse(v) : v; };
const tool = async (name, args) => { const r = await rpc('tools/call', { name, arguments: args }); return (r.result?.content || []).map(c => c.text).join('\n'); };
const DS = 'XvsDemoGroup';

(async () => {
    await rpc('initialize', { protocolVersion: '2025-06-18' });
    const list = await bridge('list_form_patterns', {});
    const fieldGroups = (await bridge('get_table_fields', { tableName: DS })).fieldGroups;
    const group = fieldGroups.includes('Overview') ? 'Overview' : fieldGroups[0];
    let patterns = list.patterns;
    const names = only.filter(o => !o.startsWith('--'));
    if (names.length) patterns = patterns.filter(p => names.includes(p.name));
    if (only.includes('--standard')) patterns = [];
    console.log(list.patterns.length + ' form patterns; testing ' + patterns.length + '; field group ' + group);
    const forms = [];
    for (const p of patterns) {
        const form = 'XvsPat' + p.name.replace(/[^A-Za-z0-9]/g, '');
        await bridge('delete_object', { objectType: 'AxForm', objectName: form });
        const c = await bridge('create_object', { objectType: 'AxForm', objectName: form, modelName: 'testcust' });
        if (!c.success) { console.log('CREATE ' + form + ' failed: ' + c.message); continue; }
        forms.push(form);
        const pre = await bridge('apply_form_pattern', { objectType: 'AxForm', objectName: form, pattern: p.name, dataSource: DS, checkOnly: true });
        if (!pre.success) { console.log(form + ' PREVIEW FAILED: ' + pre.message); continue; }
        const bindings = pre.slots.map(s => s.type === 'Grid' ? { control: s.control, fields: ['XvsDemoGroupId', 'Description'] }
            : s.accepts.includes('fieldGroups') ? { control: s.control, fieldGroups: [group] } : { control: s.control, fields: ['Description'] });
        const r = await bridge('apply_form_pattern', { objectType: 'AxForm', objectName: form, pattern: p.name, dataSource: DS, bindings });
        console.log('\n== ' + p.name + ' ' + p.version + ': ' + (r.success ? r.message : 'FAILED ' + r.message));
        if (r.success) {
            console.log('  slots: ' + pre.slots.map(s => s.control + '(' + s.accepts.join('/') + ')').join(', '));
            if (r.remaining.length) console.log('  remaining: ' + r.remaining.join(' | ').slice(0, 900));
            // Applying the same pattern again adds nothing: existing controls are matched.
            const again = await bridge('apply_form_pattern', { objectType: 'AxForm', objectName: form, pattern: p.name, checkOnly: true });
            const added = (again.changes || []).filter(c => c.startsWith('+ '));
            if (added.length) console.log('  NOT IDEMPOTENT: ' + added.join(' | ').slice(0, 400));
        }
    }
    const b = forms.length ? await tool('xpp_build', { modelName: 'testcust' }) : 'BUILD skipped (no forms)';
    console.log('\nBUILD: ' + b.split('\n')[0]);
    for (const line of b.split('\n').filter(l => /XvsPat/.test(l) && /ERROR|WARNING/.test(l))) console.log(line.trim().slice(0, 300));
    if (!keep) for (const f of forms) await bridge('delete_object', { objectType: 'AxForm', objectName: f });
    // Standard forms that already follow their pattern: a preview of the same pattern must add nothing.
    if (!names.length || only.includes('--standard')) for (const form of ['CustGroup', 'CustTable', 'SalesTable', 'CustParameters', 'VendGroup', 'InventItemGroup']) {
        const r = await bridge('apply_form_pattern', { objectType: 'AxForm', objectName: form, checkOnly: true });
        const added = (r.changes || []).filter(c => c.startsWith('+ '));
        console.log('STANDARD ' + form + ' (' + r.pattern + ' ' + r.version + '): ' + (r.success ? added.length + ' added, ' + r.remaining.length + ' remaining' + (added.length ? ': ' + added.join(' | ').slice(0, 300) : '') : r.message));
    }
    // An existing form without a pattern: its grid is reused, not duplicated.
    if (!names.length || only.includes('--standard')) {
        const form = 'XvsPatReuse';
        await bridge('delete_object', { objectType: 'AxForm', objectName: form });
        await bridge('create_object', { objectType: 'AxForm', objectName: form, modelName: 'testcust', typedMetadata: { DataSources: [{ Name: DS, Table: DS }],
            Design: { Controls: [{ Type: 'Grid', Name: 'MyGrid', DataSource: DS, Controls: [{ Type: 'String', Name: 'MyGrid_Id', DataSource: DS, DataField: 'XvsDemoGroupId' }] }] } } });
        const r = await bridge('apply_form_pattern', { objectType: 'AxForm', objectName: form, pattern: 'SimpleList' });
        const added = (r.changes || []).filter(c => c.startsWith('+ '));
        console.log('REUSE ' + (r.success ? (added.some(a => /Grid/.test(a)) ? 'FAILED, grid added: ' : 'OK: ') + added.join(' | ') + '; remaining ' + r.remaining.length : r.message));
        await bridge('delete_object', { objectType: 'AxForm', objectName: form });
    }
    clearTimeout(killer); child.stdin.end(); child.kill();
})();
