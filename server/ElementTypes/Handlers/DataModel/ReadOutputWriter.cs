using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using XppVsCode.Server.MetaModel;

namespace XppVsCode.Server.ElementTypes.Handlers.DataModel
{
    /// <summary>Writes read-output sections that round-trip (same keys and shapes as xpp_create_object / xpp_update_object).</summary>
    public interface IReadOutputWriter
    {
        /// <summary>Adds a read-output section (JSON array) unless it is empty.</summary>
        void AddReadArray(ReadObjectResult result, string key, System.Collections.ICollection items);

        /// <summary>Compact JSON of strings, booleans, numbers, dictionaries and lists.</summary>
        string ToJson(object value);

        /// <summary>Public scalar properties that differ from a new instance, except the ones the caller writes itself.</summary>
        Dictionary<string, string> NonDefaultScalars(object element, params string[] exclude);
    }

    public sealed class ReadOutputWriter : IReadOutputWriter
    {
        /// <summary>Adds a read-output section (JSON array) unless it is empty.</summary>
        public void AddReadArray(ReadObjectResult result, string key, System.Collections.ICollection items)
        {
            if (result == null || items == null || items.Count == 0) return;
            if (result.RawArrays == null) result.RawArrays = new List<KeyValuePair<string, string>>();
            result.RawArrays.RemoveAll(kv => kv.Key == key);
            result.RawArrays.Add(new KeyValuePair<string, string>(key, ToJson(items)));
        }

        /// <summary>Compact JSON of strings, booleans, numbers, dictionaries and lists (no HTML escaping, unlike JavaScriptSerializer).</summary>
        public string ToJson(object value)
        {
            var sb = new StringBuilder();
            WriteJson(sb, value);
            return sb.ToString();
        }

        private static void WriteJson(StringBuilder sb, object value)
        {
            switch (value)
            {
                case null: sb.Append("null"); return;
                case string s: WriteString(sb, s); return;
                case bool b: sb.Append(b ? "true" : "false"); return;
                case int _:
                case long _:
                case decimal _:
                case double _:
                    sb.Append(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)); return;
                case System.Collections.IDictionary dict:
                    sb.Append('{');
                    bool first = true;
                    foreach (System.Collections.DictionaryEntry kv in dict)
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        WriteString(sb, kv.Key.ToString());
                        sb.Append(':');
                        WriteJson(sb, kv.Value);
                    }
                    sb.Append('}');
                    return;
                case System.Collections.IEnumerable list:
                    sb.Append('[');
                    bool firstItem = true;
                    foreach (object item in list)
                    {
                        if (!firstItem) sb.Append(',');
                        firstItem = false;
                        WriteJson(sb, item);
                    }
                    sb.Append(']');
                    return;
                default: WriteString(sb, value.ToString()); return;
            }
        }

        private static void WriteString(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }

        /// <summary>Public scalar properties that differ from a new instance, except the ones the caller writes itself.</summary>
        public Dictionary<string, string> NonDefaultScalars(object element, params string[] exclude)
        {
            var dict = new Dictionary<string, string>(StringComparer.Ordinal);
            if (element == null) return dict;
            object blank = null;
            try { blank = Activator.CreateInstance(element.GetType()); } catch { }
            var skipped = new HashSet<string>(exclude ?? new string[0], StringComparer.OrdinalIgnoreCase);
            foreach (var prop in element.GetType().GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
            {
                if (!prop.CanRead || !prop.CanWrite || prop.GetIndexParameters().Length > 0 || skipped.Contains(prop.Name)) continue;
                Type pt = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
                if (pt != typeof(string) && !pt.IsPrimitive && !pt.IsEnum) continue;
                object val;
                try { val = prop.GetValue(element); } catch { continue; }
                if (val == null || (val is string s && s.Length == 0)) continue;
                if (blank != null && Equals(val, prop.GetValue(blank))) continue;
                dict[prop.Name] = Convert.ToString(val, System.Globalization.CultureInfo.InvariantCulture);
            }
            return dict;
        }
    }
}
