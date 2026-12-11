using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Handlers.DataModel;
using XppVsCode.Server.ElementTypes.Templates;

namespace XppVsCode.Server.ElementTypes.Handlers.UserInterface
{
    public sealed class CueReferencePatchEntry
    {
        public string Name { get; set; }
        public string Cue { get; set; }
    }

    public sealed class CueGroupPatch
    {
        public List<CueReferencePatchEntry> Cues { get; } = new List<CueReferencePatchEntry>();
        public List<string> RemoveCues { get; } = new List<string>();
    }

    /// <summary>
    /// Incremental patcher for <see cref="AxPartCueGroup"/> supporting <c>cues</c> and <c>removeCues</c>.
    /// </summary>
    public sealed class CueGroupPatcher : IncrementalPatcherBase<AxPartCueGroup, CueGroupPatch>
    {
        private static readonly string[] CreateKeys = { "cues" };
        private static readonly string[] UpdateKeys = { "cues", "removeCues" };

        public CueGroupPatcher()
            : base(CreateKeys, UpdateKeys)
        {
        }

        public override PatchPlan<CueGroupPatch> BindAndValidate(
            IReadOnlyDictionary<string, object> rawRequest,
            AxPartCueGroup current,
            bool isCreate)
        {
            var errors = new List<ValidationIssue>();
            var warnings = new List<string>();
            var patch = new CueGroupPatch();

            if (rawRequest == null || rawRequest.Count == 0)
                return new PatchPlan<CueGroupPatch>(patch, errors, warnings);

            if (PatchJsonReader.TryGetRaw(rawRequest, "cues", out object rawCues) && rawCues != null)
            {
                if (rawCues is string || rawCues is System.Collections.IDictionary || !(rawCues is System.Collections.IEnumerable seq))
                {
                    errors.Add(new ValidationIssue("cues", "Expected JSON array of cue/tile names or { name, cue } objects.", "array"));
                }
                else
                {
                    int idx = 0;
                    foreach (object item in seq)
                    {
                        if (item is string s && !string.IsNullOrWhiteSpace(s))
                        {
                            patch.Cues.Add(new CueReferencePatchEntry { Name = s.Trim(), Cue = s.Trim() });
                        }
                        else if (PatchJsonReader.AsDictionary(item) is IReadOnlyDictionary<string, object> d)
                        {
                            string cueTarget = PatchJsonReader.ReadString(d, "cue", "Cue", "tile", "Tile", "name", "Name")?.Trim();
                            string refName = PatchJsonReader.ReadString(d, "name", "Name")?.Trim() ?? cueTarget;
                            if (string.IsNullOrWhiteSpace(cueTarget))
                                errors.Add(new ValidationIssue("cues[" + idx + "].cue", "Cue reference requires 'cue' (or 'name')."));
                            else
                                patch.Cues.Add(new CueReferencePatchEntry { Name = refName, Cue = cueTarget });
                        }
                        else
                        {
                            errors.Add(new ValidationIssue("cues[" + idx + "]", "Expected string or object cue reference."));
                        }
                        idx++;
                    }
                }
            }

            if (!isCreate)
            {
                var removals = PatchJsonReader.ReadStringArray(rawRequest, "removeCues", "removeCues", errors);
                if (removals != null)
                {
                    var own = new HashSet<string>(
                        (current?.Cues ?? Enumerable.Empty<AxPartCueReference>()).Where(c => c != null && !string.IsNullOrEmpty(c.Name)).Select(c => c.Name),
                        StringComparer.OrdinalIgnoreCase);

                    foreach (string rm in removals)
                    {
                        if (string.IsNullOrWhiteSpace(rm))
                            errors.Add(new ValidationIssue("removeCues", "Cue reference name cannot be empty."));
                        else if (!own.Contains(rm.Trim()))
                            errors.Add(new ValidationIssue("removeCues", "Cue '" + rm.Trim() + "' not found on '" + (current?.Name ?? "") + "'."));
                        else
                            patch.RemoveCues.Add(rm.Trim());
                    }
                }
            }

            return new PatchPlan<CueGroupPatch>(patch, errors, warnings);
        }

        public override IReadOnlyList<string> Apply(AxPartCueGroup target, CueGroupPatch patch)
        {
            var report = new List<string>();

            foreach (string rm in patch.RemoveCues)
            {
                var hit = target.Cues.FirstOrDefault(c => string.Equals(c.Name, rm, StringComparison.OrdinalIgnoreCase));
                if (hit != null && target.Cues.Remove(hit.Name))
                    report.Add("Cue removed: " + hit.Name);
            }

            foreach (var c in patch.Cues)
            {
                var prev = target.Cues.FirstOrDefault(x => string.Equals(x.Name, c.Name, StringComparison.OrdinalIgnoreCase));
                if (prev != null) target.Cues.Remove(prev.Name);
                target.Cues.Add(new AxPartCueReference
                {
                    Name = c.Name,
                    Cue = c.Cue
                });
                report.Add((prev != null ? "Cue replaced: " : "Cue added: ") + c.Name + " (" + c.Cue + ")");
            }

            return report;
        }
    }

    /// <summary>
    /// First-class SOLID handler for <see cref="AxPartCueGroup"/> (<c>IMetadataProvider.PartCueGroups</c>).
    /// Validates every <see cref="AxPartCueReference"/> points to an existing <see cref="AxPartCue"/> or <see cref="AxTile"/>.
    /// </summary>
    public sealed class AxPartCueGroupHandler : ElementHandler<AxPartCueGroup>
    {
        public AxPartCueGroupHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner,
            CueGroupPatcher patcher = null,
            IElementTemplate<AxPartCueGroup> template = null)
            : base(
                "AxPartCueGroup",
                providerAccessor,
                template ?? VsTemplateDefaults.ForType<AxPartCueGroup>("AxPartCueGroup"),
                schemaValidator,
                graphMapper,
                validatorRunner,
                patcher: patcher ?? new CueGroupPatcher())
        {
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            AxPartCueGroup candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();
            if (isCreate && string.IsNullOrWhiteSpace(candidate.Label))
                issues.Add(new ValidationIssue("Label", "AxPartCueGroup '" + candidate.Name + "' requires 'Label' (a label id such as @MyLabels:Summary): every standard cue group has one; it is the group's caption."));
            if (candidate.Cues == null)
                return issues;

            for (int i = 0; i < candidate.Cues.Count; i++)
            {
                var cueRef = candidate.Cues[i];
                if (cueRef == null) continue;
                string targetCue = !string.IsNullOrWhiteSpace(cueRef.Cue) ? cueRef.Cue.Trim() : cueRef.Name?.Trim();
                if (string.IsNullOrWhiteSpace(targetCue))
                {
                    issues.Add(new ValidationIssue("Cues[" + i + "].Cue", "AxPartCueReference requires 'Cue' naming an existing AxPartCue or AxTile."));
                    continue;
                }

                if (string.IsNullOrWhiteSpace(cueRef.Cue))
                    cueRef.Cue = targetCue;
                if (string.IsNullOrWhiteSpace(cueRef.Name))
                    cueRef.Name = targetCue;

                if (!provider.PartCues.Exists(targetCue) && !provider.Tiles.Exists(targetCue))
                {
                    issues.Add(new ValidationIssue(
                        "Cues[" + cueRef.Name + "].Cue",
                        "Referenced cue/tile '" + targetCue + "' not found in PartCues or Tiles."));
                }
            }

            return issues;
        }
    }
}
