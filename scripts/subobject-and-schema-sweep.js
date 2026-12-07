#!/usr/bin/env node
'use strict';

// Track 3 — Exhaustive MCP xpp_get_object_type_schema Sweep (78 authorable + 540 canonical Ax* classes)
// and Sub-Object xppc.exe / reportsc.exe Compilation Suite
//
// Usage:
//   node scripts/subobject-and-schema-sweep.js [--exe <path>] [--config <path>] [--project <path>] [--keep] [--schema-only]

const { spawn, execFileSync } = require('child_process');
const fs = require('fs');
const path = require('path');
const { resolveTestConfig } = require('./test-config');

const REPO_ROOT = path.resolve(__dirname, '..');
const MODEL = 'testcust';
const DEFAULT_PROJECT = 'C:\\Users\\Mohamed Nazmi\\source\\repos\\XvsDemo\\XvsDemo.rnrproj';
const SUITE_TIMEOUT_MS = 20 * 60 * 1000;

const CANONICAL_60_ROOT_TYPES = [
    'AxTable', 'AxView', 'AxMap', 'AxDataEntityView', 'AxCompositeDataEntityView',
    'AxQuery', 'AxTableCollection', 'AxEdt', 'AxEnum',
    'AxLabelFile',
    'AxClass', 'AxMacroDictionary', 'AxEventSubscription', 'AxResource', 'AxReference', 'AxSkill',
    'AxForm', 'AxFormPart', 'AxInfoPart', 'AxPartCue', 'AxPartCueGroup',
    'AxMenu', 'AxMenuItemDisplay', 'AxMenuItemAction', 'AxMenuItemOutput', 'AxTile',
    'AxSecurityPrivilege', 'AxSecurityDuty', 'AxSecurityRole', 'AxSecurityPolicy',
    'AxSecurityDirectAccessPermission', 'AxConfigurationKey', 'AxConfigurationKeyGroup', 'AxLicenseCode',
    'AxService', 'AxServiceGroup',
    'AxWorkflowCategory', 'AxWorkflowTemplate', 'AxWorkflowApproval', 'AxWorkflowTask',
    'AxWorkflowAutomatedTask', 'AxWorkflowDueDateCalculationProvider',
    'AxWorkflowHierarchyAssignmentProvider', 'AxWorkflowParticipantAssignmentProvider',
    'AxWorkflowQueueAssignmentProvider',
    'AxKPI', 'AxAggregateMeasurement', 'AxAggregateDimension', 'AxAggregateDataEntity',
    'AxAggregateCalculatedMeasureTemplate', 'AxAggregateCalculatedMeasureTemplateOtherPeriod',
    'AxReport', 'AxReportEmbeddedImage', 'AxReportExternalDataSource', 'AxReportLayoutTemplate',
    'AxReportListStyleTemplate', 'AxReportMatrixStyleTemplate',
    'AxReportPieDoughnutChartStyleTemplate', 'AxReportTableStyleTemplate', 'AxReportXYChartStyleTemplate',
];

const CANONICAL_18_EXTENSION_TYPES = [
    'AxTableExtension', 'AxViewExtension', 'AxMapExtension', 'AxDataEntityViewExtension',
    'AxQuerySimpleExtension', 'AxEdtExtension', 'AxEnumExtension', 'AxSkillExtension',
    'AxFormExtension', 'AxMenuExtension',
    'AxMenuItemDisplayExtension', 'AxMenuItemActionExtension', 'AxMenuItemOutputExtension',
    'AxSecurityDutyExtension', 'AxSecurityRoleExtension',
    'AxWorkflowTemplateExtension', 'AxWorkflowApprovalExtension', 'AxWorkflowTaskExtension',
];

const CANONICAL_78_TYPES = [...CANONICAL_60_ROOT_TYPES, ...CANONICAL_18_EXTENSION_TYPES];
const CANONICAL_78_SET = new Set(CANONICAL_78_TYPES);
const CANONICAL_18_EXT_SET = new Set(CANONICAL_18_EXTENSION_TYPES);

// Concrete authorable root subtypes mapped by ElementTypeRegistry to AxEdt / AxQuery.
const AUTHORABLE_CONCRETE_ROOT_SUBTYPES = new Set([
    'AxEdtContainer', 'AxEdtDate', 'AxEdtEnum', 'AxEdtGuid', 'AxEdtInt',
    'AxEdtInt64', 'AxEdtReal', 'AxEdtString', 'AxEdtTime', 'AxEdtUtcDateTime',
    'AxQuerySimple', 'AxQueryComposite',
]);

function parseArgs(argv) {
    let exeArg = null;
    let configArg = null;
    let projectArg = null;
    let keep = false;
    let schemaOnly = false;

    for (let i = 0; i < argv.length; i++) {
        const a = argv[i];
        if (a === '--exe' && i + 1 < argv.length) exeArg = argv[++i];
        else if (a.startsWith('--exe=')) exeArg = a.slice('--exe='.length);
        else if (a === '--config' && i + 1 < argv.length) configArg = argv[++i];
        else if (a.startsWith('--config=')) configArg = a.slice('--config='.length);
        else if (a === '--project' && i + 1 < argv.length) projectArg = argv[++i];
        else if (a.startsWith('--project=')) projectArg = a.slice('--project='.length);
        else if (a === '--keep') keep = true;
        else if (a === '--schema-only') schemaOnly = true;
        else {
            console.error(`Unknown option: ${a}`);
            process.exit(2);
        }
    }

    const configPath = resolveTestConfig(configArg);
    const exePath = path.resolve(exeArg || path.join(REPO_ROOT, 'server', 'bin', 'XppVsCode.Server.exe'));
    const projectPath = projectArg ? path.resolve(projectArg) : DEFAULT_PROJECT;

    if (!fs.existsSync(exePath)) {
        console.error(`FATAL: Server executable not found: ${exePath}`);
        process.exit(2);
    }

    return { exePath, configPath, projectPath, keep, schemaOnly };
}

function discoverCanonicalAxClasses(frameworkDir) {
    const binDir = path.join(frameworkDir, 'bin');
    const psScript = [
        `$bin = '${binDir.replace(/'/g, "''")}'`,
        `$coreAsm = [Reflection.Assembly]::LoadFrom("$bin\\Microsoft.Dynamics.AX.Metadata.Core.dll")`,
        `$metaAsm = [Reflection.Assembly]::LoadFrom("$bin\\Microsoft.Dynamics.AX.Metadata.dll")`,
        `$ns = @('Microsoft.Dynamics.AX.Metadata.MetaModel','Microsoft.Dynamics.AX.Metadata.MetaModel.Extensions','Microsoft.Dynamics.AX.Metadata.Core.MetaModel')`,
        `$types = ($metaAsm.GetTypes() + $coreAsm.GetTypes()) | Where-Object { $_ -ne $null -and $_.IsPublic -and $_.IsClass -and ($ns -contains $_.Namespace) -and $_.Name.StartsWith('Ax') -and -not ($_.IsAbstract -and $_.IsSealed) -and -not [Attribute].IsAssignableFrom($_) -and -not $_.IsGenericTypeDefinition } | Select-Object -ExpandProperty Name | Sort-Object -Unique`,
        `$types -join "\`n"`,
    ].join('\n');

    const psExe = path.join(process.env.SystemRoot || 'C:\\Windows', 'System32', 'WindowsPowerShell', 'v1.0', 'powershell.exe');
    const out = execFileSync(psExe, ['-NoProfile', '-NonInteractive', '-Command', psScript], {
        encoding: 'utf8',
        timeout: 30000,
    });
    return out.split(/\r?\n/).map(s => s.trim()).filter(Boolean);
}

function extractSchemaJsonFromToolText(text) {
    const marker = '=== Schema ($defs / oneOf) ===';
    const idx = text.indexOf(marker);
    if (idx < 0) return null;
    const raw = text.slice(idx + marker.length).trim();
    return raw || null;
}

