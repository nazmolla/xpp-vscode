// Temporary metadata tests: node scripts/resource-policy-test.js <server.exe> <config> <custom-model>
const { spawn } = require('child_process');
const assert = require('assert');
const fs = require('fs');
const path = require('path');

const [exe, config, model] = process.argv.slice(2);
if (!exe || !config || !model) throw new Error('Provide server executable, configuration and custom model.');
const suffix = Date.now().toString(36);
const resource = { objectType: 'AxResource', objectName: `XvsWeb${suffix}` };
const policy = { objectType: 'AxSecurityPolicy', objectName: `XvsPolicy${suffix}` };
const child = spawn(exe, ['--config', config, '--allow-data'], { windowsHide: true });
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
function rpc(method, params) {
    return new Promise((resolve, reject) => {
        const id = ++sequence;
        pending.set(id, response => {
            if (response.error) reject(new Error(response.error.message));
            else resolve(typeof response.result === 'string' ? JSON.parse(response.result) : response.result);
        });
        child.stdin.write(JSON.stringify({ jsonrpc: '2.0', id, method, params }) + '\n');
    });
}
const call = (action, body) => rpc('xpp/bridge', { action, body });
function ok(result, context) {
    assert.strictEqual(result.success, true, `${context}: ${result.message}`);
    console.log(`PASS ${context}`);
}

