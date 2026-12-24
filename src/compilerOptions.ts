import { execFile } from 'child_process';
import { promises as fs } from 'fs';

/** Option names a compiler lists in its help (lines starting with -name). */
export function parseCompilerOptions(help: string): string[] {
    const names = new Set<string>();
    for (const match of help.matchAll(/^\s*-([A-Za-z]\w*)/gm)) {
        names.add(match[1]);
    }
    return [...names];
}

function run(tool: string, args: string[]): Promise<string | undefined> {
    return new Promise(resolve => execFile(tool, args, { windowsHide: true, timeout: 60_000 },
        (err, stdout, stderr) => resolve(err && (err as NodeJS.ErrnoException).code === 'ETIMEDOUT' ? undefined : `${stdout ?? ''}\n${stderr ?? ''}`)));
}

/**
 * The command-line options an installed compiler takes, from its own help ("tool -?"), each checked on a run that stops
 * at once (an unknown module): the help can name an option differently from what the parser takes (10.0.49 lists
 * -notodo and accepts -notodos). Same rules as the server's CompilerOptions. Cached per tool file.
 */
export class CompilerOptions {
    private readonly cache = new Map<string, Promise<string | undefined>>();

    /** The option whose name contains keyword (e.g. "-notodos" for "todo"), or undefined when this compiler version has none. */
    async find(toolPath: string, keyword: string): Promise<string | undefined> {
        const stat = await fs.stat(toolPath).catch(() => undefined);
        if (!stat) {
            return undefined;
        }
        const key = `${toolPath}|${stat.mtimeMs}|${keyword.toLowerCase()}`;
        let found = this.cache.get(key);
        if (!found) {
            found = (async () => {
                const names = parseCompilerOptions(await run(toolPath, ['-?']) ?? '').filter(n => n.toLowerCase().includes(keyword.toLowerCase()));
                for (const name of names) {
                    for (const candidate of [name, `${name}s`]) {
                        const output = await run(toolPath, [`-${candidate}`, '-modelmodule=XppVsCodeOptionProbe']);
                        if (output !== undefined && !/Invalid argument/i.test(output)) {
                            return `-${candidate}`;
                        }
                    }
                }
                return undefined;
            })();
            this.cache.set(key, found);
        }
        return found;
    }
}
