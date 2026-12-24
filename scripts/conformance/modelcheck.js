// Conformance: the model conformance check (bridge check_conformance / fix_conformance, tool xpp_check_conformance).
// Creates objects with the defects older versions of the tools saved, through the current tools plus the element
// designer's set_element_property / add_element_node (which store raw values), checks that the checker reports each with
// the right rule and fix, applies the safe fixes to these objects only, and checks again.
// Not reproducible any more (the tools and the designer refuse or default them): an Invoke-only grant (the grant is
// read-only in the designer and every write path uses the grant policy's default), a data entity with data management
// enabled and no staging table (needs a full entity; covered by the rule's code path on standard entities).
'use strict';
const prefix = 'XvsCfChk';
const p = name => `${prefix}${name}`;
const create = (objectType, name, body) => ({ name: 'xpp_create_object', arguments: { objectType, objectName: p(name), modelName: 'testcust', ...body } });
const Label = '@XvsDemoLabels:Post';
const names = ['Act', 'Disp', 'Maintain', 'Empty', 'Enum', 'Sub', 'Group', 'Approval', 'Ref', 'Tbl', 'Srv', 'Agg'].map(p);

/** Findings of this area's objects, by "objectName rule". */
async function findings(ctx) {
    const r = await ctx.bridge('check_conformance', { modelName: 'testcust', objectNames: names, maxFindings: 200 });
    if (!r.success) throw new Error(`check_conformance: ${r.message}`);
    return r.findings;
}
const find = (list, name, rule) => list.find(f => f.objectName === p(name) && f.rule === rule);

// Defects seeded with the element designer; each [type, name, path, property, value].
const seeds = [
    ['AxMenuItemAction', 'Act', [], 'MaintainUserLicense', 'Project'],
    ['AxMenuItemAction', 'Act', [], 'UpdatePermissions', 'No'],
    ['AxMenuItemAction', 'Act', [], 'CreatePermissions', 'No'],
    ['AxEnum', 'Enum', ['EnumValues', 'B'], 'Value', '0'],
    ['AxServiceGroup', 'Group', [], 'AutoDeploy', 'No'],
    ['AxWorkflowApproval', 'Approval', ['Deny'], 'Enabled', 'Yes'],
    ['AxReference', 'Ref', [], 'Version', '1.0.0.0'],
    ['AxReference', 'Ref', [], 'PublicKeyToken', 'null'],
    ['AxReference', 'Ref', [], 'AssemblyDisplayName', 'Newtonsoft.Json, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null'],
    ['AxTable', 'Tbl', ['Fields', 'Code'], 'SaveContents', 'No'],
];

// Expected findings: [name, rule, severity, safe fix].
const expected = [
    ['Act', 'menu-item-license', 'error', true],
    ['Act', 'menu-item-permissions', 'error', true],
    ['Maintain', 'grant-without-correct', 'warning', true],
    ['Empty', 'grant-shape', 'error', false],
    ['Enum', 'extensible-enum-values', 'error', false],
    ['Sub', 'event-subscription-binding', 'error', false],
    ['Group', 'service-group-autodeploy', 'warning', false],
    ['Approval', 'workflow-outcome-menu-item', 'error', true],
    ['Ref', 'reference-identity', 'warning', true],
    ['Tbl', 'index-virtual-field', 'error', false],
    ['Srv', 'platform-change', 'error', true],
    ['Agg', 'platform-change', 'error', false],
];

