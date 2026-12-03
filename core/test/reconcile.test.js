const test = require('node:test');
const assert = require('node:assert/strict');
const { DataClient, reconcileMeasures, diagnoseVariance } = require('../dist');

function fakeClient(rowsBySql) {
    const transport = {
        async data(_action, body) {
            const val = rowsBySql[body.sql];
            if (val instanceof Error) throw val;
            return { success: true, resultSets: [{ columns: [{ name: 'val', type: 'decimal' }], rows: [[val]], truncated: false }], rowsAffected: 1, messages: [], elapsedMs: 5, committed: false };
        },
    };
    return new DataClient(transport);
}

const target = { environment: 'test', server: 'local', database: 'AxDB', cloud: false };

test('reconcileMeasures passes within tolerance and fails with variance diagnostics', async () => {
    const client = fakeClient({
        "SELECT SUM(AMOUNTMST) FROM CUSTINVOICEJOUR WHERE DATAAREAID = 'usmf'": 1000.00,
        "SELECT SUM(LINEAMOUNT) FROM SALESLINE": 500.00,
    });
    const res = await reconcileMeasures(client, async () => target, [
        { name: 'Total Invoiced (USMF)', fnoSql: "SELECT SUM(AMOUNTMST) FROM CUSTINVOICEJOUR WHERE DATAAREAID = 'usmf'", expectedValue: 1000.005, toleranceAbs: 0.01 },
        { name: 'Open Sales Amount', fnoSql: 'SELECT SUM(LINEAMOUNT) FROM SALESLINE', expectedValue: 1000.00, toleranceAbs: 0.01 },
    ]);
    assert.equal(res.passed, 1);
    assert.equal(res.failed, 1);
    assert.equal(res.results[0].passed, true);
    assert.equal(res.results[1].passed, false);
    assert.equal(res.results[1].varianceAbs, 500);
    assert.ok(res.results[1].hints.some(h => /DATAAREAID/i.test(h)), 'flags missing DATAAREAID');
    assert.ok(res.results[1].hints.some(h => /~2x|fan-out/i.test(h)), 'flags 2x join fan-out');
    assert.ok(res.markdown.includes('**PASS**') && res.markdown.includes('**FAIL**'));
});

test('reconcileMeasures returns clean message when database access is unavailable', async () => {
    const client = fakeClient({});
    const res = await reconcileMeasures(client, async () => undefined, [
        { name: 'Test', fnoSql: 'SELECT 1', expectedValue: 1 },
    ], { noAccessMessage: 'NO ACCESS' });
    assert.equal(res.passed, 0);
    assert.equal(res.failed, 1);
    assert.equal(res.markdown, 'NO ACCESS');
});

test('diagnoseVariance flags currency and UTC hints', () => {
    const hints = diagnoseVariance("SELECT SUM(AMOUNTCUR) FROM CUSTINVOICEJOUR WHERE DATAAREAID = 'usmf' AND CREATEDDATETIME >= '2026-01-01'", 120, 100);
    assert.ok(hints.some(h => /Currency check/i.test(h)));
    assert.ok(hints.some(h => /Timezone/i.test(h)));
});