(async () => {
    const created = [];
    try {
        let standard = await call('read_resource_content', { objectName: 'ProjBudgetBalancesCostViewJS' });
        ok(standard, 'read standard resource');
        assert.strictEqual(standard.editable, false, 'standard resources must be read-only');
        let result = await call('create_object', { ...resource, modelName: model, properties: {
            FileName: `${resource.objectName}.js`, TypeOfResource: 'Scripts'
        } });
        ok(result, 'create resource');
        created.push(resource);
        result = await call('write_resource_content', { ...resource, content: 'const x = "<hello>";\n' });
        ok(result, 'write resource');
        result = await call('read_resource_content', { objectName: resource.objectName });
        ok(result, 'read resource');
        assert.strictEqual(result.content, 'const x = "<hello>";\n');
        let tool = await rpc('tools/call', { name: 'xpp_read_resource', arguments: { objectName: resource.objectName, limit: 5 } });
        assert.strictEqual(tool.isError, false, JSON.stringify(tool));
        const page = JSON.parse(tool.content[0].text);
        assert.strictEqual(page.content, 'const');
        assert.strictEqual(page.nextOffset, 5);
        tool = await rpc('tools/call', { name: 'xpp_read_resource', arguments: { objectName: resource.objectName, offset: page.nextOffset } });
        assert.strictEqual(JSON.parse(tool.content[0].text).content, ' x = "<hello>";\n');
        console.log('PASS MCP resource pagination');
        tool = await rpc('tools/call', { name: 'xpp_write_resource', arguments: { ...resource, content: 'a😀b' } });
        assert.strictEqual(tool.isError, false, JSON.stringify(tool));
        tool = await rpc('tools/call', { name: 'xpp_read_resource', arguments: { objectName: resource.objectName, limit: 2 } });
        const unicodePage = JSON.parse(tool.content[0].text);
        assert.strictEqual(unicodePage.content, 'a');
        assert.strictEqual(unicodePage.nextOffset, 1);
        tool = await rpc('tools/call', { name: 'xpp_read_resource', arguments: { objectName: resource.objectName, offset: 1, limit: 2 } });
        assert.strictEqual(JSON.parse(tool.content[0].text).content, '😀');
        ok(await call('write_resource_content', { ...resource, content: 'const x = "<hello>";\n' }), 'restore resource content');
        const contentPath = result.filePath;
        result = await call('write_resource_content', { ...resource, content: 'not saved', checkOnly: true });
        assert.strictEqual(result.success, false, 'checkOnly must not bypass write authorization');
        result = await call('update_object', { ...resource, properties: { FileName: 'other.js' } });
        assert.strictEqual(result.success, false, 'resource path changes must be rejected');
        result = await call('read_resource_content', { objectName: resource.objectName });
        assert.strictEqual(result.content, 'const x = "<hello>";\n');
        const checkpointId = `XvsResource${suffix}${Math.random().toString(36).slice(2, 10)}`;
        const checkpoints = path.join(process.env.LOCALAPPDATA, 'XppVsCode', 'checkpoints');
        fs.mkdirSync(checkpoints, { recursive: true });
        const checkpointFolder = path.join(checkpoints, checkpointId);
        fs.mkdirSync(checkpointFolder);
        const checkpointFile = path.join(checkpointFolder, `AxResource__${resource.objectName}.json`);
        try {
            const descriptorFolder = path.dirname(path.dirname(path.dirname(contentPath)));
            const descriptor = fs.readFileSync(path.join(descriptorFolder, `${resource.objectName}.xml`), 'utf8');
            fs.writeFileSync(checkpointFile, JSON.stringify({
                ...resource, model, existed: true,
                clrType: 'Microsoft.Dynamics.AX.Metadata.MetaModel.AxResource, Microsoft.Dynamics.AX.Metadata',
                xml: descriptor, resourceContent: Buffer.from(result.content, 'utf8').toString('base64')
            }), { flag: 'wx' });
            ok(await call('write_resource_content', { ...resource, content: 'changed after checkpoint' }), 'change checkpointed resource');
            ok(await call('revert_checkpoint', { id: checkpointId }), 'restore resource checkpoint');
            result = await call('read_resource_content', { objectName: resource.objectName });
            ok(result, 'read restored resource');
            assert.strictEqual(result.content, 'const x = "<hello>";\n');
            ok(await call('delete_object', resource), 'delete checkpointed resource');
            const replacementFile = `${resource.objectName}Replacement.js`;
            ok(await call('create_object', { ...resource, modelName: model, properties: {
                FileName: replacementFile, TypeOfResource: 'Scripts'
            } }), 'recreate resource with another content file');
            result = await call('read_resource_content', { objectName: resource.objectName });
            ok(result, 'read recreated resource');
            const replacementPath = result.filePath;
            try {
                fs.writeFileSync(contentPath, 'occupied', { flag: 'wx' });
                try {
                    const refused = await call('revert_checkpoint', { id: checkpointId });
                    assert.strictEqual(refused.success, false, 'restore must not overwrite an occupied content path');
                    assert.strictEqual(fs.readFileSync(contentPath, 'utf8'), 'occupied');
                } finally {
                    fs.unlinkSync(contentPath);
                }
                ok(await call('revert_checkpoint', { id: checkpointId }), 'restore recreated resource checkpoint');
                result = await call('read_resource_content', { objectName: resource.objectName });
                ok(result, 'read restored recreated resource');
                assert.strictEqual(result.content, 'const x = "<hello>";\n');
                assert.strictEqual(fs.existsSync(replacementPath), false, 'replacement content must not be orphaned');
            } finally {
                // This path was created exclusively by the successful resource creation above.
                if (fs.existsSync(replacementPath) && result.filePath !== replacementPath) fs.unlinkSync(replacementPath);
            }
        } finally {
            if (fs.existsSync(checkpointFile)) fs.unlinkSync(checkpointFile);
            fs.rmdirSync(checkpointFolder);
        }
        result = await call('create_object', { ...policy, modelName: model, properties: {
            PrimaryTable: 'CustGroup', Query: 'XDSQCustGroup10Query', ContextType: 'ContextString',
            ContextString: 'XvsTest', Enabled: 'No', Operation: 'AllOperations'
        }, typedMetadata: { ConstrainedTables: [{ $type: 'AxSecurityPolicyConstrainedTable', Name: 'CustTable', TableRelation: 'CustGroup', Constrained: 'Yes' }] } });
        ok(result, 'create disabled XDS policy');
        created.push(policy);
        result = await call('read_object', policy);
        ok(result, 'read XDS policy');
        assert(JSON.stringify(result.typedMetadata).includes('TableRelation'));
        result = await call('update_object', { ...policy, properties: { Operation: 'Select' } });
        ok(result, 'update XDS policy');
        result = await call('read_object', policy);
        assert(JSON.stringify(result.typedMetadata).includes('TableRelation'), 'policy update must preserve constrained tables');
        result = await call('update_object', { ...policy, typedMetadata: {
            ConstrainedTables: [{ $type: 'AxSecurityPolicyConstrainedTable', Name: 'CustTable', TableRelation: 'CashDisc', Constrained: 'Yes' }]
        } });
        assert.strictEqual(result.success, false, 'a relation to a different table must be rejected');
        assert.match(result.message, /does not point to parent table/i);
        const deleted = await call('delete_object', resource);
        ok(deleted, 'delete resource');
        created.splice(created.indexOf(resource), 1);
        assert.strictEqual(fs.existsSync(contentPath), false, 'resource content must be deleted with its descriptor');
        for (const [type, extension, content] of [['Html', '.html', '<div>test</div>'], ['Styles', '.css', '.x { color: red; }']]) {
            const element = { objectType: 'AxResource', objectName: `Xvs${type}${suffix}` };
            result = await call('create_object', { ...element, modelName: model, properties: {
                FileName: element.objectName + extension, TypeOfResource: type
            } });
            ok(result, `create ${type} resource`);
            created.push(element);
            ok(await call('write_resource_content', { ...element, content }), `write ${type} resource`);
            result = await call('read_resource_content', { objectName: element.objectName });
            assert.strictEqual(result.content, content);
        }
    } finally {
        for (const element of created.reverse()) {
            const result = await call('delete_object', element);
            ok(result, `delete ${element.objectName}`);
        }
    }
})().catch(error => { console.error(error.stack); process.exitCode = 1; }).finally(() => {
    clearTimeout(timeout);
    child.stdin.end();
});
