import { execFile } from 'child_process';
import { createWriteStream, existsSync, promises as fs } from 'fs';
import * as os from 'os';
import * as path from 'path';
import { Readable } from 'stream';
import { pipeline } from 'stream/promises';
import { onAbort, Progress } from '../host';
import { httpFetch } from '../http';
import { dynamics365Folder } from './discovery';

/**
 * What a machine needs before Connect to Environment can set it up, and the installers for what can be installed:
 * SQL Server Express LocalDB (cross-reference database) and .NET Framework 4.8 (F&O Studio's server). Installers come
 * from Microsoft only and are checked for Microsoft's signature before they run with administrator rights.
 */

export type PrerequisiteId = 'windows' | 'tar' | 'dotnetFramework' | 'localDb' | 'diskSpace';

/** install: download and run Microsoft's installer (administrator); start: create and start the MSSQLLocalDB instance. */
export type PrerequisiteFix = 'install' | 'start';

export interface PrerequisiteStatus {
    id: PrerequisiteId;
    label: string;
    ok: boolean;
    detail: string;
    /** How F&O Studio can fix it; unset when the user has to (Windows version, disk space). */
    fix?: PrerequisiteFix;
    /** Approximate download size of the fix in MB. */
    downloadMb?: number;
    /** Where the installer and its licence terms are published. */
    infoUrl?: string;
}

/** What the checks read from the machine; replaced in tests. */
export interface PrerequisiteProbe {
    windowsBuild(): Promise<number>;
    is64Bit(): boolean;
    tarExists(): boolean;
    /** Release value of .NET Framework 4.x (HKLM\...\NDP\v4\Full), undefined when it is not installed. */
    dotnetRelease(): Promise<number | undefined>;
    /** SqlLocalDB.exe of the newest installed LocalDB version, undefined when LocalDB is not installed. */
    sqlLocalDbExe(): Promise<string | undefined>;
    /** Server names of the SQL Server instances installed on this machine ('.' for the default, '.\NAME' for named ones). */
    sqlInstances(): Promise<string[]>;
    /** Whether a SQL Server (LocalDB or an instance) accepts a Windows-authentication connection, with the error when it doesn't. */
    sqlReachable(serverExe: string, server: string): Promise<{ ok: boolean; message?: string }>;
    freeBytes(folder: string): Promise<number>;
}

export interface PrerequisiteOptions {
    /** F&O Studio's server (XppVsCode.Server.exe), used to connect to LocalDB; without it LocalDB is only checked as installed. */
    serverExe?: string;
    /** Free space needed where the metadata is downloaded (%LOCALAPPDATA%\Microsoft\Dynamics365); 0 skips the check. */
    requiredFreeBytes?: number;
    /** The SQL Server the configuration already uses for cross references, tried first. */
    crossReferenceServer?: string;
    probe?: Partial<PrerequisiteProbe>;
}

/** .NET Framework 4.8 (Release 528040 and later). */
const DotNet48Release = 528040;
/** Windows 10 1803: first build with tar.exe; .NET Framework 4.8 supports it. */
const MinimumWindowsBuild = 17134;
export const SetupFreeBytes = 16 * 1024 ** 3;
const LocalDbInstance = 'MSSQLLocalDB';
export const LocalDbServer = `(LocalDB)\\${LocalDbInstance}`;

/**
 * The SQL Server for the cross-reference database, as Visual Studio accepts any: the preferred one (the configuration's)
 * when it answers, then LocalDB, then every SQL Server instance installed on this machine (default first). Undefined when
 * none answers.
 */
export async function findCrossReferenceServer(serverExe: string, preferred?: string, probe: Partial<PrerequisiteProbe> = {}): Promise<string | undefined> {
    const reachable = probe.sqlReachable ?? systemProbe.sqlReachable;
    const instances = await (probe.sqlInstances ?? systemProbe.sqlInstances)();
    const candidates = [...new Set([preferred, LocalDbServer, ...instances].filter((s): s is string => !!s?.trim()))];
    for (const server of candidates) {
        if ((await reachable(serverExe, server)).ok) {
            return server;
        }
    }
    return undefined;
}

