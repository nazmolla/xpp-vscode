import { createHash } from 'crypto';
import { promises as fs } from 'fs';
import * as os from 'os';
import * as path from 'path';
import * as vscode from 'vscode';
import { configurationSignature, onDidChangeEnvironment, readActiveEnvironment } from './environment';
import { findActiveProject, projectStateFilePath } from './project';

const RulesFile = '.xpp/agent-rules.md';

/**
 * Resolves a stable, non-versioned executable path (%LOCALAPPDATA%\FnOStudio\mcp\current\XppVsCode.Server.exe)
 * via a directory junction to this extension's server/bin folder. Hosts that pin the MCP server command path
 * inside a chat session (such as Copilot Agent Host) then automatically pick up upgraded server binaries
 * without requiring a new chat session.
 */
async function resolveStableServerExe(context: vscode.ExtensionContext, log: vscode.OutputChannel): Promise<{ exe: string; realBin: string }> {
    const realBin = context.asAbsolutePath('server/bin');
    const directExe = path.join(realBin, 'XppVsCode.Server.exe');
    if (context.extensionMode !== vscode.ExtensionMode.Production) {
        return { exe: directExe, realBin };
    }
    try {
        const mcpDir = path.join(process.env.LOCALAPPDATA || os.tmpdir(), 'FnOStudio', 'mcp');
        const linkPath = path.join(mcpDir, 'current');
        await fs.mkdir(mcpDir, { recursive: true });
        const normalizedTarget = path.resolve(realBin).toLowerCase();
        let needsLink = true;
        try {
            const existing = await fs.readlink(linkPath);
            if (path.resolve(existing).toLowerCase() === normalizedTarget) {
                needsLink = false;
            }
        } catch {
            // Link does not exist yet or is not a symlink/junction.
        }
        if (needsLink) {
            // rmdir removes only the junction itself, never its target contents.
            await fs.rmdir(linkPath).catch(() => fs.unlink(linkPath).catch(() => undefined));
            await fs.symlink(realBin, linkPath, 'junction');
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
                log.appendLine(`X++ MCP server: config ${env.configFile}, project ${project ?? 'none'}${rules ? `, team rules ${rules.file}` : ''}`);
                // Project switches sync live through --project-state without restarting the running MCP server.
                const extVersion = (context.extension.packageJSON as { version?: string }).version ?? '0.1.0';
                const version = `${extVersion}+${createHash('sha1').update(`${realBin}|${configurationSignature(env)}|${folders.join('|')}|${rules?.stamp ?? ''}`).digest('hex').slice(0, 8)}`;
                return [new vscode.McpStdioServerDefinition('F&O Studio', exe, args, {}, version)];
            } catch (err) {
                log.appendLine(`MCP server not started: ${(err as Error).message}`);
                return [];
            }
        },
    }));
}
