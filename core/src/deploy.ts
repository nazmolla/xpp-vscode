import { execFile } from 'child_process';
import { randomUUID } from 'crypto';
import { existsSync, promises as fs } from 'fs';
import * as os from 'os';
import * as path from 'path';
import { Dataverse } from './dataverse';
import { ensureEnvironmentReady } from './environment/status';
import { OperationOptions } from './host';
import { packageFolders } from './packages';

/**
 * Deploys locally built packages to a unified developer environment the way Visual Studio does: the package folder
 * from the custom metadata store goes up as is (with the PDBs the build converted to portable), nothing is recompiled.
 * Transport is the Dataverse API that Power Platform Tools and pac use: one msprov_fnopackage row per package with the
 * zip in msprov_packagepayload, then msprov_deploypackagetofinopsasync.
 */

export type DbSync = 'None' | 'Module' | 'Full';

export interface DeployPackage {
    name: string;
    folder: string;
}

export interface JobOptions extends OperationOptions {
    /** Time between status requests of the environment's system job; 15 s by default. */
    pollIntervalMs?: number;
    /** Where a failed job's operation logs are saved; %TEMP%\FinOpsOperationLogs by default (as Visual Studio). */
    logFolder?: string;
    /** First wait before the operation log is looked up again (it is written after the job ends); 2 s by default. */
    logRetryMs?: number;
}

/** Server option values (msprov_fnopackage). */
const BuildTypeFull = 0;
const PackageTypeDev = 0;
const DbSyncValue: Record<DbSync, number> = { None: 0, Full: 1, Module: 2 };

/** Not deployed, as in Visual Studio; BuildLogs is where F&O Studio's build writes its logs. */
const ExcludedFiles = ['buildprojectresult.log', 'buildprojectresult.xml', 'buildmodelresult.log', 'buildmodelresult.xml', 'buildmodelresult.err.xml', 'buildprojectresult.err.xml'];
const ExcludedFolders = ['buildlogs'];

/** Single requests stay below Dataverse's 128 MB limit for one file upload; larger files go up in blocks. */
const SingleUploadLimit = 100 * 1024 * 1024;
const JobPollMs = 15_000;

export function zipName(pkg: string): string {
    return `${pkg}_1_0_0_1_managed.zip`;
}

function dbSyncArgument(dbSync: DbSync, modules: string[]): string {
    return dbSync === 'Module' ? JSON.stringify({ Modules: modules }) : '';
}

/**
 * The sync the environment can run. A module sync is run as a full sync: the environment's setup
 * (Microsoft.Dynamics.AX.Deployment.Setup.exe -syncmode partiallist -module "{Modules:[...]}") logs the module list
 * through String.Format and fails with a FormatException on its braces, which the job reports as FailedDependency.
 */
export function runnableDbSync(dbSync: DbSync): DbSync {
    return dbSync === 'Module' ? 'Full' : dbSync;
}

/** fnomoduledefinition.json, which the environment's apply step reads to identify the package (same shape as pac and Visual Studio). */
export function moduleDefinition(pkg: string, dbSync: DbSync, now = new Date(), modules: string[] = [pkg]): string {
    const timestamp = new Date(now.getTime());
    timestamp.setUTCFullYear(timestamp.getUTCFullYear() - 10);
    const pad = (n: number) => String(n).padStart(2, '0');
    const stamp = `${pad(timestamp.getUTCMonth() + 1)}/${pad(timestamp.getUTCDate())}/${timestamp.getUTCFullYear()} `
        + `${pad(timestamp.getUTCHours())}:${pad(timestamp.getUTCMinutes())}:${pad(timestamp.getUTCSeconds())}`;
    return JSON.stringify({
        Module: { Name: pkg, properties: [{ Item1: 'packagingSource', Item2: 'Pipeline' }] },
        BuildType: 'Full',
        PackageType: 'Dev',
        TimestampUtc: stamp,
        CorrelationID: randomUUID(),
        ClientID: os.hostname(),
        OrganizationID: '00000000-0000-0000-0000-000000000000',
        DBSync: { SyncKind: dbSync, Arguments: dbSyncArgument(dbSync, modules) },
        Versions: { Platform: '0.0.0.0', Application: '0.0.0.0', Compiler: '0.0.0.0', PackageVersion: packageVersion(now) },
        AdditionalData: {},
    }, undefined, 2);
}

