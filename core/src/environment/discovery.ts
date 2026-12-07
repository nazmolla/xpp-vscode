import { execFile } from 'child_process';
import { existsSync, promises as fs } from 'fs';
import * as os from 'os';
import * as path from 'path';
import { discoverLocalAos } from './localAos';

/** Where Visual Studio and F&O Studio record the active metadata configuration. */
export const ConfigurationsKey = 'HKCU\\Software\\Microsoft\\Dynamics\\AX7\\Development\\Configurations';

export interface XppEnvironment {
    /** Org name of the environment (from CloudInstanceURL; a cloud-hosted or VHD environment's is its configuration name). */
    name: string;
    configFile: string;
    /** Name of the metadata configuration: its file name without the application version (<name>___<version>.json). */
    configurationName: string;
    /** Why this configuration is the active one: chosen for the workspace, Visual Studio's CurrentMetadataConfig, the environment's own, or the local AOS. */
    configurationSource: ConfigurationSource;
    frameworkDirectory: string;
    binDirectory: string;
    referencePackagesPaths: string[];
    modelStoreFolder: string;
    runtimePackagesDirectory?: string;
    crossReferencesDbServerName?: string;
    crossReferencesDatabaseName?: string;
    databaseServer?: string;
    businessDatabaseName?: string;
    defaultModelForNewProjects?: string;
    applicationVersion?: string;
    /** Web client URL (CloudInstanceURL). */
    finOpsUrl?: string;
    /** Set when the configuration belongs to the selected environment; unset for the machine-wide configuration. */
    dataverseUrl?: string;
    /** Cloud-hosted or VHD environment: a local AOS and database, no Dataverse, deploy or pac. */
    local: boolean;
}

export type ConfigurationSource = 'workspace' | 'registry' | 'environment' | 'local';

/** An environment connected on this machine: its newest canonical configuration (<org>___<version>.json) stands for it. */
export interface EnvironmentConfig {
    org: string;
    applicationVersion: string;
    configFile: string;
    finOpsUrl?: string;
}

/**
 * A metadata configuration in XPPConfig, written by Connect to Environment, New Configuration or Visual Studio's Power
 * Platform Tools. One environment can have several (one per code workspace, each with its own ModelStoreFolder).
 */
export interface MetadataConfiguration extends EnvironmentConfig {
    /** File name without the application version. */
    name: string;
    /** Named after the org, as Connect to Environment writes it. */
    canonical: boolean;
    modelStoreFolder?: string;
}

export interface LoadEnvironmentOptions {
    /**
     * Folder for the configuration made for a cloud-hosted or VHD environment (they have no XPPConfig); without it such
     * an environment is not found.
     */
    localConfigFolder?: string;
    /** The configuration the workspace chose; ignored when it no longer exists or belongs to another environment. */
    configFile?: string;
    /** Reads a value under ConfigurationsKey; readRegistryValue by default. */
    readRegistry?: (name: string) => Promise<string | undefined>;
}

/** %LOCALAPPDATA%\Microsoft\Dynamics365: the metadata of each application version, and XPPConfig. */
export function dynamics365Folder(): string {
    return path.join(process.env.LOCALAPPDATA ?? os.homedir(), 'Microsoft', 'Dynamics365');
}

