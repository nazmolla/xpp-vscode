const assert = require('assert/strict');
const fs = require('fs');
const os = require('os');
const path = require('path');
const { test } = require('node:test');
const core = require('../dist');
const { fakeTokens, fixture, replay, recorder } = require('./helpers');

const Url = 'https://contoso.crm.dynamics.com';

test('connect asks the token provider interactively for the org URL', async () => {
    const tokens = fakeTokens('abc');
    const dv = await core.Dataverse.connect('contoso.crm.dynamics.com/', tokens);
    assert.equal(dv.url, Url);
    assert.deepEqual(tokens.calls, [{ resource: Url, interactive: true }]);

    const http = replay([{ request: { method: 'GET', url: '/api/data/v9\\.2/WhoAmI$' }, response: { body: { UserId: 'u' } } }]);
    try {
        assert.deepEqual(await dv.json('GET', 'WhoAmI'), { UserId: 'u' });
        assert.equal(http.requests[0].headers.Authorization, 'Bearer abc');
        assert.equal(http.requests[0].headers['OData-Version'], '4.0');
    } finally {
        http.restore();
    }
});

test('connect fails when the provider has no token', async () => {
    await assert.rejects(core.Dataverse.connect(Url, { getToken: async () => undefined }), /Not signed in to https:\/\/contoso\.crm\.dynamics\.com\./);
});

test('errors carry the Dataverse message and no query string', async () => {
    const dv = new core.Dataverse(Url, `${Url}/api/data/v9.2`, 't');
    const http = replay([{ request: { method: 'GET', url: 'accounts' }, response: { status: 403, body: { error: { code: '0x80040220', message: 'Principal user is missing prvReadAccount privilege.' } } } }]);
    try {
        await assert.rejects(dv.json('GET', 'accounts?$top=1'), { message: 'GET accounts returned 403: Principal user is missing prvReadAccount privilege.' });
    } finally {
        http.restore();
    }
});

test('network errors name the host, never the URL', async () => {
    const original = globalThis.fetch;
    globalThis.fetch = async () => { throw Object.assign(new TypeError('fetch failed'), { cause: { code: 'ENOTFOUND' } }); };
    try {
        await assert.rejects(core.httpFetch('https://blob.example.net/file?sig=secret'),
            { message: 'Cannot reach blob.example.net: the host name does not resolve; check the URL, DNS or proxy (ENOTFOUND).' });
    } finally {
        globalThis.fetch = original;
    }
});

test('URL helpers', async () => {
    assert.equal(core.normalizeDataverseUrl(' contoso.crm.dynamics.com// '), Url);
    assert.equal(core.validateDataverseUrl('https://make.powerapps.com/environments/x')?.startsWith('That is a portal page.'), true);
    assert.equal(core.validateDataverseUrl(Url), undefined);
    assert.equal(await core.resolveDataverseUrl(`${Url}/main.aspx`), Url);
});

test('deploy packages: zip, row, upload, deploy action, job polling', async () => {
    const store = fs.mkdtempSync(path.join(os.tmpdir(), 'fno-core-deploy-'));
    try {
        fs.mkdirSync(path.join(store, 'TestPkg', 'bin'), { recursive: true });
        fs.mkdirSync(path.join(store, 'TestPkg', 'BuildLogs'), { recursive: true });
        fs.writeFileSync(path.join(store, 'TestPkg', 'bin', 'Dynamics.AX.TestPkg.dll'), 'dll');
        fs.writeFileSync(path.join(store, 'TestPkg', 'BuildLogs', 'build.log'), 'log');
        fs.writeFileSync(path.join(store, 'TestPkg', 'bin', 'BuildModelResult.xml'), 'x');
        fs.mkdirSync(path.join(store, 'NotBuilt'));

        const packages = await core.builtPackages(store);
        assert.deepEqual(packages, [{ name: 'TestPkg', folder: path.join(store, 'TestPkg') }]);

        const http = replay(fixture('deploy.json'));
        const out = recorder();
        try {
            const dv = new core.Dataverse(Url, `${Url}/api/data/v9.2`, 't');
            await core.deployPackages(dv, packages, 'Module', { log: out.log, progress: out.report, pollIntervalMs: 1 });
        } finally {
            http.restore();
        }
        assert.equal(http.remaining(), 0);

        const row = JSON.parse(http.requests[3].body);
        // A module sync crashes the environment's Setup.exe on the module list's braces (#23): it is deployed with a full sync.
        assert.deepEqual(row, {
            msprov_name: 'TestPkg_1_0_0_1_managed.zip',
            msprov_buildtype: 0,
            msprov_packagetype: 0,
            msprov_dbsyncoptions: 1,
            msprov_dbsyncvalue: '',
        });

        const upload = http.requests[4];
        assert.equal(upload.headers['x-ms-file-name'], 'TestPkg_1_0_0_1_managed.zip');
        assert.equal(upload.headers['Content-Type'], 'application/octet-stream');
        const zip = upload.body.toString('latin1');
        assert.ok(zip.startsWith('PK'));
        assert.ok(zip.includes('TestPkg/bin/Dynamics.AX.TestPkg.dll'));
        assert.ok(zip.includes('fnomoduledefinition.json'));
        assert.ok(!zip.includes('BuildLogs/build.log'), 'BuildLogs is not deployed');
        assert.ok(!zip.includes('BuildModelResult.xml'), 'build results are not deployed');

        assert.deepEqual(JSON.parse(http.requests[5].body), {
            finopspackages: [{ '@odata.type': 'Microsoft.Dynamics.CRM.msprov_fnopackage', msprov_fnopackageid: '0b7e8a52-3c1d-4f6e-9a8b-7c6d5e4f3a21' }],
            buildtype: 0,
            packagetype: 0,
        });

        assert.deepEqual(out.lines, [
            "A module sync of TestPkg fails on the environment's setup; the deployment runs a full database sync instead.",
            `Packaging TestPkg from ${path.join(store, 'TestPkg')}…`,
            out.lines[2],
            'Deployment started (system job 9c8b7a65-4d3e-2f1a-0b9c-8d7e6f5a4b3c). This usually takes several minutes, longer with the database sync.',
            '  deployment: Waiting',
            '  deployment: In Progress',
            '  deployment: Succeeded',
        ]);
        assert.match(out.lines[2], /^Uploading TestPkg_1_0_0_1_managed\.zip \(\d+ KB\)…$/);
        assert.deepEqual(out.progress, out.lines.map(l => l.trim()));
    } finally {
        fs.rmSync(store, { recursive: true, force: true });
    }
});

