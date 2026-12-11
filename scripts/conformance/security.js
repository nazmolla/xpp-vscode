// Conformance: security (privileges, duties, roles, policies) and the grants on menu item entry points.
// Rules rest on a survey of every standard object in PackagesLocalDirectory 10.0.2790.108.
'use strict';
const prefix = 'XvsCfSec';

module.exports = {
    prefix,
    cases: [
        {
            name: 'omitted grant on an action menu item is not Invoke alone (issue #21)',
            standard: '1 of 5,614 standard MenuItemAction entry points grant Invoke alone; 948 Read, 4,046 Correct,Create,Delete,Read,Update',
            calls: [{
                name: 'xpp_create_object',
                arguments: {
                    objectType: 'AxSecurityPrivilege', objectName: `${prefix}Post`, modelName: 'testcust',
                    properties: { Label: '@XvsDemoLabels:Post' },
                    entryPoints: [{ objectType: 'MenuItemAction', objectName: 'XvsDemoPost' }],
                },
            }],
            check(results, { xml }) {
                const saved = xml('AxSecurityPrivilege', `${prefix}Post`);
                if (!saved) return `not saved: ${results[0].text.slice(0, 300)}`;
                const grant = /<Grant>([\s\S]*?)<\/Grant>/.exec(saved)?.[1] ?? '';
                if (/<Invoke>Allow<\/Invoke>/.test(grant) && !/<Read>Allow<\/Read>/.test(grant)) return `saved grant is Invoke alone: ${grant.replace(/\s+/g, ' ')}`;
                return undefined;
            },
        },
    ],
};