/** The Windows account a local SQL Server instance's service runs as by default (its virtual account); undefined for LocalDB or a remote server. */
export function sqlServiceAccount(server: string): string | undefined {
    const [host, instance, ...rest] = server.trim().split('\\');
    const local = /^(\.|\(local\)|localhost)$/i.test(host) || host.toLowerCase() === os.hostname().toLowerCase();
    if (!local || rest.length || /[,:]/.test(server)) {
        return undefined;
    }
    return !instance || instance.toUpperCase() === 'MSSQLSERVER' ? 'NT SERVICE\\MSSQLSERVER' : `NT SERVICE\\MSSQL$${instance}`;
}

/** SQL Server 2025 Express installer (SSEI); /MEDIATYPE=LocalDB downloads only SqlLocalDB.msi. */
const SqlExpressInstallerUrl = 'https://go.microsoft.com/fwlink/?linkid=2216019';
const SqlExpressInfoUrl = 'https://www.microsoft.com/download/details.aspx?id=108836';
const DotNet48InstallerUrl = 'https://go.microsoft.com/fwlink/?linkid=2088631';
const DotNet48InfoUrl = 'https://dotnet.microsoft.com/download/dotnet-framework/net48';

export async function checkPrerequisites(options: PrerequisiteOptions = {}): Promise<PrerequisiteStatus[]> {
    const probe: PrerequisiteProbe = { ...systemProbe, ...options.probe };
    const result: PrerequisiteStatus[] = [];

    const build = await probe.windowsBuild();
    const windowsOk = probe.is64Bit() && build >= MinimumWindowsBuild;
    result.push({
        id: 'windows', label: 'Windows 10 (1803) or later, 64-bit', ok: windowsOk,
        detail: windowsOk ? `Windows build ${build}` : `Windows build ${build || 'unknown'}${probe.is64Bit() ? '' : ', 32-bit'}: update Windows to a 64-bit Windows 10 1803 or later`,
    });

    const tar = probe.tarExists();
    result.push({ id: 'tar', label: 'Windows tar (extracts the metadata)', ok: tar, detail: tar ? 'Found' : 'System32\\tar.exe is missing: update Windows' });

    const release = await probe.dotnetRelease();
    const dotnetOk = (release ?? 0) >= DotNet48Release;
    result.push({
        id: 'dotnetFramework', label: '.NET Framework 4.8', ok: dotnetOk,
        detail: dotnetOk ? `Installed (release ${release})` : release ? `An older version is installed (release ${release})` : 'Not installed',
        ...dotnetOk ? {} : { fix: 'install' as const, downloadMb: 116, infoUrl: DotNet48InfoUrl },
    });

    const sqlLocalDb = await probe.sqlLocalDbExe();
    const label = 'SQL Server for cross references (LocalDB or any instance)';
    const installSql = { fix: 'install' as const, downloadMb: 60, infoUrl: SqlExpressInfoUrl };
    if (options.serverExe && dotnetOk) {
        const server = await findCrossReferenceServer(options.serverExe, options.crossReferenceServer, probe);
        if (server) {
            result.push({ id: 'localDb', label, ok: true, detail: `${server} is reachable` });
        } else if (sqlLocalDb) {
            const reach = await probe.sqlReachable(options.serverExe, LocalDbServer);
            result.push({ id: 'localDb', label, ok: false, detail: `LocalDB is installed, but ${LocalDbServer} doesn't answer: ${reach.message ?? 'unknown error'}`, fix: 'start' });
        } else {
            result.push({ id: 'localDb', label, ok: false, detail: 'Neither LocalDB nor a SQL Server instance answers on this machine', ...installSql });
        }
    } else {
        const instances = await probe.sqlInstances();
        const ok = !!sqlLocalDb || instances.length > 0;
        result.push({ id: 'localDb', label, ok, detail: ok ? `Installed: ${[sqlLocalDb && 'LocalDB', ...instances].filter(Boolean).join(', ')}` : 'Not installed', ...ok ? {} : installSql });
    }

    const required = options.requiredFreeBytes ?? SetupFreeBytes;
    if (required > 0) {
        const folder = dynamics365Folder();
        const free = await probe.freeBytes(folder);
        const ok = free >= required;
        const gb = (n: number) => (n / 1024 ** 3).toFixed(1);
        result.push({
            id: 'diskSpace', label: `${gb(required)} GB free disk space`, ok,
            detail: `${gb(free)} GB free on ${path.parse(folder).root}${ok ? '' : `: free up ${gb(required - free)} GB`}`,
        });
    }
    return result;
}

