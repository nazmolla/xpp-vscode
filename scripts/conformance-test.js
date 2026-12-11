#!/usr/bin/env node
// Metadata conformance tests: node scripts/conformance-test.js [area ...] [--keep]
//
// Each area module in scripts/conformance/<area>.js exports { prefix, cases }. A case is
//   { name, standard: '<the standard statistic the rule rests on>', calls: [ { name, arguments } ... ],
//     check(results, ctx) => string | undefined }   // a message when the case fails
// or, for cases whose later calls depend on earlier results, { name, standard, async run(call, ctx) => string | undefined }
// with call(name, arguments) => { text, isError }.
// The calls run through F&O Studio's MCP server exactly as an agent sends them, on the XvsDemo test configuration
// (model testcust), with a copy of the XvsDemo project. results[i] = { text, isError } per call; ctx.xml(type, name)
// reads the saved XML of a testcust object (undefined when missing). Objects must be named with the area's prefix; the
// runner deletes every object with that prefix afterwards (unless --keep), so cases never leave anything behind.
// Prints PASS/FAIL per case; exits 1 when any case fails.
'use strict';
const { spawn } = require('child_process');
const fs = require('fs');
const os = require('os');
const path = require('path');
const readline = require('readline');
const { resolveTestConfig } = require('./test-config');

const args = process.argv.slice(2);
const keep = args.includes('--keep');
const wanted = args.filter(a => !a.startsWith('--'));
const folder = path.join(__dirname, 'conformance');
const areas = fs.readdirSync(folder).filter(f => f.endsWith('.js')).map(f => f.slice(0, -3))
    .filter(a => !wanted.length || wanted.includes(a));
if (!areas.length) {
    console.error(`No conformance areas${wanted.length ? ` named ${wanted.join(', ')}` : ''} in ${folder}.`);
    process.exit(2);
}

const config = resolveTestConfig();
const store = JSON.parse(fs.readFileSync(config, 'utf8').replace(/^\uFEFF/, '')).ModelStoreFolder.replace(/[\\/]+$/, '');
const modelFolder = path.join(store, 'testcust', 'testcust');
const exe = path.resolve(__dirname, '..', 'server', 'bin', 'XppVsCode.Server.exe');
const sourceProject = 'C:\\Users\\Mohamed Nazmi\\source\\repos\\XvsDemo\\XvsDemo.rnrproj';

function xml(type, name) {
    const file = path.join(modelFolder, type, `${name}.xml`);
    return fs.existsSync(file) ? fs.readFileSync(file, 'utf8') : undefined;
}

/** Objects of the model whose name (or extension suffix) carries the prefix, as [type, name]. */
function prefixed(prefix) {
    const found = [];
    for (const type of fs.readdirSync(modelFolder)) {
        const dir = path.join(modelFolder, type);
        if (!type.startsWith('Ax') || !fs.statSync(dir).isDirectory()) continue;
        for (const f of fs.readdirSync(dir)) {
            if (!f.endsWith('.xml')) continue;
            const name = f.slice(0, -4);
            if (name.startsWith(prefix) || name.split('.').pop().startsWith(prefix)) found.push([type, name]);
        }
    }
    return found;
}

// Containers first, so references are removed before what they reference.
const DeleteFirst = ['AxMenuExtension', 'AxMenu', 'AxSecurityRoleExtension', 'AxSecurityRole', 'AxSecurityDutyExtension', 'AxSecurityDuty',
    'AxSecurityPolicy', 'AxSecurityPrivilege', 'AxTile', 'AxWorkflowTemplate', 'AxWorkflowApproval', 'AxWorkflowTask', 'AxPartCueGroup',
    'AxFormExtension', 'AxForm', 'AxServiceGroup', 'AxService', 'AxReport', 'AxDataEntityViewExtension', 'AxCompositeDataEntityView',
    'AxDataEntityView', 'AxViewExtension', 'AxView', 'AxQuerySimpleExtension', 'AxQuery', 'AxTableCollection', 'AxMap', 'AxTableExtension'];
const DeleteLast = ['AxTable', 'AxEdtExtension', 'AxEdt', 'AxEnumExtension', 'AxEnum', 'AxClass', 'AxLabelFile'];
const rank = t => DeleteFirst.includes(t) ? DeleteFirst.indexOf(t) : DeleteLast.includes(t) ? 1000 + DeleteLast.indexOf(t) : 500;

