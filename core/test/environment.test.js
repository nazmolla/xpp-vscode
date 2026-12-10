const assert = require('assert/strict');
const fs = require('fs');
const os = require('os');
const path = require('path');
const { test } = require('node:test');
const core = require('../dist');
const { fakeTokens, fixture, replay, recorder } = require('./helpers');

const Url = 'https://contoso.crm.dynamics.com';

test('the connection check signs in interactively and runs every read-only setup step', async () => {
    const tokens = fakeTokens('abc');
    const http = replay(fixture('ude-check.json'));
    const out = recorder();
    let ok;
    try {
        ok = await core.checkUdeConnection(Url, tokens, out.log);
    } finally {
        http.restore();
    }
    assert.equal(ok, true);
    assert.equal(http.remaining(), 0);
    assert.deepEqual(tokens.calls, [{ resource: Url, interactive: true }]);
    const assets = http.requests.filter(r => r.url.startsWith('https://developertools'));
    assert.ok(assets.every(r => r.headers.Authorization === 'Bearer abc' && r.headers.dataverseEnvironmentUri === `${Url}/`));
    assert.deepEqual(out.lines, [
        '1. Signed in.',
        '2. Environment: type OnlineDev, application 10.0.2790.108, platform 7.0.7996.141, F&O https://contoso.operations.dynamics.com',
        '3. PackagesLocalDirectory.zip: download link OK, 8.50 GB',
        '3. DYNAMICSXREFDB.bak: download link OK',
        '3. Microsoft.Dynamics.FinOps.ToolsVS2022.vsix: download link OK, 0.50 GB',
        'All read-only setup steps succeeded.',
    ]);
});

test('the connection check stops at an environment that is not a unified developer environment', async () => {
    const recordings = fixture('ude-check.json').slice(0, 3);
    recordings[2].response.body.applicationdeploymenttype = 'Sandbox';
    const http = replay(recordings);
    const out = recorder();
    try {
        assert.equal(await core.checkUdeConnection(Url, fakeTokens(), out.log), false);
    } finally {
        http.restore();
    }
    assert.equal(out.lines.at(-1), '   Not a unified developer environment (OnlineDev); setup would stop here.');
});

test('environments come from XPPConfig, the newest configuration of each org', async () => {
    const appData = fs.mkdtempSync(path.join(os.tmpdir(), 'fno-core-env-'));
    const saved = process.env.LOCALAPPDATA;
    process.env.LOCALAPPDATA = appData;
    try {
        const folder = path.join(appData, 'Microsoft', 'Dynamics365', 'XPPConfig');
        fs.mkdirSync(folder, { recursive: true });
        const write = (name, json) => fs.writeFileSync(path.join(folder, name), '\uFEFF' + JSON.stringify(json));
        write('contoso___10.0.2000.1.json', { FrameworkDirectory: 'C:\\old', CloudInstanceURL: 'https://contoso.operations.dynamics.com' });
        write('contoso___10.0.2790.108.json', {
            FrameworkDirectory: 'C:\\PLD', ModelStoreFolder: 'C:\\Custom', ReferencePackagesPaths: ['C:\\PLD'], RuntimePackagesDirectory: 'C:\\Links',
            CrossReferencesDbServerName: '(LocalDB)\\MSSQLLocalDB', CrossReferencesDatabaseName: 'XRef_contoso', CloudInstanceURL: 'https://contoso.operations.dynamics.com/',
        });
        write('fabrikam___10.0.2790.108.json', { FrameworkDirectory: 'C:\\F' });
        fs.writeFileSync(path.join(folder, 'notes.txt'), '');

        const all = await core.listEnvironments();
        assert.deepEqual(all.map(e => `${e.org} ${e.applicationVersion} ${e.finOpsUrl ?? '-'}`), ['contoso 10.0.2790.108 https://contoso.operations.dynamics.com', 'fabrikam 10.0.2790.108 -']);

        const env = await core.loadEnvironment('contoso.crm3.dynamics.com', { readRegistry: async () => undefined });
        assert.equal(env.name, 'contoso');
        assert.equal(env.binDirectory, path.join('C:\\PLD', 'bin'));
        assert.equal(env.modelStoreFolder, 'C:\\Custom');
        assert.equal(env.applicationVersion, '10.0.2790.108');
        assert.equal(env.dataverseUrl, 'contoso.crm3.dynamics.com');
        assert.equal(env.local, false);
        assert.equal(core.orgName('https://Contoso.crm3.dynamics.com/main.aspx'), 'contoso');
    } finally {
        process.env.LOCALAPPDATA = saved;
        fs.rmSync(appData, { recursive: true, force: true });
    }
});

