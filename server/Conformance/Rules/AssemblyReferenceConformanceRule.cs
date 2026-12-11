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
            bool sameDisplay = string.Equals(Compact(reference.AssemblyDisplayName), Compact(actual.AssemblyDisplayName), StringComparison.OrdinalIgnoreCase);
            if (sameVersion && sameToken && sameDisplay) return;

            findings.Add(new ConformanceFinding(Identity, ConformanceSeverity.Error, sameVersion ? (sameToken ? "AssemblyDisplayName" : "PublicKeyToken") : "Version",
                "Reference '" + reference.Name + "' names " + (reference.AssemblyDisplayName ?? reference.AssemblyName) + ", but the assembly the compiler loads is "
                + actual.AssemblyDisplayName + ": the build looks for an assembly that does not exist.",
                "standard references carry the assembly's own Version (421 of 427) and PublicKeyToken (361 of 427)",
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

        private static string Compact(string value) => new string((value ?? "").Where(c => !char.IsWhiteSpace(c)).ToArray());
    }
}
