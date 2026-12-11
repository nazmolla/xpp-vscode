// Conformance: security (privileges, duties, roles, policies, license codes) and the grants on entry points.
// Rules rest on a survey of every standard object in PackagesLocalDirectory 10.0.2790.108.
'use strict';
const prefix = 'XvsCfSec';

// The permissions an entry point's Grant allows; dump_element shows a grant as "X:[Allow] CD:[Unset] C:[Unset] R:[Allow] ...".
const Permission = { X: 'Invoke', CD: 'Correct', C: 'Create', R: 'Read', U: 'Update', D: 'Delete' };
const grantOf = (el, entry) => [...(el.item('Entry Points', entry)?.prop('Grant') ?? '').matchAll(/(\w+):\[Allow\]/g)]
    .map(m => Permission[m[1]] ?? m[1]).sort().join(',');
const FullControl = 'Correct,Create,Delete,Read,Update';
const privilege = (name, extra) => ({
    name: 'xpp_create_object',
    arguments: { objectType: 'AxSecurityPrivilege', objectName: `${prefix}${name}`, modelName: 'testcust', properties: { Label: '@XvsDemoLabels:Post' }, ...extra },
});
const rejected = async (results, exists, type, name, words) => {
    if (await exists(type, name)) return `saved although it should be rejected: ${results[0].text.slice(0, 300)}`;
    const missing = words.filter(w => !results[0].text.toLowerCase().includes(w.toLowerCase()));
    return missing.length ? `rejected, but the message does not mention ${missing.join(', ')}: ${results[0].text.slice(0, 400)}` : undefined;
};