/** Org name of a Dataverse URL; a unified developer environment's F&O host starts with the same name. */
export function orgName(url: string): string {
    return new URL(/^https?:\/\//i.test(url.trim()) ? url.trim() : `https://${url.trim()}`).hostname.split('.')[0].toLowerCase();
}

/** CloudInstanceURL as https://<host> in lower case, without a path or trailing slash; undefined when it is empty. */
export function normalizeFinOpsUrl(url: unknown): string | undefined {
    const text = typeof url === 'string' ? url.trim() : '';
    if (!text) {
        return undefined;
    }
    try {
        const parsed = new URL(/^https?:\/\//i.test(text) ? text : `https://${text}`);
        return `${parsed.protocol}//${parsed.host}`.toLowerCase();
    } catch {
        return text.replace(/\/+$/, '') || undefined;
    }
}

/** The environment a configuration belongs to: the org of its CloudInstanceURL, else the name in its file name. */
export function configurationOrg(configFile: string, json: any): string {
    const url = normalizeFinOpsUrl(json?.CloudInstanceURL);
    if (url) {
        try {
            return orgName(url);
        } catch {
            // not a URL: fall back to the file name
        }
    }
    return configurationName(configFile).toLowerCase();
}

/** <name> of <name>___<version>.json (the whole file name without .json when it has no version). */
export function configurationName(configFile: string): string {
    return path.basename(configFile).replace(/\.json$/i, '').split('___')[0];
}

/**
 * Every configuration in XPPConfig (of one environment when org is given), the newest application version of each
 * configuration name (an application update leaves the old one). The environment's canonical one comes first.
 */
export async function listConfigurations(org?: string): Promise<MetadataConfiguration[]> {
    const folder = path.join(dynamics365Folder(), 'XPPConfig');
    const newest = new Map<string, MetadataConfiguration>();
    for (const file of await fs.readdir(folder).catch(() => [] as string[])) {
        const match = /^(.+)___(\d+(?:\.\d+)+)\.json$/i.exec(file);
        if (!match) {
            continue;
        }
        const configFile = path.join(folder, file);
        const json = await readConfig(configFile).catch(() => undefined);
        if (!json || typeof json !== 'object') {
            continue;
        }
        const configOrg = configurationOrg(configFile, json);
        if (org && configOrg !== org.toLowerCase()) {
            continue;
        }
        const key = `${configOrg}|${match[1].toLowerCase()}`;
        const current = newest.get(key);
        if (!current || compareVersions(match[2], current.applicationVersion) > 0) {
            newest.set(key, {
                org: configOrg,
                name: match[1],
                applicationVersion: match[2],
                configFile,
                finOpsUrl: webClientUrl(json),
                canonical: match[1].toLowerCase() === configOrg,
                modelStoreFolder: typeof json.ModelStoreFolder === 'string' ? json.ModelStoreFolder : undefined,
            });
        }
    }
    return [...newest.values()].sort((a, b) => a.org.localeCompare(b.org) || Number(b.canonical) - Number(a.canonical) || a.name.localeCompare(b.name));
}

/** The environments connected on this machine, grouped by the org of their CloudInstanceURL, not by file name. */
export async function listEnvironments(): Promise<EnvironmentConfig[]> {
    const byOrg = new Map<string, MetadataConfiguration[]>();
    for (const config of await listConfigurations()) {
        byOrg.set(config.org, [...byOrg.get(config.org) ?? [], config]);
    }
    return [...byOrg.entries()].map(([org, configs]) => {
        const main = newestConfiguration(configs)!;
        return { org, applicationVersion: main.applicationVersion, configFile: main.configFile, finOpsUrl: main.finOpsUrl ?? configs.find(c => c.finOpsUrl)?.finOpsUrl };
    }).sort((a, b) => a.org.localeCompare(b.org));
}

/** The newest canonical configuration, else the newest of any name. */
function newestConfiguration(configs: MetadataConfiguration[]): MetadataConfiguration | undefined {
    const newest = (list: MetadataConfiguration[]) => list.reduce<MetadataConfiguration | undefined>((best, c) => !best || compareVersions(c.applicationVersion, best.applicationVersion) > 0 ? c : best, undefined);
    return newest(configs.filter(c => c.canonical)) ?? newest(configs);
}

/** The configuration of an environment, by its Dataverse URL. */
export async function findEnvironment(dataverseUrl: string): Promise<EnvironmentConfig | undefined> {
    const org = orgName(dataverseUrl);
    return (await listEnvironments()).find(e => e.org === org);
}

/**
 * A configuration of the org: the file, or the newest application version of the same configuration name (an update of
 * the metadata writes one); undefined when neither exists or it belongs to another environment.
 */
async function configurationOf(configFile: string | undefined, org: string): Promise<{ configFile: string; applicationVersion?: string } | undefined> {
    if (!configFile || !/\.json$/i.test(configFile)) {
        return undefined;
    }
    const name = configurationName(configFile).toLowerCase();
    const folder = path.resolve(path.dirname(configFile)).toLowerCase();
    const newer = (await listConfigurations(org)).find(c => c.name.toLowerCase() === name && path.resolve(path.dirname(c.configFile)).toLowerCase() === folder);
    if (newer && (!existsSync(configFile) || compareVersions(newer.applicationVersion, fileVersion(configFile) ?? '0') > 0)) {
        return { configFile: newer.configFile, applicationVersion: newer.applicationVersion };
    }
    if (!existsSync(configFile)) {
        return undefined;
    }
    const json = await readConfig(configFile).catch(() => undefined);
    return json && configurationOrg(configFile, json) === org ? { configFile, applicationVersion: fileVersion(configFile) } : undefined;
}

/**
 * Which configuration of an environment to use: the one the workspace chose, else Visual Studio's CurrentMetadataConfig
 * when it belongs to this environment, else the environment's newest canonical configuration.
 */
export async function resolveConfiguration(dataverseUrl: string, options: Pick<LoadEnvironmentOptions, 'configFile' | 'readRegistry'> = {}):
    Promise<{ configFile: string; applicationVersion?: string; source: ConfigurationSource } | undefined> {
    const org = orgName(dataverseUrl);
    const workspace = await configurationOf(options.configFile, org);
    if (workspace) {
        return { ...workspace, source: 'workspace' };
    }
    const registered = await configurationOf(await (options.readRegistry ?? readRegistryValue)('CurrentMetadataConfig'), org);
    if (registered) {
        return { ...registered, source: 'registry' };
    }
    const own = newestConfiguration(await listConfigurations(org));
    return own ? { configFile: own.configFile, applicationVersion: own.applicationVersion, source: 'environment' } : undefined;
}

/**
 * The metadata configuration of an environment (by Dataverse URL). Without one, or when that environment has no
 * configuration on this machine, the machine-wide one shared with Visual Studio (registry CurrentMetadataConfig), or
 * else the local AOS of a cloud-hosted or VHD environment.
 */
export async function loadEnvironment(dataverseUrl: string | undefined, options: LoadEnvironmentOptions = {}): Promise<XppEnvironment> {
    const resolved = dataverseUrl ? await resolveConfiguration(dataverseUrl, options).catch(() => undefined) : undefined;
    const selected = resolved ?? (options.configFile && /\.json$/i.test(options.configFile) && existsSync(options.configFile)
        ? { configFile: options.configFile, applicationVersion: fileVersion(options.configFile), source: 'workspace' as ConfigurationSource }
        : undefined);
    const registered = selected ? undefined : await (options.readRegistry ?? readRegistryValue)('CurrentMetadataConfig');
    // On cloud-hosted environments the registry may name Visual Studio's DefaultConfig.xml instead of an XPPConfig file.
    const registeredFile = registered && /\.json$/i.test(registered) && existsSync(registered) ? registered : undefined;
    const configFile = selected?.configFile ?? registeredFile ?? await writeLocalConfig(options.localConfigFolder);
    if (!configFile) {
        throw new Error('No active D365FO configuration found. Connect to a unified developer environment first, or work on a cloud-hosted or VHD environment (AosService\\PackagesLocalDirectory).');
    }

    const json = await readConfig(configFile);
    const frameworkDirectory: string = json.FrameworkDirectory;
    if (!frameworkDirectory) {
        throw new Error(`FrameworkDirectory is missing in ${configFile}.`);
    }
    const applicationVersion = fileVersion(configFile);
    // As the metadata server decides: unified developer environments have runtime packages and host type 4.
    const local = !json.RuntimePackagesDirectory && json.RuntimeHostType !== 4;

    return {
        name: resolved && dataverseUrl ? orgName(dataverseUrl) : local ? configurationName(configFile).toLowerCase() : configurationOrg(configFile, json),
        configFile,
        configurationName: configurationName(configFile),
        configurationSource: selected?.source ?? (registeredFile ? 'registry' : 'local'),
        frameworkDirectory,
        binDirectory: path.join(frameworkDirectory, 'bin'),
        referencePackagesPaths: json.ReferencePackagesPaths ?? [],
        modelStoreFolder: json.ModelStoreFolder,
        runtimePackagesDirectory: json.RuntimePackagesDirectory,
        crossReferencesDbServerName: json.CrossReferencesDbServerName,
        crossReferencesDatabaseName: json.CrossReferencesDatabaseName,
        databaseServer: json.DatabaseServer,
        businessDatabaseName: json.BusinessDatabaseName,
        defaultModelForNewProjects: json.DefaultModelForNewProjects,
        applicationVersion: selected?.applicationVersion ?? applicationVersion,
        finOpsUrl: webClientUrl(json),
        dataverseUrl: resolved ? dataverseUrl : undefined,
        local,
    };
}

/**
 * Cloud-hosted and VHD environments have no XPPConfig, so a configuration is made from PackagesLocalDirectory (both
 * the custom and the reference folder there) and the AOS web.config, both found through the AOS's own configuration
 * (discoverLocalAos). Rewritten only when it changes, since the metadata server reads it on every request.
 */
async function writeLocalConfig(storageFolder: string | undefined): Promise<string | undefined> {
    const aos = await discoverLocalAos();
    if (!aos || !storageFolder) {
        return undefined;
    }
    const packages = aos.packagesFolder;
    const setting = (key: string) => aos.settings.get(key.toLowerCase()) || undefined;
    const dbServer = setting('DataAccess.DbServer') ?? 'localhost';
    const content = JSON.stringify({
        FrameworkDirectory: packages,
        ModelStoreFolder: packages,
        ReferencePackagesPaths: [packages],
        DatabaseServer: dbServer,
        BusinessDatabaseName: setting('DataAccess.Database') ?? 'AxDB',
        CrossReferencesDbServerName: dbServer,
        CrossReferencesDatabaseName: 'DYNAMICSXREFDB',
        CloudInstanceURL: setting('Infrastructure.HostUrl'),
    }, null, 4);
    const file = path.join(storageFolder, `${os.hostname().toLowerCase()}.json`);
    if (await fs.readFile(file, 'utf8').catch(() => undefined) !== content) {
        await fs.mkdir(storageFolder, { recursive: true });
        await fs.writeFile(file, content, 'utf8');
    }
    return file;
}

/** The application version in <name>___<version>.json. */
function fileVersion(configFile: string): string | undefined {
    return /___(\d+(?:\.\d+)+)\.json$/i.exec(path.basename(configFile))?.[1];
}

export async function readConfig(configFile: string): Promise<any> {
    return JSON.parse((await fs.readFile(configFile, 'utf8')).replace(/^\uFEFF/, ''));
}

function webClientUrl(json: any): string | undefined {
    return normalizeFinOpsUrl(json?.CloudInstanceURL);
}

export function compareVersions(a: string, b: string): number {
    const x = a.split('.').map(Number);
    const y = b.split('.').map(Number);
    for (let i = 0; i < Math.max(x.length, y.length); i++) {
        const diff = (x[i] ?? 0) - (y[i] ?? 0);
        if (diff !== 0) {
            return diff;
        }
    }
    return 0;
}

/** Makes a configuration Visual Studio's active one (CurrentMetadataConfig and its FrameworkDirectory). */
export async function writeCurrentMetadataConfig(configFile: string, frameworkDirectory: string): Promise<void> {
    const add = (name: string, value: string) => new Promise<void>((resolve, reject) =>
        execFile('reg', ['add', ConfigurationsKey, '/v', name, '/t', 'REG_SZ', '/d', value, '/f'], { windowsHide: true }, err => err ? reject(err) : resolve()));
    await add('CurrentMetadataConfig', configFile);
    await add('FrameworkDirectory', frameworkDirectory);
}

/** A value under ConfigurationsKey (CurrentMetadataConfig, FrameworkDirectory); undefined when it isn't set. */
export function readRegistryValue(name: string): Promise<string | undefined> {
    return new Promise(resolve => {
        execFile('reg', ['query', ConfigurationsKey, '/v', name], { windowsHide: true }, (err, stdout) => {
            if (err) {
                resolve(undefined);
                return;
            }
            const match = stdout.match(new RegExp(`${name}\\s+REG_\\w+\\s+(.+)`));
            resolve(match ? match[1].trim() : undefined);
        });
    });
}
