using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using XppVsCode.Server.Host;

namespace XppVsCode.Server.Tools
{
    /// <summary>The declaration and method sources of one element, read through the metadata API.</summary>
    internal sealed class SourceRecord
    {
        public string ObjectType, ObjectName, Model;
        /// <summary>(member path, source): Methods/classDeclaration, Methods/m, DataSources/ds[/Fields/f]/Methods/m, Controls/c/Methods/m.</summary>
        public List<KeyValuePair<string[], string>> Sources = new List<KeyValuePair<string[], string>>();
    }

    /// <summary>Elements of one type in one model (large models in chunks, so a search can stop between them and the
    /// cache of Microsoft's models fills up chunk by chunk).</summary>
    internal sealed class SourceUnit
    {
        public ModelEntry Model;
        public string ObjectType;
        public IList<string> Names;
        public int Chunk;
    }

    /// <summary>X++ sources of the code-bearing elements of every model, read through the metadata API.</summary>
    internal interface ISourceStore
    {
        /// <summary>The (model, type) units to scan; modelFilter is a model or a package (all its models).</summary>
        List<SourceUnit> Units(IEnumerable<string> objectTypes, string modelFilter);
        /// <summary>The unit's elements with their sources. Microsoft's models are read once and kept on disk (they only
        /// change with a new version); the user's models are read fresh every time.</summary>
        List<SourceRecord> Records(SourceUnit unit);
        /// <summary>The declaration and method sources of one element, or null when it does not exist.</summary>
        List<KeyValuePair<string[], string>> SourcesOf(string objectType, string objectName);
        /// <summary>Reads into the disk cache every unit of Microsoft's models that is not cached yet (code search pre-index);
        /// returns the number of units read.</summary>
        int Prefill(IEnumerable<string> objectTypes, CancellationToken cancel);
    }

    internal sealed class SourceStore : ISourceStore
    {
        private const int FormatVersion = 2;
        private const int ChunkSize = 2000;
        private readonly IModelCatalog _catalog;
        private readonly IMetadataReaders _readers;
        private readonly string _cacheFolder;
        private readonly object _namesLock = new object();
        private int _namesGeneration = -1;
        private Dictionary<string, Dictionary<string, List<string>>> _referenceNames;   // type -> model -> names
        private readonly ConcurrentDictionary<string, object> _unitLocks = new ConcurrentDictionary<string, object>(StringComparer.OrdinalIgnoreCase);

        public SourceStore(IModelCatalog catalog, IMetadataReaders readers)
        {
            _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
            _readers = readers ?? throw new ArgumentNullException(nameof(readers));
            _cacheFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XppVsCode", "cache", "sources");
        }

        public List<SourceUnit> Units(IEnumerable<string> objectTypes, string modelFilter)
        {
            var types = objectTypes.Where(_readers.IsObjectType).ToList();
            var models = _catalog.Models.Where(m => string.IsNullOrEmpty(modelFilter)
                || string.Equals(m.Name, modelFilter, StringComparison.OrdinalIgnoreCase)
                || string.Equals(m.Package, modelFilter, StringComparison.OrdinalIgnoreCase)).ToList();
            var units = new List<SourceUnit>();
            var reference = models.Any(m => !m.IsCustom) ? ReferenceNames(types) : null;
            foreach (var model in models)
                foreach (string type in types)
                {
                    IList<string> names = model.IsCustom
                        ? _readers.NamesInModel(type, model.Name)
                        : reference[type].TryGetValue(model.Name, out var list) ? list : null;
                    if (names == null || names.Count == 0) continue;
                    var sorted = names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
                    for (int chunk = 0; chunk * ChunkSize < sorted.Count; chunk++)
                        units.Add(new SourceUnit { Model = model, ObjectType = type, Names = sorted.Skip(chunk * ChunkSize).Take(ChunkSize).ToList(), Chunk = chunk });
                }
            return units;
        }

