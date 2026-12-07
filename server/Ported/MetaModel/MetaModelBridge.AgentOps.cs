using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.Host;

namespace XppVsCode.Server.MetaModel
{
    // Agent operations that Visual Studio offers through its UI: delete, exclude, project selection,
    // label files and menu extensions, plus checks that catch build errors before the build.
    public sealed partial class MetaModelBridge
    {
        private static readonly string[] SystemFields =
        {
            "RecId", "RecVersion", "DataAreaId", "Partition", "TableId", "CreatedDateTime", "ModifiedDateTime",
            "CreatedBy", "ModifiedBy", "CreatedTransactionId", "ModifiedTransactionId"
        };

        // ── Generic provider access ──

        private static System.Reflection.MethodInfo FindProviderMethod(Type type, string name, params Type[] args) =>
            type.GetMethod(name, args) ?? type.GetInterfaces().Select(i => i.GetMethod(name, args)).FirstOrDefault(m => m != null);

        /// <summary>The provider collection (Classes, Tables, LabelFiles, ...) whose Read returns <paramref name="objectType"/>.</summary>
        private object SubProvider(string objectType, out Type providerType)
        {
            providerType = null;
            var provider = MetadataProvider;
            if (provider == null || string.IsNullOrEmpty(objectType)) return null;
            if (ElementRegistry != null && ElementRegistry.TryGetProviderMapping(objectType, out var mapping) && mapping.ProviderProperty != null)
            {
                providerType = mapping.ProviderProperty.PropertyType;
                return mapping.ProviderProperty.GetValue(provider);
            }
            foreach (var prop in typeof(IMetadataProvider).GetProperties().Where(p => p.GetIndexParameters().Length == 0))
            {
                var read = FindProviderMethod(prop.PropertyType, "Read", typeof(string));
                if (read == null || !string.Equals(read.ReturnType.Name, objectType, StringComparison.OrdinalIgnoreCase)) continue;
                providerType = prop.PropertyType;
                return prop.GetValue(provider);
            }
            return null;
        }

        private IEnumerable<string> NamesForType(string objectType)
        {
            object sub = SubProvider(objectType, out Type type);
            var keys = sub == null ? null : FindProviderMethod(type, "GetPrimaryKeys");
            return keys?.Invoke(sub, null) is IEnumerable names ? names.Cast<object>().Select(n => n.ToString()).ToList() : null;
        }

        private bool ObjectExists(string objectType, string objectName)
        {
            object sub = SubProvider(objectType, out Type type);
            var exists = sub == null ? null : FindProviderMethod(type, "Exists", typeof(string));
            return exists != null && (bool)exists.Invoke(sub, new object[] { objectName });
        }

        // X++ type names: a class, table, view, entity, map, enum or EDT can't share a name with any other of these.
        private static readonly string[] TypeNamespace = { "AxClass", "AxTable", "AxView", "AxDataEntityView", "AxMap", "AxEnum", "AxEdt" };

        /// <summary>
        /// Visual Studio's Duplicate: a copy of any element under a new name in one of your models. The class declaration
        /// (classes, tables, forms, queries, views, entities) is renamed with it; references to the original stay as they are.
        /// Extensions keep their base element: CustTable.MyExt duplicates as CustTable.&lt;other suffix&gt;.
        /// </summary>
        public string DuplicateObjectJson(string objectType, string objectName, string newName, string modelName)
        {
            var json = new JavaScriptSerializer();
            string baseType = BaseTypeOfExtension(objectType);
            string pattern = baseType != null
                ? "^" + System.Text.RegularExpressions.Regex.Escape(objectName.Split('.')[0]) + @"\.[A-Za-z_][A-Za-z0-9_]*$"
                : @"^[A-Za-z_][A-Za-z0-9_]*$";
            if (string.IsNullOrWhiteSpace(newName) || !System.Text.RegularExpressions.Regex.IsMatch(newName, pattern))
                return json.Serialize(Failure("'" + newName + "' is not a valid name" + (baseType != null ? " (use " + objectName.Split('.')[0] + ".<Suffix>)." : ".")));
            string clash = (TypeNamespace.Contains(objectType) ? TypeNamespace : new[] { objectType }).FirstOrDefault(t => ObjectExists(t, newName));
            if (clash != null)
                return json.Serialize(Failure(clash + " '" + newName + "' already exists."));
            if (!IsCustomModel(modelName))
                return json.Serialize(Failure("'" + modelName + "' is not one of your models."));
            object source = ReadViaMetadataProvider(objectType, objectName, out _);
            if (source == null)
                return json.Serialize(Failure(objectType + " '" + objectName + "' not found."));

            // The provider may hand out its cached instance: change a copy.
            object copy = CloneMetadata(source, out string error);
            if (copy == null)
                return json.Serialize(Failure(error));
            copy.GetType().GetProperty("Name")?.SetValue(copy, newName);
            RenameClassDeclaration(copy, objectName, newName);
            string note = copy is AxDataEntityView entity ? SeparateEntityNames(entity, newName) : "";

            object sub = SubProvider(objectType, out Type providerType);
            var create = sub == null ? null : FindProviderMethod(providerType, "Create", copy.GetType(), typeof(ModelSaveInfo));
            if (create == null)
                return json.Serialize(Failure("Duplicating " + objectType + " is not supported."));
            var saveInfo = GetModelSaveInfo(modelName);
            if (saveInfo == null)
                return json.Serialize(Failure("Cannot resolve model '" + modelName + "'."));
            try
            {
                create.Invoke(sub, new[] { copy, saveInfo });
            }
            catch (System.Reflection.TargetInvocationException ex)
            {
                return json.Serialize(Failure("Save failed: " + (ex.InnerException?.Message ?? ex.Message)));
            }
            _host.Reset();
            InvalidateCaches();
            return json.Serialize(new Dictionary<string, object> { ["success"] = true, ["message"] = "Created " + newName + " in " + modelName + " as a copy of " + objectName + "." + note });
        }

