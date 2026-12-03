import { DataClient, DatabaseTarget } from '../data/client';

/** One measure reconciliation check comparing a Power BI / Fabric / DAX value against an authoritative F&O AxDB SELECT. */
export interface ReconcileCheck {
    name: string;
    fnoSql: string;
    expectedValue: number;
    /** Absolute tolerance (default 0.01). */
    toleranceAbs?: number;
    /** Optional percentage tolerance as a fraction (e.g. 0.001 = 0.1%). */
    tolerancePct?: number;
}

export interface ReconcileCheckResult {
    name: string;
    fnoSql: string;
    expectedValue: number;
    fnoValue?: number;
    varianceAbs?: number;
    variancePct?: number;
    passed: boolean;
    error?: string;
    hints: string[];
}

export interface ReconcileSuiteResult {
    passed: number;
    failed: number;
    results: ReconcileCheckResult[];
    markdown: string;
}

export interface ReconcileOptions {
    noAccessMessage?: string;
    signal?: AbortSignal;
}

/** Most checks in one run: each runs a query on the environment's database. */
export const MaxReconcileChecks = 50;

/**
 * Runs read-only F&O reconciliation checks against AxDB (SELECT only, rolled back) and explains variances using
 * D365FO-specific heuristics (DataAreaId, ValidTimeState, UTC, AmountCur vs AmountMST, join fan-out, enums/IsDelete).
 * A query that returns no row or NULL fails the check (an aggregate over no rows is NULL, not 0).
 */
export async function reconcileMeasures(
    client: DataClient,
    getTarget: () => Promise<DatabaseTarget | undefined>,
    checks: ReconcileCheck[],
    options: ReconcileOptions = {},
): Promise<ReconcileSuiteResult> {
    if (!checks || checks.length === 0) {
        return { passed: 0, failed: 0, results: [], markdown: 'No reconciliation checks provided.' };
    }
    if (checks.length > MaxReconcileChecks) {
        const msg = `Too many checks: ${checks.length} (at most ${MaxReconcileChecks} per run). Split them into several runs.`;
        return { passed: 0, failed: checks.length, results: [], markdown: msg };
    }
    const target = await getTarget();
    if (!target) {
        const msg = options.noAccessMessage ?? 'NO DATABASE ACCESS: request database credentials first.';
        return { passed: 0, failed: checks.length, results: checks.map(c => ({ name: c.name, fnoSql: c.fnoSql, expectedValue: c.expectedValue, passed: false, error: msg, hints: [] })), markdown: msg };
    }

    const results: ReconcileCheckResult[] = [];
    for (const check of checks) {
        if (options.signal?.aborted) {
            break;
        }
        const tolAbs = check.toleranceAbs ?? 0.01;
        try {
            const qr = await client.query(target, check.fnoSql, { maxRows: 10 }, options.signal);
            const firstSet = qr.resultSets[0];
            const raw = firstSet?.rows?.[0]?.[0];
            if (raw === null || raw === undefined) {
                results.push({
                    name: check.name,
                    fnoSql: check.fnoSql,
                    expectedValue: check.expectedValue,
                    passed: false,
                    error: firstSet?.rows?.length ? 'F&O query returned NULL.' : 'F&O query returned no rows.',
                    hints: ['SUM/MIN/MAX over no matching rows return NULL: check the filters (DATAAREAID, dates, statuses), or wrap the aggregate in COALESCE(..., 0) if no rows really means 0.'],
                });
                continue;
            }
            const fnoValue = Number(raw);
            if (!Number.isFinite(fnoValue)) {
                results.push({
                    name: check.name,
                    fnoSql: check.fnoSql,
                    expectedValue: check.expectedValue,
                    passed: false,
                    error: `F&O query returned non-numeric value: ${String(raw)}`,
                    hints: ['Ensure the F&O SQL query returns a single numeric aggregate (e.g. SELECT SUM(...) or SELECT COUNT(*)).'],
                });
                continue;
            }
            const varianceAbs = check.expectedValue - fnoValue;
            const variancePct = fnoValue !== 0 ? Math.abs(varianceAbs / fnoValue) : (varianceAbs === 0 ? 0 : 1);
            const withinAbs = Math.abs(varianceAbs) <= tolAbs;
            const withinPct = check.tolerancePct !== undefined && variancePct <= check.tolerancePct;
            const passed = withinAbs || withinPct;
            results.push({
                name: check.name,
                fnoSql: check.fnoSql,
                expectedValue: check.expectedValue,
                fnoValue,
                varianceAbs,
                variancePct,
                passed,
                hints: passed ? [] : diagnoseVariance(check.fnoSql, check.expectedValue, fnoValue),
            });
        } catch (err) {
            results.push({
                name: check.name,
                fnoSql: check.fnoSql,
                expectedValue: check.expectedValue,
                passed: false,
                error: (err as Error).message,
                hints: ['Verify table/column names with xpp_describe_data_model and ensure the SQL is read-only SELECT.'],
            });
        }
    }

    const passed = results.filter(r => r.passed).length;
    const failed = results.length - passed;
    const cancelled = results.length < checks.length ? `**Cancelled** after ${results.length} of ${checks.length} checks.\n\n` : '';
    return { passed, failed, results, markdown: cancelled + formatReconciliationMarkdown(results, passed, failed) };
}

