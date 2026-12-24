#!/usr/bin/env node
'use strict';

const { spawn, execFileSync } = require('child_process');
const fs = require('fs');
const os = require('os');
const path = require('path');

const ExtensionId = 'mnazmi.xpp-vscode';
const RulesFile = path.join('.xpp', 'agent-rules.md');
const Products = ['Code', 'Code - Insiders'];
const ExtensionFolders = ['.vscode', '.vscode-insiders'];

const log = message => process.stderr.write(`[fno-studio launcher] ${message}\n`);

function readJsonc(file) {
    let text;
    try {
        text = fs.readFileSync(file, 'utf8').replace(/^﻿/, '');
    } catch {
        return undefined;
    }
    let out = '';
    for (let i = 0; i < text.length; i++) {
        const c = text[i];
        if (c === '"') {
            const start = i;
            for (i++; i < text.length && text[i] !== '"'; i++) {
                if (text[i] === '\\') i++;
            }
            out += text.slice(start, i + 1);
        } else if (c === '/' && text[i + 1] === '/') {
            while (i < text.length && text[i] !== '\n') i++;
            out += '\n';
        } else if (c === '/' && text[i + 1] === '*') {
            i = text.indexOf('*/', i + 2);
            if (i < 0) break;
            i++;
        } else {
            out += c;
        }
    }
    try {
        return JSON.parse(out.replace(/,(\s*[}\]])/g, '$1'));
    } catch {
        return undefined;
    }
}

const norm = p => path.resolve(p).replace(/[\\/]+$/, '').toLowerCase();
const isWithin = (child, parent) => child === parent || child.startsWith(parent + path.sep);
const compareVersions = (a, b) => {
    const x = a.split('.').map(Number), y = b.split('.').map(Number);
    for (let i = 0; i < Math.max(x.length, y.length); i++) {
        if ((x[i] || 0) !== (y[i] || 0)) return (x[i] || 0) - (y[i] || 0);
    }
    return 0;
};

function fileUriToPath(uri) {
    try {
        const u = new URL(uri.replace(/^vscode-userdata:\/(?!\/)/i, 'file:///'));
        return u.protocol === 'file:' ? require('url').fileURLToPath(u) : undefined;
    } catch {
        return undefined;
    }
}

function knownWorkspaces() {
    const result = [];
    for (const product of Products) {
        const storage = path.join(process.env.APPDATA || '', product, 'User', 'workspaceStorage');
        let entries = [];
        try {
            entries = fs.readdirSync(storage);
        } catch {
            continue;
        }
        for (const entry of entries) {
            const meta = readJsonc(path.join(storage, entry, 'workspace.json'));
            const db = path.join(storage, entry, 'state.vscdb');
            if (!meta) continue;
            let mtime = 0;
            try {
                mtime = fs.statSync(db).mtimeMs;
            } catch { }
            if (meta.folder) {
                const folder = fileUriToPath(meta.folder);
                if (folder) result.push({ product, db, mtime, folders: [folder], settingsOf: () => readJsonc(path.join(folder, '.vscode', 'settings.json')) });
            } else if (meta.workspace) {
                const file = fileUriToPath(meta.workspace);
                const content = file && readJsonc(file);
                if (!content) continue;
                const folders = (content.folders || []).map(f => f.path ? path.resolve(path.dirname(file), f.path) : fileUriToPath(f.uri)).filter(Boolean);
                result.push({ product, db, mtime, folders, workspaceFile: file, settingsOf: () => content.settings });
            }
        }
    }
    return result;
}

function findWorkspace(start) {
    const target = norm(start);
    let best, bestDepth = -1;
    for (const ws of knownWorkspaces()) {
        for (const folder of ws.folders) {
            const f = norm(folder);
            if (!isWithin(target, f)) continue;
            if (f.length > bestDepth || (f.length === bestDepth && ws.mtime > best.mtime)) {
                best = ws;
                bestDepth = f.length;
            }
        }
    }
    return best;
}

function workspaceEnvironmentUrl(ws) {
    let sqlite;
    try {
        sqlite = require('node:sqlite');
    } catch {
        log('Node.js without node:sqlite (needs 22.5+): a workspace\'s own environment choice is not read.');
        return undefined;
    }
    if (!fs.existsSync(ws.db)) return undefined;
    let db;
    try {
        db = new sqlite.DatabaseSync(ws.db, { readOnly: true });
        const row = db.prepare('SELECT value FROM ItemTable WHERE lower(key) = ?').get(ExtensionId);
        return row ? JSON.parse(String(row.value))['xpp.environmentUrl'] || undefined : undefined;
    } catch (err) {
        log(`Workspace state not read (${err.message}).`);
        return undefined;
    } finally {
        try { db && db.close(); } catch { }
    }
}

const configFolder = () => path.join(process.env.LOCALAPPDATA || '', 'Microsoft', 'Dynamics365', 'XPPConfig');

