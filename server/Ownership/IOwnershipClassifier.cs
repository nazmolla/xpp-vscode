using System;
using System.Collections.Generic;
using Microsoft.Dynamics.AX.Metadata.MetaModel;

namespace XppVsCode.Server.Ownership
{
    /// <summary>Result of classifying an element's owner model against the active/target custom model.</summary>
    public sealed class OwnershipClassification
    {
        public string ObjectType { get; set; }
        public string ObjectName { get; set; }
        public OwnershipCase Case { get; set; }

        public ModelInfo OwnerModel { get; set; }
        public ModelInfo TargetModel { get; set; }

        public string OwnerModelName => OwnerModel?.Name;
        public string OwnerPackageName => OwnerModel?.Module;
        public string TargetModelName => TargetModel?.Name;
        public string TargetPackageName => TargetModel?.Module;

        public ModelProfile OwnerProfile { get; set; }
        public ModelProfile TargetProfile { get; set; }

        /// <summary>True when ownerModel.InternalsVisibleTo lists targetModel.Module (package name).</summary>
        public bool IsFriend { get; set; }

        /// <summary>True in Case D when ownerModel.Module directly or transitively references targetModel.Module.</summary>
        public bool WouldCreateReferenceCycle { get; set; }

        /// <summary>Shortest dependency path ownerPkg -> ... -> targetPkg when WouldCreateReferenceCycle is true.</summary>
        public IReadOnlyList<string> ReferenceCyclePath { get; set; } = Array.Empty<string>();

        /// <summary>True in Case B when any model in the shared package has Customization == DoNotAllow (xppc ModuleHardSealed).</summary>
        public bool SamePackageSealed { get; set; }

        public bool CanEditOwner { get; set; }
        public bool SupportsMetadataExtension { get; set; }
        public string MetadataExtensionType { get; set; }
        public bool SupportsCodeExtension { get; set; }

        /// <summary>True when the element type is extensible (metadata or code) and package/compiler constraints permit extending.</summary>
        public bool CanExtend { get; set; }
        public string CannotExtendReason { get; set; }
    }

    /// <summary>Classifies element ownership, friend-package status, extensibility, and package reference cycles.</summary>
    public interface IOwnershipClassifier
    {
        OwnershipClassification Classify(string objectType, string objectName, string targetModelName = null);
    }
}
