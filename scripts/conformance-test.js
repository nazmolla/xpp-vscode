#!/usr/bin/env node
// Metadata conformance tests: node scripts/conformance-test.js [area ...] [--keep]
//
// Each area module in scripts/conformance/<area>.js exports { prefix, cases }. A case is
//   { name, standard: '<the standard statistic the rule rests on>', calls: [ { name, arguments } ... ],
//     async check(results, ctx) => string | undefined }   // a message when the case fails
// or, for cases whose later calls depend on earlier results, { name, standard, async run(call, ctx) => string | undefined }
// with call(name, arguments) => { text, isError }.
// The calls run through F&O Studio's MCP server exactly as an agent sends them, on the XvsDemo test configuration
// (model testcust), with a copy of the XvsDemo project. results[i] = { text, isError } per call.
// Checks read saved objects only through the metadata API (scripts/conformance-lib/element.js), never from files:
//   ctx.element(type, name) => tree of the saved element (dump_element), undefined when it does not exist
//   ctx.exists(type, name)  => whether it exists;  ctx.dump(type, name) => the raw dump text;  ctx.prefix
//   ctx.bridge(action, body) => a bridge action's parsed result (e.g. set_element_property to store a value the tools refuse)
// Objects must be named with the area's prefix; the runner finds them through the metadata API and deletes every object
// with that prefix afterwards (unless --keep), so cases never leave anything behind.
// XPP_SERVER_EXE runs another build of the server (default server\bin\XppVsCode.Server.exe).
// Prints PASS/FAIL per case; exits 1 when any case fails.
'use strict';
const fs = require('fs');
const os = require('os');
const path = require('path');
const { resolveTestConfig } = require('./test-config');
const { Server } = require('./conformance-lib/transport');
const { createReader } = require('./conformance-lib/element');
const { createObjects, typesOf } = require('./conformance-lib/objects');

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
const model = 'testcust';
const exe = path.resolve(process.env.XPP_SERVER_EXE || path.join(__dirname, '..', 'server', 'bin', 'XppVsCode.Server.exe'));
const sourceProject = 'C:\\Users\\Mohamed Nazmi\\source\\repos\\XvsDemo\\XvsDemo.rnrproj';
if (!fs.existsSync(exe)) { console.error(`Server not found: ${exe}`); process.exit(2); }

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
        const server = new Server(exe, config, project);
        await server.init();
        const objects = createObjects(server, model);
        objects.addTypes(typesOf(mod));
        const ctx = { ...createReader(server), prefix: mod.prefix, bridge: (action, body) => server.bridge(action, body) };
        // Calls of run() cases: their object types join the cleanup.
        const call = (name, a) => { if (/^Ax\w+$/.test(a?.objectType || '')) objects.addTypes([a.objectType]); return server.call(name, a); };
        try {
            if (!keep) await objects.cleanup(mod.prefix);
            for (const c of mod.cases) {
                const results = [];
                let message;
                if (c.run) {
                    try { message = await c.run(call, ctx); } catch (err) { message = `run threw: ${err.message}`; }
                } else {
                    for (const x of c.calls) results.push(await call(x.name, x.arguments));
                    try { message = await c.check(results, ctx); } catch (err) { message = `check threw: ${err.message}`; }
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
                const left = await objects.cleanup(mod.prefix);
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
