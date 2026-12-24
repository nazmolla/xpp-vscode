using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.Serialization;
using System.Xml;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;

namespace XppVsCode.Server.Host.TaskRecording
{
    /// <summary>A test class generated from a task recording, before it is saved (Visual Studio's ScopeCodeGenerator).</summary>
    public interface IGeneratedTestClass
    {
        /// <summary>The recording's name as recorded.</summary>
        string RecordingName { get; }
        /// <summary>The class name: the sanitized recording name, or the name set here.</summary>
        string TestName { get; set; }
        /// <summary>False when a class of that name exists (and was not merged).</summary>
        bool Validate();
        /// <summary>After a failed <see cref="Validate"/>: the existing class was generated from a recording (SysCodeGenAttribute).</summary>
        bool AllowMerge { get; }
        /// <summary>Keeps the existing class's own methods and attributes and replaces the generated ones.</summary>
        void Merge();
        /// <summary>The classes to save, with declaration and method sources.</summary>
        IReadOnlyList<AxClass> Classes();
    }

    /// <summary>Generates an X++ SysTest class from a task recording.</summary>
    public interface ITestCodeGenerator
    {
        IGeneratedTestClass Generate(IMetadataProvider provider, string recordingPath, byte[] recordingXml, string modelName, string company);
    }

    /// <summary>Microsoft's generator (MS.Dynamics.TestTools.TaskRecording.XppCodeGenerator, installed with the platform in
    /// PackagesLocalDirectory\bin), loaded at run time and driven headless: the helpers get F&O Studio's metadata provider, and the
    /// recording is deserialized here, so the code paths that need Visual Studio's metadata service (the one-argument constructors
    /// and WriteMetadata) are never called.</summary>
    public sealed class TaskRecorderCodeGenerator : ITestCodeGenerator
    {
        internal const string GeneratorAssembly = "MS.Dynamics.TestTools.TaskRecording.XppCodeGenerator";
        internal const string RecordingAssembly = "Microsoft.Dynamics.Client.ServerForm";
        private const string GeneratorNamespace = "MS.Dynamics.TestTools.TaskRecording.XppCodeGenerator.";
        private const string RecordingNamespace = "Microsoft.Dynamics.Client.ServerForm.TaskRecording.";

        private readonly Func<string> _binDirectory;
        private readonly object _gate = new object();
        private Types _types;

        public TaskRecorderCodeGenerator(Func<string> binDirectory)
        {
            _binDirectory = binDirectory ?? throw new ArgumentNullException(nameof(binDirectory));
        }

        private sealed class Types
        {
            public Type Generator, MetadataHelper, FormHelper, ControlHelper, Recording;
            public MethodInfo Deserialize;
        }

        private Types Load()
        {
            lock (_gate)
            {
                if (_types != null) return _types;
                string bin = _binDirectory();
                Assembly Open(string name)
                {
                    string file = string.IsNullOrEmpty(bin) ? null : Path.Combine(bin, name + ".dll");
                    if (file == null || !File.Exists(file))
                        throw new InvalidOperationException("Import Task Recording needs " + name + ".dll from the platform (PackagesLocalDirectory\\bin), which was not found in "
                            + (bin ?? "(no FrameworkDirectory)") + ".");
                    return Assembly.LoadFrom(file);
                }
                var generator = Open(GeneratorAssembly);
                var recording = Open(RecordingAssembly);
                Type Get(Assembly a, string name) => a.GetType(name, throwOnError: false)
                    ?? throw new InvalidOperationException(name + " is missing from " + a.GetName().Name + " (this platform version is not supported).");
                var serializer = Get(recording, RecordingNamespace + "TaskRecorderXmlSerializer");
                var types = new Types
                {
                    Generator = Get(generator, GeneratorNamespace + "ScopeCodeGenerator"),
                    MetadataHelper = Get(generator, GeneratorNamespace + "MetadataHelper"),
                    FormHelper = Get(generator, GeneratorNamespace + "FormAdaptorHelper"),
                    ControlHelper = Get(generator, GeneratorNamespace + "ControlAdaptorHelper"),
                    Recording = Get(recording, RecordingNamespace + "Recording"),
                };
                // Deserialize<Recording>(Stream, knownTypes): what Visual Studio's add-in reads the file with (no post-processing).
                types.Deserialize = serializer.GetMethods(BindingFlags.Public | BindingFlags.Static)
                    .FirstOrDefault(m => m.Name == "Deserialize" && m.IsGenericMethodDefinition && m.GetParameters().Length == 2
                        && m.GetParameters()[0].ParameterType == typeof(Stream))
                    ?.MakeGenericMethod(types.Recording)
                    ?? throw new InvalidOperationException("TaskRecorderXmlSerializer.Deserialize<T>(Stream) is missing (this platform version is not supported).");
                return _types = types;
            }
        }

