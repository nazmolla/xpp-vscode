// Conformance: enums, EDTs, tables and the property allow-lists of extensions (table, EDT, enum, view, query, form,
// menu item). Rules rest on a survey of every standard object in PackagesLocalDirectory 10.0.2790.108 and on Microsoft Learn.
'use strict';
const prefix = 'XvsCfTbl';
const model = 'testcust';

const create = (objectType, objectName, body = {}) => ({ name: 'xpp_create_object', arguments: { objectType, objectName, modelName: model, ...body } });
const update = (objectType, objectName, body = {}) => ({ name: 'xpp_update_object', arguments: { objectType, objectName, ...body } });
const read = (objectType, objectName) => ({ name: 'xpp_read_object', arguments: { objectType, objectName } });

/** Values of an enum's XML in order; a missing <Value> is 0. */
function enumValues(xml) {
    return [...xml.matchAll(/<AxEnumValue>([\s\S]*?)<\/AxEnumValue>/g)].map(m => +((/<Value>(-?\d+)<\/Value>/.exec(m[1]) || [])[1] ?? 0));
}
/** The XML of the relation named `name` (between its opening tag and </AxTableRelation>). */
function relation(xml, name) {
    return [...xml.matchAll(/<AxTableRelation\b([\s\S]*?)<\/AxTableRelation>/g)].map(m => m[0]).find(r => r.includes(`<Name>${name}</Name>`));
}
const tag = (xml, t) => (new RegExp(`<${t}>([^<]*)</${t}>`).exec(xml || '') || [])[1];
const groupNames = xml => [...((/<FieldGroups>([\s\S]*?)<\/FieldGroups>/.exec(xml) || [])[1] || '').matchAll(/<AxTableFieldGroup>\s*<Name>(\w+)<\/Name>/g)].map(m => m[1]);
const short = r => r.text.replace(/\s+/g, ' ').slice(0, 300);

/** A rejected call: isError and nothing saved. */
function rejected(results, i, xml, type, name) {
    if (!results[i].isError) return `accepted: ${short(results[i])}`;
    if (xml(type, name)) return 'reported an error but saved the object';
    return undefined;
}

const groupKeyField = { name: 'GroupId', fieldType: 'String', extendedDataType: 'XvsDemoGroupId' };
const groupRelation = { name: 'XvsDemoGroup', relatedTable: 'XvsDemoGroup', constraints: [{ field: 'GroupId', relatedField: 'XvsDemoGroupId' }] };

