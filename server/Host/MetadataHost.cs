using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using Microsoft.Dynamics.AX.Metadata.Service;
using Microsoft.Dynamics.AX.Metadata.Storage;
using Microsoft.Dynamics.AX.Metadata.Storage.DiskProvider;
using Microsoft.Dynamics.AX.Metadata.Storage.DiskProviders;

namespace XppVsCode.Server.Host
{
    /// <summary>Headless replacement for the metadata services Visual Studio hosts.</summary>
    internal sealed class MetadataHost
    {
        private readonly DynamicsMetadataConfig _config;
        private readonly object _gate = new object();
        private volatile IMetadataProvider _provider;
        private volatile IMetaModelService _metaService;
        private volatile IReadOnlyList<ModelEntry> _models;
        private int _generation;

        public MetadataHost(DynamicsMetadataConfig config)
        {
            _config = config;
        }

        public DynamicsMetadataConfig Config => _config;

        public IMetadataProvider Provider
        {
            get { EnsureLoaded(); return _provider; }
        }

        public IMetaModelService MetaService
        {
            get { EnsureLoaded(); return _metaService; }
        }

        /// <summary>The installed models as the metadata API reads them (manifest, folder, ownership), taken when metadata loads.</summary>
        public IReadOnlyList<ModelEntry> Models
        {
            get { EnsureLoaded(); return _models; }
        }

        /// <summary>True once metadata has loaded; background work checks it so it never causes the first load.</summary>
        public bool IsLoaded => _metaService != null;

        /// <summary>Raised once, after the first metadata load completes (on the thread that loaded it).</summary>
        public event Action FirstLoaded;
        private int _firstLoadRaised;

        /// <summary>Changes on every reload: caches built from metadata compare it to know they are stale.</summary>
        public int Generation => Volatile.Read(ref _generation);

        /// <summary>Drops cached metadata so the next access sees files changed outside this process.</summary>
        public void Reset()
        {
            lock (_gate)
            {
                _metaService = null;
                _provider = null;
                _models = null;
                Interlocked.Increment(ref _generation);
            }
        }

        /// <summary>
        /// A provider of its own over the same metadata folders, for reads on other threads (the shared provider is not
        /// thread-safe). Created under the load lock after the shared metadata loaded, so two loads never run at once.
        /// </summary>
        public IMetadataProvider CreateReader()
        {
            EnsureLoaded();
            lock (_gate)
                return CreateDiskProvider();
        }

        // Background work (the form extension validator warm-up) can ask for metadata while a request loads it: loading
        // twice at once fails inside the disk provider's model descriptor cache ("An item with the same key has already
        // been added"), so one thread loads and the pair is published only when complete.
        private void EnsureLoaded()
        {
            if (_metaService != null) return;
            lock (_gate)
            {
                if (_metaService != null) return;

                var provider = CreateDiskProvider();
                var metaService = new MetaModelServiceFactory().Create(provider);
                _provider = provider;
                IReadOnlyList<ModelEntry> models;
                try { models = ReadModels(provider); }
                catch (Exception ex) { Log.Write("Reading the model manifest failed: " + ex.Message); models = new List<ModelEntry>(); }
                _models = models;
                _metaService = metaService;
            }
            if (Interlocked.Exchange(ref _firstLoadRaised, 1) == 0)
            {
                try { FirstLoaded?.Invoke(); }
                catch (Exception ex) { Log.Write("After the first metadata load: " + ex.Message); }
            }
        }

        private IMetadataProvider CreateDiskProvider()
        {
            var disk = new DiskProviderConfiguration { IncludeStatic = true };
            foreach (string path in _config.ReferenceMetadataFolders.Concat(new[] { _config.CustomMetadataFolder })
                         .Where(p => !string.IsNullOrEmpty(p))
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                disk.AddMetadataPath(path);
            }
            // New packages (Create model) go to the custom metadata folder, as in Visual Studio.
            if (!string.IsNullOrEmpty(_config.CustomMetadataFolder))
                disk.MetadataPath = _config.CustomMetadataFolder;
            return new MetadataProviderFactory().CreateDiskProvider(disk);
        }

        // The user's own models are the ones in the custom metadata folder; on a shared store (cloud-hosted and VHD
        // environments keep every package there) Microsoft's packages are told apart by their models' publisher.
        private IReadOnlyList<ModelEntry> ReadModels(IMetadataProvider provider)
        {
            var manifest = provider.ModelManifest;
            var disk = manifest as IDiskModelManifestProvider;
            var infos = manifest.ListModelInfos() ?? new List<ModelInfo>();
            var standardModules = new HashSet<string>(infos.GroupBy(m => m.Module ?? m.Name, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.All(m => (m.Publisher ?? "").Trim().StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase)))
                .Select(g => g.Key), StringComparer.OrdinalIgnoreCase);
            string custom = _config.HasCustom ? Path.GetFullPath(_config.CustomMetadataFolder).TrimEnd('\\') : null;
            var models = new List<ModelEntry>();
            foreach (var info in infos)
            {
                string module = info.Module ?? info.Name;
                string root = null, folder = null;
                try { root = disk?.GetRootMetadataPathForModule(module); } catch (Exception ex) { Log.Write("Model root of " + info.Name + ": " + ex.Message); }
                try { folder = disk?.GetFolderForModel(info); } catch (Exception ex) { Log.Write("Model folder of " + info.Name + ": " + ex.Message); }
                bool inCustom = custom != null && root != null && string.Equals(Path.GetFullPath(root).TrimEnd('\\'), custom, StringComparison.OrdinalIgnoreCase);
                models.Add(new ModelEntry(info, root == null ? null : Path.Combine(root, module), folder,
                    inCustom && (!_config.SharedStore || !standardModules.Contains(module))));
            }
            return models;
        }
    }
}
