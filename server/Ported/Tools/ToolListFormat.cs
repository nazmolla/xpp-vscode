using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace XppVsCode.Server.Tools
{
    /// <summary>How tools/list presents a tool definition from Resources/Tools.json.</summary>
    internal interface IToolListFormat
    {
        /// <summary>The definition served in tools/list for <paramref name="definition"/> (name, description, inputSchema).</summary>
        Dictionary<string, object> Listed(Dictionary<string, object> definition);
    }

    /// <summary>tools/list carries every definition as written in Tools.json.</summary>
    internal sealed class FullToolList : IToolListFormat
    {
        public Dictionary<string, object> Listed(Dictionary<string, object> definition) => definition;
    }

    /// <summary>
    /// Tool search: tools/list carries each tool's name and the first sentence of its description with an open input schema;
    /// the agent gets the full definitions (rules, input keys) of the tools it picks from <see cref="DiscoveryTool"/>. The
    /// server still validates every call against the full definitions, so wrong keys are refused with the allowed ones.
    /// </summary>
    internal sealed class CompactToolList : IToolListFormat
    {
        internal const string DiscoveryTool = "xpp_get_tool_schema";
        private const int MaxSummaryChars = 220;
        private static readonly Regex FirstSentence = new Regex(@"^.*?[.!?](?=\s|$)", RegexOptions.Singleline);

        public Dictionary<string, object> Listed(Dictionary<string, object> definition)
        {
            string name = definition.TryGetValue("name", out object n) ? n as string : null;
            if (name == DiscoveryTool) return definition;
            return new Dictionary<string, object>
            {
                ["name"] = name,
                ["description"] = Summary(definition.TryGetValue("description", out object d) ? d as string : null)
                    + " Inputs and rules: call " + DiscoveryTool + " with this tool's name before the first use.",
                ["inputSchema"] = new Dictionary<string, object> { ["type"] = "object" },
            };
        }

        /// <summary>The first sentence of a tool description, bounded.</summary>
        internal static string Summary(string description)
        {
            if (string.IsNullOrWhiteSpace(description)) return "";
            var m = FirstSentence.Match(description.Trim());
            string s = m.Success ? m.Value : description.Trim();
            if (s.Length > MaxSummaryChars)
                s = s.Substring(0, MaxSummaryChars).TrimEnd() + "...";
            return s;
        }
    }
}