module.exports = {
    prefix,
    cases: [
        // ── Enums ──
        {
            name: 'extensible enum keeps distinct values 0..n on create (E1)',
            standard: '2,119 of 2,133 standard extensible enums store distinct values; 0 set UseEnumValue=Yes',
            calls: [create('AxEnum', `${prefix}Status`, { enumValues: [{ name: 'Draft', value: 0 }, { name: 'Active', value: 1 }, { name: 'Closed', value: 2 }] })],
            check(results, { xml }) {
                const saved = xml('AxEnum', `${prefix}Status`);
                if (!saved) return `not saved: ${short(results[0])}`;
                const values = enumValues(saved);
                if (values.join() !== '0,1,2') return `saved values ${values.join()}, expected 0,1,2`;
                if (/<UseEnumValue>Yes/.test(saved)) return 'UseEnumValue=Yes on an extensible enum';
                return undefined;
            },
        },
        {
            name: 'value added to an extensible enum gets the next free integer, existing values kept (E1)',
            standard: '2,119 of 2,133 standard extensible enums store distinct values',
            calls: [
                create('AxEnum', `${prefix}Phase`, { enumValues: [{ name: 'One' }, { name: 'Two' }] }),
                update('AxEnum', `${prefix}Phase`, { enumValues: [{ name: 'Three' }] }),
            ],
            check(results, { xml }) {
                const saved = xml('AxEnum', `${prefix}Phase`);
                if (!saved) return `not saved: ${short(results[0])}`;
                const values = enumValues(saved);
                if (values.join() !== '0,1,2') return `saved values ${values.join()}, expected 0,1,2 (${short(results[1])})`;
                return undefined;
            },
        },
        {
            name: 'switching an enum to extensible keeps its stored values (E2)',
            standard: 'stored integers are what database rows hold; standard extensible enums keep gaps (e.g. LedgerTransTxt)',
            calls: [
                create('AxEnum', `${prefix}Fixed`, {
                    properties: { IsExtensible: 'false', UseEnumValue: 'Yes' },
                    enumValues: [{ name: 'None', value: 0 }, { name: 'Ten', value: 10 }, { name: 'Twenty', value: 20 }],
                }),
                update('AxEnum', `${prefix}Fixed`, { properties: { IsExtensible: 'true' } }),
            ],
            check(results, { xml }) {
                const saved = xml('AxEnum', `${prefix}Fixed`);
                if (!saved) return `not saved: ${short(results[0])}`;
                const values = enumValues(saved);
                if (values.join() !== '0,10,20') return `values after the switch ${values.join()}, expected 0,10,20 (${short(results[1])})`;
                return undefined;
            },
        },
        // ── EDTs ──
        {
            name: 'enum EDT without EnumType is refused (T2)',
            standard: '4,764 of 4,767 standard enum EDTs have EnumType (the rest extend another EDT)',
            calls: [create('AxEdt', `${prefix}NoEnumType`, { properties: { EdtType: 'Enum', Label: 'No type' } })],
            check(results, { xml }) { return rejected(results, 0, xml, 'AxEdt', `${prefix}NoEnumType`); },
        },
        {
            name: 'string EDT with ReferenceTable gets its table reference (T3)',
            standard: '629 of 845 standard string EDTs with ReferenceTable also carry AxEdtTableReference',
            calls: [create('AxEdt', `${prefix}GroupRef`, { properties: { EdtType: 'String', StringSize: '20', ReferenceTable: 'XvsDemoGroup' } })],
            check(results, { xml }) {
                const saved = xml('AxEdt', `${prefix}GroupRef`);
                if (!saved) return `not saved: ${short(results[0])}`;
                const ref = /<AxEdtTableReference>([\s\S]*?)<\/AxEdtTableReference>/.exec(saved);
                if (!ref) return /WARNING/.test(results[0].text) ? undefined : 'no table reference and no warning';
                if (tag(ref[1], 'RelatedField') !== 'XvsDemoGroupId' || tag(ref[1], 'Table') !== 'XvsDemoGroup') return `table reference ${ref[1].replace(/\s+/g, ' ')}`;
                return undefined;
            },
        },
        // ── Tables ──
        {
            name: 'relation gets Cardinality/RelatedTableCardinality/RelationshipType, a foreign key on the primary key, constraint named after the field (A1, A2, A11)',
            standard: '45,556 of 46,626 relations have Cardinality; 27,760 are AxTableRelationForeignKey (8,694 on the PrimaryIndex); 42,677 of 47,700 constraints are named after the field, 0 Field_RelatedField',
            calls: [create('AxTable', `${prefix}Vehicle`, {
                properties: { TableGroup: 'Main' },
                fields: [{ name: 'VehicleId', fieldType: 'String', extendedDataType: 'Name' }, groupKeyField],
                relations: [groupRelation],
            })],
            check(results, { xml }) {
                const saved = xml('AxTable', `${prefix}Vehicle`);
                if (!saved) return `not saved: ${short(results[0])}`;
                const rel = relation(saved, 'XvsDemoGroup');
                if (!rel) return 'relation missing';
                const problems = [];
                if (tag(rel, 'Cardinality') !== 'ZeroMore') problems.push(`Cardinality ${tag(rel, 'Cardinality')}`);
                if (tag(rel, 'RelatedTableCardinality') !== 'ZeroOne') problems.push(`RelatedTableCardinality ${tag(rel, 'RelatedTableCardinality')}`);
                if (tag(rel, 'RelationshipType') !== 'Association') problems.push(`RelationshipType ${tag(rel, 'RelationshipType')}`);
                if (!/AxTableRelationForeignKey/.test(rel) || tag(rel, 'Index') !== 'XvsDemoGroupIdIdx') problems.push('not a foreign key relation on XvsDemoGroupIdIdx');
                if (!/<AxTableRelationConstraint[\s\S]*?<Name>GroupId<\/Name>/.test(rel)) problems.push('constraint not named after the field');
                return problems.length ? problems.join('; ') : undefined;
            },
        },
        {
            name: 'relation on a mandatory field is ExactlyOne; documented relation keys are accepted (A1)',
            standard: 'a mandatory foreign key always has a related record (RelatedTableCardinality ExactlyOne)',
            calls: [create('AxTable', `${prefix}Line`, {
                fields: [{ ...groupKeyField, properties: { Mandatory: 'Yes' } }],
                relations: [{ ...groupRelation, cardinality: 'OneMore', relationshipType: 'Composition' }],
            })],
            check(results, { xml }) {
                const saved = xml('AxTable', `${prefix}Line`);
                if (!saved) return `not saved: ${short(results[0])}`;
                const rel = relation(saved, 'XvsDemoGroup');
                if (!rel) return 'relation missing';
                if (tag(rel, 'RelatedTableCardinality') !== 'ExactlyOne') return `RelatedTableCardinality ${tag(rel, 'RelatedTableCardinality')}`;
                if (tag(rel, 'Cardinality') !== 'OneMore' || tag(rel, 'RelationshipType') !== 'Composition') return `given keys not saved: ${rel.replace(/\s+/g, ' ').slice(0, 300)}`;
                return undefined;
            },
        },
        {
            name: 'supplied AutoIdentification keeps AutoPopulate=Yes and its place (A3, A12)',
            standard: '18,146 of 18,533 standard AutoIdentification groups have AutoPopulate=Yes',
            calls: [create('AxTable', `${prefix}Group`, {
                fields: [{ name: 'Code', fieldType: 'String', extendedDataType: 'Name' }],
                fieldGroups: [{ name: 'AutoIdentification', fields: ['Code'] }],
            })],
            check(results, { xml }) {
                const saved = xml('AxTable', `${prefix}Group`);
                if (!saved) return `not saved: ${short(results[0])}`;
                const group = /<AxTableFieldGroup>\s*<Name>AutoIdentification<\/Name>([\s\S]*?)<\/AxTableFieldGroup>/.exec(saved);
                if (!group || !/<AutoPopulate>Yes<\/AutoPopulate>/.test(group[1])) return 'AutoIdentification without AutoPopulate=Yes';
                const names = groupNames(saved);
                if (names.indexOf('AutoIdentification') > names.indexOf('AutoSummary')) return `group order ${names.join(',')}`;
                return undefined;
            },
        },
        {
            name: 'enum field typed by an enum EDT gets the EnumType (A4)',
            standard: '50,542 of 50,791 standard enum fields have EnumType, 21,320 of them also an EDT',
            calls: [
                create('AxEdt', `${prefix}StatusEdt`, { properties: { EdtType: 'Enum', EnumType: 'XvsDemoStatus' } }),
                create('AxTable', `${prefix}EnumField`, { fields: [{ name: 'Status', fieldType: 'Enum', extendedDataType: `${prefix}StatusEdt` }] }),
            ],
            check(results, { xml }) {
                const saved = xml('AxTable', `${prefix}EnumField`);
                if (!saved) return `not saved: ${short(results[1])}`;
                return /<EnumType>XvsDemoStatus<\/EnumType>/.test(saved) ? undefined : 'enum field saved without EnumType';
            },
        },
        {
            name: 'alternate key that allows duplicates is refused (A5)',
            standard: '0 of 12,224 standard alternate keys allow duplicates',
            calls: [create('AxTable', `${prefix}BadKey`, {
                fields: [{ name: 'Code', fieldType: 'String', extendedDataType: 'Name' }],
                indexes: [{ name: 'CodeIdx', allowDuplicates: true, alternateKey: true, fields: ['Code'] }],
            })],
            check(results, { xml }) { return rejected(results, 0, xml, 'AxTable', `${prefix}BadKey`); },
        },
        {
            name: 'unknown item key is refused instead of dropped (A6)',
            standard: 'a dropped Mandatory leaves a field optional that the agent asked to be mandatory',
            calls: [create('AxTable', `${prefix}Unknown`, { fields: [{ name: 'Code', fieldType: 'String', extendedDataType: 'Name', mandatory: true }] })],
            check(results, { xml }) { return rejected(results, 0, xml, 'AxTable', `${prefix}Unknown`); },
        },
        {
            name: 'delete action gets the child table relation (A8)',
            standard: 'standard delete actions that name a relation name the child relation pointing to the table (193 of 194)',
            calls: [
                create('AxTable', `${prefix}Parent`, {
                    fields: [{ name: 'Code', fieldType: 'String', extendedDataType: 'Name' }],
                    indexes: [{ name: 'CodeIdx', alternateKey: true, fields: ['Code'] }],
                    properties: { PrimaryIndex: 'CodeIdx' },
                }),
                create('AxTable', `${prefix}Child`, {
                    fields: [{ name: 'ParentCode', fieldType: 'String', extendedDataType: 'Name' }],
                    relations: [{ name: 'Parent', relatedTable: `${prefix}Parent`, constraints: [{ field: 'ParentCode', relatedField: 'Code' }] }],
                }),
                update('AxTable', `${prefix}Parent`, { deleteActions: [{ table: `${prefix}Child`, deleteAction: 'Cascade' }] }),
            ],
            check(results, { xml }) {
                const saved = xml('AxTable', `${prefix}Parent`);
                if (!saved) return `not saved: ${short(results[0])}`;
                const da = /<AxTableDeleteAction>([\s\S]*?)<\/AxTableDeleteAction>/.exec(saved);
                if (!da) return `no delete action: ${short(results[2])}`;
                return tag(da[1], 'Relation') === 'Parent' ? undefined : `delete action Relation '${tag(da[1], 'Relation') ?? ''}'`;
            },
        },
        {
            name: 'staging table is not told to use CacheLookup Found or fill Auto groups; enum field uses the enum label (A9)',
            standard: '4,639 of 4,653 standard staging tables use CacheLookup None; their Auto groups are empty',
            calls: [create('AxTable', `${prefix}Staging`, {
                properties: { TableGroup: 'Staging', CacheLookup: 'None', SaveDataPerCompany: 'No', Label: 'Staging' },
                fields: [{ name: 'Status', fieldType: 'Enum', enumType: 'XvsDemoStatus' }],
            })],
            check(results, { xml }) {
                if (!xml('AxTable', `${prefix}Staging`)) return `not saved: ${short(results[0])}`;
                const t = results[0].text;
                const bad = [/CacheLookup/i.test(t) && 'CacheLookup advice', /AutoIdentification|AutoLookup/.test(t) && 'Auto group advice', /Status[^\n]*no label/i.test(t) && 'enum field label warning'].filter(Boolean);
                return bad.length ? `${bad.join(', ')}: ${short(results[0])}` : undefined;
            },
        },
        {
            name: 'read output keeps alternateKey and relation properties (A10)',
            standard: 'resending the read JSON must not turn an alternate key into a plain index',
            calls: [
                create('AxTable', `${prefix}ReadBack`, {
                    fields: [groupKeyField],
                    indexes: [{ name: 'GroupIdx', alternateKey: true, fields: ['GroupId'] }],
                    relations: [groupRelation],
                }),
                read('AxTable', `${prefix}ReadBack`),
            ],
            check(results) {
                const t = results[1].text;
                if (!/"alternateKey"\s*:\s*true/.test(t)) return `read output without alternateKey: ${t.slice(0, 400)}`;
                if (!/"cardinality"\s*:\s*"ZeroMore"/i.test(t)) return 'read output without relation cardinality';
                return undefined;
            },
        },
        // ── Extensions ──
        {
            name: 'table extension refuses root properties outside Microsoft\'s list (X1)',
            standard: 'Learn "Modify table properties through extension": CountryRegionCodes, CreatedBy, CreatedDateTime, FormRef, ModifiedBy, ModifiedDateTime, PreviewPartRef, Tags, TitleField1, TitleField2; standard: 6 root modifications in 1,019 extensions, all Created*/Modified*',
            calls: [create('AxTableExtension', `CustGroup.${prefix}`, { properties: { SaveDataPerCompany: 'No' } })],
            check(results, { xml }) { return rejected(results, 0, xml, 'AxTableExtension', `CustGroup.${prefix}`); },
        },
        {
            name: 'table extension accepts a documented root property (X1)',
            standard: 'ModifiedDateTime is the most used standard root modification (3 of 6)',
            calls: [create('AxTableExtension', `CustGroup.${prefix}Ok`, { properties: { ModifiedDateTime: 'Yes' } })],
            check(results, { xml }) {
                const saved = xml('AxTableExtension', `CustGroup.${prefix}Ok`);
                return saved && /ModifiedDateTime/.test(saved) ? undefined : `not saved: ${short(results[0])}`;
            },
        },
        {
            name: 'fields added to a base field group become a field group extension (X2)',
            standard: '248 field-group extensions in standard table extensions; a second group with the base name is a duplicate',
            calls: [create('AxTableExtension', `CustGroup.${prefix}Fg`, {
                fields: [{ name: `${prefix}Note`, fieldType: 'String', extendedDataType: 'Description' }],
                fieldGroups: [{ name: 'Overview', fields: [`${prefix}Note`] }],
            })],
            check(results, { xml }) {
                const saved = xml('AxTableExtension', `CustGroup.${prefix}Fg`);
                if (!saved) return `not saved: ${short(results[0])}`;
                if (groupNames(saved).includes('Overview')) return 'a second field group named Overview was created';
                return /<AxTableFieldGroupExtension>\s*<Name>Overview<\/Name>[\s\S]*?Note/.test(saved) ? undefined : 'no field group extension for Overview';
            },
        },
        {
            name: 'EDT extension refuses StringSize above 1000 (Y1)',
            standard: 'the platform validator: StringSize cannot be higher than 1000',
            calls: [create('AxEdtExtension', `Name.${prefix}`, { properties: { StringSize: '2000' } })],
            check(results, { xml }) { return rejected(results, 0, xml, 'AxEdtExtension', `Name.${prefix}`); },
        },
        {
            name: 'EDT extension refuses StringSize when the base says StringSizeIsExtensible=No (Y1)',
            standard: '100 standard string EDTs set StringSizeIsExtensible=No',
            calls: [create('AxEdtExtension', `AssetIntercompanyTransferMappingStringValue.${prefix}`, { properties: { StringSize: '1000' } })],
            check(results, { xml }) { return rejected(results, 0, xml, 'AxEdtExtension', `AssetIntercompanyTransferMappingStringValue.${prefix}`); },
        },
        {
            name: 'EDT extension refuses NoOfDecimals unless the base has NoOfDecimalsIsExtensible (Y2)',
            standard: 'Learn extensible-edts: NoOfDecimals changes only when NoOfDecimalsIsExtensible is true (73 standard Real EDTs); RealBase is not',
            calls: [create('AxEdtExtension', `RealBase.${prefix}`, { properties: { NoOfDecimals: '4' } })],
            check(results, { xml }) { return rejected(results, 0, xml, 'AxEdtExtension', `RealBase.${prefix}`); },
        },
        {
            name: 'EDT extension accepts NoOfDecimals on an EDT marked NoOfDecimalsIsExtensible (Y2)',
            standard: 'AmountQty has NoOfDecimalsIsExtensible=true (Learn decimal-point-precision)',
            calls: [create('AxEdtExtension', `AmountQty.${prefix}`, { properties: { NoOfDecimals: '4' } })],
            check(results, { xml }) {
                const saved = xml('AxEdtExtension', `AmountQty.${prefix}`);
                return saved && /NoOfDecimals/.test(saved) ? undefined : `not saved: ${short(results[0])}`;
            },
        },
        {
            name: 'EDT extension refuses properties outside Microsoft\'s list (Y3)',
            standard: 'Learn modify-edt: Label, HelpText, FormHelp, CountryRegionCodes, StringSize, NoOfDecimals; standard uses StringSize/FormHelp/Label/CountryRegionCodes only',
            calls: [create('AxEdtExtension', `Description.${prefix}`, { properties: { DisplayLength: '40' } })],
            check(results, { xml }) { return rejected(results, 0, xml, 'AxEdtExtension', `Description.${prefix}`); },
        },
        {
            name: 'enum extension refuses a root Label change',
            standard: '0 of 277 standard enum extensions modify root properties; Learn documents only CountryRegionCodes',
            calls: [create('AxEnumExtension', `AccountOrder.${prefix}`, { properties: { Label: 'Order' } })],
            check(results, { xml }) { return rejected(results, 0, xml, 'AxEnumExtension', `AccountOrder.${prefix}`); },
        },
        {
            name: 'view extension refuses root Label/TitleField1 (W2)',
            standard: '0 of 17 standard view extensions modify root properties; Learn documents only CountryRegionCodes',
            calls: [create('AxViewExtension', `LogisticsPostalAddressView.${prefix}`, { properties: { Label: 'Addresses' } })],
            check(results, { xml }) { return rejected(results, 0, xml, 'AxViewExtension', `LogisticsPostalAddressView.${prefix}`); },
        },
        {
            name: 'query extension refuses a root Title change (S2)',
            standard: '0 of 19 standard query extensions modify root properties; Learn: ranges, data sources and fields only',
            calls: [create('AxQuerySimpleExtension', `VendTableCube.${prefix}`, { properties: { Title: 'Vendors' } })],
            check(results, { xml }) { return rejected(results, 0, xml, 'AxQuerySimpleExtension', `VendTableCube.${prefix}`); },
        },
        {
            name: 'form extension refuses a root TitleDataSource change (forms E3)',
            standard: '0 of 1,110 standard form extensions modify TitleDataSource/DataSource (root mods: Pattern 3, Caption 1, UseCaptionFromMenuItem 1)',
            calls: [create('AxFormExtension', `CustGroup.${prefix}`, { properties: { TitleDataSource: 'CustGroup' } })],
            check(results, { xml }) { return rejected(results, 0, xml, 'AxFormExtension', `CustGroup.${prefix}`); },
        },
        {
            name: 'menu item extension refuses a license change (menus E1)',
            standard: '0 of 4 standard menu item extensions touch licenses (all change Object only)',
            calls: [create('AxMenuItemDisplayExtension', `CustGroup.${prefix}`, { properties: { MaintainUserLicense: 'Project' } })],
            check(results, { xml }) { return rejected(results, 0, xml, 'AxMenuItemDisplayExtension', `CustGroup.${prefix}`); },
        },
    ],
};