async function main() {
    const opts = parseArgs(process.argv.slice(2));
    const parsedConfig = JSON.parse(fs.readFileSync(opts.configPath, 'utf8').replace(/^\uFEFF/, ''));
    const frameworkDir = parsedConfig.FrameworkDirectory;

    console.log(`Server : ${opts.exePath}`);
    console.log(`Config : ${opts.configPath}`);
    console.log(`Store  : ${parsedConfig.ModelStoreFolder}`);

    const canonicalAxClasses = discoverCanonicalAxClasses(frameworkDir);
    console.log(`Discovered ${canonicalAxClasses.length} canonical Ax* classes from Metadata.dll + Metadata.Core.dll.`);

    const spawnArgs = ['--config', opts.configPath];
    if (opts.projectPath && fs.existsSync(opts.projectPath)) {
        spawnArgs.push('--project', opts.projectPath);
    }

    const child = spawn(opts.exePath, spawnArgs, {
        stdio: ['pipe', 'pipe', 'pipe'],
    });

    let stderrTail = '';
    child.stderr.on('data', chunk => {
        stderrTail = (stderrTail + chunk.toString('utf8')).slice(-4000);
    });

    const pending = new Map();
    let stdoutBuf = '';
    child.stdout.on('data', chunk => {
        stdoutBuf += chunk.toString('utf8');
        let nl;
        while ((nl = stdoutBuf.indexOf('\n')) >= 0) {
            const line = stdoutBuf.slice(0, nl).trim();
            stdoutBuf = stdoutBuf.slice(nl + 1);
            if (!line) continue;
            try {
                const msg = JSON.parse(line);
                if (msg && msg.id !== undefined && pending.has(msg.id)) {
                    const resolve = pending.get(msg.id);
                    pending.delete(msg.id);
                    resolve(msg);
                }
            } catch (e) {
                console.error('Malformed JSON-RPC line from server:', line.slice(0, 200), e.message);
            }
        }
    });

    let nextId = 1;
    function rpc(method, params) {
        const id = nextId++;
        return new Promise((resolve, reject) => {
            pending.set(id, resolve);
            const payload = JSON.stringify({ jsonrpc: '2.0', id, method, params }) + '\n';
            child.stdin.write(payload, err => {
                if (err) {
                    pending.delete(id);
                    reject(err);
                }
            });
        });
    }

    async function callTool(name, args) {
        const res = await rpc('tools/call', { name, arguments: args || {} });
        if (res.error) {
            return { isError: true, text: `JSON-RPC error: ${JSON.stringify(res.error)}` };
        }
        const content = res.result?.content || [];
        const text = content.map(c => c.text || '').join('\n');
        return { isError: Boolean(res.result?.isError), text };
    }

    async function bridge(action, body) {
        const res = await rpc('xpp/bridge', { action, body: body || {} });
        return res.result;
    }

    let passed = 0;
    let failed = 0;
    function check(label, ok, detail) {
        if (ok) {
            passed++;
            console.log(`  PASS  ${label}`);
        } else {
            failed++;
            console.error(`  FAIL  ${label}${detail ? ` — ${String(detail).slice(0, 800)}` : ''}`);
        }
    }

    const cleanupStack = [];
    const killer = setTimeout(() => {
        console.error(`TIMEOUT after ${SUITE_TIMEOUT_MS}ms. Last stderr:\n${stderrTail}`);
        try { child.kill(); } catch { }
        process.exit(1);
    }, SUITE_TIMEOUT_MS);

    try {
        const initRes = await rpc('initialize', {
            protocolVersion: '2024-11-05',
            capabilities: {},
            clientInfo: { name: 'subobject-and-schema-sweep', version: '1.0.0' },
        });
        check('MCP initialize', Boolean(initRes?.result?.serverInfo), JSON.stringify(initRes));

        // =====================================================================
        // PART A: Exhaustive Live MCP xpp_get_object_type_schema Sweep
        // =====================================================================
        console.log('\n=== Part A: Exhaustive Live MCP xpp_get_object_type_schema Sweep ===');
        check('discovered all 540 canonical Ax* classes', canonicalAxClasses.length >= 540, `count=${canonicalAxClasses.length}`);

        const sweepQueue = [
            ...CANONICAL_78_TYPES.map(t => ({ kind: 'authorable78', name: t })),
            ...canonicalAxClasses.map(t => ({ kind: 'canonicalAx', name: t })),
            { kind: 'alias', name: 'AxTableStateMachine' },
        ];

        const t0 = Date.now();
        const BATCH_SIZE = 24;
        const schemaFailures = [];
        const contractFailures = [];
        const extFailures = [];
        const subObjectLeakFailures = [];
        let parsedSchemasCount = 0;
        let authorableContractsVerified = 0;
        let extensionContractsVerified = 0;
        let formAliasVerified = false;

        for (let i = 0; i < sweepQueue.length; i += BATCH_SIZE) {
            const slice = sweepQueue.slice(i, i + BATCH_SIZE);
            const responses = await Promise.all(
                slice.map(entry => callTool('xpp_get_object_type_schema', { objectType: entry.name }))
            );

            for (let j = 0; j < slice.length; j++) {
                const entry = slice[j];
                const res = responses[j];
                if (res.isError) {
                    schemaFailures.push(`${entry.name}: isError=true (${res.text.slice(0, 140)})`);
                    continue;
                }
                const rawJson = extractSchemaJsonFromToolText(res.text);
                if (!rawJson) {
                    schemaFailures.push(`${entry.name}: missing schema JSON block`);
                    continue;
                }
                let parsed;
                try {
                    parsed = JSON.parse(rawJson);
                } catch (err) {
                    schemaFailures.push(`${entry.name}: JSON parse failed (${err.message})`);
                    continue;
                }
                if (!parsed || typeof parsed !== 'object' || !parsed.$defs || !parsed.properties || !parsed.type) {
                    schemaFailures.push(`${entry.name}: missing root type/properties/$defs`);
                    continue;
                }
                parsedSchemasCount++;

                if (entry.kind === 'authorable78') {
                    const wc = parsed.writeContract;
                    if (!wc
                        || wc.canonicalObjectType !== entry.name
                        || !Array.isArray(wc.allowedCreateKeys) || wc.allowedCreateKeys.length === 0
                        || !Array.isArray(wc.allowedUpdateKeys) || wc.allowedUpdateKeys.length === 0
                        || typeof wc.propertyAliases !== 'object' || wc.propertyAliases === null) {
                        contractFailures.push(`${entry.name}: invalid writeContract (${JSON.stringify(wc)})`);
                    } else {
                        authorableContractsVerified++;
                        if (entry.name === 'AxForm' && wc.propertyAliases.Label === 'AxFormDesign') {
                            formAliasVerified = true;
                        }
                    }

                    if (CANONICAL_18_EXT_SET.has(entry.name)) {
                        if (!wc
                            || wc.isExtension !== true
                            || typeof wc.baseObjectType !== 'string' || !wc.baseObjectType
                            || !Array.isArray(wc.allowedPropertyModifications)) {
                            extFailures.push(`${entry.name}: invalid extension writeContract (${JSON.stringify(wc)})`);
                        } else {
                            extensionContractsVerified++;
                        }
                    } else if (wc && wc.isExtension !== false) {
                        contractFailures.push(`${entry.name}: expected isExtension===false, got ${wc.isExtension}`);
                    }
                } else if (entry.kind === 'canonicalAx') {
                    const isAuthorableOrSubtype = CANONICAL_78_SET.has(entry.name) || AUTHORABLE_CONCRETE_ROOT_SUBTYPES.has(entry.name);
                    if (!isAuthorableOrSubtype && parsed.writeContract !== undefined) {
                        subObjectLeakFailures.push(`${entry.name}: unexpected writeContract on non-authorable sub-object`);
                    }
                }
            }
        }

        const elapsedMs = Date.now() - t0;
        console.log(`  Completed ${sweepQueue.length} live MCP xpp_get_object_type_schema calls in ${(elapsedMs / 1000).toFixed(2)}s.`);

        check(
            `all ${sweepQueue.length} MCP xpp_get_object_type_schema calls succeeded with valid JSON (${parsedSchemasCount}/${sweepQueue.length})`,
            schemaFailures.length === 0 && parsedSchemasCount === sweepQueue.length,
            schemaFailures.slice(0, 10).join('; ')
        );
        check(
            `all 78 authorable types include writeContract.allowedCreateKeys & allowedUpdateKeys (${authorableContractsVerified}/78)`,
            contractFailures.length === 0 && authorableContractsVerified === 78,
            contractFailures.slice(0, 10).join('; ')
        );
        check(
            `all 18 extension types include writeContract.isExtension === true, baseObjectType & allowedPropertyModifications (${extensionContractsVerified}/18)`,
            extFailures.length === 0 && extensionContractsVerified === 18,
            extFailures.slice(0, 10).join('; ')
        );
        check(
            'AxForm writeContract.propertyAliases maps Label -> AxFormDesign',
            formAliasVerified,
            'Label -> AxFormDesign missing on AxForm'
        );
        check(
            'non-authorable sub-object CLR schemas omit writeContract while returning full $defs/oneOf/properties',
            subObjectLeakFailures.length === 0,
            subObjectLeakFailures.slice(0, 10).join('; ')
        );

        if (opts.schemaOnly) {
            return;
        }

        // =====================================================================
        // PART B: Compile Remaining Concrete Sub-Object Variations with xppc.exe
        // =====================================================================
        console.log('\n=== Part B: Sub-Object Variations Authoring & xppc.exe Compilation ===');

        async function createAndTrack(label, args) {
            const res = await callTool('xpp_create_object', { modelName: MODEL, ...args });
            const ok = !res.isError;
            if (ok) {
                cleanupStack.push({ objectType: args.objectType, objectName: args.objectName });
            }
            check(label, ok, res.text);
            return ok;
        }

        // Pre-clean any leftover XvsSub* objects from an interrupted run.
        const preCleanOrder = [
            ['AxFormPart', 'XvsSubFormPart'],
            ['AxMenuItemDisplay', 'XvsSubFormMenuItem'],
            ['AxForm', 'XvsSubControlsForm'],
            ['AxReport', 'XvsSubRegionsReport'],
            ['AxReportPieDoughnutChartStyleTemplate', 'XvsSubPieChartStyle'],
            ['AxQuery', 'XvsSubReportQuery'],
            ['AxDataEntityView', 'XvsSubEntity'],
            ['AxTable', 'XvsSubEntityStaging'],
            ['AxView', 'XvsSubView'],
            ['AxTable', 'XvsSubStateTable'],
            ['AxEnum', 'XvsSubStateEnum'],
        ];
        for (const [ot, on] of preCleanOrder) {
            await bridge('delete_object', { objectType: ot, objectName: on });
        }

        // Helper Enum for StateMachine, View ComputedEnum, Entity UnmappedFieldEnum, RadioButton & ListBox:
        await createAndTrack('create AxEnum XvsSubStateEnum', {
            objectType: 'AxEnum',
            objectName: 'XvsSubStateEnum',
            properties: { Label: '@SYS1234', Help: '@SYS1234', IsExtensible: 'false', UseEnumValue: 'Yes' },
            enumValues: [
                { name: 'Draft', label: '@SYS1234', value: 0 },
                { name: 'Submitted', label: '@SYS1234', value: 1 },
                { name: 'Approved', label: '@SYS1234', value: 2 },
            ],
        });

        // 5. AxTable (XvsSubStateTable): AxStateMachine (states + transitions on enum field) + AxTableFullTextIndex
        await createAndTrack('create AxTable XvsSubStateTable (AxStateMachine + AxTableFullTextIndex)', {
            objectType: 'AxTable',
            objectName: 'XvsSubStateTable',
            declaration: 'public class XvsSubStateTable extends common\n{\n}',
            typedMetadata: {
                Label: '@SYS1234',
                DeveloperDocumentation: '@SYS1234',
                TableGroup: 'Main',
                TableType: 'Regular',
                CacheLookup: 'FoundAndEmpty',
                PrimaryIndex: 'RecordCodeIdx',
                ClusteredIndex: 'RecordCodeIdx',
                ReplacementKey: 'RecordCodeIdx',
                TitleField1: 'RecordCode',
                TitleField2: 'Description',
                Fields: [
                    { $type: 'AxTableFieldString', Name: 'RecordCode', StringSize: 20, Mandatory: 'Yes', AllowEdit: 'No', Label: '@SYS1234' },
                    { $type: 'AxTableFieldString', Name: 'Description', ExtendedDataType: 'Description' },
                    { $type: 'AxTableFieldEnum', Name: 'WorkflowState', EnumType: 'XvsSubStateEnum', Label: '@SYS1234' },
                    { $type: 'AxTableFieldInt', Name: 'QtyCount', Label: '@SYS1234' },
                    { $type: 'AxTableFieldInt64', Name: 'LedgerDimension', ExtendedDataType: 'DimensionDynamicAccount' },
                    { $type: 'AxTableFieldReal', Name: 'AmountVal', ExtendedDataType: 'AmountMST' },
                    { $type: 'AxTableFieldDate', Name: 'TransDateVal', ExtendedDataType: 'TransDate' },
                    { $type: 'AxTableFieldUtcDateTime', Name: 'StampUtc', Label: '@SYS1234' },
                    { $type: 'AxTableFieldTime', Name: 'TimeOfDayVal', Label: '@SYS1234' },
                    { $type: 'AxTableFieldGuid', Name: 'CorrelationGuid', Label: '@SYS1234' },
                    { $type: 'AxTableFieldContainer', Name: 'PayloadBlob', Label: '@SYS1234' },
                    { $type: 'AxTableFieldString', Name: 'CustGroupId', ExtendedDataType: 'CustGroupId' },
                ],
                Indexes: [
                    {
                        Name: 'RecordCodeIdx',
                        AllowDuplicates: 'No',
                        AlternateKey: 'Yes',
                        Fields: [{ Name: 'RecordCode', DataField: 'RecordCode' }],
                    },
                ],
                FullTextIndexes: [
                    {
                        Name: 'XvsSubFullTextIdx',
                        ChangeTracking: 'Auto',
                        Fields: [
                            { Name: 'Description', DataField: 'Description' },
                        ],
                    },
                ],
                StateMachines: [
                    {
                        Name: 'XvsSubWorkflowStateMachine',
                        DataField: 'WorkflowState',
                        Label: '@SYS1234',
                        Description: 'State machine covering Initial, Intermediate, and Final states',
                        States: [
                            {
                                Name: 'Draft',
                                StateKind: 'Initial',
                                EnumValue: 0,
                                Label: '@SYS1234',
                                Transitions: [
                                    { Name: 'SubmitTransition', TransitionToState: 'Submitted', Label: '@SYS1234' },
                                ],
                            },
                            {
                                Name: 'Submitted',
                                StateKind: 'Intermediate',
                                EnumValue: 1,
                                Label: '@SYS1234',
                                Transitions: [
                                    { Name: 'ApproveTransition', TransitionToState: 'Approved', Label: '@SYS1234' },
                                ],
                            },
                            {
                                Name: 'Approved',
                                StateKind: 'Final',
                                EnumValue: 2,
                                Label: '@SYS1234',
                                Transitions: [],
                            },
                        ],
                    },
                ],
                Relations: [
                    {
                        Name: 'CustGroupRel',
                        RelatedTable: 'CustGroup',
                        Cardinality: 'ZeroMore',
                        RelatedTableCardinality: 'ZeroOne',
                        RelationshipType: 'Association',
                        Constraints: [
                            { $type: 'AxTableRelationConstraintField', Name: 'CustGroupId', Field: 'CustGroupId', RelatedField: 'CustGroup' },
                        ],
                    },
                    {
                        Name: 'LedgerDimensionRel',
                        RelatedTable: 'DimensionAttributeValueCombination',
                        Cardinality: 'ZeroMore',
                        RelatedTableCardinality: 'ZeroOne',
                        RelationshipType: 'Association',
                        Constraints: [
                            { $type: 'AxTableRelationConstraintField', Name: 'LedgerDimension', Field: 'LedgerDimension', RelatedField: 'RecId' },
                        ],
                    },
                ],
                FieldGroups: [
                    { Name: 'AutoReport', Fields: [{ Name: 'RecordCode', DataField: 'RecordCode' }, { Name: 'Description', DataField: 'Description' }] },
                    { Name: 'AutoLookup', Fields: [{ Name: 'RecordCode', DataField: 'RecordCode' }] },
                    { Name: 'AutoIdentification', AutoPopulate: 'Yes', Fields: [] },
                    { Name: 'AutoSummary', Fields: [] },
                    { Name: 'AutoBrowse', Fields: [] },
                    { Name: 'Overview', Label: '@SYS1234', Fields: [{ Name: 'RecordCode', DataField: 'RecordCode' }, { Name: 'WorkflowState', DataField: 'WorkflowState' }] },
                ],
            },
        });

        // 1. AxView (XvsSubView): All 8 concrete AxViewField leaf subtypes (Bound + 7 Computed*)
        await createAndTrack('create AxView XvsSubView (all 8 concrete AxViewField leaf subtypes)', {
            objectType: 'AxView',
            objectName: 'XvsSubView',
            declaration: 'public class XvsSubView extends common\n{\n}',
            methods: [
                "public static str compStrSql()\n{\n    return SysComputedColumn::returnLiteral('SUB');\n}",
                'public static str compIntSql()\n{\n    return SysComputedColumn::returnLiteral(42);\n}',
                'public static str compInt64Sql()\n{\n    return SysComputedColumn::returnLiteral(100);\n}',
                'public static str compRealSql()\n{\n    return SysComputedColumn::returnLiteral(12.5);\n}',
                'public static str compEnumSql()\n{\n    return SysComputedColumn::returnLiteral(0);\n}',
                'public static str compDateSql()\n{\n    return SysComputedColumn::returnLiteral(mkDate(1, 1, 2026));\n}',
                'public static str compUtcDtSql()\n{\n    return SysComputedColumn::returnLiteral(DateTimeUtil::minValue());\n}',
            ],
            typedMetadata: {
                Label: '@SYS1234',
                DeveloperDocumentation: '@SYS1234',
                TitleField1: 'RecordCode',
                TitleField2: 'CompStr',
                ViewMetadata: {
                    Name: 'Metadata',
                    DataSources: [
                        {
                            $type: 'AxQuerySimpleRootDataSource',
                            Name: 'XvsSubStateTable',
                            Table: 'XvsSubStateTable',
                            DynamicFields: 'Yes',
                        },
                    ],
                },
                Fields: [
                    { $type: 'AxViewFieldBound', Name: 'RecordCode', DataSource: 'XvsSubStateTable', DataField: 'RecordCode' },
                    { $type: 'AxViewFieldComputedString', Name: 'CompStr', ViewMethod: 'compStrSql', StringSize: 20 },
                    { $type: 'AxViewFieldComputedInt', Name: 'CompInt', ViewMethod: 'compIntSql' },
                    { $type: 'AxViewFieldComputedInt64', Name: 'CompInt64', ViewMethod: 'compInt64Sql' },
                    { $type: 'AxViewFieldComputedReal', Name: 'CompReal', ViewMethod: 'compRealSql' },
                    { $type: 'AxViewFieldComputedEnum', Name: 'CompEnum', ViewMethod: 'compEnumSql', EnumType: 'XvsSubStateEnum' },
                    { $type: 'AxViewFieldComputedDate', Name: 'CompDate', ViewMethod: 'compDateSql' },
                    { $type: 'AxViewFieldComputedUtcDateTime', Name: 'CompUtcDt', ViewMethod: 'compUtcDtSql' },
                ],
                FieldGroups: [
                    { Name: 'AutoReport', Fields: [{ Name: 'RecordCode', DataField: 'RecordCode' }, { Name: 'CompStr', DataField: 'CompStr' }] },
                    { Name: 'AutoLookup', Fields: [] },
                    { Name: 'AutoIdentification', AutoPopulate: 'Yes', Fields: [] },
                    { Name: 'AutoSummary', Fields: [] },
                    { Name: 'AutoBrowse', Fields: [] },
                ],
            },
        });

        // 2. AxDataEntityView (XvsSubEntity + XvsSubEntityStaging): All 10 AxDataEntityViewUnmappedField* subtypes (virtual + computed)
        await createAndTrack('create AxTable XvsSubEntityStaging', {
            objectType: 'AxTable',
            objectName: 'XvsSubEntityStaging',
            properties: {
                Label: '@SYS1234',
                TableGroup: 'Staging',
                TableType: 'Regular',
                SaveDataPerCompany: 'No',
                PrimaryIndex: 'StagingIdx',
                ClusteredIndex: 'StagingIdx',
                ReplacementKey: 'StagingIdx',
                TitleField1: 'RecordCode',
                DeveloperDocumentation: '@DMF:StagingDeveloperDocumentation',
            },
            fields: [
                { name: 'DefinitionGroup', fieldType: 'String', extendedDataType: 'DMFDefinitionGroupName' },
                { name: 'ExecutionId', fieldType: 'String', extendedDataType: 'DMFExecutionId' },
                { name: 'IsSelected', fieldType: 'Enum', extendedDataType: 'DMFIsSelected' },
                { name: 'TransferStatus', fieldType: 'Enum', enumType: 'DMFTransferStatus' },
                { name: 'RowId', fieldType: 'Int' },
                { name: 'ParentRowId', fieldType: 'Int' },
                { name: 'RecordCode', fieldType: 'String', stringSize: 20 },
                { name: 'VirtStr', fieldType: 'String', stringSize: 30 },
                { name: 'VirtInt', fieldType: 'Int' },
                { name: 'VirtInt64', fieldType: 'Int64' },
                { name: 'VirtReal', fieldType: 'Real' },
                { name: 'VirtEnum', fieldType: 'Enum', enumType: 'XvsSubStateEnum' },
                { name: 'VirtDate', fieldType: 'Date' },
                { name: 'VirtUtcDt', fieldType: 'DateTime' },
                { name: 'VirtTime', fieldType: 'Time' },
                { name: 'VirtGuid', fieldType: 'Guid' },
                { name: 'VirtContainer', fieldType: 'Container' },
                { name: 'CompStr', fieldType: 'String', stringSize: 30 },
                { name: 'CompInt', fieldType: 'Int' },
                { name: 'CompInt64', fieldType: 'Int64' },
                { name: 'CompReal', fieldType: 'Real' },
                { name: 'CompEnum', fieldType: 'Enum', enumType: 'XvsSubStateEnum' },
                { name: 'CompDate', fieldType: 'Date' },
                { name: 'CompUtcDt', fieldType: 'DateTime' },
                { name: 'CompTime', fieldType: 'Time' },
                { name: 'CompGuid', fieldType: 'Guid' },
            ],
            indexes: [
                {
                    name: 'StagingIdx',
                    allowDuplicates: false,
                    alternateKey: true,
                    fields: ['DefinitionGroup', 'ExecutionId', 'RecordCode'],
                },
            ],
        });

        await createAndTrack('create AxDataEntityView XvsSubEntity (all 10 UnmappedField* subtypes: virtual + computed)', {
            objectType: 'AxDataEntityView',
            objectName: 'XvsSubEntity',
            declaration: 'public class XvsSubEntity extends common\n{\n}',
            methods: [
                "public static str compStrSql()\n{\n    return SysComputedColumn::returnLiteral('ENT');\n}",
                'public static str compIntSql()\n{\n    return SysComputedColumn::returnLiteral(7);\n}',
                'public static str compInt64Sql()\n{\n    return SysComputedColumn::returnLiteral(77);\n}',
                'public static str compRealSql()\n{\n    return SysComputedColumn::returnLiteral(3.25);\n}',
                'public static str compEnumSql()\n{\n    return SysComputedColumn::returnLiteral(0);\n}',
                'public static str compDateSql()\n{\n    return SysComputedColumn::returnLiteral(mkDate(1, 1, 2026));\n}',
                'public static str compUtcDtSql()\n{\n    return SysComputedColumn::returnLiteral(DateTimeUtil::minValue());\n}',
                'public static str compTimeSql()\n{\n    return SysComputedColumn::returnLiteral(3600);\n}',
                'public static str compGuidSql()\n{\n    return SysComputedColumn::returnLiteral(emptyGuid());\n}',
                "public static str compContainerSql()\n{\n    return SysComputedColumn::returnLiteral('');\n}",
            ],
            typedMetadata: {
                Label: '@SYS1234',
                DeveloperDocumentation: '@SYS1234',
                PublicEntityName: 'XvsSubEntityRecord',
                PublicCollectionName: 'XvsSubEntityRecords',
                IsPublic: 'Yes',
                DataManagementEnabled: 'Yes',
                DataManagementStagingTable: 'XvsSubEntityStaging',
                EntityCategory: 'Master',
                PrimaryCompanyContext: 'DataAreaId',
                PrimaryKey: 'EntityKey',
                ViewMetadata: {
                    Name: 'Metadata',
                    DataSources: [
                        {
                            $type: 'AxQuerySimpleRootDataSource',
                            Name: 'XvsSubStateTable',
                            Table: 'XvsSubStateTable',
                            DynamicFields: 'Yes',
                        },
                    ],
                },
                Fields: [
                    { $type: 'AxDataEntityViewMappedField', Name: 'RecordCode', DataSource: 'XvsSubStateTable', DataField: 'RecordCode' },
                    // All 10 concrete UnmappedField* subtypes with IsComputedField: 'No' (virtual):
                    { $type: 'AxDataEntityViewUnmappedFieldString', Name: 'VirtStr', IsComputedField: 'No', StringSize: 30 },
                    { $type: 'AxDataEntityViewUnmappedFieldInt', Name: 'VirtInt', IsComputedField: 'No' },
                    { $type: 'AxDataEntityViewUnmappedFieldInt64', Name: 'VirtInt64', IsComputedField: 'No' },
                    { $type: 'AxDataEntityViewUnmappedFieldReal', Name: 'VirtReal', IsComputedField: 'No' },
                    { $type: 'AxDataEntityViewUnmappedFieldEnum', Name: 'VirtEnum', IsComputedField: 'No', EnumType: 'XvsSubStateEnum' },
                    { $type: 'AxDataEntityViewUnmappedFieldDate', Name: 'VirtDate', IsComputedField: 'No' },
                    { $type: 'AxDataEntityViewUnmappedFieldUtcDateTime', Name: 'VirtUtcDt', IsComputedField: 'No' },
                    { $type: 'AxDataEntityViewUnmappedFieldTime', Name: 'VirtTime', IsComputedField: 'No' },
                    { $type: 'AxDataEntityViewUnmappedFieldGuid', Name: 'VirtGuid', IsComputedField: 'No' },
                    { $type: 'AxDataEntityViewUnmappedFieldContainer', Name: 'VirtContainer', IsComputedField: 'No', AccessModifier: 'Internal' },
                    // Computed IsComputedField: 'Yes' backed by static entity methods:
                    { $type: 'AxDataEntityViewUnmappedFieldString', Name: 'CompStr', IsComputedField: 'Yes', ComputedFieldMethod: 'compStrSql', StringSize: 30 },
                    { $type: 'AxDataEntityViewUnmappedFieldInt', Name: 'CompInt', IsComputedField: 'Yes', ComputedFieldMethod: 'compIntSql' },
                    { $type: 'AxDataEntityViewUnmappedFieldInt64', Name: 'CompInt64', IsComputedField: 'Yes', ComputedFieldMethod: 'compInt64Sql' },
                    { $type: 'AxDataEntityViewUnmappedFieldReal', Name: 'CompReal', IsComputedField: 'Yes', ComputedFieldMethod: 'compRealSql' },
                    { $type: 'AxDataEntityViewUnmappedFieldEnum', Name: 'CompEnum', IsComputedField: 'Yes', ComputedFieldMethod: 'compEnumSql', EnumType: 'XvsSubStateEnum' },
                    { $type: 'AxDataEntityViewUnmappedFieldDate', Name: 'CompDate', IsComputedField: 'Yes', ComputedFieldMethod: 'compDateSql' },
                    { $type: 'AxDataEntityViewUnmappedFieldUtcDateTime', Name: 'CompUtcDt', IsComputedField: 'Yes', ComputedFieldMethod: 'compUtcDtSql' },
                    { $type: 'AxDataEntityViewUnmappedFieldTime', Name: 'CompTime', IsComputedField: 'Yes', ComputedFieldMethod: 'compTimeSql' },
                    { $type: 'AxDataEntityViewUnmappedFieldGuid', Name: 'CompGuid', IsComputedField: 'Yes', ComputedFieldMethod: 'compGuidSql' },
                    { $type: 'AxDataEntityViewUnmappedFieldContainer', Name: 'CompContainer', IsComputedField: 'Yes', ComputedFieldMethod: 'compContainerSql', AccessModifier: 'Internal' },
                ],
                Keys: [
                    {
                        Name: 'EntityKey',
                        Fields: [{ Name: 'RecordCode', DataField: 'RecordCode' }],
                    },
                ],
            },
        });

        // 3. AxForm (XvsSubControlsForm, Pattern: 'Custom'): Exercise ALL 38 instantiable concrete AxFormControl classes + Parts
        await createAndTrack('create AxForm XvsSubControlsForm (all 38 instantiable concrete AxFormControl classes)', {
            objectType: 'AxForm',
            objectName: 'XvsSubControlsForm',
            declaration: 'public class XvsSubControlsForm extends FormRun\n{\n}',
            typedMetadata: {
                DataSources: [
                    {
                        $type: 'AxFormDataSourceRoot',
                        Name: 'XvsSubStateTable',
                        Table: 'XvsSubStateTable',
                        InsertIfEmpty: 'No',
                    },
                ],
                Parts: [
                    {
                        Name: 'CustGroupFormPartRef',
                        MenuItemName: 'CustGroup',
                        RunMode: 'Local',
                    },
                ],
                Design: {
                    Caption: '@SYS1234',
                    Pattern: 'Custom',
                    TitleDataSource: 'XvsSubStateTable',
                    Controls: [
                        {
                            $type: 'AxFormActionPaneControl',
                            Name: 'SubActionPane',
                            Controls: [
                                {
                                    $type: 'AxFormActionPaneTabControl',
                                    Name: 'SubActionPaneTab',
                                    Caption: '@SYS1234',
                                    Controls: [
                                        {
                                            $type: 'AxFormButtonGroupControl',
                                            Name: 'SubButtonGroup',
                                            Caption: '@SYS1234',
                                            Controls: [
                                                { $type: 'AxFormButtonControl', Name: 'SubPlainButton', Text: '@SYS1234' },
                                                { $type: 'AxFormButtonSeparatorControl', Name: 'SubBtnSeparator' },
                                                { $type: 'AxFormCommandButtonControl', Name: 'SubCmdButton', Command: 'Refresh' },
                                                { $type: 'AxFormMenuFunctionButtonControl', Name: 'SubMenuFuncButton', MenuItemName: 'CustGroup', MenuItemType: 'Display' },
                                                { $type: 'AxFormDropDialogButtonControl', Name: 'SubDropDialogButton', MenuItemName: 'CustGroup' },
                                                {
                                                    $type: 'AxFormMenuButtonControl',
                                                    Name: 'SubMenuButton',
                                                    Text: '@SYS1234',
                                                    Controls: [
                                                        { $type: 'AxFormButtonControl', Name: 'SubNestedButton', Text: '@SYS1234' },
                                                        { $type: 'AxFormButtonSeparatorControl', Name: 'SubNestedSeparator' },
                                                    ],
                                                },
                                            ],
                                        },
                                    ],
                                },
                            ],
                        },
                        {
                            $type: 'AxFormGroupControl',
                            Name: 'SubFilterAndWidgetsGroup',
                            Caption: '@SYS1234',
                            Controls: [
                                {
                                    $type: 'AxFormControl',
                                    Name: 'SubQuickFilterCustom',
                                    Type: 'Custom',
                                    FormControlExtension: {
                                        Name: 'QuickFilterControl',
                                        ExtensionProperties: [
                                            { Name: 'targetControlName', Type: 'String', Value: 'SubMainGrid' },
                                            { Name: 'defaultColumnName', Type: 'String', Value: 'Grid_RecordCode' },
                                        ],
                                    },
                                },
                                { $type: 'AxFormStaticTextControl', Name: 'SubStaticText', Text: '@SYS1234' },
                                { $type: 'AxFormRadioButtonControl', Name: 'SubRadioButton', DataSource: 'XvsSubStateTable', DataField: 'WorkflowState' },
                                { $type: 'AxFormListBoxControl', Name: 'SubListBox', DataSource: 'XvsSubStateTable', DataField: 'WorkflowState' },
                                { $type: 'AxFormListViewControl', Name: 'SubListView' },
                                { $type: 'AxFormTreeControl', Name: 'SubTree' },
                                { $type: 'AxFormProgressControl', Name: 'SubProgress', RangeLo: 0, RangeHi: 100, Pos: 25 },
                                { $type: 'AxFormImageControl', Name: 'SubImage', NormalImage: 'Add' },
                                { $type: 'AxFormHTMLControl', Name: 'SubHtml' },
                                {
                                    $type: 'AxFormSegmentedEntryControl',
                                    Name: 'SubSegmentedEntry',
                                    AutoDeclaration: 'Yes',
                                    DataSource: 'XvsSubStateTable',
                                    ReferenceField: 'LedgerDimension',
                                    FormControlExtension: {
                                        Name: 'SegmentedEntryControl',
                                        ExtensionProperties: [
                                            { Name: 'parmControllerClassName', Type: 'String', Value: 'DimensionDynamicAccountController' },
                                            { Name: 'parmAccountTypeEnumName', Type: 'String', Value: 'AccountType' },
                                            { Name: 'parmIsDefaultAccount', Type: 'Enum', TypeName: 'boolean', Value: 'False' },
                                        ],
                                    },
                                },
                                {
                                    $type: 'AxFormTableControl',
                                    Name: 'SubTableControl',
                                    Columns: 2,
                                    Rows: 2,
                                    Controls: [
                                        { $type: 'AxFormStringControl', Name: 'TblCellString', Label: '@SYS1234' },
                                        { $type: 'AxFormIntegerControl', Name: 'TblCellInt', Label: '@SYS1234' },
                                    ],
                                },
                                {
                                    $type: 'AxFormManagedHostControl',
                                    Name: 'SubManagedHost',
                                    AssemblyName: 'System.Windows.Forms',
                                    TypeName: 'System.Windows.Forms.Panel',
                                },
                                {
                                    $type: 'AxFormActiveXControl',
                                    Name: 'SubActiveX',
                                    ClassName: '{8856F961-340A-11D0-A96B-00C04FD705A2}',
                                },
                                {
                                    $type: 'AxFormAnimateControl',
                                    Name: 'SubAnimate',
                                },
                            ],
                        },
                        {
                            $type: 'AxFormTabControl',
                            Name: 'SubMainTab',
                            Controls: [
                                {
                                    $type: 'AxFormTabPageControl',
                                    Name: 'SubGridTabPage',
                                    Caption: '@SYS1234',
                                    Controls: [
                                        {
                                            $type: 'AxFormGridControl',
                                            Name: 'SubMainGrid',
                                            DataSource: 'XvsSubStateTable',
                                            Controls: [
                                                { $type: 'AxFormStringControl', Name: 'Grid_RecordCode', DataSource: 'XvsSubStateTable', DataField: 'RecordCode' },
                                                { $type: 'AxFormIntegerControl', Name: 'Grid_QtyCount', DataSource: 'XvsSubStateTable', DataField: 'QtyCount' },
                                                { $type: 'AxFormInt64Control', Name: 'Grid_RecId', DataSource: 'XvsSubStateTable', DataField: 'RecId' },
                                                { $type: 'AxFormRealControl', Name: 'Grid_AmountVal', DataSource: 'XvsSubStateTable', DataField: 'AmountVal' },
                                                { $type: 'AxFormComboBoxControl', Name: 'Grid_WorkflowState', DataSource: 'XvsSubStateTable', DataField: 'WorkflowState' },
                                                { $type: 'AxFormCheckBoxControl', Name: 'Grid_CheckBox', Label: '@SYS1234' },
                                                { $type: 'AxFormDateControl', Name: 'Grid_TransDateVal', DataSource: 'XvsSubStateTable', DataField: 'TransDateVal' },
                                                { $type: 'AxFormDateTimeControl', Name: 'Grid_StampUtc', DataSource: 'XvsSubStateTable', DataField: 'StampUtc' },
                                                { $type: 'AxFormTimeControl', Name: 'Grid_TimeOfDayVal', DataSource: 'XvsSubStateTable', DataField: 'TimeOfDayVal' },
                                                { $type: 'AxFormGuidControl', Name: 'Grid_CorrelationGuid', DataSource: 'XvsSubStateTable', DataField: 'CorrelationGuid' },
                                                { $type: 'AxFormReferenceGroupControl', Name: 'Grid_RefGroup', DataSource: 'XvsSubStateTable', ReferenceField: 'LedgerDimension' },
                                            ],
                                        },
                                    ],
                                },
                            ],
                        },
                    ],
                },
            },
        });

        await createAndTrack('create AxMenuItemDisplay XvsSubFormMenuItem', {
            objectType: 'AxMenuItemDisplay',
            objectName: 'XvsSubFormMenuItem',
            properties: {
                Label: '@SYS1234',
                HelpText: '@SYS1234',
                ObjectType: 'Form',
                Object: 'XvsSubControlsForm',
            },
        });

        await createAndTrack('create AxFormPart XvsSubFormPart', {
            objectType: 'AxFormPart',
            objectName: 'XvsSubFormPart',
            properties: {
                Caption: '@SYS1234',
                Form: 'XvsSubControlsForm',
            },
        });

        // 4. AxReport (XvsSubRegionsReport): AxReportAutoDesign with AxReportTable, AxReportList, AxReportMatrix, AxReportXYChart, AxReportPieDoughnutChart
        await createAndTrack('create AxQuery XvsSubReportQuery', {
            objectType: 'AxQuery',
            objectName: 'XvsSubReportQuery',
            dataSources: [
                {
                    name: 'XvsSubStateTable',
                    table: 'XvsSubStateTable',
                    dynamicFields: false,
                    fields: ['RecordCode', 'Description', 'WorkflowState', 'QtyCount', 'AmountVal'],
                },
            ],
        });

        await createAndTrack('create AxReportPieDoughnutChartStyleTemplate XvsSubPieChartStyle', {
            objectType: 'AxReportPieDoughnutChartStyleTemplate',
            objectName: 'XvsSubPieChartStyle',
            typedMetadata: {
                Palette: 'BrightPastel',
            },
        });

        const reportSysParams = ['AX_PartitionKey', 'AX_CompanyName', 'AX_UserContext', 'AX_RenderingCulture', 'AX_ReportContext'];
        await createAndTrack('create AxReport XvsSubRegionsReport (Table + List + Matrix + XYChart + PieDoughnutChart with Groupings/Sortings/Filters)', {
            objectType: 'AxReport',
            objectName: 'XvsSubRegionsReport',
            typedMetadata: {
                DataSets: [
                    {
                        Name: 'XvsSubDS',
                        DataSourceType: 'Query',
                        Query: 'SELECT * FROM XvsSubReportQuery',
                        DefaultLayout: 'Table',
                        DynamicFilters: false,
                        Fields: [
                            { Name: 'RecordCode', Alias: 'XvsSubStateTable.1.RecordCode', DataType: 'System.String', FieldType: 'Data' },
                            { Name: 'Description', Alias: 'XvsSubStateTable.1.Description', DataType: 'System.String', FieldType: 'Data' },
                            { Name: 'WorkflowState', Alias: 'XvsSubStateTable.1.WorkflowState', DataType: 'System.String', FieldType: 'Data' },
                            { Name: 'QtyCount', Alias: 'XvsSubStateTable.1.QtyCount', DataType: 'System.Int32', FieldType: 'Data' },
                            { Name: 'AmountVal', Alias: 'XvsSubStateTable.1.AmountVal', DataType: 'System.Double', FieldType: 'Data' },
                        ],
                        Parameters: reportSysParams.map(p => ({
                            Name: p,
                            Alias: p,
                            DataType: 'System.String',
                            Parameter: p,
                        })),
                    },
                ],
                DefaultParameterGroup: {
                    Name: 'Parameters',
                    ReportParameterBases: reportSysParams.map(p => ({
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
                        Name: 'AutoRegionsDesign',
                        Title: '=Labels!@SYS1234',
                        LayoutTemplate: 'ReportLayoutStyleTemplate',
                        PageSize: { Width: '8.5in', Height: '11in' },
                        InteractiveSize: { Width: '8.5in', Height: '11in' },
                        Margin: { Left: '0.5in', Right: '0.5in', Top: '0.5in', Bottom: '0.5in' },
                        DataRegions: [
                            {
                                $type: 'AxReportTable',
                                Name: 'SubTableRegion',
                                DataSet: 'XvsSubDS',
                                StyleTemplate: 'TableStyleTemplate',
                                Filters: [
                                    { Name: 'TblFilter', Expression: '=Fields!RecordCode.Value', Operator: 'NotEquals', Value: 'NONE' },
                                ],
                                Groupings: [
                                    {
                                        Name: 'TblStateGroup',
                                        Label: '=Labels!@SYS1234',
                                        GroupOn: [{ Name: 'TblStateGroupOn', Expression: '=Fields!WorkflowState.Value' }],
                                        Sortings: [{ Name: 'TblStateSort', Expression: '=Fields!WorkflowState.Value', SortOrder: 'Ascending' }],
                                        Filters: [{ Name: 'TblGrpFilter', Expression: '=Fields!WorkflowState.Value', Operator: 'NotEquals', Value: 'NONE' }],
                                    },
                                ],
                                Sorting: [
                                    { Name: 'TblDetailSort', Expression: '=Fields!RecordCode.Value', SortOrder: 'Ascending' },
                                ],
                                Data: {
                                    Name: 'Data',
                                    DetailData: [
                                        { $type: 'AxReportTableDetailData', Name: 'RecordCode', Expression: '=Fields!RecordCode.Value' },
                                        { $type: 'AxReportTableDetailData', Name: 'Description', Expression: '=Fields!Description.Value' },
                                        { $type: 'AxReportTableDetailData', Name: 'AmountVal', Expression: '=Fields!AmountVal.Value' },
                                    ],
                                },
                            },
                            {
                                $type: 'AxReportList',
                                Name: 'SubListRegion',
                                DataSet: 'XvsSubDS',
                                StyleTemplate: 'ListStyleTemplate',
                                Filters: [
                                    { Name: 'LstFilter', Expression: '=Fields!RecordCode.Value', Operator: 'NotEquals', Value: 'NONE' },
                                ],
                                Groupings: [
                                    {
                                        Name: 'LstStateGroup',
                                        Label: '=Labels!@SYS1234',
                                        GroupOn: [{ Name: 'LstStateGroupOn', Expression: '=Fields!WorkflowState.Value' }],
                                        Sortings: [{ Name: 'LstStateSort', Expression: '=Fields!WorkflowState.Value', SortOrder: 'Ascending' }],
                                    },
                                ],
                                Sorting: [
                                    { Name: 'LstDetailSort', Expression: '=Fields!RecordCode.Value', SortOrder: 'Ascending' },
                                ],
                                Data: {
                                    Name: 'Data',
                                    Fields: [
                                        { $type: 'AxReportListFieldData', Name: 'RecordCode', Expression: '=Fields!RecordCode.Value' },
                                        { $type: 'AxReportListFieldData', Name: 'Description', Expression: '=Fields!Description.Value' },
                                    ],
                                },
                            },
                            {
                                $type: 'AxReportMatrix',
                                Name: 'SubMatrixRegion',
                                DataSet: 'XvsSubDS',
                                StyleTemplate: 'MatrixStyleTemplate',
                                Filters: [
                                    { Name: 'MtxFilter', Expression: '=Fields!RecordCode.Value', Operator: 'NotEquals', Value: 'NONE' },
                                ],
                                RowGroupings: [
                                    {
                                        Name: 'MtxRowGroup',
                                        Label: '=Labels!@SYS1234',
                                        GroupOn: [{ Name: 'MtxRowGroupOn', Expression: '=Fields!RecordCode.Value' }],
                                        Sortings: [{ Name: 'MtxRowSort', Expression: '=Fields!RecordCode.Value', SortOrder: 'Ascending' }],
                                    },
                                ],
                                ColumnGroupings: [
                                    {
                                        Name: 'MtxColGroup',
                                        Label: '=Labels!@SYS1234',
                                        GroupOn: [{ Name: 'MtxColGroupOn', Expression: '=Fields!WorkflowState.Value' }],
                                        Sortings: [{ Name: 'MtxColSort', Expression: '=Fields!WorkflowState.Value', SortOrder: 'Ascending' }],
                                    },
                                ],
                                Data: [
                                    { $type: 'AxReportMatrixData', Name: 'TotalAmount', Expression: '=Sum(Fields!AmountVal.Value)' },
                                ],
                            },
                            {
                                $type: 'AxReportXYChart',
                                Name: 'SubXYChartRegion',
                                DataSet: 'XvsSubDS',
                                StyleTemplate: 'ColumnChartStyleTemplate',
                                ChartType: 'Column',
                                Filters: [
                                    { Name: 'XYChartFilter', Expression: '=Fields!RecordCode.Value', Operator: 'NotEquals', Value: 'NONE' },
                                ],
                                Categories: [
                                    {
                                        Name: 'XYCategoryGroup',
                                        Label: '=Labels!@SYS1234',
                                        GroupOn: [{ Name: 'XYCategoryOn', Expression: '=Fields!RecordCode.Value' }],
                                        Sortings: [{ Name: 'XYCategorySort', Expression: '=Fields!RecordCode.Value', SortOrder: 'Ascending' }],
                                    },
                                ],
                                Series: [
                                    {
                                        Name: 'XYSeriesGroup',
                                        Label: '=Labels!@SYS1234',
                                        GroupOn: [{ Name: 'XYSeriesOn', Expression: '=Fields!WorkflowState.Value' }],
                                    },
                                ],
                                Data: [
                                    { Name: 'AmountSeries', Expression: '=Sum(Fields!AmountVal.Value)' },
                                ],
                            },
                            {
                                $type: 'AxReportPieDoughnutChart',
                                Name: 'SubPieChartRegion',
                                DataSet: 'XvsSubDS',
                                StyleTemplate: 'XvsSubPieChartStyle',
                                ChartType: 'Pie',
                                Filters: [
                                    { Name: 'PieChartFilter', Expression: '=Fields!RecordCode.Value', Operator: 'NotEquals', Value: 'NONE' },
                                ],
                                Series: [
                                    {
                                        Name: 'PieSeriesGroup',
                                        Label: '=Labels!@SYS1234',
                                        GroupOn: [{ Name: 'PieSeriesOn', Expression: '=Fields!WorkflowState.Value' }],
                                        Sortings: [{ Name: 'PieSeriesSort', Expression: '=Fields!WorkflowState.Value', SortOrder: 'Ascending' }],
                                    },
                                ],
                                Data: [
                                    { Name: 'PieAmountSeries', Expression: '=Sum(Fields!AmountVal.Value)' },
                                ],
                            },
                        ],
                    },
                ],
            },
        });

        // Verify xpp_read_object round-trip on all 5 primary sub-object elements
        for (const [ot, on] of [
            ['AxTable', 'XvsSubStateTable'],
            ['AxView', 'XvsSubView'],
            ['AxDataEntityView', 'XvsSubEntity'],
            ['AxForm', 'XvsSubControlsForm'],
            ['AxReport', 'XvsSubRegionsReport'],
        ]) {
            const readRes = await callTool('xpp_read_object', { objectType: ot, objectName: on });
            check(`xpp_read_object(${ot}, ${on})`, !readRes.isError, readRes.text.slice(0, 400));
        }

        // Verify persisted AOT XML on disk contains every expected concrete sub-object class before xppc compilation!
        const modelXmlRoot = path.join(parsedConfig.ModelStoreFolder, MODEL, MODEL);
        const expectedXmlTokensByFile = [
            {
                relPath: path.join('AxTable', 'XvsSubStateTable.xml'),
                tokens: [
                    ['AxTableFieldString'], ['AxTableFieldEnum'], ['AxTableFieldInt'], ['AxTableFieldInt64'],
                    ['AxTableFieldReal'], ['AxTableFieldDate'], ['AxTableFieldUtcDateTime'], ['AxTableFieldTime'],
                    ['AxTableFieldGuid'], ['AxTableFieldContainer'],
                    ['AxTableFullTextIndex'], ['AxStateMachine'], ['AxStateMachineState'], ['AxStateMachineStateTransition'],
                    ['AxTableIndex'], ['AxTableIndexField'], ['AxTableRelation'], ['AxTableRelationConstraintField'],
                    ['AxTableFieldGroup'], ['AxTableFieldGroupField'],
                ],
            },
            {
                relPath: path.join('AxView', 'XvsSubView.xml'),
                tokens: [
                    ['AxViewFieldBound'], ['AxViewFieldComputedString'], ['AxViewFieldComputedInt'],
                    ['AxViewFieldComputedInt64'], ['AxViewFieldComputedReal'], ['AxViewFieldComputedEnum'],
                    ['AxViewFieldComputedDate'], ['AxViewFieldComputedUtcDateTime'],
                    ['AxQuerySimpleRootDataSource'],
                ],
            },
            {
                relPath: path.join('AxDataEntityView', 'XvsSubEntity.xml'),
                tokens: [
                    ['AxDataEntityViewMappedField'],
                    ['AxDataEntityViewUnmappedFieldString'], ['AxDataEntityViewUnmappedFieldInt'],
                    ['AxDataEntityViewUnmappedFieldInt64'], ['AxDataEntityViewUnmappedFieldReal'],
                    ['AxDataEntityViewUnmappedFieldEnum'], ['AxDataEntityViewUnmappedFieldDate'],
                    ['AxDataEntityViewUnmappedFieldUtcDateTime'], ['AxDataEntityViewUnmappedFieldTime'],
                    ['AxDataEntityViewUnmappedFieldGuid'], ['AxDataEntityViewUnmappedFieldContainer'],
                    ['AxDataEntityViewKey'], ['AxDataEntityViewKeyField'],
                ],
            },
            {
                relPath: path.join('AxForm', 'XvsSubControlsForm.xml'),
                tokens: [
                    ['AxFormActionPaneControl'], ['AxFormActionPaneTabControl'], ['AxFormActiveXControl'],
                    ['AxFormAnimateControl'], ['AxFormButtonControl'], ['AxFormButtonGroupControl'],
                    ['AxFormButtonSeparatorControl'], ['AxFormCheckBoxControl'], ['AxFormComboBoxControl'],
                    ['AxFormCommandButtonControl'], ['AxFormControl', '<AxFormControl>'], ['AxFormDateControl'],
                    ['AxFormDateTimeControl'], ['AxFormDropDialogButtonControl'], ['AxFormGridControl'],
                    ['AxFormGroupControl'], ['AxFormGuidControl'], ['AxFormHTMLControl'],
                    ['AxFormImageControl'], ['AxFormInt64Control'], ['AxFormIntegerControl'],
                    ['AxFormListBoxControl'], ['AxFormListViewControl'], ['AxFormManagedHostControl'],
                    ['AxFormMenuButtonControl'], ['AxFormMenuFunctionButtonControl'], ['AxFormProgressControl'],
                    ['AxFormRadioButtonControl'], ['AxFormRealControl'], ['AxFormReferenceGroupControl'],
                    ['AxFormSegmentedEntryControl'], ['AxFormStaticTextControl'], ['AxFormStringControl'],
                    ['AxFormTabControl'], ['AxFormTableControl'], ['AxFormTabPageControl'],
                    ['AxFormTimeControl'], ['AxFormTreeControl'],
                    ['AxFormDataSourceRoot', '<AxFormDataSource'], ['AxFormPartReference'],
                    ['AxFormControlExtension'], ['AxFormControlExtensionProperty'],
                ],
            },
            {
                relPath: path.join('AxReport', 'XvsSubRegionsReport.xml'),
                tokens: [
                    ['AxReportDataSet'], ['AxReportDataSetField'], ['AxReportDataSetParameter'],
                    ['AxReportParameterGroup', '<DefaultParameterGroup>'], ['AxReportParameter'], ['AxReportAutoDesign'],
                    ['AxReportTable'], ['AxReportList'], ['AxReportMatrix'],
                    ['AxReportXYChart'], ['AxReportPieDoughnutChart'],
                    ['AxReportTableData', '<DetailData>'], ['AxReportTableDetailData'],
                    ['AxReportListData', '<Fields>'], ['AxReportListFieldData'],
                    ['AxReportMatrixData'], ['AxReportChartData'],
                    ['AxReportTableGrouping'], ['AxReportListGrouping'],
                    ['AxReportMatrixRowGrouping'], ['AxReportMatrixColumnGrouping'],
                    ['AxReportChartGrouping'], ['AxReportGroupOn'], ['AxReportSort'], ['AxReportFilter'],
                ],
            },
        ];

        const verifiedSubObjectTokens = new Set();
        for (const spec of expectedXmlTokensByFile) {
            const fullXmlPath = path.join(modelXmlRoot, spec.relPath);
            const xmlText = fs.existsSync(fullXmlPath) ? fs.readFileSync(fullXmlPath, 'utf8') : '';
            const missing = [];
            for (const [clsName, xmlNeedle] of spec.tokens) {
                if (xmlText.includes(xmlNeedle || clsName)) verifiedSubObjectTokens.add(clsName);
                else missing.push(clsName);
            }
            check(
                `persisted XML ${spec.relPath} contains all ${spec.tokens.length} sub-object classes`,
                missing.length === 0,
                `missing: ${missing.join(', ')}`
            );
        }

        // Compile testcust on disk with xppc.exe + reportsc.exe via xpp_build!
        console.log(`\nRunning xpp_build on '${MODEL}' (${cleanupStack.length} created elements, ${verifiedSubObjectTokens.size} distinct sub-object classes)...`);
        const buildRes = await callTool('xpp_build', { modelName: MODEL });
        const buildOk = !buildRes.isError && /^BUILD SUCCEEDED:/m.test(buildRes.text) && /\b0 error\(s\)/i.test(buildRes.text);
        check(`xpp_build (${MODEL}) compiles all ${verifiedSubObjectTokens.size} sub-object classes with 0 errors`, buildOk, buildRes.text);

        const rdlPath = path.join(parsedConfig.ModelStoreFolder, MODEL, 'Reports', 'XvsSubRegionsReport.AutoRegionsDesign.rdl');
        check('reportsc.exe emitted XvsSubRegionsReport.AutoRegionsDesign.rdl', fs.existsSync(rdlPath), rdlPath);
    } finally {
        if (!opts.keep && cleanupStack.length > 0) {
            console.log(`\nCleaning up ${cleanupStack.length} XvsSub* element(s) in reverse dependency order...`);
            const retryList = [];
            for (const item of [...cleanupStack].reverse()) {
                const delRes = await bridge('delete_object', item);
                if (!delRes?.success && !/does not exist|not found/i.test(delRes?.message || '')) {
                    retryList.push(item);
                }
            }
            const failedDeletes = [];
            for (const item of retryList) {
                const retry = await bridge('delete_object', item);
                if (!retry?.success && !/does not exist|not found/i.test(retry?.message || '')) {
                    failedDeletes.push(`${item.objectType} ${item.objectName}: ${retry?.message}`);
                }
            }
            check('cleanup removed all XvsSub* elements cleanly', failedDeletes.length === 0, failedDeletes.join('; '));
        }

        clearTimeout(killer);
        try { child.stdin.end(); } catch { }
        try { child.kill(); } catch { }
    }

    console.log(`\nSUMMARY: ${passed} passed, ${failed} failed`);
    process.exit(failed > 0 ? 1 : 0);
}

main().catch(err => {
    console.error('Unhandled error in subobject-and-schema-sweep:', err);
    process.exit(1);
});
