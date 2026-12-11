using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Templates;
using XppVsCode.Server.MetaModel;

namespace XppVsCode.Server.ElementTypes.Handlers.DataModel
{
    public sealed class QueryPatch
    {
        public string Declaration { get; set; }
        public List<QueryDataSourcePatchNode> DataSources { get; } = new List<QueryDataSourcePatchNode>();
        public List<string> RemoveDataSources { get; } = new List<string>();
        public List<ViewRangePatchEntry> Ranges { get; } = new List<ViewRangePatchEntry>();
        public List<string> RemoveRanges { get; } = new List<string>();
    }

    /// <summary>
    /// Incremental patcher for <see cref="AxQuery"/> (<see cref="AxQuerySimple"/> recursive <c>dataSources</c>,
    /// <c>dynamicFields</c>, explicit <c>fields</c>, <c>ranges</c>, <c>relations</c>, plus <see cref="AxQueryComposite"/> <c>ranges</c>).
    /// </summary>
    public sealed class QueryIncrementalPatcher : IncrementalPatcherBase<AxQuery, QueryPatch>
    {
        private static readonly string[] CreateKeys = { "dataSources", "ranges" };
        private static readonly string[] UpdateKeys = { "dataSources", "removeDataSources", "ranges", "removeRanges" };

        public QueryIncrementalPatcher()
            : base(CreateKeys, UpdateKeys)
        {
        }

        public override PatchPlan<QueryPatch> BindAndValidate(IReadOnlyDictionary<string, object> rawRequest, AxQuery current, bool isCreate)
        {
            var errors = new List<ValidationIssue>();
            var warnings = new List<string>();
            var patch = new QueryPatch();

            if (rawRequest == null || rawRequest.Count == 0)
                return new PatchPlan<QueryPatch>(patch, errors, warnings);

            patch.Declaration = PatchJsonReader.ReadString(rawRequest, "declaration", "Declaration");

            var rmDs = PatchJsonReader.ReadStringArray(rawRequest, "removeDataSources", "removeDataSources", errors);
            if (rmDs != null) patch.RemoveDataSources.AddRange(rmDs.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()));

            var rmRanges = PatchJsonReader.ReadStringArray(rawRequest, "removeRanges", "removeRanges", errors);
            if (rmRanges != null) patch.RemoveRanges.AddRange(rmRanges.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()));

            QueryMetadataBuilder.ParseDataSources(rawRequest, "dataSources", patch.DataSources, errors);
            ViewIncrementalPatcher.ParseViewRanges(rawRequest, "ranges", patch.Ranges, errors);

            if (current is AxQueryComposite && (patch.DataSources.Count > 0 || patch.RemoveDataSources.Count > 0))
            {
                errors.Add(new ValidationIssue(
                    "dataSources",
                    "AxQueryComposite inherits data sources from its base 'Query' and cannot add or remove dataSources directly; pass 'ranges' instead."));
            }
            else if (errors.Count == 0)
            {
                QueryMetadataBuilder.ValidateDataSourcePatchNodes(
                    current as AxQuerySimple,
                    patch.DataSources,
                    patch.RemoveDataSources,
                    errors);
            }

