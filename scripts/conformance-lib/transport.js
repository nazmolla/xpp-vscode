// Conformance runner transport: one F&O Studio MCP server over stdio (one JSON-RPC message per line).
// call(name, args) sends tools/call as an agent does; bridge(action, body) sends xpp/bridge (the extension's channel).
'use strict';
const { spawn } = require('child_process');
const readline = require('readline');

class Server {
    constructor(exe, config, project) {
        this.child = spawn(exe, ['--config', config, '--project', project], { stdio: ['pipe', 'pipe', 'pipe'], windowsHide: true });
        this.child.stderr.on('data', () => undefined);
        this.waits = new Map();
        this.id = 1;
        readline.createInterface({ input: this.child.stdout }).on('line', line => {
            let msg;
            try { msg = JSON.parse(line); } catch { return; }
            const resolve = this.waits.get(msg.id);
            if (resolve) { this.waits.delete(msg.id); resolve(msg); }
        });
    }
    send(method, params) {
        return new Promise(resolve => {
            const id = this.id++;
            this.waits.set(id, resolve);
            this.child.stdin.write(JSON.stringify({ jsonrpc: '2.0', id, method, params }) + '\n');
        });
    }
    async init() {
        await this.send('initialize', { protocolVersion: '2025-06-18', capabilities: {}, clientInfo: { name: 'conformance', version: '1' } });
        this.child.stdin.write('{"jsonrpc":"2.0","method":"notifications/initialized"}\n');
    }
    /** An agent tool call: { text, isError }. */
    async call(name, args) {
        const res = await this.send('tools/call', { name, arguments: args || {} });
        if (res.error) return { text: `JSON-RPC ERROR: ${JSON.stringify(res.error)}`, isError: true };
        return { text: (res.result?.content || []).map(c => c.text ?? '').join('\n'), isError: !!res.result?.isError };
    }
    /** A bridge action: its parsed JSON result. Throws on a transport error. */
    async bridge(action, body) {
        const res = await this.send('xpp/bridge', { action, body: body || {} });
        if (res.error) throw new Error(`xpp/bridge ${action}: ${JSON.stringify(res.error)}`);
        const result = res.result;
        if (typeof result !== 'string') return result;
        try { return JSON.parse(result); } catch { return { success: false, message: result }; }
    }
    stop() { try { this.child.stdin.end(); } catch { } setTimeout(() => { try { this.child.kill(); } catch { } }, 1000); }
}

module.exports = { Server };
