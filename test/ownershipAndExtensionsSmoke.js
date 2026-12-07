// Smoke test of same-model ownership modals, 18 extension-capable AOT types, model InternalsVisibleTo/Description editing,
// and Element Designer on newly supported element types (AxMap, AxMenuItemDisplayExtension) inside a real VS Code Extension Host.
// node test/runInDownloadedCode.js test/ownershipAndExtensionsSmoke.js; results go to XPP_SMOKE_OUT (default %TEMP%\xpp-ownership-ext.json).
const vscode = require('vscode');
const fs = require('fs');
const os = require('os');
const path = require('path');
const { spawn } = require('child_process');
const { resolveTestConfig } = require('../scripts/test-config');

const sleep = ms => new Promise(r => setTimeout(r, ms));

const EXPECTED_EXTENSIBLE_TYPES = [
    'AxTable', 'AxForm', 'AxEnum', 'AxEdt', 'AxDataEntityView', 'AxView', 'AxQuery', 'AxMap',
    'AxMenu', 'AxMenuItemDisplay', 'AxMenuItemAction', 'AxMenuItemOutput',
    'AxSecurityDuty', 'AxSecurityRole',
    'AxWorkflowTemplate', 'AxWorkflowApproval', 'AxWorkflowTask',
    'AxSkill',
];

const UI_CONFIRM_EXT = 'XvsDemoGroup.UiConfirmTest';
const UI_MAP = 'XvsUiMap';
const UI_MENU_ITEM_EXT = 'CustGroup.XvsUiExt';
const UI_COC_CLASS = 'XvsDemoGroup_testcust_Extension';
const UI_MODEL_DESC = 'UI smoke model description for friend package check';

/** Runs a batch of bridge actions on a short-lived server process with a hard timeout. */
function bridgeBatch(exe, config, calls) {
    return new Promise((resolve, reject) => {
        const child = spawn(exe, ['--config', config], { windowsHide: true });
        const responses = new Map();
        const timer = setTimeout(() => {
            child.kill();
            reject(new Error(`bridgeBatch timed out (${responses.size}/${calls.length} responses)`));
        }, 180000);
        let buf = '';
        child.on('error', err => { clearTimeout(timer); reject(err); });
        child.stdout.on('data', d => {
            buf += d;
            const lines = buf.split('\n');
            buf = lines.pop() || '';
            for (const line of lines) {
                const trimmed = line.trim();
                if (!trimmed) { continue; }
                let msg;
                try { msg = JSON.parse(trimmed); } catch { continue; }
                if (msg && typeof msg.id === 'number' && msg.id >= 2) {
                    responses.set(msg.id - 2, msg.result ?? msg.error);
                    if (responses.size === calls.length) {
                        clearTimeout(timer);
                        child.kill();
                        resolve(calls.map((_, i) => responses.get(i)));
                    }
                }
            }
        });
        child.stdin.write(JSON.stringify({ jsonrpc: '2.0', id: 1, method: 'initialize', params: {} }) + '\n');
        calls.forEach((c, idx) => {
            child.stdin.write(JSON.stringify({ jsonrpc: '2.0', id: idx + 2, method: 'xpp/bridge', params: c }) + '\n');
        });
    });
}

async function waitFor(predicate, timeoutMs, label) {
    const deadline = Date.now() + timeoutMs;
    while (Date.now() < deadline) {
        const val = predicate();
        if (val) { return val; }
        await sleep(200);
    }
    throw new Error(`Timed out waiting for ${label}`);
}