        public IGeneratedTestClass Generate(IMetadataProvider provider, string recordingPath, byte[] recordingXml, string modelName, string company)
        {
            if (provider == null) throw new ArgumentNullException(nameof(provider));
            if (recordingXml == null) throw new ArgumentNullException(nameof(recordingXml));
            var types = Load();

            object recording;
            try
            {
                using (var stream = new MemoryStream(recordingXml, writable: false))
                    recording = Invoke(() => types.Deserialize.Invoke(null, new object[] { stream, null }));
            }
            catch (Exception ex) when (ex is SerializationException || ex is XmlException)
            {
                throw new InvalidDataException("Not a task recording (developer recording XML): " + ex.Message);
            }
            if (recording == null)
                throw new InvalidDataException("Not a task recording (developer recording XML).");

            object metadataHelper = Activator.CreateInstance(types.MetadataHelper, provider);
            object formHelper = Activator.CreateInstance(types.FormHelper, metadataHelper);
            object controlHelper = Invoke(() => Activator.CreateInstance(types.ControlHelper, metadataHelper));
            var constructor = types.Generator.GetConstructors().FirstOrDefault(c => c.GetParameters().Length == 4)
                ?? throw new InvalidOperationException("ScopeCodeGenerator has no constructor that takes the metadata helpers (this platform version is not supported).");
            object generator = Invoke(() => constructor.Invoke(new[] { recordingPath, formHelper, controlHelper, metadataHelper }));
            // That constructor leaves the recording to the caller: the other ones read it through Visual Studio's metadata service.
            // The setter is private to the base class, so it is reached through the declaring type.
            var recordingProperty = types.Generator.GetProperty("Recording");
            recordingProperty.DeclaringType.GetProperty("Recording").GetSetMethod(nonPublic: true).Invoke(generator, new[] { recording });
            var generate = types.Generator.GetMethod("GenerateCode", new[] { typeof(string), typeof(string) });
            Invoke(() => generate.Invoke(generator, new object[] { modelName, string.IsNullOrWhiteSpace(company) ? "USMF" : company.Trim() }));
            var toolsAssemblies = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetName().Name)
                .Where(n => n.StartsWith("Microsoft.Dynamics.Framework.Tools.", StringComparison.OrdinalIgnoreCase)).ToList();
            Log.Write("Task recording generator: Visual Studio assemblies loaded: " + (toolsAssemblies.Count == 0 ? "none" : string.Join(", ", toolsAssemblies)) + ".");
            string recordingName = types.Recording.GetProperty("Name")?.GetValue(recording) as string;
            return new GeneratedTestClass(generator, recordingName);
        }

        // Reflection wraps what the generator throws; callers see the original exception.
        private static object Invoke(Func<object> call)
        {
            try { return call(); }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }

        private sealed class GeneratedTestClass : IGeneratedTestClass
        {
            private readonly object _generator;
            private readonly Type _type;

            public GeneratedTestClass(object generator, string recordingName)
            {
                _generator = generator;
                _type = generator.GetType();
                RecordingName = recordingName;
            }

            public string RecordingName { get; }

            public string TestName
            {
                get => (string)Invoke(() => _type.GetProperty("TestName").GetValue(_generator));
                set => Invoke(() => { _type.GetProperty("TestName").SetValue(_generator, value); return null; });
            }

            public bool AllowMerge => (bool)_type.GetProperty("AllowMerge").GetValue(_generator);

            public bool Validate() => (bool)Invoke(() => _type.GetMethod("Validate", Type.EmptyTypes).Invoke(_generator, null));

            public void Merge() => Invoke(() => _type.GetMethod("Merge", Type.EmptyTypes).Invoke(_generator, null));

            public IReadOnlyList<AxClass> Classes() =>
                ((IEnumerable)Invoke(() => _type.GetMethod("GetMetadata", Type.EmptyTypes).Invoke(_generator, null))).Cast<AxClass>().ToList();
        }
    }
}