export interface InstallPrerequisitesOptions {
    progress?: Progress;
    signal?: AbortSignal;
    /** F&O Studio's server, to check LocalDB after installing it. */
    serverExe?: string;
}

/**
 * Fixes the prerequisites that have a fix: downloads Microsoft's installers and runs them with administrator rights
 * (Windows asks once per installer), then creates and starts the user's MSSQLLocalDB instance. Running the installers
 * accepts Microsoft's licence terms for them, so ask the user first. Returns true when Windows needs a restart.
 */
export async function installPrerequisites(missing: PrerequisiteStatus[], options: InstallPrerequisitesOptions = {}): Promise<{ restartNeeded: boolean }> {
    const report = (message: string) => options.progress?.report(message);
    const work = await fs.mkdtemp(path.join(os.tmpdir(), 'fos-prereq-'));
    let restartNeeded = false;
    try {
        if (missing.some(p => p.id === 'dotnetFramework' && p.fix === 'install')) {
            report('Downloading .NET Framework 4.8…');
            const exe = path.join(work, 'ndp48-x86-x64-allos-enu.exe');
            await downloadFile(DotNet48InstallerUrl, exe, '.NET Framework 4.8', report, options.signal);
            report('Installing .NET Framework 4.8 (Windows asks for administrator permission)…');
            const code = await runElevated(dotnetScript(exe), options.signal);
            if (code === 1641 || code === 3010) {
                restartNeeded = true;
            } else if (code !== 0) {
                throw new Error(`The .NET Framework 4.8 installer failed (exit code ${code}).`);
            }
        }
        const localDb = missing.find(p => p.id === 'localDb' && p.fix);
        if (localDb?.fix === 'install') {
            report('Downloading the SQL Server 2025 Express installer…');
            const exe = path.join(work, 'SQL2025-SSEI-Expr.exe');
            await downloadFile(SqlExpressInstallerUrl, exe, 'SQL Server 2025 Express installer', report, options.signal);
            report('Installing SQL Server Express LocalDB (Windows asks for administrator permission)…');
            const log = path.join(work, 'SqlLocalDB.log');
            const code = await runElevated(localDbScript(exe, path.join(work, 'media'), log), options.signal);
            if (code === 3010 || code === 1641) {
                restartNeeded = true;
            } else if (code !== 0) {
                const tail = await fs.readFile(log).then(b => (b[1] === 0 ? b.toString('utf16le') : b.toString('utf8'))
                    .split(/\r?\n/).filter(l => /error|fail/i.test(l)).slice(-3).join(' ')).catch(() => '');
                throw new Error(`Installing SQL Server Express LocalDB failed (exit code ${code})${tail ? `: ${tail}` : ''}.`);
            }
        }
        if (localDb) {
            report('Starting (LocalDB)\\MSSQLLocalDB…');
            await startLocalDb();
            if (options.serverExe) {
                const reach = await systemProbe.sqlReachable(options.serverExe, LocalDbServer);
                if (!reach.ok) {
                    throw new Error(`SQL Server Express LocalDB is installed, but ${LocalDbServer} doesn't answer: ${reach.message}`);
                }
            }
        }
    } finally {
        await fs.rm(work, { recursive: true, force: true }).catch(() => undefined);
    }
    return { restartNeeded };
}

