using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reflection;
using System.Web.Script.Serialization;
using Microsoft.Dynamics.AX.Metadata.Core.Collections;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using Microsoft.Dynamics.AX.Metadata.Storage;
using Microsoft.Dynamics.AX.Metadata.XppCompiler;
using XppVsCode.Server.MetaModel;

namespace XppVsCode.Server.ElementTypes
{
    /// <summary>
    /// Composable, constructor-DI <see cref="IElementHandler"/> implementation for any <typeparamref name="TAx"/>.
    /// Executes the 100% atomic pre-save pipeline (§4.4 #6):
    /// 1. Strict <see cref="ISchemaValidator"/> check (top-level keys, <c>properties</c>, <c>typedMetadata</c>).
    /// 2. In-memory instantiation (<see cref="IElementTemplate{TAx}"/> on create, <see cref="ObjectCloner.MakeCopy{T}(T)"/> on update).
    /// 3. <see cref="IMetadataGraphMapper"/> + scalar properties + code + optional <see cref="IIncrementalPatcher{TAx}"/>.
    /// 4. Optional <see cref="IExtensionRuleSet{TExt}"/> + <see cref="IPlatformValidatorRunner"/> via <see cref="InMemoryOverlayMetadataProvider"/>.
    /// 5. Single disk write to <see cref="ISingleKeyedMetadataProvider{T}"/> ONLY if zero validation errors occurred.
    /// </summary>
    public class ElementHandler<TAx> : IElementHandler where TAx : class, INamedObject
    {
        private static readonly string[] DefaultCreateKeys =
            { "objectType", "objectName", "modelName", "typedMetadata", "properties", "declaration", "methods", "formatCode", "ownershipChoice", "ownershipReason", "confirmSameModelExtension" };

        private static readonly string[] DefaultUpdateKeys =
            { "objectType", "objectName", "modelName", "typedMetadata", "properties", "declaration", "methods", "removeMethodNames", "formatCode", "ownershipChoice", "ownershipReason", "confirmSameModelExtension" };

        private static readonly IReadOnlyDictionary<string, Type> EmptyAliases =
            new ReadOnlyDictionary<string, Type>(new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase));

        private readonly Func<IMetadataProvider> _providerAccessor;
        private readonly IElementTemplate<TAx> _template;
        private readonly ISchemaValidator _schemaValidator;
        private readonly IMetadataGraphMapper _graphMapper;
        private readonly IPlatformValidatorRunner _validatorRunner;
        private readonly IIncrementalPatcher<TAx> _patcher;
        private readonly IExtensionRuleSet<TAx> _extensionRules;
        private readonly PropertyInfo _providerProperty;

        public ElementHandler(
            string objectType,
            Func<IMetadataProvider> providerAccessor,
            IElementTemplate<TAx> template,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            IIncrementalPatcher<TAx> patcher = null,
            IExtensionRuleSet<TAx> extensionRules = null,
            IReadOnlyDictionary<string, Type> propertyAliasTargets = null)
        {
            if (string.IsNullOrWhiteSpace(objectType))
                throw new ArgumentNullException(nameof(objectType));

            ObjectType = objectType;
            _providerAccessor = providerAccessor ?? throw new ArgumentNullException(nameof(providerAccessor));
            _template = template ?? throw new ArgumentNullException(nameof(template));
            _schemaValidator = schemaValidator ?? throw new ArgumentNullException(nameof(schemaValidator));
            _graphMapper = graphMapper ?? throw new ArgumentNullException(nameof(graphMapper));
            _validatorRunner = validatorRunner ?? throw new ArgumentNullException(nameof(validatorRunner));
            _patcher = patcher;
            _extensionRules = extensionRules;
            BaseObjectType = extensionRules?.BaseObjectType;
            PropertyAliasTargets = propertyAliasTargets ?? EmptyAliases;
            AllowedPropertyModifications = extensionRules?.AllowedPropertyModifications ?? Array.Empty<string>();

            SupportedCreateKeys = BuildKeySet(DefaultCreateKeys, patcher?.SupportedCreateKeys);
            SupportedUpdateKeys = BuildKeySet(DefaultUpdateKeys, patcher?.SupportedUpdateKeys);
            _providerProperty = ResolveProviderProperty(objectType);
        }

        public string ObjectType { get; }
        public Type ClrType => typeof(TAx);
        public string BaseObjectType { get; }
        public IReadOnlyCollection<string> SupportedCreateKeys { get; }
        public IReadOnlyCollection<string> SupportedUpdateKeys { get; }
        public IReadOnlyDictionary<string, Type> PropertyAliasTargets { get; }
        public IReadOnlyCollection<string> AllowedPropertyModifications { get; }

