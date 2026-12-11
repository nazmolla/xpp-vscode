using System.Collections.Generic;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using XppVsCode.Server.ElementTypes.Templates;

namespace XppVsCode.Server.Conformance.Rules
{
    /// <summary>Service groups that are not deployed automatically: older versions created them with AutoDeploy = No.</summary>
    public sealed class ServiceGroupConformanceRule : IConformanceRule
    {
        public const string AutoDeploy = "service-group-autodeploy";

        public IReadOnlyCollection<string> Ids { get; } = new[] { AutoDeploy };

        public void Check(ConformanceSubject subject, ICollection<ConformanceFinding> findings)
        {
            if (!(subject.Element is AxServiceGroup group)) return;
            var standard = VsTemplateDefaults.CreateServiceGroup("Template").AutoDeploy;
            if (group.AutoDeploy == standard) return;
            findings.Add(new ConformanceFinding(AutoDeploy, ConformanceSeverity.Warning, "AutoDeploy",
                "Service group '" + group.Name + "' has AutoDeploy = " + group.AutoDeploy + ": its services are not available as SOAP/JSON endpoints until someone deploys the group.",
                "41 of 58 standard service groups use AutoDeploy " + standard,
                "Manual (changes which endpoints the environment exposes): set AutoDeploy to " + standard + " if the services should be callable after deployment."));
        }
    }
}