function configForUrl(url) {
    let org;
    try {
        org = new URL(/^https?:\/\//i.test(url.trim()) ? url.trim() : `https://${url.trim()}`).hostname.split('.')[0].toLowerCase();
    } catch {
        return undefined;
    }
    let best;
    let files = [];
    try {
        files = fs.readdirSync(configFolder());
    } catch { }
    for (const file of files) {
        const m = /^(.+)___(\d+(?:\.\d+)+)\.json$/i.exec(file);
        if (m && m[1].toLowerCase() === org && (!best || compareVersions(m[2], best.version) > 0)) {
            best = { version: m[2], file: path.join(configFolder(), file) };
        }
    }
    return best && best.file;
}

function registryConfig() {
    try {
        const out = execFileSync('reg', ['query', 'HKCU\\Software\\Microsoft\\Dynamics\\AX7\\Development\\Configurations', '/v', 'CurrentMetadataConfig'],
            { encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'] });
        const value = /CurrentMetadataConfig\s+REG_\w+\s+(.+)/.exec(out);
        const file = value && value[1].trim();
        return file && /\.json$/i.test(file) && fs.existsSync(file) ? file : undefined;
    } catch {
        return undefined;
    }
}

function localAosConfig(product) {
    const file = path.join(process.env.APPDATA || '', product, 'User', 'globalStorage', ExtensionId, `${os.hostname().toLowerCase()}.json`);
    return fs.existsSync(file) ? file : undefined;
}

function serverExe() {
    if (process.env.XPP_SERVER_EXE) return { exe: process.env.XPP_SERVER_EXE, from: 'XPP_SERVER_EXE' };
    let best;
    for (const folder of ExtensionFolders) {
        const root = path.join(os.homedir(), folder, 'extensions');
        let entries = [];
        try {
            entries = fs.readdirSync(root);
        } catch {
            continue;
        }
        for (const entry of entries) {
            const m = /^mnazmi\.xpp-vscode-(\d+(?:\.\d+)+)$/i.exec(entry);
            const exe = m && path.join(root, entry, 'server', 'bin', 'XppVsCode.Server.exe');
            if (exe && fs.existsSync(exe) && (!best || compareVersions(m[1], best.version) > 0)) {
                best = { version: m[1], exe };
            }
        }
    }
    return best && { exe: best.exe, from: `extension ${best.version}` };
}

function resolve(start) {
    const ws = findWorkspace(start);
    const product = ws ? ws.product : 'Code';
    const userSettings = readJsonc(path.join(process.env.APPDATA || '', product, 'User', 'settings.json')) || {};
    const wsSettings = (ws && ws.settingsOf()) || {};

    const wsUrl = ws && workspaceEnvironmentUrl(ws);
    const url = wsUrl || (typeof userSettings['xpp.environmentUrl'] === 'string' && userSettings['xpp.environmentUrl'].trim()) || undefined;
    let config, configFrom;
    if (process.env.XPP_CONFIG) [config, configFrom] = [process.env.XPP_CONFIG, 'XPP_CONFIG'];
    else if (url && (config = configForUrl(url))) configFrom = `${wsUrl ? 'workspace' : 'user setting'} environment ${url}`;
    else if ((config = registryConfig())) configFrom = 'registry CurrentMetadataConfig';
    else if ((config = localAosConfig(product))) configFrom = 'local AOS';

    const project = process.env.XPP_PROJECT || (typeof wsSettings['xpp.project'] === 'string' && wsSettings['xpp.project']) || undefined;

    const rules = (ws ? ws.folders : [start]).map(f => path.join(f, RulesFile)).find(f => fs.existsSync(f));

    return { start, workspace: ws ? ws.workspaceFile || ws.folders[0] : undefined, environmentUrl: url, config, configFrom, project, rules, server: serverExe() };
}

function main() {
    const argv = process.argv.slice(2);
    const printOnly = argv.includes('--print');
    const start = argv.find(a => !a.startsWith('--')) || process.env.CLAUDE_PROJECT_DIR || process.cwd();
    const r = resolve(start);

    if (printOnly) {
        process.stdout.write(JSON.stringify(r, null, 2) + '\n');
        return;
    }
    if (!r.server) {
        log('F&O Studio is not installed in VS Code (no mnazmi.xpp-vscode extension found). Set XPP_SERVER_EXE to use another build.');
        process.exit(1);
    }
    if (!r.config) {
        log('No D365FO configuration found. Connect to an environment in VS Code first, or set XPP_CONFIG.');
        process.exit(1);
    }
    if (!r.workspace) {
        log(`No VS Code workspace contains ${start}: no project or team rules, environment from ${r.configFrom}.`);
    }
    log(`server ${r.server.from} | config ${r.config} (${r.configFrom}) | project ${r.project || 'none'} | rules ${r.rules || 'none'}`);

    const args = ['--config', r.config];
    if (r.project) args.push('--project', r.project);
    if (r.rules) args.push('--rules', r.rules);
    const child = spawn(r.server.exe, args, { stdio: 'inherit', windowsHide: true });
    const stop = () => child.kill();
    process.on('SIGINT', stop);
    process.on('SIGTERM', stop);
    process.on('exit', stop);
    child.on('error', err => {
        log(`Server not started: ${err.message}`);
        process.exit(1);
    });
    child.on('exit', (code, signal) => process.exit(code ?? (signal ? 1 : 0)));
}

main();