        /// <summary>Public names must be unique and the staging table belongs to the original: the copy gets its own.</summary>
        private static string SeparateEntityNames(AxDataEntityView entity, string newName)
        {
            var notes = new List<string>();
            string originalPublic = entity.PublicEntityName;
            if (!string.IsNullOrEmpty(entity.PublicEntityName))
            {
                entity.PublicEntityName = newName;
                notes.Add("PublicEntityName " + newName);
            }
            if (!string.IsNullOrEmpty(entity.PublicCollectionName))
            {
                // CustomerGroup/CustomerGroups becomes NewName/NewNames: keep the original's plural form.
                entity.PublicCollectionName = !string.IsNullOrEmpty(originalPublic) && entity.PublicCollectionName.StartsWith(originalPublic, StringComparison.Ordinal)
                    ? newName + entity.PublicCollectionName.Substring(originalPublic.Length)
                    : newName + "s";
                notes.Add("PublicCollectionName " + entity.PublicCollectionName);
            }
            string note = notes.Count > 0 ? " Set " + string.Join(", ", notes) + "." : "";
            if (!string.IsNullOrEmpty(entity.DataManagementStagingTable))
            {
                entity.DataManagementStagingTable = "";
                note += " The staging table was cleared: generate one for the copy (Regenerate staging table) before using it in data management.";
            }
            return note;
        }