module.exports = {
    prefix,
    cases: [
        {
            name: 'setup: one valid object per defect',
            standard: '-',
            calls: [
                create('AxMenuItemAction', 'Act', { properties: { Label, ObjectType: 'Class', Object: 'XvsDemoPostController' } }),
                create('AxMenuItemAction', 'Approve', { properties: { Label, ObjectType: 'Class', Object: 'WorkflowWorkItemActionManager' } }),
                create('AxMenuItemDisplay', 'Disp', { properties: { Label, Object: 'XvsDemoGroup' } }),
                create('AxSecurityPrivilege', 'Maintain', { properties: { Label }, entryPoints: [{ objectType: 'MenuItemDisplay', objectName: p('Disp'), grant: 'Read,Update,Create,Delete' }] }),
                create('AxSecurityPrivilege', 'Empty', { properties: { Label } }),
                create('AxEnum', 'Enum', { properties: { Label, IsExtensible: 'Yes' }, enumValues: [{ name: 'A', value: 0 }, { name: 'B', value: 1 }] }),
                create('AxEventSubscription', 'Sub', {}),
                create('AxServiceGroup', 'Group', {}),
                create('AxQuery', 'Query', { dataSources: [{ name: 'XvsDemoGroup', table: 'XvsDemoGroup' }] }),
                create('AxClass', 'Document', { declaration: `class ${p('Document')} extends WorkflowDocument\n{\n}`,
                    methods: [`public QueryName getQueryName()\n{\n    return queryStr(${p('Query')});\n}`] }),
                create('AxClass', 'SubmitManager', { declaration: `class ${p('SubmitManager')}\n{\n}`, methods: ['public static void main(Args _args)\n{\n}'] }),
                create('AxMenuItemAction', 'Resubmit', { properties: { Label, ObjectType: 'Class', Object: p('SubmitManager') } }),
                create('AxMenuItemAction', 'Delegate', { properties: { Label, ObjectType: 'Class', Object: 'WorkflowWorkItemActionManager' } }),
                create('AxWorkflowApproval', 'Approval', { properties: { Label, Document: p('Document'), DocumentPreviewFieldGroup: 'Overview',
                    DocumentMenuItem: 'XvsDemoGroup', ResubmitMenuItem: p('Resubmit'), DelegateMenuItem: p('Delegate') }, outcomes: [{ name: 'Approve', actionMenuItem: p('Approve') }, { name: 'Reject', enabled: 'No' }, { name: 'RequestChange', enabled: 'No' }] }),
                create('AxReference', 'Ref', { properties: { AssemblyName: 'Newtonsoft.Json' } }),
                create('AxTable', 'Tbl', { properties: { Label }, fields: [{ name: 'Code', fieldType: 'String' }], indexes: [{ name: 'CodeIdx', fields: ['Code'] }] }),
                create('AxClass', 'Srv', { declaration: `class ${p('Srv')}\n{\n}`, methods: ['public server static void main(Args _args)\n{\n}'] }),
                create('AxClass', 'Agg', { declaration: `class ${p('Agg')}\n{\n}`, methods: ['public void run()\n{\n    XvsDemoGroup g;\n    ttsbegin;\n    update_recordset g\n        setting Description = maxof(g.Description);\n    ttscommit;\n}'] }),
            ],
            check(results) {
                const bad = results.map((r, i) => (r.isError ? `[${i}] ${r.text.slice(0, 250)}` : '')).filter(Boolean);
                return bad.length ? `setup failed: ${bad.join(' | ')}` : undefined;
            },
        },
        {
            name: 'seed the old defects with the element designer',
            standard: '-',
            async run(call, ctx) {
                const failed = [];
                for (const [objectType, name, path, property, value] of seeds) {
                    const r = await ctx.bridge('set_element_property', { objectType, objectName: p(name), path, property, value });
                    if (!r.success) failed.push(`${name}.${[...path, property].join('.')}=${value}: ${r.message}`);
                }
                // An entry point without a grant (the designer adds it with an empty grant).
                const r = await ctx.bridge('add_element_node', { objectType: 'AxSecurityPrivilege', objectName: p('Empty'), path: ['EntryPoints'],
                    typeName: 'AxSecurityEntryPointReference', name: p('Act'), properties: { ObjectType: 'MenuItemAction', ObjectName: p('Act') } });
                if (!r.success) failed.push(`Empty entry point: ${r.message}`);
                return failed.length ? failed.join(' | ') : undefined;
            },
        },
        {
            name: 'the check reports each defect with its rule, severity and fix',
            standard: 'menu items: 0 of 18,423 use Project, no action item sets more than one *Permissions to No; grants: 0 of 30,285 entry points lack Correct in full control, '
                + 'no standard grant is empty; 2,119 of 2,133 extensible enums number their values; 0 standard event subscriptions; '
                + '41 of 58 service groups AutoDeploy Yes; 0 of 116 approvals enable an outcome without menu item; references carry the assembly\'s identity',
            async run(call, ctx) {
                const list = await findings(ctx);
                const problems = [];
                for (const [name, rule, severity, safe] of expected) {
                    const f = find(list, name, rule);
                    if (!f) { problems.push(`${name}: no ${rule}`); continue; }
                    if (f.severity !== severity) problems.push(`${name} ${rule}: severity ${f.severity}`);
                    if (f.safeFix !== safe) problems.push(`${name} ${rule}: safeFix ${f.safeFix}`);
                    if (!f.standard || !f.fix) problems.push(`${name} ${rule}: no standard or fix`);
                }
                const extra = list.filter(f => !expected.some(([n, r]) => f.objectName === p(n) && f.rule === r));
                if (extra.length) problems.push(`unexpected: ${extra.map(f => `${f.objectName} ${f.rule}: ${f.message.slice(0, 150)}`).join('; ')}`);
                return problems.length ? problems.join(' | ') : undefined;
            },
        },
        {
            name: 'the upgrade report lists platform changes in the model\'s code',
            standard: 'Microsoft\'s platform update notes (Resources/PlatformChanges.json)',
            async run(call) {
                const r = await call('xpp_find_deprecations', { modelName: 'testcust' });
                if (r.isError) return `report failed: ${r.text.slice(0, 300)}`;
                const section = r.text.slice(r.text.indexOf('Platform changes'));
                if (!/client-server-modifiers/.test(section) || !section.includes(p('Srv'))) return `no client/server finding: ${section.slice(0, 500)}`;
                if (!/update-recordset-aggregate/.test(section) || !section.includes(p('Agg'))) return `no update_recordset finding: ${section.slice(0, 800)}`;
                return undefined;
            },
        },
        {
            name: 'the tool refuses fix: true without a selection, and lists findings by rule',
            standard: '-',
            async run(call) {
                const refused = await call('xpp_check_conformance', { modelName: 'testcust', fix: true });
                if (!refused.isError || !/select: 'safe'/.test(refused.text)) return `fix without selection: ${refused.text.slice(0, 300)}`;
                const listed = await call('xpp_check_conformance', { modelName: 'testcust', rule: 'menu-item-license' });
                return listed.isError || !/By rule: .*menu-item-license/.test(listed.text) || !listed.text.includes(p('Act'))
                    ? `check: ${listed.text.slice(0, 400)}` : undefined;
            },
        },
        {
            name: 'safe fixes are applied through the metadata API; manual findings stay',
            standard: 'the standard values: View Universal / Maintain Enterprise, *Permissions Auto, full control with Correct, unused outcomes disabled, the assembly\'s identity',
            async run(call, ctx) {
                const fixes = expected.map(([name, rule]) => ({ objectName: p(name), rule }));
                const r = await ctx.bridge('fix_conformance', { modelName: 'testcust', fixes });
                if (!r.success) return `fix_conformance: ${r.message}`;
                if (r.skipped.length) return `skipped: ${JSON.stringify(r.skipped).slice(0, 400)}`;
                const manual = new Set(r.manual.map(m => `${m.objectName} ${m.rule}`));
                const problems = [];
                for (const [name, rule, , safe] of expected) {
                    if (!safe && !manual.has(`${p(name)} ${rule}`)) problems.push(`${name} ${rule} not reported as manual`);
                }
                const after = await findings(ctx);
                for (const [name, rule, , safe] of expected) {
                    const still = !!find(after, name, rule);
                    if (safe === still) problems.push(`${name} ${rule}: ${safe ? 'still reported after the fix' : 'gone although manual'}`);
                }
                const act = await ctx.element('AxMenuItemAction', p('Act'));
                if (act.prop('MaintainUserLicense') !== 'Enterprise') problems.push(`Act MaintainUserLicense ${act.prop('MaintainUserLicense')}`);
                const approval = await ctx.element('AxWorkflowApproval', p('Approval'));
                if (approval.sub('Deny')?.prop('Enabled') !== 'No' && !/Enabled = No/.test(approval.named('Deny')?.text ?? '')) problems.push('Deny still enabled');
                return problems.length ? problems.join(' | ') : undefined;
            },
        },
    ],
};