            return new PatchPlan<QueryPatch>(patch, errors, warnings);
        }

        public override IReadOnlyList<string> Apply(AxQuery target, QueryPatch patch)
        {
            var report = new List<string>();

            if (!string.IsNullOrWhiteSpace(patch.Declaration) && target?.Methods != null)
            {
                string syncedDecl = AxQueryHandler.NormalizeQueryDeclaration(patch.Declaration, formatCode: false);
                var cd = target.Methods.FirstOrDefault(m => string.Equals(m.Name, "classDeclaration", StringComparison.OrdinalIgnoreCase));
                if (cd != null) cd.Source = syncedDecl;
                else target.Methods.Insert(0, new AxMethod { Name = "classDeclaration", Source = syncedDecl });
            }

            if (target is AxQuerySimple simple)
            {
                QueryMetadataBuilder.ApplyDataSourcesToQuery(simple, patch.DataSources, patch.RemoveDataSources, report);

                foreach (string rmRange in patch.RemoveRanges)
                {
                    foreach (var ds in WalkAll(simple.DataSources))
                    {
                        var hit = ds.Ranges.FirstOrDefault(r => string.Equals(r.Name, rmRange, StringComparison.OrdinalIgnoreCase));
                        if (hit != null && ds.Ranges.Remove(hit.Name))
                            report.Add("Range removed: " + hit.Name);
                    }
                }

                foreach (var r in patch.Ranges)
                {
                    AxQuerySimpleDataSource ds = !string.IsNullOrWhiteSpace(r.DataSource)
                        ? QueryMetadataBuilder.FindDataSourceByName(simple.DataSources, r.DataSource)
                        : simple.DataSources.FirstOrDefault();
                    if (ds != null)
                    {
                        QueryMetadataBuilder.AddRangesToDataSource(ds, new[] { r });
                        report.Add("Range added on " + ds.Name + ": " + (r.Name ?? r.Field));
                    }
                }
            }
            else if (target is AxQueryComposite composite)
            {
                foreach (string rm in patch.RemoveRanges)
                {
                    var hit = composite.Ranges.FirstOrDefault(r => string.Equals(r.Name, rm, StringComparison.OrdinalIgnoreCase));
                    if (hit != null && composite.Ranges.Remove(hit.Name))
                        report.Add("Composite range removed: " + hit.Name);
                }

                foreach (var r in patch.Ranges)
                {
                    string rName = !string.IsNullOrWhiteSpace(r.Name) ? r.Name : r.Field;
                    var prev = composite.Ranges.FirstOrDefault(x => string.Equals(x.Name, rName, StringComparison.OrdinalIgnoreCase));
                    if (prev != null) composite.Ranges.Remove(prev.Name);
                    var cr = new AxQueryCompositeRange
                    {
                        Name = rName,
                        DataSource = r.DataSource,
                        Field = r.Field
                    };
                    if (r.Value != null) cr.Value = r.Value;
                    composite.Ranges.Add(cr);
                    report.Add("Composite range added: " + rName);
                }
            }

            return report;
        }

        private static IEnumerable<AxQuerySimpleDataSource> WalkAll(IEnumerable<AxQuerySimpleDataSource> list)
        {
            if (list == null) yield break;
            foreach (var ds in list)
            {
                if (ds == null) continue;
                yield return ds;
                foreach (var child in WalkAll(ds.DataSources))
                    yield return child;
            }
        }
    }

    /// <summary>
    /// First-class SOLID handler for <see cref="AxQuery"/> (<c>IMetadataProvider.Queries</c>) supporting both
    /// <see cref="AxQuerySimple"/> and <see cref="AxQueryComposite"/>.
    /// </summary>
    public sealed class AxQueryHandler : ElementHandler<AxQuery>
    {
        private readonly Func<IMetadataProvider> _providerAccessor;
        private readonly IReadOutputWriter _readOutput;
        private readonly IDataModelReadShapes _readShapes;
        private readonly IQueryJoinRules _joins;
        private readonly System.Threading.AsyncLocal<ElementWriteInput> _activeInput =
            new System.Threading.AsyncLocal<ElementWriteInput>();

        public AxQueryHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            IReadOutputWriter readOutput,
            IDataModelReadShapes readShapes,
            IQueryJoinRules joins,
            QueryIncrementalPatcher patcher = null,
            IElementTemplate<AxQuery> template = null)
            : base(
                "AxQuery",
                providerAccessor,
                template ?? VsTemplateDefaults.ForType<AxQuery>("AxQuery"),
                schemaValidator,
                graphMapper,
                validatorRunner,
                patcher: patcher ?? new QueryIncrementalPatcher())
        {
            _providerAccessor = providerAccessor ?? throw new ArgumentNullException(nameof(providerAccessor));
            _readOutput = readOutput ?? throw new ArgumentNullException(nameof(readOutput));
            _readShapes = readShapes ?? throw new ArgumentNullException(nameof(readShapes));
            _joins = joins ?? throw new ArgumentNullException(nameof(joins));
        }

        public override MetaModelResult Create(ElementWriteInput input)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));

            bool wantsComposite = IsCompositeRequested(input);
            var prepared = EnsureQueryConcreteType(input, wantsComposite ? "AxQueryComposite" : "AxQuerySimple", wantsComposite);
            _activeInput.Value = prepared;
            try { return base.Create(prepared); }
            finally { _activeInput.Value = null; }
        }

        public override MetaModelResult Update(ElementWriteInput input)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));
            var provider = _providerAccessor();
            var existing = provider?.Queries?.Read(input.ObjectName);
            if (existing != null)
            {
                var tmNode = PatchJsonReader.ParseTypedMetadataFromInput(input);
                string tmType = PatchJsonReader.ReadString(tmNode, "$type", "__type");
                if (!string.IsNullOrWhiteSpace(tmType) && !string.Equals(tmType.Trim(), existing.GetType().Name, StringComparison.OrdinalIgnoreCase))
                {
                    return new MetaModelResult
                    {
                        Success = false,
                        Message = "Query '" + input.ObjectName + "' is an " + existing.GetType().Name
                            + " and cannot be converted to '" + tmType + "'. Nothing was saved."
                    };
                }

                if (tmNode != null && string.IsNullOrWhiteSpace(tmType))
                {
                    var tmCopy = new Dictionary<string, object>(StringComparer.Ordinal);
                    foreach (var kv in tmNode) tmCopy[kv.Key] = kv.Value;
                    tmCopy["$type"] = existing.GetType().Name;
                    var serializer = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 128 };
                    string enrichedTmJson = serializer.Serialize(tmCopy);
                    IReadOnlyDictionary<string, object> parsedReq = input.ParsedRequest;
                    string rawJson = input.RawJson;
                    if (input.ParsedRequest != null && input.ParsedRequest.Count > 0)
                    {
                        var reqCopy = new Dictionary<string, object>(StringComparer.Ordinal);
                        foreach (var kv in input.ParsedRequest) reqCopy[kv.Key] = kv.Value;
                        reqCopy["typedMetadata"] = enrichedTmJson;
                        parsedReq = reqCopy;
                        rawJson = null;
                    }
                    input = new ElementWriteInput(
                        input.ObjectType,
                        input.ObjectName,
                        rawJson,
                        parsedReq,
                        input.SaveInfo,
                        input.TargetModel,
                        enrichedTmJson,
                        input.Properties,
                        input.Declaration,
                        input.Methods,
                        input.RemoveMethodNames,
                        input.FormatCode);
                }
            }
            _activeInput.Value = input;
            try { return base.Update(input); }
            finally { _activeInput.Value = null; }
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(AxQuery candidate, IMetadataProvider provider, bool isCreate)
        {
            var issues = new List<ValidationIssue>();

            var activeInput = _activeInput.Value;
            if (!string.IsNullOrWhiteSpace(activeInput?.Declaration) && candidate.Methods != null)
            {
                string syncedDecl = NormalizeQueryDeclaration(activeInput.Declaration, activeInput.FormatCode);
                var existingCd = candidate.Methods.FirstOrDefault(m => string.Equals(m.Name, "classDeclaration", StringComparison.OrdinalIgnoreCase));
                if (existingCd != null)
                    existingCd.Source = syncedDecl;
                else
                    candidate.Methods.Insert(0, new AxMethod { Name = "classDeclaration", Source = syncedDecl });
            }
            else if (candidate.Methods != null && candidate.Methods.All(m => !string.Equals(m.Name, "classDeclaration", StringComparison.OrdinalIgnoreCase)))
            {
                candidate.Methods.Add(new AxMethod
                {
                    Name = "classDeclaration",
                    Source = "[Query]\npublic class " + candidate.Name + " extends QueryRun\n{\n}\n"
                });
            }

            if (candidate is AxQueryComposite composite)
            {
                if (string.IsNullOrWhiteSpace(composite.Query))
                {
                    issues.Add(new ValidationIssue("Query", "AxQueryComposite '" + composite.Name + "' requires base 'Query'."));
                    return issues;
                }
                if (string.Equals(composite.Query, composite.Name, StringComparison.OrdinalIgnoreCase))
                {
                    issues.Add(new ValidationIssue("Query", "AxQueryComposite '" + composite.Name + "' cannot reference itself as base Query."));
                    return issues;
                }
                if (!provider.Queries.Exists(composite.Query))
                {
                    issues.Add(new ValidationIssue("Query", "Base query '" + composite.Query + "' not found."));
                    return issues;
                }

                var baseDsTables = DataModelReferenceLookup.CollectQueryElementDataSourcesMap(provider, composite.Query);
                if (composite.Ranges != null)
                {
                    foreach (var r in composite.Ranges)
                    {
                        if (r == null) continue;
                        string rPath = "Ranges[" + r.Name + "]";
                        if (string.IsNullOrWhiteSpace(r.DataSource) || !baseDsTables.TryGetValue(r.DataSource, out string dsTable))
                        {
                            issues.Add(new ValidationIssue(rPath + ".DataSource", "DataSource '" + r.DataSource + "' not found on base query '" + composite.Query + "'."));
                            continue;
                        }
                        string targetTable = !string.IsNullOrWhiteSpace(r.DerivedTable) ? r.DerivedTable : dsTable;
                        if (!string.IsNullOrWhiteSpace(r.Field)
                            && !DataModelReferenceLookup.TableOrViewHasField(provider, targetTable, r.Field, out _))
                        {
                            issues.Add(new ValidationIssue(rPath + ".Field", "Field '" + r.Field + "' not found on '" + targetTable + "' or its extensions."));
                        }
                    }
                }
            }
            else if (candidate is AxQuerySimple simple)
            {
                if (!string.IsNullOrWhiteSpace(simple.Form) && !provider.Forms.Exists(simple.Form))
                    issues.Add(new ValidationIssue("Form", "Form '" + simple.Form + "' not found."));

                QueryMetadataBuilder.ValidateQuerySimpleDataSources(simple, provider, "Query", issues);
            }

            return issues;
        }

        protected override void OnAfterCommit(AxQuery committed, IMetadataProvider provider, ElementWriteInput input, bool isCreate, List<string> reportLines)
        {
            if (!(committed is AxQuerySimple simple)) return;
            foreach (string w in _joins.UnrelatedJoinWarnings(simple, provider, QueryMetadataBuilder.RequestedDataSourceNames(input.ParsedRequest)))
                reportLines.Add("WARNING: " + w);
        }

        protected override void EnrichReadResult(AxQuery element, IMetadataProvider provider, ReadObjectResult result)
        {
            if (string.IsNullOrEmpty(result.Declaration) && element?.Methods != null)
            {
                result.Declaration = element.Methods
                    .FirstOrDefault(m => m != null && string.Equals(m.Name, "classDeclaration", StringComparison.OrdinalIgnoreCase))
                    ?.Source;
            }

            if (element is AxQuerySimple simple)
            {
                _readOutput.AddReadArray(result, "dataSources", _readShapes.QueryDataSourcesForRead(simple));
            }
            else if (element is AxQueryComposite composite && !string.IsNullOrWhiteSpace(composite.Query))
            {
                if (provider.Queries.Read(composite.Query) is AxQuerySimple baseSimple)
                {
                    result.DataSources = DataModelReferenceLookup.ExtractQueryDataSources(baseSimple);
                    result.Message = "Composite query over '" + composite.Query + "': dataSources reflect the base query; composite ranges are in typedMetadata.";
                }
            }
        }

        internal static string NormalizeQueryDeclaration(string rawDecl, bool formatCode)
        {
            string decl = PrepareMethodOrDeclSource(rawDecl, formatCode) ?? string.Empty;
            if (!System.Text.RegularExpressions.Regex.IsMatch(decl, @"\[\s*Query\s*\]"))
                decl = "[Query]\n" + decl.TrimStart();
            return decl;
        }

        private static bool IsCompositeRequested(ElementWriteInput input)
        {
            if (string.Equals(input.ObjectType, "AxQueryComposite", StringComparison.OrdinalIgnoreCase))
                return true;

            if (input.Properties != null)
            {
                foreach (var kv in input.Properties)
                {
                    if (string.Equals(kv.Key, "QueryType", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(kv.Value, "Composite", StringComparison.OrdinalIgnoreCase))
                        return true;
                    if (string.Equals(kv.Key, "Query", StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(kv.Value))
                        return true;
                }
            }

            var tmNode = PatchJsonReader.ParseTypedMetadataFromInput(input);
            string tmType = PatchJsonReader.ReadString(tmNode, "$type", "__type");
            if (string.Equals(tmType, "AxQueryComposite", StringComparison.OrdinalIgnoreCase))
                return true;
            if (!string.IsNullOrWhiteSpace(PatchJsonReader.ReadString(tmNode, "Query", "query")))
                return true;

            return false;
        }

        private static ElementWriteInput EnsureQueryConcreteType(ElementWriteInput input, string concreteTypeName, bool setCompositeProp)
        {
            var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (input.Properties != null)
            {
                foreach (var kv in input.Properties)
                    props[kv.Key] = kv.Value;
            }
            if (setCompositeProp && !props.ContainsKey("QueryType"))
                props["QueryType"] = "Composite";

            IReadOnlyDictionary<string, object> parsedReq = input.ParsedRequest;
            string typedMetaJson = input.TypedMetadataJson;
            string rawJson = input.RawJson;

            var tmNode = PatchJsonReader.ParseTypedMetadataFromInput(input);
            bool injectedDiscriminator = false;
            if (tmNode != null && string.IsNullOrWhiteSpace(PatchJsonReader.ReadString(tmNode, "$type", "__type")))
            {
                var tmCopy = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (var kv in tmNode) tmCopy[kv.Key] = kv.Value;
                tmCopy["$type"] = concreteTypeName;
                var serializer = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 128 };
                typedMetaJson = serializer.Serialize(tmCopy);
                injectedDiscriminator = true;
            }

            if (input.ParsedRequest != null && input.ParsedRequest.Count > 0 && (setCompositeProp || injectedDiscriminator))
            {
                var reqCopy = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (var kv in input.ParsedRequest) reqCopy[kv.Key] = kv.Value;
                if (setCompositeProp)
                    reqCopy["properties"] = props;
                if (injectedDiscriminator)
                    reqCopy["typedMetadata"] = typedMetaJson;
                parsedReq = reqCopy;
                rawJson = null;
            }

            return new ElementWriteInput(
                input.ObjectType,
                input.ObjectName,
                rawJson: rawJson,
                parsedRequest: parsedReq,
                saveInfo: input.SaveInfo,
                targetModel: input.TargetModel,
                typedMetadataJson: typedMetaJson,
                properties: props,
                declaration: input.Declaration,
                methods: input.Methods,
                removeMethodNames: input.RemoveMethodNames,
                formatCode: input.FormatCode);
        }
    }
}
