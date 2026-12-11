// Conformance: data entities (and their staging tables), entity extensions, composite entities, queries, views,
// table collections and map extensions. Rules rest on a survey of every standard object in PackagesLocalDirectory
// 10.0.2790.108 (5,887 data entities, 317 entity extensions, 66 composite entities, 5,011 queries, 3,043 views,
// 2 table collections, 0 map extensions).
'use strict';
const prefix = 'XvsCfEnt';
const entity = `${prefix}GroupEntity`;
const staging = `${prefix}GroupStaging`;
const extension = `CustCustomerGroupEntity.${prefix}`;

const field = (el, name) => el.item('Fields', name);
const saved = (r, el) => `${r.isError ? 'isError ' : ''}${r.text.slice(0, 400)}${el ? '' : ' (nothing saved)'}`;

const groupEntity = {
    objectType: 'AxDataEntityView', objectName: entity, modelName: 'testcust',
    properties: {
        IsPublic: 'Yes', PublicEntityName: `${prefix}Group`, PublicCollectionName: `${prefix}Groups`, PrimaryKey: 'EntityKey',
        DataManagementEnabled: 'Yes', DataManagementStagingTable: staging, PrimaryCompanyContext: 'DataAreaId', EntityCategory: 'Reference',
    },
    dataSources: [{ name: 'CustGroup', table: 'CustGroup' }],
    entityFields: [
        { name: 'CustomerGroupId', dataSource: 'CustGroup', dataField: 'CustGroup' },
        { name: 'Description', dataSource: 'CustGroup', dataField: 'Name' },
    ],
    keys: [{ name: 'EntityKey', fields: ['CustomerGroupId'] }],
};

