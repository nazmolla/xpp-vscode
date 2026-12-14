// Conformance: computed columns (views, data entities, and their extensions) and virtual fields of data entities.
// Rules rest on a survey through the metadata API of PackagesLocalDirectory 10.0.2790.108: 3,724 computed view fields
// (1,110 views), 2,413 computed entity fields (745 entities), 1,326 virtual entity fields (381 entities), 3 computed
// view extension fields, 22 computed and 1 virtual entity extension fields; every resolvable method (6,122) is static
// and returns str.
'use strict';
const prefix = 'XvsCfCmp';
const view = `${prefix}GroupView`;
const entity = `${prefix}GroupEntity`;
const viewExt = `CustAgingLegalEntityView.${prefix}`;
const viewExtClass = `${prefix}CustAgingLegalEntityView_Extension`;
const entityExt = `CustCustomerGroupEntity.${prefix}`;
const entityExtClass = `${prefix}CustCustomerGroupEntity_Extension`;

const saved = (r, el) => `${r.isError ? 'isError ' : ''}${r.text.slice(0, 600)}${el ? '' : ' (nothing saved)'}`;
const refused = (r) => r.isError || /Nothing was saved/i.test(r.text);

const groupLabel = [
    'private static str groupLabel()',
    '{',
    `    return SysComputedColumn::returnField(tableStr(${view}), identifierStr(CustGroup), fieldStr(CustGroup, Name));`,
    '}',
].join('\n');

const entityMethods = [
    [
        'private static str groupName()',
        '{',
        `    return SysComputedColumn::returnField(tableStr(${entity}), dataEntityDataSourceStr(${entity}, CustGroup), fieldStr(CustGroup, Name));`,
        '}',
    ].join('\n'),
    [
        'public void postLoad()',
        '{',
        '    super();',
        `    this.${prefix}Note = strFmt('%1 (%2)', this.Description, this.CustomerGroupId);`,
        '}',
    ].join('\n'),
];

