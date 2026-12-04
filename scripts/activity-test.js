// Run after npm run compile: node scripts/activity-test.js
const assert = require('assert');
const path = require('path');
const Module = require('module');

const calls = [];
const vscode = {
    Uri: { file: file => ({ fsPath: file }) },
    commands: { executeCommand: async (...args) => { calls.push(args); } },
    window: {
        showTextDocument: async (...args) => { calls.push(['showTextDocument', ...args]); },
        showInformationMessage: async () => 'Open',
    },
};
const load = Module._load;
Module._load = function (request, ...args) {
    return request === 'vscode' ? vscode : load.call(this, request, ...args);
};
const { ActivityView, showChanges } = require('../out/activity');
Module._load = load;

(async () => {
    const before = path.resolve('before.js');
    const after = path.resolve('after.js');
    const entry = { tool: 'xpp_write_resource', objectType: 'AxResource', objectName: 'XvsResource', before, after };
    await showChanges(entry);
    assert.strictEqual(calls[0][0], 'vscode.diff');
    assert.strictEqual(calls[0][1].fsPath, before);
    assert.strictEqual(calls[0][2].fsPath, after);

    calls.length = 0;
    await showChanges({ ...entry, tool: 'xpp_update_object' });
    assert.strictEqual(calls.length, 0, 'non-resource tools must not open script files');
    await ActivityView.prototype.announce.call({}, entry);
    assert.deepStrictEqual(calls[0], ['xpp.openResourceContent', 'AxResource', 'XvsResource']);
    console.log('PASS resource activity diff and open');
})().catch(err => { console.error(err); process.exitCode = 1; });