        // Names of Microsoft's models per type, listed once per metadata load (one API call per type, not per model).
        private Dictionary<string, Dictionary<string, List<string>>> ReferenceNames(List<string> types)
        {
            lock (_namesLock)
            {
                if (_namesGeneration != _readers.Generation || _referenceNames == null)
                {
                    _referenceNames = new Dictionary<string, Dictionary<string, List<string>>>(StringComparer.OrdinalIgnoreCase);
                    _namesGeneration = _readers.Generation;
                }
                foreach (string type in types.Where(t => !_referenceNames.ContainsKey(t)))
                {
                    var byModel = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                    foreach (var kv in _readers.NamesWithModel(type))
                    {
                        if (kv.Value == null) continue;
                        if (!byModel.TryGetValue(kv.Value, out var list)) byModel[kv.Value] = list = new List<string>();
                        list.Add(kv.Key);
                    }
                    _referenceNames[type] = byModel;
                }
                return _referenceNames;
            }
        }

        public List<SourceRecord> Records(SourceUnit unit)
        {
            if (unit.Model.IsCustom) return Read(unit);
            string key = UnitKey(unit);
            string file = CacheFile(unit);
            lock (_unitLocks.GetOrAdd(file, _ => new object()))
            {
                var cached = Load(file, key, unit);
                if (cached != null) return cached;
                var records = Read(unit);
                Save(file, key, records);
                return records;
            }
        }

        public int Prefill(IEnumerable<string> objectTypes, CancellationToken cancel)
        {
            int read = 0;
            foreach (var unit in Units(objectTypes, null).Where(u => !u.Model.IsCustom))
            {
                if (cancel.IsCancellationRequested) break;
                string file = CacheFile(unit);
                if (HasKey(file, UnitKey(unit))) continue;
                Records(unit);
                read++;
            }
            return read;
        }

        private string CacheFile(SourceUnit unit) =>
            Path.Combine(_cacheFolder, Hash(unit.Model.Folder + "|" + unit.Model.Name + "|" + unit.ObjectType + "|" + unit.Chunk) + ".bin");

        // Reads only the header: whether the cached unit is current.
        private static bool HasKey(string file, string key)
        {
            if (!File.Exists(file)) return false;
            try
            {
                using (var reader = new BinaryReader(new GZipStream(File.OpenRead(file), CompressionMode.Decompress), Encoding.UTF8))
                    return reader.ReadString() == key;
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is EndOfStreamException || ex is UnauthorizedAccessException)
            {
                return false;
            }
        }

        private List<SourceRecord> Read(SourceUnit unit)
        {
            var records = new ConcurrentBag<SourceRecord>();
            _readers.ReadEach(unit.ObjectType, unit.Names, (name, element) =>
                records.Add(new SourceRecord { ObjectType = unit.ObjectType, ObjectName = name, Model = unit.Model.Name, Sources = ExtractSources(element) }));
            return records.OrderBy(r => r.ObjectName, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public List<KeyValuePair<string[], string>> SourcesOf(string objectType, string objectName)
        {
            if (string.IsNullOrEmpty(objectType) || string.IsNullOrEmpty(objectName) || !_readers.IsObjectType(objectType)) return null;
            object element = _readers.Read(objectType, objectName);
            return element == null ? null : ExtractSources(element);
        }

        // ── Sources of an element ──

        /// <summary>(member path, source) of the declaration and every method of an element: a form's data source, data source
        /// field and control methods get the short paths the designer resolves (DataSources/ds[/Fields/f]/Methods/m, Controls/c/Methods/m).</summary>
        internal static List<KeyValuePair<string[], string>> ExtractSources(object element)
        {
            var result = new List<KeyValuePair<string[], string>>();
            string declaration = Property(element, "Declaration") as string;
            if (!string.IsNullOrEmpty(declaration)) result.Add(new KeyValuePair<string[], string>(new[] { "Methods", "classDeclaration" }, declaration));
            foreach (var method in MethodsOf(element))
            {
                string source = Property(method.Value, "Source") as string;
                if (source != null) result.Add(new KeyValuePair<string[], string>(method.Key, source));
            }
            return result;
        }

        /// <summary>(member path, method object) of every method of an element, nested form methods included, in the paths of
        /// <see cref="ExtractSources"/>: the objects themselves, so a fix can change their Source.</summary>
        internal static List<KeyValuePair<string[], object>> MethodsOf(object element)
        {
            var result = new List<KeyValuePair<string[], object>>();
            AddMethods(result, element, new string[0]);
            AddDataSources(result, Items(Property(element, "DataSources")));
            AddControls(result, Items(Property(Property(element, "Design"), "Controls")));
            return result;
        }

        private static void AddDataSources(List<KeyValuePair<string[], object>> result, IEnumerable<object> dataSources)
        {
            foreach (object ds in dataSources)
            {
                var dsPath = new[] { "DataSources", Property(ds, "Name") as string };
                AddMethods(result, ds, dsPath);
                foreach (object field in Items(Property(ds, "Fields")))
                    AddMethods(result, field, dsPath.Concat(new[] { "Fields", (Property(field, "DataField") as string) ?? (Property(field, "Name") as string) }).ToArray());
                AddDataSources(result, Items(Property(ds, "ReferencedDataSources")).Concat(Items(Property(ds, "DerivedDataSources"))));
            }
        }

        private static void AddControls(List<KeyValuePair<string[], object>> result, IEnumerable<object> controls)
        {
            foreach (object control in controls)
            {
                AddMethods(result, control, new[] { "Controls", Property(control, "Name") as string });
                AddControls(result, Items(Property(control, "Controls")));
            }
        }
        private static void AddMethods(List<KeyValuePair<string[], object>> result, object owner, string[] prefix)
        {
            foreach (object method in Items(Property(owner, "Methods")))
            {
                string name = Property(method, "Name") as string;
                if (string.IsNullOrEmpty(name)) continue;
                result.Add(new KeyValuePair<string[], object>(prefix.Concat(new[] { "Methods", name }).ToArray(), method));
            }
        }

        private static object Property(object owner, string name) => owner?.GetType().GetProperty(name)?.GetValue(owner);

        private static IEnumerable<object> Items(object collection) =>
            collection is System.Collections.IEnumerable e ? e.Cast<object>().Where(o => o != null) : Enumerable.Empty<object>();

        // ── Cache of Microsoft's models ──

        private static string UnitKey(SourceUnit unit)
        {
            var info = unit.Model.Info;
            var names = string.Join("\n", unit.Names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase));
            return FormatVersion + "|" + unit.Model.Name + "|" + unit.Model.Package + "|" + unit.Model.Folder + "|" + unit.ObjectType + "|" + unit.Chunk + "|"
                + info.VersionMajor + "." + info.VersionMinor + "." + info.VersionBuild + "." + info.VersionRevision + "|" + unit.Names.Count + "|" + Hash(names);
        }

        private static string Hash(string text)
        {
            using (var sha = SHA1.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text))).Replace("-", "").Substring(0, 24);
        }