/** Four-part version from the Windows file time, as Visual Studio and pac compute it. */
export function packageVersion(now: Date): string {
    const fileTime = (BigInt(now.getTime()) + 11644473600000n) * 10000n;
    let rest = fileTime;
    const text = fileTime.toString();
    if (text.length !== 18) {
        return '0.0.0.0';
    }
    const parts: bigint[] = [];
    for (let i = 1; i <= 3; i++) {
        const unit = 10n ** BigInt(18 - i * 5);
        parts.push(rest / unit);
        rest -= parts[i - 1] * unit;
    }
    parts.push(rest);
    return parts.join('.');
}

/** Zips a package folder as <package>/... with fnomoduledefinition.json at the root (.NET's ZipFile, as Visual Studio). */
export async function zipPackage(pkg: DeployPackage, manifest: string, target: string): Promise<void> {
    const script = `
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$root = (Get-Item -LiteralPath $env:XPP_DEPLOY_SOURCE).FullName.TrimEnd('\\')
$skipFiles = $env:XPP_DEPLOY_SKIPFILES.Split('|')
$skipFolders = $env:XPP_DEPLOY_SKIPFOLDERS.Split('|')
$zip = [IO.Compression.ZipFile]::Open($env:XPP_DEPLOY_TARGET, 'Create')
try {
  Get-ChildItem -LiteralPath $root -Recurse -File -Force | ForEach-Object {
    $rel = $_.FullName.Substring($root.Length + 1)
    $top = $rel.Split('\\')[0].ToLowerInvariant()
    if ($rel.Contains('\\') -and $skipFolders -contains $top) { return }
    if ($skipFiles -contains $_.Name.ToLowerInvariant() -or $_.Extension -ieq '.delete') { return }
    [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $_.FullName, ($env:XPP_DEPLOY_NAME + '/' + $rel.Replace('\\', '/')), 'Optimal')
  }
  $writer = New-Object IO.StreamWriter($zip.CreateEntry('fnomoduledefinition.json').Open())
  try { $writer.Write($env:XPP_DEPLOY_MANIFEST) } finally { $writer.Dispose() }
} finally { $zip.Dispose() }`;
    await new Promise<void>((resolve, reject) => execFile('powershell', ['-NoProfile', '-NonInteractive', '-Command', script], {
        windowsHide: true,
        timeout: 10 * 60_000,
        env: {
            ...process.env,
            XPP_DEPLOY_SOURCE: pkg.folder,
            XPP_DEPLOY_NAME: pkg.name,
            XPP_DEPLOY_TARGET: target,
            XPP_DEPLOY_MANIFEST: manifest,
            XPP_DEPLOY_SKIPFILES: ExcludedFiles.join('|'),
            XPP_DEPLOY_SKIPFOLDERS: ExcludedFolders.join('|'),
        },
    }, (err, _stdout, stderr) => err ? reject(new Error(`Could not package ${pkg.name}: ${(stderr || err.message).trim().slice(0, 500)}`)) : resolve()));
}

