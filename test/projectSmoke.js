// Project workspaces in a real extension host: node test/runInDownloadedCode.js test/projectSmoke.js
// Without XPP_TEST_WORKSPACE: an old user-level xpp.project is not opened at startup (it becomes a recent project), and the
// project workspace file has the project and model folders. With XPP_TEST_WORKSPACE (the runner opens that workspace):
// the window has the project and both folders. Results go to XPP_SMOKE_OUT (default %TEMP%\xpp-project.json).
const vscode = require('vscode');
const fs = require('fs');
const os = require('os');
const path = require('path');

const ProjectFile = 'C:\\Users\\Mohamed Nazmi\\source\\repos\\TestProj\\TestProj.rnrproj';

async function run() {
    const results = {};
    const out = process.env.XPP_SMOKE_OUT || path.join(os.tmpdir(), 'xpp-project.json');
    const save = () => fs.writeFileSync(out, JSON.stringify(results, null, 2));
    const check = async (name, fn) => {
        try { results[name] = { ok: true, value: await fn() }; }
        catch (err) { results[name] = { ok: false, error: String(err && err.stack || err) }; }
        save();
    };
    const workspace = process.env.XPP_TEST_WORKSPACE;
    const config = () => vscode.workspace.getConfiguration('xpp');

    // Before the run, put what earlier versions left behind into the test profile's user settings:
    // "xpp.project": the TestProj path (xpp-test-electron-ud\User\settings.json).
    await vscode.extensions.getExtension('MNazmi.xpp-vscode').activate();
    const project = require(path.resolve(__dirname, '..', 'out', 'project.js'));
    const aot = require(path.resolve(__dirname, '..', 'out', 'aot.js'));
    const envMod = require(path.resolve(__dirname, '..', 'out', 'environment.js'));
    let tmpCfg;
    if (!(await aot.listModels()).some(m => m.name.toLowerCase() === 'testcust') && fs.existsSync('C:\\CustomXppMetadata2vxeu0wu.5pd')) {
        const activeEnv = await envMod.readActiveEnvironment();
        const raw = JSON.parse(fs.readFileSync(activeEnv.configFile, 'utf8'));
        raw.ModelStoreFolder = 'C:\\CustomXppMetadata2vxeu0wu.5pd';
        raw.DebugSourceFolder = 'C:\\CustomXppMetadata2vxeu0wu.5pd';
        tmpCfg = path.join(os.tmpdir(), 'xpp-project-smoke-cfg.json');
        fs.writeFileSync(tmpCfg, JSON.stringify(raw, null, 2));
        await envMod.useConfiguration(tmpCfg);
    }

    if (!workspace) {
        await check('startup opens no project, even with an old user setting', async () => {
            for (let i = 0; i < 20 && config().inspect('project').globalValue; i++) await new Promise(r => setTimeout(r, 250));
            const active = await project.findActiveProject();
            const global = config().inspect('project').globalValue;
            if (active || global) throw new Error(`active=${active} global=${global}`);
            return 'no project';
        });
        await check('the project workspace has the project and model folders', async () => {
            const state = new Map();
            const storage = vscode.Uri.file(path.join(os.tmpdir(), 'xpp-project-test'));
            const context = { globalState: { get: (k, d) => state.has(k) ? state.get(k) : d, update: async (k, v) => { state.set(k, v); } }, globalStorageUri: storage };
            const workspaces = new project.ProjectWorkspaces(context);
            const uri = await workspaces.prepare(ProjectFile);
            if (uri.fsPath.toLowerCase().startsWith(storage.fsPath.toLowerCase())) throw new Error('workspace file in global storage: ' + uri.fsPath);
            const content = JSON.parse(fs.readFileSync(uri.fsPath, 'utf8'));
            if (content.settings['xpp.project'] !== ProjectFile || content.folders.length !== 2
                || content.folders[0].path !== path.dirname(ProjectFile) || !/testcust/i.test(content.folders[1].path)) throw new Error(JSON.stringify(content));
            await workspaces.remember(ProjectFile);
            await workspaces.remember('C:\\missing\\Gone.rnrproj');
            await workspaces.remember(ProjectFile);
            const recent = await workspaces.recent();
            if (recent.length !== 1 || recent[0] !== ProjectFile) throw new Error(JSON.stringify(recent));
            fs.writeFileSync(path.join(os.tmpdir(), 'xpp-project-workspace.txt'), uri.fsPath);
            return { workspace: uri.fsPath, content, recent };
        });
        await check('Open Recent, Close Project and xpp_deploy tool are registered', async () => {
            const commands = await vscode.commands.getCommands(true);
            for (const c of ['xpp.openRecentProject', 'xpp.closeProject', 'xpp.openProject', 'xpp.selectProject'])
                if (!commands.includes(c)) throw new Error('missing ' + c);
            if (!vscode.lm.tools.find(t => t.name === 'xpp_deploy')) throw new Error('xpp_deploy language model tool missing');
            return true;
        });
    } else {
        await check('the project workspace opens the project and both folders', async () => {
            const active = await project.findActiveProject();
            const folders = (vscode.workspace.workspaceFolders ?? []).map(f => `${f.name} = ${f.uri.fsPath}`);
            if (active !== ProjectFile || folders.length !== 2) throw new Error(JSON.stringify({ active, folders }));
            const schemes = (vscode.workspace.workspaceFolders ?? []).map(f => f.uri.scheme).concat(vscode.workspace.workspaceFile?.scheme ?? '');
            if (schemes.some(s => s !== 'file')) throw new Error('non-file workspace URIs (Copilot fails on them): ' + schemes.join(', '));
            return { active, folders };
        });
        await check('switching or agent-selecting a project loads it in the current window and updates the state file', async () => {
            const demoProject = 'C:\\Users\\Mohamed Nazmi\\source\\repos\\XvsDemo\\XvsDemo.rnrproj';
            if (!fs.existsSync(demoProject)) return 'skipped (XvsDemo not present)';
            const state = new Map();
            const context = { globalState: { get: (k, d) => state.has(k) ? state.get(k) : d, update: async (k, v) => { state.set(k, v); } }, globalStorageUri: vscode.Uri.file(path.join(os.tmpdir(), 'xpp-project-test2')) };
            const workspaces = new project.ProjectWorkspaces(context);
            let fired = 0;
            const sub = project.onDidChangeProject(() => { fired++; });
            try {
                await workspaces.useFromAgent(demoProject);
                const afterAgent = await project.findActiveProject();
                const stateText = fs.readFileSync(project.projectStateFilePath(), 'utf8').trim();
                if (afterAgent !== demoProject || stateText !== demoProject || fired < 1) {
                    throw new Error(JSON.stringify({ afterAgent, stateText, fired }));
                }
                await workspaces.open(ProjectFile);
                const afterOpen = await project.findActiveProject();
                if (afterOpen !== ProjectFile) throw new Error('open did not switch in current window: ' + afterOpen);
                return { afterAgent, afterOpen, fired };
            } finally {
                sub.dispose();
            }
        });
    }
    if (tmpCfg) fs.rmSync(tmpCfg, { force: true });
    results.finished = true;
    save();
}

module.exports = { run };
