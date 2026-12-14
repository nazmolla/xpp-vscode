// Conformance: what the tools tell an agent after a save (no false "Validation: FAILED"), which platform validator results
// block a save, what xpp_validate_object reports, and input keys a handler ignores. Also a read-output round-trip check
// (report only: it lists the types whose read JSON does not survive being sent back as an update).
// Rules rest on Microsoft's Metadata.Validation (10.0.2790.108) and on the standard objects in PackagesLocalDirectory.
'use strict';
const prefix = 'XvsCfVal';
const M = 'testcust';

const create = (objectType, objectName, extra) => ({ name: 'xpp_create_object', arguments: { objectType, objectName, modelName: M, ...extra } });
const falseFailure = r => r.isError || /Validation failed|Validation: FAILED|expected to exist, not found/i.test(r.text);
const short = t => t.replace(/\s+/g, ' ').slice(0, 400);

/** The JSON value (object or array) starting at `start` in `text` (balanced brackets), or undefined. */
function jsonAt(text, start) {
    let depth = 0, inString = false, escaped = false;
    for (let i = start; i < text.length; i++) {
        const ch = text[i];
        if (inString) {
            if (escaped) escaped = false;
            else if (ch === '\\') escaped = true;
            else if (ch === '"') inString = false;
        } else if (ch === '"') inString = true;
        else if (ch === '{' || ch === '[') depth++;
        else if ((ch === '}' || ch === ']') && --depth === 0) {
            try { return JSON.parse(text.slice(start, i + 1)); } catch { return undefined; }
        }
    }
    return undefined;
}