        // Declarations live in Declaration (classes, tables, views), SourceCode.Declaration (forms) or a classDeclaration method (forms, queries).
        private static void RenameClassDeclaration(object element, string oldName, string newName)
        {
            var pattern = new System.Text.RegularExpressions.Regex(@"\bclass\s+" + System.Text.RegularExpressions.Regex.Escape(oldName) + @"\b",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            string Rename(string text) => text == null ? null : pattern.Replace(text, "class " + newName, 1);

            foreach (object holder in new[] { element, element.GetType().GetProperty("SourceCode")?.GetValue(element) })
            {
                var declaration = holder?.GetType().GetProperty("Declaration");
                if (declaration != null && declaration.CanWrite && declaration.PropertyType == typeof(string))
                    declaration.SetValue(holder, Rename(declaration.GetValue(holder) as string));
            }
            if (element.GetType().GetProperty("Methods")?.GetValue(element) is IEnumerable methods)
            {
                foreach (var method in methods.OfType<AxMethod>().Where(m => string.Equals(m.Name, "classDeclaration", StringComparison.OrdinalIgnoreCase)))
                    method.Source = Rename(method.Source);
            }
        }

        private string ModelOf(string objectType, string objectName)
        {
            object sub = SubProvider(objectType, out Type type);
            var getModelInfo = sub == null ? null : FindProviderMethod(type, "GetModelInfo", typeof(string));
            if (getModelInfo?.Invoke(sub, new object[] { objectName }) is IEnumerable models)
            {
                string name = models.OfType<ModelInfo>().FirstOrDefault()?.Name;
                if (name != null) return name;
            }
            return GetObjectModelName(objectType, objectName);
        }

        private static System.Reflection.MethodInfo SingleItemAddMethod(Type collectionType) =>
            collectionType.GetMethods()
                .Where(m => m.Name == "Add" && m.GetParameters().Length == 1)
                .OrderBy(m => m.GetParameters()[0].ParameterType == typeof(object) ? 1 : 0)
                .FirstOrDefault();

        // ── Default class declarations ──

        /// <summary>The compiler needs a class declaration on queries, forms, views and entities; Visual Studio always writes one.</summary>
        private static void EnsureDeclaration(object axObject, string objectType)
        {
            string name = axObject.GetType().GetProperty("Name")?.GetValue(axObject) as string;
            string declaration;
            switch (objectType)
            {
                case "AxQuery": declaration = "[Query]\npublic class " + name + " extends QueryRun\n{\n}\n"; break;
                case "AxForm": declaration = "[Form]\npublic class " + name + " extends FormRun\n{\n}\n"; break;
                default: declaration = "public class " + name + " extends common\n{\n}\n"; break;
            }

            object holder = axObject;
            var declarationProperty = axObject.GetType().GetProperty("Declaration");
            if (declarationProperty == null)
            {
                holder = axObject.GetType().GetProperty("SourceCode")?.GetValue(axObject);
                declarationProperty = holder?.GetType().GetProperty("Declaration");
            }

            // Queries and forms keep their declaration as a method named classDeclaration; the compiler looks it up by that key.
            if (objectType == "AxQuery" || objectType == "AxForm")
            {
                var methods = axObject.GetType().GetProperty("Methods")?.GetValue(axObject);
                if (methods is IEnumerable existing
                    && !existing.Cast<object>().Any(m => string.Equals(m.GetType().GetProperty("Name")?.GetValue(m) as string, "classDeclaration", StringComparison.OrdinalIgnoreCase)))
                {
                    string source = declarationProperty?.GetValue(holder) as string;
                    SingleItemAddMethod(methods.GetType())?.Invoke(methods, new object[]
                    {
                        new AxMethod { Name = "classDeclaration", Source = string.IsNullOrWhiteSpace(source) ? declaration : source }
                    });
                }
                if (declarationProperty != null && declarationProperty.CanWrite)
                    declarationProperty.SetValue(holder, null);
                return;
            }

            if (declarationProperty != null && declarationProperty.CanWrite
                && string.IsNullOrWhiteSpace(declarationProperty.GetValue(holder) as string))
                declarationProperty.SetValue(holder, declaration);
        }

        // ── Project membership of new objects ──

        private string ObsoleteBaseWarning(string objectType, string objectName)
        {
            string baseType = BaseTypeOfExtension(objectType);
            if (baseType == null || objectName.IndexOf('.') <= 0) return "";
            string baseName = objectName.Substring(0, objectName.IndexOf('.'));
            object baseObject = ReadViaMetadataProvider(baseType, baseName, out _);
            string obsolete = baseObject?.GetType().GetProperty("IsObsolete")?.GetValue(baseObject)?.ToString();
            return obsolete == "Yes"
                ? "\nWARNING: " + baseType + " '" + baseName + "' is marked obsolete; every build will warn. Prefer its current replacement (find it with xpp_find_object)."
                : "";
        }

        private string AddCreatedObjectToProject(string objectType, string objectName)
        {
            if (string.Equals(objectType, "AxLabelFile", StringComparison.OrdinalIgnoreCase))
            {
                int underscore = objectName?.LastIndexOf('_') ?? -1;
                if (underscore <= 0
                    || !LabelStore.IsLanguage(objectName.Substring(underscore + 1))
                    || !ObjectExists("AxLabelFile", objectName))
                {
                    return "";
                }
            }

            string objectModel = ModelOf(objectType, objectName);
            var activeProject = GetActiveProject();
            if (activeProject == null && (_workspaceFolders == null || _workspaceFolders.Length == 0))
            {
                return "Saved in model '" + objectModel + "'. Not added to a project: there is no active project and no .rnrproj in the workspace targets '"
                    + objectModel + "' (select one with xpp_select_project, then use xpp_add_to_project).";
            }

            TryRouteObjectToProject(objectType, objectName, objectModel, isCreate: true, out string message);
            return message;
        }

        // ── Delete / exclude ──

        public string DeleteObjectJson(string objectType, string objectName, bool checkOnly = false)
        {
            var json = new JavaScriptSerializer();
            object sub = SubProvider(objectType, out Type type);
            if (sub == null)
                return json.Serialize(Failure("Unknown object type '" + objectType + "'."));
            if (!ObjectExists(objectType, objectName))
                return json.Serialize(Failure(objectType + " '" + objectName + "' does not exist."));

            string model = ModelOf(objectType, objectName);
            if (!IsCustomModel(model))
                return json.Serialize(Failure(objectType + " '" + objectName + "' belongs to model '" + model
                    + "', which is not one of your custom models. Only objects of your own models can be deleted."));
            var saveInfo = GetModelSaveInfo(model);
            if (saveInfo == null)
                return json.Serialize(Failure("Cannot resolve model '" + model + "'."));

            string labelContent = objectType == "AxLabelFile" ? LabelContentPath(objectName) : null;
            string resourceContent = string.Equals(objectType, "AxResource", StringComparison.OrdinalIgnoreCase) ? ResourceContentPath(objectName) : null;
            string stagingHint = objectType == "AxDataEntityViewExtension" ? StagingExtensionHint(objectName) : "";
            var delete = FindProviderMethod(type, "Delete", typeof(string), typeof(ModelSaveInfo));
            if (delete == null)
                return json.Serialize(Failure("Objects of type " + objectType + " cannot be deleted through the metadata API."));
            if (checkOnly)
                return json.Serialize(new Dictionary<string, object> { ["success"] = true, ["message"] = "Can be deleted." });
            RememberFieldsOfDeleted(objectType, objectName);
            DeleteCompanionSkillOrResourceContent(sub, type, objectType, objectName, model);
            delete.Invoke(sub, new object[] { objectName, saveInfo });
            if (labelContent != null && File.Exists(labelContent))
                File.Delete(labelContent);
            if (resourceContent != null && File.Exists(resourceContent))
                File.Delete(resourceContent);

            var project = GetActiveProject();
            var removedProjects = new List<string>();
            if (project != null && project.RemoveItem(objectType, objectName))
            {
                removedProjects.Add(project.Caption);
            }
            else
            {
                foreach (var wsProj in FindWorkspaceProjectsForModel(model))
                {
                    if (project != null && string.Equals(wsProj.FullName, project.FullName, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (wsProj.RemoveItem(objectType, objectName))
                        removedProjects.Add(wsProj.Caption);
                }
            }
            _host.Reset();
            InvalidateCaches();

            string projectRemovalNote = removedProjects.Count == 1
                ? " Removed it from project " + removedProjects[0] + "."
                : removedProjects.Count > 1
                    ? " Removed it from projects " + string.Join(", ", removedProjects) + "."
                    : "";

            return json.Serialize(new Dictionary<string, object>
            {
                ["success"] = true,
                ["message"] = "Deleted " + objectType + " '" + objectName + "' from model " + model + "."
                    + projectRemovalNote + stagingHint,
            });
        }

        public string RemoveFromProjectJson(string objectType, string objectName)
        {
            var json = new JavaScriptSerializer();
            var project = GetActiveProject();
            if (project == null)
                return json.Serialize(Failure("No active project. Select one with xpp_select_project."));
            bool removed = project.RemoveItem(objectType, objectName);
            return json.Serialize(new Dictionary<string, object>
            {
                ["success"] = removed,
                ["message"] = removed
                    ? "Excluded " + objectType + " '" + objectName + "' from project " + project.Caption + ". It is still in the model."
                    : objectType + " '" + objectName + "' is not in project " + project.Caption + ".",
            });
        }

        // ── Project selection ──

        /// <summary>File the VS Code extension watches so its views follow an agent's project switch.</summary>
        public static string ActiveProjectStateFile =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XppVsCode", "activeProject.txt");

        public string ListProjectsJson(string searchFolder)
        {
            string activeProject = CurrentProjectFile();
            var roots = new List<string>();
            if (!string.IsNullOrWhiteSpace(searchFolder)) roots.Add(searchFolder);
            if (_workspaceFolders != null) roots.AddRange(_workspaceFolders);
            if (!string.IsNullOrEmpty(activeProject)) roots.Add(Path.GetDirectoryName(Path.GetDirectoryName(activeProject)));
            roots.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "source", "repos"));

            var found = new SortedDictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
            foreach (string root in roots.Where(r => !string.IsNullOrEmpty(r) && Directory.Exists(r)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                int depth = _workspaceFolders != null && _workspaceFolders.Any(w => string.Equals(w, root, StringComparison.OrdinalIgnoreCase)) ? 4 : 3;
                foreach (string file in FindProjectFiles(root, depth))
                {
                    if (found.ContainsKey(file)) continue;
                    var project = new XppProject(file, MetaService);
                    found[file] = new Dictionary<string, object>
                    {
                        ["name"] = project.Caption,
                        ["projectFile"] = file,
                        ["model"] = project.ModelName ?? "",
                        ["active"] = string.Equals(file, activeProject, StringComparison.OrdinalIgnoreCase),
                    };
                }
            }

            var text = new StringBuilder();
            text.AppendLine(found.Count + " D365FO project(s) found:");
            foreach (var p in found.Values)
                text.AppendLine(((bool)p["active"] ? "* " : "  ") + p["name"] + "  model=" + p["model"] + "  " + p["projectFile"]);
            if (found.Count == 0)
                text.AppendLine("Pass searchFolder with the folder that contains your .rnrproj files.");
            return new JavaScriptSerializer().Serialize(new Dictionary<string, object> { ["success"] = true, ["message"] = text.ToString().TrimEnd() });
        }

        internal static bool IsReparsePoint(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return false;
            try
            {
                if (!File.Exists(path) && !Directory.Exists(path))
                    return false;
                return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
            }
            catch
            {
                return true;
            }
        }

        internal static bool HasReparsePointAlongPath(string rootFull, string targetFull)
        {
            if (string.IsNullOrWhiteSpace(rootFull) || string.IsNullOrWhiteSpace(targetFull))
                return true;
            if (IsReparsePoint(rootFull))
                return true;

            string rel = targetFull.Substring(rootFull.Length)
                .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (rel.Length == 0)
                return false;

            string current = rootFull;
            foreach (string part in rel.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, part);
                if (IsReparsePoint(current))
                    return true;
            }
            return false;
        }

        internal static string ResolveSafeContainedPath(string rootFolder, string candidateRelativeOrFullPath)
        {
            if (string.IsNullOrWhiteSpace(rootFolder) || string.IsNullOrWhiteSpace(candidateRelativeOrFullPath))
                return null;
            try
            {
                string rootFull = Path.GetFullPath(rootFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string rootPrefix = rootFull + Path.DirectorySeparatorChar;
                string combined = Path.IsPathRooted(candidateRelativeOrFullPath)
                    ? candidateRelativeOrFullPath
                    : Path.Combine(rootFull, candidateRelativeOrFullPath);
                string full = Path.GetFullPath(combined);
                if (!full.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                    return null;
                if (HasReparsePointAlongPath(rootFull, full))
                    return null;
                return full;
            }
            catch
            {
                return null;
            }
        }

        private static IEnumerable<string> FindProjectFiles(string folder, int depth, string rootPrefix = null)
        {
            if (string.IsNullOrWhiteSpace(folder) || IsReparsePoint(folder))
                yield break;

            string folderFull;
            try { folderFull = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
            catch { yield break; }

            if (string.IsNullOrEmpty(rootPrefix))
                rootPrefix = folderFull + Path.DirectorySeparatorChar;
            else if (!(folderFull + Path.DirectorySeparatorChar).StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                yield break;

            string[] files;
            try { files = Directory.GetFiles(folderFull, "*.rnrproj"); }
            catch { yield break; }
            foreach (string f in files)
            {
                if (IsReparsePoint(f)) continue;
                string fullFile;
                try { fullFile = Path.GetFullPath(f); }
                catch { continue; }
                if (!fullFile.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                yield return fullFile;
            }
            if (depth <= 0) yield break;
            string[] dirs;
            try { dirs = Directory.GetDirectories(folderFull); }
            catch { yield break; }
            foreach (string d in dirs)
            {
                string dirName = Path.GetFileName(d);
                if (string.IsNullOrEmpty(dirName)
                    || dirName.StartsWith(".", StringComparison.Ordinal)
                    || dirName.Equals("bin", StringComparison.OrdinalIgnoreCase)
                    || dirName.Equals("obj", StringComparison.OrdinalIgnoreCase)
                    || dirName.Equals("node_modules", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (IsReparsePoint(d)) continue;
                string childFull;
                try { childFull = Path.GetFullPath(d); }
                catch { continue; }
                if (!(childFull + Path.DirectorySeparatorChar).StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                foreach (string f in FindProjectFiles(childFull, depth - 1, rootPrefix))
                    yield return f;
            }
        }

        public string SelectProjectJson(string projectFile)
        {
            var json = new JavaScriptSerializer();
            if (string.IsNullOrWhiteSpace(projectFile) || !File.Exists(projectFile) || !projectFile.EndsWith(".rnrproj", StringComparison.OrdinalIgnoreCase))
                return json.Serialize(Failure("'" + projectFile + "' is not an existing .rnrproj file. List candidates with xpp_select_project without projectFile."));

            var project = new XppProject(Path.GetFullPath(projectFile), MetaService);
            var model = project.GetProjectsModelInfo();
            if (model == null)
                return json.Serialize(Failure("Project " + project.Caption + " targets model '" + project.ModelName + "', which does not exist in this environment."));

            _projectFile = project.FullName;
            InvalidateCaches();
            if (!string.IsNullOrEmpty(_projectStateFile))
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(_projectStateFile));
                    File.WriteAllText(_projectStateFile, _projectFile, Encoding.UTF8);
                    _lastProjectStateWrite = File.GetLastWriteTimeUtc(_projectStateFile);
                }
                catch (Exception ex) { LogIgnored("Saving the window's active project", ex); }
            }
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ActiveProjectStateFile));
                File.WriteAllText(ActiveProjectStateFile, _projectFile);
            }
            catch (Exception ex) { LogIgnored("Saving the active project", ex); }

            return json.Serialize(new Dictionary<string, object>
            {
                ["success"] = true,
                ["message"] = "Active project: " + project.Caption + " (model " + model.Name + ", " + (IsCustomModel(model.Name) ? "custom" : "NOT custom") + ")\n" + _projectFile,
            });
        }

        // ── Label files ──

        private void DeleteCompanionSkillOrResourceContent(object subProvider, Type providerType, string objectType, string objectName, string modelName)
        {
            try
            {
                var modelInfo = MetaService?.GetModel(modelName);
                if (modelInfo == null || subProvider == null) return;
                var read = FindProviderMethod(providerType, "Read", typeof(string));
                object elem = read?.Invoke(subProvider, new object[] { objectName });
                if (elem == null) return;

                var getKey = FindProviderMethod(providerType, "GetKey", elem.GetType(), typeof(IModelReference));
                string contentPath = getKey?.Invoke(subProvider, new object[] { elem, modelInfo }) as string;

                string safeContentPath = !string.IsNullOrEmpty(contentPath) && !string.IsNullOrEmpty(CustomFolder)
                    ? ResolveSafeContainedPath(CustomFolder, contentPath)
                    : null;

                var deleteContent = FindProviderMethod(providerType, "DeleteContent", elem.GetType(), typeof(IModelReference));
                deleteContent?.Invoke(subProvider, new object[] { elem, modelInfo });

                if (!string.IsNullOrEmpty(safeContentPath))
                {
                    if (File.Exists(safeContentPath) && !IsReparsePoint(safeContentPath))
                        File.Delete(safeContentPath);
                    string parentDir = Path.GetDirectoryName(safeContentPath);
                    string safeParentDir = !string.IsNullOrEmpty(parentDir) && !string.IsNullOrEmpty(CustomFolder)
                        ? ResolveSafeContainedPath(CustomFolder, parentDir)
                        : null;
                    if (!string.IsNullOrEmpty(safeParentDir)
                        && (string.Equals(objectType, "AxSkill", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(objectType, "AxSkillExtension", StringComparison.OrdinalIgnoreCase))
                        && Directory.Exists(safeParentDir)
                        && !IsReparsePoint(safeParentDir)
                        && !Directory.EnumerateFileSystemEntries(safeParentDir).Any())
                    {
                        Directory.Delete(safeParentDir);
                    }
                }
            }
            catch { }
        }

        private string LabelContentPath(string labelFileObjectName)
        {
            if (string.IsNullOrEmpty(CustomFolder) || MetaService == null) return null;
            var labelFile = MetaService.GetLabelFile(labelFileObjectName);
            if (labelFile == null || string.IsNullOrEmpty(labelFile.RelativeUriInModelStore) || Path.IsPathRooted(labelFile.RelativeUriInModelStore))
                return null;
            return ResolveSafeContainedPath(CustomFolder, labelFile.RelativeUriInModelStore);
        }

        private string ResourceContentPath(string resourceName)
        {
            if (string.IsNullOrEmpty(CustomFolder) || MetadataProvider?.Resources == null) return null;
            var res = MetadataProvider.Resources.Read(resourceName);
            if (res == null || string.IsNullOrEmpty(res.RelativeUriInModelStore) || Path.IsPathRooted(res.RelativeUriInModelStore))
                return null;
            return ResolveSafeContainedPath(CustomFolder, res.RelativeUriInModelStore);
        }

        /// <summary>Creates a label file the way Visual Studio does: one AxLabelFile per language and an empty text resource each.</summary>
        private MetaModelResult CreateLabelFile(CreateObjectRequest req, ModelSaveInfo saveInfo)
        {
            string id = req.ObjectName;
            var languages = new List<string>();
            string languageList = null;
            if (req.Properties != null && !req.Properties.TryGetValue("Languages", out languageList))
                req.Properties.TryGetValue("Language", out languageList);
            int underscore = id.IndexOf('_');
            if (underscore > 0)
            {
                if (string.IsNullOrEmpty(languageList)) languageList = id.Substring(underscore + 1);
                id = id.Substring(0, underscore);
            }
            languages.AddRange((languageList ?? "en-US").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()));

            if (!System.Text.RegularExpressions.Regex.IsMatch(id, "^[A-Za-z][A-Za-z0-9]*$"))
                return Fail("Label file ID '" + id + "' must start with a letter and contain only letters and digits.");

            string modelName = ResolveTargetModelName(req.ModelName);
            var model = modelName == null ? null : MetaService.GetModel(modelName);
            if (model == null || !IsCustomModel(model.Name))
                return Fail("Label files can only be created in your own model; '" + (modelName ?? "<unresolved>") + "' is not one. Pass modelName.");
            if (string.IsNullOrEmpty(CustomFolder))
                return Fail("No custom metadata folder in the active configuration.");

            var created = new List<string>();
            foreach (string language in languages)
            {
                string name = id + "_" + language;
                if (MetaService.GetLabelFile(name) != null)
                {
                    created.Add(name + " (already existed)");
                    continue;
                }
                string fileName = id + "." + language + ".label.txt";
                string relative = Path.Combine(model.Module, model.Name, "AxLabelFile", "LabelResources", language, fileName);
                string full = Path.Combine(CustomFolder, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(full));
                if (!File.Exists(full)) File.WriteAllText(full, "", new UTF8Encoding(true));

                MetaService.CreateLabelFile(new AxLabelFile
                {
                    Name = name,
                    LabelFileId = id,
                    Language = language,
                    LabelContentFileName = fileName,
                    RelativeUriInModelStore = relative,
                }, saveInfo);
                created.Add(name);
                TryRouteObjectToProject("AxLabelFile", name, model.Name, isCreate: true, out _);
            }

            return Ok("Created label file " + id + " for " + string.Join(", ", languages) + ": " + string.Join(", ", created)
                + ". Add labels with xpp_create_label (labelFileId '" + id + "'); reference them as @" + id + ":<LabelId>.");
        }

        // ── Menu extensions ──

        private MetaModelResult CreateMenuExtension(CreateObjectRequest req, ModelSaveInfo saveInfo)
        {
            string error = ValidateNewExtension(req, "AxMenu",
                baseName => MetaService.GetMenu(baseName) != null,
                () => MetadataProvider.MenuExtensions.Exists(req.ObjectName));
            if (error != null) return Fail(error);

            var extension = new AxMenuExtension { Name = req.ObjectName };
            string report = ApplyMenuElements(extension, req.MenuElements, out error);
            if (error != null) return Fail(error);

            MetadataProvider.MenuExtensions.Create(extension, saveInfo);
            return Ok("Created AxMenuExtension '" + req.ObjectName + "'." + report);
        }

        private MetaModelResult UpdateMenuExtension(UpdateObjectRequest req)
        {
            var extension = MetadataProvider.MenuExtensions.Read(req.ObjectName);
            if (extension == null) return Fail("AxMenuExtension '" + req.ObjectName + "' not found.");
            var saveInfo = GetExtensionSaveInfo("AxMenuExtension", req.ObjectName, out string error);
            if (saveInfo == null) return Fail(error);
            if (!string.IsNullOrWhiteSpace(req.TypedMetadataJson))
                return Fail("typedMetadata is not supported for AxMenuExtension; pass menuElements (menu items or elementType='SubMenu' with label and nested elements) instead. Nothing was saved.");

            string report = ApplyMenuElements(extension, req.MenuElements, out error);
            if (error != null) return Fail(error);

            MetadataProvider.MenuExtensions.Update(extension, saveInfo);
            return Ok("Updated AxMenuExtension '" + req.ObjectName + "'." + report);
        }

        private static bool IsSubMenuDto(MenuElementDto e) =>
            string.Equals(e.ElementType, "SubMenu", StringComparison.OrdinalIgnoreCase)
            || string.Equals(e.ElementType, "AxMenuElementSubMenu", StringComparison.OrdinalIgnoreCase)
            || (e.Elements != null && e.Elements.Count > 0)
            || (!string.IsNullOrEmpty(e.Label) && string.IsNullOrEmpty(e.MenuItemName) && string.IsNullOrEmpty(e.MenuItemType));

        private static void CollectExtensionSubmenus(AxMenuExtension extension, Dictionary<string, AxMenuElementSubMenu> map)
        {
            void Walk(IEnumerable items, int depth)
            {
                if (items == null || depth > 8) return;
                foreach (object item in items)
                {
                    var sub = item is AxMenuExtensionElement extEl ? extEl.MenuElement as AxMenuElementSubMenu : item as AxMenuElementSubMenu;
                    if (sub == null || string.IsNullOrEmpty(sub.Name)) continue;
                    map[sub.Name] = sub;
                    Walk(sub.Elements, depth + 1);
                }
            }
            Walk(extension.Elements, 0);
        }

        private AxMenuElementMenuItem BuildMenuItemElement(MenuElementDto e, out string type, out string itemName, out string error)
        {
            error = null;
            type = (e.MenuItemType ?? "Display").Trim();
            if (type.StartsWith("MenuItem", StringComparison.OrdinalIgnoreCase)) type = type.Substring(8);
            itemName = string.IsNullOrEmpty(e.MenuItemName) ? e.Name : e.MenuItemName;
            if (!new[] { "Display", "Output", "Action" }.Contains(type, StringComparer.OrdinalIgnoreCase))
            {
                error = "menuElements '" + e.Name + "': menuItemType must be Display, Output or Action.";
                return null;
            }
            if (!ObjectExists("AxMenuItem" + type, itemName))
            {
                error = "menuElements '" + e.Name + "': menu item " + type + " '" + itemName + "' does not exist. Create it first.";
                return null;
            }
            var menuItem = new AxMenuElementMenuItem { Name = e.Name, MenuItemName = itemName };
            ApplyProperties(menuItem, new Dictionary<string, string> { ["MenuItemType"] = type });
            return menuItem;
        }

        private static void RemoveTopLevelElement(AxMenuExtension extension, string name)
        {
            var existing = extension.Elements.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
            if (existing != null) extension.Elements.Remove(existing);
        }

        private static void AddOrReplaceChild(AxMenuElementSubMenu parent, AxMenuElement child)
        {
            var existing = parent.Elements.Cast<AxMenuElement>().FirstOrDefault(x => string.Equals(x.Name, child.Name, StringComparison.OrdinalIgnoreCase));
            if (existing != null) parent.Elements.Remove(existing);
            parent.Elements.Add(child);
        }

        private bool PopulateSubMenuChildren(AxMenuExtension extension, AxMenuElementSubMenu subMenu, List<MenuElementDto> children,
            Dictionary<string, AxMenuElementSubMenu> extSubmenus, StringBuilder report, string indent, out string error)
        {
            error = null;
            if (children == null) return true;
            foreach (var child in children)
            {
                if (IsSubMenuDto(child))
                {
                    var nested = new AxMenuElementSubMenu { Name = child.Name };
                    if (!string.IsNullOrEmpty(child.Label)) nested.Label = child.Label;
                    RemoveTopLevelElement(extension, child.Name);
                    AddOrReplaceChild(subMenu, nested);
                    extSubmenus[nested.Name] = nested;
                    report.Append('\n').Append(indent).Append("- ").Append(child.Name).Append(": SubMenu")
                        .Append(string.IsNullOrEmpty(child.Label) ? "" : " (" + child.Label + ")").Append(" in ").Append(subMenu.Name);
                    if (!PopulateSubMenuChildren(extension, nested, child.Elements, extSubmenus, report, indent + "  ", out error))
                        return false;
                }
                else
                {
                    var menuItem = BuildMenuItemElement(child, out string type, out string itemName, out error);
                    if (menuItem == null) return false;
                    // Moving a previously flat item into a submenu removes its old top-level extension entry.
                    RemoveTopLevelElement(extension, child.Name);
                    AddOrReplaceChild(subMenu, menuItem);
                    report.Append('\n').Append(indent).Append("- ").Append(child.Name).Append(": MenuItem").Append(type).Append(' ').Append(itemName)
                        .Append(" in ").Append(subMenu.Name);
                }
            }
            return true;
        }

        private string ApplyMenuElements(AxMenuExtension extension, List<MenuElementDto> elements, out string error)
        {
            error = null;
            if (elements == null || elements.Count == 0) return "";

            string baseName = extension.Name.Substring(0, extension.Name.IndexOf('.'));
            var menu = MetaService.GetMenu(baseName);
            var submenus = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            CollectSubmenus(menu, submenus, 0);
            var extSubmenus = new Dictionary<string, AxMenuElementSubMenu>(StringComparer.OrdinalIgnoreCase);
            CollectExtensionSubmenus(extension, extSubmenus);

            var report = new StringBuilder("\nMenu elements:");
            foreach (var e in elements)
            {
                AxMenuElementSubMenu parentSubMenu = null;
                bool parentIsExtSubmenu = !string.IsNullOrEmpty(e.Parent) && extSubmenus.TryGetValue(e.Parent, out parentSubMenu);
                if (!string.IsNullOrEmpty(e.Parent) && !submenus.Contains(e.Parent) && !parentIsExtSubmenu)
                {
                    var known = submenus.Concat(extSubmenus.Keys).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(s => s).Take(40);
                    error = "menuElements '" + e.Name + "': submenu '" + e.Parent + "' is not on menu " + baseName
                        + ". Submenus: " + string.Join(", ", known) + ".";
                    return null;
                }

                string position = string.Equals(e.Position, "after", StringComparison.OrdinalIgnoreCase) ? "AfterItem"
                    : string.Equals(e.Position, "begin", StringComparison.OrdinalIgnoreCase) ? "Begin" : "End";

                if (IsSubMenuDto(e))
                {
                    AxMenuElementSubMenu subMenu;
                    if (extSubmenus.TryGetValue(e.Name, out var existingSub))
                        subMenu = existingSub;
                    else
                        subMenu = new AxMenuElementSubMenu { Name = e.Name };
                    if (!string.IsNullOrEmpty(e.Label)) subMenu.Label = e.Label;

                    if (parentIsExtSubmenu)
                    {
                        RemoveTopLevelElement(extension, e.Name);
                        AddOrReplaceChild(parentSubMenu, subMenu);
                        report.Append("\n  - ").Append(e.Name).Append(": SubMenu")
                            .Append(string.IsNullOrEmpty(subMenu.Label) ? "" : " (" + subMenu.Label + ")")
                            .Append(" in ").Append(e.Parent);
                    }
                    else
                    {
                        var element = new AxMenuExtensionElement();
                        element.MenuElement = subMenu;
                        element.Name = e.Name;
                        element.Parent = e.Parent ?? "";
                        element.PreviousSibling = e.PreviousSibling ?? "";
                        ApplyProperties(element, new Dictionary<string, string> { ["PositionType"] = position });
                        RemoveTopLevelElement(extension, e.Name);
                        extension.Elements.Add(element);
                        report.Append("\n  - ").Append(e.Name).Append(": SubMenu")
                            .Append(string.IsNullOrEmpty(subMenu.Label) ? "" : " (" + subMenu.Label + ")")
                            .Append(" in ").Append(string.IsNullOrEmpty(e.Parent) ? baseName : e.Parent).Append(" (").Append(position).Append(')');
                    }
                    extSubmenus[subMenu.Name] = subMenu;
                    if (!PopulateSubMenuChildren(extension, subMenu, e.Elements, extSubmenus, report, "    ", out error))
                        return null;
                    continue;
                }

                var menuItem = BuildMenuItemElement(e, out string type, out string itemName, out error);
                if (menuItem == null) return null;

                if (parentIsExtSubmenu)
                {
                    RemoveTopLevelElement(extension, e.Name);
                    AddOrReplaceChild(parentSubMenu, menuItem);
                    report.Append("\n  - ").Append(e.Name).Append(": MenuItem").Append(type).Append(' ').Append(itemName)
                        .Append(" in ").Append(e.Parent);
                    continue;
                }

                var extElement = new AxMenuExtensionElement();
                // Name forwards to MenuElement, so the element must be set first.
                extElement.MenuElement = menuItem;
                extElement.Name = e.Name;
                extElement.Parent = e.Parent ?? "";
                extElement.PreviousSibling = e.PreviousSibling ?? "";
                ApplyProperties(extElement, new Dictionary<string, string> { ["PositionType"] = position });

                RemoveTopLevelElement(extension, e.Name);
                extension.Elements.Add(extElement);
                report.Append("\n  - ").Append(e.Name).Append(": MenuItem").Append(type).Append(' ').Append(itemName)
                    .Append(" in ").Append(string.IsNullOrEmpty(e.Parent) ? baseName : e.Parent).Append(" (").Append(position).Append(')');
            }
            return report.ToString();
        }

        private static void CollectSubmenus(object node, HashSet<string> names, int depth)
        {
            if (node == null || depth > 8) return;
            if (!(node.GetType().GetProperty("Elements")?.GetValue(node) is IEnumerable children)) return;
            foreach (object child in children)
            {
                if (child == null) continue;
                if (child.GetType().Name.Contains("SubMenu") || child.GetType().Name.Contains("MenuReference"))
                {
                    if (child.GetType().GetProperty("Name")?.GetValue(child) is string name) names.Add(name);
                    CollectSubmenus(child, names, depth + 1);
                }
            }
        }

        // ── Relations ──

        /// <summary>Checks that related tables and both sides of every constraint exist (the compiler would reject them otherwise).</summary>
        private string ValidateRelations(string tableName, IEnumerable<FieldDto> newFields, List<RelationDto> relations)
        {
            if (relations == null || relations.Count == 0) return null;
            var errors = new List<string>();
            var added = new HashSet<string>((newFields ?? Enumerable.Empty<FieldDto>()).Select(f => f.Name), StringComparer.OrdinalIgnoreCase);
            foreach (var relation in relations)
            {
                if (string.IsNullOrEmpty(relation.RelatedTable) || MetaService.GetTable(relation.RelatedTable) == null)
                {
                    errors.Add("Relation '" + relation.Name + "': related table '" + relation.RelatedTable + "' does not exist.");
                    continue;
                }
                foreach (var c in relation.Constraints ?? new List<RelationConstraintDto>())
                {
                    if (!string.IsNullOrEmpty(c.Field) && !added.Contains(c.Field) && !TableHasField(tableName, c.Field))
                        errors.Add("Relation '" + relation.Name + "': field '" + c.Field + "' is not on " + tableName + " (or its extensions, or this request's fields).");
                    if (!string.IsNullOrEmpty(c.RelatedField) && !TableHasField(relation.RelatedTable, c.RelatedField))
                        errors.Add("Relation '" + relation.Name + "': field '" + c.RelatedField + "' is not on " + relation.RelatedTable + ".");
                }
            }
            return errors.Count == 0 ? null : "Nothing was saved:\n  - " + string.Join("\n  - ", errors);
        }

        private bool TableHasField(string tableName, string fieldName)
        {
            if (SystemFields.Contains(fieldName, StringComparer.OrdinalIgnoreCase)) return true;
            var table = MetaService.GetTable(tableName);
            if (table == null) return false;
            if (table.Fields.Any(f => string.Equals(f.Name, fieldName, StringComparison.OrdinalIgnoreCase))) return true;
            foreach (string extension in NamesForType("AxTableExtension") ?? Enumerable.Empty<string>())
            {
                if (!extension.StartsWith(tableName + ".", StringComparison.OrdinalIgnoreCase)) continue;
                var ext = MetaService.GetTableExtension(extension);
                if (ext?.Fields.Any(f => string.Equals(f.Name, fieldName, StringComparison.OrdinalIgnoreCase)) == true) return true;
            }
            // Tables that inherit (SupportInheritance) carry the base table's fields.
            return !string.IsNullOrEmpty(table.Extends) && TableHasField(table.Extends, fieldName);
        }

        // ── Model descriptor ──

        internal static long? DescriptorModelId(ModelInfo model)
        {
            var config = DynamicsConfigurationReader.ReadActiveConfiguration();
            foreach (string root in config.MetadataRoots())
            {
                string descriptor = Path.Combine(root, model.Module ?? model.Name, "Descriptor", model.Name + ".xml");
                if (!File.Exists(descriptor)) continue;
                try
                {
                    var id = System.Xml.Linq.XDocument.Load(descriptor).Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "Id");
                    if (id != null && long.TryParse(id.Value, out long value)) return value;
                }
                catch (Exception ex) { LogIgnored("Reading model descriptor " + descriptor, ex); }
            }
            return null;
        }
    }
}
