using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Service;
using XppVsCode.Server.Host.TaskRecording;
using static XppVsCode.Server.MetaModel.MetaModelBridge;

namespace XppVsCode.Server.MetaModel
{
    /// <summary>Dynamics 365 > Import Task Recording: a SysTest class generated from a Task Recorder developer recording (.xml)
    /// or an RSAT/LCS package (.axtr) with Microsoft's generator, saved through the metadata API in a custom model.</summary>
    internal sealed class TaskRecordingImportService : ITaskRecordingImport
    {
        private static readonly Regex ClassName = new Regex(@"^[A-Za-z][A-Za-z0-9_]{0,80}$");
        private const int MaxRenameAttempts = 99;

        private readonly IMetadataCore _core;
        private readonly IProjectService _projects;
        private readonly IWritePolicy _policy;
        private readonly ITaskRecordingSource _source;
        private readonly ITestCodeGenerator _generator;
        private readonly IPackageReferenceCheck _references;

        public TaskRecordingImportService(IMetadataCore core, IProjectService projects, IWritePolicy policy, ITaskRecordingSource source,
            ITestCodeGenerator generator, IPackageReferenceCheck references)
        {
            _core = core ?? throw new ArgumentNullException(nameof(core));
            _projects = projects ?? throw new ArgumentNullException(nameof(projects));
            _policy = policy ?? throw new ArgumentNullException(nameof(policy));
            _source = source ?? throw new ArgumentNullException(nameof(source));
            _generator = generator ?? throw new ArgumentNullException(nameof(generator));
            _references = references ?? throw new ArgumentNullException(nameof(references));
        }

        public string InspectJson(string recordingPath, string modelName, string company, string className)
        {
            var json = new JavaScriptSerializer();
            if (!TryGenerate(recordingPath, modelName, company, className, out string model, out var generated, out string error))
                return json.Serialize(Failure(error));
            string name = generated.TestName;
            bool exists = !generated.Validate();
            string clash = exists ? null : OtherElementNamed(name);
            var result = new Dictionary<string, object>
            {
                ["success"] = true,
                ["recordingName"] = generated.RecordingName ?? "",
                ["className"] = name,
                ["modelName"] = model,
                ["exists"] = exists,
            };
            if (exists)
            {
                result["existingModel"] = _core.ObjectModelName("AxClass", name) ?? "";
                result["allowMerge"] = generated.AllowMerge;
            }
            if (exists || clash != null)
                result["suggestedName"] = UniqueName(name) ?? "";
            if (clash != null)
                result["nameTakenBy"] = clash;
            result["message"] = exists
                ? "Class " + name + " already exists (model " + result["existingModel"] + ")" + (generated.AllowMerge ? "; it was generated from a task recording and can be merged." : "; it was not generated from a task recording, so pick another name.")
                : clash != null ? clash + " '" + name + "' exists, and a class can't have the same name: pick another name."
                : "Generates SysTest class " + name + " in model " + model + ".";
            return json.Serialize(result);
        }

