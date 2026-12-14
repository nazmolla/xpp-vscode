using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

namespace XppVsCode.Server.Host
{
    /// <summary>Copies of your elements as the metadata API reads them, for the Copilot Activity view's diffs.</summary>
    internal interface IElementSnapshots
    {
        /// <summary>Writes the element's metadata to a snapshot file and returns its path; null when it is not one of your elements.</summary>
        string Save(string objectType, string objectName);
    }

    /// <summary>Snapshots through the metadata API: the element is read (a provider of its own, any thread) and serialized
    /// by the API's MetadataSerializer (the element file format), so before and after compare as they would on disk.</summary>
    internal sealed class ElementSnapshots : IElementSnapshots
    {
        private const int MaxSnapshots = 200;
        private readonly IMetadataReaders _readers;
        private readonly IModelCatalog _catalog;

        public ElementSnapshots(IMetadataReaders readers, IModelCatalog catalog)
        {
            _readers = readers ?? throw new ArgumentNullException(nameof(readers));
            _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        }

        public string Save(string objectType, string objectName)
        {
            if (string.IsNullOrEmpty(objectType) || string.IsNullOrEmpty(objectName)) return null;
            // Element names (extensions have a dot: CustTable.MyExtension); nothing that can leave the snapshot folder.
            if (!System.Text.RegularExpressions.Regex.IsMatch(objectType, @"^Ax\w+$") || !System.Text.RegularExpressions.Regex.IsMatch(objectName, @"^\w+(\.\w+)?$")) return null;
            if (!_readers.IsObjectType(objectType)) return null;
            try
            {
                bool mine = _catalog.CustomModels.Any(m => _readers.NamesInModel(objectType, m.Name).Contains(objectName, StringComparer.OrdinalIgnoreCase));
                object element = mine ? _readers.Read(objectType, objectName) : null;
                if (element == null) return null;
                string folder = Path.Combine(ActivityLog.Folder, "snapshots");
                Directory.CreateDirectory(folder);
                string copy = Path.Combine(folder, DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + "_" + objectType + "_" + objectName + ".xml");
                File.WriteAllText(copy, new Microsoft.Dynamics.AX.Metadata.Core.IO.MetadataSerializer().Serialize((Microsoft.Dynamics.AX.Metadata.Core.MetaModel.INamedObject)element),
                    new System.Text.UTF8Encoding(false));
                foreach (var old in new DirectoryInfo(folder).GetFiles("*.xml").OrderByDescending(f => f.Name).Skip(MaxSnapshots))
                    old.Delete();
                return copy;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException)
            {
                Log.Write("Activity snapshot failed: " + ex.Message);
                return null;
            }
        }
    }

    /// <summary>
    /// What the agent asked the MCP server (one JSON line per tool call) for the extension's Copilot Activity view, plus a
    /// snapshot of each of your elements before and after an agent changes or deletes it, so the change can be reviewed as a diff.
    /// Only the MCP server Copilot starts writes it; the extension's own server processes don't.
    /// </summary>
    internal static class ActivityLog
    {
        private const long MaxBytes = 2 * 1024 * 1024;
        private const int MaxArgumentChars = 400;
        private static readonly object Gate = new object();

        public static bool Enabled { get; set; }

        internal static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XppVsCode");

        /// <param name="write">The tool changes the element (its snapshot after the call is kept next to the one before).</param>
        /// <param name="before">Snapshot before the call (null for a create).</param>
        /// <param name="after">Snapshot after the call (null when it failed or the element is gone).</param>
        public static void Write(string tool, string arguments, long ms, bool ok, string objectType, string objectName, string before, string after, bool write)
        {
            if (!Enabled) return;
            var entry = new Dictionary<string, object>
            {
                ["time"] = DateTime.UtcNow.ToString("o"),
                ["tool"] = tool,
                ["ms"] = ms,
                ["ok"] = ok,
                ["arguments"] = arguments == null ? null : arguments.Length > MaxArgumentChars ? arguments.Substring(0, MaxArgumentChars) + "…" : arguments,
                ["objectType"] = objectType,
                ["objectName"] = objectName,
                ["write"] = write,
                ["before"] = before,
                ["after"] = write && ok ? after : null,
            };
            try
            {
                lock (Gate)
                {
                    Directory.CreateDirectory(Folder);
                    string file = Path.Combine(Folder, "activity.jsonl");
                    if (File.Exists(file) && new FileInfo(file).Length > MaxBytes)
                    {
                        var lines = File.ReadAllLines(file);
                        File.WriteAllLines(file, lines.Skip(lines.Length / 2));
                    }
                    File.AppendAllText(file, new JavaScriptSerializer().Serialize(entry) + "\n");
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Log.Write("Activity log failed: " + ex.Message);
            }
        }
    }
}
