using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.MetaModel;

namespace XppVsCode.Server.Host
{
    /// <summary>One installed model as the metadata API describes it.</summary>
    internal sealed class ModelEntry
    {
        public ModelEntry(ModelInfo info, string packageFolder, string folder, bool isCustom)
        {
            Info = info;
            PackageFolder = packageFolder;
            Folder = folder;
            IsCustom = isCustom;
        }

        public ModelInfo Info { get; }
        public string Name => Info.Name;
        /// <summary>The package (module) the model belongs to.</summary>
        public string Package => Info.Module ?? Info.Name;
        public string DisplayName => Info.DisplayName;
        public string Publisher => Info.Publisher;
        /// <summary>The Id the model's descriptor declares (the manifest renumbers <see cref="ModelInfo.Id"/>).</summary>
        public long DescriptorId => Info.SequenceId;
        /// <summary>The package folder (metadata root\package), for the command-line tools, Git and label files.</summary>
        public string PackageFolder { get; }
        /// <summary>The model folder (package folder\model).</summary>
        public string Folder { get; }
        /// <summary>One of the user's own models: it lives in the custom metadata folder and is not Microsoft's.</summary>
        public bool IsCustom { get; }
    }

    /// <summary>The installed models: names, packages, folders and which ones are the user's own.</summary>
    internal interface IModelCatalog
    {
        IReadOnlyList<ModelEntry> Models { get; }
        /// <summary>The model of that name, or null.</summary>
        ModelEntry Find(string modelName);
        bool IsCustomModel(string modelName);
        IEnumerable<ModelEntry> CustomModels { get; }
        /// <summary>The package folders of the user's own models, each once.</summary>
        IEnumerable<string> CustomPackageFolders();
        /// <summary>True when the file or folder is inside one of the user's own packages.</summary>
        bool IsCustomPath(string path);
        /// <summary>Package names of every installed model.</summary>
        IEnumerable<string> Packages();
        /// <summary>The models' AxLabelFile folders (where the label text files are), the user's models first, then by
        /// package and model name.</summary>
        IEnumerable<string> LabelFolders();
    }

    /// <summary>Reads the models from the metadata host (refreshed on every metadata reload).</summary>
    internal sealed class ModelCatalog : IModelCatalog
    {
        private readonly MetadataHost _host;

        public ModelCatalog(MetadataHost host)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
        }

        public IReadOnlyList<ModelEntry> Models => _host.Models;

        public ModelEntry Find(string modelName) =>
            string.IsNullOrEmpty(modelName) ? null : Models.FirstOrDefault(m => string.Equals(m.Name, modelName, StringComparison.OrdinalIgnoreCase));

        public bool IsCustomModel(string modelName) => Find(modelName)?.IsCustom == true;

        public IEnumerable<ModelEntry> CustomModels => Models.Where(m => m.IsCustom);

        public IEnumerable<string> CustomPackageFolders() =>
            CustomModels.Select(m => m.PackageFolder).Where(p => p != null).Distinct(StringComparer.OrdinalIgnoreCase);

        public bool IsCustomPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string full = Path.GetFullPath(path);
            return CustomPackageFolders().Any(p =>
            {
                string package = Path.GetFullPath(p).TrimEnd('\\');
                return string.Equals(full.TrimEnd('\\'), package, StringComparison.OrdinalIgnoreCase)
                    || full.StartsWith(package + "\\", StringComparison.OrdinalIgnoreCase);
            });
        }

        public IEnumerable<string> Packages() => Models.Select(m => m.Package).Distinct(StringComparer.OrdinalIgnoreCase);

        public IEnumerable<string> LabelFolders() =>
            Models.Where(m => m.Folder != null)
                .OrderBy(m => m.IsCustom ? 0 : 1).ThenBy(m => m.Package, StringComparer.OrdinalIgnoreCase).ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
                .Select(m => Path.Combine(m.Folder, "AxLabelFile"));
    }
}