module.exports = {
    prefix,
    cases: [
        {
            name: 'a view gets a computed column whose static str method is added in the same call',
            standard: '3,684 of 3,684 resolvable view computed column methods are static and return str (ViewMethod 3,681)',
            calls: [
                {
                    name: 'xpp_create_object',
                    arguments: {
                        objectType: 'AxView', objectName: view, modelName: 'testcust',
                        dataSources: [{ name: 'CustGroup', table: 'CustGroup' }],
                        methods: [groupLabel],
                        fields: [
                            { name: 'CustGroup', dataSource: 'CustGroup', dataField: 'CustGroup' },
                            { name: 'GroupLabel', fieldType: 'ComputedString', viewMethod: 'groupLabel', extendedDataType: 'Description' },
                        ],
                    },
                },
                { name: 'xpp_read_object', arguments: { objectType: 'AxView', objectName: view } },
            ],
            async check([r, read], { element }) {
                const x = await element('AxView', view);
                if (!x) return `view not saved: ${saved(r, x)}`;
                if (x.item('Fields', 'GroupLabel')?.prop('ViewMethod') !== 'groupLabel') return 'GroupLabel not saved with ViewMethod groupLabel';
                if (!/"name":"GroupLabel"[^}]*"viewMethod":"groupLabel"[^}]*"kind":"computed"/.test(read.text)) return `read output lacks kind/viewMethod: ${read.text.slice(0, 1200)}`;
                return undefined;
            },
        },
        {
            name: 'a data entity gets a computed column and a virtual field set in postLoad',
            standard: '2,413 of 2,413 entity computed column methods are static str without parameters; 1,174 of 1,326 virtual fields are on entities with postLoad',
            calls: [
                {
                    name: 'xpp_create_object',
                    arguments: {
                        objectType: 'AxDataEntityView', objectName: entity, modelName: 'testcust',
                        properties: { PrimaryKey: 'EntityKey', PrimaryCompanyContext: 'DataAreaId' },
                        dataSources: [{ name: 'CustGroup', table: 'CustGroup' }],
                        methods: entityMethods,
                        entityFields: [
                            { name: 'CustomerGroupId', dataSource: 'CustGroup', dataField: 'CustGroup' },
                            { name: 'Description', dataSource: 'CustGroup', dataField: 'Name' },
                            { name: 'GroupName', fieldType: 'UnmappedString', extendedDataType: 'Description', isComputedField: true, computedFieldMethod: 'groupName', properties: { AllowEdit: 'No' } },
                            { name: `${prefix}Note`, fieldType: 'UnmappedString', extendedDataType: 'Description', isComputedField: false, properties: { AllowEdit: 'No' } },
                        ],
                        keys: [{ name: 'EntityKey', fields: ['CustomerGroupId'] }],
                    },
                },
                { name: 'xpp_read_object', arguments: { objectType: 'AxDataEntityView', objectName: entity } },
            ],
            async check([r, read], { element }) {
                const x = await element('AxDataEntityView', entity);
                if (!x) return `entity not saved: ${saved(r, x)}`;
                const comp = x.item('Fields', 'GroupName');
                if (comp?.prop('IsComputedField') !== 'Yes' || comp.prop('ComputedFieldMethod') !== 'groupName') return 'GroupName not saved as a computed column';
                if (x.item('Fields', `${prefix}Note`)?.prop('IsComputedField') !== 'No') return 'virtual field not saved with IsComputedField No';
                if (/WARNING[^\n]*Virtual field/.test(r.text)) return `virtual field warned although postLoad sets it: ${r.text.slice(0, 600)}`;
                if (!/"kind":"computed"/.test(read.text) || !new RegExp(`"name":"${prefix}Note"[^}]*"isComputedField":false[^}]*"kind":"virtual"`).test(read.text))
                    return `read output lacks the kinds: ${read.text.slice(0, 1500)}`;
                return undefined;
            },
        },
        {
            name: 'an entity accepts its read output back (kind and isComputedField of computed and virtual fields)',
            standard: 'IsComputedField defaults to Yes, so a virtual field must say false to save back as virtual',
            calls: [{
                name: 'xpp_update_object',
                arguments: {
                    objectType: 'AxDataEntityView', objectName: entity,
                    entityFields: [
                        { name: 'GroupName', fieldType: 'UnmappedString', extendedDataType: 'Description', isComputedField: true, computedFieldMethod: 'groupName', kind: 'computed', properties: { AllowEdit: 'No' } },
                        { name: `${prefix}Note`, fieldType: 'UnmappedString', extendedDataType: 'Description', isComputedField: false, kind: 'virtual', properties: { AllowEdit: 'No' } },
                    ],
                },
            }],
            async check([r], { element }) {
                if (refused(r)) return r.text.slice(0, 600);
                const x = await element('AxDataEntityView', entity);
                if (x?.item('Fields', `${prefix}Note`)?.prop('IsComputedField') !== 'No') return 'virtual field became computed';
                return undefined;
            },
        },
        {
            name: 'a computed column with an instance method is refused, with an example signature',
            standard: '6,122 of 6,122 standard computed column methods are static',
            calls: [{
                name: 'xpp_create_object',
                arguments: {
                    objectType: 'AxDataEntityView', objectName: `${prefix}BadStaticEntity`, modelName: 'testcust',
                    dataSources: [{ name: 'CustGroup', table: 'CustGroup' }],
                    methods: ['private str groupName()\n{\n    return \'1\';\n}'],
                    entityFields: [
                        { name: 'CustomerGroupId', dataSource: 'CustGroup', dataField: 'CustGroup' },
                        { name: 'GroupName', fieldType: 'UnmappedString', isComputedField: true, computedFieldMethod: 'groupName' },
                    ],
                },
            }],
            async check([r], { exists }) {
                if (await exists('AxDataEntityView', `${prefix}BadStaticEntity`) || !refused(r) || !/must be static/.test(r.text) || !/private static str groupName\(\)/.test(r.text))
                    return `not refused with an example: ${r.text.slice(0, 600)}`;
                return undefined;
            },
        },
        {
            name: 'a view computed column whose method returns int, or does not exist, is refused',
            standard: '3,684 of 3,684 resolvable view computed column methods return str',
            calls: [
                {
                    name: 'xpp_create_object',
                    arguments: {
                        objectType: 'AxView', objectName: `${prefix}BadReturnView`, modelName: 'testcust',
                        dataSources: [{ name: 'CustGroup', table: 'CustGroup' }],
                        methods: ['private static int groupLabel()\n{\n    return 1;\n}'],
                        fields: [{ name: 'CustGroup', dataSource: 'CustGroup', dataField: 'CustGroup' }, { name: 'GroupLabel', fieldType: 'ComputedString', viewMethod: 'groupLabel' }],
                    },
                },
                {
                    name: 'xpp_create_object',
                    arguments: {
                        objectType: 'AxView', objectName: `${prefix}MissingView`, modelName: 'testcust',
                        dataSources: [{ name: 'CustGroup', table: 'CustGroup' }],
                        fields: [{ name: 'CustGroup', dataSource: 'CustGroup', dataField: 'CustGroup' }, { name: 'GroupLabel', fieldType: 'ComputedString', viewMethod: 'noSuchMethod' }],
                    },
                },
            ],
            async check([bad, missing], { exists }) {
                if (await exists('AxView', `${prefix}BadReturnView`) || !refused(bad) || !/must return str/.test(bad.text)) return `int method not refused: ${bad.text.slice(0, 600)}`;
                if (await exists('AxView', `${prefix}MissingView`) || !refused(missing) || !/noSuchMethod/.test(missing.text) || !/static str/.test(missing.text))
                    return `missing method not refused with an example: ${missing.text.slice(0, 600)}`;
                return undefined;
            },
        },
        {
            name: 'a virtual field on an entity without postLoad is reported',
            standard: '152 of 1,326 standard virtual fields are on entities without postLoad (write-only values): a warning, not a refusal',
            calls: [{
                name: 'xpp_create_object',
                arguments: {
                    objectType: 'AxDataEntityView', objectName: `${prefix}NoPostLoadEntity`, modelName: 'testcust',
                    dataSources: [{ name: 'CustGroup', table: 'CustGroup' }],
                    entityFields: [
                        { name: 'CustomerGroupId', dataSource: 'CustGroup', dataField: 'CustGroup' },
                        { name: 'Note', fieldType: 'UnmappedString', isComputedField: false },
                    ],
                },
            }],
            async check([r], { exists }) {
                if (!await exists('AxDataEntityView', `${prefix}NoPostLoadEntity`)) return `not saved: ${r.text.slice(0, 600)}`;
                if (!/WARNING[^\n]*Virtual field\(s\) Note[^\n]*postLoad/.test(r.text)) return `no postLoad warning: ${r.text.slice(0, 800)}`;
                return undefined;
            },
        },
        {
            name: 'a view extension gets a computed column from its [ExtensionOf(viewStr)] class (Class::method)',
            standard: '3 of 3 standard view extension computed columns reference Class::method (2 in an [ExtensionOf(viewstr(...))] class, e.g. CustAgingLegalEntityViewCredMan_Extension)',
            async run(call, { element }) {
                const cls = await call('xpp_create_object', {
                    objectType: 'AxClass', objectName: viewExtClass, modelName: 'testcust',
                    declaration: `[ExtensionOf(viewStr(CustAgingLegalEntityView))]\ninternal final class ${viewExtClass}\n{\n}`,
                    methods: [[
                        'internal static str amountDue()',
                        '{',
                        '    return SysComputedColumn::sum(SysComputedColumn::returnField(tableStr(CustAgingLegalEntityView), identifierStr(CustAgingLegalEntity), fieldStr(CustAgingLegalEntity, AmountDueMst)));',
                        '}',
                    ].join('\n')],
                });
                if (refused(cls)) return `class not saved: ${cls.text.slice(0, 600)}`;
                const plain = await call('xpp_create_object', {
                    objectType: 'AxViewExtension', objectName: viewExt, modelName: 'testcust',
                    fields: [{ name: `${prefix}AmountDue`, fieldType: 'ComputedReal', viewMethod: 'amountDue' }],
                });
                if (!refused(plain) || !new RegExp(`${viewExtClass}::amountDue`).test(plain.text)) return `plain name of a class method not refused with the Class::method hint: ${plain.text.slice(0, 600)}`;
                const ext = await call('xpp_create_object', {
                    objectType: 'AxViewExtension', objectName: viewExt, modelName: 'testcust',
                    fields: [{ name: `${prefix}AmountDue`, fieldType: 'ComputedReal', viewMethod: `${viewExtClass}::amountDue`, extendedDataType: 'AmountMST' }],
                });
                const x = await element('AxViewExtension', viewExt);
                if (!x) return `extension not saved: ${saved(ext, x)}`;
                if (x.item('Fields', `${prefix}AmountDue`)?.prop('Method') !== `${viewExtClass}::amountDue`) return 'field not saved with Method Class::method';
                const read = await call('xpp_read_object', { objectType: 'AxViewExtension', objectName: viewExt });
                if (!/"kind":"computed"/.test(read.text)) return `read output lacks the field: ${read.text.slice(0, 800)}`;
                return undefined;
            },
        },
        {
            name: 'an entity extension gets a computed column and a virtual field from its [ExtensionOf(tableStr)] class',
            standard: '18 of 22 standard entity extension computed columns reference Class::method (15 tableStr, 3 dataEntityViewStr classes); '
                + 'the one virtual extension field is set in a Chain of Command postLoad (ProjMaterialUsageCreateEntity_ProjectOperations_Extension)',
            async run(call, { element, exists }) {
                const missing = await call('xpp_create_object', {
                    objectType: 'AxDataEntityViewExtension', objectName: entityExt, modelName: 'testcust',
                    entityFields: [{ name: `${prefix}GroupName`, fieldType: 'UnmappedString', isComputedField: true, computedFieldMethod: `${entityExtClass}::groupName` }],
                });
                if (!refused(missing) || await exists('AxDataEntityViewExtension', entityExt) || !/not found/.test(missing.text)) return `missing class not refused: ${missing.text.slice(0, 600)}`;
                const cls = await call('xpp_create_object', {
                    objectType: 'AxClass', objectName: entityExtClass, modelName: 'testcust',
                    declaration: `[ExtensionOf(tableStr(CustCustomerGroupEntity))]\nfinal class ${entityExtClass}\n{\n}`,
                    methods: [
                        [
                            'private static str groupName()',
                            '{',
                            '    return SysComputedColumn::returnField(tableStr(CustCustomerGroupEntity), dataEntityDataSourceStr(CustCustomerGroupEntity, CustGroup), fieldStr(CustGroup, Name));',
                            '}',
                        ].join('\n'),
                        [
                            'public void postLoad()',
                            '{',
                            '    next postLoad();',
                            `    this.${prefix}Note = this.CustomerGroupId;`,
                            '}',
                        ].join('\n'),
                    ],
                });
                if (refused(cls)) return `class not saved: ${cls.text.slice(0, 600)}`;
                const ext = await call('xpp_create_object', {
                    objectType: 'AxDataEntityViewExtension', objectName: entityExt, modelName: 'testcust',
                    entityFields: [
                        { name: `${prefix}GroupName`, fieldType: 'UnmappedString', extendedDataType: 'Description', isComputedField: true, computedFieldMethod: `${entityExtClass}::groupName`, properties: { AllowEdit: 'No' } },
                        { name: `${prefix}Note`, fieldType: 'UnmappedString', extendedDataType: 'Description', isComputedField: false, properties: { AllowEdit: 'No' } },
                    ],
                });
                const x = await element('AxDataEntityViewExtension', entityExt);
                if (!x) return `extension not saved: ${saved(ext, x)}`;
                if (x.item('Fields', `${prefix}GroupName`)?.prop('ComputedFieldMethod') !== `${entityExtClass}::groupName`) return 'computed field not saved with Class::method';
                if (/WARNING[^\n]*Virtual field/.test(ext.text)) return `virtual field warned although the extension class has postLoad: ${ext.text.slice(0, 600)}`;
                const staging = await element('AxTableExtension', `CustCustomerGroupEntityStaging.${prefix}`);
                if (!staging || !staging.item('Fields', `${prefix}GroupName`) || !staging.item('Fields', `${prefix}Note`))
                    return `staging extension lacks the unmapped fields (15 of 16 standard extension computed/virtual fields are staged): ${ext.text.slice(0, 600)}`;
                return undefined;
            },
        },
        {
            name: 'the model builds with no errors in the computed and virtual fields',
            standard: 'a computed column is only right when xppc compiles its view or entity',
            calls: [{ name: 'xpp_build', arguments: { modelName: 'testcust' } }],
            check([r]) {
                const lines = r.text.split(/\r?\n/).filter(l => new RegExp(prefix, 'i').test(l) && /\b(error|fatal)\b/i.test(l) && !/0 error\(s\)/i.test(l));
                if (lines.length) return lines.slice(0, 10).join('\n');
                if (!/BUILD SUCCEEDED|BUILD FAILED/.test(r.text)) return `no build result: ${r.text.slice(0, 1500)}`;
                return undefined;
            },
        },
        {
            name: 'performance analysis flags the virtual fields of a public entity',
            standard: '375 of 381 standard entities with virtual fields are public or data management entities',
            async run(call, ctx) {
                await call('xpp_update_object', { objectType: 'AxDataEntityView', objectName: entity, properties: { IsPublic: 'Yes', PublicEntityName: `${prefix}Group`, PublicCollectionName: `${prefix}Groups` } });
                const r = await call('xpp_analyze_performance', { objectType: 'AxDataEntityView', objectName: entity });
                if (!/EntityVirtualFields/.test(r.text) || !new RegExp(`${prefix}Note`).test(r.text)) return `no virtual field finding: ${r.text.slice(0, 1200)}`;
                return undefined;
            },
        },
    ],
};