/** D365FO-specific heuristics to explain why a Power BI / Fabric measure differs from AxDB. */
export function diagnoseVariance(sql: string, expectedValue: number, fnoValue: number): string[] {
    const hints: string[] = [];
    const upper = sql.toUpperCase();

    if (!upper.includes('DATAAREAID')) {
        hints.push('Missing DATAAREAID filter in F&O SQL: check whether the Power BI / Fabric measure filters to one legal entity while F&O summed all companies (or vice versa).');
    }
    if (fnoValue !== 0 && expectedValue !== 0) {
        const ratio = Math.abs(expectedValue / fnoValue);
        const nearestInt = Math.round(ratio);
        if (nearestInt >= 2 && Math.abs(ratio - nearestInt) < 0.03) {
            hints.push(`Target value is ~${nearestInt}x the F&O value: check for 1:N join fan-out in the Fabric view or semantic model (e.g. joining header to lines, InventDim, or LogisticsPostalAddress without deduplication).`);
        }
    }
    if (/\bAMOUNTCUR\b/.test(upper) || /\bAMOUNTMST\b/.test(upper) || /\bLINEAMOUNT\b/.test(upper)) {
        hints.push('Currency check: confirm both sides use the same currency column (AmountCur transaction currency vs AmountMST accounting currency vs ReportingCurrencyAmount).');
    }
    if (/\bCREATEDDATETIME\b|\bMODIFIEDDATETIME\b|\bTRANSDATE\b/.test(upper)) {
        hints.push('Timezone / cutoff check: F&O stores UtcDateTime in UTC while reports may apply company/user timezone; also check Fabric Link sync latency (SinkModifiedOn).');
    }
    if (/\bVALIDFROM\b|\bVALIDTO\b/.test(upper) === false && /\bLOGISTICSPOSTALADDRESS\b|\bHCMWORKER\b|\bEXCHANGERATE\b/.test(upper)) {
        hints.push('Date-effective table detected: verify ValidFrom/ValidTo as-of date filtering matches between F&O and Fabric.');
    }
    if (!/\bISDELETE\b/.test(upper)) {
        hints.push('Fabric Link soft-deletes & duplicates: ensure Fabric views filter ISNULL(IsDelete, 0) = 0 and deduplicate incremental records; check cancelled/unposted enum statuses (e.g. SalesStatus, Posted).');
    }
    return hints;
}

export function formatReconciliationMarkdown(results: ReconcileCheckResult[], passed: number, failed: number): string {
    const lines = [
        '# F&O Measure Reconciliation Report',
        '',
        `**Summary:** ${passed} passed, ${failed} failed (${results.length} total)`,
        '',
        '| Measure | Status | BI / Target | F&O (AxDB) | Variance | Variance % |',
        '|---|---|---:|---:|---:|---:|',
    ];
    for (const r of results) {
        const status = r.passed ? '**PASS**' : '**FAIL**';
        const fno = r.fnoValue !== undefined ? r.fnoValue.toFixed(2) : 'error';
        const vAbs = r.varianceAbs !== undefined ? (r.varianceAbs >= 0 ? '+' : '') + r.varianceAbs.toFixed(2) : '-';
        const vPct = r.variancePct !== undefined ? (r.variancePct * 100).toFixed(2) + '%' : '-';
        lines.push(`| ${r.name.replace(/\|/g, '\\|')} | ${status} | ${r.expectedValue.toFixed(2)} | ${fno} | ${vAbs} | ${vPct} |`);
    }

    const failures = results.filter(r => !r.passed);
    if (failures.length > 0) {
        lines.push('', '## Variance Diagnostics');
        for (const f of failures) {
            lines.push(`### ${f.name}`);
            if (f.error) lines.push(`- **Error:** ${f.error}`);
            for (const h of f.hints) lines.push(`- ${h}`);
        }
    }
    return lines.join('\n') + '\n';
}
