#!/usr/bin/env node
// Runs a command while holding the machine-wide test lock: node scripts/with-test-lock.js <command> [args...]
// Use it for everything that writes the shared XvsDemo project or builds the shared testcust model (golden master,
// smoke test, security probes, xpp_build of testcust, form-pattern/scaffold tests), so parallel work never overlaps.
// Waits for the lock (up to 60 minutes); a lock older than 90 minutes is considered abandoned.
'use strict';
const { spawn } = require('child_process');
const fs = require('fs');
const os = require('os');
const path = require('path');

const lock = path.join(os.tmpdir(), 'xpp-vscode-test.lock');
const [cmd, ...rest] = process.argv.slice(2);
if (!cmd) {
    console.error('usage: node scripts/with-test-lock.js <command> [args...]');
    process.exit(2);
}

function tryTake() {
    try {
        fs.writeFileSync(lock, JSON.stringify({ pid: process.pid, cwd: process.cwd(), command: [cmd, ...rest].join(' '), at: new Date().toISOString() }), { flag: 'wx' });
        return true;
    } catch {
        try {
            if (Date.now() - fs.statSync(lock).mtimeMs > 90 * 60_000) fs.rmSync(lock, { force: true });
        } catch { }
        return false;
    }
}

(async () => {
    const deadline = Date.now() + 60 * 60_000;
    let told = false;
    while (!tryTake()) {
        if (Date.now() > deadline) {
            console.error(`Test lock still held after 60 minutes: ${fs.readFileSync(lock, 'utf8')}`);
            process.exit(3);
        }
        if (!told) {
            console.error(`Waiting for the test lock (${(() => { try { return fs.readFileSync(lock, 'utf8'); } catch { return '?'; } })()})...`);
            told = true;
        }
        await new Promise(r => setTimeout(r, 5000));
    }
    const release = () => { try { fs.rmSync(lock, { force: true }); } catch { } };
    process.on('exit', release);
    const child = spawn(cmd, rest, { stdio: 'inherit', shell: true });
    child.on('exit', code => { release(); process.exit(code ?? 1); });
    process.on('SIGINT', () => child.kill());
})();
