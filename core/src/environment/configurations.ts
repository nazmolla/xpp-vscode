import { existsSync, promises as fs } from 'fs';
import * as os from 'os';
import * as path from 'path';
import { RequiredMembers, templateConfiguration } from './config';
import { configurationOrg, dynamics365Folder, readConfig, writeCurrentMetadataConfig } from './discovery';

export interface NewConfigurationOptions {
    /** The configuration of the environment to copy: its metadata, references, cross-reference database and URLs. */
    source: string;
    /** Name of the new configuration; the file is <name>___<application version>.json in the same folder. */
    name: string;
    /** Custom metadata folder of the new configuration (a code workspace's Metadata folder); created when missing. */
    modelStoreFolder?: string;
    /** Cross-reference database of the new configuration; the source's (shared) by default. */
    crossReferencesDatabaseName?: string;
    /** Also make it Visual Studio's active configuration (registry CurrentMetadataConfig). */
    setCurrent?: boolean;
}

export interface NewConfiguration {
    configFile: string;
    modelStoreFolder: string;
    runtimePackagesDirectory: string;
    crossReferencesDatabaseName?: string;
}

/** A configuration name Visual Studio and the file system accept, distinct from the version separator. */
export function validateConfigurationName(name: string): string | undefined {
    const trimmed = name.trim();
    if (!trimmed) {
        return 'Enter a name.';
    }
    if (!/^[A-Za-z0-9][\w.-]*$/.test(trimmed) || trimmed.includes('___') || /\.json$/i.test(trimmed)) {
        return 'Use letters, digits, ".", "-" and "_" (not "___"), starting with a letter or digit.';
    }
    return trimmed.length > 60 ? 'Use at most 60 characters.' : undefined;
}

/**
 * New Configuration: another metadata configuration of the same environment, for another code workspace. It has every
 * member of Microsoft's template (Visual Studio lists it under "Manage local XPP configurations"), the source's metadata,
 * references and cross-reference database (shared unless told otherwise), its own custom metadata folder and its own
 * runtime package links. Existing files are never overwritten.
 */
export async function createConfiguration(options: NewConfigurationOptions): Promise<NewConfiguration> {
    const nameError = validateConfigurationName(options.name);
    if (nameError) {
        throw new Error(`Configuration name "${options.name}": ${nameError}`);
    }
    const name = options.name.trim();
    const source = await readConfig(options.source);
    const version = /___(\d+(?:\.\d+)+)\.json$/i.exec(path.basename(options.source))?.[1];
    const framework = typeof source.FrameworkDirectory === 'string' ? source.FrameworkDirectory : undefined;
    if (!version || !framework || !source.RuntimePackagesDirectory) {
        throw new Error(`${path.basename(options.source)} is not the configuration of a unified developer environment (<name>___<version>.json with FrameworkDirectory and RuntimePackagesDirectory).`);
    }
    const configFile = path.join(path.dirname(options.source), `${name}___${version}.json`);
    if (existsSync(configFile)) {
        throw new Error(`${path.basename(configFile)} already exists.`);
    }
    const org = configurationOrg(options.source, source);
    const references: string[] = Array.isArray(source.ReferencePackagesPaths) && source.ReferencePackagesPaths.length ? source.ReferencePackagesPaths : [framework];
    const customFolder = options.modelStoreFolder?.trim() || path.join(path.parse(os.homedir()).root, 'CustomXppMetadata' + Math.random().toString(36).slice(2, 10));
    if (references.some(r => samePath(r, customFolder)) || samePath(framework, customFolder)) {
        throw new Error('The custom metadata folder cannot be PackagesLocalDirectory: it holds Microsoft\'s packages.');
    }
    await fs.mkdir(customFolder, { recursive: true });

    const runtimeFolder = await createRuntimeLinks(
        await freeRuntimeFolder(path.join(dynamics365Folder(), 'RuntimeSymLinks', `${org}_${name}`), path.dirname(options.source)),
        references, customFolder, path.join(framework, 'bin'), { replace: false });
    const crossReferencesDatabaseName = options.crossReferencesDatabaseName?.trim() || source.CrossReferencesDatabaseName;
    const config: Record<string, unknown> = {
        // Every member of Microsoft's template: Visual Studio cannot read a configuration that lacks a required one.
        ...await templateConfiguration(path.dirname(framework)),
        ...source,
        Description: `Configuration ${name} of unified development environment ${org}. FinOps application version ${version}. Configuration generated on ${new Date().toLocaleDateString()} by F&O Studio for VS Code.`,
        ModelStoreFolder: customFolder,
        DebugSourceFolder: customFolder,
        RuntimePackagesDirectory: runtimeFolder,
        CrossReferencesDatabaseName: crossReferencesDatabaseName,
    };
    const missing = RequiredMembers.filter(m => !(m in config));
    if (missing.length) {
        throw new Error(`The configuration would lack ${missing.join(', ')}.`);
    }
    // 'wx': fails instead of overwriting a file created meanwhile.
    await fs.writeFile(configFile, JSON.stringify(config, null, 4), { encoding: 'utf8', flag: 'wx' });
    if (options.setCurrent) {
        await writeCurrentMetadataConfig(configFile, framework);
    }
    return { configFile, modelStoreFolder: customFolder, runtimePackagesDirectory: runtimeFolder, crossReferencesDatabaseName };
}