class Server {
    constructor(project) {
        this.child = spawn(exe, ['--config', config, '--project', project], { stdio: ['pipe', 'pipe', 'pipe'], windowsHide: true });
        this.child.stderr.on('data', () => undefined);
        this.waits = new Map();
        this.id = 1;
        readline.createInterface({ input: this.child.stdout }).on('line', line => {
            let msg;
            try { msg = JSON.parse(line); } catch { return; }
            const resolve = this.waits.get(msg.id);
            if (resolve) { this.waits.delete(msg.id); resolve(msg); }
        });
    }
    send(method, params) {
        return new Promise(resolve => {
            const id = this.id++;
            this.waits.set(id, resolve);
            this.child.stdin.write(JSON.stringify({ jsonrpc: '2.0', id, method, params }) + '\n');
        });
    }
    async init() {
        await this.send('initialize', { protocolVersion: '2025-06-18', capabilities: {}, clientInfo: { name: 'conformance', version: '1' } });
        this.child.stdin.write('{"jsonrpc":"2.0","method":"notifications/initialized"}\n');
    }
    async call(name, args) {
        const res = await this.send('tools/call', { name, arguments: args || {} });
        if (res.error) return { text: `JSON-RPC ERROR: ${JSON.stringify(res.error)}`, isError: true };
        return { text: (res.result?.content || []).map(c => c.text ?? '').join('\n'), isError: !!res.result?.isError };
    }
    stop() { try { this.child.stdin.end(); } catch { } setTimeout(() => { try { this.child.kill(); } catch { } }, 1000); }
}

async function cleanup(server, prefix) {
    for (let pass = 0; pass < 3; pass++) {
        const left = prefixed(prefix).sort((a, b) => rank(a[0]) - rank(b[0]));
        if (!left.length) return [];
        for (const [type, name] of left) {
            await server.call('xpp_delete_object', { objectType: type, objectName: name, force: pass === 2 });
        }
    }
    return prefixed(prefix);
}

(async () => {
    const timer = setTimeout(() => { console.log('TIMEOUT after 30 minutes'); process.exit(1); }, 30 * 60_000);
    let failed = 0, passed = 0;
    for (const area of areas) {
        const mod = require(path.join(folder, `${area}.js`));
        if (!/^Xvs[A-Z]\w+$/.test(mod.prefix || '')) {
            console.log(`FAIL ${area}: prefix must look like XvsCf<Area> (got ${mod.prefix})`);
            failed++;
            continue;
        }
        const temp = fs.mkdtempSync(path.join(os.tmpdir(), `xpp-conf-${area}-`));
        const project = path.join(temp, 'XvsDemo.rnrproj');
        fs.copyFileSync(sourceProject, project);
        const server = new Server(project);
        await server.init();
        try {
            if (!keep) await cleanup(server, mod.prefix);
            for (const c of mod.cases) {
                const results = [];
                let message;
                if (c.run) {
                    // A case may drive the calls itself: run(call, ctx) => message | undefined, call(name, args) => { text, isError }.
                    try { message = await c.run((name, a) => server.call(name, a), { xml, prefix: mod.prefix }); } catch (err) { message = `run threw: ${err.message}`; }
                } else {
                    for (const call of c.calls) results.push(await server.call(call.name, call.arguments));
                    try { message = c.check(results, { xml, prefix: mod.prefix }); } catch (err) { message = `check threw: ${err.message}`; }
                }
                if (message) {
                    failed++;
                    console.log(`FAIL ${area}: ${c.name}\n     ${message}\n     standard: ${c.standard ?? '-'}`);
                    if (process.env.CONFORMANCE_VERBOSE) results.forEach((r, i) => console.log(`     [${i}] ${r.isError ? 'isError ' : ''}${r.text.slice(0, 2000)}`));
                } else {
                    passed++;
                    console.log(`PASS ${area}: ${c.name}`);
                }
            }
        } finally {
            if (!keep) {
                const left = await cleanup(server, mod.prefix);
                if (left.length) console.log(`WARN ${area}: not deleted: ${left.map(l => l.join(' ')).join(', ')}`);
            }
            server.stop();
            fs.rmSync(temp, { recursive: true, force: true });
        }
    }
    clearTimeout(timer);
    console.log(`\n${passed} passed, ${failed} failed`);
    setTimeout(() => process.exit(failed ? 1 : 0), 1500);
})();