test('a failed database sync reports both job messages and the errors of its operation log', async () => {
    const http = replay(fixture('dbsync-failed.json'));
    const out = recorder();
    const logFolder = fs.mkdtempSync(path.join(os.tmpdir(), 'oplog-'));
    try {
        const dv = new core.Dataverse(Url, `${Url}/api/data/v9.2`, 't');
        const folder = path.join(logFolder, 'OperationLogs_1b2c3d4e-5f60-4a7b-8c9d-0e1f2a3b4c5d');
        await assert.rejects(core.syncDatabase(dv, 'Module', ['TestPkg', 'Other'], { log: out.log, pollIntervalMs: 1, logFolder }),
            { message: [
                'The database sync ended with status Failed: FailedDependency | Database synchronization failed.',
                `Operation log: ${folder}`,
                'Errors in the operation log:',
                `  ${path.join('1b2c3d4e-5f60-4a7b-8c9d-0e1f2a3b4c5d', 'DBSync.log')}: 2026-12-10 18:01:05 Error: View XvsDemoGroupView could not be created: column XvsDemoGroup.Status is missing.`,
                `  ${path.join('1b2c3d4e-5f60-4a7b-8c9d-0e1f2a3b4c5d', 'DBSync.log')}: 2026-12-10 18:01:05 Synchronize failed for 1 object(s).`,
            ].join('\n') });
        assert.deepEqual(JSON.parse(http.requests[3].body), { dbsynckind: 1, dbsyncargument: '' });
        assert.deepEqual(out.lines, ['A module sync of TestPkg, Other fails on the environment\'s setup; running a full sync instead.',
            'Database sync started (system job 5a4b3c2d-1e0f-4a9b-8c7d-6e5f4a3b2c1d).', '  database sync: In Progress', '  database sync: Failed']);
        assert.ok(fs.existsSync(path.join(folder, '1b2c3d4e-5f60-4a7b-8c9d-0e1f2a3b4c5d', 'Summary.txt')));
        assert.equal(http.remaining(), 0);
    } finally {
        http.restore();
        fs.rmSync(logFolder, { recursive: true, force: true });
    }
});

test('a failed job without an operation log reports the job messages only', async () => {
    const failed = fixture('dbsync-failed.json').slice(5, 6);
    const http = replay([...failed, { request: { method: 'GET', url: 'msprov_operationhistories\\?' }, response: { body: { value: [] } }, repeat: 5 }]);
    try {
        const dv = new core.Dataverse(Url, `${Url}/api/data/v9.2`, 't');
        await assert.rejects(core.waitForJob(dv, '5a4b3c2d-1e0f-4a9b-8c7d-6e5f4a3b2c1d', 'database sync', { pollIntervalMs: 1, logRetryMs: 1 }),
            { message: 'The database sync ended with status Failed: FailedDependency | Database synchronization failed.' });
        assert.equal(http.remaining(), 0);
    } finally {
        http.restore();
    }
});

