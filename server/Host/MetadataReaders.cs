using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;

namespace XppVsCode.Server.Host
{
    /// <summary>
    /// Reads metadata through the metadata API from any thread: element names per type and model, and elements, in
    /// parallel when many are needed (indexes, code search). Each thread reads through a provider of its own
    /// (<see cref="MetadataHost.CreateReader"/>): the shared provider is not thread-safe.
    /// </summary>
    internal interface IMetadataReaders
    {
        /// <summary>The metadata host's reload counter: what was read under another value may be stale.</summary>
        int Generation { get; }
        /// <summary>True once metadata has loaded; background work waits for it instead of loading it.</summary>
        bool IsLoaded { get; }
        /// <summary>Every element type the metadata API stores (AxClass, AxTable, AxTableExtension, ...).</summary>
        IReadOnlyList<string> ObjectTypes { get; }
        bool IsObjectType(string objectType);
        /// <summary>The metadata class of the type's elements (AxClass, AxTable, ...), or null for an unknown type.</summary>
        Type ElementType(string objectType);
        IList<string> Names(string objectType);
        /// <summary>The names of the type's elements in one model.</summary>
        IList<string> NamesInModel(string objectType, string modelName);
        /// <summary>Every element of the type with the name of the model it is in.</summary>
        IList<KeyValuePair<string, string>> NamesWithModel(string objectType);
        /// <summary>One element, or null when it does not exist or can't be read.</summary>
        object Read(string objectType, string name);
        /// <summary>Reads the elements in parallel and passes each one that exists to visit (on several threads);
        /// stops early when stop returns true. Returns how many were read.</summary>
        int ReadEach(string objectType, IEnumerable<string> names, Action<string, object> visit, Func<bool> stop = null);
    }

    internal sealed class MetadataReaders : IMetadataReaders
    {
        private sealed class TypeAccess
        {
            public PropertyInfo Property;
            public MethodInfo Read, Keys, KeysWithModel, ForModel;
        }

        private readonly MetadataHost _host;
        private readonly Dictionary<string, TypeAccess> _types;
        private readonly object _poolLock = new object();
        private ConcurrentBag<IMetadataProvider> _pool = new ConcurrentBag<IMetadataProvider>();
        private int _poolGeneration = -1;

        public MetadataReaders(MetadataHost host)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
            _types = new Dictionary<string, TypeAccess>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in typeof(IMetadataProvider).GetProperties().Where(p => p.GetIndexParameters().Length == 0))
            {
                var read = Method(property.PropertyType, "Read", typeof(string));
                if (read == null || _types.ContainsKey(read.ReturnType.Name)) continue;
                _types[read.ReturnType.Name] = new TypeAccess
                {
                    Property = property,
                    Read = read,
                    Keys = Method(property.PropertyType, "GetPrimaryKeys"),
                    KeysWithModel = Method(property.PropertyType, "GetPrimaryKeysWithModelInfo"),
                    ForModel = Method(property.PropertyType, "ListObjectsForModel", typeof(string)),
                };
            }
            ObjectTypes = _types.Keys.OrderBy(t => t, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public int Generation => _host.Generation;
        public bool IsLoaded => _host.IsLoaded;
        public IReadOnlyList<string> ObjectTypes { get; }

        public bool IsObjectType(string objectType) => objectType != null && _types.ContainsKey(objectType);

        public Type ElementType(string objectType) => objectType != null && _types.TryGetValue(objectType, out var access) ? access.Read.ReturnType : null;

        private static MethodInfo Method(Type type, string name, params Type[] args) =>
            new[] { type }.Concat(type.GetInterfaces())
                .Select(t => t.GetMethod(name, args))
                .FirstOrDefault(m => m != null);

        private TypeAccess Access(string objectType) =>
            objectType != null && _types.TryGetValue(objectType, out var access) ? access : throw new ArgumentException("Unknown object type '" + objectType + "'.");

        // ── Providers of their own, one per thread at a time ──

        private IMetadataProvider Rent()
        {
            lock (_poolLock)
            {
                if (_poolGeneration != _host.Generation)
                {
                    _pool = new ConcurrentBag<IMetadataProvider>();
                    _poolGeneration = _host.Generation;
                }
                if (_pool.TryTake(out var provider)) return provider;
            }
            return _host.CreateReader();
        }

        private void Return(IMetadataProvider provider, int generation)
        {
            lock (_poolLock)
                if (generation == _poolGeneration) _pool.Add(provider);
        }

        private T With<T>(Func<IMetadataProvider, T> read)
        {
            int generation = _host.Generation;
            var provider = Rent();
            try { return read(provider); }
            finally { Return(provider, generation); }
        }

        private static object Sub(IMetadataProvider provider, TypeAccess access) => access.Property.GetValue(provider);

        // ── Names ──

        public IList<string> Names(string objectType)
        {
            var access = Access(objectType);
            return With(p => ToStrings(access.Keys?.Invoke(Sub(p, access), null)));
        }

        public IList<string> NamesInModel(string objectType, string modelName)
        {
            var access = Access(objectType);
            if (string.IsNullOrEmpty(modelName) || access.ForModel == null) return new List<string>();
            return With(p => ToStrings(access.ForModel.Invoke(Sub(p, access), new object[] { modelName })));
        }

        public IList<KeyValuePair<string, string>> NamesWithModel(string objectType)
        {
            var access = Access(objectType);
            return With(p =>
            {
                var result = new List<KeyValuePair<string, string>>();
                if (access.KeysWithModel?.Invoke(Sub(p, access), null) is IEnumerable rows)
                    foreach (object row in rows)
                    {
                        if (!(row is Tuple<string, ModelInfoCollection> t) || string.IsNullOrEmpty(t.Item1)) continue;
                        result.Add(new KeyValuePair<string, string>(t.Item1, t.Item2?.FirstOrDefault()?.Name));
                    }
                return result;
            });
        }

        private static IList<string> ToStrings(object keys) =>
            keys is IEnumerable e ? e.Cast<object>().Where(k => k != null).Select(k => k.ToString()).ToList() : new List<string>();

        // ── Elements ──

        public object Read(string objectType, string name)
        {
            var access = Access(objectType);
            if (string.IsNullOrEmpty(name)) return null;
            return With(p => ReadOne(p, access, name));
        }

        private static object ReadOne(IMetadataProvider provider, TypeAccess access, string name)
        {
            try { return access.Read.Invoke(Sub(provider, access), new object[] { name }); }
            catch (TargetInvocationException ex)
            {
                Log.Write("Reading " + access.Read.ReturnType.Name + " " + name + " failed: " + (ex.InnerException ?? ex).Message);
                return null;
            }
        }

        public int ReadEach(string objectType, IEnumerable<string> names, Action<string, object> visit, Func<bool> stop = null)
        {
            var access = Access(objectType);
            int read = 0;
            int generation = _host.Generation;
            int parallel = Math.Max(2, Math.Min(8, Environment.ProcessorCount / 2));
            Parallel.ForEach(names ?? Enumerable.Empty<string>(), new ParallelOptions { MaxDegreeOfParallelism = parallel },
                () => Rent(),
                (name, state, provider) =>
                {
                    if (stop != null && stop()) { state.Stop(); return provider; }
                    object element = ReadOne(provider, access, name);
                    if (element != null)
                    {
                        Interlocked.Increment(ref read);
                        visit(name, element);
                    }
                    return provider;
                },
                provider => Return(provider, generation));
            return read;
        }
    }
}