async function upload(dv: Dataverse, rowId: string, file: string, fileName: string, signal?: AbortSignal): Promise<void> {
    const column = `msprov_fnopackages(${rowId})/msprov_packagepayload`;
    const bytes = await fs.readFile(file);
    if (bytes.length <= SingleUploadLimit) {
        await dv.send('PATCH', column, new Uint8Array(bytes), { 'Content-Type': 'application/octet-stream', 'x-ms-file-name': fileName }, signal);
        return;
    }
    // Dataverse's block upload: the first request returns the session URL and the block size.
    const session = await dv.send('PATCH', column, undefined, { 'x-ms-transfer-mode': 'chunked', 'x-ms-file-name': fileName }, signal);
    const location = session.headers.get('Location');
    const blockSize = Number(session.headers.get('x-ms-chunk-size')) || 4 * 1024 * 1024;
    if (!location) {
        throw new Error('Dataverse did not return an upload session for the package.');
    }
    for (let start = 0; start < bytes.length; start += blockSize) {
        const end = Math.min(start + blockSize, bytes.length);
        await dv.send('PATCH', location, new Uint8Array(bytes.subarray(start, end)), {
            'Content-Type': 'application/octet-stream',
            'Content-Range': `bytes ${start}-${end - 1}/${bytes.length}`,
            'x-ms-file-name': fileName,
        }, signal);
    }
}

/** The system job id an msprov_*async action returns (an id, or an entity reference holding one). */
export function asyncOperationId(response: any): string | undefined {
    const value = response?.asyncoperationid ?? response?.AsyncOperationId;
    const id = typeof value === 'object' ? value?.asyncoperationid : value;
    return typeof id === 'string' ? id : undefined;
}

/** Polls a Dataverse system job (asyncoperations) until it ends; throws with the server's message when it fails. */
export async function waitForJob(dv: Dataverse, id: string, what: string, options: JobOptions = {}): Promise<void> {
    const deadline = Date.now() + 4 * 60 * 60_000;
    let last = '';
    for (;;) {
        if (options.signal?.aborted) {
            throw new Error(`Stopped waiting. The ${what} keeps running on the environment (system job ${id}).`);
        }
        if (Date.now() > deadline) {
            throw new Error(`The ${what} did not finish within 4 hours (system job ${id}).`);
        }
        await new Promise(r => setTimeout(r, options.pollIntervalMs ?? JobPollMs));
        const job = await dv.json('GET', `asyncoperations(${id})?$select=statecode,statuscode,message,friendlymessage,errorcode`, undefined,
            { Prefer: 'odata.include-annotations="OData.Community.Display.V1.FormattedValue"' }, options.signal);
        const status = job['statuscode@OData.Community.Display.V1.FormattedValue'] ?? String(job.statuscode);
        if (status !== last) {
            say(options, `  ${what}: ${status}`);
            last = status;
        }
        if (job.statecode === 3) {
            if (job.statuscode === 30) {
                return;
            }
            // The short friendly message (e.g. "FailedDependency") alone hides the cause; keep both.
            const messages = [...new Set([job.friendlymessage, job.message].map(m => typeof m === 'string' ? m.trim() : '').filter(Boolean))];
            let text = `The ${what} ended with status ${status}: ${messages.join(' | ') || 'no message'}`;
            const log = await downloadOperationLog(dv, id, options).catch(() => undefined);
            if (log) {
                text += `\nOperation log: ${log.folder}`;
                if (log.errors.length) {
                    text += `\nErrors in the operation log:\n${log.errors.map(e => `  ${e}`).join('\n')}`;
                }
            }
            throw new Error(text);
        }
    }
}

export interface OperationLog {
    /** Folder the log files were extracted to. */
    folder: string;
    /** The .txt and .log files in it. */
    files: string[];
    /** Error lines found in the files ("file: line"), at most MaxLogErrors. */
    errors: string[];
}

const MaxLogErrors = 30;
const MaxLogLine = 300;
const ErrorLine = /\b(error|exception|failed|failure)\b/i;

/**
 * The logs of a deploy or sync job, as Visual Studio downloads them after a failure: the msprov_operationhistory row of
 * the system job holds them as a zip (msprov_logs) that contains a zip per correlation id. Saved and extracted under
 * logFolder; undefined when the environment has written none (it can take a few seconds after the job ends).
 */
