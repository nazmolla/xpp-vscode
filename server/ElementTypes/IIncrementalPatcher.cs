using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace XppVsCode.Server.ElementTypes
{
    /// <summary>
    /// Immutable result of binding and validating an incremental patch against the current element state
    /// before mutating any in-memory or on-disk metadata.
    /// </summary>
    public sealed class PatchPlan<TPatch>
    {
        private static readonly IReadOnlyList<ValidationIssue> EmptyErrors = new ValidationIssue[0];
        private static readonly IReadOnlyList<string> EmptyWarnings = new string[0];

        public PatchPlan(TPatch patch, IReadOnlyList<ValidationIssue> errors = null, IReadOnlyList<string> warnings = null)
        {
            Patch = patch;
            Errors = errors ?? EmptyErrors;
            Warnings = warnings ?? EmptyWarnings;
        }

        public TPatch Patch { get; }
        public IReadOnlyList<ValidationIssue> Errors { get; }
        public IReadOnlyList<string> Warnings { get; }
        public bool IsValid => Errors.Count == 0;
    }

    /// <summary>
    /// Non-patch-parameterized incremental patcher contract (OCP/ISP) so <see cref="ElementHandler{TAx}"/>
    /// and <see cref="IMetadataSchemaProvider"/> can inspect supported delta keys and apply incremental edits
    /// without coupling to a type-specific <c>TPatch</c>.
    /// </summary>
    public interface IIncrementalPatcher<in TAx> where TAx : class
    {
        IReadOnlyCollection<string> SupportedCreateKeys { get; }
        IReadOnlyCollection<string> SupportedUpdateKeys { get; }
        IReadOnlyCollection<string> SupportedKeys { get; }

        IReadOnlyList<ValidationIssue> ValidateAndApply(
            IReadOnlyDictionary<string, object> rawRequest,
            TAx target,
            bool isCreate,
            out IReadOnlyList<string> reportLines);
    }

    /// <summary>
    /// Strongly-typed two-phase incremental patcher (<c>BindAndValidate</c> then <c>Apply</c>).
    /// Adding incremental operations for a type registers its <see cref="IIncrementalPatcher{TAx}.SupportedKeys"/>
    /// into <see cref="WriteContractSchema"/> without bloating a shared request DTO.
    /// </summary>
    public interface IIncrementalPatcher<in TAx, TPatch> : IIncrementalPatcher<TAx> where TAx : class
    {
        PatchPlan<TPatch> BindAndValidate(IReadOnlyDictionary<string, object> rawRequest, TAx current, bool isCreate);

        IReadOnlyList<string> Apply(TAx target, TPatch patch);
    }

    /// <summary>
    /// Convenience base class bridging <see cref="IIncrementalPatcher{TAx, TPatch}"/> to <see cref="IIncrementalPatcher{TAx}"/>.
    /// </summary>
    public abstract class IncrementalPatcherBase<TAx, TPatch> : IIncrementalPatcher<TAx, TPatch> where TAx : class
    {
        private readonly IReadOnlyCollection<string> _createKeys;
        private readonly IReadOnlyCollection<string> _updateKeys;
        private readonly IReadOnlyCollection<string> _allKeys;

        protected IncrementalPatcherBase(IEnumerable<string> createKeys, IEnumerable<string> updateKeys)
        {
            var createList = new List<string>();
            var updateList = new List<string>();
            var union = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (createKeys != null)
            {
                foreach (string k in createKeys)
                {
                    if (string.IsNullOrWhiteSpace(k)) continue;
                    createList.Add(k);
                    union.Add(k);
                }
            }
            if (updateKeys != null)
            {
                foreach (string k in updateKeys)
                {
                    if (string.IsNullOrWhiteSpace(k)) continue;
                    updateList.Add(k);
                    union.Add(k);
                }
            }

            _createKeys = new ReadOnlyCollection<string>(createList);
            _updateKeys = new ReadOnlyCollection<string>(updateList);
            _allKeys = new ReadOnlyCollection<string>(new List<string>(union));
        }

        public IReadOnlyCollection<string> SupportedCreateKeys => _createKeys;
        public IReadOnlyCollection<string> SupportedUpdateKeys => _updateKeys;
        public IReadOnlyCollection<string> SupportedKeys => _allKeys;

        public abstract PatchPlan<TPatch> BindAndValidate(IReadOnlyDictionary<string, object> rawRequest, TAx current, bool isCreate);

        public abstract IReadOnlyList<string> Apply(TAx target, TPatch patch);

        public IReadOnlyList<ValidationIssue> ValidateAndApply(
            IReadOnlyDictionary<string, object> rawRequest,
            TAx target,
            bool isCreate,
            out IReadOnlyList<string> reportLines)
        {
            var plan = BindAndValidate(rawRequest, target, isCreate);
            if (!plan.IsValid)
            {
                reportLines = new string[0];
                return plan.Errors;
            }

            var applied = Apply(target, plan.Patch) ?? new string[0];
            if (plan.Warnings.Count == 0)
            {
                reportLines = applied;
            }
            else
            {
                var combined = new List<string>(plan.Warnings.Count + applied.Count);
                foreach (string w in plan.Warnings) combined.Add("WARNING: " + w);
                combined.AddRange(applied);
                reportLines = combined;
            }
            return new ValidationIssue[0];
        }
    }
}