        private static List<SourceRecord> Load(string file, string key, SourceUnit unit)
        {
            if (!File.Exists(file)) return null;
            try
            {
                using (var reader = new BinaryReader(new GZipStream(File.OpenRead(file), CompressionMode.Decompress), Encoding.UTF8))
                {
                    if (reader.ReadString() != key) return null;
                    int count = reader.ReadInt32();
                    var records = new List<SourceRecord>(count);
                    for (int i = 0; i < count; i++)
                    {
                        var record = new SourceRecord { ObjectType = unit.ObjectType, ObjectName = reader.ReadString(), Model = unit.Model.Name };
                        int sources = reader.ReadInt32();
                        for (int s = 0; s < sources; s++)
                        {
                            var path = new string[reader.ReadInt32()];
                            for (int p = 0; p < path.Length; p++) path[p] = reader.ReadString();
                            record.Sources.Add(new KeyValuePair<string[], string>(path, reader.ReadString()));
                        }
                        records.Add(record);
                    }
                    return records;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is EndOfStreamException || ex is UnauthorizedAccessException)
            {
                McpLogger.Log("Reading the source cache " + file + " failed: " + ex.Message);
                return null;
            }
        }

        private void Save(string file, string key, List<SourceRecord> records)
        {
            try
            {
                Directory.CreateDirectory(_cacheFolder);
                string temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
                using (var writer = new BinaryWriter(new GZipStream(File.Create(temp), CompressionLevel.Fastest), Encoding.UTF8))
                {
                    writer.Write(key);
                    writer.Write(records.Count);
                    foreach (var record in records)
                    {
                        writer.Write(record.ObjectName);
                        writer.Write(record.Sources.Count);
                        foreach (var source in record.Sources)
                        {
                            writer.Write(source.Key.Length);
                            foreach (string part in source.Key) writer.Write(part ?? "");
                            writer.Write(source.Value ?? "");
                        }
                    }
                }
                if (File.Exists(file)) File.Delete(file);
                File.Move(temp, file);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                McpLogger.Log("Writing the source cache " + file + " failed: " + ex.Message);
            }
        }
    }
}
