#!/usr/bin/env node
'use strict';

// Tier 2 Batched Maximal-Variation ("Kitchen-Sink") All-Element-Types Compiler Suite
// Design spec: docs/design-19-ownership-and-element-types.md (§3.1, §4.5 Tier 2)
//
// Usage:
//   node scripts/all-element-types-test.js [--keep] [--area <name[,name...]>] [--config <path>] [--exe <path>] [--project <path>]
//
// Areas (when --area is omitted, ALL 78 authorable types run and the 100% 78-type coverage gate is enforced):
//   labels-types, data-model, code-services, ui-menus, security, workflow, analytics, reports, extensions
//
// Safety:
//   Strictly guarded via resolveTestConfig() — refuses to run unless ModelStoreFolder is the isolated
//   CustomXppMetadata* test store containing model 'testcust'. Cleans up every XvsKs* element in finally
//   (reverse dependency order) unless --keep is passed.

const { spawn } = require('child_process');
const fs = require('fs');
const path = require('path');
const { resolveTestConfig } = require('./test-config');

const REPO_ROOT = path.resolve(__dirname, '..');
const MODEL = 'testcust';
const DEFAULT_PROJECT = 'C:\\Users\\Mohamed Nazmi\\source\\repos\\XvsDemo\\XvsDemo.rnrproj';
const SUITE_TIMEOUT_MS = 45 * 60 * 1000;

// Valid 1x1 transparent PNG base64 for AxReportEmbeddedImage.
const ONE_BY_ONE_PNG_BASE64 =
    'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==';

// Canonical 78 authorable D365FO IMetadataProvider types (60 root + 18 extension) matching ElementTypeRegistry.cs.
const CANONICAL_60_ROOT_TYPES = [
    // Data Model & Base Types (9)
    'AxTable',
    'AxView',
    'AxMap',
    'AxDataEntityView',
    'AxCompositeDataEntityView',
    'AxQuery',
    'AxTableCollection',
    'AxEdt',
    'AxEnum',
    // Labels (1)
    'AxLabelFile',
    // Code & Resources (6)
    'AxClass',
    'AxMacroDictionary',
    'AxEventSubscription',
    'AxResource',
    'AxReference',
    'AxSkill',
    // User Interface & Menus (10)
    'AxForm',
    'AxFormPart',
    'AxInfoPart',
    'AxPartCue',
    'AxPartCueGroup',
    'AxMenu',
    'AxMenuItemDisplay',
    'AxMenuItemAction',
    'AxMenuItemOutput',
    'AxTile',
    // Security & Configuration (8)
    'AxSecurityPrivilege',
    'AxSecurityDuty',
    'AxSecurityRole',
    'AxSecurityPolicy',
    'AxSecurityDirectAccessPermission',
    'AxConfigurationKey',
    'AxConfigurationKeyGroup',
    'AxLicenseCode',
    // Services (2)
    'AxService',
    'AxServiceGroup',
    // Workflow (9)
    'AxWorkflowCategory',
    'AxWorkflowTemplate',
    'AxWorkflowApproval',
    'AxWorkflowTask',
    'AxWorkflowAutomatedTask',
    'AxWorkflowDueDateCalculationProvider',
    'AxWorkflowHierarchyAssignmentProvider',
    'AxWorkflowParticipantAssignmentProvider',
    'AxWorkflowQueueAssignmentProvider',
    // Analytics & BI (6)
    'AxKPI',
    'AxAggregateMeasurement',
    'AxAggregateDimension',
    'AxAggregateDataEntity',
    'AxAggregateCalculatedMeasureTemplate',
    'AxAggregateCalculatedMeasureTemplateOtherPeriod',
    // SSRS Reports (9)
    'AxReport',
    'AxReportEmbeddedImage',
    'AxReportExternalDataSource',
    'AxReportLayoutTemplate',
    'AxReportListStyleTemplate',
    'AxReportMatrixStyleTemplate',
    'AxReportPieDoughnutChartStyleTemplate',
    'AxReportTableStyleTemplate',
    'AxReportXYChartStyleTemplate',
];

const CANONICAL_18_EXTENSION_TYPES = [
    'AxTableExtension',
    'AxViewExtension',
    'AxMapExtension',
    'AxDataEntityViewExtension',
    'AxQuerySimpleExtension',
    'AxEdtExtension',
    'AxEnumExtension',
    'AxSkillExtension',
    'AxFormExtension',
    'AxMenuExtension',
    'AxMenuItemDisplayExtension',
    'AxMenuItemActionExtension',
    'AxMenuItemOutputExtension',
    'AxSecurityDutyExtension',
    'AxSecurityRoleExtension',
    'AxWorkflowTemplateExtension',
    'AxWorkflowApprovalExtension',
    'AxWorkflowTaskExtension',
];

const CANONICAL_78_TYPES = [...CANONICAL_60_ROOT_TYPES, ...CANONICAL_18_EXTENSION_TYPES];

if (CANONICAL_60_ROOT_TYPES.length !== 60 || CANONICAL_18_EXTENSION_TYPES.length !== 18 || new Set(CANONICAL_78_TYPES).size !== 78) {
    throw new Error(`Internal canonical type count mismatch: root=${CANONICAL_60_ROOT_TYPES.length}, ext=${CANONICAL_18_EXTENSION_TYPES.length}`);
}

const VALID_AREAS = new Set([
    'labels-types',
    'data-model',
    'code-services',
    'ui-menus',
    'security',
    'workflow',
    'analytics',
    'reports',
    'extensions',
]);

// Transitive area prerequisites when --area <subset> is used for targeted debugging.
const AREA_PREREQUISITES = {
    'labels-types': [],
    'data-model': ['labels-types'],
    'code-services': ['labels-types', 'data-model'],
    'ui-menus': ['labels-types', 'data-model', 'code-services'],
    'security': ['labels-types', 'data-model', 'code-services', 'ui-menus'],
    'workflow': ['labels-types', 'data-model', 'code-services', 'ui-menus'],
    'analytics': ['labels-types', 'data-model'],
    'reports': ['labels-types', 'data-model', 'code-services'],
    'extensions': ['labels-types', 'data-model', 'code-services', 'ui-menus', 'security', 'workflow'],
};

function parseArgs(argv) {
    let keep = false;
    let configArg = null;
    let exeArg = null;
    let projectArg = null;
    const areas = [];

    for (let i = 0; i < argv.length; i++) {
        const arg = argv[i];
        if (arg === '--keep') {
            keep = true;
        } else if (arg === '--area' && i + 1 < argv.length) {
            for (const part of argv[++i].split(',').map(s => s.trim().toLowerCase()).filter(Boolean)) {
                if (!VALID_AREAS.has(part)) {
                    console.error(`Unknown --area '${part}'. Allowed areas: ${[...VALID_AREAS].join(', ')}`);
                    process.exit(2);
                }
                areas.push(part);
            }
        } else if (arg.startsWith('--area=')) {
            for (const part of arg.slice('--area='.length).split(',').map(s => s.trim().toLowerCase()).filter(Boolean)) {
                if (!VALID_AREAS.has(part)) {
                    console.error(`Unknown --area '${part}'. Allowed areas: ${[...VALID_AREAS].join(', ')}`);
                    process.exit(2);
                }
                areas.push(part);
            }
        } else if (arg === '--config' && i + 1 < argv.length) {
            configArg = argv[++i];
        } else if (arg === '--exe' && i + 1 < argv.length) {
            exeArg = argv[++i];
        } else if (arg === '--project' && i + 1 < argv.length) {
            projectArg = argv[++i];
        }
    }

    return { keep, areas, configArg, exeArg, projectArg };
}

function expandAreasWithPrerequisites(requestedAreas) {
    if (!requestedAreas || requestedAreas.length === 0) {
        return new Set(VALID_AREAS);
    }
    const expanded = new Set();
    const visit = area => {
        if (expanded.has(area)) return;
        for (const dep of AREA_PREREQUISITES[area] || []) visit(dep);
        expanded.add(area);
    };
    for (const a of requestedAreas) visit(a);
    return expanded;
}

// Builds a valid SSRS 2016 PrecisionDesign RDL XML matching the 5 AX_* report parameters so both
// AxReportValidator (which requires xmlns:rd) and reportsc.exe (which requires matching ReportParametersLayout) pass.
function buildPrecisionRdlXml(titleText = 'XvsKs Precision Report') {
    const sysParams = [
        { name: 'AX_PartitionKey', nullable: true },
        { name: 'AX_CompanyName', nullable: false },
        { name: 'AX_UserContext', nullable: true },
        { name: 'AX_RenderingCulture', nullable: true },
        { name: 'AX_ReportContext', nullable: true, usedInQuery: true },
    ];
    const paramsXml = sysParams.map(p => [
        `    <ReportParameter Name="${p.name}">`,
        '      <DataType>String</DataType>',
        ...(p.nullable ? ['      <Nullable>true</Nullable>', '      <AllowBlank>true</AllowBlank>'] : []),
        `      <Prompt>${p.name}</Prompt>`,
        '      <Hidden>true</Hidden>',
        ...(p.usedInQuery ? ['      <UsedInQuery>True</UsedInQuery>'] : []),
        '    </ReportParameter>',
    ].join('\n')).join('\n');

    const cellsXml = sysParams.map((p, idx) => [
        '        <CellDefinition>',
        `          <ColumnIndex>${idx}</ColumnIndex>`,
        '          <RowIndex>0</RowIndex>',
        `          <ParameterName>${p.name}</ParameterName>`,
        '        </CellDefinition>',
    ].join('\n')).join('\n');

    return [
        '<?xml version="1.0" encoding="utf-8"?>',
        '<Report xmlns="http://schemas.microsoft.com/sqlserver/reporting/2016/01/reportdefinition" xmlns:rd="http://schemas.microsoft.com/SQLServer/reporting/reportdesigner">',
        '  <AutoRefresh>0</AutoRefresh>',
        '  <ReportSections>',
        '    <ReportSection>',
        '      <Body>',
        '        <ReportItems>',
        '          <Textbox Name="HeaderTitleBox">',
        '            <CanGrow>true</CanGrow>',
        '            <KeepTogether>true</KeepTogether>',
        '            <Paragraphs>',
        '              <Paragraph>',
        '                <TextRuns>',
        '                  <TextRun>',
        `                    <Value>${titleText}</Value>`,
        '                    <Style />',
        '                  </TextRun>',
        '                </TextRuns>',
        '                <Style />',
        '              </Paragraph>',
        '            </Paragraphs>',
        '            <Top>0.2in</Top>',
        '            <Left>0.2in</Left>',
        '            <Height>0.35in</Height>',
        '            <Width>4.5in</Width>',
        '            <Style />',
        '          </Textbox>',
        '        </ReportItems>',
        '        <Height>2in</Height>',
        '        <Style />',
        '      </Body>',
        '      <Width>7.5in</Width>',
        '      <Page>',
        '        <PageHeight>11in</PageHeight>',
        '        <PageWidth>8.5in</PageWidth>',
        '        <LeftMargin>0.5in</LeftMargin>',
        '        <RightMargin>0.5in</RightMargin>',
        '        <TopMargin>0.5in</TopMargin>',
        '        <BottomMargin>0.5in</BottomMargin>',
        '        <Style />',
        '      </Page>',
        '    </ReportSection>',
        '  </ReportSections>',
        '  <ReportParameters>',
        paramsXml,
        '  </ReportParameters>',
        '  <ReportParametersLayout>',
        '    <GridLayoutDefinition>',
        `      <NumberOfColumns>${sysParams.length}</NumberOfColumns>`,
        '      <NumberOfRows>1</NumberOfRows>',
        '      <CellDefinitions>',
        cellsXml,
        '      </CellDefinitions>',
        '    </GridLayoutDefinition>',
        '  </ReportParametersLayout>',
        '  <rd:ReportUnitType>Inch</rd:ReportUnitType>',
        '  <rd:ReportID>6c90b109-4e1a-4b4e-9582-9a11c0de7801</rd:ReportID>',
        '</Report>',
    ].join('\n');
}