module.exports = {
    prefix,
    cases: [
        {
            name: 'omitted grant on an action menu item is not Invoke alone (issue #21)',
            standard: '1 of 5,614 standard MenuItemAction entry points grant Invoke alone; 948 Read, 4,046 Correct,Create,Delete,Read,Update',
            calls: [privilege('Post', { entryPoints: [{ objectType: 'MenuItemAction', objectName: 'XvsDemoPost' }] })],
            async check(results, { element }) {
                const saved = await element('AxSecurityPrivilege', `${prefix}Post`);
                if (!saved) return `not saved: ${results[0].text.slice(0, 300)}`;
                const grant = grantOf(saved, 'XvsDemoPost');
                return grant === FullControl ? undefined : `saved grant is ${grant || 'empty'}, expected ${FullControl} (non-View privilege)`;
            },
        },
        {
            name: 'omitted grant on an action menu item in a View privilege is Read',
            standard: 'action entry points in *View privileges: Read (399)',
            calls: [privilege('PostView', { entryPoints: [{ objectType: 'MenuItemAction', objectName: 'XvsDemoPost' }] })],
            async check(results, { element }) {
                const saved = await element('AxSecurityPrivilege', `${prefix}PostView`);
                if (!saved) return `not saved: ${results[0].text.slice(0, 300)}`;
                const grant = grantOf(saved, 'XvsDemoPost');
                return grant === 'Read' ? undefined : `saved grant is ${grant || 'empty'}, expected Read`;
            },
        },
        {
            name: 'omitted grant on a service operation is all six permissions',
            standard: '1,068 of 1,076 standard ServiceOperation entry points grant Correct,Create,Delete,Invoke,Read,Update; 0 Invoke alone',
            calls: [privilege('Svc', { entryPoints: [{ objectType: 'ServiceOperation', objectName: 'AvailabilityService.getAvailabilty' }] })],
            async check(results, { element }) {
                const saved = await element('AxSecurityPrivilege', `${prefix}Svc`);
                if (!saved) return `not saved: ${results[0].text.slice(0, 300)}`;
                const grant = grantOf(saved, 'AvailabilityService_getAvailabilty');
                return grant === 'Correct,Create,Delete,Invoke,Read,Update' ? undefined : `saved grant is ${grant || 'empty'}`;
            },
        },
        {
            name: 'Invoke alone on a display menu item is rejected',
            standard: '0 of 21,862 standard MenuItemDisplay entry points grant Invoke alone',
            calls: [privilege('DispInv', { entryPoints: [{ objectType: 'MenuItemDisplay', objectName: 'XvsDemoGroup', grant: 'Invoke' }] })],
            check: async (results, { exists }) => rejected(results, exists, 'AxSecurityPrivilege', `${prefix}DispInv`, ['Invoke alone']),
        },
        {
            name: 'Invoke alone on an action menu item is rejected',
            standard: '1 of 5,614 standard MenuItemAction entry points (an outlier)',
            calls: [privilege('ActInv', { entryPoints: [{ objectType: 'MenuItemAction', objectName: 'XvsDemoPost', grant: 'Invoke' }] })],
            check: async (results, { exists }) => rejected(results, exists, 'AxSecurityPrivilege', `${prefix}ActInv`, ['Invoke alone']),
        },
        {
            name: 'Invoke alone on a data entity permission is rejected',
            standard: '0 of 11,719 standard data entity permissions grant Invoke alone',
            calls: [privilege('EntInv', { dataEntityPermissions: [{ name: 'CustCustomerGroupEntity', grant: 'Invoke' }] })],
            check: async (results, { exists }) => rejected(results, exists, 'AxSecurityPrivilege', `${prefix}EntInv`, ['Invoke alone']),
        },
        {
            name: 'an empty grant ("None") is rejected',
            standard: '16 of 30,285 standard entry points have no grant (legacy); an entry point without a grant gives no access',
            calls: [privilege('None', { entryPoints: [{ objectType: 'MenuItemAction', objectName: 'XvsDemoPost', grant: 'None' }] })],
            check: async (results, { exists }) => rejected(results, exists, 'AxSecurityPrivilege', `${prefix}None`, ['empty']),
        },
        {
            name: 'DenyRead mixed with an Allow is rejected',
            standard: 'never in standard; the only Deny grants (7) deny everything',
            calls: [privilege('Mix', { entryPoints: [{ objectType: 'MenuItemAction', objectName: 'XvsDemoPost', grant: 'DenyRead,Update' }] })],
            check: async (results, { exists }) => rejected(results, exists, 'AxSecurityPrivilege', `${prefix}Mix`, ['DenyRead']),
        },
        {
            name: 'a full Deny grant saves and validates without "expected X, actual X"',
            standard: '7 standard entry points deny everything',
            calls: [privilege('Deny', { entryPoints: [{ objectType: 'MenuItemDisplay', objectName: 'XvsDemoGroup', grant: 'DenyRead,DenyUpdate,DenyCreate,DenyCorrect,DenyDelete' }] }),
                { name: 'xpp_validate_object', arguments: { objectType: 'AxSecurityPrivilege', objectName: `${prefix}Deny`, entryPoints: [{ name: 'XvsDemoGroup', grant: 'DenyRead,DenyUpdate,DenyCreate,DenyCorrect,DenyDelete' }] } }],
            async check(results, { exists }) {
                if (!await exists('AxSecurityPrivilege', `${prefix}Deny`)) return `not saved: ${results[0].text.slice(0, 300)}`;
                const bad = results.find(r => /expected '([^']*)', actual '\1'/.test(r.text));
                return bad ? `validation compares a grant with itself and fails: ${bad.text.slice(0, 300)}` : undefined;
            },
        },
        {
            name: '"Read,Update,Create,Delete" style maintain via All includes Correct',
            standard: '0 of 30,285 entry points grant Create,Delete,Read,Update without Correct; full control always includes Correct',
            calls: [privilege('Maintain', { entryPoints: [{ objectType: 'MenuItemDisplay', objectName: 'XvsDemoGroup', grant: 'All' }] })],
            async check(results, { element }) {
                const saved = await element('AxSecurityPrivilege', `${prefix}Maintain`);
                if (!saved) return `not saved: ${results[0].text.slice(0, 300)}`;
                const grant = grantOf(saved, 'XvsDemoGroup');
                return grant === FullControl ? undefined : `saved grant is ${grant}`;
            },
        },
        {
            name: 'a second entry point on the same target warns',
            standard: '31 duplicates in 30,285 standard entry points',
            calls: [privilege('Dup', { entryPoints: [{ objectType: 'MenuItemDisplay', objectName: 'XvsDemoGroup', grant: 'Read' },
                { name: 'XvsDemoGroupAgain', objectType: 'MenuItemDisplay', objectName: 'XvsDemoGroup', grant: 'Read' }] })],
            async check(results, { exists }) {
                if (!await exists('AxSecurityPrivilege', `${prefix}Dup`)) return `not saved: ${results[0].text.slice(0, 300)}`;
                return /WARNING:.*same MenuItemDisplay 'XvsDemoGroup'/.test(results[0].text) ? undefined : `no duplicate warning: ${results[0].text.slice(0, 400)}`;
            },
        },
        {
            name: 'xpp_analyze_security flags Invoke-only action grants and never recommends Invoke',
            standard: 'action entry points: Read 948 / full control 4,046 / Invoke alone 1 of 5,614',
            calls: [privilege('PostStd', { entryPoints: [{ objectType: 'MenuItemAction', objectName: 'XvsDemoPost', grant: 'All' }] }),
                { name: 'xpp_analyze_security', arguments: { op: 'gaps', models: ['testcust'] } }],
            check(results) {
                const text = results[1].text;
                if (/actions need Invoke/i.test(text)) return `still recommends Invoke for actions: ${text.slice(0, 300)}`;
                // XvsDemoPostGenerate (demo set) grants Invoke alone on XvsDemoPost.
                if (!/InvokeOnlyGrant[\s\S]{0,200}XvsDemoPostGenerate|XvsDemoPostGenerate[\s\S]{0,300}Invoke alone/.test(text)) return `Invoke-only grant of XvsDemoPostGenerate not flagged: ${text.slice(0, 600)}`;
                return undefined;
            },
        },
        {
            name: 'a policy with the default ContextType and no ContextString is accepted',
            standard: '91 of 129 standard policies use ContextType ContextString with no ContextString (e.g. DMFMyEntities)',
            calls: [{ name: 'xpp_create_object', arguments: { objectType: 'AxSecurityPolicy', objectName: `${prefix}Policy`, modelName: 'testcust',
                properties: { Label: '@XvsDemoLabels:Post', PrimaryTable: 'DMFEntity', Query: 'DMFMyEntities', ConstrainedTable: 'Yes', Enabled: 'No' } } }],
            check: async (results, { exists }) => await exists('AxSecurityPolicy', `${prefix}Policy`) ? undefined : `not saved: ${results[0].text.slice(0, 400)}`,
        },
        {
            name: 'a license code without Certificate is explained',
            standard: 'Microsoft ISV licensing maps a certificate resource to the license code; standard codes use PublicKey (74/74)',
            calls: [{ name: 'xpp_create_object', arguments: { objectType: 'AxLicenseCode', objectName: `${prefix}Lic`, modelName: 'testcust', properties: { Label: '@XvsDemoLabels:Post', Group: 'Module' } } }],
            async check(results, { exists }) {
                if (!await exists('AxLicenseCode', `${prefix}Lic`)) return `not saved: ${results[0].text.slice(0, 300)}`;
                return /WARNING:.*Certificate/.test(results[0].text) ? undefined : `no Certificate warning: ${results[0].text.slice(0, 300)}`;
            },
        },
        {
            name: 'read output of a role lists no count pseudo-properties that cannot be written back',
            standard: 'DutyCount, PrivilegeCount, SubRoleCount are not role properties; passing them back is rejected',
            calls: [{ name: 'xpp_create_object', arguments: { objectType: 'AxSecurityRole', objectName: `${prefix}Role`, modelName: 'testcust', properties: { Label: '@XvsDemoLabels:Post' }, privileges: ['XvsDemoGroupView'] } },
                { name: 'xpp_read_object', arguments: { objectType: 'AxSecurityRole', objectName: `${prefix}Role` } }],
            check(results) {
                const props = /=== Properties[^\n]*\n([^\n]*)/.exec(results[1].text)?.[1] ?? '';
                return /Count"/.test(props) ? `properties still list counts: ${props.slice(0, 300)}` : undefined;
            },
        },
    ],
};
