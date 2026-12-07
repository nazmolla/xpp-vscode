using System;
using System.Collections.Generic;

namespace XppVsCode.Server.Ownership
{
    /// <summary>Bounded architectural signals extracted from a custom model's elements.</summary>
    public sealed class ModelRoleSummary
    {
        public int TotalElements { get; set; }
        public int OwnedElementCount { get; set; }
        public int MetadataExtensionCount { get; set; }

        public int OwnedClassCount { get; set; }
        public int AbstractClassCount { get; set; }
        public IReadOnlyList<string> AbstractClassSamples { get; set; } = Array.Empty<string>();

        public int InterfaceCount { get; set; }
        public IReadOnlyList<string> InterfaceSamples { get; set; } = Array.Empty<string>();

        public int DelegateClassCount { get; set; }
        public IReadOnlyList<string> DelegateSamples { get; set; } = Array.Empty<string>();

        public int PluginBaseClassCount { get; set; }
        public IReadOnlyList<string> PluginBaseClassSamples { get; set; } = Array.Empty<string>();

        public int CodeExtensionClassCount { get; set; }
        public int EventHandlerClassCount { get; set; }

        public int OwnedTableCount { get; set; }
        public IReadOnlyList<string> OwnedTableSamples { get; set; } = Array.Empty<string>();
        public int TableExtensionCount { get; set; }

        public int OwnedFormCount { get; set; }
        public IReadOnlyList<string> OwnedFormSamples { get; set; } = Array.Empty<string>();
        public int FormExtensionCount { get; set; }

        public IReadOnlyList<string> DetectedPrefixes { get; set; } = Array.Empty<string>();
        public IReadOnlyList<string> FunctionalAreas { get; set; } = Array.Empty<string>();

        public bool IsExtensionsOnly =>
            OwnedElementCount == 0 && (MetadataExtensionCount + CodeExtensionClassCount + EventHandlerClassCount) > 0;
    }

    /// <summary>Cached architectural profile of a custom D365FO model.</summary>
    public sealed class ModelProfile
    {
        public string ModelName { get; set; }
        public string DisplayName { get; set; }
        public string PackageName { get; set; }
        public string Layer { get; set; }
        public int LayerIndex { get; set; }
        public string Customization { get; set; }
        public string Description { get; set; }
        public IReadOnlyList<string> ReferencedPackages { get; set; } = Array.Empty<string>();
        public IReadOnlyList<string> InternalsVisibleToPackages { get; set; } = Array.Empty<string>();
        public IReadOnlyList<string> DependentCustomPackages { get; set; } = Array.Empty<string>();
        public ModelRoleSummary RoleSummary { get; set; } = new ModelRoleSummary();
    }

    /// <summary>Builds, caches, and formats bounded architectural profiles of custom models.</summary>
    public interface IModelProfileService
    {
        ModelProfile GetProfile(string modelName);
        IReadOnlyList<ModelProfile> GetAllCustomProfiles();
        void Invalidate();
        void Invalidate(string modelName);
        string FormatTextSummary(ModelProfile profile);
        Dictionary<string, object> FormatJsonSummary(ModelProfile profile);
    }
}