/** A temporary LOCALAPPDATA with an XPPConfig folder; write(name, json) adds a configuration. */
async function withXppConfig(run) {
    const appData = fs.mkdtempSync(path.join(os.tmpdir(), 'fno-core-cfg-'));
    const saved = process.env.LOCALAPPDATA;
    process.env.LOCALAPPDATA = appData;
    const folder = path.join(appData, 'Microsoft', 'Dynamics365', 'XPPConfig');
    fs.mkdirSync(folder, { recursive: true });
    const write = (name, json) => {
        fs.writeFileSync(path.join(folder, name), JSON.stringify(json));
        return path.join(folder, name);
    };
    try {
        await run({ appData, folder, write });
    } finally {
        process.env.LOCALAPPDATA = saved;
        fs.rmSync(appData, { recursive: true, force: true });
    }
}

const Contoso = 'https://Contoso.operations.dynamics.com/namespaces/AXSF/';
const ude = (extra = {}) => ({ FrameworkDirectory: 'C:\\PLD', RuntimePackagesDirectory: 'C:\\Links', CloudInstanceURL: Contoso, ...extra });

test('configurations are grouped by the org of CloudInstanceURL, newest of each name', async () => {
    await withXppConfig(async ({ write }) => {
        write('contoso___10.0.2790.108.json', ude({ ModelStoreFolder: 'C:\\Custom' }));
        write('Repo-A___10.0.2000.1.json', ude({ ModelStoreFolder: 'C:\\Old' }));
        write('Repo-A___10.0.2790.108.json', ude({ ModelStoreFolder: 'C:\\RepoA' }));
        write('fabrikam___10.0.2790.108.json', ude({ CloudInstanceURL: 'fabrikam.operations.dynamics.com' }));

        assert.equal(core.normalizeFinOpsUrl(Contoso), 'https://contoso.operations.dynamics.com');
        assert.equal(core.normalizeFinOpsUrl('  '), undefined);
        const environments = await core.listEnvironments();
        assert.deepEqual(environments.map(e => `${e.org} ${path.basename(e.configFile)} ${e.finOpsUrl}`), [
            'contoso contoso___10.0.2790.108.json https://contoso.operations.dynamics.com',
            'fabrikam fabrikam___10.0.2790.108.json https://fabrikam.operations.dynamics.com',
        ]);
        const configs = await core.listConfigurations('contoso');
        assert.deepEqual(configs.map(c => `${c.name} ${c.applicationVersion} ${c.canonical} ${c.modelStoreFolder}`), [
            'contoso 10.0.2790.108 true C:\\Custom',
            'Repo-A 10.0.2790.108 false C:\\RepoA',
        ]);
    });
});

test('the configuration of an environment: workspace choice, then Visual Studio\'s when it is this environment\'s, then its own', async () => {
    await withXppConfig(async ({ folder, write }) => {
        const own = write('contoso___10.0.2790.108.json', ude());
        const repoOld = write('Repo-A___10.0.2000.1.json', ude());
        const repo = write('Repo-A___10.0.2790.108.json', ude());
        const repoB = write('Repo-B___10.0.2790.108.json', ude());
        const other = write('fabrikam___10.0.2790.108.json', ude({ CloudInstanceURL: 'https://fabrikam.operations.dynamics.com' }));
        const registry = file => async name => name === 'CurrentMetadataConfig' ? file : undefined;
        const load = (configFile, registered) => core.loadEnvironment('https://contoso.crm.dynamics.com', { configFile, readRegistry: registry(registered) });

        let env = await load(repoB, repo);
        assert.deepEqual([env.configFile, env.configurationSource, env.configurationName, env.name], [repoB, 'workspace', 'Repo-B', 'contoso']);
        env = await load(undefined, repo);
        assert.deepEqual([env.configFile, env.configurationSource], [repo, 'registry']);
        env = await load(undefined, other);
        assert.deepEqual([env.configFile, env.configurationSource], [own, 'environment']);
        // A choice that was deleted or belongs to another environment falls back.
        env = await load(path.join(folder, 'Gone___10.0.2790.108.json'), repo);
        assert.deepEqual([env.configFile, env.configurationSource], [repo, 'registry']);
        env = await load(other, undefined);
        assert.deepEqual([env.configFile, env.configurationSource], [own, 'environment']);
        // An older version of the chosen configuration moves on to its newest.
        env = await load(repoOld, undefined);
        assert.deepEqual([env.configFile, env.applicationVersion], [repo, '10.0.2790.108']);

        // Without a selected environment: an explicit workspace configuration wins before reading the registry; otherwise Visual Studio's configuration.
        env = await core.loadEnvironment(undefined, { configFile: repoB, readRegistry: async () => { throw new Error('registry should not be read'); } });
        assert.deepEqual([env.configFile, env.configurationSource, env.name, env.dataverseUrl], [repoB, 'workspace', 'contoso', undefined]);
        env = await core.loadEnvironment(undefined, { readRegistry: registry(repo) });
        assert.deepEqual([env.configFile, env.configurationSource, env.name, env.dataverseUrl], [repo, 'registry', 'contoso', undefined]);
    });
});

