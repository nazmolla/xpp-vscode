// Conformance: workflow elements, services, reports (report data provider datasets), assembly references and event
// subscriptions. Rules rest on a survey of every standard object in PackagesLocalDirectory 10.0.2790.108.
'use strict';
const prefix = 'XvsCfWf';
const p = name => `${prefix}${name}`;
const create = (objectType, name, body) => ({ name: 'xpp_create_object', arguments: { objectType, objectName: p(name), modelName: 'testcust', ...body } });
const update = (objectType, name, body) => ({ name: 'xpp_update_object', arguments: { objectType, objectName: p(name), ...body } });
const cls = (name, declaration, methods = []) => create('AxClass', name, { declaration, methods });
const actionItem = (name, object) => create('AxMenuItemAction', name, { properties: { Label: name, ObjectType: 'Class', Object: object } });
/** The first value of a property in the element (itself, then its nodes in document order). */
const tag = (el, name) => el && [el, ...el.nodes()].find(n => n.prop(name) !== undefined)?.prop(name);
const flat = el => (el?.text ?? '').replace(/\s+/g, ' ');
/** Every node of a report's datasets. */
const dataSetNodes = el => (el?.list('Data Sets') ?? []).flatMap(d => [d, ...d.nodes()]);
const dynamicFiltersOff = nodes => nodes.some(n => /^false$/i.test(n.prop('DynamicFilters') ?? ''));
const refused = (result, ...words) => {
    if (!result.isError && !/Nothing was saved|refus|not saved/i.test(result.text)) return `was saved: ${result.text.slice(0, 300)}`;
    const missing = words.filter(w => !new RegExp(w, 'i').test(result.text));
    return missing.length ? `refused, but the message does not mention ${missing.join(', ')}: ${result.text.slice(0, 400)}` : undefined;
};

const elementArgs = 'WorkflowElementEventArgs _workflowElementEventArgs';
const outcomes = [
    { name: 'Approve', actionMenuItem: p('Approve') },
    { name: 'Reject', actionMenuItem: p('Reject') },
    { name: 'RequestChange', actionMenuItem: p('RequestChange') },
];