/** Creates the user's MSSQLLocalDB instance when it doesn't exist, and starts it. Runs as the user (the instance is per user). */
export async function startLocalDb(): Promise<void> {
    const exe = await systemProbe.sqlLocalDbExe();
    if (!exe) {
        throw new Error('SQL Server Express LocalDB is not installed.');
    }
    // SqlLocalDB exits with 0 even when it fails; its output says what happened.
    const info = await run(exe, ['info', LocalDbInstance]).catch(err => String(err.message));
    const output = /doesn't exist|does not exist/i.test(info)
        ? await run(exe, ['create', LocalDbInstance, '-s']).catch(err => String(err.message))
        : await run(exe, ['start', LocalDbInstance]).catch(err => String(err.message));
    if (!/(created|started) successfully/i.test(output)) {
        throw new Error(`SqlLocalDB could not start ${LocalDbInstance}: ${output.trim()}`);
    }
}

/** Checks the installer's Microsoft signature again right before it runs elevated, then runs it quietly. */
function signatureCheck(variable: string): string {
    return `
$sig = Get-AuthenticodeSignature -LiteralPath ${variable}
if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Subject -notmatch '^CN=Microsoft Corporation,') { exit 90 }`;
}

function dotnetScript(exe: string): string {
    return `$exe = ${psString(exe)}
${signatureCheck('$exe')}
$p = Start-Process -FilePath $exe -ArgumentList '/q','/norestart' -Wait -PassThru
exit $p.ExitCode`;
}

function localDbScript(exe: string, media: string, log: string): string {
    return `$exe = ${psString(exe)}; $media = ${psString(media)}; $log = ${psString(log)}
${signatureCheck('$exe')}
$p = Start-Process -FilePath $exe -ArgumentList '/ACTION=Download',"/MEDIAPATH=$media",'/MEDIATYPE=LocalDB','/QUIET' -Wait -PassThru
$msi = Get-ChildItem -LiteralPath $media -Recurse -Filter SqlLocalDB.msi -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $msi) { exit 91 }
${signatureCheck('$msi.FullName')}
$p = Start-Process -FilePath msiexec.exe -ArgumentList '/i',('"' + $msi.FullName + '"'),'/qn','/norestart','IACCEPTSQLLOCALDBLICENSETERMS=YES','/l*v',('"' + $log + '"') -Wait -PassThru
exit $p.ExitCode`;
}

function psString(text: string): string {
    return `'${text.replace(/'/g, "''")}'`;
}

/**
 * Runs a PowerShell script elevated (one UAC prompt) and returns its exit code. The script goes on the command line
 * (EncodedCommand), never into a file another process could change before it runs elevated.
 */
function runElevated(script: string, signal?: AbortSignal): Promise<number> {
    const encoded = Buffer.from(script, 'utf16le').toString('base64');
    const launcher = `try {
$p = Start-Process -FilePath powershell.exe -Verb RunAs -WindowStyle Hidden -Wait -PassThru -ArgumentList '-NoProfile','-NonInteractive','-ExecutionPolicy','Bypass','-EncodedCommand','${encoded}'
exit $p.ExitCode
} catch { [Console]::Error.WriteLine($_.Exception.Message); exit 1223 }`;
    return new Promise((resolve, reject) => {
        const child = execFile('powershell.exe', ['-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-Command', launcher], { windowsHide: true },
            (err, _stdout, stderr) => {
                stop();
                const code = err ? (typeof (err as any).code === 'number' ? (err as any).code : 1) : 0;
                if (code === 1223) {
                    reject(new Error(`Administrator permission was not given${stderr.trim() ? ` (${stderr.trim()})` : ''}; nothing was installed.`));
                } else if (code === 90) {
                    reject(new Error('The downloaded installer is not signed by Microsoft; it was not run.'));
                } else if (code === 91) {
                    reject(new Error('The SQL Server Express installer did not download SqlLocalDB.msi.'));
                } else {
                    resolve(code);
                }
            });
        const stop = onAbort(signal, () => child.kill());
    });
}