test('New Configuration copies the environment with its own custom folder and runtime links', async () => {
    await withXppConfig(async ({ appData, folder, write }) => {
        const pld = path.join(appData, 'PLD');
        fs.mkdirSync(path.join(pld, 'bin'), { recursive: true });
        const source = write('contoso___10.0.2790.108.json', ude({
            FrameworkDirectory: pld, ReferencePackagesPaths: [pld], ModelStoreFolder: path.join(appData, 'Custom'),
            RuntimePackagesDirectory: path.join(appData, 'Microsoft', 'Dynamics365', 'RuntimeSymLinks', 'contoso_Repo-A'),
            CrossReferencesDbServerName: '(LocalDB)\\MSSQLLocalDB', CrossReferencesDatabaseName: 'XRef_contoso', DefaultCompany: 'USMF',
        }));
        assert.match(core.validateConfigurationName('a___b'), /___/);
        assert.equal(core.validateConfigurationName('Repo-A'), undefined);

        const models = path.join(appData, 'RepoA', 'Metadata');
        const created = await core.createConfiguration({ source, name: 'Repo-A', modelStoreFolder: models });
        assert.equal(created.configFile, path.join(folder, 'Repo-A___10.0.2790.108.json'));
        const json = JSON.parse(fs.readFileSync(created.configFile, 'utf8'));
        for (const member of Object.keys(core.TemplateDefaults)) {
            assert.ok(member in json, member);
        }
        assert.equal(json.ModelStoreFolder, models);
        assert.equal(json.DebugSourceFolder, models);
        assert.equal(json.CrossReferencesDatabaseName, 'XRef_contoso');
        assert.equal(json.DefaultCompany, 'USMF');
        assert.match(json.Description, /by F&O Studio for VS Code/);
        // The source's links already use the natural name, so the new ones get their own folder.
        assert.equal(created.runtimePackagesDirectory, path.join(appData, 'Microsoft', 'Dynamics365', 'RuntimeSymLinks', 'contoso_Repo-A1'));
        assert.equal(fs.realpathSync(path.join(created.runtimePackagesDirectory, 'ZZZZ__Metadata')), fs.realpathSync(models));
        assert.equal(fs.realpathSync(path.join(created.runtimePackagesDirectory, 'bin')), fs.realpathSync(path.join(pld, 'bin')));
        assert.equal(fs.readFileSync(source, 'utf8').includes('Repo-A1'), false);

        await assert.rejects(core.createConfiguration({ source, name: 'Repo-A' }), /already exists/);
        await assert.rejects(core.createConfiguration({ source, name: 'Repo-B', modelStoreFolder: pld }), /PackagesLocalDirectory/);
        const separate = await core.createConfiguration({ source, name: 'Repo-C', crossReferencesDatabaseName: 'XRef_repoC' });
        assert.equal(JSON.parse(fs.readFileSync(separate.configFile, 'utf8')).CrossReferencesDatabaseName, 'XRef_repoC');
        assert.ok(fs.existsSync(separate.modelStoreFolder));
        fs.rmSync(separate.modelStoreFolder, { recursive: true, force: true });
        assert.deepEqual((await core.listConfigurations('contoso')).map(c => c.name), ['contoso', 'Repo-A', 'Repo-C']);
    });
});

test('runtime links: reference folders with the same name both get a link; a failed link leaves nothing behind', async () => {
    const root = fs.mkdtempSync(path.join(os.tmpdir(), 'fno-core-links-'));
    try {
        const one = path.join(root, 'A', 'Packages'), two = path.join(root, 'B', 'Packages'), bin = path.join(root, 'bin'), custom = path.join(root, 'Custom');
        for (const d of [one, two, bin, custom]) fs.mkdirSync(d, { recursive: true });
        const links = await core.createRuntimeLinks(path.join(root, 'Links'), [one, two], custom, bin);
        assert.equal(fs.realpathSync(path.join(links, 'Packages')), fs.realpathSync(one));
        assert.equal(fs.realpathSync(path.join(links, 'Packages_2')), fs.realpathSync(two));
        assert.equal(fs.realpathSync(path.join(links, 'ZZZZ__Custom')), fs.realpathSync(custom));

        await assert.rejects(core.createRuntimeLinks(path.join(root, 'Broken'), [one], custom, path.join(root, 'missing\u0000')));
        assert.equal(fs.existsSync(path.join(root, 'Broken')), false);
        assert.ok(fs.existsSync(path.join(one)));
    } finally {
        fs.rmSync(root, { recursive: true, force: true });
    }
});

