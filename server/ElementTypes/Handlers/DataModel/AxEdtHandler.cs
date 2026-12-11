using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Templates;
using XppVsCode.Server.MetaModel;

namespace XppVsCode.Server.ElementTypes.Handlers.DataModel
{
    /// <summary>
    /// First-class SOLID handler for <see cref="AxEdt"/> (<c>IMetadataProvider.Edts</c>) covering all 10 concrete subtypes:
    /// <see cref="AxEdtString"/>, <see cref="AxEdtInt"/>, <see cref="AxEdtInt64"/>, <see cref="AxEdtReal"/>,
    /// <see cref="AxEdtEnum"/>, <see cref="AxEdtDate"/>, <see cref="AxEdtUtcDateTime"/>, <see cref="AxEdtTime"/>,
    /// <see cref="AxEdtGuid"/>, and <see cref="AxEdtContainer"/>.
    /// </summary>
    public sealed class AxEdtHandler : ElementHandler<AxEdt>
    {
        private static readonly string[] AllowedEdtKinds =
        {
            "String", "Int", "Int64", "Real", "Enum", "Date", "UtcDateTime", "Time", "Guid", "Container"
        };

        private readonly Func<IMetadataProvider> _providerAccessor;
        private readonly IMetadataGraphMapper _graphMapper;
        private readonly IReadOutputWriter _readOutput;
        // Report line for the current save (table reference added, or a warning), appended to the result message.
        private readonly System.Threading.AsyncLocal<string> _notes = new System.Threading.AsyncLocal<string>();

        public AxEdtHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            IReadOutputWriter readOutput = null,
            IElementTemplate<AxEdt> template = null)
            : base(
                "AxEdt",
                providerAccessor,
                template ?? VsTemplateDefaults.ForType<AxEdt>("AxEdt"),
                schemaValidator,
                graphMapper,
                validatorRunner)
        {
            _providerAccessor = providerAccessor ?? throw new ArgumentNullException(nameof(providerAccessor));
            _graphMapper = graphMapper ?? throw new ArgumentNullException(nameof(graphMapper));
            _readOutput = readOutput;
        }

