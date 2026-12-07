// Temporary XDS policy round trip: node scripts/xds-policy-test.js <server.exe> <config> <custom-model>
// Creates a disabled XvsPolicy* in the custom model, updates it, checks relation validation and deletes it again.
const { spawn } = require('child_process');
const assert = require('assert');
const path = require('path');
const { resolveTestConfig } = require('./test-config');

const [exeArg, configArg, modelArg] = process.argv.slice(2);
const exe = exeArg || path.resolve(__dirname, '..', 'server', 'bin', 'XppVsCode.Server.exe');
const config = resolveTestConfig(configArg);
const model = modelArg || 'testcust';
const policy = { objectType: 'AxSecurityPolicy', objectName: `XvsPolicy${Date.now().toString(36)}` };
const child = spawn(exe, ['--config', config], { windowsHide: true });
const pending = new Map();
let sequence = 0, output = '';
child.stdout.on('data', data => {
    output += data.toString();
    const lines = output.split('\n');
    output = lines.pop();
    for (const line of lines.filter(Boolean)) {
        const reply = JSON.parse(line);
        const complete = pending.get(reply.id);
        if (complete) { pending.delete(reply.id); complete(reply); }
    }
});
child.stderr.on('data', data => process.stderr.write(data));
const timeout = setTimeout(() => { console.error('TIMEOUT'); child.kill(); process.exitCode = 1; }, 180000);
const call = (action, body) => new Promise((resolve, reject) => {
    const id = ++sequence;
    pending.set(id, response => response.error ? reject(new Error(response.error.message))
        : resolve(typeof response.result === 'string' ? JSON.parse(response.result) : response.result));
    child.stdin.write(JSON.stringify({ jsonrpc: '2.0', id, method: 'xpp/bridge', params: { action, body } }) + '\n');
});
function ok(result, context) {
    assert.strictEqual(result.success, true, `${context}: ${result.message}`);
    console.log(`PASS ${context}`);
}

(async () => {
    let created = false;
    try {
        let result = await call('create_object', { ...policy, modelName: model, properties: {
            PrimaryTable: 'CustGroup', Query: 'XDSQCustGroup10Query', ContextType: 'ContextString',
            ContextString: 'XvsTest', Enabled: 'No', Operation: 'AllOperations'
        }, typedMetadata: { ConstrainedTables: [{ $type: 'AxSecurityPolicyConstrainedTable', Name: 'CustTable', TableRelation: 'CustGroup', Constrained: 'Yes' }] } });
        ok(result, 'create disabled XDS policy');
        created = true;
        result = await call('read_object', policy);
        ok(result, 'read XDS policy');
        assert(JSON.stringify(result.typedMetadata).includes('TableRelation'));
        ok(await call('update_object', { ...policy, properties: { Operation: 'Select' } }), 'update XDS policy');
        result = await call('read_object', policy);
        assert(JSON.stringify(result.typedMetadata).includes('TableRelation'), 'policy update must preserve constrained tables');
        result = await call('update_object', { ...policy, typedMetadata: {
            ConstrainedTables: [{ $type: 'AxSecurityPolicyConstrainedTable', Name: 'CustTable', TableRelation: 'CashDisc', Constrained: 'Yes' }]
        } });
        assert.strictEqual(result.success, false, 'a relation to a different table must be rejected');
        assert.match(result.message, /does not point to parent table/i);
        console.log('PASS relation to another table rejected');
    } finally {
        if (created) ok(await call('delete_object', policy), `delete ${policy.objectName}`);
    }
})().catch(error => { console.error(error.stack); process.exitCode = 1; }).finally(() => {
    clearTimeout(timeout);
    child.stdin.end();
});