module.exports = {
    prefix,
    cases: [
        {
            name: 'setup: workflow document, handlers, menu items, category, service class, report classes',
            standard: '-',
            calls: [
                create('AxQuery', 'Query', { dataSources: [{ name: 'XvsDemoGroup', table: 'XvsDemoGroup' }] }),
                cls('Document', `class ${p('Document')} extends WorkflowDocument\n{\n}`,
                    [`public QueryName getQueryName()\n{\n    return queryStr(${p('Query')});\n}`]),
                cls('NotADocument', `class ${p('NotADocument')}\n{\n}`),
                cls('TypeHandler', `class ${p('TypeHandler')} implements WorkflowStartedEventHandler, WorkflowCanceledEventHandler, WorkflowCompletedEventHandler\n{\n}`, [
                    'public void started(WorkflowEventArgs _workflowEventArgs)\n{\n}',
                    'public void canceled(WorkflowEventArgs _workflowEventArgs)\n{\n}',
                    'public void completed(WorkflowEventArgs _workflowEventArgs)\n{\n}',
                ]),
                cls('ElementHandler', `class ${p('ElementHandler')} implements WorkflowElementCompletedEventHandler, WorkflowElementReturnedEventHandler, WorkflowElemChangeRequestedEventHandler\n{\n}`, [
                    `public void completed(${elementArgs})\n{\n}`,
                    `public void returned(${elementArgs})\n{\n}`,
                    `public void changeRequested(${elementArgs})\n{\n}`,
                ]),
                cls('AutoHandler', `class ${p('AutoHandler')} implements WorkflowElementExecutionEventHandler\n{\n}`, [
                    `public void execute(${elementArgs})\n{\n}`,
                ]),
                cls('SubmitManager', `class ${p('SubmitManager')}\n{\n}`,
                    ['public static void main(Args _args)\n{\n}']),
                actionItem('Submit', p('SubmitManager')),
                actionItem('Resubmit', p('SubmitManager')),
                actionItem('Cancel', 'WorkflowCancelManager'),
                actionItem('Approve', 'WorkflowWorkItemActionManager'),
                actionItem('Reject', 'WorkflowWorkItemActionManager'),
                actionItem('RequestChange', 'WorkflowWorkItemActionManager'),
                actionItem('Delegate', 'WorkflowWorkItemActionManager'),
                create('AxWorkflowCategory', 'Category', { properties: { Label: 'Conformance', Module: 'Customer' } }),
                cls('SvcClass', `class ${p('SvcClass')}\n{\n}`, [
                    'public str getName()\n{\n    return \'name\';\n}',
                    'public static str staticOp()\n{\n    return \'static\';\n}',
                    'private str privateOp()\n{\n    return \'private\';\n}',
                ]),
                create('AxTable', 'RptTmp', { properties: { TableType: 'TempDB', Label: 'Conformance' }, fields: [{ name: 'GroupName', fieldType: 'String', extendedDataType: 'Name' }] }),
                cls('RptContract', `[DataContractAttribute]\nclass ${p('RptContract')}\n{\n    Name groupName;\n}`, [
                    '[DataMemberAttribute(\'GroupName\')]\npublic Name parmGroupName(Name _groupName = groupName)\n{\n    groupName = _groupName;\n    return groupName;\n}',
                ]),
                cls('RptDP', `[SRSReportParameterAttribute(classStr(${p('RptContract')}))]\nclass ${p('RptDP')} extends SRSReportDataProviderBase\n{\n    ${p('RptTmp')} tmp;\n}`, [
                    `[SRSReportDataSetAttribute(tableStr(${p('RptTmp')}))]\npublic ${p('RptTmp')} getTmp()\n{\n    select tmp;\n    return tmp;\n}`,
                    'public void processReport()\n{\n}',
                ]),
            ],
            check(results) {
                const bad = results.map((r, i) => (r.isError ? `[${i}] ${r.text.slice(0, 200)}` : '')).filter(Boolean);
                return bad.length ? `setup failed: ${bad.join(' | ')}` : undefined;
            },
        },

        // ── AxWorkflowApproval ──
        {
            name: 'approval: Deny is disabled by default; enabled outcomes keep their action menu items',
            standard: 'Deny disabled in 89/116 standard approvals; 0/116 have an enabled outcome without ActionMenuItem',
            calls: [create('AxWorkflowApproval', 'Approval', {
                properties: { Label: 'Conformance approval', Document: p('Document'), DocumentPreviewFieldGroup: 'Overview',
                    DocumentMenuItem: 'XvsDemoGroup', ResubmitMenuItem: p('Resubmit'), DelegateMenuItem: p('Delegate') }, outcomes,
            })],
            async check(results, { element }) {
                const saved = await element('AxWorkflowApproval', p('Approval'));
                if (!saved) return `not saved: ${results[0].text.slice(0, 400)}`;
                if (tag(saved.named('Deny'), 'Enabled') !== 'No') return `Deny is enabled: ${flat(saved.named('Deny'))}`;
                return undefined;
            },
        },
        {
            name: 'approval: an enabled outcome without an action menu item is refused',
            standard: '0/116 standard approvals have an enabled outcome without ActionMenuItem',
            calls: [create('AxWorkflowApproval', 'ApprovalNoItems', { properties: { Label: 'Conformance approval', Document: p('Document') } })],
            check: results => refused(results[0], 'ActionMenuItem'),
        },
        {
            name: 'approval: an outcome Type that differs from its slot is refused',
            standard: 'Approve is Complete, Deny is Deny, Reject is Return, RequestChange is RequestChange in 116/116 standard approvals',
            calls: [create('AxWorkflowApproval', 'ApprovalBadType', {
                properties: { Label: 'Conformance approval', Document: p('Document') },
                outcomes: [{ name: 'Approve', type: 'Deny', actionMenuItem: p('Approve') }, { name: 'Reject', enabled: 'No' }, { name: 'RequestChange', enabled: 'No' }],
            })],
            check: results => refused(results[0], 'Complete'),
        },
        {
            name: 'approval: a disabled Approve outcome is refused',
            standard: 'Approve enabled in 116/116 standard approvals (platform rule WorkflowApprovalApproveOutcomeRequired)',
            calls: [create('AxWorkflowApproval', 'ApprovalNoApprove', {
                properties: { Label: 'Conformance approval', Document: p('Document') },
                outcomes: [{ name: 'Approve', enabled: 'No' }, { name: 'Reject', enabled: 'No' }, { name: 'RequestChange', enabled: 'No' }],
            })],
            check: results => refused(results[0], 'Approve'),
        },
        {
            name: 'approval: a Document that does not extend WorkflowDocument is refused',
            standard: '231/238 Document classes of standard workflow types and approvals resolve to WorkflowDocument (rest unresolved)',
            calls: [create('AxWorkflowApproval', 'ApprovalBadDoc', { properties: { Label: 'Conformance approval', Document: p('NotADocument') }, outcomes })],
            check: results => refused(results[0], 'WorkflowDocument'),
        },
        {
            name: 'approval: an outcome event handler must implement the outcome interface',
            standard: 'Approve event handlers implement WorkflowElementCompletedEventHandler in 97/97 standard approvals',
            calls: [create('AxWorkflowApproval', 'ApprovalBadHandler', {
                properties: { Label: 'Conformance approval', Document: p('Document') },
                outcomes: [{ name: 'Approve', actionMenuItem: p('Approve'), eventHandler: p('TypeHandler') }, { name: 'Reject', enabled: 'No' }, { name: 'RequestChange', enabled: 'No' }],
            })],
            check: results => refused(results[0], 'WorkflowElementCompletedEventHandler'),
        },
        {
            name: 'approval: DocumentPreviewFieldGroup must be a field group of the document table',
            standard: '107/116 standard approvals set DocumentPreviewFieldGroup to a field group of the document query root table',
            calls: [update('AxWorkflowApproval', 'Approval', { properties: { DocumentPreviewFieldGroup: 'NoSuchFieldGroup' } })],
            check: results => refused(results[0], 'NoSuchFieldGroup'),
        },

        // ── AxWorkflowTemplate ──
        {
            name: 'workflow type: supported element named Type + ElementName, as the designer does',
            standard: '151/194 standard supported elements are named <Type><ElementName> (e.g. ApprovalPurchTableApproval)',
            calls: [create('AxWorkflowTemplate', 'Type', {
                properties: {
                    Label: 'Conformance type', Category: p('Category'), Document: p('Document'),
                    SubmitToWorkflowMenuItem: p('Submit'), CancelMenuItem: p('Cancel'),
                    StartedEventHandler: p('TypeHandler'), CompletedEventHandler: p('TypeHandler'), CanceledEventHandler: p('TypeHandler'),
                },
                supportedElements: [p('Approval')],
            })],
            async check(results, { element }) {
                const saved = await element('AxWorkflowTemplate', p('Type'));
                if (!saved) return `not saved: ${results[0].text.slice(0, 400)}`;
                const name = saved.list('Supported Elements')[0]?.prop('Name');
                return name === `Approval${p('Approval')}` ? undefined : `supported element named ${name}`;
            },
        },
        {
            name: 'workflow type: missing supported elements and submit/cancel menu items are reported',
            standard: 'SupportedElements empty in 3/124 standard types (2 obsolete), SubmitToWorkflowMenuItem 108/124, CancelMenuItem 100/124',
            calls: [create('AxWorkflowTemplate', 'TypeBare', { properties: { Label: 'Conformance type', Category: p('Category'), Document: p('Document') } })],
            check(results) {
                const t = results[0].text;
                if (results[0].isError) return undefined;
                const missing = ['SupportedElements', 'SubmitToWorkflowMenuItem', 'CancelMenuItem'].filter(w => !new RegExp(`WARNING[^\\n]*${w}`).test(t));
                return missing.length ? `saved without a warning about ${missing.join(', ')}: ${t.slice(0, 400)}` : undefined;
            },
        },
        {
            name: 'workflow type: a Document that does not extend WorkflowDocument is refused',
            standard: '231/238 Document classes of standard workflow types and approvals resolve to WorkflowDocument (rest unresolved)',
            calls: [create('AxWorkflowTemplate', 'TypeBadDoc', { properties: { Label: 'Conformance type', Category: p('Category'), Document: p('NotADocument') }, supportedElements: [p('Approval')] })],
            check: results => refused(results[0], 'WorkflowDocument'),
        },
        {
            name: 'workflow type: an event handler must implement its interface',
            standard: 'StartedEventHandler implements WorkflowStartedEventHandler in 88/89 resolved standard types',
            calls: [create('AxWorkflowTemplate', 'TypeBadHandler', {
                properties: { Label: 'Conformance type', Category: p('Category'), Document: p('Document'), StartedEventHandler: p('ElementHandler') },
                supportedElements: [p('Approval')],
            })],
            check: results => refused(results[0], 'WorkflowStartedEventHandler'),
        },
        {
            name: 'workflow type: a line-item workflow relation must name the line table',
            standard: '9/9 standard LineItemWorkflowRelation values name an existing table (PurchLine, VendInvoiceInfoLine, ...)',
            calls: [update('AxWorkflowTemplate', 'Type', { lineItemWorkflows: [{ name: 'Lines', lineItemWorkflowRelation: 'NoSuchRelation', workflowTemplates: [p('Type')] }] })],
            check: results => refused(results[0], 'NoSuchRelation'),
        },

        // ── AxWorkflowAutomatedTask ──
        {
            name: 'automated task: Document and ExecutionEventHandler are required',
            standard: 'Document and ExecutionEventHandler set in 29/29 standard automated tasks',
            calls: [create('AxWorkflowAutomatedTask', 'AutoTaskBare', { properties: { Label: 'Conformance automated task' } })],
            check: results => refused(results[0], 'ExecutionEventHandler'),
        },
        {
            name: 'automated task: ExecutionEventHandler must implement WorkflowElementExecutionEventHandler',
            standard: 'ExecutionEventHandler implements WorkflowElementExecutionEventHandler in 29/29 standard automated tasks',
            calls: [create('AxWorkflowAutomatedTask', 'AutoTaskBadHandler', { properties: { Label: 'Conformance automated task', Document: p('Document'), ExecutionEventHandler: p('TypeHandler') } })],
            check: results => refused(results[0], 'WorkflowElementExecutionEventHandler'),
        },
        {
            name: 'automated task: a complete one is saved',
            standard: 'Document and ExecutionEventHandler set in 29/29 standard automated tasks',
            calls: [create('AxWorkflowAutomatedTask', 'AutoTask', { properties: { Label: 'Conformance automated task', Document: p('Document'), ExecutionEventHandler: p('AutoHandler') } })],
            check: async (results, { exists }) => await exists('AxWorkflowAutomatedTask', p('AutoTask')) ? undefined : `not saved: ${results[0].text.slice(0, 400)}`,
        },

        // ── Workflow providers ──
        {
            name: 'provider: ProviderClass is required',
            standard: '22/22 standard workflow providers set ProviderClass',
            calls: [create('AxWorkflowDueDateCalculationProvider', 'DueDate', { properties: { Label: 'Conformance due date' } })],
            check: results => refused(results[0], 'ProviderClass'),
        },
        {
            name: 'provider: ProviderClass must implement the provider interface',
            standard: '15/15 standard participant providers implement WorkflowParticipantProvider',
            calls: [create('AxWorkflowParticipantAssignmentProvider', 'Participant', { properties: { Label: 'Conformance participant', ProviderClass: p('TypeHandler') } })],
            check: results => refused(results[0], 'WorkflowParticipantProvider'),
        },
        {
            name: 'provider: listing workflow types turns AvailableForAllWorkflowTemplates off',
            standard: '13/15 standard participant providers list WorkflowTemplates and set AvailableForAllWorkflowTemplates=No',
            calls: [create('AxWorkflowParticipantAssignmentProvider', 'ParticipantTyped', {
                properties: { Label: 'Conformance participant', ProviderClass: 'WorkflowRoleParticipantProvider' }, workflowTypes: [p('Type')],
            })],
            async check(results, { element }) {
                const saved = await element('AxWorkflowParticipantAssignmentProvider', p('ParticipantTyped'));
                if (!saved) return `not saved: ${results[0].text.slice(0, 400)}`;
                return tag(saved, 'AvailableForAllWorkflowTemplates') === 'No' ? undefined : 'AvailableForAllWorkflowTemplates is not No';
            },
        },

        // ── AxService / AxServiceGroup ──
        {
            name: 'service: operations must be public instance methods',
            standard: '532/533 resolved standard service operations are public instance methods, 0 static',
            calls: [
                create('AxService', 'ServiceStatic', { properties: { Class: p('SvcClass') }, operations: ['staticOp'] }),
                create('AxService', 'ServicePrivate', { properties: { Class: p('SvcClass') }, operations: ['privateOp'] }),
            ],
            check: results => refused(results[0], 'static') || refused(results[1], 'public'),
        },
        {
            name: 'service: updating an operation keeps enableIdempotence when it is not passed',
            standard: 'an update changes only what it is given',
            calls: [
                create('AxService', 'Service', { properties: { Class: p('SvcClass') }, operations: [{ name: 'getName', method: 'getName', enableIdempotence: 'Yes' }] }),
                update('AxService', 'Service', { operations: [{ name: 'getName', method: 'getName' }] }),
            ],
            async check(results, { element }) {
                const saved = await element('AxService', p('Service'));
                if (!saved) return `not saved: ${results[0].text.slice(0, 300)}`;
                return tag(saved, 'EnableIdempotence') === 'Yes' ? undefined : `EnableIdempotence lost: ${saved.list('Service Operations').map(flat).join(' ')}`;
            },
        },
        {
            name: 'service group: AutoDeploy defaults to Yes',
            standard: '41/58 standard service groups write AutoDeploy=Yes; F&O Studio\'s service wizard sets Yes',
            calls: [create('AxServiceGroup', 'ServiceGroup', { services: [p('Service')] })],
            async check(results, { element }) {
                const saved = await element('AxServiceGroup', p('ServiceGroup'));
                if (!saved) return `not saved: ${results[0].text.slice(0, 300)}`;
                return tag(saved, 'AutoDeploy') === 'Yes' ? undefined : 'AutoDeploy is not Yes';
            },
        },

        // ── AxReport ──
        {
            name: 'report: a data provider dataset binds the contract parameters (or refuses until built) and keeps dynamic filters',
            standard: '385/393 Foundation RDP datasets carry contract parameters; 944/1023 RDP datasets keep DynamicFilters (default true)',
            calls: [
                create('AxReport', 'Report', {}),
                { name: 'xpp_set_report_design', arguments: { reportName: p('Report'), dataSource: `${p('RptDP')}.${p('RptTmp')}` } },
            ],
            async check(results, { element }) {
                const r = results[1];
                const saved = await element('AxReport', p('Report'));
                const ds = dataSetNodes(saved);
                if (r.isError) {
                    if (!/build/i.test(r.text)) return `refused without build guidance: ${r.text.slice(0, 400)}`;
                    return saved?.list('Data Sets').length ? 'refused, but an empty dataset was left in the report' : undefined;
                }
                if (!ds.some(n => n.name === 'GroupName')) return `contract parameter GroupName not bound: ${r.text.slice(0, 300)}`;
                if (dynamicFiltersOff(ds)) return 'dataset DynamicFilters is false';
                return undefined;
            },
        },
        {
            name: 'report: a query-based data provider dataset keeps dynamic filters and gets its _DynamicParameter',
            standard: '944/1023 standard RDP datasets keep DynamicFilters (default true), 561 with a <DataSet>_DynamicParameter; the standard AssetFullyDepreciated report has AssetFullyDepreciated_DynamicParameter',
            calls: [
                create('AxReport', 'ReportStd', {}),
                { name: 'xpp_set_report_design', arguments: { reportName: p('ReportStd'), dataSource: 'AssetFullyDepreciatedDP.AssetFullyDepreciatedTmp' } },
            ],
            async check(results, { element }) {
                if (results[1].isError) return `set_report_design failed: ${results[1].text.slice(0, 300)}`;
                const ds = dataSetNodes(await element('AxReport', p('ReportStd')));
                if (dynamicFiltersOff(ds)) return 'dataset DynamicFilters is false';
                return ds.some(n => n.name.endsWith('_DynamicParameter')) ? undefined : 'no _DynamicParameter dataset parameter';
            },
        },

        // ── AxReference ──
        {
            name: 'reference: the assembly identity comes from the assembly',
            standard: '421/427 standard references carry the real Version, 361/427 the PublicKeyToken (Newtonsoft.Json 13.0.0.0 / 30ad4fe6b2a6aeed)',
            calls: [create('AxReference', 'Ref', { properties: { AssemblyName: 'Newtonsoft.Json' } })],
            async check(results, { element }) {
                const saved = await element('AxReference', p('Ref'));
                if (!saved) return `not saved: ${results[0].text.slice(0, 300)}`;
                const display = tag(saved, 'AssemblyDisplayName') || '';
                if (/Version=1\.0\.0\.0/.test(display) || /PublicKeyToken=null/.test(display)) return `fabricated identity: ${display}`;
                if (tag(saved, 'PublicKeyToken') !== '30ad4fe6b2a6aeed' || !tag(saved, 'Version')) return `Version/PublicKeyToken missing: ${flat(saved)}`;
                return undefined;
            },
        },
        {
            name: 'reference: an assembly that cannot be found is refused',
            standard: 'every standard reference resolves to an assembly the compiler can load',
            calls: [create('AxReference', 'RefBogus', { properties: { AssemblyName: 'No.Such.Assembly' } })],
            check: results => refused(results[0], 'No.Such.Assembly'),
        },

        // ── AxEventSubscription ──
        {
            name: 'event subscription: a publisher/handler binding is never silently dropped',
            standard: '0 standard AxEventSubscription objects; standard code subscribes with [SubscribesTo]/[DataEventHandler] attributes',
            calls: [create('AxEventSubscription', 'EvtSub', { publisher: 'XvsDemoGroup', eventName: 'onInserted', handlerClass: p('TypeHandler'), handlerMethod: 'started' })],
            async check(results, { element }) {
                const saved = await element('AxEventSubscription', p('EvtSub'));
                if (!saved) return refused(results[0], 'SubscribesTo|DataEventHandler');
                return /XvsDemoGroup/.test(saved.text) ? undefined : 'saved without the binding';
            },
        },
    ],
};
