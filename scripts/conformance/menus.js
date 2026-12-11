// Conformance: menu items, menu item extensions, menus, menu extensions and tiles.
// Rules rest on a survey of every standard object in PackagesLocalDirectory 10.0.2790.108 (18,423 menu items,
// 81 menus, 226 menu extensions, 773 tiles).
'use strict';
const prefix = 'XvsCfMenu';

const create = (objectType, name, extra) => ({
    name: 'xpp_create_object',
    arguments: { objectType, objectName: name.includes('.') ? name : `${prefix}${name}`, modelName: 'testcust', ...extra },
});
const rejected = async (results, exists, type, name, words) => {
    if (await exists(type, name)) return `saved although it should be rejected: ${results[0].text.slice(0, 300)}`;
    const missing = words.filter(w => !results[0].text.toLowerCase().includes(w.toLowerCase()));
    return missing.length ? `rejected, but the message does not mention ${missing.join(', ')}: ${results[0].text.slice(0, 400)}` : undefined;
};
const warns = async (results, exists, type, name, pattern) => {
    if (!await exists(type, name)) return `not saved: ${results[0].text.slice(0, 300)}`;
    return pattern.test(results[0].text) ? undefined : `no warning matching ${pattern}: ${results[0].text.slice(0, 500)}`;
};
const Label = '@XvsDemoLabels:Post';