module.exports = {
    prefix,
    cases: [
        {
            name: 'a public data management entity gets its staging table, structured like the standard ones (D4)',
            standard: 'of 4,653 standard staging tables: ExtensionList group 4,642, relation DataEntity 4,504, DefinitionGroup/ExecutionId AllowEdit No + Mandatory 4,513, '
                + 'IsSelected via DMFIsSelected 4,459, PrimaryIndex+ReplacementKey StagingIdx 4,571, SaveDataPerCompany No 4,637; named <entity without Entity>Staging 4,513',
            calls: [{ name: 'xpp_create_object', arguments: groupEntity }],
            async check(results, { element, exists }) {
                if (!await exists('AxDataEntityView', entity)) return `entity not saved: ${results[0].text.slice(0, 400)}`;
                const t = await element('AxTable', staging);
                if (!t) return `no staging table ${staging}: ${results[0].text.slice(0, 400)}`;
                const problems = [];
                if (t.prop('TableGroup') !== 'Staging') problems.push('TableGroup not Staging');
                if (t.prop('SaveDataPerCompany') !== 'No') problems.push('SaveDataPerCompany not No');
                if (t.prop('PrimaryIndex') !== 'StagingIdx' || t.prop('ReplacementKey') !== 'StagingIdx') problems.push('PrimaryIndex/ReplacementKey not StagingIdx');
                const group = t.item('Field Groups', 'ExtensionList');
                if (!group || !['DefinitionGroup', 'IsSelected', 'TransferStatus', 'ExecutionId'].every(f => group.some('DataField', f))) problems.push('ExtensionList group missing or incomplete');
                const rel = t.item('Relations', 'DataEntity');
                if (rel?.prop('RelatedTable') !== entity || !rel.some('Field', 'CustomerGroupId')) problems.push('relation DataEntity to the entity on its key missing');
                for (const f of ['DefinitionGroup', 'ExecutionId']) {
                    const x = field(t, f);
                    if (x?.prop('AllowEdit') !== 'No' || x.prop('Mandatory') !== 'Yes') problems.push(`${f} not AllowEdit No + Mandatory`);
                }
                if (field(t, 'IsSelected')?.prop('ExtendedDataType') !== 'DMFIsSelected') problems.push('IsSelected without DMFIsSelected');
                if (field(t, 'CustomerGroupId')?.prop('Mandatory') !== 'Yes') problems.push('key field CustomerGroupId not Mandatory');
                if (field(t, 'CustomerGroupId')?.prop('ExtendedDataType') !== 'CustGroupId') problems.push('CustomerGroupId does not carry the source EDT');
                const idx = t.item('Indexes', 'StagingIdx');
                if (idx?.prop('AlternateKey') !== 'Yes' || !['DefinitionGroup', 'ExecutionId', 'CustomerGroupId'].every(f => idx.some('DataField', f))) problems.push('StagingIdx not DefinitionGroup, ExecutionId + key, alternate key');
                return problems.length ? problems.join('; ') : undefined;
            },
        },
        {
            name: 'read output of an entity round-trips its keys and field details',
            standard: 'keys and fields are what agents resend with xpp_update_object (entityFields, keys)',
            calls: [{ name: 'xpp_read_object', arguments: { objectType: 'AxDataEntityView', objectName: entity } }],
            check([r]) {
                if (r.isError) return r.text.slice(0, 300);
                if (!/"keys"/.test(r.text) || !/EntityKey/.test(r.text) || !/"fields":\["CustomerGroupId"\]/.test(r.text)) return `keys missing from read output: ${r.text.slice(0, 1500)}`;
                return undefined;
            },
        },
        {
            name: 'an entity accepts its own read output back (keys, fields, data sources)',
            standard: 'read output is documented as "use in ... parameter"',
            calls: [{
                name: 'xpp_update_object',
                arguments: {
                    objectType: 'AxDataEntityView', objectName: entity,
                    dataSources: [{ name: 'CustGroup', table: 'CustGroup', dynamicFields: true, firstOnly: false }],
                    entityFields: [
                        { name: 'CustomerGroupId', dataSource: 'CustGroup', dataField: 'CustGroup' },
                        { name: 'Description', dataSource: 'CustGroup', dataField: 'Name', mandatory: false, properties: { AllowEdit: 'Yes' } },
                    ],
                    keys: [{ name: 'EntityKey', fields: ['CustomerGroupId'] }],
                },
            }],
            async check([r], { element }) {
                if (!/^Updated AxDataEntityView/m.test(r.text) || /Nothing was saved/.test(r.text)) return r.text.slice(0, 600);
                const x = await element('AxDataEntityView', entity);
                if (x?.item('Fields', 'Description')?.prop('Mandatory') !== 'No') return 'Description not saved with Mandatory No';
                return undefined;
            },
        },
        {
            name: 'duplicate PublicEntityName/PublicCollectionName is refused (D2)',
            standard: '4,766 standard public entities, 0 share a PublicEntityName or PublicCollectionName',
            calls: [{
                name: 'xpp_create_object',
                arguments: {
                    ...groupEntity, objectName: `${prefix}DupEntity`,
                    properties: { ...groupEntity.properties, PublicEntityName: 'CustomerGroup', PublicCollectionName: 'CustomerGroups', DataManagementEnabled: 'No', DataManagementStagingTable: '' },
                },
            }],
            async check([r], { element }) {
                const x = await element('AxDataEntityView', `${prefix}DupEntity`);
                if (x || !r.isError || !/CustCustomerGroupEntity/.test(r.text)) return `not refused with the entity that owns the name: ${saved(r, x)}`;
                return undefined;
            },
        },
        {
            name: 'a data-source field mapped twice in an entity is reported (D3)',
            standard: '105 of 5,887 standard entities map one data-source field twice (rare): a warning, not a refusal',
            calls: [{
                name: 'xpp_create_object',
                arguments: {
                    objectType: 'AxDataEntityView', objectName: `${prefix}DupMapEntity`, modelName: 'testcust',
                    dataSources: [{ name: 'CustGroup', table: 'CustGroup' }],
                    entityFields: [
                        { name: 'CustomerGroupId', dataSource: 'CustGroup', dataField: 'CustGroup' },
                        { name: 'CustomerGroupId2', dataSource: 'CustGroup', dataField: 'CustGroup' },
                    ],
                },
            }],
            check([r]) {
                if (!/WARNING[^\n]*CustGroup\.CustGroup/.test(r.text)) return `no warning about CustGroup.CustGroup mapped twice: ${r.text.slice(0, 600)}`;
                return undefined;
            },
        },
        {
            name: 'a field added by an entity extension cannot be Mandatory (N1)',
            standard: '0 of 1,099 mapped fields in standard entity extensions are Mandatory=Yes',
            calls: [{
                name: 'xpp_create_object',
                arguments: {
                    objectType: 'AxDataEntityViewExtension', objectName: extension, modelName: 'testcust',
                    entityFields: [{ name: `${prefix}TaxPeriod`, dataSource: 'CustGroup', dataField: 'TaxPeriodPaymentCode_PL', mandatory: true }],
                },
            }],
            async check([r], { element }) {
                const x = await element('AxDataEntityViewExtension', extension);
                if (x || !r.isError || !/Mandatory/i.test(r.text)) return `not refused: ${saved(r, x)}`;
                return undefined;
            },
        },
        {
            name: 'an entity extension field still extends the staging table',
            standard: 'staging extensions copy the field type/EDT and are never Mandatory (209 standard staging extensions)',
            calls: [{
                name: 'xpp_create_object',
                arguments: {
                    objectType: 'AxDataEntityViewExtension', objectName: extension, modelName: 'testcust',
                    entityFields: [{ name: `${prefix}TaxPeriod`, dataSource: 'CustGroup', dataField: 'TaxPeriodPaymentCode_PL' }],
                },
            }],
            async check([r], { element, exists }) {
                if (!await exists('AxDataEntityViewExtension', extension)) return `not saved: ${r.text.slice(0, 400)}`;
                const s = await element('AxTableExtension', `CustCustomerGroupEntityStaging.${prefix}`);
                if (!s || !s.named(`${prefix}TaxPeriod`)) return `staging extension not created with the field: ${r.text.slice(0, 600)}`;
                return undefined;
            },
        },
        {
            name: 'an entity extension field mapping a field the entity already maps is reported (N2)',
            standard: '3 of 1,099 standard entity-extension fields map a field the base entity already maps (rare): a warning',
            calls: [{
                name: 'xpp_update_object',
                arguments: {
                    objectType: 'AxDataEntityViewExtension', objectName: extension,
                    entityFields: [{ name: `${prefix}GroupCopy`, dataSource: 'CustGroup', dataField: 'CustGroup' }],
                },
            }],
            check([r]) {
                if (!/WARNING[^\n]*CustGroup\.CustGroup/.test(r.text)) return `no warning about CustGroup.CustGroup mapped twice: ${r.text.slice(0, 600)}`;
                return undefined;
            },
        },
        {
            name: 'a composite entity cannot be IsPublic (C1)',
            standard: '0 of 66 standard composite entities set IsPublic or DataManagementEnabled',
            calls: [{
                name: 'xpp_create_object',
                arguments: {
                    objectType: 'AxCompositeDataEntityView', objectName: `${prefix}Composite`, modelName: 'testcust',
                    properties: { IsPublic: 'Yes' }, rootDataEntities: [{ name: 'Header', dataEntity: 'DMFTestHeaderEntity' }],
                },
            }],
            async check([r], { element }) {
                const x = await element('AxCompositeDataEntityView', `${prefix}Composite`);
                if (x || !r.isError || !/IsPublic/.test(r.text)) return `not refused: ${saved(r, x)}`;
                return undefined;
            },
        },
        {
            name: 'a composite entity cannot be DataManagementEnabled (C1)',
            standard: '0 of 66 standard composite entities set IsPublic or DataManagementEnabled',
            calls: [{
                name: 'xpp_create_object',
                arguments: {
                    objectType: 'AxCompositeDataEntityView', objectName: `${prefix}Composite2`, modelName: 'testcust',
                    properties: { DataManagementEnabled: 'Yes' }, rootDataEntities: [{ name: 'Header', dataEntity: 'DMFTestHeaderEntity' }],
                },
            }],
            async check([r], { element }) {
                const x = await element('AxCompositeDataEntityView', `${prefix}Composite2`);
                if (x || !r.isError || !/DataManagementEnabled/.test(r.text)) return `not refused: ${saved(r, x)}`;
                return undefined;
            },
        },
        {
            name: 'a query join with relations=true between unrelated tables is reported (Q2)',
            standard: '1,426 of 1,434 standard joins with relations=true and no explicit link join tables with a relation (8 do not)',
            calls: [{
                name: 'xpp_create_object',
                arguments: {
                    objectType: 'AxQuery', objectName: `${prefix}Query`, modelName: 'testcust',
                    dataSources: [{ name: 'CustGroup', table: 'CustGroup' }, { name: 'InventTable', table: 'InventTable', parentDataSource: 'CustGroup', joinMode: 'InnerJoin', relations: true }],
                },
            }],
            check([r]) {
                if (!/WARNING[^\n]*InventTable[^\n]*CustGroup|WARNING[^\n]*CustGroup[^\n]*InventTable/.test(r.text)) return `no warning about the missing relation: ${r.text.slice(0, 600)}`;
                return undefined;
            },
        },
        {
            name: 'a query join with relations=true between related tables is not reported',
            standard: 'CustTable.CustGroup relates to CustGroup',
            calls: [{
                name: 'xpp_create_object',
                arguments: {
                    objectType: 'AxQuery', objectName: `${prefix}QueryOk`, modelName: 'testcust',
                    dataSources: [{ name: 'CustGroup', table: 'CustGroup' }, { name: 'CustTable', table: 'CustTable', parentDataSource: 'CustGroup', joinMode: 'InnerJoin', relations: true }],
                },
            }],
            async check([r], { exists }) {
                if (!await exists('AxQuery', `${prefix}QueryOk`)) return `not saved: ${r.text.slice(0, 400)}`;
                if (/WARNING[^\n]*relation/i.test(r.text)) return `false relation warning: ${r.text.slice(0, 600)}`;
                return undefined;
            },
        },
        {
            name: 'read output of a query round-trips its data sources',
            standard: 'dataSources are what agents resend with xpp_update_object',
            calls: [{ name: 'xpp_read_object', arguments: { objectType: 'AxQuery', objectName: `${prefix}QueryOk` } }],
            check([r]) {
                if (r.isError) return r.text.slice(0, 300);
                if (!/"joinMode":"InnerJoin"/.test(r.text) || !/"relations":true/.test(r.text)) return `join not in read output: ${r.text.slice(0, 1500)}`;
                return undefined;
            },
        },
        {
            name: 'a query accepts its own read output back',
            standard: 'read output is documented as "use in ... parameter"',
            calls: [{
                name: 'xpp_update_object',
                arguments: {
                    objectType: 'AxQuery', objectName: `${prefix}QueryOk`,
                    dataSources: [{
                        name: 'CustGroup', table: 'CustGroup', dynamicFields: true, firstOnly: false,
                        dataSources: [{ name: 'CustTable', table: 'CustTable', parentDataSource: 'CustGroup', joinMode: 'InnerJoin', dynamicFields: true, relations: true, firstOnly: false }],
                    }],
                },
            }],
            async check([r], { element }) {
                if (!/^Updated AxQuery/m.test(r.text) || /Nothing was saved/.test(r.text)) return r.text.slice(0, 600);
                const x = await element('AxQuery', `${prefix}QueryOk`);
                if (!x || x.nodes().filter(n => n.name === 'CustTable').length !== 1 || !x.some('UseRelations', 'Yes')) return 'join changed by resending the read output';
                return undefined;
            },
        },
        {
            name: 'a view join with relations=true between unrelated tables is reported (Q2, views)',
            standard: '1,426 of 1,434 standard joins with relations=true and no explicit link join tables with a relation (8 do not)',
            calls: [{
                name: 'xpp_create_object',
                arguments: {
                    objectType: 'AxView', objectName: `${prefix}View`, modelName: 'testcust',
                    dataSources: [{ name: 'CustGroup', table: 'CustGroup' }, { name: 'InventTable', table: 'InventTable', parentDataSource: 'CustGroup', joinMode: 'InnerJoin', relations: true }],
                    fields: [{ name: 'CustGroup', dataSource: 'CustGroup', dataField: 'CustGroup' }, { name: 'ItemId', dataSource: 'InventTable', dataField: 'ItemId' }],
                },
            }],
            check([r]) {
                if (!/WARNING[^\n]*InventTable[^\n]*CustGroup|WARNING[^\n]*CustGroup[^\n]*InventTable/.test(r.text)) return `no warning about the missing relation: ${r.text.slice(0, 600)}`;
                return undefined;
            },
        },
        {
            name: 'read output of a view round-trips its fields',
            standard: 'fields are what agents resend with xpp_update_object',
            calls: [{ name: 'xpp_read_object', arguments: { objectType: 'AxView', objectName: `${prefix}View` } }],
            check([r]) {
                if (r.isError) return r.text.slice(0, 300);
                if (!/"name":"ItemId","dataSource":"InventTable","dataField":"ItemId"/.test(r.text)) return `view fields not in read output: ${r.text.slice(0, 1500)}`;
                return undefined;
            },
        },
        {
            name: 'a table collection refuses a TempDB table (L1)',
            standard: 'both standard table collections (32 tables) hold only regular, company-specific tables',
            calls: [{ name: 'xpp_create_object', arguments: { objectType: 'AxTableCollection', objectName: `${prefix}Collection`, modelName: 'testcust', tables: ['CustGroup', 'TmpProjListOfTransId'] } }],
            async check([r], { element }) {
                const x = await element('AxTableCollection', `${prefix}Collection`);
                if (x || !r.isError || !/TmpProjListOfTransId/.test(r.text)) return `not refused: ${saved(r, x)}`;
                return undefined;
            },
        },
        {
            name: 'a table collection refuses a table shared across companies (L1)',
            standard: 'both standard table collections (32 tables) hold only regular, company-specific tables',
            calls: [{ name: 'xpp_create_object', arguments: { objectType: 'AxTableCollection', objectName: `${prefix}Collection`, modelName: 'testcust', tables: ['CustGroup', 'CustSharedTable'] } }],
            async check([r], { element }) {
                const x = await element('AxTableCollection', `${prefix}Collection`);
                if (x || !r.isError || !/CustSharedTable/.test(r.text)) return `not refused: ${saved(r, x)}`;
                return undefined;
            },
        },
        {
            name: 'a table collection of company-specific regular tables is saved and read back',
            standard: 'both standard table collections hold only regular, company-specific tables',
            calls: [
                { name: 'xpp_create_object', arguments: { objectType: 'AxTableCollection', objectName: `${prefix}Collection`, modelName: 'testcust', tables: ['CustGroup', 'VendGroup'] } },
                { name: 'xpp_read_object', arguments: { objectType: 'AxTableCollection', objectName: `${prefix}Collection` } },
            ],
            async check([c, r], { exists }) {
                if (!await exists('AxTableCollection', `${prefix}Collection`)) return `not saved: ${c.text.slice(0, 400)}`;
                if (!/"tables"/.test(r.text) || !/VendGroup/.test(r.text)) return `tables not in read output: ${r.text.slice(0, 800)}`;
                return undefined;
            },
        },
        {
            name: 'a map extension with fields is refused with what to do instead',
            standard: '0 standard map extensions; AxMapExtension (10.0.2790.108) has no Fields or Mappings',
            calls: [{
                name: 'xpp_create_object',
                arguments: { objectType: 'AxMapExtension', objectName: `CustVendTable.${prefix}`, modelName: 'testcust', fields: [{ name: `${prefix}Code`, fieldType: 'String', extendedDataType: 'Name' }] },
            }],
            async check([r], { element }) {
                const x = await element('AxMapExtension', `CustVendTable.${prefix}`);
                if (x || !r.isError || !/AxTableExtension/.test(r.text) || !/AxMap\b/.test(r.text)) return `not refused with guidance: ${saved(r, x)}`;
                return undefined;
            },
        },
    ],
};
