// Conformance: unknown input keys refuse a create or update (nothing is saved) and name the keys allowed there, while the
// keys Tools.json documents are accepted. Covers handlers that read items through PatchJsonReader (views, menus) and
// through the security readers (privilege entry points).
'use strict';
const prefix = 'XvsCfKeys';
const M = 'testcust';

const create = (objectType, objectName, extra) => ({ name: 'xpp_create_object', arguments: { objectType, objectName, modelName: M, ...extra } });
const short = t => t.replace(/\s+/g, ' ').slice(0, 400);

/** Refused, not saved, names the unknown key and lists an allowed key of that position. */
async function refused(r, exists, type, name, key, allowedKey) {
    if (!r.isError) return `saved despite unknown key '${key}': ${short(r.text)}`;
    if (await exists(type, name)) return `${type} ${name} exists after a refused create`;
    if (!r.text.includes(key)) return `unknown key '${key}' not named: ${short(r.text)}`;
    if (!/Nothing was saved/.test(r.text)) return `does not say nothing was saved: ${short(r.text)}`;
    const after = r.text.slice(r.text.indexOf(key));
    if (!after.includes(allowedKey)) return `allowed keys (e.g. ${allowedKey}) not listed: ${short(r.text)}`;
}

module.exports = {
    prefix,
    cases: [
        {
            name: 'unknown key is refused: view field (labell)',
            standard: 'Tools.json documents every key the handlers read; an unknown key used to be saved without it',
            calls: [create('AxView', `${prefix}View`, {
                properties: { Label: '@XvsDemoLabels:Group' },
                dataSources: [{ name: 'CustGroup', table: 'CustGroup' }],
                fields: [{ name: 'CustGroup', dataSource: 'CustGroup', dataField: 'CustGroup', labell: '@XvsDemoLabels:Group' }],
            })],
            async check([r], { exists }) {
                return refused(r, exists, 'AxView', `${prefix}View`, 'labell', 'label');
            },
        },
        {
            name: 'unknown key is refused: privilege entry point (grnt)',
            standard: 'an entry point without its grant falls back to the default grant, silently changing access',
            calls: [create('AxSecurityPrivilege', `${prefix}PrivView`, {
                properties: { Label: '@XvsDemoLabels:Group' },
                entryPoints: [{ name: 'XvsDemoGroup', objectType: 'MenuItemDisplay', objectName: 'XvsDemoGroup', grnt: 'Read' }],
            })],
            async check([r], { exists }) {
                return refused(r, exists, 'AxSecurityPrivilege', `${prefix}PrivView`, 'grnt', 'grant');
            },
        },
        {
            name: 'unknown key is refused: menu element (menuItemNme)',
            standard: 'a menu element with a misspelled menu item name used to fall back to its name',
            calls: [create('AxMenu', `${prefix}Menu`, {
                properties: { Label: '@XvsDemoLabels:Group' },
                menuElements: [{ name: 'XvsDemoGroup', elementType: 'MenuItem', menuItemNme: 'XvsDemoGroup', menuItemType: 'Display' }],
            })],
            async check([r], { exists }) {
                return refused(r, exists, 'AxMenu', `${prefix}Menu`, 'menuItemNme', 'menuItemName');
            },
        },
        {
            name: 'documented keys are accepted: view, privilege and menu',
            standard: 'the same objects with the documented keys save without an unknown-key message',
            calls: [
                create('AxView', `${prefix}ViewOk`, {
                    properties: { Label: '@XvsDemoLabels:Group' },
                    dataSources: [{ name: 'CustGroup', table: 'CustGroup', dynamicFields: false, fields: ['CustGroup', 'Name'] }],
                    fields: [{ name: 'CustGroup', dataSource: 'CustGroup', dataField: 'CustGroup', label: '@XvsDemoLabels:Group', helpText: '@XvsDemoLabels:Group' }],
                }),
                create('AxSecurityPrivilege', `${prefix}PrivOkView`, {
                    properties: { Label: '@XvsDemoLabels:Group' },
                    entryPoints: [{ name: 'XvsDemoGroup', objectType: 'MenuItemDisplay', objectName: 'XvsDemoGroup', grant: 'Read' }],
                }),
                create('AxMenu', `${prefix}MenuOk`, {
                    properties: { Label: '@XvsDemoLabels:Group' },
                    menuElements: [{ name: 'XvsDemoGroup', elementType: 'MenuItem', menuItemName: 'XvsDemoGroup', menuItemType: 'Display', position: 'end' }],
                }),
            ],
            async check(results, { exists }) {
                const names = [['AxView', `${prefix}ViewOk`], ['AxSecurityPrivilege', `${prefix}PrivOkView`], ['AxMenu', `${prefix}MenuOk`]];
                for (let i = 0; i < results.length; i++) {
                    const r = results[i];
                    if (r.isError) return `${names[i][1]} refused: ${short(r.text)}`;
                    if (/nknown input keys|NOT applied/.test(r.text)) return `${names[i][1]} reports a documented key as unknown: ${short(r.text)}`;
                    if (!await exists(...names[i])) return `${names[i][1]} not saved`;
                }
            },
        },
    ],
};
