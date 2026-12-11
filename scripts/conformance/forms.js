// Conformance: forms, form extensions, form parts, info parts, cues and cue groups.
// Rules rest on a survey of every standard object in PackagesLocalDirectory 10.0.2790.108
// (9,502 forms, 1,110 form extensions, 222 form parts, 4 info parts, 106 cues, 46 cue groups, 716 form part references).
'use strict';
const prefix = 'XvsCfFrm';
const M = 'testcust';
const L = '@XvsDemoLabels:XvsDemoStatus';
const DS = 'XvsDemoGroup';

const createForm = (name, extra = {}) => ({ name: 'xpp_create_object', arguments: { objectType: 'AxForm', objectName: name, modelName: M, ...extra } });
const updateForm = (name, extra = {}) => ({ name: 'xpp_update_object', arguments: { objectType: 'AxForm', objectName: name, ...extra } });
const applyPattern = (name, pattern, extra = {}) => ({ name: 'xpp_apply_form_pattern', arguments: { objectType: 'AxForm', objectName: name, pattern, ...extra } });
const create = (objectType, objectName, extra = {}) => ({ name: 'xpp_create_object', arguments: { objectType, objectName, modelName: M, ...extra } });

/** The XML of the control with that name (its own element only, up to its first child list). */
function control(xml, name) {
    const at = xml.indexOf(`<Name>${name}</Name>`);
    if (at < 0) return undefined;
    const start = xml.lastIndexOf('<AxFormControl', at);
    return xml.slice(start, xml.indexOf('</AxFormControl>', at));
}
const dataSourceXml = (xml, name) => {
    const at = xml.indexOf(`<Name>${name}</Name>`, xml.indexOf('<DataSources>'));
    return at < 0 ? '' : xml.slice(at, xml.indexOf('</AxFormDataSource>', at)).replace(/<Fields>[\s\S]*<\/Fields>/, '');
};
const saved = (results, i = 0) => !results[i].isError;
const short = text => text.replace(/\s+/g, ' ').slice(0, 300);

