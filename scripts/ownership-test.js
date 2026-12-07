// End-to-end verification of Phase 2 Ownership, CodeExtensionValidator, ModelProfileService,
// MetadataSchemaProvider ($defs/oneOf), and multi-project .rnrproj routing:
//   node scripts/ownership-test.js [exe] [config]
const fs = require('fs');
const path = require('path');
const { spawn } = require('child_process');
const { resolveTestConfig } = require('./test-config');

const [exeArg, configArg] = process.argv.slice(2);
const exe = exeArg || path.resolve(__dirname, '..', 'server', 'bin', 'XppVsCode.Server.exe');
const configPath = resolveTestConfig(configArg);
const configJson = JSON.parse(fs.readFileSync(configPath, 'utf8').replace(/^\uFEFF/, ''));
const modelStore = String(configJson.ModelStoreFolder || '').replace(/[\\/]+$/, '');

if (!modelStore || !fs.existsSync(path.join(modelStore, 'testcust', 'Descriptor', 'testcust.xml'))) {
    console.error(`FATAL: Refusing to run against unexpected ModelStoreFolder: ${modelStore}`);
    process.exit(2);
}

const TEMP_PACKAGES = [
    'XvsOwnBase',
    'XvsOwnRef',
    'XvsOwnUnref',
    'XvsOwnCycleA',
    'XvsOwnCycleB',
    'XvsOwnMulti',
];

const wsRoot = path.join(__dirname, '..', '.ownership-test-workspace');

let passed = 0;
let failed = 0;
function check(name, ok, detail) {
    if (ok) {
        passed++;
        console.log(`PASS ${name}`);
    } else {
        failed++;
        console.log(`FAIL ${name}${detail ? ': ' + detail : ''}`);
    }
}

function writeRnrproj(filePath, modelName) {
    fs.mkdirSync(path.dirname(filePath), { recursive: true });
    const xml = `<?xml version="1.0" encoding="utf-8"?>
<Project ToolsVersion="14.0" DefaultTargets="Build" xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
  <PropertyGroup>
    <Name>${path.basename(filePath, '.rnrproj')}</Name>
    <Model>${modelName}</Model>
  </PropertyGroup>
  <ItemGroup />
</Project>
`;
    fs.writeFileSync(filePath, xml, 'utf8');
}

function startServer({ project, workspaces = [], agentMode = true }) {
    const args = ['--config', configPath];
    if (project) args.push('--project', project);
    for (const w of workspaces) args.push('--workspace', w);
    if (agentMode) args.push('--activity-log');

    const child = spawn(exe, args, { windowsHide: true });
    const pending = new Map();
    let buffer = '';
    let nextId = 1;

    child.stdout.on('data', chunk => {
        buffer += chunk.toString();
        const lines = buffer.split('\n');
        buffer = lines.pop();
        for (const line of lines) {
            const trimmed = line.trim();
            if (!trimmed) continue;
            try {
                const msg = JSON.parse(trimmed);
                const resolver = pending.get(msg.id);
                if (resolver) {
                    pending.delete(msg.id);
                    resolver(msg);
                }
            } catch (err) {
                // ignore malformed protocol noise
            }
        }
    });

    const rpc = (method, params) => new Promise((resolve, reject) => {
        const id = nextId++;
        const timer = setTimeout(() => {
            pending.delete(id);
            reject(new Error(`Timeout waiting for ${method} (id=${id})`));
        }, 120000);
        pending.set(id, msg => {
            clearTimeout(timer);
            resolve(msg);
        });
        child.stdin.write(JSON.stringify({ jsonrpc: '2.0', id, method, params }) + '\n');
    });

    const bridge = async (action, body = {}) => {
        const msg = await rpc('xpp/bridge', { action, body });
        if (typeof msg.result === 'string') return JSON.parse(msg.result);
        return msg.result ?? { success: false, message: msg.error?.message || 'Unknown bridge error' };
    };

    const tool = async (name, argsObj = {}) => {
        const msg = await rpc('tools/call', { name, arguments: argsObj });
        const content = msg.result?.content?.[0]?.text ?? '';
        const isError = !!msg.result?.isError || !!msg.error;
        return { isError, text: content || msg.error?.message || '' };
    };

    const close = () => new Promise(resolve => {
        if (child.exitCode !== null) return resolve();
        const killTimer = setTimeout(() => {
            try { child.kill(); } catch {}
            resolve();
        }, 5000);
        child.once('exit', () => {
            clearTimeout(killTimer);
            resolve();
        });
        try { child.stdin.end(); } catch { child.kill(); }
    });

    return { child, rpc, bridge, tool, close };
}