/** The sections of xpp_read_object output that say `(use in "<parameter>" parameter)`, as { parameter: value }. */
function reusableSections(text) {
    const found = {};
    const re = /^=== [^\n]*\(use in "(\w+)" parameter\) ===\s*$/gm;
    let m;
    while ((m = re.exec(text))) {
        const start = text.slice(re.lastIndex).search(/[{[]/);
        if (start < 0) continue;
        const value = jsonAt(text, re.lastIndex + start);
        if (value !== undefined) found[m[1]] = value;
    }
    return found;
}

/** An element dump without indentation and line-ending differences, for comparing two saves of the same object. */
const normalizeDump = x => (x || '').replace(/\r/g, '').replace(/^\s+/gm, '').trim();

/**
 * Read-output round trip: reads an object, sends every section the read output marks `(use in "<parameter>" parameter)`
 * back as xpp_update_object and diffs the saved element (dump_element before and after). Returns undefined when it round-trips, otherwise
 * a short description of what changed or why the update was refused.
 */
async function roundTrip(call, { dump }, objectType, objectName) {
    const before = await dump(objectType, objectName);
    if (!before) return 'object not saved';
    const read = await call('xpp_read_object', { objectType, objectName });
    if (read.isError) return `read failed: ${short(read.text)}`;
    const sections = reusableSections(read.text);
    if (!Object.keys(sections).length) return 'read output has no "use in" section to send back';
    let upd = await call('xpp_update_object', { objectType, objectName, ...sections });
    let note = '';
    if (upd.isError) {
        // Lists of existing items go through update<Key> on xpp_update_object; retry the way the refusal says.
        const remap = {};
        for (const m of upd.text.matchAll(/(\w+)\[\d+\][\s\S]*?(?:use|via) '(\w+)'/g)) remap[m[1]] = m[2];
        if (Object.keys(remap).length) {
            const args = { objectType, objectName };
            for (const [k, v] of Object.entries(sections)) args[remap[k] || k] = v;
            upd = await call('xpp_update_object', args);
            note = ` (sent as ${Object.entries(remap).map(([a, b]) => `${a}->${b}`).join(', ')})`;
        }
    }
    if (upd.isError) return `update with the read JSON refused${note}: ${short(upd.text)}`;
    const after = await dump(objectType, objectName);
    if (normalizeDump(before) === normalizeDump(after)) return note ? `round-trips only${note}` : undefined;
    const a = normalizeDump(before).split('\n'), b = normalizeDump(after).split('\n');
    const removed = a.filter(l => !b.includes(l)).slice(0, 4), added = b.filter(l => !a.includes(l)).slice(0, 4);
    return `metadata changed${note}: -[${removed.join(' ')}] +[${added.join(' ')}]`;
}

module.exports = {
    prefix,
    roundTrip,
    cases: [
        // ── False "Validation: FAILED" after correct saves (audit datamodel V1, D1, Q1) ──
        {
            name: 'view with mapped fields and a joined data source reports no false failure (V1)',
            standard: 'a view field maps DataSource.DataField; child data sources are nested under their parent (every standard view)',
            calls: [create('AxView', `${prefix}View`, {
                properties: { Label: '@XvsDemoLabels:Group' },
                dataSources: [
                    { name: 'XvsDemoGroup', table: 'XvsDemoGroup' },
                    { name: 'CustGroup', table: 'CustGroup', parentDataSource: 'XvsDemoGroup', joinMode: 'InnerJoin', relations: false },
                ],
                fields: [
                    { name: 'GroupId', dataSource: 'XvsDemoGroup', dataField: 'XvsDemoGroupId' },
                    { name: 'Description', dataSource: 'XvsDemoGroup', dataField: 'Description' },
                    { name: 'CustGroupName', dataSource: 'CustGroup', dataField: 'Name' },
                ],
            })],
            async check([r], { exists }) {
                if (!await exists('AxView', `${prefix}View`)) return `not saved: ${short(r.text)}`;
                if (falseFailure(r)) return `correct view reported as failed: ${short(r.text)}`;
            },
        },
        {
            name: 'data entity with mapped fields reports no false failure (D1)',
            standard: 'entity fields map DataSource.DataField, not table fields of the entity itself',
            calls: [create('AxDataEntityView', `${prefix}Entity`, {
                properties: { Label: '@XvsDemoLabels:Group', IsPublic: 'No' },
                dataSources: [{ name: 'XvsDemoGroup', table: 'XvsDemoGroup' }],
                fields: [
                    { name: 'GroupId', dataSource: 'XvsDemoGroup', dataField: 'XvsDemoGroupId' },
                    { name: 'Description', dataSource: 'XvsDemoGroup', dataField: 'Description' },
                ],
            })],
            async check([r], { exists }) {
                if (!await exists('AxDataEntityView', `${prefix}Entity`)) return `not saved: ${short(r.text)}`;
                if (falseFailure(r)) return `correct entity reported as failed: ${short(r.text)}`;
            },
        },
        {
            name: 'query with a child data source and a range without value reports no false failure (Q1)',
            standard: 'query child data sources are nested; a range without Value is valid (filled at run time)',
            calls: [
                create('AxQuery', `${prefix}Query`, {
                    dataSources: [
                        { name: 'XvsDemoGroup', table: 'XvsDemoGroup', ranges: [{ field: 'Status' }] },
                        { name: 'CustGroup', table: 'CustGroup', parentDataSource: 'XvsDemoGroup', joinMode: 'ExistsJoin', relations: false },
                    ],
                }),
                {
                    name: 'xpp_update_object', arguments: {
                        objectType: 'AxQuery', objectName: `${prefix}Query`,
                        dataSources: [{ name: 'CustGroup2', table: 'CustGroup', parentDataSource: 'XvsDemoGroup', joinMode: 'NoExistsJoin', relations: false }],
                    },
                },
            ],
            async check([c, u], { exists }) {
                if (!await exists('AxQuery', `${prefix}Query`)) return `not saved: ${short(c.text)}`;
                if (falseFailure(c)) return `correct query create reported as failed: ${short(c.text)}`;
                if (falseFailure(u)) return `correct query update reported as failed: ${short(u.text)}`;
            },
        },
        {
            name: 'view extension field mapped to a base data source reports no false failure',
            standard: 'view extension fields map DataSource.DataField of the base view',
            calls: [create('AxViewExtension', `LogisticsPostalAddressView.${prefix}`, {
                fields: [{ name: `${prefix}County`, dataSource: 'LogisticsPostalAddress', dataField: 'County' }],
            })],
            async check([r], { exists }) {
                if (!await exists('AxViewExtension', `LogisticsPostalAddressView.${prefix}`)) return `not saved: ${short(r.text)}`;
                if (falseFailure(r)) return `correct view extension reported as failed: ${short(r.text)}`;
            },
        },
        {
            name: 'standard objects pass xpp_validate_object (no blocking result from a crashed validator)',
            standard: 'standard objects are correct; the report validator throws without a built business logic DLL',
            calls: [['AxReport', 'CustAgingReport'], ['AxCompositeDataEntityView', 'SalesOrderV2Entity'], ['AxView', 'CustTableCube'],
                ['AxMenuItemAction', 'CustCollectionLetterPost'], ['AxWorkflowCategory', 'CustCategory']]
                .map(([objectType, objectName]) => ({ name: 'xpp_validate_object', arguments: { objectType, objectName } })),
            check(results) {
                const bad = results.filter(r => r.isError || /Validation failed/i.test(r.text));
                if (bad.length) return `standard objects reported as failed: ${bad.map(r => short(r.text)).join(' | ')}`;
            },
        },

        // ── Platform results that mean the object is broken block the save (audit-other cross-cutting 1, metadata-audit §2) ──
        {
            name: 'workflow provider without ProviderClass is refused (RequiredProperty)',
            standard: 'Microsoft logs it through AxWorkflowValidatorBase.LogWorkflowError; 0 standard providers lack ProviderClass',
            calls: [create('AxWorkflowDueDateCalculationProvider', `${prefix}DueDate`, { properties: { Label: '@XvsDemoLabels:Group' } })],
            async check([r], { exists }) {
                if (await exists('AxWorkflowDueDateCalculationProvider', `${prefix}DueDate`)) return `saved although ProviderClass is missing: ${short(r.text)}`;
                if (!r.isError || !/ProviderClass/.test(r.text)) return `not reported as an error about ProviderClass: ${short(r.text)}`;
            },
        },
        {
            name: 'string EDT above the maximum size is refused (InvalidIntegerValue)',
            standard: 'no standard string EDT exceeds the platform maximum string size',
            calls: [create('AxEdt', `${prefix}TooLong`, { properties: { EdtType: 'String', StringSize: '5000', Label: '@XvsDemoLabels:Group' } })],
            async check([r], { exists }) {
                if (await exists('AxEdt', `${prefix}TooLong`)) return `saved with StringSize 5000: ${short(r.text)}`;
                if (!r.isError || !/StringSize/.test(r.text)) return `not reported as an error about StringSize: ${short(r.text)}`;
            },
        },
        {
            name: 'action menu item on a class without main is refused (MethodDoesNotExistOnClass)',
            standard: '4,357 of 4,498 standard class action items have main on the class; 63 point at custom API (ICustomAPI) or Copilot chat action classes their frameworks run; 11 have neither',
            calls: [create('AxMenuItemAction', `${prefix}NoMain`, {
                properties: { Label: '@XvsDemoLabels:Post', ObjectType: 'Class', Object: 'XvsDemoPostContract' },
            })],
            async check([r], { exists }) {
                if (await exists('AxMenuItemAction', `${prefix}NoMain`)) return `saved pointing at a class without main: ${short(r.text)}`;
                if (!r.isError || !/main/.test(r.text)) return `not reported as an error about main: ${short(r.text)}`;
            },
        },
        {
            name: 'action menu item on a class created in the same session (not compiled yet) is saved',
            standard: 'the main/static/signature/exists checks read metadata, not compiled code (verified: no false positive)',
            calls: [
                create('AxClass', `${prefix}Fresh`, { declaration: `internal final class ${prefix}Fresh extends RunBaseBatch\n{\n}`, methods: ['public static void main(Args _args)\n{\n}'] }),
                create('AxMenuItemAction', `${prefix}FreshItem`, { properties: { Label: '@XvsDemoLabels:Post', ObjectType: 'Class', Object: `${prefix}Fresh` } }),
            ],
            async check([c, m], { exists }) {
                if (!await exists('AxClass', `${prefix}Fresh`)) return `class not saved: ${short(c.text)}`;
                if (m.isError || !await exists('AxMenuItemAction', `${prefix}FreshItem`)) return `refused for an uncompiled but correct class: ${short(m.text)}`;
            },
        },
        {
            name: 'action menu item on a controller with main is saved',
            standard: 'standard batch action items point at controllers with a static main(Args)',
            calls: [create('AxMenuItemAction', `${prefix}Post`, {
                properties: { Label: '@XvsDemoLabels:Post', ObjectType: 'Class', Object: 'XvsDemoPostController' },
            })],
            async check([r], { exists }) {
                if (!await exists('AxMenuItemAction', `${prefix}Post`)) return `not saved: ${short(r.text)}`;
                if (r.isError) return `reported as an error: ${short(r.text)}`;
            },
        },
        {
            name: 'advisory platform warning still saves, and xpp_validate_object repeats it',
            standard: 'EdtExtensionEdtStringSizeSmallerThanBase is a warning in Microsoft\'s AxEdtValidator (the smaller size is ignored)',
            calls: [
                create('AxEdt', `${prefix}Short`, { properties: { EdtType: 'String', Extends: 'Name', StringSizeIsExtensible: 'Yes', StringSize: '10', Label: '@XvsDemoLabels:Group' } }),
                { name: 'xpp_validate_object', arguments: { objectType: 'AxEdt', objectName: `${prefix}Short` } },
            ],
            async check([c, v], { exists }) {
                if (!await exists('AxEdt', `${prefix}Short`)) return `advisory warning blocked the save: ${short(c.text)}`;
                if (!/WARNING/i.test(c.text)) return `create did not report the platform warning: ${short(c.text)}`;
                if (v.isError) return `validate failed for an advisory warning: ${short(v.text)}`;
                if (!/StringSize|SmallerThanBase/i.test(v.text)) return `validate did not repeat the platform warning: ${short(v.text)}`;
            },
        },
        {
            name: 'field group listing a display method saves, and an unrelated update is not blocked by it (#22)',
            standard: 'standard field groups list display/edit methods of the table next to fields (e.g. CustTable groups list name)',
            calls: [
                create('AxTable', `${prefix}Disp`, {
                    properties: { Label: '@XvsDemoLabels:Group', TableGroup: 'Main' },
                    fields: [{ name: 'PONumber', fieldType: 'String', extendedDataType: 'Name' }, { name: 'Qty', fieldType: 'Real', extendedDataType: 'Qty' }],
                    methods: ['public display Qty LineQty()\n{\n    return this.Qty;\n}'],
                    fieldGroups: [{ name: 'Grid', fields: ['PONumber', 'Qty', 'LineQty'] }],
                }),
                { name: 'xpp_update_object', arguments: { objectType: 'AxTable', objectName: `${prefix}Disp`, indexes: [{ name: 'PONumberIdx', allowDuplicates: true, fields: ['PONumber'] }] } },
                { name: 'xpp_update_object', arguments: { objectType: 'AxTable', objectName: `${prefix}Disp`, fieldGroups: [{ name: 'Bad', fields: ['NoSuchMember'] }] } },
            ],
            async check([c, u, bad], { exists }) {
                if (c.isError || !await exists('AxTable', `${prefix}Disp`)) return `table with a display method in a field group refused: ${short(c.text)}`;
                if (u.isError) return `index-only update blocked: ${short(u.text)}`;
                if (!bad.isError || !/NoSuchMember/.test(bad.text)) return `unknown field group member accepted: ${short(bad.text)}`;
            },
        },
        {
            name: 'xpp_validate_object is never PASSED when the platform reports a blocking problem',
            standard: 'an action item whose class lost main is broken (MethodDoesNotExistOnClass)',
            async run(call, { exists }) {
                const cls = `${prefix}Runner`, item = `${prefix}Run`;
                let r = await call('xpp_create_object', {
                    objectType: 'AxClass', objectName: cls, modelName: M, declaration: `internal final class ${cls}\n{\n}`,
                    methods: ['public static void main(Args _args)\n{\n}'],
                });
                if (!await exists('AxClass', cls)) return `helper class not saved: ${short(r.text)}`;
                r = await call('xpp_create_object', { objectType: 'AxMenuItemAction', objectName: item, modelName: M, properties: { Label: '@XvsDemoLabels:Post', ObjectType: 'Class', Object: cls } });
                if (!await exists('AxMenuItemAction', item)) return `menu item not saved: ${short(r.text)}`;
                r = await call('xpp_update_object', { objectType: 'AxClass', objectName: cls, removeMethodNames: ['main'] });
                if (r.isError) return `could not remove main: ${short(r.text)}`;
                const v = await call('xpp_validate_object', { objectType: 'AxMenuItemAction', objectName: item });
                if (/passed/i.test(v.text) && !/fail/i.test(v.text)) return `validate PASSED for a broken menu item: ${short(v.text)}`;
                if (!/main/.test(v.text)) return `validate does not name the problem: ${short(v.text)}`;
            },
        },

        // ── Input keys a handler ignores are reported (audit datamodel cross-cutting 2, A6) ──
        {
            name: 'misspelled item key is reported with the allowed keys',
            standard: 'unknown keys used to be ignored silently (e.g. fields[].mandatry, relations[].cardinality)',
            calls: [create('AxTable', `${prefix}Table`, {
                properties: { Label: '@XvsDemoLabels:Group' },
                fields: [{ name: 'GroupId', extendedDataType: 'XvsDemoGroupId', mandatry: 'Yes' }],
            })],
            async check([r], { exists }) {
                // Reported as a warning (object saved) where a handler only ignores the key, refused where the
                // handler itself rejects unknown keys (tables): either way the key and the allowed keys are named.
                if (!r.isError && !await exists('AxTable', `${prefix}Table`)) return `not saved: ${short(r.text)}`;
                if (!/mandatry/.test(r.text)) return `ignored key 'mandatry' not reported: ${short(r.text)}`;
                if (!/extendedDataType/.test(r.text.slice(r.text.indexOf('mandatry')))) return `allowed keys not listed: ${short(r.text)}`;
            },
        },

        // ── Read output → update round trip (report only) ──
        {
            name: 'read output round trip (report only; lists the types that do not round-trip)',
            standard: 'tool output tells agents to reuse read JSON as update input',
            async run(call, ctx) {
                const { exists } = ctx;
                const objects = [
                    ['AxEnum', `${prefix}RtEnum`, { properties: { Label: '@XvsDemoLabels:Group', IsExtensible: 'Yes' }, enumValues: [{ name: 'Open', label: '@XvsDemoLabels:Group' }, { name: 'Closed', label: '@XvsDemoLabels:Group' }] }],
                    ['AxEdt', `${prefix}RtEdt`, { properties: { EdtType: 'String', StringSize: '20', Label: '@XvsDemoLabels:Group' } }],
                    ['AxTable', `${prefix}RtTable`, {
                        properties: { Label: '@XvsDemoLabels:Group', TableGroup: 'Group' },
                        fields: [{ name: 'GroupId', extendedDataType: 'XvsDemoGroupId' }, { name: 'Status', enumType: 'XvsDemoStatus' }],
                        indexes: [{ name: 'GroupIdx', allowDuplicates: false, alternateKey: true, fields: ['GroupId'] }],
                        fieldGroups: [{ name: 'Overview', label: '@XvsDemoLabels:Group', fields: ['GroupId', 'Status'] }],
                        relations: [{ name: 'XvsDemoGroup', relatedTable: 'XvsDemoGroup', constraints: [{ field: 'GroupId', relatedField: 'XvsDemoGroupId' }] }],
                    }],
                    ['AxView', `${prefix}View`],
                    ['AxQuery', `${prefix}Query`],
                    ['AxDataEntityView', `${prefix}Entity`],
                    ['AxMenuItemDisplay', `${prefix}RtDisplay`, { properties: { Label: '@XvsDemoLabels:Group', Object: 'XvsDemoGroup' } }],
                    ['AxMenuItemAction', `${prefix}Post`],
                    ['AxSecurityPrivilege', `${prefix}RtPriv`, { properties: { Label: '@XvsDemoLabels:Group' }, entryPoints: [{ name: 'XvsDemoGroup', objectType: 'MenuItemDisplay', objectName: 'XvsDemoGroup', grant: 'Read' }] }],
                    ['AxSecurityDuty', `${prefix}RtDuty`, { properties: { Label: '@XvsDemoLabels:Group' }, privileges: [`${prefix}RtPriv`] }],
                    ['AxSecurityRole', `${prefix}RtRole`, { properties: { Label: '@XvsDemoLabels:Group' }, duties: [`${prefix}RtDuty`] }],
                    ['AxMenu', `${prefix}RtMenu`, { properties: { Label: '@XvsDemoLabels:Group' }, menuElements: [{ name: 'XvsDemoGroup', elementType: 'MenuItem', menuItemName: 'XvsDemoGroup', menuItemType: 'Display' }] }],
                    ['AxTableExtension', `CustGroup.${prefix}Rt`, { fields: [{ name: `${prefix}Note`, extendedDataType: 'Name' }] }],
                    ['AxEdtExtension', `Name.${prefix}Rt`, { properties: { Label: '@XvsDemoLabels:Group' } }],
                    ['AxEnumExtension', `AccountOrder.${prefix}Rt`, { enumValues: [{ name: `${prefix}RtValue`, label: '@XvsDemoLabels:Group' }] }],
                    ['AxClass', `${prefix}RtClass`, { declaration: `internal final class ${prefix}RtClass\n{\n}`, methods: ['public void run()\n{\n}'] }],
                    ['AxForm', `${prefix}RtForm`, { properties: { Caption: '@XvsDemoLabels:Group' }, dataSources: [{ name: 'XvsDemoGroup', table: 'XvsDemoGroup' }] }],
                    ['AxMap', `${prefix}RtMap`, { properties: { Label: '@XvsDemoLabels:Group' }, fields: [{ name: 'GroupId', extendedDataType: 'XvsDemoGroupId' }] }],
                    ['AxTile', `${prefix}RtTile`, { properties: { Label: '@XvsDemoLabels:Group', MenuItemName: 'XvsDemoGroup', MenuItemType: 'Display' } }],
                    ['AxConfigurationKey', `${prefix}RtKey`, { properties: { Label: '@XvsDemoLabels:Group' } }],
                ];
                const report = [];
                for (const [type, name, extra] of objects) {
                    if (extra && !await exists(type, name)) await call('xpp_create_object', { objectType: type, objectName: name, modelName: M, ...extra });
                    let res;
                    try { res = await roundTrip(call, ctx, type, name); } catch (err) { res = `threw: ${err.message}`; }
                    report.push(`${res ? 'NO ' : 'OK '} ${type} ${name}${res ? `: ${res}` : ''}`);
                }
                console.log('     round trip:\n' + report.map(l => `       ${l}`).join('\n'));
                return undefined;
            },
        },
    ],
};