module.exports = {
    prefix,
    cases: [
        {
            name: 'F1: Pattern in the create properties gives a pattern form in one call',
            standard: 'SimpleList forms carry PatternVersion 1.1 (1,942 of 1,942) and the controls the pattern requires',
            calls: [createForm(`${prefix}Pat`, { properties: { Pattern: 'SimpleList', Caption: L }, dataSources: [{ name: DS, table: DS }] })],
            check(results, { xml }) {
                const x = xml('AxForm', `${prefix}Pat`);
                if (!x) return `not saved: ${short(results[0].text)}`;
                const design = x.slice(x.lastIndexOf('<Design>'));
                if (!/<Pattern[^>]*>SimpleList<\/Pattern>/.test(design) || !/<PatternVersion[^>]*>1\.1<\/PatternVersion>/.test(design)) return 'Design has no SimpleList 1.1 pattern';
                if (!control(x, 'ActionPane')) return 'the pattern\'s ActionPane was not created';
                return undefined;
            },
        },
        {
            name: 'F1: Pattern in the update properties applies the pattern',
            standard: 'ListPage forms carry PatternVersion "UX7 1.0" and the controls the pattern requires',
            calls: [createForm(`${prefix}PatUpd`, { properties: { Caption: L }, dataSources: [{ name: DS, table: DS }] }),
                updateForm(`${prefix}PatUpd`, { properties: { Pattern: 'ListPage' } })],
            check(results, { xml }) {
                if (results[1].isError) return `update failed: ${short(results[1].text)}`;
                const design = (xml('AxForm', `${prefix}PatUpd`) || '').split('<Design>').pop();
                if (!/<Pattern[^>]*>ListPage<\/Pattern>/.test(design) || !/<PatternVersion[^>]*>UX7 1\.0<\/PatternVersion>/.test(design)) return 'Design has no ListPage pattern';
                return undefined;
            },
        },
        {
            name: 'F4/F7: SimpleList pattern: data source InsertIfEmpty No, grid named Grid and bindable as Grid',
            standard: 'InsertIfEmpty=No on SimpleList 1,227/1,942; SimpleList grids are named Grid 1,481/1,942',
            calls: [createForm(`${prefix}SL`, { properties: { Caption: L } }),
                applyPattern(`${prefix}SL`, 'SimpleList', { dataSource: DS, bindings: [{ control: 'Grid', fields: ['XvsDemoGroupId', 'Description'] }] })],
            check(results, { xml }) {
                if (results[1].isError) return `apply failed: ${short(results[1].text)}`;
                const x = xml('AxForm', `${prefix}SL`);
                if (!/<InsertIfEmpty>No<\/InsertIfEmpty>/.test(dataSourceXml(x, DS))) return 'data source InsertIfEmpty is not No';
                const grid = control(x, 'Grid');
                if (!grid || !/AxFormGridControl/.test(grid)) return 'no grid named Grid';
                if (!/<DataField>Description<\/DataField>/.test(x)) return 'binding to Grid added no field';
                return undefined;
            },
        },
        {
            name: 'F5: ListPage pattern: data source not editable',
            standard: 'ListPage root data source AllowEdit=No 140/185, AllowCreate=No 128/185',
            calls: [createForm(`${prefix}LP`, { properties: { Caption: L } }), applyPattern(`${prefix}LP`, 'ListPage', { dataSource: DS })],
            check(results, { xml }) {
                if (results[1].isError) return `apply failed: ${short(results[1].text)}`;
                const ds = dataSourceXml(xml('AxForm', `${prefix}LP`), DS);
                if (!/<AllowEdit>No<\/AllowEdit>/.test(ds) || !/<AllowCreate>No<\/AllowCreate>/.test(ds)) return `data source still editable: ${ds.replace(/\s+/g, ' ').slice(0, 200)}`;
                return undefined;
            },
        },
        {
            name: 'F6: DetailsMaster pattern: HeaderTitle bound to the title field',
            standard: 'TitleField controls bound 159/185 DetailsMaster',
            calls: [createForm(`${prefix}DM`, { properties: { Caption: L } }), applyPattern(`${prefix}DM`, 'DetailsMaster', { dataSource: DS })],
            check(results, { xml }) {
                if (results[1].isError) return `apply failed: ${short(results[1].text)}`;
                const title = control(xml('AxForm', `${prefix}DM`), 'HeaderTitle');
                if (!title) return 'no HeaderTitle control';
                if (!/<DataField>XvsDemoGroupId<\/DataField>/.test(title)) return `HeaderTitle not bound to TitleField1: ${title.replace(/\s+/g, ' ').slice(0, 200)}`;
                return undefined;
            },
        },
        {
            name: 'F2: a RecId foreign key field gets a ReferenceGroup control',
            standard: 'standard CustGroup grid shows its RecId foreign keys as ReferenceGroup (BankCustPaymIdTable, CustAccountNumSeq, ...)',
            calls: [createForm(`${prefix}Ref`, {
                properties: { Caption: L }, dataSources: [{ name: 'CustGroup', table: 'CustGroup' }],
                controls: [{ name: 'Grid', controlType: 'Grid', parent: 'Design', dataSource: 'CustGroup', controls: [{ name: 'Grid_Bank', dataField: 'BankCustPaymIdTable' }] }],
            })],
            check(results, { xml }) {
                const x = xml('AxForm', `${prefix}Ref`);
                if (!x) return `not saved: ${short(results[0].text)}`;
                const c = control(x, 'Grid_Bank');
                if (!/AxFormReferenceGroupControl/.test(c) || !/<ReferenceField>BankCustPaymIdTable<\/ReferenceField>/.test(c)) return `not a ReferenceGroup: ${c.replace(/\s+/g, ' ').slice(0, 200)}`;
                return undefined;
            },
        },
        {
            name: 'F2: DefaultDimension is not shown as a raw Int64 control',
            standard: 'standard forms edit DefaultDimension with a DimensionEntryControl (e.g. CustTable TabFinancialDimensions), never an Int64 control',
            calls: [createForm(`${prefix}Dim`, {
                properties: { Caption: L }, dataSources: [{ name: 'CustGroup', table: 'CustGroup' }],
                controls: [{ name: 'Grid', controlType: 'Grid', parent: 'Design', dataSource: 'CustGroup', controls: [{ name: 'Grid_Dim', dataField: 'DefaultDimension' }] }],
            })],
            check(results, { xml }) {
                const x = xml('AxForm', `${prefix}Dim`);
                if (x && /AxFormInt64Control/.test(control(x, 'Grid_Dim') || '')) return 'DefaultDimension saved as an Int64 control';
                if (!x && !/DimensionEntryControl/.test(results[0].text)) return `refused without pointing to DimensionEntryControl: ${short(results[0].text)}`;
                return undefined;
            },
        },
        {
            name: 'F3: ReferenceGroup takes dataField and the grid\'s data source',
            standard: 'ReferenceGroup controls bind ReferenceField on the data source (standard CustGroup Grid_BankCustPaymIdTable)',
            calls: [createForm(`${prefix}RG`, {
                properties: { Caption: L }, dataSources: [{ name: 'CustGroup', table: 'CustGroup' }],
                controls: [{ name: 'Grid', controlType: 'Grid', parent: 'Design', dataSource: 'CustGroup', controls: [{ name: 'Grid_Seq', controlType: 'ReferenceGroup', dataField: 'CustAccountNumSeq' }] }],
            })],
            check(results, { xml }) {
                const x = xml('AxForm', `${prefix}RG`);
                if (!x) return `not saved: ${short(results[0].text)}`;
                const c = control(x, 'Grid_Seq');
                if (!/<ReferenceField>CustAccountNumSeq<\/ReferenceField>/.test(c) || !/<DataSource>CustGroup<\/DataSource>/.test(c)) return `ReferenceGroup not bound: ${c.replace(/\s+/g, ' ').slice(0, 200)}`;
                return undefined;
            },
        },
        {
            name: 'F3: ReferenceGroup on a non-RecId field is refused',
            standard: 'ReferenceField is always a RecId foreign key (Int64 with a relation to RecId) in standard forms',
            calls: [createForm(`${prefix}RGBad`, {
                properties: { Caption: L }, dataSources: [{ name: 'CustGroup', table: 'CustGroup' }],
                controls: [{ name: 'RGBad', controlType: 'ReferenceGroup', parent: 'Design', dataSource: 'CustGroup', properties: { ReferenceField: 'CustGroup' } }],
            })],
            check(results, { xml }) {
                if (xml('AxForm', `${prefix}RGBad`)) return 'saved a ReferenceGroup on a string field';
                if (!/RecId/.test(results[0].text)) return `refused without explaining: ${short(results[0].text)}`;
                return undefined;
            },
        },
        {
            name: 'F8: data source fields: the table\'s own and system fields, no other models\' extension fields',
            standard: '1,938 of 1,942 SimpleList data sources list RecId; field lists hold the table\'s own fields',
            calls: [createForm(`${prefix}Fld`, { properties: { Caption: L }, dataSources: [{ name: 'CustGroup', table: 'CustGroup' }] })],
            check(results, { xml }) {
                const x = xml('AxForm', `${prefix}Fld`);
                if (!x) return `not saved: ${short(results[0].text)}`;
                if (!/<DataField>RecId<\/DataField>/.test(x)) return 'no RecId in the field list';
                if (/<DataField>IsPublicSector_IT<\/DataField>/.test(x)) return 'lists IsPublicSector_IT from another model\'s table extension';
                return undefined;
            },
        },
        {
            name: 'F9: a joined data source without a relation is reported',
            standard: 'joined data sources join through a table relation (unverified at runtime; the compiler does not check)',
            calls: [createForm(`${prefix}Join`, {
                properties: { Caption: L },
                dataSources: [{ name: DS, table: DS }, { name: 'CustGroup', table: 'CustGroup', parentDataSource: DS, linkType: 'InnerJoin' }],
            })],
            check(results) {
                if (!/(WARNING|Best-practice)[\s\S]*relation/i.test(results[0].text) && !(results[0].isError && /relation/i.test(results[0].text)))
                    return `no notice about the missing relation: ${short(results[0].text)}`;
                return undefined;
            },
        },
        {
            name: 'F10: a quick filter must target an existing grid',
            standard: 'every standard QuickFilterControl targets a grid of the form',
            calls: [createForm(`${prefix}QF`, {
                properties: { Caption: L }, dataSources: [{ name: DS, table: DS }],
                controls: [{ name: 'QF', controlType: 'Custom', parent: 'Design', extension: 'QuickFilterControl', extensionProperties: { targetControlName: 'NoSuchGrid' } }],
            })],
            check(results, { xml }) {
                if (xml('AxForm', `${prefix}QF`)) return 'saved a quick filter targeting a missing control';
                if (!/NoSuchGrid/.test(results[0].text)) return `refused without naming the target: ${short(results[0].text)}`;
                return undefined;
            },
        },
        {
            name: 'F11: a part referencing an ordinary form is reported',
            standard: '0 of 711 standard part references open a form that is not a part form (FormPart* / Custom pattern)',
            calls: [createForm(`${prefix}Part`, { properties: { Caption: L }, dataSources: [{ name: DS, table: DS }], parts: [{ name: `${prefix}PartRef`, menuItemName: 'XvsDemoGroup', dataSource: DS }] })],
            check(results) {
                if (!/XvsDemoGroup[^\n]*(part|FactBox)/i.test(results[0].text)) return `no notice: ${short(results[0].text)}`;
                return undefined;
            },
        },
        {
            name: 'F12: MenuFunctionButton without MenuItemName and literal captions are reported',
            standard: 'MenuFunctionButton has MenuItemName 17,288 of 17,908; captions are labels',
            calls: [createForm(`${prefix}Lit`, {
                properties: { Caption: 'My form' }, dataSources: [{ name: DS, table: DS }],
                controls: [{ name: 'BtnNoItem', controlType: 'MenuFunctionButton', parent: 'Design' }],
            })],
            check(results) {
                if (!/BtnNoItem[^\n]*MenuItemName/.test(results[0].text)) return `no notice about BtnNoItem: ${short(results[0].text)}`;
                if (!/literal/i.test(results[0].text)) return 'no notice about the literal caption';
                return undefined;
            },
        },
        {
            name: 'F13: reading a form shows its data source properties',
            standard: 'read output is reused as input (round trip)',
            calls: [createForm(`${prefix}Read`, { properties: { Caption: L }, dataSources: [{ name: DS, table: DS, properties: { AllowCreate: 'No', InsertIfEmpty: 'No' } }] }),
                { name: 'xpp_read_object', arguments: { objectType: 'AxForm', objectName: `${prefix}Read` } }],
            check(results) {
                if (!/AllowCreate[^\n]*No/.test(results[1].text)) return `read does not show AllowCreate: ${short(results[1].text.slice(results[1].text.indexOf('Data Sources')))}`;
                return undefined;
            },
        },
        {
            name: 'E1/E2: reading a form extension: no control modification shown as root property, control properties kept',
            standard: 'read output is reused as input (round trip)',
            calls: [create('AxFormExtension', `CustGroup.${prefix}`, {
                controls: [{ name: `${prefix}Btn`, controlType: 'MenuFunctionButton', parent: 'ButtonGroup', properties: { MenuItemName: 'XvsDemoGroup', MenuItemType: 'Display' } }],
                controlModifications: [{ name: 'Grid_Name', properties: { Visible: 'No' } }],
            }), { name: 'xpp_read_object', arguments: { objectType: 'AxFormExtension', objectName: `CustGroup.${prefix}` } }],
            check(results) {
                if (results[0].isError) return `create failed: ${short(results[0].text)}`;
                const text = results[1].text;
                const props = /=== Properties[^\n]*\n([^\n]*)/.exec(text);
                if (props && /Visible/.test(props[1])) return `control modification shown as root property: ${props[1]}`;
                const ctl = text.slice(text.indexOf('=== Controls'));
                if (!/MenuItemName/.test(ctl)) return `extension control read without MenuItemName: ${short(ctl)}`;
                return undefined;
            },
        },
        {
            name: 'E4: a form extension column duplicating a base column is reported',
            standard: 'standard extensions add columns for fields the base form does not show',
            calls: [create('AxFormExtension', `CustGroup.${prefix}Dup`, {
                controls: [{ name: `${prefix}Tax`, parent: 'Grid', dataSource: 'CustGroup', dataField: 'TaxGroupId' }],
            })],
            check(results) {
                if (!/TaxGroupId[^\n]*(already|Grid_TaxGroupId)/.test(results[0].text)) return `no notice: ${short(results[0].text)}`;
                return undefined;
            },
        },
        {
            name: 'P1: a form part needs a caption',
            standard: 'Caption on 222 of 222 standard form parts',
            calls: [create('AxFormPart', `${prefix}FPart`, { properties: { Form: 'XvsDemoGroup' } })],
            check(results, { xml }) {
                if (xml('AxFormPart', `${prefix}FPart`)) return 'saved without Caption';
                if (!/Caption/.test(results[0].text)) return `refused without naming Caption: ${short(results[0].text)}`;
                return undefined;
            },
        },
        {
            name: 'P2: a form part on an ordinary form is reported',
            standard: 'standard form parts open FormPartFactboxCard 97, FactboxGrid 43, Custom 19 of 222 (2 SimpleList)',
            calls: [create('AxFormPart', `${prefix}FPartSL`, { properties: { Form: 'XvsDemoGroup', Caption: L } })],
            check(results) {
                if (results[0].isError) return `refused: ${short(results[0].text)}`;
                if (!/XvsDemoGroup[^\n]*(part|FactBox)/i.test(results[0].text)) return `no notice: ${short(results[0].text)}`;
                return undefined;
            },
        },
        {
            name: 'I1: info part groups show labels like standard ones',
            standard: 'info part groups: ShowLabels=Yes 7/7, VerticalSpacing=Yes 6/7, RowCountWhenSmall=5 6/7',
            calls: [create('AxInfoPart', `${prefix}Info`, {
                properties: { Query: 'CustTable', Caption: L },
                layoutGroups: [{ name: 'Header', dataSource: 'CustTable', fields: [{ dataField: 'AccountNum' }] }],
            })],
            check(results, { xml }) {
                const x = xml('AxInfoPart', `${prefix}Info`);
                if (!x) return `not saved: ${short(results[0].text)}`;
                if (!/<ShowLabels>Yes<\/ShowLabels>/.test(x) || !/<VerticalSpacing>Yes<\/VerticalSpacing>/.test(x) || !/<RowCountWhenSmall>5<\/RowCountWhenSmall>/.test(x))
                    return 'group defaults differ from standard';
                return undefined;
            },
        },
        {
            name: 'I2: info part fields need a data source',
            standard: 'every standard info part field carries a DataSource (on the field or its group)',
            calls: [create('AxInfoPart', `${prefix}InfoBad`, {
                properties: { Query: 'CustTable', Caption: L },
                layoutGroups: [{ name: 'Header', fields: [{ dataField: 'AccountNum' }] }],
            })],
            check(results, { xml }) {
                if (xml('AxInfoPart', `${prefix}InfoBad`)) return 'saved a field without a data source';
                if (!/dataSource|DataSource/.test(results[0].text)) return `refused without explaining: ${short(results[0].text)}`;
                return undefined;
            },
        },
        {
            name: 'C1: a cue gets CueMax 50 by default',
            standard: 'CueMax 50 on 73 of 106 standard cues, never 0',
            calls: [create('AxPartCue', `${prefix}Cue`, { properties: { MenuItemName: 'XvsDemoGroup', Label: L } })],
            check(results, { xml }) {
                const x = xml('AxPartCue', `${prefix}Cue`);
                if (!x) return `not saved: ${short(results[0].text)}`;
                if (!/<CueMax>50<\/CueMax>/.test(x)) return 'CueMax is not 50';
                return undefined;
            },
        },
        {
            name: 'C2: a cue needs a label',
            standard: 'Label on 106 of 106 standard cues',
            calls: [create('AxPartCue', `${prefix}CueNoLbl`, { properties: { MenuItemName: 'XvsDemoGroup' } })],
            check(results, { xml }) {
                if (xml('AxPartCue', `${prefix}CueNoLbl`)) return 'saved without Label';
                return undefined;
            },
        },
        {
            name: 'C2: a cue sums a numeric field only',
            standard: 'standard cues with ShowSum sum amounts (AmountMST, Estimate, EstimatedRevenue)',
            calls: [create('AxPartCue', `${prefix}CueSum`, { properties: { MenuItemName: 'XvsDemoGroup', Label: L, ShowSum: 'Yes', Table: DS, DataField: 'Description' } })],
            check(results, { xml }) {
                if (xml('AxPartCue', `${prefix}CueSum`)) return 'saved a sum of a string field';
                return undefined;
            },
        },
        {
            name: 'G1: a cue group needs a label',
            standard: 'Label on 46 of 46 standard cue groups',
            calls: [create('AxPartCueGroup', `${prefix}CueGrp`, { cues: [] })],
            check(results, { xml }) {
                if (xml('AxPartCueGroup', `${prefix}CueGrp`)) return 'saved without Label';
                return undefined;
            },
        },
    ],
};
