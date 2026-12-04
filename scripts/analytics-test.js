// Tests Phase 1 BI/Fabric analytics tools (xpp_describe_data_model, xpp_generate_data_dictionary) against standard and XvsDemo objects.
// Usage: node scripts/analytics-test.js [--config <json>]
const { spawn, execSync } = require('child_process');
const path = require('path');

const argv = process.argv.slice(2);
const configArg = argv.indexOf('--config');
const reg = configArg >= 0 ? '' : execSync('reg query "HKCU\\Software\\Microsoft\\Dynamics\\AX7\\Development\\Configurations" /v CurrentMetadataConfig', { encoding: 'utf8' });
const config = configArg >= 0 ? argv[configArg + 1] : /CurrentMetadataConfig\s+REG_SZ\s+(.+)/.exec(reg)?.[1]?.trim();
if (!config) { console.log('No active D365FO configuration.'); process.exit(2); }

const child = spawn(path.resolve(__dirname, '..', 'server', 'bin', 'XppVsCode.Server.exe'), ['--config', config], { windowsHide: true });
const pending = new Map();
let out = '', nextId = 1;
child.stdout.on('data', d => {
    out += d.toString();
    const lines = out.split('\n');
    out = lines.pop();
    for (const line of lines) {
        if (!line.trim()) continue;
        try {
            const msg = JSON.parse(line);
            const p = pending.get(msg.id);
            if (p) { pending.delete(msg.id); p(msg); }
        } catch {}
    }
});

const rpc = (method, params, ms = 120000) => new Promise(resolve => {
    const id = nextId++;
    const t = setTimeout(() => { pending.delete(id); resolve({ timeout: true }); }, ms);
    pending.set(id, m => { clearTimeout(t); resolve(m); });
    child.stdin.write(JSON.stringify({ jsonrpc: '2.0', id, method, params }) + '\n');
});
const tool = async (name, args) => {
    const r = await rpc('tools/call', { name, arguments: args });
    return { text: r.result?.content?.[0]?.text ?? JSON.stringify(r.error ?? r), isError: !!r.result?.isError || !!r.timeout };
};
const bridge = async (action, body) => {
    const r = await rpc('xpp/bridge', { action, body });
    return typeof r.result === 'string' ? JSON.parse(r.result) : r.result;
};

let passed = 0, failed = 0;
function check(name, ok, detail) {
    if (ok) { passed++; console.log(`PASS  ${name}`); }
    else { failed++; console.log(`FAIL  ${name}\n      ${String(detail).slice(0, 300)}`); }
}