/** The runtime package folders the configurations in a folder use, with the custom folder each links. */
export async function runtimeFoldersInUse(configFolder: string, except?: string): Promise<Map<string, string | undefined>> {
    const used = new Map<string, string | undefined>();
    for (const file of await fs.readdir(configFolder).catch(() => [] as string[])) {
        const full = path.join(configFolder, file);
        if (!/\.json$/i.test(file) || (except && samePath(full, except))) {
            continue;
        }
        const json = await readConfig(full).catch(() => undefined);
        if (typeof json?.RuntimePackagesDirectory === 'string') {
            used.set(path.resolve(json.RuntimePackagesDirectory).toLowerCase(), json.ModelStoreFolder);
        }
    }
    return used;
}

/** The first of base, base1, base2… that no other configuration uses (it may exist: it is rebuilt). */
export async function freeRuntimeFolder(base: string, configFolder: string, except?: string, preferred?: string): Promise<string> {
    const used = await runtimeFoldersInUse(configFolder, except);
    const isFree = (folder: string) => !used.has(path.resolve(folder).toLowerCase());
    if (preferred && isFree(preferred)) {
        return preferred;
    }
    for (let i = 0; ; i++) {
        const folder = i ? `${base}${i}` : base;
        if (isFree(folder) && (except || !existsSync(folder))) {
            return folder;
        }
    }
}

/**
 * Junction folder the runtime and compiler see: bin, every reference folder, and the custom folder as ZZZZ__<name>.
 * With replace, an existing folder is rebuilt (else the next free name is used).
 */
export async function createRuntimeLinks(folder: string, referenceFolders: string[], customFolder: string, frameworkBin: string,
    options: { replace: boolean } = { replace: true }): Promise<string> {
    if (options.replace && existsSync(folder)) {
        await fs.rm(folder, { recursive: true, force: true }).catch(() => undefined);
    }
    let target = folder;
    // In use (files open) or not to be replaced: the next name that does not exist.
    for (let i = 1; existsSync(target); i++) {
        target = `${folder}${i}`;
    }
    await fs.mkdir(target, { recursive: true });
    // Leaf names only need to be unique: two reference folders with the same name (in different places) get a suffix.
    const used = new Set<string>();
    const unique = (name: string) => {
        let n = name;
        for (let i = 2; used.has(n.toLowerCase()); i++) {
            n = `${name}_${i}`;
        }
        used.add(n.toLowerCase());
        return n;
    };
    const links: [string, string][] = [['bin', frameworkBin], ...referenceFolders.map(r => [path.basename(r.replace(/[\\/]+$/, '')), r] as [string, string]),
        ['ZZZZ__' + path.basename(customFolder.replace(/[\\/]+$/, '')), customFolder]].map(([name, source]) => [unique(name), source] as [string, string]);
    try {
        for (const [name, source] of links) {
            await fs.symlink(source, path.join(target, name), 'junction');
        }
    } catch (err) {
        // Don't leave a half-built folder (fs.rm removes the junctions, never what they point to).
        await fs.rm(target, { recursive: true, force: true }).catch(() => undefined);
        throw err;
    }
    return target;
}

function samePath(a: string, b: string): boolean {
    return path.resolve(a).replace(/[\\/]+$/, '').toLowerCase() === path.resolve(b).replace(/[\\/]+$/, '').toLowerCase();
}

