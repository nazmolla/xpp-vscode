import { Dataverse } from '../dataverse';

/**
 * State of a unified environment's Finance and Operations side, read before a deploy, sync or test run so they don't
 * fail deep inside the service: the environment state from msprov_getfinopsapplicationdetails (ExternalOrchestration
 * while a deploy or sync holds it) and the deploy/sync operations from msprov_operationhistories.
 */

export interface EnvironmentOperation {
    /** Deploy or DBSync. */
    name: string;
    description: string;
    /** InProgress, Succeeded, Failed... */
    status: string;
    /** Status of the system job while the operation runs (Waiting For Resources, In Progress). */
    jobStatus?: string;
    createdOn: string;
    createdBy?: string;
    jobId?: string;
}

export interface EnvironmentStatus {
    /** finopsenvironmentstate as the service reports it. */
    state?: string;
    deploymentType?: string;
    applicationVersion?: string;
    platformVersion?: string;
    environmentId?: string;
    /** No operation runs and the state doesn't say one does. */
    ready: boolean;
    running: EnvironmentOperation[];
    recent: EnvironmentOperation[];
}

const Formatted = 'OData.Community.Display.V1.FormattedValue';
const Annotations = { Prefer: `odata.include-annotations="${Formatted}"` };
/** States in which the environment refuses a deploy or sync. */
const BusyStates = /orchestration/i;
const RecentCount = 8;

const formatted = (row: any, field: string): string | undefined => row?.[`${field}@${Formatted}`] ?? row?.[field]?.toString();

/** Reads the environment state and its deploy/sync operations (read-only). */
export async function readEnvironmentStatus(dv: Dataverse, signal?: AbortSignal): Promise<EnvironmentStatus> {
    // A function on this org: as a POST action it returns 404.
    const details = await dv.json('GET', 'msprov_getfinopsapplicationdetails()', undefined, {}, signal);
    const history = await dv.json('GET', 'msprov_operationhistories?$select=msprov_name,msprov_description,statuscode,createdon,'
        + `msprov_asyncoperationid,_createdby_value&$orderby=createdon desc&$top=${RecentCount}`, undefined, Annotations, signal);
    const recent: EnvironmentOperation[] = (history?.value ?? []).map((row: any) => ({
        name: row.msprov_name ?? '',
        description: row.msprov_description ?? '',
        status: formatted(row, 'statuscode') ?? '',
        createdOn: row.createdon ?? '',
        createdBy: formatted(row, '_createdby_value'),
        jobId: row.msprov_asyncoperationid || undefined,
    }));
    const running = recent.filter(o => /progress|waiting|queued|pending/i.test(o.status));
    for (const op of running) {
        if (op.jobId) {
            const job = await dv.json('GET', `asyncoperations(${op.jobId})?$select=statuscode`, undefined, Annotations, signal).catch(() => undefined);
            op.jobStatus = formatted(job, 'statuscode');
        }
    }
    const state: string | undefined = details?.finopsenvironmentstate || undefined;
    return {
        state,
        deploymentType: details?.applicationdeploymenttype || undefined,
        applicationVersion: details?.applicationversion || undefined,
        platformVersion: details?.platformversion || undefined,
        environmentId: details?.finopsenvironmentid || undefined,
        ready: running.length === 0 && !(state && BusyStates.test(state)),
        running,
        recent,
    };
}

function describe(op: EnvironmentOperation): string {
    return `${op.createdOn.replace('T', ' ').replace(/:\d\dZ$/, ' UTC')} ${op.name} (${op.description}) ${op.status}`
        + `${op.jobStatus ? ` / ${op.jobStatus}` : ''}${op.createdBy ? `, by ${op.createdBy}` : ''}${op.jobId ? `, job ${op.jobId}` : ''}`;
}

/** Plain text for a log or an agent: READY or BUSY, the state, what runs and the last operations. */
export function formatEnvironmentStatus(status: EnvironmentStatus): string {
    const lines = [
        `${status.ready ? 'READY' : 'BUSY'}: environment state ${status.state ?? 'unknown'}`
        + `${status.deploymentType ? `, ${status.deploymentType}` : ''}${status.applicationVersion ? `, application ${status.applicationVersion}` : ''}`
        + `${status.platformVersion ? `, platform ${status.platformVersion}` : ''}.`,
    ];
    if (status.running.length) {
        lines.push('Running:', ...status.running.map(o => `  ${describe(o)}`));
    } else if (!status.ready) {
        lines.push('No running deploy or sync is listed; another operation (servicing, refresh) may hold the environment.');
    }
    if (status.recent.length) {
        lines.push('Recent operations:', ...status.recent.map(o => `  ${describe(o)}`));
    }
    return lines.join('\n');
}

/** Fails with the status when the environment can't take a deploy, sync or test run now. */
export async function ensureEnvironmentReady(dv: Dataverse, what: string, signal?: AbortSignal): Promise<void> {
    const status = await readEnvironmentStatus(dv, signal);
    if (!status.ready) {
        throw new Error(`The environment can't start the ${what} now; retry when the running operation ends.\n${formatEnvironmentStatus(status)}`);
    }
}
