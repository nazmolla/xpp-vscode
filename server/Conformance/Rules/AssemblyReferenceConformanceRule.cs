using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.MetaModel;

namespace XppVsCode.Server.Conformance.Rules
{
    /// <summary>
    /// The identity of a .NET assembly reference (Version, PublicKeyToken, display name) compared with the assembly the
    /// compiler loads, as the reference handler reads it. Older versions invented "Version=1.0.0.0, PublicKeyToken=null".
    /// </summary>
    public sealed class AssemblyReferenceConformanceRule : IConformanceRule
    {
        public const string Identity = "reference-identity";

        public IReadOnlyCollection<string> Ids { get; } = new[] { Identity };

        public void Check(ConformanceSubject subject, ICollection<ConformanceFinding> findings)
        {
            if (!(subject.Element is AxReference reference) || string.IsNullOrWhiteSpace(reference.AssemblyName)) return;
            if (!(subject.Handler.ReadStoredCopy(subject.ObjectName) is AxReference probe)) return;

            // Without an identity the handler reads it from the assembly it finds (the save rules report a missing assembly).
            probe.Version = null;
            probe.PublicKeyToken = null;
            probe.AssemblyDisplayName = null;
            var check = subject.Handler.CheckStored(probe, includePlatform: false);
            if (check.RuleIssues.Count > 0 || !(check.CheckedCopy is AxReference actual) || string.IsNullOrEmpty(actual.Version)) return;

            bool sameVersion = string.Equals(Norm(reference.Version), Norm(actual.Version), StringComparison.OrdinalIgnoreCase);
            bool sameToken = string.Equals(Norm(reference.PublicKeyToken), Norm(actual.PublicKeyToken), StringComparison.OrdinalIgnoreCase);
            // A lower Version than the installed assembly is normal (standard references keep the version they were built
            // against: Azure.Core 1.25 vs 1.45, application assemblies 7.0 vs 10.0). What breaks the load is another public key
            // token, and the identity older tools invented (1.0.0.0 without a token) for a signed or differently versioned file.
            bool invented = Norm(reference.Version) == "1.0.0.0" && Norm(reference.PublicKeyToken) == "" && !sameVersion;
            if (sameToken && !invented) return;

            findings.Add(new ConformanceFinding(Identity, ConformanceSeverity.Warning, sameToken ? "Version" : "PublicKeyToken",
                "Reference '" + reference.Name + "' names " + (reference.AssemblyDisplayName ?? reference.AssemblyName) + ", but the assembly the compiler loads is "
                + actual.AssemblyDisplayName + ": the reference does not describe the assembly it uses.",
                "most standard references carry the assembly's own PublicKeyToken (361 of 427); about 1 in 6 keep an older or unsigned identity and still build, because the compiler loads the assembly by name",
                "Safe: take Version, PublicKeyToken and AssemblyDisplayName from the assembly (" + actual.AssemblyDisplayName + ").",
                () =>
                {
                    reference.Version = actual.Version;
                    reference.PublicKeyToken = actual.PublicKeyToken;
                    reference.AssemblyDisplayName = actual.AssemblyDisplayName;
                    return "AssemblyDisplayName = " + actual.AssemblyDisplayName;
                }));
        }

        private static string Norm(string value) =>
            string.IsNullOrWhiteSpace(value) || string.Equals(value.Trim(), "null", StringComparison.OrdinalIgnoreCase) ? "" : value.Trim();
    }
}