async function downloadFile(url: string, target: string, label: string, report: (message: string) => void, signal?: AbortSignal): Promise<void> {
    const response = await httpFetch(url, { signal });
    if (!response.ok || !response.body) {
        throw new Error(`Downloading ${label} failed: HTTP ${response.status}.`);
    }
    const total = Number(response.headers.get('content-length') ?? 0);
    let received = 0;
    let last = 0;
    const body = Readable.fromWeb(response.body as any);
    body.on('data', (chunk: Buffer) => {
        received += chunk.length;
        if (total && Date.now() - last > 2000) {
            last = Date.now();
            report(`Downloading ${label}: ${Math.floor(received * 100 / total)}%`);
        }
    });
    await pipeline(body, createWriteStream(target));
}

function run(file: string, args: string[]): Promise<string> {
    return new Promise((resolve, reject) => execFile(file, args, { windowsHide: true, timeout: 120_000 },
        (err, stdout, stderr) => err ? reject(new Error(`${stdout}${stderr}`.trim() || err.message)) : resolve(`${stdout}${stderr}`)));
}

async function regValues(key: string): Promise<string> {
    return run('reg', ['query', key, '/s', '/reg:64']).catch(() => '');
}

const systemProbe: PrerequisiteProbe = {
    async windowsBuild() {
        return Number(os.release().split('.')[2] ?? 0);
    },
    is64Bit() {
        return process.arch === 'x64' || process.env.PROCESSOR_ARCHITEW6432 === 'AMD64' || process.env.PROCESSOR_ARCHITECTURE === 'AMD64' || process.arch === 'arm64';
    },
    tarExists() {
        return existsSync(path.join(process.env.SystemRoot ?? 'C:\\Windows', 'System32', 'tar.exe'));
    },
    async dotnetRelease() {
        const text = await regValues('HKLM\\SOFTWARE\\Microsoft\\NET Framework Setup\\NDP\\v4\\Full');
        const match = /Release\s+REG_DWORD\s+0x([0-9a-f]+)/i.exec(text);
        return match ? parseInt(match[1], 16) : undefined;
    },
    async sqlLocalDbExe() {
        // Installed Versions\<major.minor>\InstanceAPIPath = <root>\<ver>\LocalDB\Binn\SqlUserInstance.dll; SqlLocalDB.exe is in <root>\<ver>\Tools\Binn.
        const text = await regValues('HKLM\\SOFTWARE\\Microsoft\\Microsoft SQL Server Local DB\\Installed Versions');
        const candidates = [...text.matchAll(/InstanceAPIPath\s+REG_SZ\s+(.+)/gi)]
            .map(m => path.join(path.dirname(path.dirname(path.dirname(m[1].trim()))), 'Tools', 'Binn', 'SqlLocalDB.exe'))
            .filter(existsSync)
            .sort((a, b) => b.localeCompare(a, undefined, { numeric: true }));
        return candidates[0];
    },
    async sqlInstances() {
        // Instance Names\SQL: one value per Database Engine instance (MSSQLSERVER = the default instance).
        const text = await run('reg', ['query', 'HKLM\\SOFTWARE\\Microsoft\\Microsoft SQL Server\\Instance Names\\SQL', '/reg:64']).catch(() => '');
        const names = [...text.matchAll(/^\s+(\S+)\s+REG_SZ\s+/gim)].map(m => m[1]);
        return names
            .sort((a, b) => (a.toUpperCase() === 'MSSQLSERVER' ? -1 : b.toUpperCase() === 'MSSQLSERVER' ? 1 : a.localeCompare(b)))
            .map(n => n.toUpperCase() === 'MSSQLSERVER' ? '.' : `.\\${n}`);
    },
    sqlReachable(serverExe, server) {
        return new Promise(resolve => execFile(serverExe, ['--sql-check', server], { windowsHide: true, timeout: 120_000 }, (_err, stdout) => {
            try {
                const json = JSON.parse(stdout.trim().split('\n').pop() ?? '{}');
                resolve({ ok: json.ok === true, message: json.message });
            } catch {
                resolve({ ok: false, message: stdout.trim() || 'no answer' });
            }
        }));
    },
    async freeBytes(folder) {
        let probeAt = folder;
        while (!existsSync(probeAt) && path.dirname(probeAt) !== probeAt) {
            probeAt = path.dirname(probeAt);
        }
        const disk = await fs.statfs(probeAt);
        return disk.bavail * disk.bsize;
    },
};
