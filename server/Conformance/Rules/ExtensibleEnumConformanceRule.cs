using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.MetaModel;

namespace XppVsCode.Server.Conformance.Rules
{
    /// <summary>
    /// Extensible enums whose values all share one integer: older versions forced every value of an extensible enum to 0.
    /// Never fixed automatically: rows may already store the integers.
    /// </summary>
    public sealed class ExtensibleEnumConformanceRule : IConformanceRule
    {
        public const string EnumValues = "extensible-enum-values";

        public IReadOnlyCollection<string> Ids { get; } = new[] { EnumValues };

        public void Check(ConformanceSubject subject, ICollection<ConformanceFinding> findings)
        {
            if (!(subject.Element is AxEnum axEnum) || !axEnum.IsExtensible) return;
            var values = axEnum.EnumValues?.Where(v => v != null).ToList() ?? new List<AxEnumValue>();
            if (values.Count < 2 || values.Select(v => v.Value).Distinct().Count() > 1) return;
            findings.Add(new ConformanceFinding(EnumValues, ConformanceSeverity.Error, "EnumValues",
                "Every value of extensible enum '" + axEnum.Name + "' has the integer " + values[0].Value + " (" + string.Join(", ", values.Take(10).Select(v => v.Name))
                + (values.Count > 10 ? ", ..." : "") + "), so the values can't be told apart in stored rows.",
                "2,119 of 2,133 standard extensible enums give each value its own integer (0..n)",
                "Manual (changes data meaning): if no rows store the enum yet, give each value its own integer with xpp_update_object "
                + "updateEnumValues [{ name, value }] (0..n in their order). If rows exist, plan a data upgrade that maps the stored integers first."));
        }
    }
}