export async function downloadOperationLog(dv: Dataverse, jobId: string, options: JobOptions = {}): Promise<OperationLog | undefined> {
    const attempts = 5;
    for (let attempt = 1; attempt <= attempts; attempt++) {
        if (attempt > 1) {
            await new Promise(r => setTimeout(r, (options.logRetryMs ?? 2000) * Math.pow(1.5, attempt - 2)));
        }
        const found = await dv.json('GET', `msprov_operationhistories?$select=msprov_operationhistoryid,msprov_correlationid`
            + `&$filter=msprov_asyncoperationid eq '${jobId}'&$orderby=createdon desc&$top=1`, undefined, {}, options.signal);
        const row = found?.value?.[0];
        if (!row?.msprov_operationhistoryid) {
            continue;
        }
        const response = await dv.send('GET', `msprov_operationhistories(${row.msprov_operationhistoryid})/msprov_logs/$value`, undefined,
            { Accept: '*/*' }, options.signal).catch(() => undefined);
        const bytes = response ? Buffer.from(await response.arrayBuffer()) : Buffer.alloc(0);
        if (bytes.length < 512 && (bytes.length === 0 || /No file attachment found/i.test(bytes.toString('utf8')))) {
            continue;
        }
        const name = `OperationLogs_${String(row.msprov_correlationid || jobId).replace(/[^\w-]/g, '')}`;
        const root = options.logFolder ?? path.join(os.tmpdir(), 'FinOpsOperationLogs');
        const folder = path.join(root, name);
        await fs.mkdir(root, { recursive: true });
        await fs.rm(folder, { recursive: true, force: true });
        const zip = path.join(root, `${name}.zip`);
        await fs.writeFile(zip, bytes);
        await extractZip(zip, folder);
        // The outer zip holds a zip per correlation id.
        for (const inner of await listFiles(folder, /\.zip$/i)) {
            await extractZip(inner, inner.replace(/\.zip$/i, ''));
        }
        const files = await listFiles(folder, /\.(txt|log)$/i);
        if (!files.length) {
            // The environment can attach an empty archive; that is no log.
            await fs.rm(folder, { recursive: true, force: true });
            await fs.rm(zip, { force: true });
            return undefined;
        }
        return { folder, files, errors: await errorLines(folder, files) };
    }
    return undefined;
}

function extractZip(zip: string, target: string): Promise<void> {
    return fs.mkdir(target, { recursive: true }).then(() => new Promise<void>((resolve, reject) =>
        execFile('tar', ['-xf', zip, '-C', target], { windowsHide: true, timeout: 120_000 }, err => err ? reject(err) : resolve())));
}

async function listFiles(folder: string, pattern: RegExp): Promise<string[]> {
    const entries = await fs.readdir(folder, { recursive: true, withFileTypes: true });
    return entries.filter(e => e.isFile() && pattern.test(e.name)).map(e => path.join(e.parentPath, e.name)).sort();
}

async function errorLines(folder: string, files: string[]): Promise<string[]> {
    const errors: string[] = [];
    const seen = new Set<string>();
    for (const file of files) {
        for (const raw of (await fs.readFile(file, 'utf8')).split(/\r?\n/)) {
            const line = raw.trim();
            if (!ErrorLine.test(line) || seen.has(line)) {
                continue;
            }
            seen.add(line);
            errors.push(`${path.relative(folder, file)}: ${line.length > MaxLogLine ? `${line.slice(0, MaxLogLine)}…` : line}`);
            if (errors.length >= MaxLogErrors) {
                return errors;
            }
        }
    }
    return errors;
}

/** Fails when the org cannot take Finance and Operations packages (not a unified developer environment). */
export async function ensureErpLinked(dv: Dataverse, signal?: AbortSignal): Promise<void> {
    const found = await dv.json('GET', "solutions?$filter=uniquename eq 'msprov_fnouploadersolution'&$select=solutionid", undefined, {}, signal);
    if (!found?.value?.length) {
        throw new Error(`${dv.url} has no Finance and Operations deployment support (solution msprov_fnouploadersolution). Is it a unified developer environment?`);
    }
}

/** Packages built in the custom metadata store; deploy them with deployPackages. */
export async function builtPackages(store: string): Promise<DeployPackage[]> {
    return (await packageFolders(store))
        .filter(name => existsSync(path.join(store, name, 'bin', `Dynamics.AX.${name}.dll`)))
        .map(name => ({ name, folder: path.join(store, name) }));
}