test('deployed versus built', () => {
    assert.equal(core.deployStaleness(undefined), undefined);
    assert.equal(core.deployStaleness({ deployedAt: 5 }), undefined);
    assert.equal(core.deployStaleness({ builtAt: 5, deployedAt: 6 }).stale, false);
    const stale = core.deployStaleness({ builtAt: 7, deployedAt: 6 });
    assert.equal(stale.stale, true);
    assert.equal(core.staleDeployMessage('testcust', stale), `testcust was built (${new Date(7).toLocaleString()}) after its last deploy (${new Date(6).toLocaleString()}).`);
    assert.equal(core.staleDeployMessage('testcust', core.deployStaleness({ builtAt: 7 })), `testcust was built (${new Date(7).toLocaleString()}) but not deployed from this machine yet.`);
    assert.equal(core.deployStateKey('Contoso', 'TestCust'), 'contoso/testcust');
});

const machine = (overrides = {}) => ({
    windowsBuild: async () => 26100, is64Bit: () => true, tarExists: () => true,
    dotnetRelease: async () => 533509, sqlLocalDbExe: async () => 'C:\\SQL\\SqlLocalDB.exe', sqlInstances: async () => [],
    sqlReachable: async () => ({ ok: true }), freeBytes: async () => 100 * 1024 ** 3, ...overrides,
});
const byId = list => Object.fromEntries(list.map(p => [p.id, p]));

test('prerequisites: a ready machine passes every check', async () => {
    const status = await core.checkPrerequisites({ serverExe: 'server.exe', probe: machine() });
    assert.deepEqual(status.map(p => `${p.id} ${p.ok}`), ['windows true', 'tar true', 'dotnetFramework true', 'localDb true', 'diskSpace true']);
});

test('prerequisites: missing LocalDB and .NET Framework are installed, a stopped LocalDB is started, the rest is up to the user', async () => {
    let status = byId(await core.checkPrerequisites({ serverExe: 'server.exe', probe: machine({ sqlLocalDbExe: async () => undefined, sqlReachable: async () => ({ ok: false }), dotnetRelease: async () => 461808 }) }));
    assert.equal(status.localDb.fix, 'install');
    assert.match(status.localDb.infoUrl, /id=108836/);
    assert.equal(status.dotnetFramework.fix, 'install');

    status = byId(await core.checkPrerequisites({ serverExe: 'server.exe', probe: machine({ sqlReachable: async () => ({ ok: false, message: 'timeout' }) }) }));
    assert.deepEqual([status.localDb.ok, status.localDb.fix], [false, 'start']);
    assert.match(status.localDb.detail, /timeout/);

    status = byId(await core.checkPrerequisites({ probe: machine({ windowsBuild: async () => 10240, tarExists: () => false, freeBytes: async () => 2 * 1024 ** 3 }) }));
    for (const id of ['windows', 'tar', 'diskSpace']) {
        assert.deepEqual([status[id].ok, status[id].fix], [false, undefined], id);
    }
});

test('cross references use any SQL Server that answers: the configuration\'s, LocalDB, then installed instances (full or Express)', async () => {
    const tried = [];
    const probe = answering => ({ sqlInstances: async () => ['.', '.\\SQLEXPRESS'], sqlReachable: async (_exe, server) => { tried.push(server); return { ok: server === answering }; } });
    assert.equal(await core.findCrossReferenceServer('server.exe', 'SQLBOX\\DEV', probe('.')), '.');
    assert.deepEqual(tried, ['SQLBOX\\DEV', '(LocalDB)\\MSSQLLocalDB', '.']);
    assert.equal(await core.findCrossReferenceServer('server.exe', undefined, probe('.\\SQLEXPRESS')), '.\\SQLEXPRESS');
    assert.equal(await core.findCrossReferenceServer('server.exe', undefined, probe('none')), undefined);

    const status = await core.checkPrerequisites({ serverExe: 'server.exe', probe: machine({ sqlLocalDbExe: async () => undefined, ...probe('.\\SQLEXPRESS') }) });
    const sql = status.find(p => p.id === 'localDb');
    assert.deepEqual([sql.ok, sql.fix], [true, undefined]);

    assert.equal(core.sqlServiceAccount('.'), 'NT SERVICE\\MSSQLSERVER');
    assert.equal(core.sqlServiceAccount('.\\SQLEXPRESS'), 'NT SERVICE\\MSSQL$SQLEXPRESS');
    assert.equal(core.sqlServiceAccount('(LocalDB)\\MSSQLLocalDB'), undefined);
    assert.equal(core.sqlServiceAccount('otherhost\\SQL'), undefined);
});