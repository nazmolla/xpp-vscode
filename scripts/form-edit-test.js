// Step-by-step edits of a form's own design and of a form extension's own controls (#19): node scripts/form-edit-test.js [--keep]
// Creates XvsEditForm (testcust, data source XvsDemoGroup) and XvsEditTest extension on CustGroup, changes them through the agent
// tools (add, update, move into a new parent, remove, data sources), checks the refusals, builds testcust and cleans up.
const { spawn } = require('child_process');
const fs = require('fs');
const path = require('path');
const repo = path.resolve(__dirname, '..');
// The test configuration, never just the active one: the active configuration can be a real project's environment.
const testConfig = path.join(process.env.LOCALAPPDATA || '', 'Microsoft', 'Dynamics365', 'XPPConfig', 'XvsDemo___10.0.2790.108.json');
const config = process.env.XPP_TEST_CONFIG || (fs.existsSync(testConfig) ? testConfig : null);
if (!config) { console.log('Set XPP_TEST_CONFIG to the test configuration file (the one with model testcust).'); process.exit(2); }
const modelStore = JSON.parse(fs.readFileSync(config, 'utf8').replace(/^\uFEFF/, '')).ModelStoreFolder || '';
if (!fs.existsSync(path.join(modelStore, 'testcust', 'Descriptor', 'testcust.xml'))) {
    console.log('Refusing to run: ' + config + ' has custom folder ' + modelStore + ', which has no model testcust (not the test environment).');
    process.exit(2);
}
const project = 'C:\\Users\\Mohamed Nazmi\\source\\repos\\XvsDemo\\XvsDemo.rnrproj';
const keep = process.argv.includes('--keep');
const child = spawn(path.join(repo, 'server', 'bin', 'XppVsCode.Server.exe'), ['--config', config, '--project', project], { windowsHide: true });
const killer = setTimeout(() => { console.log('TIMEOUT'); child.kill(); process.exit(3); }, 900000);
let buf = ''; const pending = new Map(); let id = 1;
child.stdout.on('data', d => { buf += d; const ls = buf.split('\n'); buf = ls.pop(); for (const l of ls) if (l.trim()) { const m = JSON.parse(l); pending.get(m.id)?.(m); pending.delete(m.id); } });
const rpc = (method, params) => new Promise(r => { const i = id++; pending.set(i, r); child.stdin.write(JSON.stringify({ jsonrpc: '2.0', id: i, method, params }) + '\n'); });
const bridge = async (action, body) => { const r = await rpc('xpp/bridge', { action, body }); const v = r.result ?? r.error; return typeof v === 'string' ? JSON.parse(v) : v; };
const tool = async (name, args) => { const r = await rpc('tools/call', { name, arguments: args }); return (r.result?.content || []).map(c => c.text).join('\n'); };

const FORM = 'XvsEditForm', BASE = 'CustGroup', EXT = 'CustGroup.XvsEditTest', DS = 'XvsDemoGroup';
let failures = 0;
const check = (name, ok, detail) => { if (!ok) failures++; console.log((ok ? 'PASS ' : 'FAIL ') + name + (ok || !detail ? '' : '\n     ' + String(detail).replace(/\n/g, '\n     ').slice(0, 1500))); };
const layout = async (form, root) => tool('xpp_get_form_layout', { formName: form, ...(root ? { rootControl: root } : {}), maxDepth: 6 });
// "  Child [Type]" lines directly under a control in the layout text.
const childrenOf = (text, parent) => {
    const lines = text.split('\n');
    const at = lines.findIndex(l => new RegExp('^\\s*' + parent + '( \\[|\\s*$)').test(l));
    if (at < 0) return null;
    const indent = lines[at].search(/\S/);
    const kids = [];
    for (const l of lines.slice(at + 1)) {
        const i = l.search(/\S/);
        if (i <= indent || !l.trim()) break;
        if (i === indent + 2) kids.push(l.trim().split(' ')[0]);
    }
    return kids;
};