test('a busy environment refuses a sync before starting it, with what runs', async () => {
    const http = replay([
        { request: { method: 'GET', url: 'solutions\\?' }, response: { body: { value: [{ solutionid: 's' }] } } },
        { request: { method: 'GET', url: 'msprov_getfinopsapplicationdetails\\(\\)$' }, response: { body: {
            applicationdeploymenttype: 'OnlineDev', finopsenvironmentstate: 'ExternalOrchestration', applicationversion: '10.0.2790.108', platformversion: '7.0.8199.70' } } },
        { request: { method: 'GET', url: 'msprov_operationhistories\\?' }, response: { body: { value: [
            { msprov_name: 'DBSync', msprov_description: 'DBSync Only action.', statuscode: 1, 'statuscode@OData.Community.Display.V1.FormattedValue': 'InProgress',
                createdon: '2026-12-10T21:32:26Z', msprov_asyncoperationid: '3593d557-0f8e-459f-a564-82ba6612f4b1', '_createdby_value@OData.Community.Display.V1.FormattedValue': 'Dev User' },
            { msprov_name: 'Deploy', msprov_description: 'Deploy with DB Sync.', 'statuscode@OData.Community.Display.V1.FormattedValue': 'Failed',
                createdon: '2026-12-10T21:11:31Z', msprov_asyncoperationid: 'e30639e4-5e60-43a7-852f-bfb4859720e4' },
        ] } } },
        { request: { method: 'GET', url: 'asyncoperations\\(3593d557-0f8e-459f-a564-82ba6612f4b1\\)' }, response: { body: {
            'statuscode@OData.Community.Display.V1.FormattedValue': 'Waiting For Resources' } } },
    ]);
    try {
        const dv = new core.Dataverse(Url, `${Url}/api/data/v9.2`, 't');
        await assert.rejects(core.syncDatabase(dv, 'Full', []), { message: [
            'The environment can\'t start the database sync now; retry when the running operation ends.',
            'BUSY: environment state ExternalOrchestration, OnlineDev, application 10.0.2790.108, platform 7.0.8199.70.',
            'Running:',
            '  2026-12-10 21:32 UTC DBSync (DBSync Only action.) InProgress / Waiting For Resources, by Dev User, job 3593d557-0f8e-459f-a564-82ba6612f4b1',
            'Recent operations:',
            '  2026-12-10 21:32 UTC DBSync (DBSync Only action.) InProgress / Waiting For Resources, by Dev User, job 3593d557-0f8e-459f-a564-82ba6612f4b1',
            '  2026-12-10 21:11 UTC Deploy (Deploy with DB Sync.) Failed, job e30639e4-5e60-43a7-852f-bfb4859720e4',
        ].join('\n') });
        // Nothing was started.
        assert.ok(!http.requests.some(r => r.method === 'POST'));
        assert.equal(http.remaining(), 0);
    } finally {
        http.restore();
    }
});

test('an environment without deployment support is refused', async () => {
    const http = replay([{ request: { method: 'GET', url: 'solutions' }, response: { body: { value: [] } } }]);
    try {
        const dv = new core.Dataverse(Url, `${Url}/api/data/v9.2`, 't');
        await assert.rejects(core.syncDatabase(dv, 'Full', []),
            { message: `${Url} has no Finance and Operations deployment support (solution msprov_fnouploadersolution). Is it a unified developer environment?` });
    } finally {
        http.restore();
    }
});

test('cancelling stops waiting for the job', async () => {
    const controller = new AbortController();
    controller.abort();
    const dv = new core.Dataverse(Url, `${Url}/api/data/v9.2`, 't');
    await assert.rejects(core.waitForJob(dv, 'job-1', 'deployment', { signal: controller.signal }),
        { message: 'Stopped waiting. The deployment keeps running on the environment (system job job-1).' });
});

test('module definition and package version', () => {
    const now = new Date(Date.UTC(2026, 10, 24, 18, 30, 5));
    assert.equal(core.packageVersion(now), '13440.1860.50000.0');
    const definition = JSON.parse(core.moduleDefinition('TestPkg', 'Full', now));
    assert.equal(definition.TimestampUtc, '11/24/2016 18:30:05');
    assert.deepEqual(definition.DBSync, { SyncKind: 'Full', Arguments: '' });
    const moduleDefinition = JSON.parse(core.moduleDefinition('TestPkg', 'Module', now, ['TestPkg', 'Other']));
    assert.deepEqual(moduleDefinition.DBSync, { SyncKind: 'Module', Arguments: '{"Modules":["TestPkg","Other"]}' });
    assert.equal(definition.Versions.PackageVersion, '13440.1860.50000.0');
    assert.equal(core.asyncOperationId({ AsyncOperationId: 'x' }), 'x');
});
