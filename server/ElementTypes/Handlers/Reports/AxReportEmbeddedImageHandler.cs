using System;
using System.Collections.Generic;
using System.Linq;
using System.Web.Script.Serialization;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.ElementTypes.Handlers.SecurityAndConfig;
using XppVsCode.Server.ElementTypes.Templates;
using XppVsCode.Server.MetaModel;

namespace XppVsCode.Server.ElementTypes.Handlers.Reports
{
    /// <summary>
    /// Incremental patcher allowing <c>imageData</c> / <c>mimeType</c> top-level convenience keys on <see cref="AxReportEmbeddedImage"/>.
    /// </summary>
    public sealed class ReportEmbeddedImagePatcher : IncrementalPatcherBase<AxReportEmbeddedImage, Tuple<string, string>>
    {
        private static readonly string[] Keys = { "imageData", "base64Data", "mimeType" };

        public ReportEmbeddedImagePatcher() : base(Keys, Keys)
        {
        }

        public override PatchPlan<Tuple<string, string>> BindAndValidate(
            IReadOnlyDictionary<string, object> rawRequest,
            AxReportEmbeddedImage current,
            bool isCreate)
        {
            if (rawRequest == null || rawRequest.Count == 0)
                return new PatchPlan<Tuple<string, string>>(null);

            string mime = SecurityGrantHelpers.ReadDictString(rawRequest, "mimeType");
            string data = SecurityGrantHelpers.ReadDictString(rawRequest, "imageData", "base64Data");
            if (mime == null && data == null)
                return new PatchPlan<Tuple<string, string>>(null);

            return new PatchPlan<Tuple<string, string>>(Tuple.Create(mime, data));
        }

        public override IReadOnlyList<string> Apply(AxReportEmbeddedImage target, Tuple<string, string> patch)
        {
            if (patch == null) return Array.Empty<string>();
            if (patch.Item1 != null) target.MimeType = patch.Item1;
            if (patch.Item2 != null) target.Base64Data = patch.Item2;
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// First-class handler for <see cref="AxReportEmbeddedImage"/>.
    /// Validates MIME type (<c>image/png</c>, <c>image/jpeg</c>, <c>image/gif</c>, <c>image/bmp</c>)
    /// and valid non-empty base64 <c>Base64Data</c> (<c>ImageData</c>), and overrides <c>Read</c>
    /// to avoid walking <see cref="AxReportEmbeddedImage.ExposedImage"/> (<see cref="System.Drawing.Image"/>).
    /// </summary>
    public sealed class AxReportEmbeddedImageHandler : ElementHandler<AxReportEmbeddedImage>
    {
        private const int MaxInlineBase64Chars = 4096;
        private readonly Func<IMetadataProvider> _providerAccessor;

        public AxReportEmbeddedImageHandler(
            Func<IMetadataProvider> providerAccessor,
            ISchemaValidator schemaValidator,
            IMetadataGraphMapper graphMapper,
            IPlatformValidatorRunner validatorRunner)
            : base(
                "AxReportEmbeddedImage",
                providerAccessor,
                new DelegateElementTemplate<AxReportEmbeddedImage>(VsTemplateDefaults.CreateReportEmbeddedImage),
                schemaValidator,
                graphMapper,
                validatorRunner,
                new ReportEmbeddedImagePatcher())
        {
            _providerAccessor = providerAccessor ?? throw new ArgumentNullException(nameof(providerAccessor));
        }

        protected override IReadOnlyList<ValidationIssue> ValidateReferences(
            AxReportEmbeddedImage candidate,
            IMetadataProvider provider,
            bool isCreate)
        {
            var issues = new List<ValidationIssue>();
            ReportStyleValidationHelpers.ValidateEmbeddedImage(candidate.MimeType, candidate.Base64Data, "$", issues);
            return issues;
        }

        public override ReadObjectResult Read(string objectName)
        {
            var provider = _providerAccessor();
            if (provider == null)
                return new ReadObjectResult { Success = false, ObjectType = ObjectType, ObjectName = objectName, Message = "Metadata provider is not available." };

            AxReportEmbeddedImage img = provider.ReportEmbeddedImages?.Read(objectName);
            if (img == null)
                return new ReadObjectResult { Success = false, ObjectType = ObjectType, ObjectName = objectName, Message = "AxReportEmbeddedImage '" + objectName + "' not found." };

            string modelName = provider.ReportEmbeddedImages.GetModelInfo(objectName)?.FirstOrDefault()?.Name;
            string data = img.Base64Data ?? string.Empty;
            int byteLength = 0;
            if (!string.IsNullOrWhiteSpace(data))
            {
                try { byteLength = Convert.FromBase64String(data.Trim()).Length; }
                catch { }
            }

            var graph = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["Name"] = img.Name,
                ["MimeType"] = img.MimeType,
                ["IsObsolete"] = img.IsObsolete.ToString(),
                ["Base64Data"] = data.Length <= MaxInlineBase64Chars
                    ? data
                    : data.Substring(0, MaxInlineBase64Chars) + "...(truncated, " + byteLength + " decoded bytes)"
            };

            var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            return new ReadObjectResult
            {
                Success = true,
                ObjectType = ObjectType,
                ObjectName = objectName,
                ModelName = modelName,
                TypedMetadataJson = serializer.Serialize(graph),
                Properties = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["MimeType"] = img.MimeType ?? string.Empty,
                    ["DecodedByteLength"] = byteLength.ToString(),
                }
            };
        }
    }
}