(async () => {
    await rpc('initialize', { protocolVersion: '2025-06-18' });
    await bridge('delete_object', { objectType: 'AxFormExtension', objectName: EXT });
    await bridge('delete_object', { objectType: 'AxForm', objectName: FORM });

    // 1. A new form with data sources, design properties on the form (Label = Caption) and nested controls.
    let r = await tool('xpp_create_object', {
        objectType: 'AxForm', objectName: FORM, modelName: 'testcust', properties: { Label: 'Xvs edit test', Pattern: 'Custom' },
        dataSources: [{ name: DS, table: DS }],
        controls: [
            { name: 'XvsActionPane', controlType: 'ActionPane', controls: [{ name: 'XvsActionTab', controlType: 'ActionPaneTab', controls: [
                { name: 'XvsButtons', controlType: 'ButtonGroup', controls: [{ name: 'XvsRefresh', controlType: 'CommandButton', properties: { Command: 'Refresh' } }] }] }] },
            { name: 'OldGroup', controlType: 'Group', dataSource: DS, controls: [
                { name: 'OldGroup_Id', dataField: 'XvsDemoGroupId' }, { name: 'OldGroup_Desc', dataField: 'Description' }] },
            { name: 'XvsGrid', controlType: 'Grid', dataSource: DS, controls: [{ name: 'XvsGrid_Desc', dataField: 'Description' }] },
        ],
    });
    check('create AxForm with dataSources, controls and Label', /Created AxForm/.test(r) && /Validation: PASSED/i.test(r) && !/NOT applied/.test(r), r);
    check('create reports Label set as Design.Caption', /Design\.Caption/.test(r), r);

    // 2. Replace a container: add the new group, move the children over, remove the old one, in one request.
    r = await tool('xpp_update_object', {
        objectType: 'AxForm', objectName: FORM,
        controls: [{ name: 'NewGroup', controlType: 'Group', parent: 'Design', position: 'after', previousSibling: 'OldGroup' }],
        updateControls: [{ name: 'OldGroup_Desc', parent: 'NewGroup', position: 'end' }, { name: 'OldGroup_Id', parent: 'NewGroup', position: 'begin' }],
        removeControls: ['OldGroup'],
    });
    check('reparent in one request', /Updated AxForm/.test(r) && /Controls moved/.test(r) && /Controls removed: OldGroup/.test(r), r);
    let l = await layout(FORM);
    check('children are under the new group, in order', JSON.stringify(childrenOf(l, 'NewGroup')) === '["OldGroup_Id","OldGroup_Desc"]', l);
    check('old group is gone', !/\bOldGroup \[/.test(l), l);
    check('new group sits where the old one was', JSON.stringify(childrenOf(l, 'Design')) === '["XvsActionPane","NewGroup","XvsGrid"]', l);

    // 3. Add a grid column at the beginning, change a property, add a data source.
    r = await tool('xpp_update_object', {
        objectType: 'AxForm', objectName: FORM,
        controls: [{ name: 'XvsGrid_Id', parent: 'XvsGrid', position: 'begin', dataSource: DS, dataField: 'XvsDemoGroupId' }],
        updateControls: [{ name: 'XvsGrid_Desc', properties: { AllowEdit: 'No' } }],
        dataSources: [{ name: 'XvsDemoGroup2', table: DS }],
    });
    check('add column, update property, add data source', /Updated AxForm/.test(r) && /Placement verified/.test(r) && /Data sources added: XvsDemoGroup2/.test(r), r);
    l = await layout(FORM);
    check('grid columns in order', JSON.stringify(childrenOf(l, 'XvsGrid')) === '["XvsGrid_Id","XvsGrid_Desc"]', l);
    const read = await bridge('read_object', { objectType: 'AxForm', objectName: FORM });
    check('data source saved', (read.dataSources || []).some(d => d.name === 'XvsDemoGroup2'), JSON.stringify(read.dataSources));

    // 4. Refusals: nothing is saved.
    const refused = async (name, args, pattern) => {
        const out = await tool('xpp_update_object', { objectType: 'AxForm', objectName: FORM, ...args });
        check(name, pattern.test(out) && !/Updated AxForm/.test(out), out);
    };
    await refused('empty Design.Controls refused', { typedMetadata: { Design: { Controls: [] } } }, /would delete all/);
    await refused('controlModifications on AxForm refused', { controlModifications: [{ name: 'XvsGrid', properties: { Visible: 'No' } }] }, /for form extensions/);
    await refused('typedMetadata controls with step-by-step edits refused', { typedMetadata: { Design: { Controls: [{ Type: 'Group', Name: 'X' }] } }, removeControls: ['NewGroup'] }, /cannot be combined/);
    await refused('rename refused', { updateControls: [{ name: 'NewGroup', properties: { Name: 'Other' } }] }, /renaming/);
    await refused('move into itself refused', { updateControls: [{ name: 'NewGroup', parent: 'NewGroup', position: 'end' }] }, /into itself/);
    await refused('unknown control refused', { removeControls: ['NoSuchControl'] }, /not found/);
    await refused('type change refused', { updateControls: [{ name: 'NewGroup', controlType: 'Tab' }] }, /type cannot be changed/);
    await refused('duplicate name refused', { controls: [{ name: 'XvsGrid', controlType: 'Group', parent: 'Design' }] }, /already exists/);
    await refused('updateDataSources unknown property refused', { updateDataSources: [{ name: 'XvsDemoGroup2', properties: { NoSuchDsProp: 'Yes' } }] }, /has no property.*NoSuchDsProp/);
    await refused('updateDataSources invalid enum value refused', { updateDataSources: [{ name: 'XvsDemoGroup2', properties: { AllowCreate: 'Maybe' } }] }, /invalid value.*AllowCreate/);
    await refused('removeDataSources bound to control refused', { removeDataSources: [DS] }, /removeDataSources 'XvsDemoGroup': control/);
    await refused('parts unknown menu item refused', { parts: [{ name: 'BadPart', menuItemName: 'NoSuchDisplayMenuItem_Xvs' }] }, /display menu item.*not found/i);
    await refused('nodeMethods unknown control refused', { nodeMethods: [{ path: 'Controls/NoSuchButton', methods: ['public void clicked()\n{\n    super();\n}'] }] }, /control 'NoSuchButton' not found/);
    await refused('nodeMethods invalid X++ signature refused', { nodeMethods: [{ path: 'Controls/XvsRefresh', methods: ['not valid xpp code'] }] }, /could not parse a valid X\+\+ method/);
    l = await layout(FORM);
    check('refusals changed nothing', JSON.stringify(childrenOf(l, 'Design')) === '["XvsActionPane","NewGroup","XvsGrid"]', l);

    // 4b. Incremental data source updates and removal of unbound XvsDemoGroup2.
    r = await tool('xpp_update_object', {
        objectType: 'AxForm', objectName: FORM,
        updateDataSources: [{ name: 'XvsDemoGroup2', properties: { AllowCreate: 'No' } }],
    });
    check('updateDataSources sets AllowCreate=No on XvsDemoGroup2', /Updated AxForm/.test(r) && /Data sources updated: XvsDemoGroup2 \(AllowCreate=No\)/.test(r), r);

    r = await tool('xpp_update_object', {
        objectType: 'AxForm', objectName: FORM,
        removeDataSources: ['XvsDemoGroup2'],
    });
    check('removeDataSources removes unbound XvsDemoGroup2', /Updated AxForm/.test(r) && /Data sources removed: XvsDemoGroup2/.test(r), r);
    const readAfterDsRemove = await bridge('read_object', { objectType: 'AxForm', objectName: FORM });
    check('XvsDemoGroup2 is gone, XvsDemoGroup remains',
        !(readAfterDsRemove.dataSources || []).some(d => d.name === 'XvsDemoGroup2')
        && (readAfterDsRemove.dataSources || []).some(d => d.name === DS),
        JSON.stringify(readAfterDsRemove.dataSources));

    // 4c. Nested form methods (control clicked, data source init, field modified) + form part reference, compiled by xppc.
    r = await tool('xpp_update_object', {
        objectType: 'AxForm', objectName: FORM,
        parts: [{ name: 'XvsDemoGroupPart', menuItemName: 'XvsDemoGroup', dataSource: DS, dataSourceRelation: 'SelfLink' }],
        nodeMethods: [
            { path: 'Controls/XvsRefresh', methods: ['public void clicked()\n{\n    super();\n}'] },
            { path: 'DataSources/' + DS, methods: ['public void init()\n{\n    super();\n}'] },
            { path: 'DataSources/' + DS + '/Fields/Description', methods: ['public void modified()\n{\n    super();\n}'] },
        ],
    });
    check('add form part and nested nodeMethods (control, DS, field)',
        /Updated AxForm/.test(r) && /Parts added: XvsDemoGroupPart/.test(r)
        && /Node methods updated: Controls\/XvsRefresh \(clicked\); DataSources\/XvsDemoGroup \(init\); DataSources\/XvsDemoGroup\/Fields\/Description \(modified\)/.test(r)
        && /Validation: PASSED/i.test(r), r);

    const completeBeforeRemove = await bridge('complete_source', { objectType: 'AxForm', objectName: FORM });
    const fullSrc1 = typeof completeBeforeRemove?.source === 'string' ? completeBeforeRemove.source : JSON.stringify(completeBeforeRemove);
    check('complete source includes control, data source and field methods',
        /class XvsRefresh[\s\S]*?\bclicked\s*\(/.test(fullSrc1)
        && /class XvsDemoGroup[\s\S]*?\binit\s*\(/.test(fullSrc1)
        && /class Description[\s\S]*?\bmodified\s*\(/.test(fullSrc1),
        fullSrc1);

    const bNested = await tool('xpp_build', { modelName: 'testcust' });
    const nestedErrors = bNested.split('\n').filter(x => /XvsEdit/i.test(x) && /ERROR/i.test(x));
    check('xpp_build compiles nested form methods and part with 0 errors',
        /succeeded|0 error/i.test(bNested.split('\n')[0] + bNested) && nestedErrors.length === 0,
        nestedErrors.join('\n') || bNested.slice(0, 1500));

    // 4d. removeNodeMethods removes one nested method; removeParts removes the part reference.
    r = await tool('xpp_update_object', {
        objectType: 'AxForm', objectName: FORM,
        removeNodeMethods: [{ path: 'Controls/XvsRefresh', methodNames: ['clicked'] }],
        removeParts: ['XvsDemoGroupPart'],
    });
    check('removeNodeMethods and removeParts succeed',
        /Updated AxForm/.test(r)
        && /Node methods removed: Controls\/XvsRefresh \(clicked\)/.test(r)
        && /Parts removed: XvsDemoGroupPart/.test(r), r);

    const completeAfterRemove = await bridge('complete_source', { objectType: 'AxForm', objectName: FORM });
    const fullSrc2 = typeof completeAfterRemove?.source === 'string' ? completeAfterRemove.source : JSON.stringify(completeAfterRemove);
    check('clicked() removed while DS init() and field modified() remain',
        !/class XvsRefresh[\s\S]*?\bclicked\s*\(/.test(fullSrc2)
        && /class XvsDemoGroup[\s\S]*?\binit\s*\(/.test(fullSrc2)
        && /class Description[\s\S]*?\bmodified\s*\(/.test(fullSrc2),
        fullSrc2);

    // 5. Design.Name is ignored (always FormDesign); a typed metadata update still validates.
    r = await tool('xpp_update_object', { objectType: 'AxForm', objectName: FORM, typedMetadata: { Design: { Name: 'Design', Caption: 'Xvs edit test 2' } } });
    check('Design.Name ignored, Caption applied', /Updated AxForm/.test(r) && /Validation: PASSED/i.test(r), r);

    // 6. Unknown typed property names its type.
    r = await tool('xpp_update_object', { objectType: 'AxForm', objectName: FORM, typedMetadata: { DataSources: [{ Name: DS, Table: DS, ReferencedDataSources: [{ Name: 'R', AllowEdit: 'No' }] }] } });
    check('unknown property names the class', /not a property of AxFormDataSourceReferenced/.test(r), r);

    // 7. Form extension: replace an own container in one request (new group added by the same request).
    l = await layout(BASE);
    const tab = /^\s*(\w+) \[ActionPane\]/m.exec(l)?.[1];
    check('CustGroup has an action pane', !!tab, l);
    r = await tool('xpp_create_object', {
        objectType: 'AxFormExtension', objectName: EXT, modelName: 'testcust',
        controls: [{ name: 'XvsOldButtons', controlType: 'ButtonGroup', parent: tab, position: 'end', controls: [
            { name: 'XvsExtA', controlType: 'CommandButton', properties: { Command: 'Refresh' } },
            { name: 'XvsExtB', controlType: 'CommandButton', properties: { Command: 'Refresh' } }] }],
    });
    check('create extension with a button group', /Created AxFormExtension/.test(r), r);
    r = await tool('xpp_update_object', {
        objectType: 'AxFormExtension', objectName: EXT,
        controls: [{ name: 'XvsNewButtons', controlType: 'ButtonGroup', parent: tab, position: 'end' }],
        updateControls: [{ name: 'XvsExtA', parent: 'XvsNewButtons', position: 'end' }, { name: 'XvsExtB', parent: 'XvsNewButtons', position: 'end' }],
        removeControls: ['XvsOldButtons'],
    });
    check('extension: reparent into a group added by the same request', /Updated AxFormExtension/.test(r), r);
    l = await layout(BASE, tab);
    check('extension buttons under the new group', JSON.stringify(childrenOf(l, 'XvsNewButtons')) === '["XvsExtA","XvsExtB"]' && !/XvsOldButtons/.test(l), l);

    // 8. The build has no errors or warnings in these elements.
    const b = await tool('xpp_build', { modelName: 'testcust' });
    const mine = b.split('\n').filter(x => /XvsEdit|XvsExt|XvsNewButtons|XvsOldButtons/.test(x) && /ERROR|WARNING/i.test(x));
    check('build clean for the test elements', /succeeded|0 error/i.test(b.split('\n')[0] + b) && mine.length === 0, mine.join('\n') || b.slice(0, 1500));

    if (!keep) {
        await bridge('delete_object', { objectType: 'AxFormExtension', objectName: EXT });
        await bridge('delete_object', { objectType: 'AxForm', objectName: FORM });
    }
    console.log(failures ? failures + ' FAILED' : 'ALL PASSED');
    clearTimeout(killer); child.stdin.end(); child.kill();
    process.exit(failures ? 1 : 0);
})().catch(e => { console.log('ERROR ' + e.stack); child.kill(); process.exit(2); });