function removeTempArtifacts() {
    for (const pkg of TEMP_PACKAGES) {
        const dir = path.join(modelStore, pkg);
        if (fs.existsSync(dir)) {
            fs.rmSync(dir, { recursive: true, force: true });
        }
    }
    if (fs.existsSync(wsRoot)) {
        fs.rmSync(wsRoot, { recursive: true, force: true });
    }
}

const globalTimeout = setTimeout(() => {
    console.error('FATAL: ownership-test timed out after 15 minutes.');
    process.exit(1);
}, 15 * 60 * 1000);

(async () => {
    let activeServer = null;
    removeTempArtifacts();

    const baseProj = path.join(wsRoot, 'BaseProj', 'XvsOwnBaseProj.rnrproj');
    const refProj = path.join(wsRoot, 'RefProj', 'XvsOwnRefProj.rnrproj');
    const multiProjA = path.join(wsRoot, 'MultiA', 'XvsOwnMultiA.rnrproj');
    const multiProjB = path.join(wsRoot, 'MultiB', 'XvsOwnMultiB.rnrproj');

    try {
        // 1. Bootstrap server in Agent mode to create temporary models and base elements
        activeServer = startServer({ agentMode: true });
        await activeServer.rpc('initialize', { protocolVersion: '2025-06-18', capabilities: {}, clientInfo: { name: 'ownership-test', version: '1.0' } });

        const stdRefs = ['ApplicationPlatform', 'ApplicationFoundation', 'ApplicationSuite'];

        check('create model XvsOwnBase', (await activeServer.bridge('create_model', {
            name: 'XvsOwnBase',
            displayName: 'Xvs Ownership Base',
            publisher: 'XvsTest',
            layer: 'USR',
            description: 'Core base contracts, tables, forms and delegates for ownership tests.',
            references: stdRefs,
        })).success);

        check('create model XvsOwnRef (references XvsOwnBase)', (await activeServer.bridge('create_model', {
            name: 'XvsOwnRef',
            displayName: 'Xvs Ownership Consumer',
            publisher: 'XvsTest',
            layer: 'USR',
            description: 'Consumer feature extensions built on XvsOwnBase.',
            references: [...stdRefs, 'XvsOwnBase'],
        })).success);

        check('create model XvsOwnUnref (no ref to XvsOwnBase)', (await activeServer.bridge('create_model', {
            name: 'XvsOwnUnref',
            displayName: 'Xvs Ownership Unreferenced',
            publisher: 'XvsTest',
            layer: 'USR',
            description: 'Independent vertical module initially unreferenced.',
            references: stdRefs,
        })).success);

        check('create model XvsOwnCycleB', (await activeServer.bridge('create_model', {
            name: 'XvsOwnCycleB',
            displayName: 'Xvs Cycle B',
            publisher: 'XvsTest',
            layer: 'USR',
            description: 'Lower-level cycle test package B.',
            references: stdRefs,
        })).success);

        check('create model XvsOwnCycleA (references XvsOwnCycleB)', (await activeServer.bridge('create_model', {
            name: 'XvsOwnCycleA',
            displayName: 'Xvs Cycle A',
            publisher: 'XvsTest',
            layer: 'USR',
            description: 'Higher-level cycle test package A depending on B.',
            references: [...stdRefs, 'XvsOwnCycleB'],
        })).success);

        check('create model XvsOwnMulti', (await activeServer.bridge('create_model', {
            name: 'XvsOwnMulti',
            displayName: 'Xvs Multi Project Model',
            publisher: 'XvsTest',
            layer: 'USR',
            description: 'Model with multiple workspace projects.',
            references: stdRefs,
        })).success);

        // Create second model XvsOwnSamePkg inside package XvsOwnBase (Case B: SamePackageOtherCustomModel)
        const baseDescPath = path.join(modelStore, 'XvsOwnBase', 'Descriptor', 'XvsOwnBase.xml');
        const samePkgDescPath = path.join(modelStore, 'XvsOwnBase', 'Descriptor', 'XvsOwnSamePkg.xml');
        const baseDescXml = fs.readFileSync(baseDescPath, 'utf8');
        const samePkgXml = baseDescXml
            .replace(/<Id>\d+<\/Id>/, '<Id>99887766</Id>')
            .replace(/<Name>XvsOwnBase<\/Name>/, '<Name>XvsOwnSamePkg</Name>')
            .replace(/<DisplayName>[^<]*<\/DisplayName>/, '<DisplayName>Xvs Ownership Same Package Sibling</DisplayName>')
            .replace(/<Description>[^<]*<\/Description>/, '<Description>Sibling model in shared package XvsOwnBase.</Description>');
        fs.mkdirSync(path.join(modelStore, 'XvsOwnBase', 'XvsOwnSamePkg'), { recursive: true });
        fs.writeFileSync(samePkgDescPath, samePkgXml, 'utf8');

        // Restart server with workspace folders and XvsOwnBaseProj active so MetadataHost loads XvsOwnSamePkg too
        await activeServer.close();
        writeRnrproj(baseProj, 'XvsOwnBase');
        writeRnrproj(refProj, 'XvsOwnRef');
        writeRnrproj(multiProjA, 'XvsOwnMulti');
        writeRnrproj(multiProjB, 'XvsOwnMulti');

        activeServer = startServer({ project: baseProj, workspaces: [wsRoot], agentMode: true });
        await activeServer.rpc('initialize', { protocolVersion: '2025-06-18', capabilities: {}, clientInfo: { name: 'ownership-test', version: '1.0' } });

        // Test InternalsVisibleTo validation: model name rejected, friend package XvsOwnRef accepted
        const badFriend = await activeServer.bridge('update_model', {
            name: 'XvsOwnBase',
            internalsVisibleTo: ['XvsOwnSamePkg'],
        });
        check('update_model rejects model name in internalsVisibleTo', !badFriend.success && /package/i.test(badFriend.message || ''), badFriend.message);

        const goodFriend = await activeServer.bridge('update_model', {
            name: 'XvsOwnBase',
            internalsVisibleTo: ['XvsOwnRef'],
        });
        check('update_model accepts friend package XvsOwnRef in internalsVisibleTo', goodFriend.success, goodFriend.message);

        // Create base elements in XvsOwnBase and XvsOwnCycleA
        const baseTblRes = await activeServer.bridge('create_object', {
            objectType: 'AxTable',
            objectName: 'XvsOwnBaseTable',
            modelName: 'XvsOwnBase',
            properties: { Label: 'Ownership base table' },
            fields: [{ name: 'Code', fieldType: 'String', extendedDataType: 'Name' }],
        });
        check('create base AxTable XvsOwnBaseTable in XvsOwnBase', baseTblRes.success, baseTblRes.message);

        const baseFormRes = await activeServer.bridge('create_object', {
            objectType: 'AxForm',
            objectName: 'XvsOwnBaseForm',
            modelName: 'XvsOwnBase',
            dataSources: [{ name: 'XvsOwnBaseTable', table: 'XvsOwnBaseTable' }],
            controls: [
                { name: 'MainActionPane', controlType: 'ActionPane', parent: 'Design' },
                { name: 'MainButtonGroup', controlType: 'ButtonGroup', parent: 'MainActionPane' },
                { name: 'XvsOwnActionBtn', controlType: 'Button', parent: 'MainButtonGroup', label: 'Run' },
            ],
        });
        check('create base AxForm XvsOwnBaseForm in XvsOwnBase', baseFormRes.success, baseFormRes.message);

        const baseClsRes = await activeServer.bridge('create_object', {
            objectType: 'AxClass',
            objectName: 'XvsOwnBaseClass',
            modelName: 'XvsOwnBase',
            declaration: 'public class XvsOwnBaseClass\n{\n}',
            methods: [
                'public str greet(str _name)\n{\n    return _name;\n}',
                'internal str secretHelper()\n{\n    return "friend-only";\n}',
                'private void hiddenHelper()\n{\n}',
                'final public void lockedMethod()\n{\n}',
                'delegate void onProcessed(str _code)\n{\n}',
            ],
        });
        check('create base AxClass XvsOwnBaseClass in XvsOwnBase', baseClsRes.success, baseClsRes.message);

        const cycleATblRes = await activeServer.bridge('create_object', {
            objectType: 'AxTable',
            objectName: 'XvsOwnCycleATable',
            modelName: 'XvsOwnCycleA',
            fields: [{ name: 'Code', fieldType: 'String', extendedDataType: 'Name' }],
        });
        check('create AxTable XvsOwnCycleATable in XvsOwnCycleA', cycleATblRes.success, cycleATblRes.message);

        // ── Case A (SameModel) in Agent Mode ──
        const clsA = await activeServer.bridge('classify_ownership', {
            objectType: 'AxTable',
            objectName: 'XvsOwnBaseTable',
            modelName: 'XvsOwnBase',
            intent: 'extend',
            extensionKind: 'metadata',
        });
        check('classify_ownership Case A (SameModel)', clsA.success && clsA.case === 'SameModel' && clsA.ownerModel === 'XvsOwnBase' && clsA.canEditOwner === true && clsA.allowed === false, JSON.stringify(clsA));

        const sameModelTblExt = await activeServer.bridge('create_object', {
            objectType: 'AxTableExtension',
            objectName: 'XvsOwnBaseTable.SameModelExt',
            modelName: 'XvsOwnBase',
            confirmSameModelExtension: true, // must be ignored in Agent mode!
            fields: [{ name: 'Extra', fieldType: 'String', extendedDataType: 'Description' }],
        });
        check('Agent mode refuses same-model AxTableExtension even when confirmSameModelExtension=true',
            !sameModelTblExt.success && /xpp_update_object/.test(sameModelTblExt.message || ''), sameModelTblExt.message);

        const sameModelFormExt = await activeServer.bridge('create_object', {
            objectType: 'AxFormExtension',
            objectName: 'XvsOwnBaseForm.SameModelExt',
            modelName: 'XvsOwnBase',
            confirmSameModelExtension: true,
        });
        check('Agent mode refuses same-model AxFormExtension with direct-edit recipe',
            !sameModelFormExt.success && /updateControls|nodeMethods/.test(sameModelFormExt.message || ''), sameModelFormExt.message);

        const sameModelCoc1Arg = await activeServer.bridge('create_object', {
            objectType: 'AxClass',
            objectName: 'XvsOwnBaseClass_SameExt_Extension',
            modelName: 'XvsOwnBase',
            confirmSameModelExtension: true,
            declaration: '[ExtensionOf(classStr(XvsOwnBaseClass))]\nfinal class XvsOwnBaseClass_SameExt_Extension\n{\n}',
            methods: ['public str greet(str _name)\n{\n    return next greet(_name);\n}'],
        });
        check('Agent mode refuses same-model 1-arg [ExtensionOf(classStr(...))] CoC before saving',
            !sameModelCoc1Arg.success && /Nothing was saved/i.test(sameModelCoc1Arg.message || ''), sameModelCoc1Arg.message);

        const checkNotSaved = await activeServer.bridge('read_object', {
            objectType: 'AxClass',
            objectName: 'XvsOwnBaseClass_SameExt_Extension',
        });
        check('Refused AxClass was not left on disk', !checkNotSaved.success);

        const sameModelCoc2Arg = await activeServer.bridge('create_object', {
            objectType: 'AxClass',
            objectName: 'XvsOwnBaseFormBtn_Same_Extension',
            modelName: 'XvsOwnBase',
            declaration: '[ExtensionOf(formControlStr(XvsOwnBaseForm, XvsOwnActionBtn))]\nfinal class XvsOwnBaseFormBtn_Same_Extension\n{\n}',
            methods: ['public void clicked()\n{\n    next clicked();\n}'],
        });
        check('Agent mode refuses same-model 2-arg [ExtensionOf(formControlStr(...))] CoC',
            !sameModelCoc2Arg.success && /nodeMethods/i.test(sameModelCoc2Arg.message || ''), sameModelCoc2Arg.message);

        const sameModelCtrlHandler = await activeServer.bridge('create_object', {
            objectType: 'AxClass',
            objectName: 'XvsOwnBaseFormEvents',
            modelName: 'XvsOwnBase',
            declaration: 'public class XvsOwnBaseFormEvents\n{\n}',
            methods: [
                '[FormControlEventHandler(formControlStr(XvsOwnBaseForm, XvsOwnActionBtn), FormControlEventType::Clicked)]\npublic static void onBtnClicked(FormControl _sender, FormControlEventArgs _e)\n{\n}',
            ],
        });
        check('Agent mode refuses same-model [FormControlEventHandler]',
            !sameModelCtrlHandler.success && /Nothing was saved/i.test(sameModelCtrlHandler.message || ''), sameModelCtrlHandler.message);

        const sameModelDelegateSub = await activeServer.bridge('create_object', {
            objectType: 'AxClass',
            objectName: 'XvsOwnBaseDelegateSub',
            modelName: 'XvsOwnBase',
            declaration: 'public class XvsOwnBaseDelegateSub\n{\n}',
            methods: [
                '[SubscribesTo(classStr(XvsOwnBaseClass), delegateStr(XvsOwnBaseClass, onProcessed))]\npublic static void handleProcessed(str _code)\n{\n}',
            ],
        });
        check('Same-model [SubscribesTo] delegate handler IS allowed', sameModelDelegateSub.success, sameModelDelegateSub.message);

        const badDelegateSig = await activeServer.bridge('create_object', {
            objectType: 'AxClass',
            objectName: 'XvsOwnBaseBadDelegateSub',
            modelName: 'XvsOwnBase',
            declaration: 'public class XvsOwnBaseBadDelegateSub\n{\n}',
            methods: [
                '[SubscribesTo(classStr(XvsOwnBaseClass), delegateStr(XvsOwnBaseClass, onProcessed))]\npublic static void handleProcessed(int _wrongType)\n{\n}',
            ],
        });
        check('[SubscribesTo] with mismatched delegate parameter type is refused', !badDelegateSig.success, badDelegateSig.message);

        // ── Switch active project to XvsOwnRefProj (Model: XvsOwnRef) to test Cases B, C, D, E, Friend, Direct Edit & Routing ──
        check('select_project XvsOwnRefProj', (await activeServer.bridge('select_project', { projectFile: refProj })).success);

        // MCP read/find/model_info/schema checks
        const readBaseInRef = await activeServer.tool('xpp_read_object', { objectType: 'AxTable', objectName: 'XvsOwnBaseTable' });
        check('xpp_read_object includes Ownership context line', !readBaseInRef.isError && /Ownership:\s*ReferencedCustomPackage/.test(readBaseInRef.text), readBaseInRef.text.slice(0, 300));

        const findBaseInRef = await activeServer.tool('xpp_find_object', { objectName: 'XvsOwnBaseTable', objectType: 'AxTable', exactMatch: true });
        check('xpp_find_object includes ownership= when custom models differ', !findBaseInRef.isError && /ownership=ReferencedCustomPackage/.test(findBaseInRef.text), findBaseInRef.text);

        const modelInfoTool = await activeServer.tool('xpp_get_model_info', { modelName: 'XvsOwnBase' });
        check('xpp_get_model_info includes InternalsVisibleTo and ProfileSummary',
            !modelInfoTool.isError && /InternalsVisibleTo:\s*XvsOwnRef/.test(modelInfoTool.text) && /ProfileSummary:/.test(modelInfoTool.text), modelInfoTool.text);

        const modelProfileRes = await activeServer.bridge('get_model_profile', { modelName: 'XvsOwnBase' });
        check('get_model_profile bridge returns roleSummary and dependentCustomPackages',
            modelProfileRes.success && Array.isArray(modelProfileRes.dependentCustomPackages) && modelProfileRes.dependentCustomPackages.includes('XvsOwnRef') && modelProfileRes.roleSummary?.ownedElements >= 3,
            JSON.stringify(modelProfileRes));

        const schemaTool = await activeServer.tool('xpp_get_object_type_schema', { objectType: 'AxEdt' });
        check('xpp_get_object_type_schema returns $defs and oneOf without depth truncation',
            !schemaTool.isError && schemaTool.text.includes('"$defs"') && schemaTool.text.includes('"oneOf"') && schemaTool.text.includes('"AxEdtString"'),
            schemaTool.text.slice(0, 300));

        // Case B: SamePackageOtherCustomModel
        const clsB = await activeServer.bridge('classify_ownership', {
            objectType: 'AxTable',
            objectName: 'XvsOwnBaseTable',
            modelName: 'XvsOwnSamePkg',
            intent: 'extend',
            extensionKind: 'metadata',
        });
        check('classify_ownership Case B (SamePackageOtherCustomModel)',
            clsB.success && clsB.case === 'SamePackageOtherCustomModel' && clsB.canExtend === true && clsB.requiresOwnershipChoice === true,
            JSON.stringify(clsB));

        const caseBExt = await activeServer.bridge('create_object', {
            objectType: 'AxTableExtension',
            objectName: 'XvsOwnBaseTable.SamePkgSibling',
            modelName: 'XvsOwnSamePkg',
            ownershipChoice: 'extend',
            ownershipReason: 'Sibling model in shared package adds optional vertical field.',
            fields: [{ name: 'SiblingField', fieldType: 'String', extendedDataType: 'Description' }],
        });
        check('Case B AxTableExtension succeeds with ownershipChoice + ownershipReason', caseBExt.success, caseBExt.message);

        // Case C: ReferencedCustomPackage + Friend Package note + internal CoC still prohibited
        const clsC = await activeServer.bridge('classify_ownership', {
            objectType: 'AxClass',
            objectName: 'XvsOwnBaseClass',
            modelName: 'XvsOwnRef',
            intent: 'extend',
            extensionKind: 'coc',
        });
        check('classify_ownership Case C + InternalsVisibleTo friendPackageNote',
            clsC.success
            && clsC.case === 'ReferencedCustomPackage'
            && clsC.isFriend === true
            && typeof clsC.friendPackageNote === 'string'
            && clsC.friendPackageNote.includes('InternalsVisibleTo')
            && Array.isArray(clsC.options)
            && clsC.options.length === 2,
            JSON.stringify(clsC));

        const caseCNoChoice = await activeServer.bridge('create_object', {
            objectType: 'AxTableExtension',
            objectName: 'XvsOwnBaseTable.RefExt',
            modelName: 'XvsOwnRef',
            fields: [{ name: 'RefField', fieldType: 'String', extendedDataType: 'Description' }],
        });
        check('Case C extension without ownershipChoice is refused with model profiles',
            !caseCNoChoice.success && /Cross-custom-model ownership decision required/.test(caseCNoChoice.message || ''), caseCNoChoice.message);

        const caseCMissingReason = await activeServer.bridge('create_object', {
            objectType: 'AxTableExtension',
            objectName: 'XvsOwnBaseTable.RefExt',
            modelName: 'XvsOwnRef',
            ownershipChoice: 'extend',
            fields: [{ name: 'RefField', fieldType: 'String', extendedDataType: 'Description' }],
        });
        check('Case C extension in Agent mode without ownershipReason is refused',
            !caseCMissingReason.success && /ownershipReason/i.test(caseCMissingReason.message || ''), caseCMissingReason.message);

        const caseCTblExt = await activeServer.bridge('create_object', {
            objectType: 'AxTableExtension',
            objectName: 'XvsOwnBaseTable.RefExt',
            modelName: 'XvsOwnRef',
            ownershipChoice: 'extend',
            ownershipReason: 'Consumer feature field belongs in XvsOwnRef.',
            fields: [{ name: 'RefField', fieldType: 'String', extendedDataType: 'Description' }],
        });
        check('Case C AxTableExtension succeeds with ownershipChoice + ownershipReason and adds to XvsOwnRefProj',
            caseCTblExt.success && /XvsOwnRefProj/.test(caseCTblExt.message || ''), caseCTblExt.message);

        const caseCFormExt = await activeServer.bridge('create_object', {
            objectType: 'AxFormExtension',
            objectName: 'XvsOwnBaseForm.RefExt',
            modelName: 'XvsOwnRef',
            ownershipChoice: 'extend',
            ownershipReason: 'Consumer button added in XvsOwnRef.',
            controls: [{ name: 'XvsRefExtraBtn', controlType: 'Button', parent: 'MainButtonGroup', position: 'end', label: 'Extra' }],
        });
        check('Case C AxFormExtension succeeds with ownershipChoice + ownershipReason', caseCFormExt.success, caseCFormExt.message);

        // Friend package STILL cannot CoC wrap internal method!
        const friendInternalCoc = await activeServer.bridge('create_object', {
            objectType: 'AxClass',
            objectName: 'XvsOwnBaseClass_Internal_Extension',
            modelName: 'XvsOwnRef',
            ownershipChoice: 'extend',
            ownershipReason: 'Attempt to wrap internal method from friend package.',
            declaration: '[ExtensionOf(classStr(XvsOwnBaseClass))]\nfinal class XvsOwnBaseClass_Internal_Extension\n{\n}',
            methods: ['internal str secretHelper()\n{\n    return next secretHelper();\n}'],
        });
        check('Friend package CoC on internal method is refused (ChainOfCommandInInternalMethodIsNotSupported)',
            !friendInternalCoc.success && /internal/i.test(friendInternalCoc.message || ''), friendInternalCoc.message);

        // Valid Case C CoC (1-arg and 2-arg formControlStr) and FormControlEventHandler
        const validCoc1Arg = await activeServer.bridge('create_object', {
            objectType: 'AxClass',
            objectName: 'XvsOwnBaseClass_Ref_Extension',
            modelName: 'XvsOwnRef',
            ownershipChoice: 'extend',
            ownershipReason: 'Consumer greeting decoration in XvsOwnRef.',
            declaration: '[ExtensionOf(classStr(XvsOwnBaseClass))]\nfinal class XvsOwnBaseClass_Ref_Extension\n{\n}',
            methods: ['public str greet(str _name)\n{\n    return next greet(_name);\n}'],
        });
        check('Case C 1-arg [ExtensionOf(classStr(...))] wrapping public method succeeds', validCoc1Arg.success, validCoc1Arg.message);

        const validCoc2Arg = await activeServer.bridge('create_object', {
            objectType: 'AxClass',
            objectName: 'XvsOwnBaseFormBtn_Ref_Extension',
            modelName: 'XvsOwnRef',
            ownershipChoice: 'extend',
            ownershipReason: 'Consumer button CoC in XvsOwnRef.',
            declaration: '[ExtensionOf(formControlStr(XvsOwnBaseForm, XvsOwnActionBtn))]\nfinal class XvsOwnBaseFormBtn_Ref_Extension\n{\n}',
            methods: ['public void clicked()\n{\n    next clicked();\n}'],
        });
        check('Case C 2-arg [ExtensionOf(formControlStr(...))] succeeds', validCoc2Arg.success, validCoc2Arg.message);

        const validCtrlHandler = await activeServer.bridge('create_object', {
            objectType: 'AxClass',
            objectName: 'XvsOwnRefFormEvents',
            modelName: 'XvsOwnRef',
            ownershipChoice: 'extend',
            ownershipReason: 'Consumer event handler in XvsOwnRef.',
            declaration: 'public class XvsOwnRefFormEvents\n{\n}',
            methods: [
                '[FormControlEventHandler(formControlStr(XvsOwnBaseForm, XvsOwnActionBtn), FormControlEventType::Clicked)]\npublic static void onClicked(FormControl _sender, FormControlEventArgs _e)\n{\n}',
            ],
        });
        check('Case C [FormControlEventHandler] succeeds', validCtrlHandler.success, validCtrlHandler.message);

        // ── Cross-custom-model Direct Edit (WriteDenial + UpdateObject) ──
        const crossEditDenied = await activeServer.bridge('update_object', {
            objectType: 'AxTable',
            objectName: 'XvsOwnBaseTable',
            fields: [{ name: 'CoreField', fieldType: 'String', extendedDataType: 'Name' }],
        });
        check('Cross-custom-model direct edit without ownershipChoice is refused',
            !crossEditDenied.success && /ownershipChoice/i.test(crossEditDenied.message || ''), crossEditDenied.message);

        const crossDesignerDenied = await activeServer.bridge('set_element_property', {
            objectType: 'AxTable',
            objectName: 'XvsOwnBaseTable',
            path: [],
            property: 'Label',
            value: 'Blocked cross-model label edit',
        });
        check('Cross-custom-model set_element_property without ownershipChoice is refused by WriteDenial',
            !crossDesignerDenied.success && /ownershipChoice/i.test(crossDesignerDenied.message || ''), crossDesignerDenied.message);

        const crossEditApproved = await activeServer.bridge('update_object', {
            objectType: 'AxTable',
            objectName: 'XvsOwnBaseTable',
            ownershipChoice: 'editOwner',
            ownershipReason: 'Core contract field belongs on base table in XvsOwnBase.',
            fields: [{ name: 'CoreField', fieldType: 'String', extendedDataType: 'Name' }],
        });
        check('Cross-custom-model direct edit with ownershipChoice=editOwner saves in owner model and reports Target model',
            crossEditApproved.success && /Target model:\s*XvsOwnBase\s*\(Core contract field belongs on base table in XvsOwnBase\.\)\./.test(crossEditApproved.message || ''),
            crossEditApproved.message);

        // ── Case D (UnreferencedCustomPackage: acyclic auto-reference & cyclic refusal) ──
        const clsDAcyclic = await activeServer.bridge('classify_ownership', {
            objectType: 'AxTable',
            objectName: 'XvsOwnBaseTable',
            modelName: 'XvsOwnUnref',
            intent: 'extend',
            extensionKind: 'metadata',
        });
        check('classify_ownership Case D acyclic sets needsPackageReference=true and wouldCreateReferenceCycle=false',
            clsDAcyclic.success && clsDAcyclic.case === 'UnreferencedCustomPackage' && clsDAcyclic.needsPackageReference === true && clsDAcyclic.wouldCreateReferenceCycle === false,
            JSON.stringify(clsDAcyclic));

        const caseDApproved = await activeServer.bridge('create_object', {
            objectType: 'AxTableExtension',
            objectName: 'XvsOwnBaseTable.UnrefExt',
            modelName: 'XvsOwnUnref',
            ownershipChoice: 'extend',
            ownershipReason: 'Vertical module extends base table and adds package dependency.',
            fields: [{ name: 'UnrefField', fieldType: 'String', extendedDataType: 'Description' }],
        });
        check('Case D approved extension auto-adds package reference XvsOwnBase to XvsOwnUnref and reports 0-match .rnrproj',
            caseDApproved.success
            && caseDApproved.message.includes("Added package reference 'XvsOwnBase' to model 'XvsOwnUnref'.")
            && /No \.rnrproj in the workspace targets model 'XvsOwnUnref'/.test(caseDApproved.message),
            caseDApproved.message);

        const updatedUnrefModel = await activeServer.bridge('get_model', { name: 'XvsOwnUnref' });
        check('XvsOwnUnref descriptor now lists XvsOwnBase in references',
            updatedUnrefModel.success && Array.isArray(updatedUnrefModel.references) && updatedUnrefModel.references.includes('XvsOwnBase'),
            JSON.stringify(updatedUnrefModel));

        // Case D cyclic: XvsOwnCycleA -> XvsOwnCycleB; extending XvsOwnCycleATable from XvsOwnCycleB would create cycle!
        const clsDCyclic = await activeServer.bridge('classify_ownership', {
            objectType: 'AxTable',
            objectName: 'XvsOwnCycleATable',
            modelName: 'XvsOwnCycleB',
            intent: 'extend',
            extensionKind: 'metadata',
        });
        check('classify_ownership Case D cyclic sets wouldCreateReferenceCycle=true and canExtend=false',
            clsDCyclic.success
            && clsDCyclic.case === 'UnreferencedCustomPackage'
            && clsDCyclic.wouldCreateReferenceCycle === true
            && clsDCyclic.canExtend === false
            && Array.isArray(clsDCyclic.referenceCyclePath)
            && clsDCyclic.referenceCyclePath.includes('XvsOwnCycleA')
            && clsDCyclic.referenceCyclePath.includes('XvsOwnCycleB'),
            JSON.stringify(clsDCyclic));

        const caseDCycleBlocked = await activeServer.bridge('create_object', {
            objectType: 'AxTableExtension',
            objectName: 'XvsOwnCycleATable.CycleExt',
            modelName: 'XvsOwnCycleB',
            ownershipChoice: 'extend',
            ownershipReason: 'Attempt cyclic extension.',
        });
        check('Case D cyclic extension is refused even when ownershipChoice=extend is supplied',
            !caseDCycleBlocked.success && /cycle/i.test(caseDCycleBlocked.message || ''), caseDCycleBlocked.message);

        // ── Case E (StandardOrSealed) ──
        const clsE = await activeServer.bridge('classify_ownership', {
            objectType: 'AxTable',
            objectName: 'CustGroup',
            modelName: 'XvsOwnBase',
            intent: 'extend',
            extensionKind: 'metadata',
        });
        check('classify_ownership Case E (StandardOrSealed)',
            clsE.success && clsE.case === 'StandardOrSealed' && clsE.canEditOwner === false && clsE.canExtend === true,
            JSON.stringify(clsE));

        const stdEditRefused = await activeServer.bridge('update_object', {
            objectType: 'AxTable',
            objectName: 'CustGroup',
            properties: { Label: 'Illegal standard edit' },
        });
        check('Case E direct edit on standard CustGroup is refused', !stdEditRefused.success, stdEditRefused.message);

        const stdExtAllowed = await activeServer.bridge('create_object', {
            objectType: 'AxTableExtension',
            objectName: 'CustGroup.XvsOwnStdExt',
            modelName: 'XvsOwnBase',
            fields: [{ name: 'XvsStdNote', fieldType: 'String', extendedDataType: 'Description' }],
        });
        check('Case E AxTableExtension on standard CustGroup succeeds AND routes to workspace project XvsOwnBaseProj (1 match while XvsOwnRefProj is active!)',
            stdExtAllowed.success && /XvsOwnBaseProj/.test(stdExtAllowed.message || ''), stdExtAllowed.message);
        check('XvsOwnBaseProj.rnrproj contains CustGroup.XvsOwnStdExt',
            fs.readFileSync(baseProj, 'utf8').includes('AxTableExtension\\CustGroup.XvsOwnStdExt'));

        // ── Multi-project .rnrproj routing (>1 matches) ──
        const multiProjCreate = await activeServer.bridge('create_object', {
            objectType: 'AxClass',
            objectName: 'XvsOwnMultiSample',
            modelName: 'XvsOwnMulti',
            declaration: 'public class XvsOwnMultiSample\n{\n}',
        });
        check('Multi-project routing (>1 matches) reports both XvsOwnMultiA and XvsOwnMultiB and asks which to select',
            multiProjCreate.success
            && /XvsOwnMultiA/.test(multiProjCreate.message || '')
            && /XvsOwnMultiB/.test(multiProjCreate.message || ''),
            multiProjCreate.message);

        // ── UI Mode (no --activity-log): confirmSameModelExtension warning vs explicit override ──
        await activeServer.close();
        activeServer = startServer({ project: baseProj, workspaces: [wsRoot], agentMode: false });
        await activeServer.rpc('initialize', { protocolVersion: '2025-06-18', capabilities: {}, clientInfo: { name: 'ownership-ui-test', version: '1.0' } });

        const uiSameUnconfirmed = await activeServer.bridge('create_object', {
            objectType: 'AxTableExtension',
            objectName: 'XvsOwnBaseTable.UiSameExt',
            modelName: 'XvsOwnBase',
        });
        check('UI mode refuses unconfirmed same-model extension', !uiSameUnconfirmed.success, uiSameUnconfirmed.message);

        const uiSameConfirmed = await activeServer.bridge('create_object', {
            objectType: 'AxTableExtension',
            objectName: 'XvsOwnBaseTable.UiSameExt',
            modelName: 'XvsOwnBase',
            confirmSameModelExtension: true,
            fields: [{ name: 'UiOverrideField', fieldType: 'String', extendedDataType: 'Description' }],
        });
        check('UI mode honors confirmSameModelExtension=true', uiSameConfirmed.success, uiSameConfirmed.message);
    } finally {
        clearTimeout(globalTimeout);
        if (activeServer) {
            await activeServer.close().catch(() => {});
        }
        removeTempArtifacts();
    }

    console.log(`\nSummary: ${passed} passed, ${failed} failed.`);
    process.exit(failed > 0 ? 1 : 0);
})().catch(err => {
    clearTimeout(globalTimeout);
    console.error('FATAL:', err);
    removeTempArtifacts();
    process.exit(1);
});