// Constructs the full dependency-ordered Kitchen-Sink element catalog covering all 78 authorable objectTypes.
function buildElementSpecs(dynamicContext) {
    const custGroupActionPane = dynamicContext.custGroupActionPane || 'ActionPane';
    const stdSkillBase = dynamicContext.standardSkillName;
    const skillExtName = stdSkillBase ? `${stdSkillBase}.XvsKs` : 'XvsKsSkill.XvsKs';
    const skillBaseForExt = stdSkillBase || 'XvsKsSkill';

    const rdpSysParams = ['AX_PartitionKey', 'AX_CompanyName', 'AX_UserContext', 'AX_RenderingCulture', 'AX_ReportContext', 'AX_RdpPreProcessedId'];
    const querySysParams = ['AX_PartitionKey', 'AX_CompanyName', 'AX_UserContext', 'AX_RenderingCulture', 'AX_ReportContext'];

    return [
        // =========================================================================
        // 1. LABELS, LICENSE, CONFIGURATION KEYS, ENUM, ALL 10 EDT SUBTYPES
        // =========================================================================
        {
            area: 'labels-types',
            label: 'AxLabelFile primary (XvsKsLabels)',
            objectType: 'AxLabelFile',
            objectName: 'XvsKsLabels',
            storedObjectName: 'XvsKsLabels_en-US',
            body: { properties: { Languages: 'en-US' } },
        },
        {
            area: 'labels-types',
            label: 'AxLabelFile <Base>_Extension (XvsKsLabels_Extension)',
            objectType: 'AxLabelFile',
            objectName: 'XvsKsLabels_Extension',
            storedObjectName: 'XvsKsLabels_Extension_en-US',
            allowSameModelBridgeFallback: true,
            body: { properties: { Languages: 'en-US' } },
        },
        {
            area: 'labels-types',
            label: 'AxLicenseCode',
            objectType: 'AxLicenseCode',
            objectName: 'XvsKsLicense',
            body: {
                typedMetadata: {
                    Label: '@XvsKsLabels:Title',
                    Group: 'Partner',
                    Package: 'BusinessEssential',
                    PublicKey: 896099,
                },
            },
        },
        {
            area: 'labels-types',
            label: 'AxConfigurationKey',
            objectType: 'AxConfigurationKey',
            objectName: 'XvsKsConfigKey',
            body: {
                typedMetadata: {
                    Label: '@XvsKsLabels:Title',
                    Description: '@XvsKsLabels:Help',
                    Enabled: 'Yes',
                    EnabledByDefault: 'Yes',
                    LicenseCode: 'XvsKsLicense',
                },
            },
        },
        {
            area: 'labels-types',
            label: 'AxConfigurationKeyGroup',
            objectType: 'AxConfigurationKeyGroup',
            objectName: 'XvsKsConfigKeyGroup',
            body: {
                typedMetadata: {
                    Label: '@XvsKsLabels:Title',
                    Enabled: 'Yes',
                    ConfigurationKeys: [{ Name: 'XvsKsConfigKey' }],
                },
            },
        },
        {
            area: 'labels-types',
            label: 'AxEnum (extensible with 6 values)',
            objectType: 'AxEnum',
            objectName: 'XvsKsStatus',
            body: {
                properties: {
                    Label: '@XvsKsLabels:Title',
                    Help: '@XvsKsLabels:Help',
                    IsExtensible: 'true',
                },
                enumValues: [
                    { name: 'Draft', value: 0, label: '@XvsKsLabels:StatusDraft' },
                    { name: 'Submitted', value: 1, label: '@XvsKsLabels:StatusSubmitted' },
                    { name: 'ChangeRequested', value: 2, label: '@XvsKsLabels:StatusChangeRequested' },
                    { name: 'Approved', value: 3, label: '@XvsKsLabels:StatusApproved' },
                    { name: 'Rejected', value: 4, label: '@XvsKsLabels:StatusRejected' },
                    { name: 'Cancelled', value: 5, label: '@XvsKsLabels:StatusCancelled' },
                ],
            },
        },
        // All 10 concrete AxEdt subtypes:
        {
            area: 'labels-types',
            label: 'AxEdt (1/10 String -> AxEdtString)',
            objectType: 'AxEdt',
            objectName: 'XvsKsEdtString',
            body: { properties: { EdtType: 'String', StringSize: '40', Label: '@XvsKsLabels:Title', HelpText: '@XvsKsLabels:Help' } },
        },
        {
            area: 'labels-types',
            label: 'AxEdt (2/10 Int -> AxEdtInt)',
            objectType: 'AxEdt',
            objectName: 'XvsKsEdtInt',
            body: { properties: { EdtType: 'Int', AllowNegative: 'No', Label: '@XvsKsLabels:Title', HelpText: '@XvsKsLabels:Help' } },
        },
        {
            area: 'labels-types',
            label: 'AxEdt (3/10 Int64 -> AxEdtInt64)',
            objectType: 'AxEdt',
            objectName: 'XvsKsEdtInt64',
            body: { properties: { EdtType: 'Int64', Extends: 'RefRecId', Label: '@XvsKsLabels:Title', HelpText: '@XvsKsLabels:Help' } },
        },
        {
            area: 'labels-types',
            label: 'AxEdt (4/10 Real -> AxEdtReal)',
            objectType: 'AxEdt',
            objectName: 'XvsKsEdtReal',
            body: { properties: { EdtType: 'Real', NoOfDecimals: '2', Label: '@XvsKsLabels:Title', HelpText: '@XvsKsLabels:Help' } },
        },
        {
            area: 'labels-types',
            label: 'AxEdt (5/10 Enum -> AxEdtEnum)',
            objectType: 'AxEdt',
            objectName: 'XvsKsEdtEnum',
            body: { properties: { EdtType: 'Enum', EnumType: 'XvsKsStatus', Label: '@XvsKsLabels:Title', HelpText: '@XvsKsLabels:Help' } },
        },
        {
            area: 'labels-types',
            label: 'AxEdt (6/10 Date -> AxEdtDate)',
            objectType: 'AxEdt',
            objectName: 'XvsKsEdtDate',
            body: { properties: { EdtType: 'Date', Extends: 'TransDate', Label: '@XvsKsLabels:Title', HelpText: '@XvsKsLabels:Help' } },
        },
        {
            area: 'labels-types',
            label: 'AxEdt (7/10 UtcDateTime -> AxEdtUtcDateTime)',
            objectType: 'AxEdt',
            objectName: 'XvsKsEdtUtcDateTime',
            body: { properties: { EdtType: 'UtcDateTime', Label: '@XvsKsLabels:Title', HelpText: '@XvsKsLabels:Help' } },
        },
        {
            area: 'labels-types',
            label: 'AxEdt (8/10 Time -> AxEdtTime)',
            objectType: 'AxEdt',
            objectName: 'XvsKsEdtTime',
            body: { properties: { EdtType: 'Time', Extends: 'TimeOfDay', Label: '@XvsKsLabels:Title', HelpText: '@XvsKsLabels:Help' } },
        },
        {
            area: 'labels-types',
            label: 'AxEdt (9/10 Guid -> AxEdtGuid)',
            objectType: 'AxEdt',
            objectName: 'XvsKsEdtGuid',
            body: { properties: { EdtType: 'Guid', Label: '@XvsKsLabels:Title', HelpText: '@XvsKsLabels:Help' } },
        },
        {
            area: 'labels-types',
            label: 'AxEdt (10/10 Container -> AxEdtContainer)',
            objectType: 'AxEdt',
            objectName: 'XvsKsEdtContainer',
            body: { properties: { EdtType: 'Container', Label: '@XvsKsLabels:Title', HelpText: '@XvsKsLabels:Help' } },
        },

        // =========================================================================
        // 2. TABLES, MAP, TABLE COLLECTION, VIEW, QUERIES, ENTITIES
        // =========================================================================
        {
            area: 'data-model',
            label: 'AxMap (all 10 AxMapBaseField subtypes)',
            objectType: 'AxMap',
            objectName: 'XvsKsMap',
            body: {
                declaration: 'public class XvsKsMap extends common\n{\n}',
                methods: [
                    'public boolean hasPositiveAmount()\n{\n    return this.MapAmount > 0;\n}',
                ],
                typedMetadata: {
                    Label: '@XvsKsLabels:Title',
                    DeveloperDocumentation: '@XvsKsLabels:Help',
                    Fields: [
                        { $type: 'AxMapFieldString', Name: 'MapKeyId', ExtendedDataType: 'XvsKsEdtString' },
                        { $type: 'AxMapFieldInt', Name: 'MapLineCount', ExtendedDataType: 'XvsKsEdtInt' },
                        { $type: 'AxMapFieldInt64', Name: 'MapParentRecId', ExtendedDataType: 'XvsKsEdtInt64' },
                        { $type: 'AxMapFieldReal', Name: 'MapAmount', ExtendedDataType: 'XvsKsEdtReal' },
                        { $type: 'AxMapFieldEnum', Name: 'MapStatus', EnumType: 'XvsKsStatus', ExtendedDataType: 'XvsKsEdtEnum' },
                        { $type: 'AxMapFieldDate', Name: 'MapTransDate', ExtendedDataType: 'XvsKsEdtDate' },
                        { $type: 'AxMapFieldUtcDateTime', Name: 'MapSubmittedDt', ExtendedDataType: 'XvsKsEdtUtcDateTime' },
                        { $type: 'AxMapFieldTime', Name: 'MapTime', ExtendedDataType: 'XvsKsEdtTime' },
                        { $type: 'AxMapFieldGuid', Name: 'MapGuid', ExtendedDataType: 'XvsKsEdtGuid' },
                        { $type: 'AxMapFieldContainer', Name: 'MapPayload', ExtendedDataType: 'XvsKsEdtContainer' },
                    ],
                },
            },
        },
        {
            area: 'data-model',
            label: 'AxTable header (XvsKsTable — all 10 AxTableField subtypes, unique+non-unique indexes, mappings, methods)',
            objectType: 'AxTable',
            objectName: 'XvsKsTable',
            body: {
                declaration: 'public class XvsKsTable extends common\n{\n}',
                methods: [
                    'public boolean validateWrite()\n{\n    boolean ret = super();\n    if (ret && this.Amount < 0)\n    {\n        ret = checkFailed("@XvsKsLabels:Help");\n    }\n    return ret;\n}',
                    'public static XvsKsTable find(XvsKsEdtString _keyId, boolean _forUpdate = false)\n{\n    XvsKsTable tbl;\n    if (_keyId)\n    {\n        tbl.selectForUpdate(_forUpdate);\n        select firstonly tbl\n            where tbl.KeyId == _keyId;\n    }\n    return tbl;\n}',
                    'public static str computedStatusSql()\n{\n    return SysComputedColumn::returnLiteral("XvsKs");\n}',
                    'public boolean canSubmitToWorkflow(str _workflowType = "")\n{\n    return this.Status == XvsKsStatus::Draft || this.Status == XvsKsStatus::ChangeRequested || this.Status == XvsKsStatus::Rejected;\n}',
                    'public static void setWorkflowStatus(RefRecId _recId, XvsKsStatus _status)\n{\n    XvsKsTable tbl;\n    ttsbegin;\n    update_recordset tbl\n        setting Status = _status\n        where tbl.RecId == _recId;\n    ttscommit;\n}',
                ],
                typedMetadata: {
                    Label: '@XvsKsLabels:Title',
                    SingularLabel: '@XvsKsLabels:Title',
                    DeveloperDocumentation: '@XvsKsLabels:Help',
                    TableGroup: 'Main',
                    CacheLookup: 'Found',
                    SaveDataPerCompany: 'Yes',
                    AllowRowVersionChangeTracking: 'Yes',
                    TitleField1: 'KeyId',
                    TitleField2: 'Description',
                    PrimaryIndex: 'KeyIdx',
                    ClusteredIndex: 'KeyIdx',
                    ReplacementKey: 'KeyIdx',
                    Fields: [
                        { $type: 'AxTableFieldString', Name: 'KeyId', ExtendedDataType: 'XvsKsEdtString', Mandatory: 'Yes', AllowEdit: 'No' },
                        { $type: 'AxTableFieldString', Name: 'Description', ExtendedDataType: 'Description' },
                        { $type: 'AxTableFieldString', Name: 'CustGroupId', ExtendedDataType: 'CustGroupId' },
                        { $type: 'AxTableFieldInt', Name: 'LineCount', ExtendedDataType: 'XvsKsEdtInt' },
                        { $type: 'AxTableFieldInt64', Name: 'ParentRecId', ExtendedDataType: 'XvsKsEdtInt64' },
                        { $type: 'AxTableFieldReal', Name: 'Amount', ExtendedDataType: 'XvsKsEdtReal' },
                        { $type: 'AxTableFieldEnum', Name: 'Status', EnumType: 'XvsKsStatus', ExtendedDataType: 'XvsKsEdtEnum' },
                        { $type: 'AxTableFieldDate', Name: 'TransDate', ExtendedDataType: 'XvsKsEdtDate' },
                        { $type: 'AxTableFieldUtcDateTime', Name: 'SubmittedDateTime', ExtendedDataType: 'XvsKsEdtUtcDateTime' },
                        { $type: 'AxTableFieldTime', Name: 'PreferredTime', ExtendedDataType: 'XvsKsEdtTime' },
                        { $type: 'AxTableFieldGuid', Name: 'CorrelationId', ExtendedDataType: 'XvsKsEdtGuid' },
                        { $type: 'AxTableFieldContainer', Name: 'Payload', ExtendedDataType: 'XvsKsEdtContainer' },
                    ],
                    Indexes: [
                        {
                            Name: 'KeyIdx',
                            AllowDuplicates: 'No',
                            AlternateKey: 'Yes',
                            Fields: [{ Name: 'KeyId', DataField: 'KeyId' }],
                        },
                        {
                            Name: 'StatusDateIdx',
                            AllowDuplicates: 'Yes',
                            Fields: [
                                { Name: 'Status', DataField: 'Status' },
                                { Name: 'TransDate', DataField: 'TransDate' },
                            ],
                        },
                    ],
                    FieldGroups: [
                        { Name: 'AutoReport', Fields: [{ Name: 'KeyId', DataField: 'KeyId' }, { Name: 'Description', DataField: 'Description' }, { Name: 'Amount', DataField: 'Amount' }] },
                        { Name: 'AutoLookup', Fields: [{ Name: 'KeyId', DataField: 'KeyId' }, { Name: 'Description', DataField: 'Description' }] },
                        { Name: 'AutoIdentification', AutoPopulate: 'Yes', Fields: [] },
                        { Name: 'AutoSummary', Fields: [] },
                        { Name: 'AutoBrowse', Fields: [] },
                        {
                            Name: 'Overview',
                            Label: '@XvsKsLabels:GroupOverview',
                            Fields: [
                                { Name: 'KeyId', DataField: 'KeyId' },
                                { Name: 'Description', DataField: 'Description' },
                                { Name: 'CustGroupId', DataField: 'CustGroupId' },
                                { Name: 'Status', DataField: 'Status' },
                                { Name: 'Amount', DataField: 'Amount' },
                                { Name: 'TransDate', DataField: 'TransDate' },
                            ],
                        },
                    ],
                    Relations: [
                        {
                            $type: 'AxTableRelation',
                            Name: 'CustGroupRel',
                            RelatedTable: 'CustGroup',
                            Cardinality: 'ZeroMore',
                            RelatedTableCardinality: 'ZeroOne',
                            RelationshipType: 'Association',
                            Constraints: [
                                {
                                    $type: 'AxTableRelationConstraintField',
                                    Name: 'CustGroupId',
                                    Field: 'CustGroupId',
                                    RelatedField: 'CustGroup',
                                },
                            ],
                        },
                    ],
                    Mappings: [
                        {
                            Name: 'XvsKsMap',
                            MappingTable: 'XvsKsMap',
                            Connections: [
                                { MapField: 'MapKeyId', MapFieldTo: 'KeyId' },
                                { MapField: 'MapAmount', MapFieldTo: 'Amount' },
                                { MapField: 'MapStatus', MapFieldTo: 'Status' },
                            ],
                        },
                    ],
                },
            },
        },
        {
            area: 'data-model',
            label: 'AxTable child (XvsKsLine — all 5 AxTableRelationConstraint subtypes)',
            objectType: 'AxTable',
            objectName: 'XvsKsLine',
            body: {
                declaration: 'public class XvsKsLine extends common\n{\n}',
                typedMetadata: {
                    Label: '@XvsKsLabels:LineTitle',
                    DeveloperDocumentation: '@XvsKsLabels:Help',
                    TableGroup: 'WorksheetLine',
                    CacheLookup: 'Found',
                    SaveDataPerCompany: 'Yes',
                    PrimaryIndex: 'HeaderLineIdx',
                    ClusteredIndex: 'HeaderLineIdx',
                    ReplacementKey: 'HeaderLineIdx',
                    TitleField1: 'HeaderKeyId',
                    TitleField2: 'AccountNum',
                    Fields: [
                        { $type: 'AxTableFieldString', Name: 'HeaderKeyId', ExtendedDataType: 'XvsKsEdtString', Mandatory: 'Yes' },
                        { $type: 'AxTableFieldReal', Name: 'LineNum', ExtendedDataType: 'LineNum', Mandatory: 'Yes' },
                        { $type: 'AxTableFieldString', Name: 'AccountNum', ExtendedDataType: 'CustAccount' },
                        { $type: 'AxTableFieldEnum', Name: 'SalesType', EnumType: 'SalesType' },
                        { $type: 'AxTableFieldInt', Name: 'RefTableId', ExtendedDataType: 'RefTableId' },
                        { $type: 'AxTableFieldInt64', Name: 'RefRecId', ExtendedDataType: 'RefRecId' },
                        { $type: 'AxTableFieldReal', Name: 'LineAmount', ExtendedDataType: 'XvsKsEdtReal' },
                    ],
                    Indexes: [
                        {
                            Name: 'HeaderLineIdx',
                            AllowDuplicates: 'No',
                            AlternateKey: 'Yes',
                            Fields: [
                                { Name: 'HeaderKeyId', DataField: 'HeaderKeyId' },
                                { Name: 'LineNum', DataField: 'LineNum' },
                            ],
                        },
                    ],
                    FieldGroups: [
                        { Name: 'AutoReport', Fields: [{ Name: 'HeaderKeyId', DataField: 'HeaderKeyId' }, { Name: 'LineNum', DataField: 'LineNum' }] },
                        { Name: 'AutoLookup', Fields: [] },
                        { Name: 'AutoIdentification', AutoPopulate: 'Yes', Fields: [] },
                        { Name: 'AutoSummary', Fields: [] },
                        { Name: 'AutoBrowse', Fields: [] },
                    ],
                    Relations: [
                        {
                            $type: 'AxTableRelation',
                            Name: 'XvsKsTableRel',
                            RelatedTable: 'XvsKsTable',
                            Cardinality: 'ZeroMore',
                            RelatedTableCardinality: 'ExactlyOne',
                            RelationshipType: 'Composition',
                            Constraints: [
                                // 1/5: AxTableRelationConstraintField
                                {
                                    $type: 'AxTableRelationConstraintField',
                                    Name: 'HeaderKeyId',
                                    Field: 'HeaderKeyId',
                                    RelatedField: 'KeyId',
                                },
                            ],
                        },
                        {
                            $type: 'AxTableRelation',
                            Name: 'SalesTableConstraintRel',
                            RelatedTable: 'SalesTable',
                            Validate: 'No',
                            Constraints: [
                                {
                                    $type: 'AxTableRelationConstraintField',
                                    Name: 'AccountNum',
                                    Field: 'AccountNum',
                                    RelatedField: 'CustAccount',
                                },
                                // 2/5: AxTableRelationConstraintFixed
                                {
                                    $type: 'AxTableRelationConstraintFixed',
                                    Name: 'SalesTypeFixed',
                                    Field: 'SalesType',
                                    ValueStr: 'SalesType::Sales',
                                },
                                // 3/5: AxTableRelationConstraintRelatedFixed
                                {
                                    $type: 'AxTableRelationConstraintRelatedFixed',
                                    Name: 'SalesTypeRelatedFixed',
                                    RelatedField: 'SalesType',
                                    ValueStr: 'SalesType::Sales',
                                },
                                // 4/5: AxTableRelationConstraintTable
                                {
                                    $type: 'AxTableRelationConstraintTable',
                                    Name: 'RefTableIdTable',
                                    Field: 'RefTableId',
                                    Value: 'SalesTable',
                                },
                            ],
                        },
                        {
                            $type: 'AxTableRelation',
                            Name: 'DocuRefConstraintRel',
                            RelatedTable: 'DocuRef',
                            Validate: 'No',
                            Constraints: [
                                {
                                    $type: 'AxTableRelationConstraintField',
                                    Name: 'RefRecId',
                                    Field: 'RefRecId',
                                    RelatedField: 'RefRecId',
                                },
                                // 5/5: AxTableRelationConstraintRelatedTable
                                {
                                    $type: 'AxTableRelationConstraintRelatedTable',
                                    Name: 'DocuRefTableId',
                                    RelatedField: 'RefTableId',
                                    Value: 'SalesTable',
                                },
                            ],
                        },
                    ],
                },
            },
        },
        {
            area: 'data-model',
            label: 'AxTableCollection',
            objectType: 'AxTableCollection',
            objectName: 'XvsKsTableCollection',
            body: {
                typedMetadata: {
                    Tables: [
                        { Name: 'XvsKsTable' },
                        { Name: 'XvsKsLine' },
                    ],
                },
            },
        },
        {
            area: 'data-model',
            label: 'AxView (ViewMetadata + AxViewFieldBound + AxViewFieldComputedString + Ranges + FieldGroups)',
            objectType: 'AxView',
            objectName: 'XvsKsView',
            body: {
                declaration: 'public class XvsKsView extends common\n{\n}',
                methods: [
                    'public static str computedKeyLabelSql()\n{\n    return SysComputedColumn::returnField(viewStr(XvsKsView), identifierStr(XvsKsTable), fieldStr(XvsKsTable, KeyId));\n}',
                ],
                typedMetadata: {
                    Label: '@XvsKsLabels:Title',
                    DeveloperDocumentation: '@XvsKsLabels:Help',
                    TitleField1: 'KeyId',
                    TitleField2: 'ComputedKeyLabel',
                    ViewMetadata: {
                        Name: 'Metadata',
                        DataSources: [
                            {
                                $type: 'AxQuerySimpleRootDataSource',
                                Name: 'XvsKsTable',
                                Table: 'XvsKsTable',
                                DynamicFields: 'Yes',
                                Ranges: [
                                    { Name: 'KeyIdRange', Field: 'KeyId' },
                                ],
                            },
                        ],
                    },
                    Fields: [
                        {
                            $type: 'AxViewFieldBound',
                            Name: 'KeyId',
                            DataSource: 'XvsKsTable',
                            DataField: 'KeyId',
                        },
                        {
                            $type: 'AxViewFieldBound',
                            Name: 'Amount',
                            DataSource: 'XvsKsTable',
                            DataField: 'Amount',
                        },
                        {
                            $type: 'AxViewFieldComputedString',
                            Name: 'ComputedKeyLabel',
                            ViewMethod: 'computedKeyLabelSql',
                            StringSize: 40,
                        },
                    ],
                    FieldGroups: [
                        { Name: 'AutoReport', Fields: [{ Name: 'KeyId', DataField: 'KeyId' }, { Name: 'ComputedKeyLabel', DataField: 'ComputedKeyLabel' }] },
                        { Name: 'AutoLookup', Fields: [] },
                        { Name: 'AutoIdentification', AutoPopulate: 'Yes', Fields: [] },
                        { Name: 'AutoSummary', Fields: [] },
                        { Name: 'AutoBrowse', Fields: [] },
                        { Name: 'Overview', Label: '@XvsKsLabels:GroupOverview', Fields: [{ Name: 'KeyId', DataField: 'KeyId' }, { Name: 'Amount', DataField: 'Amount' }] },
                    ],
                },
            },
        },
        {
            area: 'data-model',
            label: 'AxQuery (1/2 AxQuerySimple — nested child DS, ranges, explicit fields)',
            objectType: 'AxQuery',
            objectName: 'XvsKsQuery',
            body: {
                dataSources: [
                    {
                        name: 'XvsKsTable',
                        table: 'XvsKsTable',
                        dynamicFields: false,
                        fields: ['KeyId', 'Description', 'CustGroupId', 'Amount', 'Status', 'TransDate'],
                        ranges: [{ name: 'KeyIdRange', field: 'KeyId', value: '' }],
                        childDataSources: [
                            {
                                name: 'XvsKsLine',
                                table: 'XvsKsLine',
                                joinMode: 'OuterJoin',
                                relations: true,
                                dynamicFields: false,
                                fields: ['HeaderKeyId', 'LineNum', 'LineAmount'],
                            },
                        ],
                    },
                ],
            },
        },
        {
            area: 'data-model',
            label: 'AxQuery (2/2 AxQueryComposite referencing XvsKsQuery)',
            objectType: 'AxQuery',
            objectName: 'XvsKsQueryComp',
            body: {
                properties: {
                    QueryType: 'Composite',
                    Query: 'XvsKsQuery',
                },
                typedMetadata: {
                    Query: 'XvsKsQuery',
                    Ranges: [
                        {
                            Name: 'CompositeKeyRange',
                            DataSource: 'XvsKsTable',
                            Field: 'KeyId',
                            Value: '',
                        },
                    ],
                },
            },
        },
        {
            area: 'data-model',
            label: 'AxTable staging header (XvsKsEntityStaging)',
            objectType: 'AxTable',
            objectName: 'XvsKsEntityStaging',
            body: {
                properties: {
                    Label: '@XvsKsLabels:Title',
                    TableGroup: 'Staging',
                    TableType: 'Regular',
                    SaveDataPerCompany: 'No',
                    PrimaryIndex: 'StagingIdx',
                    ClusteredIndex: 'StagingIdx',
                    ReplacementKey: 'StagingIdx',
                    TitleField1: 'KeyId',
                    DeveloperDocumentation: '@DMF:StagingDeveloperDocumentation',
                },
                fields: [
                    { name: 'DefinitionGroup', fieldType: 'String', extendedDataType: 'DMFDefinitionGroupName' },
                    { name: 'ExecutionId', fieldType: 'String', extendedDataType: 'DMFExecutionId' },
                    { name: 'IsSelected', fieldType: 'Enum', extendedDataType: 'DMFIsSelected' },
                    { name: 'TransferStatus', fieldType: 'Enum', enumType: 'DMFTransferStatus' },
                    { name: 'RowId', fieldType: 'Int' },
                    { name: 'ParentRowId', fieldType: 'Int' },
                    { name: 'KeyId', fieldType: 'String', extendedDataType: 'XvsKsEdtString' },
                    { name: 'Description', fieldType: 'String', extendedDataType: 'Description' },
                    { name: 'CustGroupId', fieldType: 'String', extendedDataType: 'CustGroupId' },
                    { name: 'Amount', fieldType: 'Real', extendedDataType: 'XvsKsEdtReal' },
                    { name: 'Status', fieldType: 'Enum', enumType: 'XvsKsStatus', extendedDataType: 'XvsKsEdtEnum' },
                    { name: 'TransDate', fieldType: 'Date', extendedDataType: 'XvsKsEdtDate' },
                    { name: 'VirtualNote', fieldType: 'String' },
                    { name: 'VirtualRank', fieldType: 'Int' },
                    { name: 'VirtualStatus', fieldType: 'Enum', enumType: 'XvsKsStatus' },
                    { name: 'VirtualTimestamp', fieldType: 'DateTime' },
                ],
                indexes: [
                    {
                        name: 'StagingIdx',
                        allowDuplicates: false,
                        alternateKey: true,
                        fields: ['DefinitionGroup', 'ExecutionId', 'KeyId'],
                    },
                ],
            },
        },
        {
            area: 'data-model',
            label: 'AxDataEntityView header (XvsKsEntity — mapped + 4 unmapped String/Int/Enum/UtcDateTime fields)',
            objectType: 'AxDataEntityView',
            objectName: 'XvsKsEntity',
            body: {
                typedMetadata: {
                    Label: '@XvsKsLabels:Title',
                    DeveloperDocumentation: '@XvsKsLabels:Help',
                    PublicEntityName: 'XvsKsRecord',
                    PublicCollectionName: 'XvsKsRecords',
                    IsPublic: 'Yes',
                    DataManagementEnabled: 'Yes',
                    DataManagementStagingTable: 'XvsKsEntityStaging',
                    EntityCategory: 'Document',
                    PrimaryCompanyContext: 'DataAreaId',
                    PrimaryKey: 'EntityKey',
                    ViewMetadata: {
                        Name: 'Metadata',
                        DataSources: [
                            {
                                $type: 'AxQuerySimpleRootDataSource',
                                Name: 'XvsKsTable',
                                Table: 'XvsKsTable',
                                DynamicFields: 'Yes',
                            },
                        ],
                    },
                    Fields: [
                        { $type: 'AxDataEntityViewMappedField', Name: 'KeyId', DataSource: 'XvsKsTable', DataField: 'KeyId' },
                        { $type: 'AxDataEntityViewMappedField', Name: 'Description', DataSource: 'XvsKsTable', DataField: 'Description' },
                        { $type: 'AxDataEntityViewMappedField', Name: 'CustGroupId', DataSource: 'XvsKsTable', DataField: 'CustGroupId' },
                        { $type: 'AxDataEntityViewMappedField', Name: 'Amount', DataSource: 'XvsKsTable', DataField: 'Amount' },
                        { $type: 'AxDataEntityViewMappedField', Name: 'Status', DataSource: 'XvsKsTable', DataField: 'Status' },
                        { $type: 'AxDataEntityViewMappedField', Name: 'TransDate', DataSource: 'XvsKsTable', DataField: 'TransDate' },
                        { $type: 'AxDataEntityViewUnmappedFieldString', Name: 'VirtualNote', IsComputedField: 'No', StringSize: 60 },
                        { $type: 'AxDataEntityViewUnmappedFieldInt', Name: 'VirtualRank', IsComputedField: 'No' },
                        { $type: 'AxDataEntityViewUnmappedFieldEnum', Name: 'VirtualStatus', IsComputedField: 'No', EnumType: 'XvsKsStatus' },
                        { $type: 'AxDataEntityViewUnmappedFieldUtcDateTime', Name: 'VirtualTimestamp', IsComputedField: 'No' },
                    ],
                    Keys: [
                        {
                            Name: 'EntityKey',
                            Fields: [{ Name: 'KeyId', DataField: 'KeyId' }],
                        },
                    ],
                },
            },
        },
        {
            area: 'data-model',
            label: 'AxTable staging line (XvsKsLineEntityStaging)',
            objectType: 'AxTable',
            objectName: 'XvsKsLineEntityStaging',
            body: {
                properties: {
                    Label: '@XvsKsLabels:LineTitle',
                    TableGroup: 'Staging',
                    TableType: 'Regular',
                    SaveDataPerCompany: 'No',
                    PrimaryIndex: 'StagingIdx',
                    ClusteredIndex: 'StagingIdx',
                    ReplacementKey: 'StagingIdx',
                    TitleField1: 'HeaderKeyId',
                    DeveloperDocumentation: '@DMF:StagingDeveloperDocumentation',
                },
                fields: [
                    { name: 'DefinitionGroup', fieldType: 'String', extendedDataType: 'DMFDefinitionGroupName' },
                    { name: 'ExecutionId', fieldType: 'String', extendedDataType: 'DMFExecutionId' },
                    { name: 'IsSelected', fieldType: 'Enum', extendedDataType: 'DMFIsSelected' },
                    { name: 'TransferStatus', fieldType: 'Enum', enumType: 'DMFTransferStatus' },
                    { name: 'RowId', fieldType: 'Int' },
                    { name: 'ParentRowId', fieldType: 'Int' },
                    { name: 'HeaderKeyId', fieldType: 'String', extendedDataType: 'XvsKsEdtString' },
                    { name: 'LineNum', fieldType: 'Real', extendedDataType: 'LineNum' },
                    { name: 'LineAmount', fieldType: 'Real', extendedDataType: 'XvsKsEdtReal' },
                ],
                indexes: [
                    {
                        name: 'StagingIdx',
                        allowDuplicates: false,
                        alternateKey: true,
                        fields: ['DefinitionGroup', 'ExecutionId', 'HeaderKeyId', 'LineNum'],
                    },
                ],
                relations: [
                    {
                        name: 'XvsKsEntityStagingRel',
                        relatedTable: 'XvsKsEntityStaging',
                        constraints: [
                            { field: 'DefinitionGroup', relatedField: 'DefinitionGroup' },
                            { field: 'ExecutionId', relatedField: 'ExecutionId' },
                            { field: 'HeaderKeyId', relatedField: 'KeyId' },
                        ],
                    },
                ],
            },
        },
        {
            area: 'data-model',
            label: 'AxDataEntityView line (XvsKsLineEntity)',
            objectType: 'AxDataEntityView',
            objectName: 'XvsKsLineEntity',
            body: {
                typedMetadata: {
                    Label: '@XvsKsLabels:LineTitle',
                    DeveloperDocumentation: '@XvsKsLabels:Help',
                    PublicEntityName: 'XvsKsLineRecord',
                    PublicCollectionName: 'XvsKsLineRecords',
                    IsPublic: 'Yes',
                    DataManagementEnabled: 'Yes',
                    DataManagementStagingTable: 'XvsKsLineEntityStaging',
                    EntityCategory: 'Document',
                    PrimaryCompanyContext: 'DataAreaId',
                    PrimaryKey: 'EntityKey',
                    ViewMetadata: {
                        Name: 'Metadata',
                        DataSources: [
                            {
                                $type: 'AxQuerySimpleRootDataSource',
                                Name: 'XvsKsLine',
                                Table: 'XvsKsLine',
                                DynamicFields: 'Yes',
                            },
                        ],
                    },
                    Fields: [
                        { $type: 'AxDataEntityViewMappedField', Name: 'HeaderKeyId', DataSource: 'XvsKsLine', DataField: 'HeaderKeyId' },
                        { $type: 'AxDataEntityViewMappedField', Name: 'LineNum', DataSource: 'XvsKsLine', DataField: 'LineNum' },
                        { $type: 'AxDataEntityViewMappedField', Name: 'LineAmount', DataSource: 'XvsKsLine', DataField: 'LineAmount' },
                    ],
                    Keys: [
                        {
                            Name: 'EntityKey',
                            Fields: [
                                { Name: 'HeaderKeyId', DataField: 'HeaderKeyId' },
                                { Name: 'LineNum', DataField: 'LineNum' },
                            ],
                        },
                    ],
                    Relations: [
                        {
                            $type: 'AxDataEntityViewRelation',
                            Name: 'HeaderEntity',
                            RelatedDataEntity: 'XvsKsEntity',
                            Cardinality: 'ZeroMore',
                            RelatedDataEntityCardinality: 'ExactlyOne',
                            RelationshipType: 'Composition',
                            Validate: 'No',
                            Constraints: [
                                {
                                    $type: 'AxDataEntityViewRelationConstraintField',
                                    Name: 'HeaderKeyId',
                                    Field: 'HeaderKeyId',
                                    RelatedField: 'KeyId',
                                },
                            ],
                        },
                    ],
                },
            },
        },
        {
            area: 'data-model',
            label: 'AxCompositeDataEntityView (XvsKsCompEntity)',
            objectType: 'AxCompositeDataEntityView',
            objectName: 'XvsKsCompEntity',
            body: {
                typedMetadata: {
                    Label: '@XvsKsLabels:Title',
                    DataManagementEnabled: 'Yes',
                    EntityCategory: 'Document',
                    RootDataEntities: [
                        {
                            $type: 'AxDataEntityViewReferenceRoot',
                            Name: 'XvsKsHeader',
                            DataEntity: 'XvsKsEntity',
                            EmbeddedDataEntities: [
                                {
                                    $type: 'AxDataEntityViewReferenceEmbedded',
                                    Name: 'XvsKsLines',
                                    DataEntity: 'XvsKsLineEntity',
                                    Relation: 'HeaderEntity',
                                },
                            ],
                        },
                    ],
                },
            },
        },
        {
            area: 'data-model',
            label: 'AxTable TempDB for RDP report (XvsKsReportTmp)',
            objectType: 'AxTable',
            objectName: 'XvsKsReportTmp',
            body: {
                properties: {
                    Label: '@XvsKsLabels:ReportTitle',
                    TableType: 'TempDB',
                    TableGroup: 'Miscellaneous',
                },
                fields: [
                    { name: 'KeyId', fieldType: 'String', extendedDataType: 'XvsKsEdtString' },
                    { name: 'Description', fieldType: 'String', extendedDataType: 'Description' },
                    { name: 'Amount', fieldType: 'Real', extendedDataType: 'XvsKsEdtReal' },
                    { name: 'TransDate', fieldType: 'Date', extendedDataType: 'XvsKsEdtDate' },
                ],
            },
        },

        // =========================================================================
        // 3. CODE, MACROS, RESOURCES, REFERENCES, SKILLS, EVENTS, SERVICES
        // =========================================================================
        {
            area: 'code-services',
            label: 'AxMacroDictionary',
            objectType: 'AxMacroDictionary',
            objectName: 'XvsKsMacro',
            body: {
                typedMetadata: {
                    Source: "#define.XvsKsDefaultCode('XVSKS')\n#define.XvsKsMaxRows(250)\n",
                },
            },
        },
        {
            area: 'code-services',
            label: 'AxResource (Scripts)',
            objectType: 'AxResource',
            objectName: 'XvsKsResource',
            body: {
                typedMetadata: {
                    Label: '@XvsKsLabels:Title',
                    HelpText: '@XvsKsLabels:Help',
                    TypeOfResource: 'Scripts',
                    FileName: 'XvsKsResource.js',
                },
            },
        },
        {
            area: 'code-services',
            label: 'AxReference (.NET assembly reference)',
            objectType: 'AxReference',
            objectName: 'XvsKsSysXmlLinqRef',
            body: {
                typedMetadata: {
                    AssemblyName: 'System.Xml.Linq',
                    AssemblyDisplayName: 'System.Xml.Linq, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089',
                    PublicKeyToken: 'b77a5c561934e089',
                    Version: '4.0.0.0',
                    ServiceReference: 'No',
                },
            },
        },
        {
            area: 'code-services',
            label: 'AxSkill',
            objectType: 'AxSkill',
            objectName: 'XvsKsSkill',
            body: {
                typedMetadata: {
                    Instructions: 'Assist D365FO users in reviewing XvsKsTable records and workflow status.',
                },
            },
        },
        {
            area: 'code-services',
            label: 'AxEventSubscription',
            objectType: 'AxEventSubscription',
            objectName: 'XvsKsEventSub',
            body: {
                properties: { IsObsolete: 'No' },
            },
        },
        // AxClass variants:
        {
            area: 'code-services',
            label: 'AxClass Interface (XvsKsInterface)',
            objectType: 'AxClass',
            objectName: 'XvsKsInterface',
            body: {
                properties: { Template: 'Interface' },
                declaration: 'public interface XvsKsInterface\n{\n}',
                methods: [
                    'public str summaryText()\n{\n}',
                ],
            },
        },
        {
            area: 'code-services',
            label: 'AxClass regular implementing XvsKsInterface + #XvsKsMacro',
            objectType: 'AxClass',
            objectName: 'XvsKsHelper',
            body: {
                declaration: 'public class XvsKsHelper implements XvsKsInterface\n{\n    #XvsKsMacro\n}',
                methods: [
                    'public str summaryText()\n{\n    return #XvsKsDefaultCode;\n}',
                    'public static XvsKsHelper construct()\n{\n    return new XvsKsHelper();\n}',
                ],
            },
        },
        {
            area: 'code-services',
            label: 'AxClass RunnableClass',
            objectType: 'AxClass',
            objectName: 'XvsKsRunnable',
            body: {
                properties: { Template: 'RunnableClass' },
                declaration: 'public final class XvsKsRunnable\n{\n}',
                methods: [
                    'public static void main(Args _args)\n{\n    XvsKsHelper helper = XvsKsHelper::construct();\n    info(helper.summaryText());\n}',
                ],
            },
        },
        {
            area: 'code-services',
            label: 'AxClass TestClass ([SysTestMethod])',
            objectType: 'AxClass',
            objectName: 'XvsKsSysTest',
            body: {
                properties: { Template: 'TestClass' },
                declaration: 'public class XvsKsSysTest extends SysTestCase\n{\n}',
                methods: [
                    '[SysTestMethod]\npublic void testSummaryText()\n{\n    XvsKsHelper helper = XvsKsHelper::construct();\n    this.assertEquals("XVSKS", helper.summaryText());\n}',
                ],
            },
        },
        {
            area: 'code-services',
            label: 'AxClass CoC on standard CustGroup',
            objectType: 'AxClass',
            objectName: 'CustGroup_XvsKs_Extension',
            body: {
                declaration: '[ExtensionOf(tableStr(CustGroup))]\nfinal class CustGroup_XvsKs_Extension\n{\n}',
                methods: [
                    'public boolean validateWrite()\n{\n    boolean ret = next validateWrite();\n    return ret;\n}',
                ],
            },
        },
        {
            area: 'code-services',
            label: 'AxClass Service request contract',
            objectType: 'AxClass',
            objectName: 'XvsKsServiceRequest',
            body: {
                declaration: '[DataContractAttribute]\npublic class XvsKsServiceRequest\n{\n    XvsKsEdtString keyId;\n}',
                methods: [
                    "[DataMemberAttribute('KeyId')]\npublic XvsKsEdtString parmKeyId(XvsKsEdtString _keyId = keyId)\n{\n    keyId = _keyId;\n    return keyId;\n}",
                ],
            },
        },
        {
            area: 'code-services',
            label: 'AxClass Service response contract',
            objectType: 'AxClass',
            objectName: 'XvsKsServiceResponse',
            body: {
                declaration: '[DataContractAttribute]\npublic class XvsKsServiceResponse\n{\n    boolean success;\n    str message;\n}',
                methods: [
                    "[DataMemberAttribute('Success')]\npublic boolean parmSuccess(boolean _success = success)\n{\n    success = _success;\n    return success;\n}",
                    "[DataMemberAttribute('Message')]\npublic str parmMessage(str _message = message)\n{\n    message = _message;\n    return message;\n}",
                ],
            },
        },
        {
            area: 'code-services',
            label: 'AxClass Service operation ([SysEntryPointAttribute])',
            objectType: 'AxClass',
            objectName: 'XvsKsServiceClass',
            body: {
                declaration: 'public class XvsKsServiceClass\n{\n}',
                methods: [
                    '[SysEntryPointAttribute(true)]\npublic XvsKsServiceResponse process(XvsKsServiceRequest _request)\n{\n    XvsKsServiceResponse response = new XvsKsServiceResponse();\n    XvsKsTable rec = _request ? XvsKsTable::find(_request.parmKeyId()) : null;\n    response.parmSuccess(rec.RecId != 0 || _request != null);\n    response.parmMessage("@XvsKsLabels:Title");\n    return response;\n}',
                ],
            },
        },
        {
            area: 'code-services',
            label: 'AxService',
            objectType: 'AxService',
            objectName: 'XvsKsService',
            body: {
                typedMetadata: {
                    Class: 'XvsKsServiceClass',
                    ExternalName: 'XvsKsService',
                    Description: '@XvsKsLabels:SvcTitle',
                    ServiceOperations: [
                        { Name: 'process', Method: 'process' },
                    ],
                },
            },
        },
        {
            area: 'code-services',
            label: 'AxServiceGroup',
            objectType: 'AxServiceGroup',
            objectName: 'XvsKsServiceGroup',
            body: {
                typedMetadata: {
                    Description: '@XvsKsLabels:SvcTitle',
                    AutoDeploy: 'Yes',
                    Services: [
                        { Name: 'XvsKsService', Service: 'XvsKsService' },
                    ],
                },
            },
        },
        // Report contract, RDP, and controller classes:
        {
            area: 'code-services',
            label: 'AxClass RDP contract (XvsKsReportContract)',
            objectType: 'AxClass',
            objectName: 'XvsKsReportContract',
            body: {
                declaration: '[DataContractAttribute]\npublic class XvsKsReportContract\n{\n    FromDate fromDate;\n    ToDate toDate;\n}',
                methods: [
                    "[DataMemberAttribute('FromDate')]\npublic FromDate parmFromDate(FromDate _fromDate = fromDate)\n{\n    fromDate = _fromDate;\n    return fromDate;\n}",
                    "[DataMemberAttribute('ToDate')]\npublic ToDate parmToDate(ToDate _toDate = toDate)\n{\n    toDate = _toDate;\n    return toDate;\n}",
                ],
            },
        },
        {
            area: 'code-services',
            label: 'AxClass RDP data provider (XvsKsReportDP)',
            objectType: 'AxClass',
            objectName: 'XvsKsReportDP',
            body: {
                declaration: '[SRSReportParameterAttribute(classStr(XvsKsReportContract))]\npublic class XvsKsReportDP extends SRSReportDataProviderBase\n{\n    XvsKsReportTmp xvsKsReportTmp;\n}',
                methods: [
                    '[SRSReportDataSetAttribute(tableStr(XvsKsReportTmp))]\npublic XvsKsReportTmp getXvsKsReportTmp()\n{\n    select xvsKsReportTmp;\n    return xvsKsReportTmp;\n}',
                    'public void processReport()\n{\n    XvsKsReportContract contract = this.parmDataContract() as XvsKsReportContract;\n    XvsKsTable src;\n    insert_recordset xvsKsReportTmp (KeyId, Description, Amount, TransDate)\n        select KeyId, Description, Amount, TransDate from src\n            where (!contract.parmFromDate() || src.TransDate >= contract.parmFromDate())\n               && (!contract.parmToDate() || src.TransDate <= contract.parmToDate());\n}',
                ],
            },
        },
        {
            area: 'code-services',
            label: 'AxClass SSRS report controller (XvsKsReportController)',
            objectType: 'AxClass',
            objectName: 'XvsKsReportController',
            body: {
                declaration: 'public class XvsKsReportController extends SrsReportRunController\n{\n}',
                methods: [
                    'public static void main(Args _args)\n{\n    XvsKsReportController controller = new XvsKsReportController();\n    controller.parmReportName(ssrsReportStr(XvsKsReport, AutoReport));\n    controller.parmArgs(_args);\n    controller.startOperation();\n}',
                ],
            },
        },
        // Workflow document, event handler, task handler, automated task handler, and 4 provider classes:
        {
            area: 'code-services',
            label: 'AxClass WorkflowDocument (XvsKsWfDocument)',
            objectType: 'AxClass',
            objectName: 'XvsKsWfDocument',
            body: {
                declaration: 'public class XvsKsWfDocument extends WorkflowDocument\n{\n}',
                methods: [
                    'public QueryName getQueryName()\n{\n    return queryStr(XvsKsQuery);\n}',
                ],
            },
        },
        {
            area: 'code-services',
            label: 'AxClass Workflow template event handler',
            objectType: 'AxClass',
            objectName: 'XvsKsWfTypeEventHandler',
            body: {
                declaration: 'public class XvsKsWfTypeEventHandler implements WorkflowStartedEventHandler, WorkflowCanceledEventHandler, WorkflowCompletedEventHandler\n{\n}',
                methods: [
                    'public void started(WorkflowEventArgs _workflowEventArgs)\n{\n    XvsKsTable::setWorkflowStatus(_workflowEventArgs.parmWorkflowContext().parmRecId(), XvsKsStatus::Submitted);\n}',
                    'public void canceled(WorkflowEventArgs _workflowEventArgs)\n{\n    XvsKsTable::setWorkflowStatus(_workflowEventArgs.parmWorkflowContext().parmRecId(), XvsKsStatus::Cancelled);\n}',
                    'public void completed(WorkflowEventArgs _workflowEventArgs)\n{\n    XvsKsTable::setWorkflowStatus(_workflowEventArgs.parmWorkflowContext().parmRecId(), XvsKsStatus::Approved);\n}',
                ],
            },
        },
        {
            area: 'code-services',
            label: 'AxClass Workflow approval event handler',
            objectType: 'AxClass',
            objectName: 'XvsKsWfApprovalEventHandler',
            body: {
                declaration: 'public class XvsKsWfApprovalEventHandler implements WorkflowElementCompletedEventHandler, WorkflowElementReturnedEventHandler, WorkflowElemChangeRequestedEventHandler, WorkflowElementCanceledEventHandler, WorkflowElementStartedEventHandler\n{\n}',
                methods: [
                    'public void started(WorkflowElementEventArgs _workflowElementEventArgs)\n{\n}',
                    'public void canceled(WorkflowElementEventArgs _workflowElementEventArgs)\n{\n}',
                    'public void completed(WorkflowElementEventArgs _workflowElementEventArgs)\n{\n}',
                    'public void returned(WorkflowElementEventArgs _workflowElementEventArgs)\n{\n    XvsKsTable::setWorkflowStatus(_workflowElementEventArgs.parmWorkflowContext().parmRecId(), XvsKsStatus::Rejected);\n}',
                    'public void changeRequested(WorkflowElementEventArgs _workflowElementEventArgs)\n{\n    XvsKsTable::setWorkflowStatus(_workflowElementEventArgs.parmWorkflowContext().parmRecId(), XvsKsStatus::ChangeRequested);\n}',
                ],
            },
        },
        {
            area: 'code-services',
            label: 'AxClass Workflow task event handler',
            objectType: 'AxClass',
            objectName: 'XvsKsWfTaskEventHandler',
            body: {
                declaration: 'public class XvsKsWfTaskEventHandler implements WorkflowElementCompletedEventHandler, WorkflowElementCanceledEventHandler, WorkflowElementStartedEventHandler\n{\n}',
                methods: [
                    'public void started(WorkflowElementEventArgs _workflowElementEventArgs)\n{\n}',
                    'public void canceled(WorkflowElementEventArgs _workflowElementEventArgs)\n{\n}',
                    'public void completed(WorkflowElementEventArgs _workflowElementEventArgs)\n{\n}',
                ],
            },
        },
        {
            area: 'code-services',
            label: 'AxClass Workflow automated task execution handler',
            objectType: 'AxClass',
            objectName: 'XvsKsWfAutoTaskHandler',
            body: {
                declaration: 'public class XvsKsWfAutoTaskHandler implements WorkflowElementExecutionEventHandler\n{\n}',
                methods: [
                    'public void execute(WorkflowElementEventArgs _workflowElementEventArgs)\n{\n    XvsKsTable::setWorkflowStatus(_workflowElementEventArgs.parmWorkflowContext().parmRecId(), XvsKsStatus::Approved);\n}',
                ],
            },
        },
        {
            area: 'code-services',
            label: 'AxClass WorkflowDueDateProvider',
            objectType: 'AxClass',
            objectName: 'XvsKsWfDueDateProviderClass',
            body: {
                declaration: 'public class XvsKsWfDueDateProviderClass implements WorkflowDueDateProvider\n{\n}',
                methods: [
                    'public WorkflowCalendarTokenList getCalendarTokens()\n{\n    return WorkflowCalendarTokenList::construct();\n}',
                    'public WorkflowDateTime resolve(WorkflowContext _context, WorkflowCalendarToken _calendarToken, WorkflowTimeSpanMinutes _timeSpanMinutes, WorkflowUser _userId)\n{\n    return DateTimeUtil::addMinutes(DateTimeUtil::utcNow(), _timeSpanMinutes);\n}',
                    'public WorkflowDateTime resolveNonUser(WorkflowContext _context, WorkflowCalendarToken _calendarToken, WorkflowTimeSpanMinutes _timeSpanMinutes)\n{\n    return DateTimeUtil::addMinutes(DateTimeUtil::utcNow(), _timeSpanMinutes);\n}',
                ],
            },
        },
        {
            area: 'code-services',
            label: 'AxClass WorkflowHierarchyProvider',
            objectType: 'AxClass',
            objectName: 'XvsKsWfHierarchyProviderClass',
            body: {
                declaration: 'public class XvsKsWfHierarchyProviderClass implements WorkflowHierarchyProvider\n{\n}',
                methods: [
                    'public anytype convertToNodeDataType(extendedDataTypeName _dataType, anytype _value, WorkflowContext _workflowContext)\n{\n    return _value;\n}',
                    'public anytype convertUserIdToNodeDataType(userId _userId, WorkflowContext _workflowContext)\n{\n    return _userId;\n}',
                    'public ExpressionDataSource getDataSource()\n{\n    return ExpressionDataSource::newDataSourceDefinition("UserNode", "@XvsKsLabels:WfTitle");\n}',
                    'public WorkflowHierarchyProviderNode getNextNode(anytype _nodeId, WorkflowHierarchyLevel _level, WorkflowContext _workflowContext)\n{\n    return null;\n}',
                    'public extendedDataTypeName getNodeDataType()\n{\n    return extendedTypeStr(UserId);\n}',
                    'public Set getSupportedDataType()\n{\n    Set types = new Set(Types::String);\n    types.add(extendedTypeStr(UserId));\n    return types;\n}',
                ],
            },
        },
        {
            area: 'code-services',
            label: 'AxClass WorkflowParticipantProvider',
            objectType: 'AxClass',
            objectName: 'XvsKsWfParticipantProviderClass',
            body: {
                declaration: 'public class XvsKsWfParticipantProviderClass implements WorkflowParticipantProvider\n{\n}',
                methods: [
                    'public WorkflowParticipantTokenList getParticipantTokens()\n{\n    return WorkflowParticipantTokenList::construct();\n}',
                    'public WorkflowUserList resolve(WorkflowContext _context, WorkflowParticipantToken _participantTokenName)\n{\n    return WorkflowUserList::construct();\n}',
                ],
            },
        },
        {
            area: 'code-services',
            label: 'AxClass WorkflowQueueProvider',
            objectType: 'AxClass',
            objectName: 'XvsKsWfQueueProviderClass',
            body: {
                declaration: 'public class XvsKsWfQueueProviderClass implements WorkflowQueueProvider\n{\n}',
                methods: [
                    'public WorkflowQueueTokenList getQueueTokens(className _workflowDocumentClass)\n{\n    return WorkflowQueueTokenList::construct();\n}',
                    'public Name queueIdToQueueName(WorkflowQueueId _queueId)\n{\n    return "";\n}',
                    'public WorkflowQueueId queueNameToQueueId(Name _queueName)\n{\n    return 0;\n}',
                    'public Name resolve(WorkflowContext _context, WorkflowQueueToken _queueToken)\n{\n    return "";\n}',
                ],
            },
        },

        // =========================================================================
        // 4. UI, FORMS, MENU ITEMS, PARTS, CUES, TILE, MENU
        // =========================================================================
        {
            area: 'ui-menus',
            label: 'AxMenuItemAction (XvsKsActionMenuItem -> XvsKsRunnable)',
            objectType: 'AxMenuItemAction',
            objectName: 'XvsKsActionMenuItem',
            body: {
                properties: {
                    Label: '@XvsKsLabels:Title',
                    HelpText: '@XvsKsLabels:Help',
                    ObjectType: 'Class',
                    Object: 'XvsKsRunnable',
                },
            },
        },
        {
            area: 'ui-menus',
            label: 'AxForm (XvsKsForm — maximal controls, Root+Derived+Referenced DS, Parts, nested nodeMethods)',
            objectType: 'AxForm',
            objectName: 'XvsKsForm',
            body: {
                properties: {
                    Label: '@XvsKsLabels:Title',
                    Pattern: 'Custom',
                    TitleDataSource: 'XvsKsTable',
                },
                typedMetadata: {
                    DataSources: [
                        {
                            $type: 'AxFormDataSourceRoot',
                            Name: 'XvsKsTable',
                            Table: 'XvsKsTable',
                            InsertIfEmpty: 'No',
                            ReferencedDataSources: [
                                {
                                    $type: 'AxFormDataSourceReferenced',
                                    Name: 'CustGroupRef',
                                    Table: 'CustGroup',
                                    JoinSource: 'XvsKsTable',
                                    JoinRelation: 'CustGroupRel',
                                },
                            ],
                        },
                        {
                            $type: 'AxFormDataSourceRoot',
                            Name: 'XvsKsLine',
                            Table: 'XvsKsLine',
                            JoinSource: 'XvsKsTable',
                            LinkType: 'Delayed',
                            InsertIfEmpty: 'No',
                        },
                        {
                            $type: 'AxFormDataSourceRoot',
                            Name: 'DirPartyTable',
                            Table: 'DirPartyTable',
                            InsertIfEmpty: 'No',
                            AllowCreate: 'No',
                            AllowDelete: 'No',
                            AllowEdit: 'No',
                            DerivedDataSources: [
                                {
                                    $type: 'AxFormDataSourceDerived',
                                    Name: 'DirPartyTable_DirPerson',
                                    Table: 'DirPerson',
                                },
                            ],
                        },
                    ],
                },
                parts: [
                    { name: 'XvsCustGroupPart', menuItemName: 'CustGroup' },
                ],
                controls: [
                    {
                        name: 'XvsActionPane',
                        controlType: 'ActionPane',
                        controls: [
                            {
                                name: 'XvsActionPaneTab',
                                controlType: 'ActionPaneTab',
                                controls: [
                                    {
                                        name: 'XvsButtonGroup',
                                        controlType: 'ButtonGroup',
                                        controls: [
                                            {
                                                name: 'XvsMenuFuncBtn',
                                                controlType: 'MenuFunctionButton',
                                                properties: { MenuItemName: 'XvsKsActionMenuItem', MenuItemType: 'Action' },
                                            },
                                            {
                                                name: 'XvsCommandBtn',
                                                controlType: 'CommandButton',
                                                properties: { Command: 'Refresh' },
                                            },
                                            {
                                                name: 'XvsDropDialogBtn',
                                                controlType: 'DropDialogButton',
                                                properties: { MenuItemName: 'CustGroup' },
                                            },
                                            {
                                                name: 'XvsMenuBtn',
                                                controlType: 'MenuButton',
                                                properties: { Text: '@XvsKsLabels:MenuTitle' },
                                                controls: [
                                                    {
                                                        name: 'XvsNestedCmdBtn',
                                                        controlType: 'CommandButton',
                                                        properties: { Command: 'Save' },
                                                    },
                                                ],
                                            },
                                        ],
                                    },
                                ],
                            },
                        ],
                    },
                    {
                        name: 'XvsFilterGroup',
                        controlType: 'Group',
                        controls: [
                            {
                                name: 'XvsQuickFilter',
                                controlType: 'Custom',
                                extension: 'QuickFilterControl',
                                extensionProperties: {
                                    targetControlName: 'XvsMainGrid',
                                    defaultColumnName: 'Grid_KeyId',
                                },
                            },
                        ],
                    },
                    {
                        name: 'XvsOldContainer',
                        controlType: 'Group',
                        dataSource: 'XvsKsTable',
                        controls: [
                            { name: 'Moveable_Desc', controlType: 'String', dataSource: 'XvsKsTable', dataField: 'Description' },
                        ],
                    },
                    {
                        name: 'XvsMainTab',
                        controlType: 'Tab',
                        properties: { Style: 'FastTabs' },
                        controls: [
                            {
                                name: 'XvsGridTabPage',
                                controlType: 'TabPage',
                                properties: { Caption: '@XvsKsLabels:Title' },
                                controls: [
                                    {
                                        name: 'XvsMainGrid',
                                        controlType: 'Grid',
                                        dataSource: 'XvsKsTable',
                                        controls: [
                                            { name: 'Grid_KeyId', controlType: 'String', dataSource: 'XvsKsTable', dataField: 'KeyId' },
                                            { name: 'Grid_LineCount', controlType: 'Integer', dataSource: 'XvsKsTable', dataField: 'LineCount' },
                                            { name: 'Grid_ParentRecId', controlType: 'Int64', dataSource: 'XvsKsTable', dataField: 'ParentRecId' },
                                            { name: 'Grid_Amount', controlType: 'Real', dataSource: 'XvsKsTable', dataField: 'Amount' },
                                            { name: 'Grid_Status', controlType: 'ComboBox', dataSource: 'XvsKsTable', dataField: 'Status' },
                                            { name: 'Grid_CheckBox', controlType: 'CheckBox', properties: { Label: '@XvsKsLabels:Title' } },
                                            { name: 'Grid_TransDate', controlType: 'Date', dataSource: 'XvsKsTable', dataField: 'TransDate' },
                                            { name: 'Grid_SubmittedDt', controlType: 'DateTime', dataSource: 'XvsKsTable', dataField: 'SubmittedDateTime' },
                                            { name: 'Grid_PreferredTime', controlType: 'Time', dataSource: 'XvsKsTable', dataField: 'PreferredTime' },
                                            { name: 'Grid_CorrelationId', controlType: 'Guid', dataSource: 'XvsKsTable', dataField: 'CorrelationId' },
                                            { name: 'Grid_RefGroup', controlType: 'ReferenceGroup', properties: { Label: '@XvsKsLabels:Title' } },
                                        ],
                                    },
                                ],
                            },
                            {
                                name: 'XvsDetailsTabPage',
                                controlType: 'TabPage',
                                properties: { Caption: '@XvsKsLabels:GroupOverview' },
                                controls: [
                                    {
                                        name: 'XvsOverviewFieldGroup',
                                        controlType: 'Group',
                                        dataSource: 'XvsKsTable',
                                        dataGroup: 'Overview',
                                    },
                                ],
                            },
                        ],
                    },
                ],
                nodeMethods: [
                    { path: 'DataSources/XvsKsTable', methods: ['public void init()\n{\n    super();\n}'] },
                    { path: 'DataSources/XvsKsTable/Fields/Description', methods: ['public void modified()\n{\n    super();\n}'] },
                    { path: 'Controls/XvsCommandBtn', methods: ['public void clicked()\n{\n    super();\n}'] },
                ],
            },
        },
        {
            area: 'ui-menus',
            label: 'AxMenuItemDisplay (XvsKsDisplayMenuItem -> XvsKsForm)',
            objectType: 'AxMenuItemDisplay',
            objectName: 'XvsKsDisplayMenuItem',
            body: {
                properties: {
                    Label: '@XvsKsLabels:Title',
                    HelpText: '@XvsKsLabels:Help',
                    ObjectType: 'Form',
                    Object: 'XvsKsForm',
                },
            },
        },
        {
            area: 'ui-menus',
            label: 'AxMenuItemOutput (XvsKsOutputMenuItem -> XvsKsReportController)',
            objectType: 'AxMenuItemOutput',
            objectName: 'XvsKsOutputMenuItem',
            body: {
                properties: {
                    Label: '@XvsKsLabels:ReportTitle',
                    HelpText: '@XvsKsLabels:Help',
                    ObjectType: 'Class',
                    Object: 'XvsKsReportController',
                },
            },
        },
        // Workflow action menu items required by AxWorkflowApproval, AxWorkflowTask, and AxWorkflowTemplate:
        {
            area: 'ui-menus',
            label: 'AxMenuItemAction workflow Submit',
            objectType: 'AxMenuItemAction',
            objectName: 'XvsKsWfSubmit',
            body: { properties: { Label: '@SYS68352', ObjectType: 'Class', Object: 'WorkflowCancelManager' } },
        },
        {
            area: 'ui-menus',
            label: 'AxMenuItemAction workflow Resubmit',
            objectType: 'AxMenuItemAction',
            objectName: 'XvsKsWfResubmit',
            body: { properties: { Label: '@SYS109048', ObjectType: 'Class', Object: 'WorkflowWorkItemActionManager' } },
        },
        {
            area: 'ui-menus',
            label: 'AxMenuItemAction workflow Cancel',
            objectType: 'AxMenuItemAction',
            objectName: 'XvsKsWfCancel',
            body: { properties: { Label: '@SYS323585', ObjectType: 'Class', Object: 'WorkflowCancelManager' } },
        },
        {
            area: 'ui-menus',
            label: 'AxMenuItemAction workflow Approve',
            objectType: 'AxMenuItemAction',
            objectName: 'XvsKsWfApprove',
            body: { properties: { Label: '@SYS105443', ObjectType: 'Class', Object: 'WorkflowWorkItemActionManager' } },
        },
        {
            area: 'ui-menus',
            label: 'AxMenuItemAction workflow Reject',
            objectType: 'AxMenuItemAction',
            objectName: 'XvsKsWfReject',
            body: { properties: { Label: '@SYS105445', ObjectType: 'Class', Object: 'WorkflowWorkItemActionManager' } },
        },
        {
            area: 'ui-menus',
            label: 'AxMenuItemAction workflow RequestChange',
            objectType: 'AxMenuItemAction',
            objectName: 'XvsKsWfRequestChange',
            body: { properties: { Label: '@SYS105446', ObjectType: 'Class', Object: 'WorkflowWorkItemActionManager' } },
        },
        {
            area: 'ui-menus',
            label: 'AxMenuItemAction workflow Delegate',
            objectType: 'AxMenuItemAction',
            objectName: 'XvsKsWfDelegate',
            body: { properties: { Label: '@SYS109047', ObjectType: 'Class', Object: 'WorkflowWorkItemActionManager' } },
        },
        {
            area: 'ui-menus',
            label: 'AxMenuItemAction workflow TaskComplete',
            objectType: 'AxMenuItemAction',
            objectName: 'XvsKsWfTaskComplete',
            body: { properties: { Label: '@SYS105443', ObjectType: 'Class', Object: 'WorkflowWorkItemActionManager' } },
        },
        {
            area: 'ui-menus',
            label: 'AxFormPart',
            objectType: 'AxFormPart',
            objectName: 'XvsKsFormPart',
            body: {
                typedMetadata: {
                    Caption: '@XvsKsLabels:Title',
                    Form: 'XvsKsForm',
                },
            },
        },
        {
            area: 'ui-menus',
            label: 'AxInfoPart',
            objectType: 'AxInfoPart',
            objectName: 'XvsKsInfoPart',
            body: {
                typedMetadata: {
                    Caption: '@XvsKsLabels:Title',
                    Query: 'XvsKsQuery',
                    LayoutGroups: [
                        {
                            Name: 'OverviewGroup',
                            DataSource: 'XvsKsTable',
                            Caption: '@XvsKsLabels:GroupOverview',
                        },
                    ],
                    Actions: [
                        {
                            Name: 'OpenFormAction',
                            MenuItemName: 'XvsKsDisplayMenuItem',
                            MenuItemType: 'Display',
                        },
                    ],
                },
            },
        },
        {
            area: 'ui-menus',
            label: 'AxPartCue',
            objectType: 'AxPartCue',
            objectName: 'XvsKsPartCue',
            body: {
                typedMetadata: {
                    Label: '@XvsKsLabels:Title',
                    MenuItemName: 'XvsKsDisplayMenuItem',
                },
            },
        },
        {
            area: 'ui-menus',
            label: 'AxPartCueGroup',
            objectType: 'AxPartCueGroup',
            objectName: 'XvsKsPartCueGroup',
            body: {
                typedMetadata: {
                    Label: '@XvsKsLabels:Title',
                    Cues: [
                        { Name: 'XvsKsPartCue', Cue: 'XvsKsPartCue' },
                    ],
                },
            },
        },
        {
            area: 'ui-menus',
            label: 'AxTile',
            objectType: 'AxTile',
            objectName: 'XvsKsTile',
            body: {
                typedMetadata: {
                    Label: '@XvsKsLabels:Title',
                    HelpText: '@XvsKsLabels:Help',
                    MenuItemName: 'XvsKsDisplayMenuItem',
                    MenuItemType: 'Display',
                    Type: 'Count',
                    Size: 'Wide',
                },
            },
        },
        {
            area: 'ui-menus',
            label: 'AxMenu (all 5 AxMenuElement subtypes: MenuItem, SubMenu, Tile, MenuReference, Separator)',
            objectType: 'AxMenu',
            objectName: 'XvsKsMenu',
            body: {
                typedMetadata: {
                    Label: '@XvsKsLabels:MenuTitle',
                    Elements: [
                        // 1/5: AxMenuElementMenuItem
                        {
                            $type: 'AxMenuElementMenuItem',
                            Name: 'MainDisplayItem',
                            MenuItemName: 'XvsKsDisplayMenuItem',
                            MenuItemType: 'Display',
                        },
                        // 2/5: AxMenuElementSubMenu
                        {
                            $type: 'AxMenuElementSubMenu',
                            Name: 'OperationsSubMenu',
                            Label: '@XvsKsLabels:MenuTitle',
                            Elements: [
                                {
                                    $type: 'AxMenuElementMenuItem',
                                    Name: 'RunActionItem',
                                    MenuItemName: 'XvsKsActionMenuItem',
                                    MenuItemType: 'Action',
                                },
                                // 3/5: AxMenuElementSeparator
                                {
                                    $type: 'AxMenuElementSeparator',
                                    Name: 'SubMenuSeparator',
                                },
                                {
                                    $type: 'AxMenuElementMenuItem',
                                    Name: 'RunReportItem',
                                    MenuItemName: 'XvsKsOutputMenuItem',
                                    MenuItemType: 'Output',
                                },
                            ],
                        },
                        // 4/5: AxMenuElementTile
                        {
                            $type: 'AxMenuElementTile',
                            Name: 'MainCountTile',
                            Tile: 'XvsKsTile',
                        },
                        // 5/5: AxMenuElementMenuReference
                        {
                            $type: 'AxMenuElementMenuReference',
                            Name: 'AccountsReceivableRef',
                            MenuName: 'AccountsReceivable',
                        },
                    ],
                },
            },
        },

        // =========================================================================
        // 5. SECURITY (Privilege, Duty, Role, XDS Policy, DirectAccessPermission)
        // =========================================================================
        {
            area: 'security',
            label: 'AxSecurityPrivilege (entryPoints + dataEntityPermissions)',
            objectType: 'AxSecurityPrivilege',
            objectName: 'XvsKsPrivilege',
            body: {
                properties: { Label: '@XvsKsLabels:PrivLabel' },
                entryPoints: [
                    { name: 'XvsKsDisplayMenuItem', objectType: 'MenuItemDisplay', objectName: 'XvsKsDisplayMenuItem', grant: 'Read,Update,Create,Delete' },
                    { name: 'XvsKsActionMenuItem', objectType: 'MenuItemAction', objectName: 'XvsKsActionMenuItem', grant: 'Invoke' },
                    { name: 'XvsKsOutputMenuItem', objectType: 'MenuItemOutput', objectName: 'XvsKsOutputMenuItem', grant: 'Read' },
                    { name: 'XvsKsServiceProcess', objectType: 'ServiceOperation', objectName: 'XvsKsService.process', grant: 'Invoke' },
                ],
                dataEntityPermissions: [
                    { name: 'XvsKsEntity', grant: 'Read,Update,Create,Delete' },
                    { name: 'XvsKsLineEntity', grant: 'Read,Update,Create,Delete' },
                ],
            },
        },
        {
            area: 'security',
            label: 'AxSecurityDuty',
            objectType: 'AxSecurityDuty',
            objectName: 'XvsKsDuty',
            body: {
                properties: { Label: '@XvsKsLabels:DutyLabel' },
                privileges: ['XvsKsPrivilege'],
            },
        },
        {
            area: 'security',
            label: 'AxSecurityRole',
            objectType: 'AxSecurityRole',
            objectName: 'XvsKsRole',
            body: {
                properties: { Label: '@XvsKsLabels:RoleLabel' },
                duties: ['XvsKsDuty'],
                privileges: ['XvsKsPrivilege'],
            },
        },
        {
            area: 'security',
            label: 'AxSecurityPolicy (XDS with nested AxSecurityPolicyConstrainedTable + AxSecurityPolicyConstrainedExpression)',
            objectType: 'AxSecurityPolicy',
            objectName: 'XvsKsSecurityPolicy',
            body: {
                typedMetadata: {
                    Label: '@XvsKsLabels:Title',
                    PrimaryTable: 'XvsKsTable',
                    Query: 'XvsKsQuery',
                    ContextType: 'RoleName',
                    RoleName: 'XvsKsRole',
                    Operation: 'Select',
                    Enabled: 'Yes',
                    ConstrainedTable: 'Yes',
                    ConstrainedTables: [
                        {
                            $type: 'AxSecurityPolicyConstrainedTable',
                            Name: 'XvsKsLine',
                            TableRelation: 'XvsKsTableRel',
                            Constrained: 'Yes',
                            ConstrainedTables: [
                                {
                                    $type: 'AxSecurityPolicyConstrainedExpression',
                                    Name: 'XvsKsView',
                                    Value: '(XvsKsView.KeyId == XvsKsLine.HeaderKeyId)',
                                    Constrained: 'Yes',
                                },
                            ],
                        },
                    ],
                },
            },
        },
        {
            area: 'security',
            label: 'AxSecurityDirectAccessPermission',
            objectType: 'AxSecurityDirectAccessPermission',
            objectName: 'XvsKsDirectAccess',
            body: {
                typedMetadata: {
                    Entities: [
                        {
                            Name: 'XvsKsTable',
                            Grant: { Read: 'Allow' },
                        },
                    ],
                },
            },
        },

        // =========================================================================
        // 6. WORKFLOW (ALL 9 ROOT TYPES)
        // =========================================================================
        {
            area: 'workflow',
            label: 'AxWorkflowCategory',
            objectType: 'AxWorkflowCategory',
            objectName: 'XvsKsWfCategory',
            body: {
                properties: {
                    Label: '@XvsKsLabels:WfTitle',
                    HelpText: '@XvsKsLabels:Help',
                    Module: 'Cust',
                },
            },
        },
        {
            area: 'workflow',
            label: 'AxWorkflowApproval',
            objectType: 'AxWorkflowApproval',
            objectName: 'XvsKsWfApproval',
            body: {
                typedMetadata: {
                    Label: '@XvsKsLabels:WfTitle',
                    HelpText: '@XvsKsLabels:Help',
                    Document: 'XvsKsWfDocument',
                    DocumentMenuItem: 'XvsKsDisplayMenuItem',
                    DocumentPreviewFieldGroup: 'Overview',
                    ResubmitMenuItem: 'XvsKsWfResubmit',
                    DelegateMenuItem: 'XvsKsWfDelegate',
                    StartedEventHandler: 'XvsKsWfApprovalEventHandler',
                    CanceledEventHandler: 'XvsKsWfApprovalEventHandler',
                    Approve: {
                        Name: 'Approve',
                        Enabled: 'Yes',
                        Type: 'Complete',
                        ActionMenuItem: 'XvsKsWfApprove',
                        EventHandler: 'XvsKsWfApprovalEventHandler',
                    },
                    Reject: {
                        Name: 'Reject',
                        Enabled: 'Yes',
                        Type: 'Return',
                        ActionMenuItem: 'XvsKsWfReject',
                        EventHandler: 'XvsKsWfApprovalEventHandler',
                    },
                    RequestChange: {
                        Name: 'RequestChange',
                        Enabled: 'Yes',
                        Type: 'RequestChange',
                        ActionMenuItem: 'XvsKsWfRequestChange',
                        EventHandler: 'XvsKsWfApprovalEventHandler',
                    },
                    Deny: {
                        Name: 'Deny',
                        Enabled: 'No',
                        Type: 'Deny',
                    },
                },
            },
        },
        {
            area: 'workflow',
            label: 'AxWorkflowTask',
            objectType: 'AxWorkflowTask',
            objectName: 'XvsKsWfTask',
            body: {
                typedMetadata: {
                    Label: '@XvsKsLabels:WfTitle',
                    HelpText: '@XvsKsLabels:Help',
                    Document: 'XvsKsWfDocument',
                    DocumentMenuItem: 'XvsKsDisplayMenuItem',
                    DelegateMenuItem: 'XvsKsWfDelegate',
                    ResubmitMenuItem: 'XvsKsWfResubmit',
                    StartedEventHandler: 'XvsKsWfTaskEventHandler',
                    CanceledEventHandler: 'XvsKsWfTaskEventHandler',
                    WorkflowOutcomes: [
                        {
                            Name: 'Complete',
                            Enabled: 'Yes',
                            Type: 'Complete',
                            ActionMenuItem: 'XvsKsWfTaskComplete',
                            EventHandler: 'XvsKsWfTaskEventHandler',
                        },
                    ],
                },
            },
        },
        {
            area: 'workflow',
            label: 'AxWorkflowAutomatedTask',
            objectType: 'AxWorkflowAutomatedTask',
            objectName: 'XvsKsWfAutoTask',
            body: {
                typedMetadata: {
                    Label: '@XvsKsLabels:WfTitle',
                    HelpText: '@XvsKsLabels:Help',
                    Document: 'XvsKsWfDocument',
                    ExecutionEventHandler: 'XvsKsWfAutoTaskHandler',
                },
            },
        },
        {
            area: 'workflow',
            label: 'AxWorkflowTemplate',
            objectType: 'AxWorkflowTemplate',
            objectName: 'XvsKsWfTemplate',
            body: {
                typedMetadata: {
                    Label: '@XvsKsLabels:WfTitle',
                    HelpText: '@XvsKsLabels:Help',
                    Category: 'XvsKsWfCategory',
                    Document: 'XvsKsWfDocument',
                    DocumentMenuItem: 'XvsKsDisplayMenuItem',
                    StartedEventHandler: 'XvsKsWfTypeEventHandler',
                    CompletedEventHandler: 'XvsKsWfTypeEventHandler',
                    CanceledEventHandler: 'XvsKsWfTypeEventHandler',
                    SubmitToWorkflowMenuItem: 'XvsKsWfSubmit',
                    CancelMenuItem: 'XvsKsWfCancel',
                    SupportedElements: [
                        { Name: 'XvsKsWfApproval', ElementName: 'XvsKsWfApproval', Type: 'Approval' },
                        { Name: 'XvsKsWfTask', ElementName: 'XvsKsWfTask', Type: 'Task' },
                        { Name: 'XvsKsWfAutoTask', ElementName: 'XvsKsWfAutoTask', Type: 'AutomatedTask' },
                    ],
                },
            },
        },
        {
            area: 'workflow',
            label: 'AxWorkflowDueDateCalculationProvider',
            objectType: 'AxWorkflowDueDateCalculationProvider',
            objectName: 'XvsKsWfDueDateProv',
            body: {
                typedMetadata: {
                    Label: '@XvsKsLabels:WfTitle',
                    HelpText: '@XvsKsLabels:Help',
                    AssociationType: 'Global',
                    AvailableForAllWorkflowTemplates: 'Yes',
                    ProviderClass: 'XvsKsWfDueDateProviderClass',
                },
            },
        },
        {
            area: 'workflow',
            label: 'AxWorkflowHierarchyAssignmentProvider',
            objectType: 'AxWorkflowHierarchyAssignmentProvider',
            objectName: 'XvsKsWfHierarchyProv',
            body: {
                typedMetadata: {
                    Label: '@XvsKsLabels:WfTitle',
                    HelpText: '@XvsKsLabels:Help',
                    AssociationType: 'Global',
                    AvailableForAllWorkflowTemplates: 'Yes',
                    ProviderClass: 'XvsKsWfHierarchyProviderClass',
                },
            },
        },
        {
            area: 'workflow',
            label: 'AxWorkflowParticipantAssignmentProvider',
            objectType: 'AxWorkflowParticipantAssignmentProvider',
            objectName: 'XvsKsWfParticipantProv',
            body: {
                typedMetadata: {
                    Label: '@XvsKsLabels:WfTitle',
                    HelpText: '@XvsKsLabels:Help',
                    AssociationType: 'Global',
                    AvailableForAllWorkflowTemplates: 'Yes',
                    ProviderClass: 'XvsKsWfParticipantProviderClass',
                },
            },
        },
        {
            area: 'workflow',
            label: 'AxWorkflowQueueAssignmentProvider',
            objectType: 'AxWorkflowQueueAssignmentProvider',
            objectName: 'XvsKsWfQueueProv',
            body: {
                typedMetadata: {
                    Label: '@XvsKsLabels:WfTitle',
                    HelpText: '@XvsKsLabels:Help',
                    AssociationType: 'Global',
                    AvailableForAllWorkflowTemplates: 'Yes',
                    ProviderClass: 'XvsKsWfQueueProviderClass',
                },
            },
        },

        // =========================================================================
        // 7. ANALYTICS & BI (ALL 6 ROOT TYPES)
        // =========================================================================
        {
            area: 'analytics',
            label: 'AxAggregateDimension',
            objectType: 'AxAggregateDimension',
            objectName: 'XvsKsDimension',
            body: {
                typedMetadata: {
                    Label: '@XvsKsLabels:Title',
                    Table: 'XvsKsTable',
                    Attributes: [
                        {
                            Name: 'KeyIdAttr',
                            Usage: 'Key',
                            NameField: 'KeyId',
                            KeyFields: [
                                { Name: 'KeyId', DimensionField: 'KeyId' },
                            ],
                        },
                        {
                            Name: 'CustGroupAttr',
                            Usage: 'Regular',
                            NameField: 'CustGroupId',
                            KeyFields: [
                                { Name: 'CustGroupId', DimensionField: 'CustGroupId' },
                            ],
                        },
                    ],
                },
            },
        },
        {
            area: 'analytics',
            label: 'AxAggregateMeasurement',
            objectType: 'AxAggregateMeasurement',
            objectName: 'XvsKsMeasurement',
            body: {
                typedMetadata: {
                    Label: '@XvsKsLabels:Title',
                    Usage: 'StagedEntityStore',
                    MeasureGroups: [
                        {
                            Name: 'XvsKsMeasureGroup',
                            Table: 'XvsKsTable',
                            Measures: [
                                {
                                    Name: 'TotalAmount',
                                    Field: 'Amount',
                                    DefaultAggregate: 'Sum',
                                },
                                {
                                    Name: 'TotalLines',
                                    Field: 'LineCount',
                                    DefaultAggregate: 'Sum',
                                },
                            ],
                            Attributes: [
                                {
                                    Name: 'KeyIdAttr',
                                    Usage: 'Key',
                                    NameField: 'KeyId',
                                    KeyFields: [
                                        { Name: 'KeyId', DimensionField: 'KeyId' },
                                    ],
                                },
                            ],
                        },
                    ],
                },
            },
        },
        {
            area: 'analytics',
            label: 'AxAggregateDataEntity',
            objectType: 'AxAggregateDataEntity',
            objectName: 'XvsKsAggEntity',
            body: {
                declaration: 'public class XvsKsAggEntity extends common\n{\n}',
                typedMetadata: {
                    Label: '@XvsKsLabels:Title',
                    IsReadOnly: 'Yes',
                    IsPublic: 'No',
                    EntityCategory: 'Transaction',
                    PrimaryKey: 'EntityKey',
                    AggregateViewDataSource: {
                        Name: 'DataSource',
                        Measurement: 'XvsKsMeasurement',
                    },
                    Fields: [
                        {
                            $type: 'AxAggregateDataEntityMappedField',
                            Name: 'KeyId',
                            Attribute: 'KeyIdAttr',
                            MeasureGroup: 'XvsKsMeasureGroup',
                            ExtendedDataType: 'XvsKsEdtString',
                        },
                        {
                            $type: 'AxAggregateDataEntityMappedField',
                            Name: 'TotalAmount',
                            Measure: 'TotalAmount',
                            MeasureGroup: 'XvsKsMeasureGroup',
                            ExtendedDataType: 'XvsKsEdtReal',
                        },
                    ],
                    Keys: [
                        {
                            Name: 'EntityKey',
                            Fields: [
                                { Name: 'KeyId', DataField: 'KeyId' },
                            ],
                        },
                    ],
                },
            },
        },
        {
            area: 'analytics',
            label: 'AxKPI',
            objectType: 'AxKPI',
            objectName: 'XvsKsKPI',
            body: {
                typedMetadata: {
                    Label: '@XvsKsLabels:KpiTitle',
                    Measurement: 'XvsKsMeasurement',
                    ScoringPattern: 'MoreIsBetter',
                    Goal: {
                        GoalType: 'BasedOnValue',
                        Value: 1000,
                    },
                    Value: {
                        ValueType: 'BasedOnMeasure',
                        MeasureGroup: 'XvsKsMeasureGroup',
                        Measure: 'TotalAmount',
                    },
                },
            },
        },
        {
            area: 'analytics',
            label: 'AxAggregateCalculatedMeasureTemplate',
            objectType: 'AxAggregateCalculatedMeasureTemplate',
            objectName: 'XvsKsCalcMeasureTmpl',
            body: {
                typedMetadata: {
                    Label: '@XvsKsLabels:Title',
                    Expression: '[%Measure0%] + [%Measure1%]',
                },
            },
        },
        {
            area: 'analytics',
            label: 'AxAggregateCalculatedMeasureTemplateOtherPeriod',
            objectType: 'AxAggregateCalculatedMeasureTemplateOtherPeriod',
            objectName: 'XvsKsCalcOtherPeriodTmpl',
            body: {
                typedMetadata: {
                    Label: '@XvsKsLabels:Title',
                    Expression: '[%Measure0%]',
                    OtherExpression: '[%Measure1%]',
                },
            },
        },

        // =========================================================================
        // 8. SSRS REPORTS (ALL 9 ROOT TYPES)
        // =========================================================================
        {
            area: 'reports',
            label: 'AxReportLayoutTemplate',
            objectType: 'AxReportLayoutTemplate',
            objectName: 'XvsKsReportLayoutTmpl',
            body: {},
        },
        {
            area: 'reports',
            label: 'AxReportListStyleTemplate',
            objectType: 'AxReportListStyleTemplate',
            objectName: 'XvsKsListStyleTmpl',
            body: {},
        },
        {
            area: 'reports',
            label: 'AxReportMatrixStyleTemplate',
            objectType: 'AxReportMatrixStyleTemplate',
            objectName: 'XvsKsMatrixStyleTmpl',
            body: {},
        },
        {
            area: 'reports',
            label: 'AxReportPieDoughnutChartStyleTemplate',
            objectType: 'AxReportPieDoughnutChartStyleTemplate',
            objectName: 'XvsKsPieStyleTmpl',
            body: {
                typedMetadata: {
                    Palette: 'BrightPastel',
                },
            },
        },
        {
            area: 'reports',
            label: 'AxReportTableStyleTemplate',
            objectType: 'AxReportTableStyleTemplate',
            objectName: 'XvsKsTableStyleTmpl',
            body: {},
        },
        {
            area: 'reports',
            label: 'AxReportXYChartStyleTemplate',
            objectType: 'AxReportXYChartStyleTemplate',
            objectName: 'XvsKsXYStyleTmpl',
            body: {
                typedMetadata: {
                    Palette: 'Excel',
                },
            },
        },
        {
            area: 'reports',
            label: 'AxReportEmbeddedImage (valid 1x1 PNG base64)',
            objectType: 'AxReportEmbeddedImage',
            objectName: 'XvsKsEmbeddedImage',
            body: {
                typedMetadata: {
                    MimeType: 'image/png',
                    Base64Data: ONE_BY_ONE_PNG_BASE64,
                },
            },
        },
        {
            area: 'reports',
            label: 'AxReportExternalDataSource',
            objectType: 'AxReportExternalDataSource',
            objectName: 'XvsKsExtDataSource',
            body: {
                typedMetadata: {
                    Provider: 'SQL',
                    ConnectionString: 'Data Source=(local);Initial Catalog=AxDB;Integrated Security=SSPI',
                },
            },
        },
        {
            area: 'reports',
            label: 'AxReport (Query dataset + AutoDesign + PrecisionDesign)',
            objectType: 'AxReport',
            objectName: 'XvsKsReport',
            body: {
                typedMetadata: {
                    DataSets: [
                        {
                            Name: 'XvsKsQueryDS',
                            DataSourceType: 'Query',
                            Query: 'SELECT * FROM XvsKsQuery',
                            DefaultLayout: 'Table',
                            DynamicFilters: false,
                            Fields: [
                                { Name: 'KeyId', Alias: 'XvsKsTable.1.KeyId', DataType: 'System.String', FieldType: 'Data' },
                                { Name: 'Description', Alias: 'XvsKsTable.1.Description', DataType: 'System.String', FieldType: 'Data' },
                                { Name: 'Amount', Alias: 'XvsKsTable.1.Amount', DataType: 'System.Double', FieldType: 'Data' },
                            ],
                            Parameters: querySysParams.map(p => ({
                                Name: p,
                                Alias: p,
                                DataType: 'System.String',
                                Parameter: p,
                            })),
                        },
                    ],
                    DefaultParameterGroup: {
                        Name: 'Parameters',
                        ReportParameterBases: querySysParams.map(p => ({
                            $type: 'AxReportParameter',
                            Name: p,
                            DataType: 'System.String',
                            AllowBlank: p !== 'AX_CompanyName',
                            Nullable: p !== 'AX_CompanyName',
                            UserVisibility: 'Hidden',
                        })),
                    },
                    Designs: [
                        {
                            $type: 'AxReportAutoDesign',
                            Name: 'AutoReport',
                            Title: '=Labels!@XvsKsLabels:ReportTitle',
                            LayoutTemplate: 'ReportLayoutStyleTemplate',
                            PageSize: { Width: '8.5in', Height: '11in' },
                            InteractiveSize: { Width: '8.5in', Height: '11in' },
                            Margin: { Left: '0.5in', Right: '0.5in', Top: '0.5in', Bottom: '0.5in' },
                            DataRegions: [
                                {
                                    $type: 'AxReportTable',
                                    Name: 'XvsKsTableRegion',
                                    DataSet: 'XvsKsQueryDS',
                                    StyleTemplate: 'TableStyleTemplate',
                                    Data: {
                                        Name: 'Data',
                                        DetailData: [
                                            { $type: 'AxReportTableDetailData', Name: 'KeyId', Expression: '=Fields!KeyId.Value' },
                                            { $type: 'AxReportTableDetailData', Name: 'Description', Expression: '=Fields!Description.Value' },
                                            { $type: 'AxReportTableDetailData', Name: 'Amount', Expression: '=Fields!Amount.Value' },
                                        ],
                                    },
                                },
                            ],
                        },
                        {
                            $type: 'AxReportPrecisionDesign',
                            Name: 'PrecisionReport',
                            Text: buildPrecisionRdlXml('=Labels!@XvsKsLabels:ReportTitle'),
                        },
                    ],
                },
            },
        },
        // Also exercise an RDP-backed AxReport so XvsKsReportDP + XvsKsReportContract + XvsKsReportTmp compile end-to-end with reportsc:
        {
            area: 'reports',
            label: 'AxReport RDP companion (XvsKsRdpReport)',
            objectType: 'AxReport',
            objectName: 'XvsKsRdpReport',
            body: {
                typedMetadata: {
                    DataSets: [
                        {
                            Name: 'XvsKsReportTmp',
                            Query: 'SELECT * FROM XvsKsReportDP.XvsKsReportTmp',
                            DataSourceType: 'ReportDataProvider',
                            DefaultLayout: 'Table',
                            DynamicFilters: true,
                            Fields: [
                                { Name: 'KeyId', Alias: 'XvsKsReportTmp.1.KeyId', DataType: 'System.String', FieldType: 'Data' },
                                { Name: 'Amount', Alias: 'XvsKsReportTmp.1.Amount', DataType: 'System.Double', FieldType: 'Data' },
                            ],
                            Parameters: [...rdpSysParams, 'FromDate', 'ToDate'].map(p => ({
                                Name: p,
                                Alias: p,
                                DataType: p.endsWith('Date') ? 'System.DateTime' : 'System.String',
                                Parameter: p,
                            })),
                        },
                    ],
                    DefaultParameterGroup: {
                        Name: 'Parameters',
                        ReportParameterBases: [
                            ...rdpSysParams.map(p => ({
                                $type: 'AxReportParameter',
                                Name: p,
                                DataType: 'System.String',
                                AllowBlank: p !== 'AX_CompanyName',
                                Nullable: p !== 'AX_CompanyName',
                                UserVisibility: 'Hidden',
                            })),
                            { $type: 'AxReportParameter', Name: 'FromDate', DataType: 'System.DateTime', Nullable: true, UserVisibility: 'Visible' },
                            { $type: 'AxReportParameter', Name: 'ToDate', DataType: 'System.DateTime', Nullable: true, UserVisibility: 'Visible' },
                        ],
                    },
                    Designs: [
                        {
                            $type: 'AxReportAutoDesign',
                            Name: 'Report',
                            Title: '=Labels!@XvsKsLabels:ReportTitle',
                            LayoutTemplate: 'ReportLayoutStyleTemplate',
                            PageSize: { Width: '8.5in', Height: '11in' },
                            InteractiveSize: { Width: '8.5in', Height: '11in' },
                            Margin: { Left: '0.5in', Right: '0.5in', Top: '0.5in', Bottom: '0.5in' },
                            DataRegions: [
                                {
                                    $type: 'AxReportTable',
                                    Name: 'XvsKsReportTmpRegion',
                                    DataSet: 'XvsKsReportTmp',
                                    StyleTemplate: 'TableStyleTemplate',
                                    Data: {
                                        Name: 'Data',
                                        DetailData: [
                                            { $type: 'AxReportTableDetailData', Name: 'KeyId', Expression: '=Fields!KeyId.Value' },
                                            { $type: 'AxReportTableDetailData', Name: 'Amount', Expression: '=Fields!Amount.Value' },
                                        ],
                                    },
                                },
                            ],
                        },
                    ],
                },
            },
        },

        // =========================================================================
        // 9. ALL 18 EXTENSION TYPES (Targeting Standard D365FO Base Objects!)
        // =========================================================================
        {
            area: 'extensions',
            label: 'AxTableExtension (1/18 CustGroup.XvsKs)',
            objectType: 'AxTableExtension',
            objectName: 'CustGroup.XvsKs',
            body: {
                fields: [
                    { name: 'XvsKsNote', fieldType: 'String', extendedDataType: 'XvsKsEdtString', label: '@XvsKsLabels:Title' },
                    { name: 'XvsKsRefKeyId', fieldType: 'String', extendedDataType: 'XvsKsEdtString', label: '@XvsKsLabels:Title' },
                ],
                indexes: [
                    { name: 'XvsKsRefKeyIdx', allowDuplicates: true, fields: ['XvsKsRefKeyId'] },
                ],
                fieldGroups: [
                    { name: 'XvsKsGroup', label: '@XvsKsLabels:GroupOverview', fields: ['XvsKsNote', 'XvsKsRefKeyId'] },
                ],
                relations: [
                    {
                        name: 'XvsKsTableRel',
                        relatedTable: 'XvsKsTable',
                        constraints: [{ field: 'XvsKsRefKeyId', relatedField: 'KeyId' }],
                    },
                ],
            },
        },
        {
            area: 'extensions',
            label: 'AxFormExtension (2/18 CustGroup.XvsKs)',
            objectType: 'AxFormExtension',
            objectName: 'CustGroup.XvsKs',
            body: {
                controls: [
                    {
                        name: 'XvsKsExtOldBtns',
                        controlType: 'ButtonGroup',
                        parent: custGroupActionPane,
                        position: 'end',
                        controls: [
                            { name: 'XvsKsExtBtn1', controlType: 'CommandButton', properties: { Command: 'Refresh' } },
                            { name: 'XvsKsExtBtn2', controlType: 'MenuFunctionButton', properties: { MenuItemName: 'XvsKsActionMenuItem', MenuItemType: 'Action' } },
                        ],
                    },
                ],
            },
        },
        {
            area: 'extensions',
            label: 'AxEnumExtension (3/18 SalesType.XvsKs — verified IsExtensible=True)',
            objectType: 'AxEnumExtension',
            objectName: 'SalesType.XvsKs',
            body: {
                enumValues: [
                    { name: 'XvsKsSpecialOrder', value: 0, label: '@XvsKsLabels:Title' },
                ],
            },
        },
        {
            area: 'extensions',
            label: 'AxEdtExtension (4/18 Name.XvsKs — verified root AxEdtString without Extends)',
            objectType: 'AxEdtExtension',
            objectName: 'Name.XvsKs',
            body: {
                properties: {
                    HelpText: '@XvsKsLabels:Help',
                },
            },
        },
        {
            area: 'extensions',
            label: 'AxViewExtension (5/18 CustTableCube.XvsKs)',
            objectType: 'AxViewExtension',
            objectName: 'CustTableCube.XvsKs',
            body: {
                properties: {
                    Label: '@XvsKsLabels:Title',
                },
            },
        },
        {
            area: 'extensions',
            label: 'AxQuerySimpleExtension (6/18 CustTable.XvsKs)',
            objectType: 'AxQuerySimpleExtension',
            objectName: 'CustTable.XvsKs',
            body: {
                typedMetadata: {
                    Ranges: [
                        {
                            Name: 'XvsKsAccountRange',
                            Parent: 'CustTable',
                            QueryDataSourceRange: {
                                Name: 'XvsKsAccountRange',
                                Field: 'AccountNum',
                            },
                        },
                    ],
                },
            },
        },
        {
            area: 'extensions',
            label: 'AxDataEntityViewExtension (7/18 CustCustomerGroupEntity.XvsKs + staging sync)',
            objectType: 'AxDataEntityViewExtension',
            objectName: 'CustCustomerGroupEntity.XvsKs',
            companionDeletes: [
                { objectType: 'AxTableExtension', objectName: 'CustCustomerGroupEntityStaging.XvsKs' },
            ],
            body: {
                entityFields: [
                    {
                        name: 'XvsKsNote',
                        dataSource: 'CustGroup',
                        dataField: 'XvsKsNote',
                        label: '@XvsKsLabels:Title',
                    },
                ],
            },
        },
        {
            area: 'extensions',
            label: 'AxMapExtension (8/18 CustVendGroup.XvsKs)',
            objectType: 'AxMapExtension',
            objectName: 'CustVendGroup.XvsKs',
            body: {},
        },
        {
            area: 'extensions',
            label: 'AxMenuExtension (9/18 AccountsReceivable.XvsKs)',
            objectType: 'AxMenuExtension',
            objectName: 'AccountsReceivable.XvsKs',
            body: {
                menuElements: [
                    {
                        name: 'XvsKsArMenuLink',
                        menuItemName: 'XvsKsDisplayMenuItem',
                        menuItemType: 'Display',
                        parent: 'Setup',
                        position: 'end',
                    },
                ],
            },
        },
        {
            area: 'extensions',
            label: 'AxMenuItemDisplayExtension (10/18 CustGroup.XvsKs)',
            objectType: 'AxMenuItemDisplayExtension',
            objectName: 'CustGroup.XvsKs',
            body: {
                properties: {
                    HelpText: '@XvsKsLabels:Help',
                },
            },
        },
        {
            area: 'extensions',
            label: 'AxMenuItemActionExtension (11/18 CustCollectionLetterPost.XvsKs)',
            objectType: 'AxMenuItemActionExtension',
            objectName: 'CustCollectionLetterPost.XvsKs',
            body: {
                properties: {
                    HelpText: '@XvsKsLabels:Help',
                },
            },
        },
        {
            area: 'extensions',
            label: 'AxMenuItemOutputExtension (12/18 CustAgingBalance.XvsKs)',
            objectType: 'AxMenuItemOutputExtension',
            objectName: 'CustAgingBalance.XvsKs',
            body: {
                properties: {
                    HelpText: '@XvsKsLabels:Help',
                },
            },
        },
        {
            area: 'extensions',
            label: 'AxSecurityDutyExtension (13/18 CredManCreditLimitCustGroupView.XvsKs)',
            objectType: 'AxSecurityDutyExtension',
            objectName: 'CredManCreditLimitCustGroupView.XvsKs',
            body: {
                privileges: ['XvsKsPrivilege'],
            },
        },
        {
            area: 'extensions',
            label: 'AxSecurityRoleExtension (14/18 FMClerk.XvsKs)',
            objectType: 'AxSecurityRoleExtension',
            objectName: 'FMClerk.XvsKs',
            body: {
                duties: ['XvsKsDuty'],
                privileges: ['XvsKsPrivilege'],
            },
        },
        {
            area: 'extensions',
            label: 'AxWorkflowTemplateExtension (15/18 DocumentHandling.XvsKs)',
            objectType: 'AxWorkflowTemplateExtension',
            objectName: 'DocumentHandling.XvsKs',
            body: {
                typedMetadata: {
                    SupportedElements: [
                        {
                            Name: 'XvsKsTaskRef',
                            ElementName: 'DocumentHandlingTask',
                            Type: 'Task',
                        },
                    ],
                },
            },
        },
        {
            area: 'extensions',
            label: 'AxWorkflowApprovalExtension (16/18 SysUserRequestApproval.XvsKs)',
            objectType: 'AxWorkflowApprovalExtension',
            objectName: 'SysUserRequestApproval.XvsKs',
            body: {},
        },
        {
            area: 'extensions',
            label: 'AxWorkflowTaskExtension (17/18 DocumentHandlingTask.XvsKs)',
            objectType: 'AxWorkflowTaskExtension',
            objectName: 'DocumentHandlingTask.XvsKs',
            body: {},
        },
        {
            area: 'extensions',
            label: `AxSkillExtension (18/18 ${skillExtName})`,
            objectType: 'AxSkillExtension',
            objectName: skillExtName,
            // PackagesLocalDirectory in 10.0.2790.108 ships 0 standard AxSkill elements; if none exist in reference
            // packages, fall back to explicit ExtensionUi confirmation against XvsKsSkill after testing refusal.
            allowSameModelBridgeFallback: !stdSkillBase,
            body: {
                typedMetadata: {
                    BaseSkill: skillBaseForExt,
                    Instructions: 'Include workflow approval history when summarizing XvsKs records.',
                },
            },
        },
    ];
}