        public override ReadObjectResult Read(string objectName)
        {
            var res = base.Read(objectName);
            if (res.Success) return res;

            var provider = _providerAccessor();
            AxEdt kernelEdt = DataModelReferenceLookup.ReadEdt(provider, objectName);
            if (kernelEdt == null) return res;

            return new ReadObjectResult
            {
                Success = true,
                ObjectType = "AxEdt",
                ObjectName = kernelEdt.Name,
                ModelName = "ApplicationPlatform",
                TypedMetadataJson = _graphMapper.SerializeGraph(kernelEdt),
                Properties = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["EdtType"] = DataModelReferenceLookup.GetEdtBaseKind(kernelEdt)
                }
            };
        }

        public override MetaModelResult Create(ElementWriteInput input)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));
            var provider = _providerAccessor();
            if (provider == null)
                return new MetaModelResult { Success = false, Message = "Metadata provider is not available." };

            string resolvedKind = ResolveRequestedEdtKind(input, provider, out string kindError);
            if (kindError != null)
                return new MetaModelResult { Success = false, Message = kindError + " Nothing was saved." };

            // Ensure EdtType is propagated in Properties so VsTemplateDefaults.CreateEdt instantiates the exact concrete subtype
            // (including Extends="TimeOfDay" on AxEdtTime when Extends is unset).
            var enrichedInput = EnsureEdtTypeInInput(input, resolvedKind);
            _notes.Value = null;
            var res = base.Create(enrichedInput);
            if (res.Success && string.Equals(res.Message, "Created AxEdt '" + input.ObjectName + "'.", StringComparison.Ordinal))
                res.Message = "Created AxEdt '" + input.ObjectName + "' (" + resolvedKind + ").";
            return AppendNotes(res);
        }

        private MetaModelResult AppendNotes(MetaModelResult res)
        {
            string notes = _notes.Value;
            _notes.Value = null;
            if (res.Success && !string.IsNullOrEmpty(notes))
                res.Message += "\n" + notes;
            return res;
        }

        public override MetaModelResult Update(ElementWriteInput input)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));
            var provider = _providerAccessor();
            AxEdt existing = provider?.Edts?.Read(input.ObjectName);
            if (existing != null)
            {
                string currentKind = DataModelReferenceLookup.GetEdtBaseKind(existing);

                string explicitEdtType = ReadIgnoreCase(input.Properties, "EdtType");
                if (!string.IsNullOrWhiteSpace(explicitEdtType))
                {
                    string requestedKind = DataModelReferenceLookup.NormalizeFieldBaseKind(explicitEdtType);
                    if (requestedKind == null || !string.Equals(requestedKind, currentKind, StringComparison.OrdinalIgnoreCase))
                    {
                        return new MetaModelResult
                        {
                            Success = false,
                            Message = "AxEdt '" + input.ObjectName + "' is an AxEdt" + currentKind
                                + " and its base type cannot be changed to '" + explicitEdtType + "'. Nothing was saved."
                        };
                    }
                }

                var tmNode = PatchJsonReader.ParseTypedMetadataFromInput(input);
                string tmType = PatchJsonReader.ReadString(tmNode, "$type", "__type", "EdtType");
                if (!string.IsNullOrWhiteSpace(tmType))
                {
                    string tmKind = DataModelReferenceLookup.NormalizeFieldBaseKind(tmType);
                    if (tmKind == null || !string.Equals(tmKind, currentKind, StringComparison.OrdinalIgnoreCase))
                    {
                        return new MetaModelResult
                        {
                            Success = false,
                            Message = "AxEdt '" + input.ObjectName + "' is an AxEdt" + currentKind
                                + " and cannot be updated with typedMetadata '$type': '" + tmType + "'. Nothing was saved."
                        };
                    }
                }

                input = EnsureEdtTypeInInput(input, currentKind);
            }

            _notes.Value = null;
            return AppendNotes(base.Update(input));
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(AxEdt candidate, IMetadataProvider provider, bool isCreate)
        {
            var issues = new List<ValidationIssue>();
            string selfKind = DataModelReferenceLookup.GetEdtBaseKind(candidate);

            // 1. Extends chain & base-kind consistency
            if (!string.IsNullOrWhiteSpace(candidate.Extends))
            {
                var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { candidate.Name };
                string curExt = candidate.Extends.Trim();
                bool firstHop = true;
                while (!string.IsNullOrWhiteSpace(curExt))
                {
                    if (!visited.Add(curExt))
                    {
                        issues.Add(new ValidationIssue("Extends", "Cyclic Extends inheritance detected involving '" + curExt + "'."));
                        break;
                    }
                    AxEdt parent = DataModelReferenceLookup.ReadEdt(provider, curExt);
                    if (parent == null)
                    {
                        if (firstHop)
                            issues.Add(new ValidationIssue("Extends", "Parent EDT '" + candidate.Extends + "' not found."));
                        break;
                    }
                    if (firstHop)
                    {
                        string parentKind = DataModelReferenceLookup.GetEdtBaseKind(parent);
                        // In D365FO kernel metadata, TimeOfDay is an AxEdtInt while VS's EdtTime template sets AxEdtTime.Extends = "TimeOfDay".
                        bool isTimeOfDayKernelException = candidate is AxEdtTime
                            && string.Equals(parent.Name, "TimeOfDay", StringComparison.OrdinalIgnoreCase);
                        if (!isTimeOfDayKernelException && !string.Equals(selfKind, parentKind, StringComparison.OrdinalIgnoreCase))
                        {
                            issues.Add(new ValidationIssue(
                                "Extends",
                                "EDT '" + candidate.Name + "' (AxEdt" + selfKind + ") cannot extend '" + parent.Name + "' (AxEdt" + parentKind + "): base types must match."));
                        }
                    }
                    firstHop = false;
                    curExt = parent.Extends;
                }
            }

            // 2. EnumType on AxEdtEnum (4,764 of 4,767 standard enum EDTs set it; the rest inherit it through Extends)
            if (candidate is AxEdtEnum edtEnum)
            {
                if (!string.IsNullOrWhiteSpace(edtEnum.EnumType))
                {
                    if (!DataModelReferenceLookup.EnumExists(provider, edtEnum.EnumType))
                        issues.Add(new ValidationIssue("EnumType", "Enum '" + edtEnum.EnumType + "' not found."));
                }
                else if (string.IsNullOrWhiteSpace(candidate.Extends))
                {
                    issues.Add(new ValidationIssue(
                        "EnumType",
                        "An enum EDT needs EnumType (the enum it holds), or Extends with another enum EDT. Pass properties.EnumType."));
                }
            }

            // 3. ReferenceTable
            if (!string.IsNullOrWhiteSpace(candidate.ReferenceTable) && !DataModelReferenceLookup.TableLikeExists(provider, candidate.ReferenceTable))
            {
                issues.Add(new ValidationIssue("ReferenceTable", "ReferenceTable '" + candidate.ReferenceTable + "' not found."));
            }
            else if (candidate is AxEdtString && !string.IsNullOrWhiteSpace(candidate.ReferenceTable)
                && (candidate.TableReferences == null || candidate.TableReferences.Count == 0))
            {
                AddTableReferenceFromKey(candidate, provider);
            }

            // 4. TableReferences
            if (candidate.TableReferences != null)
            {
                for (int i = 0; i < candidate.TableReferences.Count; i++)
                {
                    var tr = candidate.TableReferences[i];
                    if (tr == null) continue;
                    string trPath = "TableReferences[" + i + "]";
                    if (string.IsNullOrWhiteSpace(tr.Table) || !DataModelReferenceLookup.TableLikeExists(provider, tr.Table))
                    {
                        issues.Add(new ValidationIssue(trPath + ".Table", "Referenced table '" + tr.Table + "' not found."));
                        continue;
                    }
                    if (!string.IsNullOrWhiteSpace(tr.RelatedField)
                        && !DataModelReferenceLookup.TableOrViewHasField(provider, tr.Table, tr.RelatedField, out _))
                    {
                        issues.Add(new ValidationIssue(trPath + ".RelatedField", "Field '" + tr.RelatedField + "' not found on '" + tr.Table + "' or its extensions."));
                    }
                }
            }

            // 5. Relations (legacy/EDT relations)
            if (candidate.Relations != null)
            {
                for (int i = 0; i < candidate.Relations.Count; i++)
                {
                    var rel = candidate.Relations[i];
                    if (rel == null) continue;
                    string rPath = "Relations[" + i + "]";
                    if (string.IsNullOrWhiteSpace(rel.Table) || !DataModelReferenceLookup.TableLikeExists(provider, rel.Table))
                    {
                        issues.Add(new ValidationIssue(rPath + ".Table", "Related table '" + rel.Table + "' not found."));
                        continue;
                    }
                    if (!string.IsNullOrWhiteSpace(rel.RelatedField)
                        && !DataModelReferenceLookup.TableOrViewHasField(provider, rel.Table, rel.RelatedField, out _))
                    {
                        issues.Add(new ValidationIssue(rPath + ".RelatedField", "Field '" + rel.RelatedField + "' not found on '" + rel.Table + "' or its extensions."));
                    }
                }
            }

            // 6. ConfigurationKey
            if (!DataModelReferenceLookup.ConfigurationKeyExists(provider, candidate.ConfigurationKey))
            {
                issues.Add(new ValidationIssue("ConfigurationKey", "ConfigurationKey '" + candidate.ConfigurationKey + "' not found."));
            }

            return issues;
        }

        /// <summary>
        /// A string EDT with ReferenceTable gets its table reference (629 of 845 standard ones have it) from the table's single-field
        /// key (PrimaryIndex, else ReplacementKey); otherwise the save reports a warning.
        /// </summary>
        private void AddTableReferenceFromKey(AxEdt candidate, IMetadataProvider provider)
        {
            AxTable table = provider?.Tables?.Read(candidate.ReferenceTable);
            AxTableIndex key = null;
            foreach (string indexName in new[] { table?.PrimaryIndex, table?.ReplacementKey })
            {
                if (string.IsNullOrWhiteSpace(indexName)) continue;
                key = (table.Indexes ?? Enumerable.Empty<AxTableIndex>()).FirstOrDefault(ix => string.Equals(ix?.Name, indexName, StringComparison.OrdinalIgnoreCase));
                if (key != null) break;
            }
            string keyField = key?.Fields != null && key.Fields.Count == 1 ? (key.Fields[0].DataField ?? key.Fields[0].Name) : null;
            AxTableField field = keyField == null ? null : (table.Fields ?? Enumerable.Empty<AxTableField>())
                .FirstOrDefault(f => string.Equals(f?.Name, keyField, StringComparison.OrdinalIgnoreCase));
            if (field is AxTableFieldString && candidate.TableReferences != null)
            {
                candidate.TableReferences.Add(new AxEdtTableReference { Table = table.Name, RelatedField = field.Name });
                _notes.Value = "Table reference added: " + table.Name + "." + field.Name + " (the key of '" + table.Name + "').";
            }
            else
            {
                _notes.Value = "WARNING: ReferenceTable '" + candidate.ReferenceTable + "' has no table reference: lookups and relations of fields using '"
                    + candidate.Name + "' need one. '" + candidate.ReferenceTable + "' has no single string key field to use; add it with typedMetadata "
                    + "TableReferences [{\"Table\":\"" + candidate.ReferenceTable + "\",\"RelatedField\":\"<key field>\"}].";
            }
        }

        protected override void EnrichReadResult(AxEdt element, IMetadataProvider provider, ReadObjectResult result)
        {
            if (result.Properties == null)
                result.Properties = new Dictionary<string, string>(StringComparer.Ordinal);
            result.Properties["EdtType"] = DataModelReferenceLookup.GetEdtBaseKind(element);
            if (_readOutput == null) return;

            // Lookups and validation come from the EDT's table references (current form, written by the tools) or from
            // legacy EDT relations (older EDTs such as CustAccount; read only), on this EDT or a parent in Extends.
            var references = new List<object>();
            var legacy = new List<object>();
            string name = element.Name, source = null;
            AxEdt edt = element;
            for (int depth = 0; depth < 12 && edt != null; depth++)
            {
                foreach (var r in edt.TableReferences?.Cast<AxEdtTableReference>() ?? Enumerable.Empty<AxEdtTableReference>())
                    references.Add(Reference(r.Table, r.RelatedField, source));
                foreach (var r in edt.Relations?.Cast<AxEdtRelation>() ?? Enumerable.Empty<AxEdtRelation>())
                    legacy.Add(Reference(r.Table, r.RelatedField, source));
                if (string.IsNullOrEmpty(edt.Extends) || string.Equals(edt.Extends, name, StringComparison.OrdinalIgnoreCase)) break;
                source = edt.Extends;
                edt = DataModelReferenceLookup.ReadEdt(provider, edt.Extends);
            }
            _readOutput.AddReadArray(result, "tableReferences", references);
            _readOutput.AddReadArray(result, "legacyEdtRelations", legacy);
        }

        private static Dictionary<string, object> Reference(string table, string relatedField, string inheritedFrom)
        {
            var item = new Dictionary<string, object> { ["Table"] = table, ["RelatedField"] = relatedField };
            if (inheritedFrom != null) item["inheritedFrom"] = inheritedFrom;
            return item;
        }

        private static string ResolveRequestedEdtKind(ElementWriteInput input, IMetadataProvider provider, out string error)
        {
            error = null;

            // 1. Explicit properties["EdtType"]
            string explicitPropKind = ReadIgnoreCase(input.Properties, "EdtType");
            if (!string.IsNullOrWhiteSpace(explicitPropKind))
            {
                string norm = DataModelReferenceLookup.NormalizeFieldBaseKind(explicitPropKind);
                if (norm == null)
                {
                    error = "properties.EdtType: Unknown EdtType '" + explicitPropKind + "'. Allowed values: " + string.Join(", ", AllowedEdtKinds) + ".";
                    return null;
                }
                return norm;
            }

            // 2. $type or EdtType inside typedMetadata
            var tmNode = PatchJsonReader.ParseTypedMetadataFromInput(input);
            string tmType = PatchJsonReader.ReadString(tmNode, "$type", "__type", "EdtType");
            if (!string.IsNullOrWhiteSpace(tmType))
            {
                string norm = DataModelReferenceLookup.NormalizeFieldBaseKind(tmType);
                if (norm == null)
                {
                    error = "typedMetadata.$type: Unknown EDT subtype '" + tmType + "'. Allowed values: "
                        + string.Join(", ", AllowedEdtKinds.Select(k => "AxEdt" + k)) + ".";
                    return null;
                }
                return norm;
            }

            // 3. Extends parent EDT's runtime type (either in properties or typedMetadata)
            string extendsName = ReadIgnoreCase(input.Properties, "Extends") ?? PatchJsonReader.ReadString(tmNode, "Extends", "extends");
            if (!string.IsNullOrWhiteSpace(extendsName))
            {
                string parentKind = DataModelReferenceLookup.ResolveEdtBaseKind(provider, extendsName, out _);
                if (parentKind == null)
                {
                    error = "Extends: Parent EDT '" + extendsName + "' not found.";
                    return null;
                }
                return parentKind;
            }

            // 4. EnumType -> AxEdtEnum
            string enumType = ReadIgnoreCase(input.Properties, "EnumType") ?? PatchJsonReader.ReadString(tmNode, "EnumType", "enumType");
            if (!string.IsNullOrWhiteSpace(enumType))
                return "Enum";

            // 5. Default -> AxEdtString
            return "String";
        }

        private static ElementWriteInput EnsureEdtTypeInInput(ElementWriteInput input, string resolvedKind)
        {
            var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (input.Properties != null)
            {
                foreach (var kv in input.Properties)
                    props[kv.Key] = kv.Value;
            }
            if (!props.ContainsKey("EdtType"))
                props["EdtType"] = resolvedKind;

            IReadOnlyDictionary<string, object> parsedReq = input.ParsedRequest;
            string typedMetaJson = input.TypedMetadataJson;
            string rawJson = input.RawJson;

            var tmNode = PatchJsonReader.ParseTypedMetadataFromInput(input);
            bool injectedDiscriminator = false;
            if (tmNode != null && PatchJsonReader.ReadString(tmNode, "$type", "__type", "EdtType") == null)
            {
                var tmCopy = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (var kv in tmNode) tmCopy[kv.Key] = kv.Value;
                tmCopy["$type"] = "AxEdt" + resolvedKind;
                var serializer = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 128 };
                typedMetaJson = serializer.Serialize(tmCopy);
                injectedDiscriminator = true;
            }

            if (input.ParsedRequest != null && input.ParsedRequest.Count > 0)
            {
                var reqCopy = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (var kv in input.ParsedRequest) reqCopy[kv.Key] = kv.Value;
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

        private static string ReadIgnoreCase(IReadOnlyDictionary<string, string> dict, string key)
        {
            if (dict == null) return null;
            if (dict.TryGetValue(key, out string direct)) return direct;
            foreach (var kv in dict)
            {
                if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
                    return kv.Value;
            }
            return null;
        }
    }
}
