// Smoke test of the BI & Fabric analytics UI commands and LM tools in a real VS Code extension host.
// Run: node scripts/run-smoke.js analyticsSmoke
const vscode = require('vscode');
const fs = require('fs');
const os = require('os');
const path = require('path');

const sleep = ms => new Promise(r => setTimeout(r, ms));

async function run() {
    const results = {};
    const out = process.env.XPP_SMOKE_OUT || path.join(os.tmpdir(), 'xpp-analytics.json');
    const save = () => fs.writeFileSync(out, JSON.stringify(results, null, 2));
    const check = async (name, fn) => {
        const t0 = Date.now();
        try { results[name] = { ok: true, value: await fn(), ms: Date.now() - t0 }; }
        catch (err) { results[name] = { ok: false, error: String(err && err.stack || err), ms: Date.now() - t0 }; }
        save();
    };

    const withPrompts = async (picks, inputs, fn) => {
        const origPick = vscode.window.showQuickPick;
        const origInput = vscode.window.showInputBox;
        let pi = 0, ii = 0;
        vscode.window.showQuickPick = async (items) => {
            const list = await Promise.resolve(items);
            const want = picks[pi++];
            if (typeof want === 'number') return list[want];
            return list.find(i => (typeof i === 'string' ? i : i.label).includes(want)) ?? list[0];
        };
        vscode.window.showInputBox = async () => inputs[ii++];
        try { return await fn(); }
        finally {
            vscode.window.showQuickPick = origPick;
            vscode.window.showInputBox = origInput;
        }
    };

    const ext = vscode.extensions.getExtension('MNazmi.xpp-vscode');
    await ext.activate();
    await sleep(3000);

    await check('commands registered', async () => {
        const all = await vscode.commands.getCommands(true);
        const expected = [
            'xpp.exportDataDictionary', 'xpp.planFabricLink', 'xpp.assessBiMigration',
            'xpp.generateSemanticModel', 'xpp.draftBiSecurity', 'xpp.database.reconcileSuite',
        ];
        const missing = expected.filter(c => !all.includes(c));
        if (missing.length) throw new Error('Missing commands: ' + missing.join(', '));
        return expected;
    });

    await check('LM tool xpp_reconcile_data registered', async () => {
        const tools = (vscode.lm?.tools ?? []).map(t => t.name);
        if (!tools.includes('xpp_reconcile_data')) throw new Error('xpp_reconcile_data not found in vscode.lm.tools');
        return 'xpp_reconcile_data';
    });

    await check('bi-fabric agent contributed', async () => {
        const agents = (ext.packageJSON.contributes.chatAgents ?? []).map(a => a.path);
        if (!agents.some(p => p.includes('bi-fabric'))) throw new Error('bi-fabric agent not in package.json');
        return 'agents/bi-fabric.agent.md';
    });

    await check('Export Data Dictionary (CustTable)', async () => {
        await withPrompts(['Markdown'], ['en-US'], () =>
            vscode.commands.executeCommand('xpp.exportDataDictionary', { item: { objectType: 'AxTable', objectName: 'CustTable' } }));
        const text = vscode.window.activeTextEditor?.document.getText() ?? '';
        if (!text.includes('# F&O Reporting Data Dictionary') || !text.includes('## CustTable')) {
            throw new Error('Unexpected data dictionary output: ' + text.slice(0, 200));
        }
        return `${text.length} chars`;
    });

    await check('Plan Fabric Link (DirPerson)', async () => {
        await withPrompts(['Link to Microsoft Fabric'], [], () =>
            vscode.commands.executeCommand('xpp.planFabricLink', { item: { objectType: 'AxTable', objectName: 'DirPerson' } }));
        const text = vscode.window.activeTextEditor?.document.getText() ?? '';
        if (!text.includes('`DirPerson`') || !text.includes('`DirPartyTable`')) {
            throw new Error('Unexpected Fabric Link plan: ' + text.slice(0, 200));
        }
        return `${text.length} chars`;
    });

    await check('Assess BYOD & Entity Store Migration', async () => {
        await withPrompts(['Specific entities / measurements…', 'Markdown'], ['CustCustomerV3Entity', 'QMSCAPACaseMeasure'], () =>
            vscode.commands.executeCommand('xpp.assessBiMigration'));
        const text = vscode.window.activeTextEditor?.document.getText() ?? '';
        if (!text.includes('Track A: BYOD Migration') || !text.includes('Track B: Entity Store')) {
            throw new Error('Unexpected migration assessment: ' + text.slice(0, 200));
        }
        return `${text.length} chars`;
    });

    await check('Generate Semantic Model (TMDL)', async () => {
        await withPrompts(['Direct Lake', 'Open summary only'], ['SalesTestModel', 'en-US'], () =>
            vscode.commands.executeCommand('xpp.generateSemanticModel', { item: { objectType: 'AxTable', objectName: 'CustTable' } }));
        const text = vscode.window.activeTextEditor?.document.getText() ?? '';
        if (!text.includes('Semantic Model Generated (TMDL)') || !text.includes('Power BI Authoring MCP')) {
            throw new Error('Unexpected TMDL output: ' + text.slice(0, 200));
        }
        return `${text.length} chars`;
    });

    await check('Draft BI Row-Level Security', async () => {
        await withPrompts(['Both', 'Direct Lake', 'Open summary only'], ['SalesClerk', 'CustTable', 'en-US'], () =>
            vscode.commands.executeCommand('xpp.draftBiSecurity'));
        const text = vscode.window.activeTextEditor?.document.getText() ?? '';
        if (!text.includes('role SalesClerk') || !text.includes('CREATE SECURITY POLICY') || !text.includes("N'SalesClerk'")) {
            throw new Error('Unexpected RLS output: ' + text.slice(0, 200));
        }
        return `${text.length} chars`;
    });

    results.finished = true;
    save();
}

module.exports = { run };
