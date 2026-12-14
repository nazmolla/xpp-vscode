import { createHash } from 'crypto';
import { promises as fs } from 'fs';
import * as os from 'os';
import * as path from 'path';
import * as vscode from 'vscode';
import { configurationSignature, onDidChangeEnvironment, readActiveEnvironment } from './environment';
import { findActiveProject, projectStateFilePath } from './project';

const RulesFile = '.xpp/agent-rules.md';

/**
 * Resolves a stable, non-versioned executable path (%LOCALAPPDATA%\FnOStudio\mcp\current[-<install>]\XppVsCode.Server.exe)
 * via a directory junction to this extension's server/bin folder. Hosts that pin the MCP server command path
 * inside a chat session (such as Copilot Agent Host) then automatically pick up upgraded server binaries
 * without requiring a new chat session. One junction per VS Code installation (Stable, Insiders, portable each have
 * their own extensions folder and may run different extension versions).
 */
async function resolveStableServerExe(context: vscode.ExtensionContext, log: vscode.OutputChannel): Promise<{ exe: string; realBin: string }> {
    const realBin = context.asAbsolutePath('server/bin');
    const directExe = path.join(realBin, 'XppVsCode.Server.exe');
    if (context.extensionMode !== vscode.ExtensionMode.Production) {
        return { exe: directExe, realBin };
    }
    try {
        const mcpDir = path.join(process.env.LOCALAPPDATA || os.tmpdir(), 'FnOStudio', 'mcp');
        // VS Code Stable keeps the name chats have pinned since 0.18.7; Insiders and other builds get their own junction.
        const install = vscode.env.uriScheme === 'vscode' ? '' : '-' + createHash('sha256').update(path.dirname(context.extensionPath).toLowerCase()).digest('hex').slice(0, 10);
        const linkPath = path.join(mcpDir, `current${install}`);
        await fs.mkdir(mcpDir, { recursive: true });
        const pointsHere = async () => {
            const existing = await fs.readlink(linkPath).catch(() => undefined);
            return !!existing && path.resolve(existing).toLowerCase() === path.resolve(realBin).toLowerCase();
        };
        if (!await pointsHere()) {
            // Build the new junction aside, then swap it in: the stable path is missing only between rmdir and rename.
            const temp = `${linkPath}.${process.pid}.${Date.now()}`;
            await fs.symlink(realBin, temp, 'junction');
            try {
                // rmdir removes only the junction itself, never its target contents.
                await fs.rmdir(linkPath).catch(() => fs.unlink(linkPath).catch(() => undefined));
                await fs.rename(temp, linkPath);
            } catch (err) {
                await fs.rmdir(temp).catch(() => undefined);
                // Another window of this installation swapped it at the same time.
                if (!await pointsHere()) {
                    throw err;
                }
            }
        }
        return { exe: path.join(linkPath, 'XppVsCode.Server.exe'), realBin };
    } catch (err) {
        log.appendLine(`Stable MCP junction unavailable, using direct path: ${(err as Error).message}`);
        return { exe: directExe, realBin };
    }
}

/** The team's rules for the agent (naming, prefixes, patterns) in the first workspace folder that has them. */
async function teamRulesFile(): Promise<{ file: string; stamp: string } | undefined> {
    for (const folder of vscode.workspace.workspaceFolders ?? []) {
        const file = vscode.Uri.joinPath(folder.uri, RulesFile).fsPath;
        const stat = await fs.stat(file).catch(() => undefined);
        if (stat?.isFile()) {
            return { file, stamp: `${stat.mtimeMs}` };
        }
    }
    return undefined;
}

export function registerMcpProvider(context: vscode.ExtensionContext, log: vscode.OutputChannel): void {
    const changed = new vscode.EventEmitter<void>();
    const rulesWatcher = vscode.workspace.createFileSystemWatcher(`**/${RulesFile}`);
    context.subscriptions.push(changed, rulesWatcher,
        rulesWatcher.onDidCreate(() => changed.fire()), rulesWatcher.onDidChange(() => changed.fire()), rulesWatcher.onDidDelete(() => changed.fire()));

    context.subscriptions.push(
        vscode.workspace.onDidChangeWorkspaceFolders(() => changed.fire()),
        vscode.workspace.onDidChangeConfiguration(e => e.affectsConfiguration('xpp.mcp.toolList') ? changed.fire() : undefined),
        onDidChangeEnvironment(() => changed.fire()),
    );

    context.subscriptions.push(vscode.lm.registerMcpServerDefinitionProvider('xpp.mcp', {
        onDidChangeMcpServerDefinitions: changed.event,
        provideMcpServerDefinitions: async () => {
            try {
                const env = await readActiveEnvironment();
                const { exe, realBin } = await resolveStableServerExe(context, log);
                const stateFile = projectStateFilePath();
                const args = ['--config', env.configFile, '--activity-log', '--project-state', stateFile];
                const project = await findActiveProject();
                if (project) {
                    args.push('--project', project);
                }
                const folders = (vscode.workspace.workspaceFolders ?? []).filter(f => f.uri.scheme === 'file').map(f => f.uri.fsPath);
                for (const folder of folders) {
                    args.push('--workspace', folder);
                }
                const rules = await teamRulesFile();
                if (rules) {
                    args.push('--rules', rules.file);
                }
                const toolList = vscode.workspace.getConfiguration('xpp').get<string>('mcp.toolList', 'search');
                if (toolList === 'full') {
                    args.push('--tool-list', 'full');
                }
                log.appendLine(`X++ MCP server: config ${env.configFile}, project ${project ?? 'none'}${rules ? `, team rules ${rules.file}` : ''}`);
                // Project switches sync live through --project-state without restarting the running MCP server.
                const extVersion = (context.extension.packageJSON as { version?: string }).version ?? '0.1.0';
                const version = `${extVersion}+${createHash('sha1').update(`${realBin}|${configurationSignature(env)}|${folders.join('|')}|${rules?.stamp ?? ''}|${toolList}`).digest('hex').slice(0, 8)}`;
                return [new vscode.McpStdioServerDefinition('F&O Studio', exe, args, {}, version)];
            } catch (err) {
                log.appendLine(`MCP server not started: ${(err as Error).message}`);
                return [];
            }
        },
    }));
}
