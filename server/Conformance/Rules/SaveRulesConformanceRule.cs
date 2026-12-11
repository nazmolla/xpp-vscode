using System.Collections.Generic;

namespace XppVsCode.Server.Conformance.Rules
{
    /// <summary>
    /// The element handler's own save rules (extension rules, reference rules) and, on request, Microsoft's platform
    /// validators, run on the stored element: what xpp_update_object would refuse today. Reported as warnings: on a sample
    /// of 5,718 Foundation elements 528 standard ones fail a save rule (references to elements of packages that are not
    /// installed, kernel types, .NET interfaces), so a failure alone does not mean the element is broken; the defects that
    /// do are reported as errors by the specific rules, and the build reports what does not compile.
    /// </summary>
    public sealed class SaveRulesConformanceRule : IConformanceRule
    {
        public const string SaveRules = "save-rules";
        public const string PlatformValidator = "platform-validator";

        public IReadOnlyCollection<string> Ids { get; } = new[] { SaveRules, PlatformValidator };

        public void Check(ConformanceSubject subject, ICollection<ConformanceFinding> findings)
        {
            var check = subject.Handler.CheckStored(subject.Element, subject.IncludePlatform);
            foreach (var issue in check.RuleIssues)
                findings.Add(new ConformanceFinding(SaveRules, ConformanceSeverity.Warning, issue.Path, issue.Format(),
                    "the rules F&O Studio applies when it saves a " + subject.ObjectType + " (from the survey of the standard objects)",
                    "Manual: correct it as the message says (xpp_update_object refuses to save the element as it is), then build the model."));
            foreach (string error in check.PlatformErrors)
                findings.Add(new ConformanceFinding(PlatformValidator, ConformanceSeverity.Warning, "$", error,
                    "Microsoft's metadata validators (Microsoft.Dynamics.AX.Metadata.Validation)",
                    "Manual: correct it as the validator says, then build the model."));
        }
    }
}