        public string ImportJson(string recordingPath, string modelName, string company, string className, string onConflict)
        {
            var json = new JavaScriptSerializer();
            string mode = string.IsNullOrWhiteSpace(onConflict) ? "cancel" : onConflict.Trim().ToLowerInvariant();
            if (mode != "cancel" && mode != "merge" && mode != "rename")
                return json.Serialize(Failure("onConflict must be cancel, merge or rename."));
            if (!TryGenerate(recordingPath, modelName, company, className, out string model, out var generated, out string error))
                return json.Serialize(Failure(error));

            string name = generated.TestName;
            bool merged = false;
            string renamedFrom = null;
            if (!generated.Validate())
            {
                string existingModel = _core.ObjectModelName("AxClass", name) ?? "";
                if (mode == "cancel")
                {
                    var conflict = Failure("Class " + name + " already exists (model " + existingModel + "). Nothing was changed. "
                        + (generated.AllowMerge ? "It was generated from a task recording: import again with onConflict merge, or rename." : "It was not generated from a task recording: import again with onConflict rename or another className."));
                    conflict["conflict"] = true;
                    conflict["className"] = name;
                    conflict["existingModel"] = existingModel;
                    conflict["allowMerge"] = generated.AllowMerge;
                    conflict["suggestedName"] = UniqueName(name) ?? "";
                    return json.Serialize(conflict);
                }
                if (mode == "merge")
                {
                    if (!generated.AllowMerge)
                        return json.Serialize(Failure("Class " + name + " (model " + existingModel + ") was not generated from a task recording (no SysCodeGenAttribute), so it can't be merged. Use onConflict rename or another className."));
                    string denial = _policy.EditDenial("AxClass", name);
                    if (denial != null)
                        return json.Serialize(Failure(denial));
                    generated.Merge();
                    merged = true;
                    // The merged class stays where it is.
                    model = existingModel;
                }
                else
                {
                    string unique = UniqueName(name);
                    if (unique == null)
                        return json.Serialize(Failure("No free name like " + name + "2 .. " + name + MaxRenameAttempts + ": pass className."));
                    renamedFrom = name;
                    generated.TestName = unique;
                    name = generated.TestName;
                    if (!generated.Validate())
                        return json.Serialize(Failure("Class " + name + " already exists. Pass another className."));
                }
            }

            var info = _core.MetaService.GetModel(model);
            if (info == null)
                return json.Serialize(Failure("Model '" + model + "' not found."));
            // X++ classes share their names with tables, views and the other types.
            string clash = merged ? null : OtherElementNamed(name);
            if (clash != null)
            {
                if (mode != "rename")
                    return json.Serialize(Failure(clash + " '" + name + "' exists, and a class can't have the same name. Nothing was changed. Pass another className or onConflict rename."));
                string unique = UniqueName(name);
                if (unique == null)
                    return json.Serialize(Failure("No free name like " + name + "2 .. " + name + MaxRenameAttempts + ": pass className."));
                renamedFrom = renamedFrom ?? name;
                generated.TestName = unique;
                name = generated.TestName;
            }
            var saveInfo = new ModelSaveInfo { Id = info.Id, Layer = info.Layer };
            var classes = generated.Classes();
            var saved = new List<Dictionary<string, object>>();
            foreach (var cls in classes)
            {
                bool update = merged && _core.MetadataProvider.Classes.Exists(cls.Name);
                if (update) _core.MetaService.UpdateClass(cls, saveInfo);
                else _core.MetaService.CreateClass(cls, saveInfo);
                saved.Add(new Dictionary<string, object>
                {
                    ["name"] = cls.Name,
                    ["methods"] = cls.Methods?.Select(m => m.Name).Take(100).ToList() ?? new List<string>(),
                    ["action"] = update ? "merged" : "created",
                });
            }
            _core.ResetHost();
            _core.InvalidateCaches();

            var projectMessages = new List<string>();
            foreach (var cls in classes)
            {
                var added = _projects.AddToProject("AxClass", cls.Name);
                if (!string.IsNullOrWhiteSpace(added?.Message)) projectMessages.Add(added.Message.Trim());
            }

            var references = _references.Check(model, classes);
            var names = string.Join(", ", classes.Select(c => c.Name));
            string message = (merged ? "Merged the recording into " : "Created SysTest class ") + names + " in model " + model + "."
                + (renamedFrom != null ? " (" + renamedFrom + " already exists.)" : "")
                + (references.Missing.Count > 0
                    ? " Model " + model + " doesn't reference " + string.Join(", ", references.Missing) + ": add these package references (Update Model Parameters, or update_model) before building."
                    : "")
                + " Build the model, deploy, then run the test (Test Explorer / xpp_run_tests).";
            return json.Serialize(new Dictionary<string, object>
            {
                ["success"] = true,
                ["message"] = message,
                ["modelName"] = model,
                ["classes"] = saved,
                ["merged"] = merged,
                ["renamedFrom"] = renamedFrom ?? "",
                ["project"] = string.Join("\n", projectMessages),
                ["requiredPackages"] = references.Required.Take(50).ToList(),
                ["missingReferences"] = references.Missing.Take(50).ToList(),
            });
        }

        private bool TryGenerate(string recordingPath, string modelName, string company, string className, out string model, out IGeneratedTestClass generated, out string error)
        {
            generated = null;
            error = null;
            model = string.IsNullOrWhiteSpace(modelName) ? _core.ActiveProject?.ModelName : modelName.Trim();
            if (string.IsNullOrEmpty(model))
            {
                error = "No target model: pass modelName (one of your models) or select a project.";
                return false;
            }
            var info = _core.MetaService.GetModel(model);
            if (info == null)
            {
                error = "Model '" + model + "' not found.";
                return false;
            }
            model = info.Name;
            if (!_core.IsCustomModel(model))
            {
                error = "Model '" + model + "' is not one of your custom models. Generate the test in your own model.";
                return false;
            }
            if (!string.IsNullOrWhiteSpace(className) && !ClassName.IsMatch(className.Trim()))
            {
                error = "'" + className + "' is not a valid class name (a letter, then letters, digits or underscores; at most 81 characters).";
                return false;
            }
            if (!string.IsNullOrWhiteSpace(company) && !Regex.IsMatch(company.Trim(), @"^[A-Za-z0-9_]{1,8}$"))
            {
                error = "'" + company + "' is not a company ID (e.g. USMF).";
                return false;
            }

            try
            {
                byte[] xml = _source.ReadRecordingXml(recordingPath);
                generated = _generator.Generate(_core.MetadataProvider, Path.GetFullPath(recordingPath), xml, model, company);
            }
            catch (InvalidDataException ex)
            {
                error = ex.Message;
                return false;
            }
            if (!string.IsNullOrWhiteSpace(className))
                generated.TestName = className.Trim();
            if (string.IsNullOrEmpty(generated.TestName))
            {
                error = "The recording has no name to name the class after: pass className.";
                return false;
            }
            return true;
        }

        private static readonly string[] NameSharingTypes = { "AxTable", "AxView", "AxMap", "AxDataEntityView", "AxEdt", "AxEnum" };

        /// <summary>The type of a non-class element with this name, or null.</summary>
        private string OtherElementNamed(string name) => NameSharingTypes.FirstOrDefault(type => _core.ObjectModelName(type, name) != null);

        private string UniqueName(string name)
        {
            for (int i = 2; i <= MaxRenameAttempts; i++)
            {
                string candidate = name + i;
                if (candidate.Length <= 81 && !_core.MetadataProvider.Classes.Exists(candidate) && OtherElementNamed(candidate) == null)
                    return candidate;
            }
            return null;
        }
    }
}
