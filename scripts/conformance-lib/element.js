// Reads saved metadata through the metadata API: the bridge action dump_element (the element as the metadata provider
// reads it: every non-empty designer property, child collections, method source) parsed into a tree.
//
//   const el = await ctx.element('AxTable', 'MyTable')   // undefined when the element does not exist
//   el.prop('TableGroup')                    // 'Main'; properties hold the provider's value (defaults included)
//   el.list('Field Groups')                  // the items of a collection, by the dump's label (split words: Entry Points)
//   el.item('Relations', 'XvsDemoGroup')     // one item of a collection by name
//   el.sub('Design')                         // a single sub-object (form Design, approval outcome Deny, ...)
//   el.named('Grid')                         // the first node anywhere below with that name
//   el.nodes()                               // every node below (depth first, document order)
//   el.some('DataField', 'RecId')            // whether any node below has that property value
//   el.methods                               // { name: source }
//   el.text                                  // the dump of this node and everything below
'use strict';

class ElementNode {
    constructor(name, kind, indent) {
        this.name = name;
        this.kind = kind;
        this.indent = indent;
        this.props = {};
        this.lists = {};
        this.subs = {};
        this.methods = {};
        this.lines = [];
    }
    prop(name) { return this.props[name]; }
    list(label) { return this.lists[label] || []; }
    item(label, name) { return this.list(label).find(n => n.name === name); }
    sub(label) { return this.subs[label]; }
    children() { return [...Object.values(this.lists).flat(), ...Object.values(this.subs)].sort((a, b) => a.order - b.order); }
    nodes() { return this.children().flatMap(c => [c, ...c.nodes()]); }
    named(name) { return this.nodes().find(n => n.name === name); }
    some(prop, value) { return [this, ...this.nodes()].some(n => n.props[prop] === value); }
    get text() { return [...this.lines, ...this.children().map(c => c.text)].join('\n'); }
}

const header = /^(.+) \(([\w.]+)\)$/;
const property = /^([A-Za-z_]\w*) = (.*)$/;

/** Parses dump_element text into an ElementNode tree (root = the element). */
function parseDump(text) {
    let root, order = 0, textTarget;
    const stack = [];
    const add = (entry, line) => { for (let e = entry; e; e = e.parent) if (e.node) { e.node.lines.push(line); break; } };
    for (const raw of text.replace(/\r/g, '').split('\n')) {
        if (!raw.trim() || raw.startsWith('// ')) continue;
        const indent = raw.length - raw.trimStart().length;
        const line = raw.trim();
        if (line.startsWith('|')) {
            if (textTarget) textTarget.set(textTarget.get() === undefined ? line.slice(2) : `${textTarget.get()}\n${line.slice(2)}`);
            add(stack[stack.length - 1], raw);
            continue;
        }
        textTarget = undefined;
        while (stack.length && stack[stack.length - 1].indent >= indent) stack.pop();
        const top = stack[stack.length - 1];
        const owner = top?.node ?? top?.parent?.node;
        let m;
        if (top && top.node && (m = property.exec(line))) {
            top.node.props[m[1]] = m[2];
            top.node.lines.push(raw);
        } else if (top && top.node && line === 'Declaration') {
            const node = top.node;
            textTarget = { get: () => node.props.Declaration, set: v => { node.props.Declaration = v; } };
            node.lines.push(raw);
        } else if (top && top.node && /^\[.+\]$/.test(line)) {
            const label = line.slice(1, -1);
            top.node.lists[label] = top.node.lists[label] || [];
            top.node.lines.push(raw);
            stack.push({ indent, list: top.node.lists[label], parent: top });
        } else if (top && top.list && /^\w+\(\)$/.test(line)) {
            const name = line.slice(0, -2);
            owner.methods[name] = '';
            textTarget = { get: () => owner.methods[name] || undefined, set: v => { owner.methods[name] = v; } };
            owner.lines.push(raw);
        } else if ((m = header.exec(line))) {
            const node = new ElementNode(m[1], m[2], indent);
            node.order = order++;
            if (!top) root = node;
            else if (top.list) { top.list.push(node); node.parent = top.parent.node; }
            else { top.node.subs[node.name] = node; node.parent = top.node; }
            node.lines.push(raw);
            stack.push({ indent, node });
        } else if (owner) {
            owner.lines.push(raw);
        }
    }
    return root;
}

/**
 * Element reads for checks, through one server. A type the server cannot read throws (so a "was not saved" check can
 * never pass because the type is unreadable).
 */
function createReader(server) {
    const knownTypes = new Map();
    async function assertType(type) {
        if (!knownTypes.has(type)) {
            const r = await server.bridge('list_objects', { objectType: type, nameFilter: '___none___', maxResults: 1 });
            knownTypes.set(type, r.success !== false || !/Unknown object type/i.test(r.message || ''));
        }
        if (!knownTypes.get(type)) throw new Error(`the metadata API cannot read type ${type}`);
    }
    async function dump(type, name) {
        await assertType(type);
        const r = await server.bridge('dump_element', { objectType: type, objectName: name });
        if (r.success) return r.text;
        if (/not found/i.test(r.message || '')) return undefined;
        throw new Error(`dump_element ${type} ${name}: ${r.message}`);
    }
    return {
        dump,
        async element(type, name) {
            const text = await dump(type, name);
            return text === undefined ? undefined : parseDump(text);
        },
        async exists(type, name) { return (await dump(type, name)) !== undefined; },
    };
}

module.exports = { parseDump, createReader, ElementNode };