(async () => {
    try {
        const init = await rpc('initialize', { protocolVersion: '2024-11-05', capabilities: {}, clientInfo: { name: 'analytics-test', version: '1.0' } });
        check('initialize', !!init.result?.serverInfo, JSON.stringify(init));

        // 1. Standard table with enums, relations, writers and Fabric Link row-version eligibility
        const cust = await tool('xpp_describe_data_model', { objectName: 'CustTable', objectType: 'AxTable', includeWriters: true });
        check('describe CustTable', !cust.isError && cust.text.includes('AxTable CustTable') && cust.text.includes('AllowRowVersionChangeTracking: Yes') && cust.text.includes('FabricLinkEligible: Yes') && cust.text.includes('PrimaryKey:') && cust.text.includes('Enums (') && cust.text.includes('GlobalOptionsetMetadata'), cust.text);

        // 2. Derived table (table inheritance: DirPerson -> DirPartyTable)
        const person = await bridge('describe_data_model', { objectType: 'AxTable', objectName: 'DirPerson' });
        check('describe DirPerson inheritance', person?.success === true && Array.isArray(person.inheritanceChain) && person.inheritanceChain.some(t => /DirPartyTable/i.test(t))
            && (person.fabricLinkNotes || []).some(n => /Derived table/i.test(n)), JSON.stringify(person));

        // 3. Transaction table (SalesLine) structured check
        const salesLine = await bridge('describe_data_model', { objectType: 'AxTable', objectName: 'SalesLine' });
        check('describe SalesLine structured', salesLine?.success === true && salesLine.saveDataPerCompany === true && salesLine.fieldCount > 50, JSON.stringify({ success: salesLine?.success, saveDataPerCompany: salesLine?.saveDataPerCompany, fieldCount: salesLine?.fieldCount }));

        // 4. Data entity (CustCustomerV3Entity)
        const ent = await tool('xpp_describe_data_model', { objectName: 'CustCustomerV3Entity', objectType: 'AxDataEntityView', includeWriters: false });
        check('describe data entity CustCustomerV3Entity', !ent.isError && ent.text.includes('AxDataEntityView CustCustomerV3Entity') && ent.text.includes('Data sources ('), ent.text);

        // 5. Data Dictionary (Markdown)
        const md = await tool('xpp_generate_data_dictionary', { tables: ['CustTable', 'SalesLine'], format: 'markdown', language: 'en-US' });
        const custSummary = /\| AxTable \| `CustTable` \| Customers \| [^|]+ \| Yes \| [^|]+ \| Yes \| (\d+) \|/.exec(md.text);
        check('data dictionary Markdown', !md.isError && md.text.includes('# F&O Reporting Data Dictionary') && md.text.includes('## CustTable') && md.text.includes('## SalesLine') && Number(custSummary?.[1]) > 50, md.text.slice(0, 600));

        // 6. Data Dictionary (CSV)
        const csv = await tool('xpp_generate_data_dictionary', { tables: ['CustTable'], format: 'csv', language: 'en-US' });
        check('data dictionary CSV', !csv.isError && csv.text.startsWith('ObjectType,ObjectName,ObjectLabel,') && csv.text.includes('AxTable,CustTable,Customers,'), csv.text.slice(0, 400));

        // 7. Unknown object returns clean error
        const bad = await tool('xpp_describe_data_model', { objectName: 'XvsDoesNotExistTable999' });
        check('unknown table error handling', bad.isError && /not found/i.test(bad.text), bad.text);

        // 8. Fabric Link Planner: derived table inheritance + kernel table + entity decomposition
        const plan = await tool('xpp_plan_fabric_link', { tables: ['DirPerson', 'DATAAREA'], entities: ['CustCustomerV3Entity'], target: 'fabric', includeViews: true });
        check('plan Fabric Link (inheritance + kernel + entity)', !plan.isError
            && plan.text.includes('`DirPerson`') && plan.text.includes('`DirPartyTable`')
            && plan.text.includes('`DATAAREA`') && plan.text.includes('Kernel24h')
            && plan.text.includes('CREATE OR ALTER VIEW [dbo].[vw_DirPerson]')
            && plan.text.includes('CREATE OR ALTER VIEW [dbo].[vw_CustCustomerV3Entity]')
            && !plan.text.includes('1 = 1'), plan.text.slice(0, 700));

        // 9. Fabric Link Planner: Entity Store measurement decomposition
        const measPlan = await tool('xpp_plan_fabric_link', { measurements: ['QMSCAPACaseMeasure'], target: 'fabric', includeViews: false });
        check('plan Fabric Link from Entity Store measurement', !measPlan.isError
            && measPlan.text.includes('Power BI Embedded only') && measPlan.text.includes('Physical Tables to Select'), measPlan.text.slice(0, 500));

        // 10. BYOD & Entity Store Migration Assessor (two separate tracks)
        const assess = await tool('xpp_assess_bi_migration', { entities: ['CustCustomerV3Entity'], measurements: ['QMSCAPACaseMeasure'], format: 'markdown' });
        check('assess BI migration (BYOD + Entity Store tracks)', !assess.isError
            && assess.text.includes('Track A: BYOD Migration') && assess.text.includes('`CustCustomerV3Entity`')
            && assess.text.includes('Track B: Entity Store / Power BI Embedded Migration') && assess.text.includes('`QMSCAPACaseMeasure`')
            && assess.text.includes('DMFDEFINITIONGROUPENTITY') && assess.text.includes('BIMEASUREMENT'), assess.text.slice(0, 700));

        // 11. BYOD & Entity Store Migration Assessor (CSV)
        const assessCsv = await tool('xpp_assess_bi_migration', { entities: ['CustCustomerV3Entity'], measurements: ['QMSCAPACaseMeasure'], format: 'csv' });
        check('assess BI migration CSV', !assessCsv.isError
            && assessCsv.text.startsWith('Track,ObjectName,Model,')
            && assessCsv.text.includes('BYOD (Data Entity),CustCustomerV3Entity')
            && assessCsv.text.includes('Entity Store (Power BI Embedded),QMSCAPACaseMeasure'), assessCsv.text.slice(0, 400));

        // 12. Semantic Model Generator (TMDL)
        const sem = await bridge('generate_semantic_model', { modelName: 'SalesAnalytics', tables: ['CustTable', 'CustInvoiceJour', 'CustInvoiceTrans'], language: 'en-US', mode: 'directLake', includeEnumTables: true });
        check('generate TMDL semantic model', sem?.success === true
            && sem.files?.['database.tmdl']?.includes('compatibilityLevel: 1604')
            && sem.files?.['model.tmdl']?.includes('model Model')
            && sem.files?.['tables/Company.tmdl']?.includes('entityName: dataarea')
            && sem.files?.['relationships.tmdl']?.includes('relationship ')
            && sem.summary?.includes('Power BI Authoring MCP'), JSON.stringify({ success: sem?.success, keys: Object.keys(sem?.files || {}) }));

        // 13. Draft BI Row-Level Security (TMDL + Fabric SQL + XDS)
        const rls = await tool('xpp_draft_bi_security', { roles: ['SalesClerk'], tables: ['CustTable', 'CustInvoiceJour'], target: 'both' });
        check('draft BI security (TMDL + Fabric SQL RLS)', !rls.isError
            && rls.text.includes('role SalesClerk')
            && rls.text.includes('CREATE SECURITY POLICY [sec].[FnOCompanyRlsPolicy]')
            && rls.text.includes('[dbo].[custtable]')
            && rls.text.includes("N'SalesClerk'")
            && rls.text.includes('[securityuserrolecondition]')
            && !rls.text.includes('userdataareafilter'), rls.text.slice(0, 700));

        console.log(`\nSummary: ${passed} passed, ${failed} failed.`);
    } finally {
        try { child.kill(); } catch {}
        process.exit(failed > 0 ? 1 : 0);
    }
})();