module.exports = {
    prefix,
    cases: [
        {
            name: 'MaintainUserLicense Project on an action item is rejected (issue #21)',
            standard: '0 of 18,423 standard menu items use Project, Finance, SCM, HR, Commerce or Functional',
            calls: [create('AxMenuItemAction', 'Act21', { properties: { Label, ObjectType: 'Class', Object: 'XvsDemoPostController', MaintainUserLicense: 'Project', ViewUserLicense: 'Universal' } })],
            check: async (results, { exists }) => rejected(results, exists, 'AxMenuItemAction', `${prefix}Act21`, ['MaintainUserLicense', 'Project']),
        },
        {
            name: 'ViewUserLicense Finance on a display item is rejected',
            standard: '0 of 18,423 standard menu items',
            calls: [create('AxMenuItemDisplay', 'DispFin', { properties: { Label, Object: 'XvsDemoGroup', ViewUserLicense: 'Finance' } })],
            check: async (results, { exists }) => rejected(results, exists, 'AxMenuItemDisplay', `${prefix}DispFin`, ['ViewUserLicense']),
        },
        {
            name: 'a new display item gets View Universal / Maintain Enterprise',
            standard: 'display items: Universal/Enterprise 5,753 of 12,466 (most common); 85% set both',
            calls: [create('AxMenuItemDisplay', 'Disp', { properties: { Label, Object: 'XvsDemoGroup' } })],
            async check(results, { element }) {
                const saved = await element('AxMenuItemDisplay', `${prefix}Disp`);
                if (!saved) return `not saved: ${results[0].text.slice(0, 300)}`;
                const v = saved.prop('ViewUserLicense'), m = saved.prop('MaintainUserLicense');
                return v === 'Universal' && m === 'Enterprise' ? undefined : `licenses View ${v}, Maintain ${m}`;
            },
        },
        {
            name: 'a new action item gets ObjectType Class and the usual licenses',
            standard: 'action items: ObjectType Class 4,416 of 4,522; Maintain Enterprise 2,180, View Universal 3,587',
            calls: [create('AxMenuItemAction', 'Act', { properties: { Label, Object: 'XvsDemoPostController' } })],
            async check(results, { element }) {
                const saved = await element('AxMenuItemAction', `${prefix}Act`);
                if (!saved) return `not saved: ${results[0].text.slice(0, 300)}`;
                const o = saved.prop('ObjectType'), v = saved.prop('ViewUserLicense'), m = saved.prop('MaintainUserLicense');
                return o === 'Class' && v === 'Universal' && m === 'Enterprise' ? undefined : `ObjectType ${o}, View ${v}, Maintain ${m}`;
            },
        },
        {
            name: 'MaintainUserLicense ranking below ViewUserLicense warns',
            standard: 'maintain below view on ~25 of 18,423 standard menu items',
            calls: [create('AxMenuItemDisplay', 'DispLic', { properties: { Label, Object: 'XvsDemoGroup', ViewUserLicense: 'Enterprise', MaintainUserLicense: 'Universal' } })],
            check: async (results, { exists }) => warns(results, exists, 'AxMenuItemDisplay', `${prefix}DispLic`, /WARNING:.*MaintainUserLicense Universal ranks below/),
        },
        {
            name: '*Permissions set on an action item warn',
            standard: 'no standard action item sets more than one of Correct/Create/Update/DeletePermissions; UpdatePermissions 0 of 4,522',
            calls: [create('AxMenuItemAction', 'ActPerm', { properties: { Label, ObjectType: 'Class', Object: 'XvsDemoPostController', UpdatePermissions: 'No', CreatePermissions: 'No' } })],
            check: async (results, { exists }) => warns(results, exists, 'AxMenuItemAction', `${prefix}ActPerm`, /WARNING:.*Permissions=No.*Auto/),
        },
        {
            name: 'an output item on a form is rejected',
            standard: 'output items: ObjectType Class 1,036, SSRSReport 389, Form 0 of 1,435',
            calls: [create('AxMenuItemOutput', 'OutForm', { properties: { Label, ObjectType: 'Form', Object: 'XvsDemoGroup' } })],
            check: async (results, { exists }) => rejected(results, exists, 'AxMenuItemOutput', `${prefix}OutForm`, ['ObjectType']),
        },
        {
            name: 'a display item with ObjectType Page is rejected',
            standard: '0 of 18,423 standard menu items use ObjectType Page',
            calls: [create('AxMenuItemDisplay', 'DispPage', { properties: { Label, ObjectType: 'Page', Object: 'not a page' } })],
            check: async (results, { exists }) => rejected(results, exists, 'AxMenuItemDisplay', `${prefix}DispPage`, ['Page']),
        },
        {
            name: 'an action item without Object is rejected',
            standard: 'Object on 4,475 of 4,522 standard action items (the rest legacy/obsolete)',
            calls: [create('AxMenuItemAction', 'ActNoObj', { properties: { Label } })],
            check: async (results, { exists }) => rejected(results, exists, 'AxMenuItemAction', `${prefix}ActNoObj`, ['Object']),
        },
        {
            name: 'an action item on a class without main is rejected (as for output items)',
            standard: 'the platform rejects output items on a class without main; action items run the same main(Args)',
            calls: [create('AxMenuItemAction', 'ActNoMain', { properties: { Label, ObjectType: 'Class', Object: 'XvsDemoPostContract' } })],
            check: async (results, { exists }) => rejected(results, exists, 'AxMenuItemAction', `${prefix}ActNoMain`, ['main']),
        },
        {
            name: 'an SSRS output item without ReportDesign gets the report\'s only design',
            standard: 'SSRSReport output items carry ReportDesign 388 of 389',
            calls: [create('AxMenuItemOutput', 'OutRpt', { properties: { Label, ObjectType: 'SSRSReport', Object: 'XvsChqReport' } })],
            async check(results, { element }) {
                const saved = await element('AxMenuItemOutput', `${prefix}OutRpt`);
                if (!saved) return `not saved: ${results[0].text.slice(0, 300)}`;
                return saved.prop('ReportDesign') === 'Report' ? undefined : `ReportDesign is ${saved.prop('ReportDesign')}`;
            },
        },
        {
            name: 'a menu item extension with license Project is rejected',
            standard: '0 of 4 standard menu item extensions touch licenses; 0 of 18,423 items use Project',
            calls: [create('AxMenuItemDisplayExtension', `CustTable.${prefix}Ext`, { properties: { MaintainUserLicense: 'Project' } })],
            check: async (results, { exists }) => rejected(results, exists, 'AxMenuItemDisplayExtension', `CustTable.${prefix}Ext`, ['MaintainUserLicense']),
        },
        {
            name: 'a menu item extension cannot change a license (not in Microsoft\'s list of modifiable properties)',
            standard: '0 of 4 standard menu item extensions touch licenses',
            calls: [create('AxMenuItemDisplayExtension', `CustTable.${prefix}Lic`, { properties: { ViewUserLicense: 'Universal' } })],
            check: async (results, { exists }) => rejected(results, exists, 'AxMenuItemDisplayExtension', `CustTable.${prefix}Lic`, ['ViewUserLicense']),
        },
        {
            name: 'a menu item extension with a literal label gets a best-practice warning',
            standard: 'labels are label IDs on standard objects',
            calls: [create('AxMenuItemDisplayExtension', `CustTable.${prefix}Lbl`, { properties: { Label: 'Customers literal' } })],
            check: async (results, { exists }) => warns(results, exists, 'AxMenuItemDisplayExtension', `CustTable.${prefix}Lbl`, /literal text 'Customers literal'/),
        },
        {
            name: 'duplicate menu element names are rejected',
            standard: 'element names are keys of their menu or submenu',
            calls: [create('AxMenu', 'Dup', { properties: { Label }, menuElements: [
                { elementType: 'MenuItem', menuItemName: 'XvsDemoGroup' }, { elementType: 'MenuItem', menuItemName: 'XvsDemoGroup' }] })],
            check: async (results, { exists }) => rejected(results, exists, 'AxMenu', `${prefix}Dup`, ['XvsDemoGroup', 'unique']),
        },
        {
            name: 'a menu with literal labels gets best-practice warnings for the menu and its submenus',
            standard: 'Label on 75 of 81 standard menus, as label IDs',
            calls: [create('AxMenu', 'Lit', { properties: { Label: 'Audit module' }, menuElements: [
                { name: 'Common', elementType: 'SubMenu', label: 'Common', elements: [{ elementType: 'MenuItem', menuItemName: 'XvsDemoGroup' }] }] })],
            async check(results, { exists }) {
                if (!await exists('AxMenu', `${prefix}Lit`)) return `not saved: ${results[0].text.slice(0, 300)}`;
                const t = results[0].text;
                return /Menu XvsCfMenuLit: Label is literal/.test(t) && /Submenu Common: Label is literal/.test(t) ? undefined : `missing literal-label warnings: ${t.slice(0, 500)}`;
            },
        },
        {
            name: 'relabelling a standard module menu warns',
            standard: '0 of 226 standard menu extensions have property modifications',
            calls: [create('AxMenuExtension', `AccountsReceivable.${prefix}Ar`, { properties: { Label: '@XvsDemoLabels:Post' } })],
            check: async (results, { exists }) => warns(results, exists, 'AxMenuExtension', `AccountsReceivable.${prefix}Ar`, /relabels the standard menu AccountsReceivable/),
        },
        {
            name: 'a Standard tile without MenuItemName is rejected',
            standard: 'MenuItemName on 759 of 762 standard Standard/Count tiles',
            calls: [create('AxTile', 'TileEmpty', { properties: { Label } })],
            check: async (results, { exists }) => rejected(results, exists, 'AxTile', `${prefix}TileEmpty`, ['MenuItemName']),
        },
        {
            name: 'a Link tile without URL is rejected',
            standard: 'the one standard Link tile has a URL',
            calls: [create('AxTile', 'TileLink', { properties: { Label, Type: 'Link' } })],
            check: async (results, { exists }) => rejected(results, exists, 'AxTile', `${prefix}TileLink`, ['URL']),
        },
        {
            name: 'a Count tile on an action item warns',
            standard: '1 of 435 standard Count tiles uses an action item (and it has a URL)',
            calls: [create('AxTile', 'TileAct', { properties: { Label, Type: 'Count', MenuItemType: 'Action', MenuItemName: 'XvsDemoPost' } })],
            check: async (results, { exists }) => warns(results, exists, 'AxTile', `${prefix}TileAct`, /WARNING:.*Count tile/),
        },
        {
            name: 'a tile with a literal label gets a best-practice warning',
            standard: 'labels are label IDs on standard tiles',
            calls: [create('AxTile', 'TileLit', { properties: { Label: 'Demo groups', MenuItemName: 'XvsDemoGroup' } })],
            check: async (results, { exists }) => warns(results, exists, 'AxTile', `${prefix}TileLit`, /Tile XvsCfMenuTileLit: Label is literal/),
        },
    ],
};
