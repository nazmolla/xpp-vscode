using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;
using System.Xml.Linq;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;

namespace XppVsCode.Server.MetaModel
{
    public sealed partial class MetaModelBridge
    {
        private const int MaxResourceBytes = 1024 * 1024;
        private static readonly UTF8Encoding ResourceEncoding = new UTF8Encoding(false, true);

        private sealed class ResourceLocation
        {
            public AxResource Resource;
            public ModelInfo Model;
            public string ModelFolder;
            public string Path;
        }

        private static ResourceType WebResourceType(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName) || fileName.Length > 200 || fileName != System.IO.Path.GetFileName(fileName)
                || fileName.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0)
                throw new InvalidDataException("A resource needs a plain file name.");
            switch (System.IO.Path.GetExtension(fileName).ToLowerInvariant())
            {
                case ".js": return ResourceType.Scripts;
                case ".css": return ResourceType.Styles;
                case ".htm": case ".html": return ResourceType.Html;
                default: throw new InvalidDataException("Resource content must be a JavaScript, CSS or HTML file.");
            }
        }

        private MetaModelResult CreateWebResource(CreateObjectRequest req, ModelSaveInfo saveInfo)
        {
            string modelName = ResolveTargetModelName(req.ModelName);
            var model = string.IsNullOrEmpty(modelName) ? null : MetaService.GetModel(modelName);
            if (model == null || !IsCustomModel(model.Name)) return Fail("Select one of your custom models.");
            var resource = new AxResource { Name = req.ObjectName };
            ApplyTypedMetadata(resource, req);
            if (!string.Equals(resource.Name, req.ObjectName, StringComparison.Ordinal)) return Fail("The resource Name cannot be changed through its metadata.");
            var type = WebResourceType(resource.FileName);
            if (resource.TypeOfResource != type) return Fail("TypeOfResource must be " + type + " for " + resource.FileName + ".");
            string relative = model.Module + "/" + model.Name + "/AxResource/ResourceContent/" + type + "/" + resource.FileName;
            if (!string.IsNullOrEmpty(resource.RelativeUriInModelStore) && !string.Equals(resource.RelativeUriInModelStore.Replace('\\', '/'), relative, StringComparison.OrdinalIgnoreCase))
                return Fail("RelativeUriInModelStore must be " + relative + ".");
            resource.RelativeUriInModelStore = relative;
            string folder = Path.Combine(CustomFolder, model.Module, model.Name);
            string path = ProjectPackageService.ResourceContentPath(folder, resource.Name, resource.FileName, relative, false);
            if (File.Exists(path)) return Fail("Resource content already exists: " + path + ". Choose a different file name.");
            EnsureUniqueResourceContent(new ResourceLocation { Resource = resource, Model = model, ModelFolder = folder, Path = path });
            MetaService.CreateResource(resource, saveInfo);
            try
            {
                using (var stream = new MemoryStream(new byte[0]))
                    MetadataProvider.Resources.PutContent(resource, model, stream);
                ProjectPackageService.ResourceContentPath(folder, resource.Name, resource.FileName, relative);
            }
            catch (Exception ex)
            {
                try
                {
                    if (MetadataProvider.Resources.ExistsContent(resource, model))
                        MetadataProvider.Resources.DeleteContent(resource, model);
                    MetaService.DeleteResource(resource.Name, saveInfo);
                }
                catch (Exception rollback) { return Fail("Resource content creation failed: " + Cause(ex) + ". Cleanup also failed: " + Cause(rollback)); }
                return Fail("Resource content creation failed: " + Cause(ex) + ". The descriptor was removed.");
            }
            return Ok("Created AxResource '" + resource.Name + "' with empty content: " + path + ".");
        }

        private MetaModelResult UpdateWebResource(UpdateObjectRequest req)
        {
            var current = MetaService.GetResource(req.ObjectName);
            if (current == null) return Fail("Resource '" + req.ObjectName + "' not found.");
            var saveInfo = GetOwnedObjectSaveInfo("AxResource", req.ObjectName, "Create a resource in your own model instead.", out string error);
            if (saveInfo == null) return Fail(error);
            var updated = CloneMetadata(current, out error) as AxResource;
            if (updated == null) return Fail(error);
            ApplyTypedMetadata(updated, req);
            if (!string.Equals(current.Name, updated.Name, StringComparison.Ordinal)
                || !string.Equals(current.FileName, updated.FileName, StringComparison.Ordinal)
                || !string.Equals(current.RelativeUriInModelStore, updated.RelativeUriInModelStore, StringComparison.Ordinal)
                || current.TypeOfResource != updated.TypeOfResource)
                return Fail("A resource's name, type and content path cannot be changed; create a new resource instead.");
            if (!string.IsNullOrWhiteSpace(req.TypedMetadataJson))
            {
                var mismatches = new List<string>();
                ValidateMetadataSubset(ParseTypedMetadataToNode(req.ObjectType, req.TypedMetadataJson),
                    ParseTypedMetadataToNode(req.ObjectType, BuildFullGraphJson(updated)), "typedMetadata", mismatches, 0);
                if (mismatches.Count > 0) return Fail("Resource metadata was not applied: " + string.Join("; ", mismatches.Take(10)));
            }
            MetadataProvider.Resources.Update(updated, saveInfo);
            return Ok("Updated AxResource '" + req.ObjectName + "'.");
        }

        private ResourceLocation LocateWebResource(string name)
        {
            var resource = MetaService.GetResource(name);
            if (resource == null) throw new InvalidOperationException("Resource '" + name + "' not found.");
            if (resource.TypeOfResource != WebResourceType(resource.FileName))
                throw new InvalidDataException("Resource type does not match its file name.");
            string modelName = GetObjectModelName("AxResource", name);
            var model = string.IsNullOrEmpty(modelName) ? null : MetaService.GetModel(modelName);
            if (model == null) throw new InvalidOperationException("Cannot resolve the resource's model.");
            string relative = (resource.RelativeUriInModelStore ?? "").Replace('\\', '/');
            string modelPrefix = model.Name + "/AxResource/ResourceContent/";
            string packagePrefix = model.Module + "/" + modelPrefix;
            if (!relative.StartsWith(modelPrefix, StringComparison.OrdinalIgnoreCase)
                && !relative.StartsWith(packagePrefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Resource content is outside its model.");
            var config = DynamicsConfigurationReader.ReadActiveConfiguration();
            foreach (string root in new[] { config.CustomMetadataFolder }.Concat(config.ReferenceMetadataFolders).Where(r => !string.IsNullOrWhiteSpace(r)))
            {
                string folder = Path.Combine(root, model.Module, model.Name);
                if (!File.Exists(Path.Combine(folder, "AxResource", name + ".xml"))) continue;
                return new ResourceLocation { Resource = resource, Model = model, ModelFolder = folder,
                    Path = ProjectPackageService.ResourceContentPath(folder, name, resource.FileName, resource.RelativeUriInModelStore, false) };
            }
            throw new FileNotFoundException("Cannot locate the resource descriptor in its model.");
        }

        private byte[] ReadResourceBytes(ResourceLocation location)
        {
            if (!MetadataProvider.Resources.ExistsContent(location.Resource, location.Model)) return null;
            ProjectPackageService.ResourceContentPath(location.ModelFolder,
                location.Resource.Name, location.Resource.FileName, location.Resource.RelativeUriInModelStore);
            using (var input = MetadataProvider.Resources.GetContent(location.Resource, location.Model))
            using (var output = new MemoryStream())
            {
                var buffer = new byte[8192];
                int count;
                while ((count = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (output.Length + count > MaxResourceBytes) throw new InvalidDataException("Resource content exceeds 1 MiB.");
                    output.Write(buffer, 0, count);
                }

                return output.ToArray();
            }
        }

        private static void EnsureUniqueResourceContent(ResourceLocation location)
        {
            string directory = Path.Combine(location.ModelFolder, "AxResource");
            if (!Directory.Exists(directory)) return;
            foreach (string descriptor in Directory.EnumerateFiles(directory, "*.xml"))
            {
                if (string.Equals(Path.GetFileNameWithoutExtension(descriptor), location.Resource.Name, StringComparison.OrdinalIgnoreCase)) continue;
                var root = XDocument.Load(descriptor).Root;
                if (root == null) throw new InvalidDataException("A resource descriptor is empty: " + descriptor);
                string Value(string key) => root.Elements().FirstOrDefault(e => e.Name.LocalName == key)?.Value?.Trim();
                string fileName = Value("FileName"), relative = Value("RelativeUriInModelStore");
                if (string.IsNullOrEmpty(fileName) || string.IsNullOrEmpty(relative)) continue;
                string other = ProjectPackageService.ResourceContentPath(location.ModelFolder, Path.GetFileNameWithoutExtension(descriptor), fileName, relative, false);
                if (string.Equals(location.Path, other, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Resource content is shared with '" + Path.GetFileNameWithoutExtension(descriptor) + "'; it cannot be changed or deleted independently.");
            }
        }

        public string ReadResourceContentJson(string name)
        {
            var json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            var location = LocateWebResource(name);
            byte[] content = ReadResourceBytes(location);
            if (content == null) return json.Serialize(Failure("The resource has no content file."));
            return json.Serialize(new Dictionary<string, object>
            {
                ["success"] = true, ["objectName"] = name, ["model"] = location.Model.Name,
                ["editable"] = IsCustomModel(location.Model.Name), ["filePath"] = location.Path,
                ["content"] = ResourceEncoding.GetString(content),
            });
        }

        public string WriteResourceContentJson(string name, string content)
        {
            var json = new JavaScriptSerializer();
            if (content == null) return json.Serialize(Failure("content is required."));
            byte[] bytes = ResourceEncoding.GetBytes(content);
            if (bytes.Length > MaxResourceBytes) return json.Serialize(Failure("Resource content exceeds 1 MiB."));
            var location = LocateWebResource(name);
            if (!IsCustomModel(location.Model.Name)) return json.Serialize(Failure("Only resources in your custom models can be changed."));
            EnsureUniqueResourceContent(location);
            byte[] previous = ReadResourceBytes(location);
            try
            {
                RestoreResourceBytes(location, bytes);
                byte[] saved = ReadResourceBytes(location);
                if (saved == null || !bytes.SequenceEqual(saved))
                    throw new IOException("The saved resource content did not match the requested content.");
            }
            catch (Exception ex)
            {
                try { RestoreResourceBytes(location, previous); }
                catch (Exception rollback) { throw new IOException("Resource write failed: " + Cause(ex) + ". Rollback also failed: " + Cause(rollback), ex); }
                throw new IOException("Resource write failed and was rolled back: " + Cause(ex), ex);
            }
            return json.Serialize(new Dictionary<string, object> { ["success"] = true, ["filePath"] = location.Path, ["message"] = "Resource content saved." });
        }

        private void RestoreResourceBytes(ResourceLocation location, byte[] bytes)
        {
            ProjectPackageService.ResourceContentPath(location.ModelFolder, location.Resource.Name, location.Resource.FileName,
                location.Resource.RelativeUriInModelStore, false);
            if (bytes == null)
            {
                if (MetadataProvider.Resources.ExistsContent(location.Resource, location.Model))
                    MetadataProvider.Resources.DeleteContent(location.Resource, location.Model);
            }
            else
                using (var stream = new MemoryStream(bytes, false))
                    MetadataProvider.Resources.PutContent(location.Resource, location.Model, stream);
        }
    }
}
