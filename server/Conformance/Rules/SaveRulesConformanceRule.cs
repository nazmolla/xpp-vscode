using System.Collections.Generic;

namespace XppVsCode.Server.Conformance.Rules
{
    /// <summary>
    /// The element handler's own save rules (extension rules, reference rules) and Microsoft's platform validators, run on
    /// the stored element: what xpp_update_object would refuse today. Older versions of the tools saved some of these.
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
                findings.Add(new ConformanceFinding(SaveRules, ConformanceSeverity.Error, issue.Path, issue.Format(),
                    "the rules F&O Studio applies when it saves a " + subject.ObjectType + " (from the survey of the standard objects)",
                    "Manual: correct it as the message says (xpp_update_object refuses to save the element as it is), then check again."));
            foreach (string error in check.PlatformErrors)
                findings.Add(new ConformanceFinding(PlatformValidator, ConformanceSeverity.Error, "$", error,
                    "Microsoft's metadata validators (Microsoft.Dynamics.AX.Metadata.Validation)",
                    "Manual: correct it as the validator says, then build the model."));
        }
    }
}
