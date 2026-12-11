// Finds and deletes an area's prefixed objects through the metadata API: the bridge action list_objects (the metadata
// provider's names per type, filtered to the model) and the agent tool xpp_delete_object.
'use strict';

// Every type the tools create, directly or as a side effect (staging tables, staging extensions, ...).
const KnownTypes = [
    'AxAggregateDataEntity', 'AxAggregateDimension', 'AxAggregateMeasurement', 'AxClass', 'AxCompositeDataEntityView',
    'AxConfigurationKey', 'AxConfigurationKeyGroup', 'AxDataEntityView', 'AxDataEntityViewExtension', 'AxEdt', 'AxEdtExtension',
    'AxEnum', 'AxEnumExtension', 'AxEventSubscription', 'AxForm', 'AxFormExtension', 'AxFormPart', 'AxInfoPart', 'AxKpi',
    'AxLicenseCode', 'AxMacroDictionary', 'AxMap', 'AxMapExtension', 'AxMenu', 'AxMenuExtension',
    'AxMenuItemAction', 'AxMenuItemActionExtension', 'AxMenuItemDisplay', 'AxMenuItemDisplayExtension',
    'AxMenuItemOutput', 'AxMenuItemOutputExtension', 'AxPartCue', 'AxPartCueGroup', 'AxQuery', 'AxQuerySimpleExtension',
    'AxReference', 'AxReport', 'AxResource', 'AxSecurityDuty', 'AxSecurityDutyExtension', 'AxSecurityPolicy',
    'AxSecurityPrivilege', 'AxSecurityRole', 'AxSecurityRoleExtension', 'AxService', 'AxServiceGroup', 'AxTable',
    'AxTableCollection', 'AxTableExtension', 'AxTile', 'AxView', 'AxViewExtension', 'AxWorkflowApproval',
    'AxWorkflowApprovalExtension', 'AxWorkflowAutomatedTask', 'AxWorkflowCategory', 'AxWorkflowDueDateCalculationProvider',
    'AxWorkflowHierarchyAssignmentProvider', 'AxWorkflowParticipantAssignmentProvider', 'AxWorkflowQueueAssignmentProvider',
    'AxWorkflowTask', 'AxWorkflowTaskExtension', 'AxWorkflowTemplate', 'AxWorkflowTemplateExtension',
];

// Containers first, so references are removed before what they reference.
const DeleteFirst = ['AxMenuExtension', 'AxMenu', 'AxSecurityRoleExtension', 'AxSecurityRole', 'AxSecurityDutyExtension', 'AxSecurityDuty',
    'AxSecurityPolicy', 'AxSecurityPrivilege', 'AxTile', 'AxWorkflowTemplate', 'AxWorkflowApproval', 'AxWorkflowTask', 'AxPartCueGroup',
    'AxFormExtension', 'AxForm', 'AxServiceGroup', 'AxService', 'AxReport', 'AxDataEntityViewExtension', 'AxCompositeDataEntityView',
    'AxDataEntityView', 'AxViewExtension', 'AxView', 'AxQuerySimpleExtension', 'AxQuery', 'AxTableCollection', 'AxMap', 'AxTableExtension'];
const DeleteLast = ['AxTable', 'AxEdtExtension', 'AxEdt', 'AxEnumExtension', 'AxEnum', 'AxClass', 'AxLabelFile'];
const rank = t => DeleteFirst.includes(t) ? DeleteFirst.indexOf(t) : DeleteLast.includes(t) ? 1000 + DeleteLast.indexOf(t) : 500;

/** The object types named in an area's calls (objectType arguments), added to the known ones. */
function typesOf(mod) {
    const found = new Set();
    const walk = v => {
        if (Array.isArray(v)) v.forEach(walk);
        else if (v && typeof v === 'object') for (const [k, x] of Object.entries(v)) { if (k === 'objectType' && /^Ax\w+$/.test(x)) found.add(x); else walk(x); }
    };
    for (const c of mod.cases) walk(c.calls);
    return [...found];
}

function createObjects(server, model) {
    const types = new Set(KnownTypes);
    const usable = new Map();

    /** Objects of the model whose name (or extension suffix) carries the prefix, as [type, name]. */
    async function prefixed(prefix) {
        const found = [];
        for (const type of types) {
            if (usable.get(type) === false) continue;
            const r = await server.bridge('list_objects', { objectType: type, modelName: model, nameFilter: prefix, maxResults: 50 });
            if (!r.success) {
                if (/Unknown object type/i.test(r.message || '')) { usable.set(type, false); continue; }
                throw new Error(`list_objects ${type}: ${r.message}`);
            }
            usable.set(type, true);
            for (const o of r.objects || []) {
                const name = o.objectName;
                if (o.modelName === model && (name.startsWith(prefix) || name.split('.').pop().startsWith(prefix))) found.push([type, name]);
            }
        }
        return found;
    }

    return {
        /** Adds object types the area itself names (call recorders add the ones its run() cases use). */
        addTypes(list) { for (const t of list) types.add(t); },
        prefixed,
        /** Deletes every prefixed object (containers first; force on the last passes). Returns what is left. */
        async cleanup(prefix) {
            for (let pass = 0; pass < 6; pass++) {
                const left = (await prefixed(prefix)).sort((a, b) => rank(a[0]) - rank(b[0]));
                if (!left.length) return [];
                for (const [type, name] of left) {
                    await server.call('xpp_delete_object', { objectType: type, objectName: name, force: pass >= 2 });
                }
            }
            return prefixed(prefix);
        },
    };
}

module.exports = { createObjects, typesOf };