/** Every line goes to the log and, trimmed, to the progress. */
function say(options: OperationOptions, line: string): void {
    options.log?.line(line);
    options.progress?.report(line.trim());
}

/** Deploys built packages (see builtPackages) and waits for the environment to apply them. */
export async function deployPackages(dv: Dataverse, packages: DeployPackage[], requestedSync: DbSync, options: JobOptions = {}): Promise<void> {
    const { signal } = options;
    await ensureErpLinked(dv, signal);
    await ensureEnvironmentReady(dv, 'deployment', signal);
    const modules = packages.map(pkg => pkg.name);
    const dbSync = runnableDbSync(requestedSync);
    if (dbSync !== requestedSync) {
        say(options, `A module sync of ${modules.join(', ')} fails on the environment's setup; the deployment runs a full database sync instead.`);
    }
    const work = path.join(os.tmpdir(), 'xpp-vscode-deploy', String(Date.now()));
    await fs.mkdir(work, { recursive: true });
    try {
        const rows: string[] = [];
        for (const pkg of packages) {
            const fileName = zipName(pkg.name);
            const file = path.join(work, fileName);
            say(options, `Packaging ${pkg.name} from ${pkg.folder}…`);
            await zipPackage(pkg, moduleDefinition(pkg.name, dbSync, new Date(), modules), file);
            const size = (await fs.stat(file)).size;
            const created = await dv.send('POST', 'msprov_fnopackages', {
                msprov_name: fileName,
                msprov_buildtype: BuildTypeFull,
                msprov_packagetype: PackageTypeDev,
                msprov_dbsyncoptions: DbSyncValue[dbSync],
                msprov_dbsyncvalue: dbSyncArgument(dbSync, modules),
            }, {}, signal);
            const rowId = /([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})/i.exec(created.headers.get('OData-EntityId') ?? '')?.[1];
            if (!rowId) {
                throw new Error('Dataverse did not return the package record id.');
            }
            say(options, `Uploading ${fileName} (${Math.ceil(size / 1024)} KB)…`);
            await upload(dv, rowId, file, fileName, signal);
            rows.push(rowId);
        }
        const started = await dv.json('POST', 'msprov_deploypackagetofinopsasync', {
            finopspackages: rows.map(id => ({ '@odata.type': 'Microsoft.Dynamics.CRM.msprov_fnopackage', msprov_fnopackageid: id })),
            buildtype: BuildTypeFull,
            packagetype: PackageTypeDev,
        }, {}, signal);
        const job = asyncOperationId(started);
        if (!job) {
            throw new Error('The deployment did not start: Dataverse returned no system job.');
        }
        say(options, `Deployment started (system job ${job}). This usually takes several minutes${dbSync === 'None' ? '' : ', longer with the database sync'}.`);
        await waitForJob(dv, job, 'deployment', options);
    } finally {
        await fs.rm(work, { recursive: true, force: true }).catch(() => undefined);
    }
}

/** Database sync of the environment, without a deploy. A module sync runs as a full sync (see runnableDbSync). */
export async function syncDatabase(dv: Dataverse, mode: 'Full' | 'Module', modules: string[], options: JobOptions = {}): Promise<void> {
    await ensureErpLinked(dv, options.signal);
    await ensureEnvironmentReady(dv, 'database sync', options.signal);
    if (runnableDbSync(mode) !== mode) {
        say(options, `A module sync${modules.length ? ` of ${modules.join(', ')}` : ''} fails on the environment's setup; running a full sync instead.`);
    }
    const started = await dv.json('POST', 'msprov_dbsynctofinopsasync', {
        dbsynckind: DbSyncValue.Full,
        dbsyncargument: '',
    }, {}, options.signal);
    const job = asyncOperationId(started);
    if (!job) {
        throw new Error('The database sync did not start: Dataverse returned no system job.');
    }
    say(options, `Database sync started (system job ${job}).`);
    await waitForJob(dv, job, 'database sync', options);
}