async function run() {
    const results = {};
    const out = process.env.XPP_SMOKE_OUT || path.join(os.tmpdir(), 'xpp-ownership-ext.json');
    const save = () => fs.writeFileSync(out, JSON.stringify(results, null, 2));
    const check = async (name, fn) => {
        const t0 = Date.now();
        try { results[name] = { ok: true, value: await fn(), ms: Date.now() - t0 }; }
        catch (err) { results[name] = { ok: false, error: String(err && err.stack || err), ms: Date.now() - t0 }; }
        save();
    };

    const config = resolveTestConfig();
    const configJson = JSON.parse(fs.readFileSync(config, 'utf8').replace(/^\uFEFF/, ''));
    const store = configJson.ModelStoreFolder;
    const modelContentRoot = path.join(store, 'testcust', 'testcust');
    const descriptorFile = path.join(store, 'testcust', 'Descriptor', 'testcust.xml');
    const originalDescriptorXml = fs.readFileSync(descriptorFile, 'utf8');

    // Snapshot any .rnrproj in the workspace so project mutations during the test can be cleanly restored.
    const workspaceFolder = vscode.workspace.workspaceFolders?.[0]?.uri.fsPath;
    const rnrprojSnapshots = new Map();
    if (workspaceFolder && fs.existsSync(workspaceFolder)) {
        for (const entry of fs.readdirSync(workspaceFolder)) {
            if (entry.toLowerCase().endsWith('.rnrproj')) {
                const full = path.join(workspaceFolder, entry);
                rnrprojSnapshots.set(full, fs.readFileSync(full, 'utf8'));
            }
        }
    }

    const ext = vscode.extensions.getExtension('MNazmi.xpp-vscode');
    const exe = path.join(ext.extensionPath, 'server', 'bin', 'XppVsCode.Server.exe');

    // Prepare clean sample elements before activating the extension so the extension's server sees them on first load.
    const [ , , , mapCreated, miExtCreated ] = await bridgeBatch(exe, config, [
        { action: 'delete_object', body: { objectType: 'AxTableExtension', objectName: UI_CONFIRM_EXT } },
        { action: 'delete_object', body: { objectType: 'AxMap', objectName: UI_MAP } },
        { action: 'delete_object', body: { objectType: 'AxMenuItemDisplayExtension', objectName: UI_MENU_ITEM_EXT } },
        { action: 'create_object', body: { objectType: 'AxMap', objectName: UI_MAP, modelName: 'testcust' } },
        { action: 'create_object', body: { objectType: 'AxMenuItemDisplayExtension', objectName: UI_MENU_ITEM_EXT, modelName: 'testcust' } },
    ]);
    if (!mapCreated?.success || !miExtCreated?.success) {
        results.fatal = `Pre-test setup failed: map=${JSON.stringify(mapCreated)} miExt=${JSON.stringify(miExtCreated)}`;
        save();
        throw new Error(results.fatal);
    }

    const w = vscode.window;
    const origCreateWebviewPanel = w.createWebviewPanel.bind(w);
    const origShowWarningMessage = w.showWarningMessage.bind(w);
    const origShowInformationMessage = w.showInformationMessage.bind(w);
    const origShowErrorMessage = w.showErrorMessage.bind(w);
    const origShowInputBox = w.showInputBox.bind(w);
    const origShowQuickPick = w.showQuickPick.bind(w);

    // Track webview messages posted by ElementDesigner panels.
    const panelMessages = new Map(); // panelTitle -> array of posted messages
    w.createWebviewPanel = (viewType, title, showOptions, options) => {
        const panel = origCreateWebviewPanel(viewType, title, showOptions, options);
        const list = panelMessages.get(title) || [];
        panelMessages.set(title, list);
        const origPost = panel.webview.postMessage.bind(panel.webview);
        panel.webview.postMessage = msg => {
            list.push(msg);
            return origPost(msg);
        };
        return panel;
    };

    const warnings = [];
    const infos = [];
    const errors = [];
    const inputs = [];
    const picks = [];

    let warningResponder = () => undefined;
    let inputResponder = () => undefined;
    let quickPickResponder = async (list, options) => {
        const title = options?.title ?? '';
        if (/: model$|^Update model parameters$/.test(title)) {
            return list.find(i => i.label === 'testcust');
        }
        return undefined;
    };

    w.showWarningMessage = async (message, ...rest) => {
        const hasOptions = rest.length > 0 && rest[0] && typeof rest[0] === 'object' && !Array.isArray(rest[0]) && 'modal' in rest[0];
        const options = hasOptions ? rest[0] : undefined;
        const items = (hasOptions ? rest.slice(1) : rest).map(i => typeof i === 'string' ? i : i?.title);
        const entry = { message, options, items };
        warnings.push(entry);
        return warningResponder(entry);
    };
    w.showInformationMessage = async (message, ..._rest) => {
        infos.push(message);
        return undefined;
    };
    w.showErrorMessage = async (message, ..._rest) => {
        errors.push(message);
        return undefined;
    };
    w.showInputBox = async options => {
        inputs.push({ title: options?.title ?? '', prompt: options?.prompt ?? '', value: options?.value });
        return inputResponder(options);
    };
    w.showQuickPick = async (items, options) => {
        const list = await items;
        picks.push({ title: options?.title ?? '', placeHolder: options?.placeHolder ?? '', canPickMany: !!options?.canPickMany, count: list?.length ?? 0 });
        return quickPickResponder(list, options);
    };

    try {
        await ext.activate();
        await sleep(2000);

        await check('active environment uses XPP_TEST_CONFIG (not registry)', async () => {
            if (!process.env.XPP_TEST_CONFIG) {
                throw new Error('process.env.XPP_TEST_CONFIG is not set');
            }
            const envMod = require(path.resolve(__dirname, '..', 'out', 'environment.js'));
            const coreMod = require(path.resolve(__dirname, '..', 'core', 'dist', 'index.js'));
            const activeEnv = await envMod.readActiveEnvironment();
            const actualPath = fs.realpathSync(activeEnv.configFile);
            const expectedPath = fs.realpathSync(process.env.XPP_TEST_CONFIG);
            if (actualPath.toLowerCase() !== expectedPath.toLowerCase()) {
                throw new Error(`Expected active config '${expectedPath}', got '${actualPath}' (source=${activeEnv.configurationSource})`);
            }
            if (activeEnv.configurationSource === 'registry') {
                throw new Error(`Expected non-registry configurationSource, got '${activeEnv.configurationSource}'`);
            }
            const regConfig = await coreMod.readRegistryValue('CurrentMetadataConfig');
            return {
                configFile: activeEnv.configFile,
                configurationSource: activeEnv.configurationSource,
                differsFromRegistry: !regConfig || fs.realpathSync.native(activeEnv.configFile).toLowerCase() !== path.resolve(regConfig).toLowerCase(),
            };
        });

        await check('Application Explorer exposes extensible context across all 18 extension-capable base types', async () => {
            const aot = require(path.resolve(__dirname, '..', 'out', 'aot.js'));
            const actualKeys = Object.keys(aot.ExtensionTypes).sort();
            const expectedKeys = [...EXPECTED_EXTENSIBLE_TYPES].sort();
            if (actualKeys.length !== 18 || actualKeys.join(',') !== expectedKeys.join(',')) {
                throw new Error(`Expected 18 types [${expectedKeys.join(', ')}], got ${actualKeys.length} [${actualKeys.join(', ')}]`);
            }
            const tree = new aot.AotTreeProvider();
            const missingContext = [];
            for (const baseType of EXPECTED_EXTENSIBLE_TYPES) {
                const ctx = aot.elementContextValue(baseType, false).split(/\s+/);
                const item = tree.getTreeItem({ kind: 'element', objectType: baseType, entry: { name: 'Sample', models: [] } });
                const treeCtx = String(item.contextValue || '').split(/\s+/);
                if (!ctx.includes('extensible') || !treeCtx.includes('extensible')) {
                    missingContext.push(`${baseType}(ctx=${ctx.join('|')},tree=${treeCtx.join('|')})`);
                }
            }
            if (missingContext.length) {
                throw new Error(`Missing extensible context on: ${missingContext.join(', ')}`);
            }
            return `${actualKeys.length} extensible base types verified`;
        });

        await check('xpp.createExtension on same-model XvsDemoGroup warns and Open XvsDemoGroup opens base designer without creating extension', async () => {
            warnings.length = 0;
            inputs.length = 0;
            errors.length = 0;
            warningResponder = entry => {
                if (entry.items.includes('Open XvsDemoGroup')) { return 'Open XvsDemoGroup'; }
                return undefined;
            };
            inputResponder = () => { throw new Error('Extension name InputBox should not open when user picks Open XvsDemoGroup'); };

            await vscode.commands.executeCommand('xpp.createExtension', { objectType: 'AxTable', entry: { name: 'XvsDemoGroup' } });

            if (errors.length) {
                throw new Error(`Unexpected error message: ${errors.join(' | ')}`);
            }
            const modal = warnings.find(wItem => wItem.options?.modal === true && wItem.items.includes('Open XvsDemoGroup') && wItem.items.includes('Create extension anyway'));
            if (!modal) {
                throw new Error(`Expected modal warning with ['Open XvsDemoGroup', 'Create extension anyway'], got: ${JSON.stringify(warnings)}`);
            }
            const extDir = path.join(modelContentRoot, 'AxTableExtension');
            const createdFiles = fs.existsSync(extDir) ? fs.readdirSync(extDir).filter(f => /^XvsDemoGroup\./i.test(f)) : [];
            if (createdFiles.length) {
                throw new Error(`Expected no AxTableExtension files, found: ${createdFiles.join(', ')}`);
            }
            const baseTreeMsg = await waitFor(
                () => (panelMessages.get('XvsDemoGroup [Table]') || []).find(m => m.type === 'tree'),
                30000,
                'XvsDemoGroup [Table] designer tree',
            );
            if (!baseTreeMsg.data?.success) {
                throw new Error(`Base designer tree failed: ${JSON.stringify(baseTreeMsg)}`);
            }
            return { warning: modal.message, buttons: modal.items, openedPanel: 'XvsDemoGroup [Table]' };
        });

        await check('xpp.createExtension with Create extension anyway creates XvsDemoGroup.UiConfirmTest and opens extension designer', async () => {
            warnings.length = 0;
            inputs.length = 0;
            errors.length = 0;
            warningResponder = entry => {
                if (entry.items.includes('Create extension anyway')) { return 'Create extension anyway'; }
                if (entry.items.includes('Delete')) { return 'Delete'; }
                return undefined;
            };
            let validatedBadName = false;
            inputResponder = options => {
                if (options?.title === 'Create extension') {
                    if (typeof options.validateInput === 'function') {
                        validatedBadName = !!options.validateInput('BadNameWithoutPrefix') && !options.validateInput(UI_CONFIRM_EXT);
                    }
                    return UI_CONFIRM_EXT;
                }
                return undefined;
            };

            await vscode.commands.executeCommand('xpp.createExtension', { objectType: 'AxTable', entry: { name: 'XvsDemoGroup' } });

            if (errors.length) {
                throw new Error(`Unexpected error message: ${errors.join(' | ')}`);
            }
            const extFile = path.join(modelContentRoot, 'AxTableExtension', `${UI_CONFIRM_EXT}.xml`);
            if (!fs.existsSync(extFile)) {
                throw new Error(`Expected created file at ${extFile}; warnings=${JSON.stringify(warnings)} inputs=${JSON.stringify(inputs)}`);
            }
            const panelTitle = `${UI_CONFIRM_EXT} [Table Extension]`;
            const extTreeMsg = await waitFor(
                () => (panelMessages.get(panelTitle) || []).find(m => m.type === 'tree'),
                30000,
                `${panelTitle} designer tree`,
            );
            const panelErr = (panelMessages.get(panelTitle) || []).find(m => m.type === 'error');
            if (panelErr || !extTreeMsg.data?.success) {
                throw new Error(`Extension designer error: ${JSON.stringify(panelErr || extTreeMsg)}`);
            }

            // Delete XvsDemoGroup.UiConfirmTest right after asserting.
            await vscode.commands.executeCommand('xpp.deleteObject', { objectType: 'AxTableExtension', entry: { name: UI_CONFIRM_EXT } });
            if (fs.existsSync(extFile)) {
                throw new Error(`${extFile} still exists after xpp.deleteObject`);
            }
            return { createdAndDeleted: UI_CONFIRM_EXT, validatedBadName, openedPanel: panelTitle };
        });

        await check('xpp.createCodeExtension on same-model XvsDemoGroup warns and Open XvsDemoGroup cancels creation', async () => {
            warnings.length = 0;
            inputs.length = 0;
            errors.length = 0;
            warningResponder = entry => {
                if (entry.items.includes('Open XvsDemoGroup')) { return 'Open XvsDemoGroup'; }
                return undefined;
            };
            inputResponder = () => { throw new Error('Class name InputBox should not open when user picks Open XvsDemoGroup'); };

            await vscode.commands.executeCommand('xpp.createCodeExtension', { objectType: 'AxTable', entry: { name: 'XvsDemoGroup' } });

            if (errors.length) {
                throw new Error(`Unexpected error message: ${errors.join(' | ')}`);
            }
            const modal = warnings.find(wItem => wItem.options?.modal === true && wItem.items.includes('Open XvsDemoGroup') && wItem.items.includes('Create extension anyway'));
            if (!modal) {
                throw new Error(`Expected CoC same-model modal warning, got: ${JSON.stringify(warnings)}`);
            }
            const cocFile = path.join(modelContentRoot, 'AxClass', `${UI_COC_CLASS}.xml`);
            if (fs.existsSync(cocFile)) {
                throw new Error(`Expected no CoC class file at ${cocFile}`);
            }
            return { warning: modal.message, buttons: modal.items };
        });

        await check('xpp.tools.updateModel saves Description and InternalsVisibleTo (ApplicationSuite) to Descriptor\\testcust.xml', async () => {
            inputs.length = 0;
            picks.length = 0;
            errors.length = 0;
            let sawDescriptionBox = false;
            let sawFriendPackagesPick = false;

            inputResponder = options => {
                const title = options?.title ?? '';
                if (title === 'testcust: display name') {
                    return options.value || 'testcust';
                }
                if (title === 'testcust: description') {
                    sawDescriptionBox = true;
                    return UI_MODEL_DESC;
                }
                return undefined;
            };
            quickPickResponder = async (list, options) => {
                const title = options?.title ?? '';
                if (title === 'testcust: referenced packages') {
                    return list.filter(i => i.picked);
                }
                if (title === 'testcust: friend packages (InternalsVisibleTo)') {
                    sawFriendPackagesPick = true;
                    const appSuite = list.find(i => i.label === 'ApplicationSuite');
                    if (!appSuite) {
                        throw new Error(`ApplicationSuite not present in friend packages QuickPick (${list.length} items)`);
                    }
                    return [appSuite];
                }
                return list.find(i => i.label === 'testcust');
            };

            await vscode.commands.executeCommand('xpp.tools.updateModel', { model: { name: 'testcust' } });

            if (errors.length) {
                throw new Error(`Unexpected error during updateModel: ${errors.join(' | ')}`);
            }
            if (!sawDescriptionBox || !sawFriendPackagesPick) {
                throw new Error(`Prompts missed: sawDescriptionBox=${sawDescriptionBox}, sawFriendPackagesPick=${sawFriendPackagesPick}, inputs=${JSON.stringify(inputs)}, picks=${JSON.stringify(picks)}`);
            }

            const xml = fs.readFileSync(descriptorFile, 'utf8');
            if (!xml.includes(UI_MODEL_DESC) || !/<InternalsVisibleTo[\s\S]*ApplicationSuite[\s\S]*<\/InternalsVisibleTo>/.test(xml)) {
                throw new Error(`Descriptor XML missing Description or InternalsVisibleTo:\n${xml}`);
            }

            const [modelInfo] = await bridgeBatch(exe, config, [
                { action: 'get_model', body: { name: 'testcust' } },
            ]);
            if (!modelInfo?.success) {
                throw new Error(`get_model failed: ${JSON.stringify(modelInfo)}`);
            }
            if (modelInfo.description !== UI_MODEL_DESC) {
                throw new Error(`Expected get_model.description='${UI_MODEL_DESC}', got '${modelInfo.description}'`);
            }
            if (!Array.isArray(modelInfo.internalsVisibleTo) || !modelInfo.internalsVisibleTo.includes('ApplicationSuite')) {
                throw new Error(`Expected get_model.internalsVisibleTo to contain ApplicationSuite, got ${JSON.stringify(modelInfo.internalsVisibleTo)}`);
            }
            return {
                description: modelInfo.description,
                internalsVisibleTo: modelInfo.internalsVisibleTo,
            };
        });

        await check('xpp.openDesigner loads tree and properties for AxMap and AxMenuItemDisplayExtension without errors', async () => {
            errors.length = 0;

            const verifyDesigner = async (objectType, objectName, expectedPanelTitle) => {
                await vscode.commands.executeCommand('xpp.openDesigner', objectType, objectName);
                const treeMsg = await waitFor(
                    () => (panelMessages.get(expectedPanelTitle) || []).find(m => m.type === 'tree'),
                    30000,
                    `${expectedPanelTitle} tree message`,
                );
                const propsMsg = await waitFor(
                    () => (panelMessages.get(expectedPanelTitle) || []).find(m => m.type === 'properties'),
                    30000,
                    `${expectedPanelTitle} properties message`,
                );
                const errMsg = (panelMessages.get(expectedPanelTitle) || []).find(m => m.type === 'error');
                if (errMsg) {
                    throw new Error(`${expectedPanelTitle} posted error: ${JSON.stringify(errMsg)}`);
                }
                if (!treeMsg.data?.success || !treeMsg.data?.root) {
                    throw new Error(`${expectedPanelTitle} invalid tree payload: ${JSON.stringify(treeMsg)}`);
                }
                if (!propsMsg.data?.success || !Array.isArray(propsMsg.data?.properties)) {
                    throw new Error(`${expectedPanelTitle} invalid properties payload: ${JSON.stringify(propsMsg)}`);
                }
                return {
                    panel: expectedPanelTitle,
                    rootChildren: (treeMsg.data.root.children || []).length,
                    propertyCount: propsMsg.data.properties.length,
                };
            };

            const mapSummary = await verifyDesigner('AxMap', UI_MAP, `${UI_MAP} [Map]`);
            const miExtSummary = await verifyDesigner('AxMenuItemDisplayExtension', UI_MENU_ITEM_EXT, `${UI_MENU_ITEM_EXT} [Display Menu Item Extension]`);

            if (errors.length) {
                throw new Error(`Unexpected error messages during openDesigner: ${errors.join(' | ')}`);
            }
            return { mapSummary, miExtSummary };
        });
    } finally {
        // Restore VS Code window functions and clean up temporary artifacts/descriptor/project files.
        warningResponder = entry => entry.items.includes('Delete') ? 'Delete' : undefined;
        try {
            await vscode.commands.executeCommand('xpp.deleteObject', { objectType: 'AxMap', entry: { name: UI_MAP } });
            await vscode.commands.executeCommand('xpp.deleteObject', { objectType: 'AxMenuItemDisplayExtension', entry: { name: UI_MENU_ITEM_EXT } });
        } catch {
            // Fall back to direct cleanup if extension command fails.
        }
        w.createWebviewPanel = origCreateWebviewPanel;
        w.showWarningMessage = origShowWarningMessage;
        w.showInformationMessage = origShowInformationMessage;
        w.showErrorMessage = origShowErrorMessage;
        w.showInputBox = origShowInputBox;
        w.showQuickPick = origShowQuickPick;

        fs.writeFileSync(descriptorFile, originalDescriptorXml, 'utf8');
        for (const [projPath, content] of rnrprojSnapshots.entries()) {
            fs.writeFileSync(projPath, content, 'utf8');
        }
        for (const rel of [
            path.join(modelContentRoot, 'AxTableExtension', `${UI_CONFIRM_EXT}.xml`),
            path.join(modelContentRoot, 'AxMap', `${UI_MAP}.xml`),
            path.join(modelContentRoot, 'AxMenuItemDisplayExtension', `${UI_MENU_ITEM_EXT}.xml`),
        ]) {
            fs.rmSync(rel, { force: true });
        }
    }

    results.finished = true;
    save();
}

module.exports = { run };