        public virtual MetaModelResult Create(ElementWriteInput input)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));
            string nameErr = ValidateSafeElementName(ObjectType, input.ObjectName, BaseObjectType != null, isCreate: true);
            if (nameErr != null)
                return Fail(nameErr + " Nothing was saved.");

            var provider = _providerAccessor();
            if (provider == null)
                return Fail("Metadata provider is not available.");
            if (input.SaveInfo == null)
                return Fail("ModelSaveInfo is required to create " + ObjectType + " '" + input.ObjectName + "'.");

            var subProvider = GetTypedSubProvider(provider);
            if (subProvider == null)
                return Fail("No metadata sub-provider found for " + ObjectType + ".");
            if (subProvider.Exists(input.ObjectName))
                return Fail(ObjectType + " '" + input.ObjectName + "' already exists. Nothing was saved.");

            var schemaResult = ValidateInputSchema(input, isCreate: true);
            if (!schemaResult.IsValid)
                return Fail(schemaResult.FormatSummary() + " Nothing was saved.");

            TAx candidate;
            try
            {
                candidate = _template.CreateNew(input.ObjectName, input.Properties);
            }
            catch (Exception ex)
            {
                return Fail(ex.Message + " Nothing was saved.");
            }

            var reportLines = new List<string>();
            string applyError = ApplyInputToCandidate(candidate, input, isCreate: true, reportLines);
            if (applyError != null)
                return FailWithIgnoredKeys(applyError + " Nothing was saved.", input, isCreate: true);

            if (_extensionRules != null)
            {
                var extIssues = _extensionRules.ValidateExtension(candidate, provider);
                if (extIssues != null && extIssues.Count > 0)
                    return FailWithIgnoredKeys(string.Join("; ", extIssues.Select(i => i.Format())) + " Nothing was saved.", input, isCreate: true);
            }

            var refIssues = ValidateReferences(candidate, provider, isCreate: true);
            if (refIssues != null && refIssues.Count > 0)
                return FailWithIgnoredKeys(string.Join("; ", refIssues.Select(i => i.Format())) + " Nothing was saved.", input, isCreate: true);

            var extraOverlays = GetAdditionalValidationOverlays(candidate, provider, input, isCreate: true);
            var validation = _validatorRunner.ValidateCandidate(
                provider, ObjectType, input.ObjectName, candidate, existingOrNull: null, targetModel: input.TargetModel, additionalOverlays: extraOverlays);
            if (!validation.IsValid)
                return FailWithIgnoredKeys("Platform validation failed: " + string.Join("; ", validation.NewErrors.Select(FormatBlocking)) + " Nothing was saved.", input, isCreate: true);

            if (_schemaValidator.IgnoredKeysAreErrors && IgnoredKeysReport(input, isCreate: true) is string unknownKeys)
                return Fail(unknownKeys + " Nothing was saved.");

            subProvider.Create(candidate, input.SaveInfo);
            OnAfterCommit(candidate, provider, input, isCreate: true, reportLines);
            if (!_schemaValidator.IgnoredKeysAreErrors && IgnoredKeysReport(input, isCreate: true) is string ignoredKeys)
                reportLines.Add(ignoredKeys);

            string message = "Created " + ObjectType + " '" + input.ObjectName + "'.";
            if (reportLines.Count > 0)
                message += "\n" + string.Join("\n", reportLines);
            foreach (var warning in validation.NewWarnings)
                message += "\nWARNING: " + FormatDiagnostic(warning);

            return new MetaModelResult { Success = true, Message = message };
        }

        public virtual MetaModelResult Update(ElementWriteInput input)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));
            string nameErr = ValidateSafeElementName(ObjectType, input.ObjectName, BaseObjectType != null, isCreate: false);
            if (nameErr != null)
                return Fail(nameErr + " Nothing was saved.");

            var provider = _providerAccessor();
            if (provider == null)
                return Fail("Metadata provider is not available.");
            if (input.SaveInfo == null)
                return Fail("ModelSaveInfo is required to update " + ObjectType + " '" + input.ObjectName + "'.");

            var subProvider = GetTypedSubProvider(provider);
            if (subProvider == null)
                return Fail("No metadata sub-provider found for " + ObjectType + ".");

            TAx existing = subProvider.Read(input.ObjectName);
            if (existing == null)
                return Fail(ObjectType + " '" + input.ObjectName + "' not found.");

            var schemaResult = ValidateInputSchema(input, isCreate: false);
            if (!schemaResult.IsValid)
                return Fail(schemaResult.FormatSummary() + " Nothing was saved.");

            // Always clone before mutating so cached instances inside the disk provider are never corrupted.
            TAx candidate = ObjectCloner.MakeCopy(existing);

            var reportLines = new List<string>();
            string applyError = ApplyInputToCandidate(candidate, input, isCreate: false, reportLines);
            if (applyError != null)
                return FailWithIgnoredKeys(applyError + " Nothing was saved.", input, isCreate: false);

            if (_extensionRules != null)
            {
                var extIssues = _extensionRules.ValidateExtension(candidate, provider);
                if (extIssues != null && extIssues.Count > 0)
                    return FailWithIgnoredKeys(string.Join("; ", extIssues.Select(i => i.Format())) + " Nothing was saved.", input, isCreate: false);
            }

            var refIssues = ValidateReferences(candidate, provider, isCreate: false);
            if (refIssues != null && refIssues.Count > 0)
                return FailWithIgnoredKeys(string.Join("; ", refIssues.Select(i => i.Format())) + " Nothing was saved.", input, isCreate: false);

            var extraOverlays = GetAdditionalValidationOverlays(candidate, provider, input, isCreate: false);
            var validation = _validatorRunner.ValidateCandidate(
                provider, ObjectType, input.ObjectName, candidate, existingOrNull: existing, targetModel: input.TargetModel, additionalOverlays: extraOverlays);
            if (!validation.IsValid)
                return FailWithIgnoredKeys("Platform validation failed: " + string.Join("; ", validation.NewErrors.Select(FormatBlocking)) + " Nothing was saved.", input, isCreate: false);

            if (_schemaValidator.IgnoredKeysAreErrors && IgnoredKeysReport(input, isCreate: false) is string unknownKeys)
                return Fail(unknownKeys + " Nothing was saved.");

            subProvider.Update(candidate, input.SaveInfo);
            OnAfterCommit(candidate, provider, input, isCreate: false, reportLines);
            if (!_schemaValidator.IgnoredKeysAreErrors && IgnoredKeysReport(input, isCreate: false) is string ignoredKeys)
                reportLines.Add(ignoredKeys);

            string message = "Updated " + ObjectType + " '" + input.ObjectName + "'.";
            if (reportLines.Count > 0)
                message += "\n" + string.Join("\n", reportLines);
            foreach (var warning in validation.NewWarnings)
                message += "\nWARNING: " + FormatDiagnostic(warning);

            return new MetaModelResult { Success = true, Message = message };
        }

        public virtual ReadObjectResult Read(string objectName)
        {
            var provider = _providerAccessor();
            if (provider == null)
                return new ReadObjectResult { Success = false, ObjectType = ObjectType, ObjectName = objectName, Message = "Metadata provider is not available." };

            var subProvider = GetTypedSubProvider(provider);
            TAx element = subProvider?.Read(objectName);
            if (element == null)
                return new ReadObjectResult { Success = false, ObjectType = ObjectType, ObjectName = objectName, Message = ObjectType + " '" + objectName + "' not found." };

            var graph = _graphMapper.ExtractGraph(element);
            var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 128 };
            string modelName = subProvider.GetModelInfo(objectName)?.FirstOrDefault()?.Name;

            var result = new ReadObjectResult
            {
                Success = true,
                ObjectType = ObjectType,
                ObjectName = objectName,
                ModelName = modelName,
                TypedMetadataJson = serializer.Serialize(graph),
                Properties = ExtractNonDefaultScalarProperties(element)
            };

            PopulateCodeIntoReadResult(element, result);
            EnrichReadResult(element, provider, result);
            return result;
        }

        /// <summary>Override to validate cross-element references (tables, fields, EDTs, enums, menu items, queries, classes, labels) before platform validation and disk save.</summary>
        protected virtual IReadOnlyList<ValidationIssue> ValidateReferences(TAx candidate, IMetadataProvider provider, bool isCreate) =>
            Array.Empty<ValidationIssue>();

        public IReadOnlyList<string> NamesInModel(string modelName)
        {
            var subProvider = GetTypedSubProvider(_providerAccessor());
            if (subProvider == null || string.IsNullOrWhiteSpace(modelName)) return Array.Empty<string>();
            return subProvider.ListObjectsForModel(modelName)?.ToList() ?? (IReadOnlyList<string>)Array.Empty<string>();
        }

        public object ReadStoredCopy(string objectName)
        {
            TAx stored = GetTypedSubProvider(_providerAccessor())?.Read(objectName);
            return stored == null ? null : ObjectCloner.MakeCopy(stored);
        }

        public virtual StoredElementCheck CheckStored(object element, bool includePlatform)
        {
            if (!(element is TAx stored))
                throw new ArgumentException(ObjectType + " expected.", nameof(element));
            var provider = _providerAccessor();
            if (provider == null) return StoredElementCheck.None;

            TAx copy = ObjectCloner.MakeCopy(stored);
            var issues = new List<ValidationIssue>();
            try
            {
                if (_extensionRules != null)
                    issues.AddRange(_extensionRules.ValidateExtension(copy, provider) ?? Array.Empty<ValidationIssue>());
                issues.AddRange(ValidateReferences(copy, provider, isCreate: false) ?? Array.Empty<ValidationIssue>());
            }
            catch (Exception ex)
            {
                issues.Add(new ValidationIssue("$", "The save rules could not check this element: " + MetaModelBridge.Cause(ex)));
            }

            var platform = new List<string>();
            if (includePlatform)
            {
                try
                {
                    var validation = _validatorRunner.ValidateStored(provider, ObjectType, copy.Name, copy);
                    platform.AddRange(validation.NewErrors.Select(FormatBlocking));
                }
                catch (Exception ex)
                {
                    Log.Write("Platform validation of " + ObjectType + " '" + copy.Name + "' skipped: " + ex.Message);
                }
            }
            return new StoredElementCheck(issues, platform, copy);
        }

        public void SaveStored(object element, ModelSaveInfo saveInfo)
        {
            if (!(element is TAx changed))
                throw new ArgumentException(ObjectType + " expected.", nameof(element));
            if (saveInfo == null) throw new ArgumentNullException(nameof(saveInfo));
            var subProvider = GetTypedSubProvider(_providerAccessor())
                ?? throw new InvalidOperationException("No metadata sub-provider found for " + ObjectType + ".");
            subProvider.Update(changed, saveInfo);
        }

        /// <summary>Override to supply additional overlaid elements or staged content streams to <see cref="IPlatformValidatorRunner"/>.</summary>
        protected virtual IEnumerable<OverlayEntry> GetAdditionalValidationOverlays(
            TAx candidate,
            IMetadataProvider provider,
            ElementWriteInput input,
            bool isCreate) => null;

        /// <summary>Override to persist companion content streams right after metadata commit.</summary>
        protected virtual void OnAfterCommit(
            TAx committed,
            IMetadataProvider provider,
            ElementWriteInput input,
            bool isCreate,
            List<string> reportLines)
        {
        }

        /// <summary>Override to bound large subtrees (e.g. AxForm Design) or populate convenience DTO lists on ReadObjectResult.</summary>
        protected virtual void EnrichReadResult(TAx element, IMetadataProvider provider, ReadObjectResult result)
        {
        }

        private SchemaValidationResult ValidateInputSchema(ElementWriteInput input, bool isCreate)
        {
            if (!string.IsNullOrWhiteSpace(input.RawJson))
                return _schemaValidator.ValidateRequest(ObjectType, input.RawJson, isCreate);
            if (input.ParsedRequest != null && input.ParsedRequest.Count > 0)
                return _schemaValidator.ValidateRequestDictionary(ObjectType, input.ParsedRequest, isCreate);
            return SchemaValidationResult.Valid;
        }

        private string ApplyInputToCandidate(TAx candidate, ElementWriteInput input, bool isCreate, List<string> reportLines)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(input.TypedMetadataJson))
                {
                    var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 128 };
                    if (serializer.DeserializeObject(input.TypedMetadataJson) is Dictionary<string, object> graphNode)
                        _graphMapper.ApplyGraph(candidate, graphNode);
                }

                IReadOnlyDictionary<string, object> effectiveRequest = input.ParsedRequest;
                if (!string.IsNullOrEmpty(input.Declaration))
                {
                    if (effectiveRequest == null || effectiveRequest.Count == 0)
                    {
                        effectiveRequest = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["declaration"] = input.Declaration
                        };
                    }
                    else if (!effectiveRequest.Keys.Any(k => string.Equals(k, "declaration", StringComparison.OrdinalIgnoreCase)))
                    {
                        var reqWithDecl = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                        foreach (var kv in effectiveRequest)
                            reqWithDecl[kv.Key] = kv.Value;
                        reqWithDecl["declaration"] = input.Declaration;
                        effectiveRequest = reqWithDecl;
                    }
                }

                if (_patcher != null && effectiveRequest != null && effectiveRequest.Count > 0)
                {
                    var patchErrors = _patcher.ValidateAndApply(effectiveRequest, candidate, isCreate, out var patchReport);
                    if (patchErrors != null && patchErrors.Count > 0)
                        return string.Join("; ", patchErrors.Select(e => e.Format()));
                    if (patchReport != null)
                        reportLines.AddRange(patchReport);
                }

                if (input.Properties != null && input.Properties.Count > 0)
                {
                    _graphMapper.ApplyScalarProperties(candidate, input.Properties, PropertyAliasTargets, BaseObjectType != null);
                }

                ApplyCodeChanges(candidate, input);

                // Ensure primary key was not overwritten by typedMetadata.
                var nameProp = candidate.GetType().GetProperty("Name", BindingFlags.Public | BindingFlags.Instance);
                if (nameProp != null && nameProp.CanWrite)
                    nameProp.SetValue(candidate, input.ObjectName);

                return null;
            }
            catch (Exception ex)
            {
                var inner = ex;
                while (inner is TargetInvocationException && inner.InnerException != null)
                    inner = inner.InnerException;
                return inner.Message;
            }
        }

        private static readonly System.Text.RegularExpressions.Regex SrsDataSetTableStrRegex =
            new System.Text.RegularExpressions.Regex(
                @"^\s*SRSReportDataSet(?:Attribute)?\s*\(\s*tableStr\s*\(\s*(?<tbl>[A-Za-z_][A-Za-z0-9_]*)\s*\)\s*\)\s*$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

        private static readonly System.Text.RegularExpressions.Regex SrsDataSetStringRegex =
            new System.Text.RegularExpressions.Regex(
                @"^\s*SRSReportDataSet(?:Attribute)?\s*\(\s*['""](?<tbl>[A-Za-z_][A-Za-z0-9_]*)['""]\s*\)\s*$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

        private void ApplyCodeChanges(TAx candidate, ElementWriteInput input)
        {
            if (!string.IsNullOrEmpty(input.Declaration))
            {
                string preparedDecl = PrepareMethodOrDeclSource(input.Declaration, input.FormatCode);
                var declProp = candidate.GetType().GetProperty("Declaration", BindingFlags.Public | BindingFlags.Instance);
                if (declProp != null && declProp.CanWrite)
                    declProp.SetValue(candidate, preparedDecl);
            }

            if ((input.RemoveMethodNames == null || input.RemoveMethodNames.Count == 0)
                && (input.Methods == null || input.Methods.Count == 0))
            {
                return;
            }

            if (!(candidate.GetType().GetProperty("Methods", BindingFlags.Public | BindingFlags.Instance)?.GetValue(candidate) is IList<AxMethod> methods))
                return;

            if (input.RemoveMethodNames != null)
            {
                foreach (string rm in input.RemoveMethodNames)
                {
                    var existing = methods.FirstOrDefault(m => string.Equals(m.Name, rm, StringComparison.OrdinalIgnoreCase));
                    if (existing != null) methods.Remove(existing);
                }
            }

            if (input.Methods != null)
            {
                IMetadataProvider provider = _providerAccessor?.Invoke();
                foreach (string rawSource in input.Methods)
                {
                    if (string.IsNullOrWhiteSpace(rawSource)) continue;
                    string cleanSource = PrepareMethodOrDeclSource(rawSource, input.FormatCode);
                    if (input.FormatCode)
                        cleanSource = IndentMethodSource(cleanSource);
                    string name = ExtractMethodName(cleanSource);
                    var existing = methods.FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
                    if (existing != null)
                    {
                        existing.Source = cleanSource;
                        HydrateMethodHeaderFromSignature(existing, cleanSource, isExisting: true, provider);
                    }
                    else
                    {
                        var added = new AxMethod { Name = name, Source = cleanSource };
                        HydrateMethodHeaderFromSignature(added, cleanSource, isExisting: false, provider);
                        methods.Add(added);
                    }
                }
            }
        }

        private static void HydrateMethodHeaderFromSignature(
            AxMethod method,
            string source,
            bool isExisting,
            IMetadataProvider provider)
        {
            if (method == null || string.IsNullOrWhiteSpace(source))
                return;

            var sig = Analysis.XppSignature.Parse(source);
            if (sig == null)
                return;

            method.IsStatic = sig.IsStatic;
            method.IsFinal = sig.IsFinal;
            method.IsAbstract = sig.IsAbstract;
            method.IsDelegate = sig.IsDelegate;
            if (Enum.TryParse<CompilerVisibility>(sig.Access, ignoreCase: true, out var vis))
                method.Visibility = vis;

            if (!string.IsNullOrWhiteSpace(sig.ReturnType))
            {
                if (method.ReturnType == null)
                    method.ReturnType = new AxMethodReturnType();

                bool sameReturnTypeName = isExisting
                    && !string.IsNullOrWhiteSpace(method.ReturnType.TypeName)
                    && string.Equals(method.ReturnType.TypeName, sig.ReturnType, StringComparison.OrdinalIgnoreCase);

                if (sameReturnTypeName && (provider == null || method.ReturnType.Type != CompilerBaseType.Class))
                {
                    // Preserve existing resolved CompilerBaseType (e.g. Record, Enum, ExtendedDataType).
                    method.ReturnType.TypeName = sig.ReturnType;
                }
                else
                {
                    method.ReturnType.Type = ResolveCompilerBaseType(sig.ReturnType, provider);
                    method.ReturnType.TypeName = sig.ReturnType;
                }
            }

            var priorParams = isExisting && method.Parameters != null
                ? method.Parameters.ToList()
                : null;

            method.Parameters.Clear();
            for (int i = 0; i < sig.ParameterTypes.Count; i++)
            {
                string pType = sig.ParameterTypes[i];
                string pName = i < sig.ParameterNames.Count && !string.IsNullOrWhiteSpace(sig.ParameterNames[i])
                    ? sig.ParameterNames[i]
                    : "p" + i;

                CompilerBaseType resolvedParamKind;
                if (priorParams != null
                    && i < priorParams.Count
                    && priorParams[i] != null
                    && string.Equals(priorParams[i].TypeName, pType, StringComparison.OrdinalIgnoreCase)
                    && (provider == null || priorParams[i].Type != CompilerBaseType.Class))
                {
                    resolvedParamKind = priorParams[i].Type;
                }
                else
                {
                    resolvedParamKind = ResolveCompilerBaseType(pType, provider);
                }

                method.Parameters.Add(new AxMethodParameter
                {
                    Name = pName,
                    Type = resolvedParamKind,
                    TypeName = pType
                });
            }

            SyncReportDataSetAttribute(method, sig.Attributes);
        }

        private static void SyncReportDataSetAttribute(AxMethod method, List<string> rawAttributes)
        {
            if (method?.Attributes == null)
                return;

            for (int i = method.Attributes.Count - 1; i >= 0; i--)
            {
                string attrName = method.Attributes[i]?.Name ?? string.Empty;
                if (attrName.Replace("Attribute", string.Empty).Equals("SRSReportDataSet", StringComparison.OrdinalIgnoreCase))
                    method.Attributes.RemoveAt(i);
            }

            if (rawAttributes == null || rawAttributes.Count == 0)
                return;

            foreach (string rawAttr in rawAttributes)
            {
                if (string.IsNullOrWhiteSpace(rawAttr)) continue;

                var mIntrinsic = SrsDataSetTableStrRegex.Match(rawAttr);
                if (mIntrinsic.Success)
                {
                    var attr = new AxAttribute { Name = "SRSReportDataSetAttribute" };
                    var p = new AxAttributeParameter
                    {
                        Type = AttributeParameterBaseType.Intrinsic,
                        TypeValue = "tableStr"
                    };
                    p.AdditionalData.Add(new AxAttributeParameter { TypeValue = mIntrinsic.Groups["tbl"].Value });
                    attr.Parameters.Add(p);
                    method.Attributes.Add(attr);
                    continue;
                }

                var mStr = SrsDataSetStringRegex.Match(rawAttr);
                if (mStr.Success)
                {
                    var attr = new AxAttribute { Name = "SRSReportDataSetAttribute" };
                    attr.Parameters.Add(new AxAttributeParameter
                    {
                        Type = AttributeParameterBaseType.String,
                        TypeValue = mStr.Groups["tbl"].Value
                    });
                    method.Attributes.Add(attr);
                }
            }
        }

        private static CompilerBaseType ResolveCompilerBaseType(string xppType, IMetadataProvider provider)
        {
            if (string.IsNullOrWhiteSpace(xppType)) return CompilerBaseType.Void;
            string trimmed = xppType.Trim();
            switch (trimmed.ToLowerInvariant())
            {
                case "void": return CompilerBaseType.Void;
                case "str": return CompilerBaseType.String;
                case "int": return CompilerBaseType.Int32;
                case "int64": return CompilerBaseType.Int64;
                case "real": return CompilerBaseType.Real;
                case "date": return CompilerBaseType.Date;
                case "timeofday": return CompilerBaseType.ExtendedDataType;
                case "utcdatetime": return CompilerBaseType.DateTime;
                case "guid": return CompilerBaseType.Guid;
                case "container": return CompilerBaseType.Container;
                case "anytype": return CompilerBaseType.AnyType;
                case "boolean": return CompilerBaseType.Enum;
                case "common": return CompilerBaseType.Record;
            }

            if (provider != null)
            {
                if (Handlers.DataModel.DataModelReferenceLookup.TableLikeExists(provider, trimmed))
                    return CompilerBaseType.Record;
                if (Handlers.DataModel.DataModelReferenceLookup.EnumExists(provider, trimmed))
                    return CompilerBaseType.Enum;
                if (Handlers.DataModel.DataModelReferenceLookup.EdtExists(provider, trimmed))
                    return CompilerBaseType.ExtendedDataType;
            }

            return CompilerBaseType.Class;
        }

        internal static string ValidateSafeElementName(string objectType, string objectName, bool isExtension, bool isCreate)
        {
            if (string.IsNullOrWhiteSpace(objectName))
                return "Object name is required.";
            if (objectName.Length > 200)
                return "Object name exceeds maximum allowed length (200 characters).";

            foreach (char c in objectName)
            {
                if (char.IsControl(c) || c == '/' || c == '\\' || c == ':' || c == '*' || c == '?' || c == '"' || c == '<' || c == '>' || c == '|')
                    return "Invalid character in object name '" + objectName + "'.";
            }

            if (objectName.IndexOf("..", StringComparison.Ordinal) >= 0
                || objectName.StartsWith(".", StringComparison.Ordinal)
                || objectName.EndsWith(".", StringComparison.Ordinal))
            {
                return "Invalid object name '" + objectName + "'.";
            }

            if (!isCreate)
                return null;

            if (string.Equals(objectType, "AxReference", StringComparison.OrdinalIgnoreCase))
            {
                return System.Text.RegularExpressions.Regex.IsMatch(objectName, @"^[A-Za-z_][A-Za-z0-9_.\-]*$")
                    ? null
                    : "Invalid AxReference name '" + objectName + "'.";
            }

            if (string.Equals(objectType, "AxLabelFile", StringComparison.OrdinalIgnoreCase))
            {
                return System.Text.RegularExpressions.Regex.IsMatch(objectName, @"^[A-Za-z][A-Za-z0-9_\-]*$")
                    ? null
                    : "Invalid AxLabelFile name '" + objectName + "'.";
            }

            if (isExtension)
            {
                return System.Text.RegularExpressions.Regex.IsMatch(objectName, @"^[A-Za-z_][A-Za-z0-9_]*\.[A-Za-z_][A-Za-z0-9_]*$")
                    ? null
                    : objectType + " name '" + objectName + "' must be '<BaseElement>.<Suffix>' (letters, digits, and '_').";
            }

            return System.Text.RegularExpressions.Regex.IsMatch(objectName, @"^[A-Za-z_][A-Za-z0-9_]*$")
                ? null
                : "Invalid " + objectType + " identifier '" + objectName + "' (must start with a letter or '_' and contain only letters, digits, and '_').";
        }

        internal static string PrepareMethodOrDeclSource(string raw, bool formatCode)
        {
            if (raw == null) return null;
            if (!formatCode || string.IsNullOrWhiteSpace(raw))
                return raw;

            string normalized = raw.Replace("\r\n", "\n").Replace("\r", "\n");
            string[] lines = normalized.Split('\n');
            for (int i = 0; i < lines.Length; i++)
                lines[i] = lines[i].Replace("\t", "    ").TrimEnd();
            return string.Join("\n", lines).TrimEnd();
        }

        internal static string IndentMethodSource(string source)
        {
            if (string.IsNullOrWhiteSpace(source)) return source;
            var lines = source.Replace("\r\n", "\n").Split('\n').ToList();
            while (lines.Count > 0 && lines[0].Trim().Length == 0)
                lines.RemoveAt(0);
            int minIndent = lines
                .Where(l => l.Trim().Length > 0)
                .Select(l => l.Length - l.TrimStart(' ').Length)
                .DefaultIfEmpty(0)
                .Min();
            if (minIndent >= 4)
                return "\n" + string.Join("\n", lines);
            string pad = new string(' ', 4 - minIndent);
            return "\n" + string.Join("\n", lines.Select(l => l.Trim().Length == 0 ? string.Empty : pad + l));
        }

        internal static string ExtractMethodName(string source)
        {
            if (string.IsNullOrWhiteSpace(source)) return "unknownMethod";
            var sig = Analysis.XppSignature.Parse(source);
            if (sig != null && !string.IsNullOrWhiteSpace(sig.Name))
                return sig.Name;

            string text = source.Replace("\r\n", "\n");
            int i = 0;
            while (i < text.Length)
            {
                while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
                if (i >= text.Length) break;
                if (i + 1 < text.Length && text[i] == '/' && text[i + 1] == '/')
                {
                    int nl = text.IndexOf('\n', i + 2);
                    i = nl < 0 ? text.Length : nl + 1;
                }
                else if (i + 1 < text.Length && text[i] == '/' && text[i + 1] == '*')
                {
                    int end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    i = end < 0 ? text.Length : end + 2;
                }
                else if (text[i] == '[')
                {
                    int depth = 0;
                    for (; i < text.Length; i++)
                    {
                        char c = text[i];
                        if (c == '"' || c == '\'')
                        {
                            for (i++; i < text.Length && text[i] != c; i++)
                                if (text[i] == '\\') i++;
                        }
                        else if (c == '[') depth++;
                        else if (c == ']' && --depth == 0) { i++; break; }
                    }
                }
                else if (text[i] == '#')
                {
                    int nl = text.IndexOf('\n', i + 1);
                    i = nl < 0 ? text.Length : nl + 1;
                }
                else break;
            }

            int paren = text.IndexOf('(', Math.Min(i, text.Length));
            if (paren <= i) return "unknownMethod";
            int endIdx = paren - 1;
            while (endIdx >= i && char.IsWhiteSpace(text[endIdx])) endIdx--;
            int startIdx = endIdx;
            while (startIdx >= i && (char.IsLetterOrDigit(text[startIdx]) || text[startIdx] == '_')) startIdx--;
            string token = text.Substring(startIdx + 1, endIdx - startIdx);
            return string.IsNullOrEmpty(token) ? "unknownMethod" : token;
        }

        private static Dictionary<string, string> ExtractNonDefaultScalarProperties(TAx element)
        {
            var dict = new Dictionary<string, string>(StringComparer.Ordinal);
            object blank = null;
            try { blank = Activator.CreateInstance(element.GetType()); } catch { }

            foreach (var prop in element.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!prop.CanRead || prop.GetIndexParameters().Length > 0) continue;
                if (prop.Name == "Name" || prop.Name == "Declaration") continue;
                Type pt = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
                if (pt != typeof(string) && !pt.IsPrimitive && !pt.IsEnum) continue;

                object val;
                try { val = prop.GetValue(element); } catch { continue; }
                if (val == null) continue;
                if (pt == typeof(string) && string.IsNullOrEmpty((string)val)) continue;
                if (blank != null && Equals(val, prop.GetValue(blank))) continue;
                dict[prop.Name] = val.ToString();
            }
            return dict;
        }

        private static void PopulateCodeIntoReadResult(TAx element, ReadObjectResult result)
        {
            result.Declaration = element.GetType().GetProperty("Declaration")?.GetValue(element) as string;
            if (string.IsNullOrEmpty(result.Declaration))
            {
                object sourceCode = element.GetType().GetProperty("SourceCode")?.GetValue(element);
                result.Declaration = sourceCode?.GetType().GetProperty("Declaration")?.GetValue(sourceCode) as string;
            }
            if (element.GetType().GetProperty("Methods")?.GetValue(element) is IEnumerable methods)
            {
                foreach (var m in methods.OfType<AxMethod>())
                    result.Methods.Add(new XppVsCode.Server.MetaModel.MethodInfo { Name = m.Name, Source = m.Source });
            }
        }

        private ISingleKeyedMetadataProvider<TAx> GetTypedSubProvider(IMetadataProvider provider) =>
            _providerProperty?.GetValue(provider) as ISingleKeyedMetadataProvider<TAx>;

        private static PropertyInfo ResolveProviderProperty(string objectType)
        {
            foreach (var prop in typeof(IMetadataProvider).GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (prop.GetIndexParameters().Length > 0) continue;
                foreach (var iface in new[] { prop.PropertyType }.Concat(prop.PropertyType.GetInterfaces()))
                {
                    if (iface.IsGenericType && iface.GetGenericTypeDefinition() == typeof(ISingleKeyedMetadataProvider<>))
                    {
                        Type arg = iface.GetGenericArguments()[0];
                        if (arg == typeof(TAx) || string.Equals(arg.Name, objectType, StringComparison.OrdinalIgnoreCase))
                            return prop;
                    }
                }
            }
            return null;
        }

        private static IReadOnlyCollection<string> BuildKeySet(IEnumerable<string> baseKeys, IEnumerable<string> extraKeys)
        {
            var set = new HashSet<string>(baseKeys, StringComparer.OrdinalIgnoreCase);
            if (extraKeys != null)
            {
                foreach (string k in extraKeys)
                    if (!string.IsNullOrWhiteSpace(k)) set.Add(k);
            }
            return new ReadOnlyCollection<string>(set.OrderBy(k => k, StringComparer.Ordinal).ToList());
        }

        private string FormatDiagnostic(DiagnosticItem d) => _validatorRunner.DescribeDiagnostic(d, blocking: false);

        /// <summary>The report of request keys this handler ignored, or null when it read them all.</summary>
        private string IgnoredKeysReport(ElementWriteInput input, bool isCreate) =>
            _schemaValidator.IgnoredKeysReport(input.ParsedRequest, isCreate);

        /// <summary>A failure, with the ignored keys appended: a misspelled key often explains why the request failed.</summary>
        private MetaModelResult FailWithIgnoredKeys(string message, ElementWriteInput input, bool isCreate) =>
            Fail(IgnoredKeysReport(input, isCreate) is string keys ? message + "\n" + keys : message);

        private string FormatBlocking(DiagnosticItem d) => _validatorRunner.DescribeDiagnostic(d, blocking: true);

        private static MetaModelResult Fail(string message) =>
            new MetaModelResult { Success = false, Message = message };
    }
}