// Verify static coverage of CANONICAL_78_TYPES before even spawning the server when running all areas.
function verifyStaticCoverage(specs, extraRegisteredTypes = []) {
    const specTypes = new Set(specs.map(s => s.objectType));
    const required = new Set([...CANONICAL_78_TYPES, ...extraRegisteredTypes]);
    const uncovered = [...required].filter(t => !specTypes.has(t)).sort();
    if (uncovered.length > 0) {
        console.error(`UNCOVERED TYPES: ${uncovered.join(', ')}`);
        process.exit(1);
    }
}

async function main() {
    const opts = parseArgs(process.argv.slice(2));
    const configPath = resolveTestConfig(opts.configArg);
    const exePath = path.resolve(opts.exeArg || path.join(REPO_ROOT, 'server', 'bin', 'XppVsCode.Server.exe'));
    const projectPath = opts.projectArg || DEFAULT_PROJECT;

    if (!fs.existsSync(exePath)) {
        console.error(`Server executable not found: ${exePath} (run npm run build:server first).`);
        process.exit(2);
    }

    const activeAreas = expandAreasWithPrerequisites(opts.areas);
    const runningFullSuite = opts.areas.length === 0;

    // Immediate static coverage gate before launching server.
    if (runningFullSuite) {
        verifyStaticCoverage(buildElementSpecs({ custGroupActionPane: 'ActionPane', standardSkillName: null }));
    }

    const serverArgs = ['--config', configPath];
    if (projectPath && fs.existsSync(projectPath)) {
        serverArgs.push('--project', projectPath);
    }

    console.log(`Starting Tier 2 Kitchen-Sink Suite against isolated test config: ${configPath}`);
    console.log(`Areas: ${runningFullSuite ? 'ALL (78 authorable types)' : [...activeAreas].join(', ')}${opts.keep ? ' [--keep enabled]' : ''}`);

    const child = spawn(exePath, serverArgs, { windowsHide: true });
    let stdoutBuf = '';
    const pending = new Map();
    let rpcId = 1;
    let failures = 0;
    let passes = 0;

    const killer = setTimeout(() => {
        console.error('TIMEOUT: Tier 2 Kitchen-Sink Suite exceeded maximum duration.');
        child.kill();
        process.exit(3);
    }, SUITE_TIMEOUT_MS);

    child.stdout.on('data', chunk => {
        stdoutBuf += chunk.toString();
        const lines = stdoutBuf.split('\n');
        stdoutBuf = lines.pop();
        for (const line of lines) {
            const trimmed = line.trim();
            if (!trimmed) continue;
            let msg;
            try {
                msg = JSON.parse(trimmed);
            } catch {
                continue;
            }
            const resolver = pending.get(msg.id);
            if (resolver) {
                pending.delete(msg.id);
                resolver(msg);
            }
        }
    });

    child.stderr.on('data', () => {
        // Drain stderr so pipe buffer never blocks during large builds.
    });

    const rpc = (method, params) => new Promise((resolve, reject) => {
        const id = rpcId++;
        pending.set(id, resolve);
        try {
            child.stdin.write(JSON.stringify({ jsonrpc: '2.0', id, method, params }) + '\n');
        } catch (err) {
            pending.delete(id);
            reject(err);
        }
    });

    const bridge = async (action, body = {}) => {
        const res = await rpc('xpp/bridge', { action, body });
        const raw = res.result ?? res.error;
        if (typeof raw === 'string') {
            try { return JSON.parse(raw); } catch { return { success: false, message: raw }; }
        }
        return raw || { success: false, message: 'Empty bridge response' };
    };

    const callTool = async (name, args = {}) => {
        const res = await rpc('tools/call', { name, arguments: args });
        const isError = Boolean(res.error || res.result?.isError);
        const text = res.error
            ? (res.error.message || JSON.stringify(res.error))
            : (res.result?.content || []).map(c => c.text || '').join('\n');
        return { isError, text, raw: res };
    };

    const check = (name, ok, detail) => {
        if (ok) {
            passes++;
            console.log(`PASS ${name}`);
        } else {
            failures++;
            const snippet = detail ? '\n     ' + String(detail).replace(/\r?\n/g, '\n     ').slice(0, 1800) : '';
            console.log(`FAIL ${name}${snippet}`);
        }
        return Boolean(ok);
    };

    // Track every created object (in creation order) so finally deletes in exact reverse dependency order.
    const cleanupStack = [];
    const registerForCleanup = (objectType, objectName) => {
        if (!cleanupStack.some(x => x.objectType === objectType && x.objectName === objectName)) {
            cleanupStack.push({ objectType, objectName });
        }
    };

    try {
        await rpc('initialize', { protocolVersion: '2025-06-18' });

        // ---------------------------------------------------------------------
        // STEP 1: Dynamic Coverage Gate against tools/list (xpp_create_object)
        // ---------------------------------------------------------------------
        const toolsListMsg = await rpc('tools/list', {});
        const toolsPayload = typeof toolsListMsg.result === 'string'
            ? JSON.parse(toolsListMsg.result)
            : toolsListMsg.result;
        const createToolDef = (toolsPayload?.tools || []).find(t => t.name === 'xpp_create_object');
        const enumTypes = createToolDef?.inputSchema?.properties?.objectType?.enum || [];

        check('tools/list exposes xpp_create_object objectType.enum', Array.isArray(enumTypes) && enumTypes.length > 0, JSON.stringify(enumTypes));
        if (runningFullSuite) {
            const missingFromServerEnum = CANONICAL_78_TYPES.filter(t => !enumTypes.includes(t));
            check(
                'xpp_create_object objectType.enum lists all 78 canonical authorable types',
                missingFromServerEnum.length === 0,
                missingFromServerEnum.length ? `Missing from Tools.json enum: ${missingFromServerEnum.join(', ')}` : ''
            );
        }

        // Discover CustGroup's ActionPane name and whether any standard AxSkill exists in PackagesLocalDirectory.
        const custGroupLayout = await callTool('xpp_get_form_layout', { formName: 'CustGroup', maxDepth: 3 });
        const custGroupActionPane = /^\s*(\w+)\s+\[ActionPane\]/m.exec(custGroupLayout.text)?.[1] || 'ActionPane';

        const skillsList = await bridge('list_objects', { objectType: 'AxSkill', maxResults: '20' });
        const standardSkillObj = (skillsList?.objects || []).find(o => o && o.model && o.model.toLowerCase() !== MODEL);
        const standardSkillName = standardSkillObj?.name || null;

        const allSpecs = buildElementSpecs({ custGroupActionPane, standardSkillName });
        if (runningFullSuite) {
            verifyStaticCoverage(allSpecs, enumTypes);
            check('100% static coverage gate (78 canonical + server enum)', true);
        }

        const selectedSpecs = allSpecs.filter(s => activeAreas.has(s.area));

        // Pre-clean any leftover XvsKs* objects from an interrupted --keep run (reverse dependency order).
        const preCleanList = [];
        for (const s of [...allSpecs].reverse()) {
            for (const comp of s.companionDeletes || []) {
                preCleanList.push(comp);
            }
            preCleanList.push({ objectType: s.objectType, objectName: s.storedObjectName || s.objectName });
        }
        preCleanList.push(
            { objectType: 'AxTable', objectName: 'XvsKsBadPropsTable' },
            { objectType: 'AxTable', objectName: 'XvsKsBadEnumTable' },
            { objectType: 'AxMenu', objectName: 'XvsKsBadPolyMenu' },
            { objectType: 'AxSecurityPolicy', objectName: 'XvsKsBadPolyPolicy' },
            { objectType: 'AxTableExtension', objectName: 'XvsKsTable.XvsKsSameModel' },
            { objectType: 'AxFormExtension', objectName: 'XvsKsForm.XvsKsSameModel' },
            { objectType: 'AxClass', objectName: 'XvsKsTable_SameModel_Extension' }
        );
        for (const item of preCleanList) {
            await bridge('delete_object', { objectType: item.objectType, objectName: item.objectName });
        }

        // ---------------------------------------------------------------------
        // STEP 2: Create All Kitchen-Sink Elements in Dependency Order + Labels
        // ---------------------------------------------------------------------
        const createdTypes = new Set();
        const readVerifiedTypes = new Set();

        for (const spec of selectedSpecs) {
            const payload = {
                objectType: spec.objectType,
                objectName: spec.objectName,
                modelName: MODEL,
                ...spec.body,
            };

            let createRes = await callTool('xpp_create_object', payload);

            // Same-model fallback ONLY when extending an element type that has 0 standard base elements on 10.0.2790.108
            // (AxSkillExtension, and XvsKsLabels_Extension extending XvsKsLabels in testcust).
            if (createRes.isError && spec.allowSameModelBridgeFallback && /already belongs to|same-model/i.test(createRes.text)) {
                check(`${spec.label}: same-model guard triggered without confirmation`, true);
                const fallbackRes = await bridge('create_object', { ...payload, confirmSameModelExtension: true });
                createRes = {
                    isError: !fallbackRes.success,
                    text: fallbackRes.message || JSON.stringify(fallbackRes),
                };
            }

            const storedName = spec.storedObjectName || spec.objectName;
            const ok = !createRes.isError
                && !/NOT applied/i.test(createRes.text)
                && !/Validation:\s*FAILED/i.test(createRes.text);

            if (ok) {
                registerForCleanup(spec.objectType, storedName);
                for (const comp of spec.companionDeletes || []) {
                    registerForCleanup(comp.objectType, comp.objectName);
                }
                createdTypes.add(spec.objectType);
            }

            check(`create ${spec.label} (${spec.objectType} ${spec.objectName})`, ok, createRes.text);

            // Populate labels immediately after XvsKsLabels and XvsKsLabels_Extension are created so all downstream
            // @XvsKsLabels:* references resolve cleanly during validation, xppc, LabelC, reportsc, and xppbp!
            if (ok && spec.objectType === 'AxLabelFile' && spec.objectName === 'XvsKsLabels') {
                const labelBatch = [
                    { labelId: 'Title', text: 'Kitchen Sink Test Record', comment: 'Tier 2 test title' },
                    { labelId: 'Help', text: 'Detailed help text for Kitchen Sink element verification.', comment: 'Tier 2 help' },
                    { labelId: 'LineTitle', text: 'Kitchen Sink Line', comment: 'Tier 2 line title' },
                    { labelId: 'StatusDraft', text: 'Draft', comment: 'Workflow draft' },
                    { labelId: 'StatusSubmitted', text: 'Submitted', comment: 'Workflow submitted' },
                    { labelId: 'StatusChangeRequested', text: 'Change requested', comment: 'Workflow change requested' },
                    { labelId: 'StatusApproved', text: 'Approved', comment: 'Workflow approved' },
                    { labelId: 'StatusRejected', text: 'Rejected', comment: 'Workflow rejected' },
                    { labelId: 'StatusCancelled', text: 'Cancelled', comment: 'Workflow cancelled' },
                    { labelId: 'GroupOverview', text: 'Overview', comment: 'Overview field group' },
                    { labelId: 'MenuTitle', text: 'Kitchen Sink Operations', comment: 'Menu title' },
                    { labelId: 'PrivLabel', text: 'Maintain Kitchen Sink records', comment: 'Privilege label' },
                    { labelId: 'DutyLabel', text: 'Manage Kitchen Sink process', comment: 'Duty label' },
                    { labelId: 'RoleLabel', text: 'Kitchen Sink Coordinator', comment: 'Role label' },
                    { labelId: 'WfTitle', text: 'Kitchen Sink Approval Workflow', comment: 'Workflow label' },
                    { labelId: 'ReportTitle', text: 'Kitchen Sink Summary Report', comment: 'Report label' },
                    { labelId: 'KpiTitle', text: 'Kitchen Sink Total Amount KPI', comment: 'KPI label' },
                    { labelId: 'SvcTitle', text: 'Kitchen Sink Custom Service', comment: 'Service label' },
                ];
                for (const lbl of labelBatch) {
                    const lr = await callTool('xpp_create_label', {
                        labelFileId: 'XvsKsLabels',
                        language: 'en-US',
                        labelId: lbl.labelId,
                        text: lbl.text,
                        comment: lbl.comment,
                    });
                    if (lr.isError) {
                        check(`create label @XvsKsLabels:${lbl.labelId}`, false, lr.text);
                    }
                }
                const readLbl = await callTool('xpp_read_label', { labelFileId: 'XvsKsLabels', labelId: 'Title' });
                check('create & read labels in XvsKsLabels', !readLbl.isError && /Kitchen Sink Test Record/.test(readLbl.text), readLbl.text);
            }

            if (ok && spec.objectType === 'AxLabelFile' && spec.objectName === 'XvsKsLabels_Extension') {
                const extLbl = await callTool('xpp_create_label', {
                    labelFileId: 'XvsKsLabels_Extension',
                    language: 'en-US',
                    labelId: 'ExtAddedLabel',
                    text: 'Extended Kitchen Sink Label',
                    comment: 'Extension label',
                });
                check('create label in XvsKsLabels_Extension', !extLbl.isError, extLbl.text);
            }
        }

        // Add DeleteActions on XvsKsTable now that XvsKsLine exists (completes XvsKsTable maximal properties).
        if (activeAreas.has('data-model')) {
            const delActRes = await callTool('xpp_update_object', {
                objectType: 'AxTable',
                objectName: 'XvsKsTable',
                typedMetadata: {
                    DeleteActions: [
                        {
                            Name: 'XvsKsLine',
                            Table: 'XvsKsLine',
                            DeleteAction: 'Cascade',
                            Relation: 'XvsKsTableRel',
                        },
                    ],
                },
            });
            check('add DeleteActions on XvsKsTable referencing XvsKsLine', !delActRes.isError, delActRes.text);
        }

        // ---------------------------------------------------------------------
        // STEP 3: xpp_read_object Verification Across Every Created Object
        // ---------------------------------------------------------------------
        for (const spec of selectedSpecs) {
            const storedName = spec.storedObjectName || spec.objectName;
            const readRes = await callTool('xpp_read_object', {
                objectType: spec.objectType,
                objectName: storedName,
            });
            const readBridge = await bridge('read_object', {
                objectType: spec.objectType,
                objectName: storedName,
            });
            const ok = !readRes.isError && Boolean(readBridge?.success);
            if (ok) readVerifiedTypes.add(spec.objectType);
            check(`read ${spec.objectType} ${storedName}`, ok, readRes.isError ? readRes.text : readBridge?.message);
        }

        if (runningFullSuite) {
            const missingCreated = CANONICAL_78_TYPES.filter(t => !createdTypes.has(t));
            const missingRead = CANONICAL_78_TYPES.filter(t => !readVerifiedTypes.has(t));
            check('all 78 authorable types created', missingCreated.length === 0, missingCreated.join(', '));
            check('all 78 authorable types read via xpp_read_object', missingRead.length === 0, missingRead.join(', '));
        }

        // Verify schema introspection on polymorphic & structured types.
        for (const schemaType of ['AxForm', 'AxEdt', 'AxQuery', 'AxTable', 'AxSecurityPolicy', 'AxReport']) {
            const schemaRes = await callTool('xpp_get_object_type_schema', { objectType: schemaType });
            check(`xpp_get_object_type_schema(${schemaType})`, !schemaRes.isError && schemaRes.text.length > 50, schemaRes.text);
        }

        // ---------------------------------------------------------------------
        // STEP 4: Representative Incremental xpp_update_object Calls
        // ---------------------------------------------------------------------
        if (activeAreas.has('data-model')) {
            // 4.1 Table incremental update: add field, updateFields, add index.
            const tblUpd = await callTool('xpp_update_object', {
                objectType: 'AxTable',
                objectName: 'XvsKsTable',
                fields: [
                    { name: 'ExternalRef', fieldType: 'String', extendedDataType: 'XvsKsEdtString', label: '@XvsKsLabels:Title' },
                ],
                updateFields: [
                    { name: 'Description', properties: { HelpText: '@XvsKsLabels:Help' } },
                ],
                indexes: [
                    { name: 'ExternalRefIdx', allowDuplicates: true, fields: ['ExternalRef'] },
                ],
            });
            check('incremental update AxTable (fields + updateFields + indexes)', !tblUpd.isError, tblUpd.text);

            // 4.2 Map incremental update: add Mappings connecting XvsKsMap -> XvsKsLine (XvsKsTable is already mapped on the table side).
            const mapUpd = await callTool('xpp_update_object', {
                objectType: 'AxMap',
                objectName: 'XvsKsMap',
                typedMetadata: {
                    Mappings: [
                        {
                            Name: 'XvsKsLine',
                            MappingTable: 'XvsKsLine',
                            Connections: [
                                { MapField: 'MapKeyId', MapFieldTo: 'HeaderKeyId' },
                                { MapField: 'MapAmount', MapFieldTo: 'LineAmount' },
                            ],
                        },
                    ],
                },
            });
            check('incremental update AxMap (Mappings -> XvsKsLine)', !mapUpd.isError, mapUpd.text);

            // 4.3 View update: add second bound field Description.
            const viewUpd = await callTool('xpp_update_object', {
                objectType: 'AxView',
                objectName: 'XvsKsView',
                typedMetadata: {
                    Fields: [
                        { $type: 'AxViewFieldBound', Name: 'KeyId', DataSource: 'XvsKsTable', DataField: 'KeyId' },
                        { $type: 'AxViewFieldBound', Name: 'Description', DataSource: 'XvsKsTable', DataField: 'Description' },
                        { $type: 'AxViewFieldBound', Name: 'Amount', DataSource: 'XvsKsTable', DataField: 'Amount' },
                        { $type: 'AxViewFieldComputedString', Name: 'ComputedKeyLabel', ViewMethod: 'computedKeyLabelSql', StringSize: 40 },
                    ],
                },
            });
            check('incremental update AxView (add bound field Description)', !viewUpd.isError, viewUpd.text);

            // 4.4 Query update: add Status range while keeping child data source.
            const qryUpd = await callTool('xpp_update_object', {
                objectType: 'AxQuery',
                objectName: 'XvsKsQuery',
                dataSources: [
                    {
                        name: 'XvsKsTable',
                        table: 'XvsKsTable',
                        dynamicFields: false,
                        fields: ['KeyId', 'Description', 'CustGroupId', 'Amount', 'Status', 'TransDate', 'ExternalRef'],
                        ranges: [
                            { name: 'KeyIdRange', field: 'KeyId', value: '' },
                            { name: 'StatusRange', field: 'Status', value: '' },
                        ],
                        childDataSources: [
                            {
                                name: 'XvsKsLine',
                                table: 'XvsKsLine',
                                joinMode: 'OuterJoin',
                                relations: true,
                                dynamicFields: false,
                                fields: ['HeaderKeyId', 'LineNum', 'LineAmount'],
                            },
                        ],
                    },
                ],
            });
            check('incremental update AxQuery (add field & StatusRange)', !qryUpd.isError, qryUpd.text);
        }

        if (activeAreas.has('ui-menus')) {
            // 4.5 Form incremental atomic reparent + updateDataSources + nodeMethods!
            const frmUpd = await callTool('xpp_update_object', {
                objectType: 'AxForm',
                objectName: 'XvsKsForm',
                controls: [
                    { name: 'XvsNewContainer', controlType: 'Group', parent: 'Design', position: 'after', previousSibling: 'XvsOldContainer', dataSource: 'XvsKsTable' },
                ],
                updateControls: [
                    { name: 'Moveable_Desc', parent: 'XvsNewContainer', position: 'end', properties: { AllowEdit: 'Yes' } },
                ],
                removeControls: ['XvsOldContainer'],
                updateDataSources: [
                    { name: 'XvsKsLine', properties: { AllowCreate: 'No' } },
                ],
                nodeMethods: [
                    { path: 'Controls/XvsMenuFuncBtn', methods: ['public void clicked()\n{\n    super();\n}'] },
                ],
            });
            check('incremental update AxForm (atomic reparent + updateDataSources + nodeMethods)', !frmUpd.isError, frmUpd.text);

            // 4.6 Menu update: add menu item to root.
            const menuUpd = await callTool('xpp_update_object', {
                objectType: 'AxMenu',
                objectName: 'XvsKsMenu',
                menuElements: [
                    {
                        name: 'ExtraActionItem',
                        elementType: 'MenuItem',
                        menuItemName: 'XvsKsActionMenuItem',
                        menuItemType: 'Action',
                    },
                ],
            });
            check('incremental update AxMenu', !menuUpd.isError, menuUpd.text);
        }

        if (activeAreas.has('extensions')) {
            // 4.7 FormExtension atomic reparent in one request!
            const extUpd = await callTool('xpp_update_object', {
                objectType: 'AxFormExtension',
                objectName: 'CustGroup.XvsKs',
                controls: [
                    { name: 'XvsKsExtNewBtns', controlType: 'ButtonGroup', parent: custGroupActionPane, position: 'end' },
                ],
                updateControls: [
                    { name: 'XvsKsExtBtn1', parent: 'XvsKsExtNewBtns', position: 'end' },
                    { name: 'XvsKsExtBtn2', parent: 'XvsKsExtNewBtns', position: 'end' },
                ],
                removeControls: ['XvsKsExtOldBtns'],
            });
            check('incremental update AxFormExtension (atomic reparent)', !extUpd.isError, extUpd.text);
        }

        if (activeAreas.has('code-services')) {
            // 4.8 Service + ServiceClass incremental operation addition.
            const svcClsUpd = await callTool('xpp_update_object', {
                objectType: 'AxClass',
                objectName: 'XvsKsServiceClass',
                methods: [
                    '[SysEntryPointAttribute(false)]\npublic boolean ping()\n{\n    return true;\n}',
                ],
            });
            check('incremental update AxClass XvsKsServiceClass (add ping)', !svcClsUpd.isError, svcClsUpd.text);

            const svcUpd = await callTool('xpp_update_object', {
                objectType: 'AxService',
                objectName: 'XvsKsService',
                typedMetadata: {
                    Class: 'XvsKsServiceClass',
                    ExternalName: 'XvsKsService',
                    Description: '@XvsKsLabels:SvcTitle',
                    ServiceOperations: [
                        { Name: 'process', Method: 'process' },
                        { Name: 'ping', Method: 'ping' },
                    ],
                },
            });
            check('incremental update AxService (add ping operation)', !svcUpd.isError, svcUpd.text);
        }

        if (activeAreas.has('security')) {
            // 4.9 SecurityPrivilege incremental entry point addition for XvsKsService.ping.
            const privUpd = await callTool('xpp_update_object', {
                objectType: 'AxSecurityPrivilege',
                objectName: 'XvsKsPrivilege',
                entryPoints: [
                    { name: 'XvsKsServicePing', objectType: 'ServiceOperation', objectName: 'XvsKsService.ping', grant: 'Invoke' },
                ],
            });
            check('incremental update AxSecurityPrivilege (add ServiceOperation ping)', !privUpd.isError, privUpd.text);
        }

        if (activeAreas.has('workflow')) {
            // 4.10 WorkflowTemplate update.
            const wfUpd = await callTool('xpp_update_object', {
                objectType: 'AxWorkflowTemplate',
                objectName: 'XvsKsWfTemplate',
                properties: {
                    DisableActivationConditions: 'No',
                },
            });
            check('incremental update AxWorkflowTemplate', !wfUpd.isError, wfUpd.text);
        }

        if (activeAreas.has('reports')) {
            // 4.11 Report precision design update via xpp_set_report_design + read-back via xpp_get_report_design.
            const rptSet = await callTool('xpp_set_report_design', {
                reportName: 'XvsKsReport',
                designName: 'PrecisionReport',
                rdl: buildPrecisionRdlXml('=Labels!@XvsKsLabels:Title'),
            });
            const rptGet = await callTool('xpp_get_report_design', {
                reportName: 'XvsKsReport',
                designName: 'PrecisionReport',
                includeRdl: false,
            });
            check('incremental update AxReport precision design (set + get)', !rptSet.isError && !rptGet.isError, rptSet.text + '\n' + rptGet.text);
        }

        // ---------------------------------------------------------------------
        // STEP 5: Negative Strictness & Pre-Save Rejection Probes
        // ---------------------------------------------------------------------
        const assertRejectedPreSave = async (probeName, toolName, args, verifyAbsent) => {
            const out = await callTool(toolName, args);
            const rejected = out.isError
                || /Nothing was saved|Nothing was applied|not saved|Refused|already belongs to|unknown property|invalid|requires "\$type"|Unsupported top-level/i.test(out.text);
            let absentOk = true;
            if (verifyAbsent) {
                const probeRead = await bridge('read_object', verifyAbsent);
                absentOk = !probeRead?.success;
            }
            check(
                `strictness probe: ${probeName}`,
                rejected && absentOk && !/^Created\s/m.test(out.text) && !/^Updated\s/m.test(out.text),
                out.text
            );
        };

        // 5.1 Unknown property in properties bag (create + update) -> Nothing was saved.
        await assertRejectedPreSave(
            'unknown property in properties bag on create',
            'xpp_create_object',
            {
                objectType: 'AxTable',
                objectName: 'XvsKsBadPropsTable',
                modelName: MODEL,
                properties: { NonExistentTablePropertyXvs: 'Yes' },
            },
            { objectType: 'AxTable', objectName: 'XvsKsBadPropsTable' }
        );

        if (activeAreas.has('data-model')) {
            await assertRejectedPreSave(
                'unknown property in properties bag on update',
                'xpp_update_object',
                {
                    objectType: 'AxTable',
                    objectName: 'XvsKsTable',
                    properties: { NonExistentTablePropertyXvs: 'Yes' },
                },
                null
            );
        }

        // 5.2 Invalid enum value in typedMetadata (create + update) -> Nothing was saved.
        await assertRejectedPreSave(
            'invalid enum value in typedMetadata on create',
            'xpp_create_object',
            {
                objectType: 'AxTable',
                objectName: 'XvsKsBadEnumTable',
                modelName: MODEL,
                typedMetadata: { TableGroup: 'NotARealTableGroupEnumXvs' },
            },
            { objectType: 'AxTable', objectName: 'XvsKsBadEnumTable' }
        );

        if (activeAreas.has('data-model')) {
            await assertRejectedPreSave(
                'invalid enum value in typedMetadata on update',
                'xpp_update_object',
                {
                    objectType: 'AxTable',
                    objectName: 'XvsKsTable',
                    typedMetadata: { CacheLookup: 'NotARealCacheLookupEnumXvs' },
                },
                null
            );
        }

        // 5.3 Missing $type discriminator on abstract collection item -> Nothing was saved.
        await assertRejectedPreSave(
            'missing $type on abstract AxMenuElement item',
            'xpp_create_object',
            {
                objectType: 'AxMenu',
                objectName: 'XvsKsBadPolyMenu',
                modelName: MODEL,
                typedMetadata: {
                    Elements: [{ Name: 'AmbiguousMenuElementWithoutType' }],
                },
            },
            { objectType: 'AxMenu', objectName: 'XvsKsBadPolyMenu' }
        );

        if (activeAreas.has('security')) {
            await assertRejectedPreSave(
                'missing $type on abstract AxSecurityPolicyConstrainedEntity item',
                'xpp_create_object',
                {
                    objectType: 'AxSecurityPolicy',
                    objectName: 'XvsKsBadPolyPolicy',
                    modelName: MODEL,
                    typedMetadata: {
                        PrimaryTable: 'XvsKsTable',
                        Query: 'XvsKsQuery',
                        ContextType: 'RoleName',
                        RoleName: 'XvsKsRole',
                        ConstrainedTables: [{ Name: 'XvsKsLine' }],
                    },
                },
                { objectType: 'AxSecurityPolicy', objectName: 'XvsKsBadPolyPolicy' }
            );
        }

        // 5.4 Same-model extension attempts (metadata + CoC) -> pre-save rejection!
        if (activeAreas.has('data-model')) {
            await assertRejectedPreSave(
                'same-model AxTableExtension on XvsKsTable refused',
                'xpp_create_object',
                {
                    objectType: 'AxTableExtension',
                    objectName: 'XvsKsTable.XvsKsSameModel',
                    modelName: MODEL,
                    fields: [{ name: 'BadExtField', fieldType: 'String' }],
                },
                { objectType: 'AxTableExtension', objectName: 'XvsKsTable.XvsKsSameModel' }
            );

            await assertRejectedPreSave(
                'same-model CoC [ExtensionOf(tableStr(XvsKsTable))] refused',
                'xpp_create_object',
                {
                    objectType: 'AxClass',
                    objectName: 'XvsKsTable_SameModel_Extension',
                    modelName: MODEL,
                    declaration: '[ExtensionOf(tableStr(XvsKsTable))]\nfinal class XvsKsTable_SameModel_Extension\n{\n}',
                    methods: ['public boolean validateWrite()\n{\n    return next validateWrite();\n}'],
                },
                { objectType: 'AxClass', objectName: 'XvsKsTable_SameModel_Extension' }
            );
        }

        if (activeAreas.has('ui-menus')) {
            await assertRejectedPreSave(
                'same-model AxFormExtension on XvsKsForm refused',
                'xpp_create_object',
                {
                    objectType: 'AxFormExtension',
                    objectName: 'XvsKsForm.XvsKsSameModel',
                    modelName: MODEL,
                },
                { objectType: 'AxFormExtension', objectName: 'XvsKsForm.XvsKsSameModel' }
            );
        }

        // ---------------------------------------------------------------------
        // STEP 6: ONE Batched xpp_build + ONE Batched xpp_check_best_practice
        // ---------------------------------------------------------------------
        console.log(`\nRunning single batched xpp_build on '${MODEL}' (${cleanupStack.length} created elements)...`);
        const buildRes = await callTool('xpp_build', { modelName: MODEL });
        const buildLines = buildRes.text.split(/\r?\n/);
        const ksBuildErrors = buildLines.filter(line =>
            /(?:XvsKs|\.XvsKs)/i.test(line) && /\b(?:error|fatal)\b/i.test(line) && !/0 error\(s\)/i.test(line)
        );
        const buildHeaderOk = /^BUILD SUCCEEDED:/m.test(buildRes.text) || (!buildRes.isError && ksBuildErrors.length === 0);
        check(
            `single batched xpp_build (${MODEL}) compiles all XvsKs* elements with 0 errors`,
            buildHeaderOk && ksBuildErrors.length === 0,
            ksBuildErrors.length ? ksBuildErrors.join('\n') : buildRes.text.slice(0, 2500)
        );

        console.log(`Running single batched xpp_check_best_practice on '${MODEL}'...`);
        const bpRes = await callTool('xpp_check_best_practice', { modelName: MODEL });
        const bpLines = bpRes.text.split(/\r?\n/);
        const ksBpErrors = bpLines.filter(line =>
            /(?:XvsKs|\.XvsKs)/i.test(line) && /^\s*(?:ERROR|FATAL)\b/i.test(line)
        );
        check(
            `single batched xpp_check_best_practice (${MODEL}) completes with 0 blocking BP errors on XvsKs*`,
            !bpRes.isError && /^BEST PRACTICE:/m.test(bpRes.text) && ksBpErrors.length === 0,
            ksBpErrors.length ? ksBpErrors.join('\n') : bpRes.text.slice(0, 2000)
        );
    } finally {
        // ---------------------------------------------------------------------
        // STEP 7: Deterministic Reverse-Dependency Cleanup (Unless --keep)
        // ---------------------------------------------------------------------
        if (!opts.keep && cleanupStack.length > 0) {
            console.log(`\nCleaning up ${cleanupStack.length} XvsKs* element(s) in reverse dependency order...`);
            const undeleted = [];
            for (const item of [...cleanupStack].reverse()) {
                const delRes = await bridge('delete_object', {
                    objectType: item.objectType,
                    objectName: item.objectName,
                });
                if (!delRes?.success && !/does not exist|not found/i.test(delRes?.message || '')) {
                    // Retry once at end of loop in case of mutual dependency ordering.
                    undeleted.push(item);
                }
            }

            const stillUndeleted = [];
            for (const item of undeleted) {
                const retry = await bridge('delete_object', {
                    objectType: item.objectType,
                    objectName: item.objectName,
                });
                if (!retry?.success && !/does not exist|not found/i.test(retry?.message || '')) {
                    stillUndeleted.push(`${item.objectType} ${item.objectName}: ${retry?.message || 'delete failed'}`);
                }
            }

            // Verify zero XvsKs* objects remain in testcust!
            const remainingCheck = await callTool('xpp_list_objects', {
                modelName: MODEL,
                nameFilter: 'XvsKs',
                maxResults: 50,
            });
            const leftoverLines = remainingCheck.text
                .split(/\r?\n/)
                .filter(l => /\bXvsKs/i.test(l) && !/0 object\(s\)|No objects found/i.test(l));

            check(
                'cleanup removed all XvsKs* elements cleanly',
                stillUndeleted.length === 0 && leftoverLines.length === 0,
                [...stillUndeleted, ...leftoverLines].join('\n')
            );
        } else if (opts.keep) {
            console.log(`\n--keep specified: retained ${cleanupStack.length} XvsKs* element(s) in '${MODEL}'.`);
        }

        clearTimeout(killer);
        try { child.stdin.end(); } catch { }
        try { child.kill(); } catch { }
    }

    console.log(`\nSUMMARY: ${passes} passed, ${failures} failed.`);
    process.exit(failures > 0 ? 1 : 0);
}

main().catch(err => {
    console.error('FATAL ERROR:', err?.stack || err);
    process.exit(2);
});
