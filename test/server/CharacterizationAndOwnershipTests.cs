using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.Remoting.Messaging;
using System.Runtime.Remoting.Proxies;
using System.Web.Script.Serialization;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using Microsoft.Dynamics.AX.Metadata.Service;
using XppVsCode.Server.Analysis;
using XppVsCode.Server.Host;
using XppVsCode.Server.MetaModel;
using XppVsCode.Server.Ownership;
using Xunit;

namespace XppVsCode.Server.Tests
{
    /// <summary>
    /// In-memory metadata double for ownership, code-extension, and MetaModelBridge characterization tests.
    /// Uses RealProxy over IMetaModelService and IMetadataProvider so zero disk I/O or real metadata folders are touched,
    /// and avoids referencing types from unreferenced transitive assemblies directly in test signatures.
    /// </summary>
    internal sealed class FakeMetadataWorld : IMetadataCore
    {
        private int _nextModelId = 1000;

        public Dictionary<string, ModelInfo> Models { get; } = new Dictionary<string, ModelInfo>(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> CustomModels { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> ElementOwners { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, AxClass> Classes { get; } = new Dictionary<string, AxClass>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, AxTable> Tables { get; } = new Dictionary<string, AxTable>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, AxTableExtension> TableExtensions { get; } = new Dictionary<string, AxTableExtension>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, AxForm> Forms { get; } = new Dictionary<string, AxForm>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, AxFormExtension> FormExtensions { get; } = new Dictionary<string, AxFormExtension>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, AxView> Views { get; } = new Dictionary<string, AxView>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, object> ViewExtensions { get; } = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, AxMap> Maps { get; } = new Dictionary<string, AxMap>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, AxQuery> Queries { get; } = new Dictionary<string, AxQuery>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, AxDataEntityView> Entities { get; } = new Dictionary<string, AxDataEntityView>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, AxDataEntityViewExtension> EntityExtensions { get; } = new Dictionary<string, AxDataEntityViewExtension>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, AxEnum> Enums { get; } = new Dictionary<string, AxEnum>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, AxEnumExtension> EnumExtensions { get; } = new Dictionary<string, AxEnumExtension>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, AxEdt> Edts { get; } = new Dictionary<string, AxEdt>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, AxSecurityPrivilege> Privileges { get; } = new Dictionary<string, AxSecurityPrivilege>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, AxSecurityDuty> Duties { get; } = new Dictionary<string, AxSecurityDuty>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, AxSecurityRole> Roles { get; } = new Dictionary<string, AxSecurityRole>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, AxMenuItemDisplay> DisplayMenuItems { get; } = new Dictionary<string, AxMenuItemDisplay>(StringComparer.OrdinalIgnoreCase);
        public List<AxEdt> CreatedEdts { get; } = new List<AxEdt>();

        public IMetaModelService MetaService { get; }
        public IMetadataProvider MetadataProvider { get; }
        public XppProject ActiveProject => null;

        public FakeMetadataWorld()
        {
            MetaService = ServiceProxy.Create<IMetaModelService>(InvokeMetaService);
            MetadataProvider = ServiceProxy.Create<IMetadataProvider>(InvokeMetadataProvider);
        }

        public ModelInfo AddModel(
            string name,
            string module = null,
            bool isCustom = true,
            bool locked = false,
            string customization = "Allow",
            string description = null,
            IEnumerable<string> moduleReferences = null,
            IEnumerable<string> internalsVisibleTo = null,
            int layer = 10)
        {
            var info = new ModelInfo
            {
                Id = _nextModelId++,
                Name = name,
                DisplayName = name,
                Module = module ?? name,
                Layer = layer,
                Locked = locked,
                Description = description ?? "",
                ModuleReferences = (moduleReferences ?? Enumerable.Empty<string>()).ToList(),
                InternalsVisibleTo = (internalsVisibleTo ?? Enumerable.Empty<string>()).ToList(),
            };
            MetadataReflection.SetEnum(info, "Customization", customization);
            Models[name] = info;
            if (isCustom)
                CustomModels.Add(name);
            return info;
        }

        public void RegisterOwner(string objectType, string objectName, string modelName)
        {
            ElementOwners[objectType + ":" + objectName] = modelName;
        }

        public AxClass AddClass(string name, string ownerModel, string declaration = null, bool isInterface = false, string extendsClass = null, params AxMethod[] methods)
        {
            var cls = new AxClass
            {
                Name = name,
                Declaration = declaration ?? ("public class " + name + "\n{\n}"),
                IsInterface = isInterface,
                Extends = extendsClass,
            };
            MetadataReflection.AddItems(cls, "Methods", methods);
            Classes[name] = cls;
            RegisterOwner("AxClass", name, ownerModel);
            return cls;
        }

        public AxTable AddTable(string name, string ownerModel, string extendsTable = null, params AxTableField[] fields)
        {
            var table = new AxTable { Name = name, Extends = extendsTable };
            MetadataReflection.AddItems(table, "Fields", fields);
            Tables[name] = table;
            RegisterOwner("AxTable", name, ownerModel);
            return table;
        }

        public AxTableExtension AddTableExtension(string name, string ownerModel, params AxTableField[] fields)
        {
            var ext = new AxTableExtension { Name = name };
            MetadataReflection.AddItems(ext, "Fields", fields);
            TableExtensions[name] = ext;
            RegisterOwner("AxTableExtension", name, ownerModel);
            return ext;
        }

        public AxForm AddForm(string name, string ownerModel, IEnumerable<AxFormDataSourceRoot> dataSources = null, IEnumerable<AxFormControl> controls = null, IEnumerable<AxMethod> methods = null)
        {
            var form = new AxForm { Name = name };
            if (dataSources != null)
                MetadataReflection.AddItems(form, "DataSources", dataSources.Cast<object>().ToArray());
            if (controls != null)
                MetadataReflection.AddItems(form.Design, "Controls", controls.Cast<object>().ToArray());
            if (methods != null)
                MetadataReflection.AddItems(form, "Methods", methods.Cast<object>().ToArray());
            Forms[name] = form;
            RegisterOwner("AxForm", name, ownerModel);
            return form;
        }

        public AxEnum AddEnum(string name, string ownerModel, bool isExtensible = true, params string[] valueNames)
        {
            var axEnum = new AxEnum { Name = name, IsExtensible = isExtensible };
            int idx = 0;
            foreach (string v in valueNames ?? Array.Empty<string>())
                MetadataReflection.AddItems(axEnum, "EnumValues", new AxEnumValue { Name = v, Value = idx++ });
            Enums[name] = axEnum;
            RegisterOwner("AxEnum", name, ownerModel);
            return axEnum;
        }

        public AxDataEntityView AddDataEntity(string name, string ownerModel, string stagingTable = null, params AxQuerySimpleRootDataSource[] dataSources)
        {
            var entity = new AxDataEntityView { Name = name, DataManagementStagingTable = stagingTable };
            if (entity.ViewMetadata == null)
                entity.ViewMetadata = new AxQuerySimple { Name = name };
            MetadataReflection.AddItems(entity.ViewMetadata, "DataSources", dataSources.Cast<object>().ToArray());
            Entities[name] = entity;
            RegisterOwner("AxDataEntityView", name, ownerModel);
            return entity;
        }

        public bool IsCustomModel(string modelName) =>
            !string.IsNullOrWhiteSpace(modelName) && CustomModels.Contains(modelName.Trim());

        public string ObjectModelName(string objectType, string objectName) =>
            ElementOwners.TryGetValue(objectType + ":" + objectName, out string model) ? model : null;

        public Dictionary<string, AxTableField> EffectiveTableFields(string tableName)
        {
            if (!Tables.TryGetValue(tableName ?? "", out var tbl))
                return null;
            var map = new Dictionary<string, AxTableField>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in MetadataReflection.GetItems<AxTableField>(tbl, "Fields"))
                map[f.Name] = f;
            foreach (var kv in TableExtensions.Where(k => k.Key.StartsWith(tableName + ".", StringComparison.OrdinalIgnoreCase)))
                foreach (var f in MetadataReflection.GetItems<AxTableField>(kv.Value, "Fields"))
                    map[f.Name] = f;
            return map;
        }

        public string ResolveLabel(string value) => value;
        public void ResetHost() { }
        public void InvalidateCaches() { }

        public MetaModelBridge CreateBridge()
        {
            var host = new MetadataHost(new DynamicsMetadataConfig { CustomMetadataFolder = @"C:\FakeCustomStore" });
            typeof(MetadataHost).GetField("_metaService", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(host, MetaService);
            typeof(MetadataHost).GetField("_provider", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(host, MetadataProvider);
            return new MetaModelBridge(host, new LabelStore(new DynamicsMetadataConfig()), new XppVsCode.Server.ElementTypes.Handlers.SecurityAndConfig.SecurityGrantPolicy(), new XppVsCode.Server.ElementTypes.Handlers.DataModel.QueryJoinRules(),
                new XppVsCode.Server.ElementTypes.Handlers.UserInterface.FormFieldRules(), projectFile: null);
        }

        private object InvokeMetaService(System.Reflection.MethodInfo method, object[] args)
        {
            string arg0 = args != null && args.Length > 0 ? args[0] as string : null;
            switch (method.Name)
            {
                case "GetModel":
                    return arg0 != null && Models.TryGetValue(arg0, out var m) ? m : null;
                case "GetModels":
                    var col = new ModelInfoCollection();
                    foreach (var item in Models.Values) col.Add(item);
                    return col;
                case "GetModelNames":
                    return (IList<string>)Models.Keys.ToList();
                case "GetClass":
                    return arg0 != null && Classes.TryGetValue(arg0, out var cls) ? cls : null;
                case "GetTable":
                    return arg0 != null && Tables.TryGetValue(arg0, out var tbl) ? tbl : null;
                case "GetTableExtension":
                    return arg0 != null && TableExtensions.TryGetValue(arg0, out var tex) ? tex : null;
                case "GetTableExtensionNames":
                    return (IList<string>)TableExtensions.Keys.ToList();
                case "GetForm":
                    return arg0 != null && Forms.TryGetValue(arg0, out var frm) ? frm : null;
                case "GetFormExtension":
                    return arg0 != null && FormExtensions.TryGetValue(arg0, out var fex) ? fex : null;
                case "GetView":
                    return arg0 != null && Views.TryGetValue(arg0, out var vw) ? vw : null;
                case "GetMap":
                    return arg0 != null && Maps.TryGetValue(arg0, out var mp) ? mp : null;
                case "GetQuery":
                    return arg0 != null && Queries.TryGetValue(arg0, out var q) ? q : null;
                case "GetDataEntityView":
                    return arg0 != null && Entities.TryGetValue(arg0, out var de) ? de : null;
                case "GetEnum":
                    return arg0 != null && Enums.TryGetValue(arg0, out var en) ? en : null;
                case "GetEnumExtension":
                    return arg0 != null && EnumExtensions.TryGetValue(arg0, out var eex) ? eex : null;
                case "GetExtendedDataType":
                    return arg0 != null && Edts.TryGetValue(arg0, out var edt) ? edt : null;
                case "CreateExtendedDataType":
                    if (args != null && args.Length > 0 && args[0] is AxEdt created)
                    {
                        CreatedEdts.Add(created);
                        Edts[created.Name] = created;
                    }
                    return null;
                case "GetSecurityPrivilege":
                    return arg0 != null && Privileges.TryGetValue(arg0, out var priv) ? priv : null;
                case "GetSecurityDuty":
                    return arg0 != null && Duties.TryGetValue(arg0, out var duty) ? duty : null;
                case "GetSecurityRole":
                    return arg0 != null && Roles.TryGetValue(arg0, out var role) ? role : null;
                case "GetMenuItemDisplay":
                    return arg0 != null && DisplayMenuItems.TryGetValue(arg0, out var mid) ? mid : null;
                default:
                    if (typeof(IList<string>).IsAssignableFrom(method.ReturnType))
                        return (IList<string>)new List<string>();
                    return method.ReturnType.IsValueType ? Activator.CreateInstance(method.ReturnType) : null;
            }
        }

        private object InvokeMetadataProvider(System.Reflection.MethodInfo method, object[] args)
        {
            switch (method.Name)
            {
                case "get_TableExtensions":
                    return MakeSubProvider(method.ReturnType, TableExtensions);
                case "get_FormExtensions":
                    return MakeSubProvider(method.ReturnType, FormExtensions);
                case "get_DataEntityViewExtensions":
                    return MakeSubProvider(method.ReturnType, EntityExtensions);
                case "get_ViewExtensions":
                    return MakeUntypedSubProvider(method.ReturnType, ViewExtensions);
                case "get_EnumExtensions":
                    return MakeSubProvider(method.ReturnType, EnumExtensions);
                case "get_Edts":
                    return MakeSubProvider(method.ReturnType, Edts);
                case "get_Tables":
                    return MakeSubProvider(method.ReturnType, Tables);
                default:
                    return method.ReturnType.IsInterface
                        ? MakeUntypedSubProvider(method.ReturnType, new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase))
                        : null;
            }
        }

        private object MakeSubProvider<T>(Type providerInterface, Dictionary<string, T> items) where T : class
        {
            return ServiceProxy.Create(providerInterface, (m, a) =>
            {
                string key = a != null && a.Length > 0 ? a[0] as string : null;
                switch (m.Name)
                {
                    case "GetPrimaryKeys":
                        return (IList<string>)items.Keys.ToList();
                    case "Exists":
                        return key != null && items.ContainsKey(key);
                    case "Read":
                        return key != null && items.TryGetValue(key, out var hit) ? hit : null;
                    case "GetModelInfo":
                        var col = new ModelInfoCollection();
                        string elemType = typeof(T).Name;
                        if (key != null && ElementOwners.TryGetValue(elemType + ":" + key, out string owner) && Models.TryGetValue(owner, out var mi))
                            col.Add(mi);
                        return col;
                    default:
                        return m.ReturnType.IsValueType ? Activator.CreateInstance(m.ReturnType) : null;
                }
            });
        }

        private static object MakeUntypedSubProvider(Type providerInterface, Dictionary<string, object> items)
        {
            return ServiceProxy.Create(providerInterface, (m, a) =>
            {
                string key = a != null && a.Length > 0 ? a[0] as string : null;
                switch (m.Name)
                {
                    case "GetPrimaryKeys":
                        return (IList<string>)items.Keys.ToList();
                    case "Exists":
                        return key != null && items.ContainsKey(key);
                    case "Read":
                        return key != null && items.TryGetValue(key, out object hit) ? hit : null;
                    default:
                        return m.ReturnType.IsValueType ? Activator.CreateInstance(m.ReturnType) : null;
                }
            });
        }

        private sealed class ServiceProxy : RealProxy
        {
            private readonly Type _iface;
            private readonly Func<System.Reflection.MethodInfo, object[], object> _handler;

            private ServiceProxy(Type iface, Func<System.Reflection.MethodInfo, object[], object> handler) : base(iface)
            {
                _iface = iface;
                _handler = handler;
            }

            public static T Create<T>(Func<System.Reflection.MethodInfo, object[], object> handler) =>
                (T)Create(typeof(T), handler);

            public static object Create(Type iface, Func<System.Reflection.MethodInfo, object[], object> handler) =>
                new ServiceProxy(iface, handler).GetTransparentProxy();

            public override IMessage Invoke(IMessage msg)
            {
                var call = (IMethodCallMessage)msg;
                var method = (System.Reflection.MethodInfo)call.MethodBase;
                try
                {
                    if (method.DeclaringType == typeof(object))
                    {
                        switch (method.Name)
                        {
                            case "GetType":
                                return new ReturnMessage(_iface, null, 0, call.LogicalCallContext, call);
                            case "ToString":
                                return new ReturnMessage(_iface.FullName, null, 0, call.LogicalCallContext, call);
                            case "GetHashCode":
                                return new ReturnMessage(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this), null, 0, call.LogicalCallContext, call);
                            case "Equals":
                                return new ReturnMessage(ReferenceEquals(GetTransparentProxy(), call.Args.Length > 0 ? call.Args[0] : null), null, 0, call.LogicalCallContext, call);
                        }
                    }
                    object ret = _handler(method, call.Args);
                    return new ReturnMessage(ret, null, 0, call.LogicalCallContext, call);
                }
                catch (TargetInvocationException ex)
                {
                    return new ReturnMessage(ex.InnerException ?? ex, call);
                }
                catch (Exception ex)
                {
                    return new ReturnMessage(ex, call);
                }
            }
        }
    }

    internal static class MetadataReflection
    {
        public static void SetEnum(object target, string propertyName, string enumValueName)
        {
            var prop = target.GetType().GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            Assert.NotNull(prop);
            Type enumType = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
            prop.SetValue(target, Enum.Parse(enumType, enumValueName, ignoreCase: true));
        }

        public static void AddItems(object owner, string collectionProperty, params object[] items)
        {
            if (items == null || items.Length == 0) return;
            var prop = owner.GetType().GetProperty(collectionProperty, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            Assert.NotNull(prop);
            object collection = prop.GetValue(owner);
            Assert.NotNull(collection);
            var addMethod = collection.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .First(m => m.Name == "Add" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType != typeof(object));
            foreach (object item in items)
            {
                if (item != null)
                    addMethod.Invoke(collection, new[] { item });
            }
        }

        public static List<T> GetItems<T>(object owner, string collectionProperty)
        {
            var prop = owner.GetType().GetProperty(collectionProperty, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            var seq = prop?.GetValue(owner) as IEnumerable;
            return seq == null ? new List<T>() : seq.Cast<T>().ToList();
        }

        public static object InvokeStatic(Type type, string methodName, params object[] args)
        {
            var method = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                .FirstOrDefault(m => m.Name == methodName && m.GetParameters().Length == args.Length);
            Assert.NotNull(method);
            try
            {
                return method.Invoke(null, args);
            }
            catch (TargetInvocationException ex)
            {
                if (ex.InnerException != null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }

        public static object InvokeInstance(object target, string methodName, params object[] args)
        {
            var method = target.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .FirstOrDefault(m => m.Name == methodName && m.GetParameters().Length == args.Length);
            Assert.NotNull(method);
            try
            {
                return method.Invoke(target, args);
            }
            catch (TargetInvocationException ex)
            {
                if (ex.InnerException != null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }
    }

    // ═══════════════════════════════════════════════════════════════════════════════
    // 1. XppSignature Multi-Argument CoC & All 8 Event-Handler Attributes
    // ═══════════════════════════════════════════════════════════════════════════════

    public class XppSignatureAndTargetTests
    {
        [Theory]
        [InlineData("[ExtensionOf(classStr(SalesFormLetter))]\nfinal class SalesFormLetter_Xvs_Extension\n{\n}", "classStr", "AxClass", "SalesFormLetter")]
        [InlineData("[ExtensionOf(tableStr(CustTable))]\nfinal class CustTable_Xvs_Extension\n{\n}", "tableStr", "AxTable", "CustTable")]
        [InlineData("[ExtensionOf(formStr(SalesTable))]\nfinal class SalesTableForm_Xvs_Extension\n{\n}", "formStr", "AxForm", "SalesTable")]
        [InlineData("[ExtensionOf(viewStr(CustTransView))]\nfinal class CustTransView_Xvs_Extension\n{\n}", "viewStr", "AxView", "CustTransView")]
        [InlineData("[ExtensionOf(dataEntityViewStr(CustCustomerV3Entity))]\nfinal class CustCustomerV3Entity_Xvs_Extension\n{\n}", "dataEntityViewStr", "AxDataEntityView", "CustCustomerV3Entity")]
        [InlineData("[ExtensionOf(mapStr(SalesPurchLine))]\nfinal class SalesPurchLine_Xvs_Extension\n{\n}", "mapStr", "AxMap", "SalesPurchLine")]
        [InlineData("[ExtensionOf(queryStr(CustTable))]\nfinal class CustTableQuery_Xvs_Extension\n{\n}", "queryStr", "AxQuery", "CustTable")]
        public void SingleArgExtensionOfIntrinsicsResolveRootElement(
            string declaration,
            string expectedKind,
            string expectedObjectType,
            string expectedElement)
        {
            var target = XppSignature.ParseExtensionOf(declaration);
            Assert.NotNull(target);
            Assert.Equal("ExtensionOf", target.Attribute);
            Assert.Equal(expectedKind, target.Kind);
            Assert.Equal(expectedObjectType, target.ObjectType);
            Assert.Equal(expectedElement, target.Element);
            Assert.Null(target.SubElement);
            Assert.Null(target.Field);
            Assert.Null(target.Member);
        }

        [Theory]
        [InlineData(
            "[ExtensionOf(formDataSourceStr(SalesTable, SalesLine))]\nfinal class SalesTableDs_Xvs_Extension\n{\n}",
            "formDataSourceStr", "AxForm", "SalesTable", "SalesLine")]
        [InlineData(
            "[ExtensionOf(formControlStr(SalesTable, ButtonHeader))]\nfinal class SalesTableBtn_Xvs_Extension\n{\n}",
            "formControlStr", "AxForm", "SalesTable", "ButtonHeader")]
        [InlineData(
            "[ExtensionOf(dataEntityDataSourceStr(CustCustomerV3Entity, CustTable))]\nfinal class CustEntityDs_Xvs_Extension\n{\n}",
            "dataEntityDataSourceStr", "AxDataEntityView", "CustCustomerV3Entity", "CustTable")]
        public void TwoArgExtensionOfIntrinsicsResolveElementAndSubElement(
            string declaration,
            string expectedKind,
            string expectedObjectType,
            string expectedElement,
            string expectedSubElement)
        {
            var target = XppSignature.ParseExtensionOf(declaration);
            Assert.NotNull(target);
            Assert.Equal("ExtensionOf", target.Attribute);
            Assert.Equal(expectedKind, target.Kind);
            Assert.Equal(expectedObjectType, target.ObjectType);
            Assert.Equal(expectedElement, target.Element);
            Assert.Equal(expectedSubElement, target.SubElement);
            Assert.Equal(expectedSubElement, target.Member);
            Assert.Null(target.Field);
        }

        [Fact]
        public void ThreeArgFormDataFieldStrResolvesFormDataSourceAndField()
        {
            const string declaration = "/// <summary>Wraps ItemId modified.</summary>\n"
                + "[ExtensionOfAttribute(formDataFieldStr(SalesTable, SalesLine, ItemId))]\n"
                + "public final class SalesTable_SalesLine_ItemId_Xvs_Extension\n{\n}";

            Assert.True(XppTarget.TryParseExtensionOf(declaration, out var target, out string error));
            Assert.Null(error);
            Assert.NotNull(target);
            Assert.Equal("ExtensionOf", target.Attribute);
            Assert.Equal("formDataFieldStr", target.Kind);
            Assert.Equal("AxForm", target.ObjectType);
            Assert.Equal("SalesTable", target.Element);
            Assert.Equal("SalesLine", target.SubElement);
            Assert.Equal("SalesLine", target.Member);
            Assert.Equal("ItemId", target.Field);
        }

        [Theory]
        [InlineData("[ExtensionOf(menuItemDisplayStr(SalesTable))]\nfinal class Bad_Extension {}", "Unsupported [ExtensionOf] intrinsic")]
        [InlineData("[ExtensionOf(classStr(SalesFormLetter, ExtraArg))]\nfinal class Bad_Extension {}", "requires 1 identifier argument")]
        [InlineData("[ExtensionOf(formDataSourceStr(SalesTable))]\nfinal class Bad_Extension {}", "requires 2 identifier argument")]
        [InlineData("[ExtensionOf(formDataFieldStr(SalesTable, SalesLine))]\nfinal class Bad_Extension {}", "requires 3 identifier argument")]
        [InlineData("[ExtensionOf()]\nfinal class Bad_Extension {}", "Malformed [ExtensionOf")]
        public void MalformedOrUnsupportedExtensionOfReportsDescriptiveError(string declaration, string expectedFragment)
        {
            Assert.False(XppTarget.TryParseExtensionOf(declaration, out var target, out string error));
            Assert.Null(target);
            Assert.Contains(expectedFragment, error);
        }

        [Theory]
        [InlineData(
            "[PreHandlerFor(classStr(SalesFormLetter), methodStr(SalesFormLetter, run))]\npublic static void SalesFormLetter_Pre_run(XppPrePostArgs _args)\n{\n}",
            "PreHandlerFor", "AxClass", "SalesFormLetter", null, null, "run", null, "XppPrePostArgs")]
        [InlineData(
            "[PostHandlerFor(tableStr(CustTable), tableMethodStr(CustTable, insert))]\npublic static void CustTable_Post_insert(XppPrePostArgs _args)\n{\n}",
            "PostHandlerFor", "AxTable", "CustTable", null, null, "insert", null, "XppPrePostArgs")]
        [InlineData(
            "[SubscribesTo(classStr(SalesFormLetter), delegateStr(SalesFormLetter, onPosting))]\npublic static void onPostingHandler(SalesId _salesId, NoYes _posted)\n{\n}",
            "SubscribesTo", "AxClass", "SalesFormLetter", null, null, "onPosting", null, "SalesId,NoYes")]
        [InlineData(
            "[SubscribesTo(classStr(SalesFormLetter), staticDelegateStr(SalesFormLetter, onStaticInit))]\npublic static void onStaticInitHandler(SalesFormLetter _letter)\n{\n}",
            "SubscribesTo", "AxClass", "SalesFormLetter", null, null, "onStaticInit", null, "SalesFormLetter")]
        [InlineData(
            "[DataEventHandler(tableStr(CustTable), DataEventType::Inserting)]\npublic static void CustTable_onInserting(Common _sender, DataEventArgs _e)\n{\n}",
            "DataEventHandler", "AxTable", "CustTable", null, null, null, "Inserting", "Common,DataEventArgs")]
        [InlineData(
            "[FormEventHandler(formStr(SalesTable), FormEventType::Initialized)]\npublic static void SalesTable_onInitialized(xFormRun _sender, FormEventArgs _e)\n{\n}",
            "FormEventHandler", "AxForm", "SalesTable", null, null, null, "Initialized", "xFormRun,FormEventArgs")]
        [InlineData(
            "[FormDataSourceEventHandler(formDataSourceStr(SalesTable, SalesLine), FormDataSourceEventType::Activated)]\npublic static void SalesLine_onActivated(FormDataSource _sender, FormDataSourceEventArgs _e)\n{\n}",
            "FormDataSourceEventHandler", "AxForm", "SalesTable", "SalesLine", null, "SalesLine", "Activated", "FormDataSource,FormDataSourceEventArgs")]
        [InlineData(
            "[FormDataFieldEventHandler(formDataFieldStr(SalesTable, SalesLine, ItemId), FormDataFieldEventType::Modified)]\npublic static void ItemId_onModified(FormDataObject _sender, FormDataFieldEventArgs _e)\n{\n}",
            "FormDataFieldEventHandler", "AxForm", "SalesTable", "SalesLine", "ItemId", "SalesLine", "Modified", "FormDataObject,FormDataFieldEventArgs")]
        [InlineData(
            "[FormControlEventHandler(formControlStr(SalesTable, ButtonHeader), FormControlEventType::Clicked)]\npublic static void ButtonHeader_onClicked(FormControl _sender, FormControlEventArgs _e)\n{\n}",
            "FormControlEventHandler", "AxForm", "SalesTable", "ButtonHeader", null, "ButtonHeader", "Clicked", "FormControl,FormControlEventArgs")]
        public void AllEightEventHandlerAttributesParseCompleteMetadataAndParameterTypes(
            string methodSource,
            string expectedAttribute,
            string expectedObjectType,
            string expectedElement,
            string expectedSubElement,
            string expectedField,
            string expectedMember,
            string expectedEventTypeName,
            string expectedParamCsv)
        {
            var handlers = XppSignature.ParseEventHandlers(methodSource).ToList();
            var handler = Assert.Single(handlers);

            Assert.Equal(expectedAttribute, handler.Attribute);
            Assert.Equal(expectedObjectType, handler.ObjectType);
            Assert.Equal(expectedElement, handler.Element);
            Assert.Equal(expectedSubElement, handler.SubElement);
            Assert.Equal(expectedField, handler.Field);
            Assert.Equal(expectedMember, handler.Member);
            Assert.Equal(expectedEventTypeName, handler.EventTypeName);
            Assert.Equal(expectedParamCsv.Split(','), handler.ParameterTypes);
        }

        [Fact]
        public void SubscribesToDistinguishesInstanceAndStaticDelegateIntrinsics()
        {
            var inst = Assert.Single(XppSignature.ParseEventHandlers(
                "[SubscribesToAttribute(classStr(SalesFormLetter), delegateStr(SalesFormLetter, posted))]\npublic static void h1(SalesId _id) {}"));
            var stat = Assert.Single(XppSignature.ParseEventHandlers(
                "[SubscribesToAttribute(classStr(SalesFormLetter), staticDelegateStr(SalesFormLetter, initialized))]\npublic static void h2(SalesId _id) {}"));

            Assert.Equal("delegateStr", inst.MemberIntrinsic);
            Assert.Equal("staticDelegateStr", stat.MemberIntrinsic);
        }

        [Fact]
        public void MismatchedIntrinsicInTypedEventHandlerReportsDiagnostic()
        {
            var sig = XppSignature.Parse(
                "[DataEventHandler(formStr(SalesTable), DataEventType::Inserting)]\npublic static void bad(Common _c, DataEventArgs _e) {}");
            var parsed = XppTarget.ParseEventHandlersWithDiagnostics(sig, out var errors);

            Assert.Empty(parsed);
            Assert.Contains("requires tableStr", Assert.Single(errors));
        }
    }

    // ═══════════════════════════════════════════════════════════════════════════════
    // 2. Ownership Classification & Policy (Cases A–E)
    // ═══════════════════════════════════════════════════════════════════════════════

    public class OwnershipClassifierAndPolicyTests
    {
        private static (FakeMetadataWorld world, OwnershipClassifier classifier, OwnershipPolicy agentPolicy, OwnershipPolicy uiPolicy) CreateFixture()
        {
            var world = new FakeMetadataWorld();
            var profiles = new ModelProfileService(world, () => @"C:\NonExistentCustomRoot");
            var classifier = new OwnershipClassifier(world, profiles);
            var agentPolicy = new OwnershipPolicy(CallerKind.Agent, classifier, profiles);
            var uiPolicy = new OwnershipPolicy(CallerKind.ExtensionUi, classifier, profiles);
            return (world, classifier, agentPolicy, uiPolicy);
        }

        [Fact]
        public void CaseA_SameModel_AgentAlwaysDeniesExtensionEvenWithUiOverrideFlag_AndAllowsDirectEdit()
        {
            var (world, _, agentPolicy, _) = CreateFixture();
            world.AddModel("XvsCoreModel", module: "XvsCorePkg", isCustom: true, description: "Core sales customizations");
            world.AddForm("XvsSalesWorkbench", ownerModel: "XvsCoreModel");

            // Anti-spoofing invariant: ConfirmSameModelUiOverride = true MUST be ignored when CallerKind == Agent.
            var spoofedDecision = new OwnershipDecisionInput
            {
                Choice = OwnershipChoice.Extend,
                Reason = "Trying to spoof UI confirmation",
                ConfirmSameModelUiOverride = true,
            };

            var extEval = agentPolicy.EvaluateExtensionAttempt("AxForm", "XvsSalesWorkbench", "AxFormExtension", "XvsCoreModel", spoofedDecision);
            Assert.False(extEval.Allowed);
            Assert.False(extEval.RequiresUiWarning);
            Assert.Equal(OwnershipCase.SameModel, extEval.Classification.Case);
            Assert.Contains("already belongs to your target model 'XvsCoreModel'", extEval.Message);
            Assert.Contains("xpp_update_object", extEval.Message);
            Assert.Contains("nodeMethods", extEval.Message);

            var directEval = agentPolicy.EvaluateDirectEditAttempt("AxForm", "XvsSalesWorkbench", "XvsCoreModel");
            Assert.True(directEval.Allowed);
            Assert.Equal(OwnershipChoice.EditOwner, directEval.EffectiveChoice);
            Assert.Equal("XvsCoreModel", directEval.EffectiveTargetModelName);
        }

        [Fact]
        public void CaseA_SameModel_ExtensionUiWarnsWhenUnconfirmed_AndAllowsWhenConfirmed()
        {
            var (world, _, _, uiPolicy) = CreateFixture();
            world.AddModel("XvsCoreModel", module: "XvsCorePkg", isCustom: true);
            world.AddForm("XvsSalesWorkbench", ownerModel: "XvsCoreModel");

            var unconfirmed = uiPolicy.EvaluateExtensionAttempt("AxForm", "XvsSalesWorkbench", "AxFormExtension", "XvsCoreModel");
            Assert.False(unconfirmed.Allowed);
            Assert.True(unconfirmed.RequiresUiWarning);
            Assert.Equal(2, unconfirmed.Options.Count);
            Assert.Contains(unconfirmed.Options, o => o.Id == "openBase" && o.IsDefault && o.Enabled);
            Assert.Contains(unconfirmed.Options, o => o.Id == "createExtensionAnyway" && !o.IsDefault && o.Enabled);

            var confirmed = uiPolicy.EvaluateExtensionAttempt(
                "AxForm",
                "XvsSalesWorkbench",
                "AxFormExtension",
                "XvsCoreModel",
                new OwnershipDecisionInput { ConfirmSameModelUiOverride = true });
            Assert.True(confirmed.Allowed);
            Assert.False(confirmed.RequiresUiWarning);
            Assert.Equal(OwnershipChoice.Extend, confirmed.EffectiveChoice);
            Assert.Equal("XvsCoreModel", confirmed.EffectiveTargetModelName);
        }

        [Fact]
        public void CaseB_SamePackageOtherCustomModel_UnsealedAllowsBothChoicesWithReason_AndRefusesWhenMissing()
        {
            var (world, classifier, agentPolicy, _) = CreateFixture();
            world.AddModel("XvsBaseModel", module: "XvsSharedPkg", isCustom: true, customization: "Allow", description: "Base contracts");
            world.AddModel("XvsFeatureModel", module: "XvsSharedPkg", isCustom: true, customization: "Allow", description: "Feature implementation");
            world.AddTable("XvsContractTable", ownerModel: "XvsBaseModel");

            var classification = classifier.Classify("AxTable", "XvsContractTable", "XvsFeatureModel");
            Assert.Equal(OwnershipCase.SamePackageOtherCustomModel, classification.Case);
            Assert.False(classification.SamePackageSealed);
            Assert.True(classification.CanEditOwner);
            Assert.True(classification.CanExtend);

            var missingDecision = agentPolicy.EvaluateExtensionAttempt("AxTable", "XvsContractTable", "AxTableExtension", "XvsFeatureModel");
            Assert.False(missingDecision.Allowed);
            Assert.True(missingDecision.RequiresOwnershipChoice);
            Assert.Contains(missingDecision.Options, o => o.Id == "editOwner" && o.Enabled);
            Assert.Contains(missingDecision.Options, o => o.Id == "extend" && o.Enabled);

            var missingReason = agentPolicy.EvaluateDirectEditAttempt(
                "AxTable",
                "XvsContractTable",
                "XvsFeatureModel",
                OwnershipDecisionInput.Parse("editOwner", reason: "   "));
            Assert.False(missingReason.Allowed);
            Assert.True(missingReason.RequiresOwnershipChoice);

            var editOwnerOk = agentPolicy.EvaluateDirectEditAttempt(
                "AxTable",
                "XvsContractTable",
                "XvsFeatureModel",
                OwnershipDecisionInput.Parse("editOwner", "Shared base schema field belongs on XvsContractTable."));
            Assert.True(editOwnerOk.Allowed);
            Assert.Equal(OwnershipChoice.EditOwner, editOwnerOk.EffectiveChoice);
            Assert.Equal("XvsBaseModel", editOwnerOk.EffectiveTargetModelName);

            var extendOk = agentPolicy.EvaluateExtensionAttempt(
                "AxTable",
                "XvsContractTable",
                "AxTableExtension",
                "XvsFeatureModel",
                OwnershipDecisionInput.Parse("extend", "Feature-specific column belongs in XvsFeatureModel."));
            Assert.True(extendOk.Allowed);
            Assert.Equal(OwnershipChoice.Extend, extendOk.EffectiveChoice);
            Assert.Equal("XvsFeatureModel", extendOk.EffectiveTargetModelName);
            Assert.False(extendOk.NeedsPackageReference);
        }

        [Fact]
        public void CaseB_SamePackageOtherCustomModel_SealedDoNotAllowBlocksExtendWithSamePackageSealed()
        {
            var (world, classifier, agentPolicy, _) = CreateFixture();
            world.AddModel("XvsBaseModel", module: "XvsSealedPkg", isCustom: true, customization: "DoNotAllow");
            world.AddModel("XvsFeatureModel", module: "XvsSealedPkg", isCustom: true, customization: "Allow");
            world.AddTable("XvsSealedPkgTable", ownerModel: "XvsBaseModel");

            var classification = classifier.Classify("AxTable", "XvsSealedPkgTable", "XvsFeatureModel");
            Assert.Equal(OwnershipCase.SamePackageOtherCustomModel, classification.Case);
            Assert.True(classification.SamePackageSealed);
            Assert.False(classification.CanExtend);
            Assert.Contains("ModuleHardSealed", classification.CannotExtendReason);

            var prompt = agentPolicy.EvaluateExtensionAttempt("AxTable", "XvsSealedPkgTable", "AxTableExtension", "XvsFeatureModel");
            Assert.False(prompt.Allowed);
            var extendOpt = Assert.Single(prompt.Options.Where(o => o.Id == "extend"));
            Assert.False(extendOpt.Enabled);
            Assert.Contains("DoNotAllow", extendOpt.DisabledReason);

            var forcedExtend = agentPolicy.EvaluateExtensionAttempt(
                "AxTable",
                "XvsSealedPkgTable",
                "AxTableExtension",
                "XvsFeatureModel",
                OwnershipDecisionInput.Parse("extend", "Attempting extension in sealed package"));
            Assert.False(forcedExtend.Allowed);
            Assert.Contains("ModuleHardSealed", forcedExtend.Message);
        }

        [Fact]
        public void CaseC_ReferencedCustomPackage_EnforcesReasonAndMatchesFriendByPackageModuleNotModelName()
        {
            var (world, classifier, agentPolicy, _) = CreateFixture();
            // Owner lists friend PACKAGE "XvsConsumerPkg" in InternalsVisibleTo, whereas a second model's NAME is listed on another owner.
            world.AddModel(
                name: "XvsPlatformModel",
                module: "XvsPlatformPkg",
                isCustom: true,
                internalsVisibleTo: new[] { "XvsConsumerPkg" });
            world.AddModel(
                name: "XvsMisconfiguredOwnerModel",
                module: "XvsMisconfiguredOwnerPkg",
                isCustom: true,
                internalsVisibleTo: new[] { "XvsConsumerModel" }); // Model Name, NOT Package Module!
            world.AddModel(
                name: "XvsConsumerModel",
                module: "XvsConsumerPkg",
                isCustom: true,
                moduleReferences: new[] { "XvsPlatformPkg", "XvsMisconfiguredOwnerPkg" });

            world.AddClass("XvsPlatformEngine", ownerModel: "XvsPlatformModel");
            world.AddClass("XvsMisconfiguredEngine", ownerModel: "XvsMisconfiguredOwnerModel");

            // Matching package Module -> IsFriend = true + FriendPackageNote warning about internal CoC prohibition.
            var friendClass = classifier.Classify("AxClass", "XvsPlatformEngine", "XvsConsumerModel");
            Assert.Equal(OwnershipCase.ReferencedCustomPackage, friendClass.Case);
            Assert.True(friendClass.IsFriend);

            var noReasonEval = agentPolicy.EvaluateExtensionAttempt(
                "AxClass",
                "XvsPlatformEngine",
                "Chain of Command",
                "XvsConsumerModel",
                OwnershipDecisionInput.Parse("extend", ""));
            Assert.False(noReasonEval.Allowed);
            Assert.True(noReasonEval.RequiresOwnershipChoice);
            Assert.NotNull(noReasonEval.FriendPackageNote);
            Assert.Contains("InternalsVisibleTo", noReasonEval.FriendPackageNote);
            Assert.Contains("Chain of Command on internal methods is still prohibited", noReasonEval.FriendPackageNote);

            var approvedEval = agentPolicy.EvaluateExtensionAttempt(
                "AxClass",
                "XvsPlatformEngine",
                "Chain of Command",
                "XvsConsumerModel",
                OwnershipDecisionInput.Parse("extend", "Consumer-specific orchestration wraps public hook."));
            Assert.True(approvedEval.Allowed);
            Assert.False(approvedEval.NeedsPackageReference);
            Assert.Contains("Chain of Command on internal methods is still prohibited", approvedEval.FriendPackageNote);

            // Listing model Name instead of package Module -> IsFriend MUST be false!
            var nonFriendClass = classifier.Classify("AxClass", "XvsMisconfiguredEngine", "XvsConsumerModel");
            Assert.Equal(OwnershipCase.ReferencedCustomPackage, nonFriendClass.Case);
            Assert.False(nonFriendClass.IsFriend);
            var nonFriendEval = agentPolicy.EvaluateExtensionAttempt("AxClass", "XvsMisconfiguredEngine", "Chain of Command", "XvsConsumerModel");
            Assert.Null(nonFriendEval.FriendPackageNote);
        }

        [Fact]
        public void CaseD_UnreferencedCustomPackage_SetsNeedsPackageReferenceWhenAcyclic_AndDetectsTransitiveCycle()
        {
            var (world, classifier, agentPolicy, _) = CreateFixture();
            // Acyclic pair: TargetPkg has no path from AcyclicOwnerPkg.
            world.AddModel("XvsAcyclicOwnerModel", module: "XvsAcyclicOwnerPkg", isCustom: true);
            // Cyclic chain: OwnerPkg -> MidPkg -> TargetPkg.
            world.AddModel("XvsCyclicOwnerModel", module: "XvsOwnerPkg", isCustom: true, moduleReferences: new[] { "XvsMidPkg" });
            world.AddModel("XvsMidModel", module: "XvsMidPkg", isCustom: true, moduleReferences: new[] { "XvsTargetPkg" });
            world.AddModel("XvsTargetModel", module: "XvsTargetPkg", isCustom: true);

            world.AddTable("XvsAcyclicTable", ownerModel: "XvsAcyclicOwnerModel");
            world.AddTable("XvsCyclicTable", ownerModel: "XvsCyclicOwnerModel");

            // 1. Acyclic Case D:
            var acyclic = classifier.Classify("AxTable", "XvsAcyclicTable", "XvsTargetModel");
            Assert.Equal(OwnershipCase.UnreferencedCustomPackage, acyclic.Case);
            Assert.False(acyclic.WouldCreateReferenceCycle);
            Assert.Empty(acyclic.ReferenceCyclePath);
            Assert.True(acyclic.CanExtend);

            var acyclicExtend = agentPolicy.EvaluateExtensionAttempt(
                "AxTable",
                "XvsAcyclicTable",
                "AxTableExtension",
                "XvsTargetModel",
                OwnershipDecisionInput.Parse("extend", "Downstream module extends upstream table."));
            Assert.True(acyclicExtend.Allowed);
            Assert.True(acyclicExtend.NeedsPackageReference);

            // 2. Cyclic Case D (XvsOwnerPkg -> XvsMidPkg -> XvsTargetPkg):
            var cyclic = classifier.Classify("AxTable", "XvsCyclicTable", "XvsTargetModel");
            Assert.Equal(OwnershipCase.UnreferencedCustomPackage, cyclic.Case);
            Assert.True(cyclic.WouldCreateReferenceCycle);
            Assert.Equal(new[] { "XvsOwnerPkg", "XvsMidPkg", "XvsTargetPkg" }, cyclic.ReferenceCyclePath);
            Assert.False(cyclic.CanExtend);

            var cyclicPrompt = agentPolicy.EvaluateExtensionAttempt("AxTable", "XvsCyclicTable", "AxTableExtension", "XvsTargetModel");
            Assert.False(cyclicPrompt.Allowed);
            var extendOption = Assert.Single(cyclicPrompt.Options.Where(o => o.Id == "extend"));
            Assert.False(extendOption.Enabled);

            var cyclicForced = agentPolicy.EvaluateExtensionAttempt(
                "AxTable",
                "XvsCyclicTable",
                "AxTableExtension",
                "XvsTargetModel",
                OwnershipDecisionInput.Parse("extend", "Try extending despite cycle"));
            Assert.False(cyclicForced.Allowed);
            Assert.Contains("XvsOwnerPkg -> XvsMidPkg -> XvsTargetPkg", cyclicForced.Message);
        }

        [Fact]
        public void CaseE_StandardOrSealed_DeniesDirectEdit_AllowsSupportedExtensions_AndRejectsNonExtensibleElements()
        {
            var (world, classifier, agentPolicy, _) = CreateFixture();
            world.AddModel("ApplicationSuite", module: "ApplicationSuite", isCustom: false);
            world.AddModel("SealedIsvModel", module: "SealedIsvPkg", isCustom: true, locked: true);
            world.AddModel("XvsCustomModel", module: "XvsCustomPkg", isCustom: true, moduleReferences: new[] { "ApplicationSuite" });

            world.AddTable("CustTable", ownerModel: "ApplicationSuite");
            world.AddTable("IsvLedgerSetup", ownerModel: "SealedIsvModel");
            world.AddEnum("NonExtensibleStdEnum", ownerModel: "ApplicationSuite", isExtensible: false, "None", "Posted");
            world.AddClass("ISalesContract", ownerModel: "ApplicationSuite", declaration: "public interface ISalesContract\n{\n}", isInterface: true);

            // Direct edit denied on both standard and locked custom models.
            var stdDirect = agentPolicy.EvaluateDirectEditAttempt("AxTable", "CustTable", "XvsCustomModel");
            Assert.False(stdDirect.Allowed);
            Assert.Equal(OwnershipCase.StandardOrSealed, stdDirect.Classification.Case);

            var lockedDirect = agentPolicy.EvaluateDirectEditAttempt("AxTable", "IsvLedgerSetup", "XvsCustomModel");
            Assert.False(lockedDirect.Allowed);
            Assert.Equal(OwnershipCase.StandardOrSealed, lockedDirect.Classification.Case);

            // Extension allowed on standard table (already referenced -> NeedsPackageReference = false)
            // and on sealed ISV table (unreferenced -> NeedsPackageReference = true).
            var stdExtend = agentPolicy.EvaluateExtensionAttempt("AxTable", "CustTable", "AxTableExtension", "XvsCustomModel");
            Assert.True(stdExtend.Allowed);
            Assert.Equal(OwnershipChoice.Extend, stdExtend.EffectiveChoice);
            Assert.False(stdExtend.NeedsPackageReference);

            var isvExtend = agentPolicy.EvaluateExtensionAttempt("AxTable", "IsvLedgerSetup", "AxTableExtension", "XvsCustomModel");
            Assert.True(isvExtend.Allowed);
            Assert.True(isvExtend.NeedsPackageReference);

            // Non-extensible enum (IsExtensible = false) and interface cannot be extended.
            Assert.False(classifier.Classify("AxEnum", "NonExtensibleStdEnum", "XvsCustomModel").CanExtend);
            Assert.False(agentPolicy.EvaluateExtensionAttempt("AxEnum", "NonExtensibleStdEnum", "AxEnumExtension", "XvsCustomModel").Allowed);
            Assert.False(classifier.Classify("AxClass", "ISalesContract", "XvsCustomModel").CanExtend);
            Assert.False(agentPolicy.EvaluateExtensionAttempt("AxClass", "ISalesContract", "Chain of Command", "XvsCustomModel").Allowed);
        }
    }

    // ═══════════════════════════════════════════════════════════════════════════════
    // 3. CodeExtensionValidator Rules
    // ═══════════════════════════════════════════════════════════════════════════════

    public class CodeExtensionValidatorTests
    {
        private static (FakeMetadataWorld world, CodeExtensionValidator validator) CreateAgentValidatorFixture()
        {
            var world = new FakeMetadataWorld();
            world.AddModel("ApplicationSuite", module: "ApplicationSuite", isCustom: false);
            world.AddModel(
                name: "XvsOwnerModel",
                module: "XvsOwnerPkg",
                isCustom: true,
                internalsVisibleTo: new[] { "XvsTargetPkg" }); // Friend package!
            world.AddModel(
                name: "XvsTargetModel",
                module: "XvsTargetPkg",
                isCustom: true,
                moduleReferences: new[] { "ApplicationSuite", "XvsOwnerPkg" });

            var profiles = new ModelProfileService(world, () => @"C:\NonExistentCustomRoot");
            var classifier = new OwnershipClassifier(world, profiles);
            var policy = new OwnershipPolicy(CallerKind.Agent, classifier, profiles);
            return (world, new CodeExtensionValidator(world, policy));
        }

        private static AxMethod Method(string name, string source, bool isFinal = false, bool isDelegate = false) =>
            new AxMethod { Name = name, Source = source, IsFinal = isFinal, IsDelegate = isDelegate };

        [Theory]
        [InlineData("private void calc()\n{\n}", "ChainOfCommandInPrivateMethodIsNotSupported")]
        [InlineData("internal void calc()\n{\n}", "ChainOfCommandInInternalMethodIsNotSupported")]
        [InlineData("[InternalUseOnlyAttribute]\npublic void calc()\n{\n}", "ChainOfCommandInInternalMethodIsNotSupported")]
        public void CocOnPrivateOrInternalMethodIsRejected_EvenWhenFriendPackageIsTrue(string targetMethodSource, string expectedRule)
        {
            var (world, validator) = CreateAgentValidatorFixture();
            world.AddClass("XvsFriendService", ownerModel: "XvsOwnerModel", methods: Method("calc", targetMethodSource));

            var decision = OwnershipDecisionInput.Parse("extend", "Extending friend package class.");
            var res = validator.Validate(
                className: "XvsFriendService_Xvs_Extension",
                declaration: "[ExtensionOf(classStr(XvsFriendService))]\nfinal class XvsFriendService_Xvs_Extension\n{\n}",
                methods: new[] { Method("calc", "void calc()\n{\n    next calc();\n}") },
                targetModelName: "XvsTargetModel",
                decision: decision);

            Assert.True(res.OwnershipEvaluation.Classification.IsFriend);
            Assert.Contains(res.Findings, f => f.Rule == "FriendPackageNote" && f.Severity == CodeExtensionSeverity.Info);
            Assert.False(res.IsValid);
            Assert.Contains(res.Errors, e => e.Rule == expectedRule);
        }

        [Fact]
        public void CocOnFinalMethod_RejectedWithoutWrappableTrue_AndAllowedWithWrappableTrue()
        {
            var (world, validator) = CreateAgentValidatorFixture();
            world.AddClass(
                "StdPostingService",
                ownerModel: "ApplicationSuite",
                methods: new[]
                {
                    Method("lockedFinal", "public final void lockedFinal()\n{\n}", isFinal: true),
                    Method("explicitWrappableFinal", "[Wrappable(true)]\npublic final void explicitWrappableFinal()\n{\n}", isFinal: true),
                });

            var rejected = validator.Validate(
                "StdPostingService_Xvs_Extension",
                "[ExtensionOf(classStr(StdPostingService))]\nfinal class StdPostingService_Xvs_Extension\n{\n}",
                new[] { Method("lockedFinal", "public void lockedFinal()\n{\n    next lockedFinal();\n}") },
                targetModelName: "XvsTargetModel");
            Assert.False(rejected.IsValid);
            Assert.Contains(rejected.Errors, e => e.Rule == "CocFinalMethodNotWrappable");

            var allowed = validator.Validate(
                "StdPostingService_Xvs_Extension",
                "[ExtensionOf(classStr(StdPostingService))]\nfinal class StdPostingService_Xvs_Extension\n{\n}",
                new[] { Method("explicitWrappableFinal", "public void explicitWrappableFinal()\n{\n    next explicitWrappableFinal();\n}") },
                targetModelName: "XvsTargetModel");
            Assert.True(allowed.IsValid);
            Assert.Empty(allowed.Errors);
        }

        [Fact]
        public void HookableFalseMethodRejectsBothCocAndPrePostHandlers()
        {
            var (world, validator) = CreateAgentValidatorFixture();
            world.AddClass(
                "StdCalcEngine",
                ownerModel: "ApplicationSuite",
                methods: Method("nonHookable", "[Hookable(false)]\npublic void nonHookable()\n{\n}"));

            var cocResult = validator.Validate(
                "StdCalcEngine_Xvs_Extension",
                "[ExtensionOf(classStr(StdCalcEngine))]\nfinal class StdCalcEngine_Xvs_Extension\n{\n}",
                new[] { Method("nonHookable", "public void nonHookable()\n{\n    next nonHookable();\n}") },
                targetModelName: "XvsTargetModel");
            Assert.False(cocResult.IsValid);
            Assert.Contains(cocResult.Errors, e => e.Rule == "CocHookableFalse");

            var prePostResult = validator.Validate(
                "StdCalcEngineEventHandlers",
                "public final class StdCalcEngineEventHandlers\n{\n}",
                new[]
                {
                    Method("preNonHookable", "[PreHandlerFor(classStr(StdCalcEngine), methodStr(StdCalcEngine, nonHookable))]\npublic static void preNonHookable(XppPrePostArgs _args)\n{\n}"),
                    Method("postNonHookable", "[PostHandlerFor(classStr(StdCalcEngine), methodStr(StdCalcEngine, nonHookable))]\npublic static void postNonHookable(XppPrePostArgs _args)\n{\n}"),
                },
                targetModelName: "XvsTargetModel");
            Assert.False(prePostResult.IsValid);
            Assert.Equal(2, prePostResult.Errors.Count(e => e.Rule == "MethodNotHookable"));
        }

        [Fact]
        public void PrePostHandlerOnProtectedMethod_RejectedWithoutHookableTrue_AndAllowedWithHookableTrue()
        {
            var (world, validator) = CreateAgentValidatorFixture();
            world.AddClass(
                "StdOrderProcessor",
                ownerModel: "ApplicationSuite",
                methods: new[]
                {
                    Method("protectedDefault", "protected void protectedDefault()\n{\n}"),
                    Method("protectedHookable", "[Hookable(true)]\nprotected void protectedHookable()\n{\n}"),
                });

            var rejected = validator.Validate(
                "StdOrderHandlers",
                "public class StdOrderHandlers\n{\n}",
                new[]
                {
                    Method("onPreDefault", "[PreHandlerFor(classStr(StdOrderProcessor), methodStr(StdOrderProcessor, protectedDefault))]\npublic static void onPreDefault(XppPrePostArgs _args)\n{\n}"),
                },
                targetModelName: "XvsTargetModel");
            Assert.False(rejected.IsValid);
            Assert.Contains(rejected.Errors, e => e.Rule == "MethodNotHookable");

            var allowed = validator.Validate(
                "StdOrderHandlers",
                "public class StdOrderHandlers\n{\n}",
                new[]
                {
                    Method("onPostHookable", "[PostHandlerFor(classStr(StdOrderProcessor), methodStr(StdOrderProcessor, protectedHookable))]\npublic static void onPostHookable(XppPrePostArgs _args)\n{\n}"),
                },
                targetModelName: "XvsTargetModel");
            Assert.True(allowed.IsValid);
            Assert.Empty(allowed.Errors);
        }

        [Fact]
        public void SameModelSubscribesToDelegateIsAllowed_WhileSameModelEventHandlersAndCocAreRejectedForAgent()
        {
            var (world, validator) = CreateAgentValidatorFixture();
            world.AddClass(
                "XvsOwnJournalPoster",
                ownerModel: "XvsTargetModel",
                methods: new[]
                {
                    Method("postingDelegate", "delegate void postingDelegate(JournalId _journalId, NoYes _ok)\n{\n}", isDelegate: true),
                    Method("staticPostingDelegate", "static delegate void staticPostingDelegate(JournalId _journalId)\n{\n}", isDelegate: true),
                    Method("postJournal", "public void postJournal()\n{\n}"),
                });
            world.AddTable("XvsOwnJournalTable", ownerModel: "XvsTargetModel");
            var ownButton = new AxFormButtonControl { Name = "PostButton" };
            world.AddForm("XvsOwnJournalForm", ownerModel: "XvsTargetModel", controls: new AxFormControl[] { ownButton });

            // 1. Same-model [SubscribesTo] (both delegateStr and staticDelegateStr) -> ALLOWED!
            var delegateSub = validator.Validate(
                "XvsOwnJournalSubscribers",
                "public class XvsOwnJournalSubscribers\n{\n}",
                new[]
                {
                    Method("onPosting", "[SubscribesTo(classStr(XvsOwnJournalPoster), delegateStr(XvsOwnJournalPoster, postingDelegate))]\npublic static void onPosting(JournalId _journalId, NoYes _ok)\n{\n}"),
                    Method("onStaticPosting", "[SubscribesTo(classStr(XvsOwnJournalPoster), staticDelegateStr(XvsOwnJournalPoster, staticPostingDelegate))]\npublic static void onStaticPosting(JournalId _journalId)\n{\n}"),
                },
                targetModelName: "XvsTargetModel");
            Assert.True(delegateSub.IsValid);
            Assert.Empty(delegateSub.Errors);

            // 2. Same-model [DataEventHandler], [FormControlEventHandler], and [PostHandlerFor] -> REJECTED for Agent (even with spoofed UI flag)!
            var spoof = new OwnershipDecisionInput { ConfirmSameModelUiOverride = true };

            var dataHandler = validator.Validate(
                "XvsOwnTableHandler",
                "public class XvsOwnTableHandler\n{\n}",
                new[]
                {
                    Method("onInserting", "[DataEventHandler(tableStr(XvsOwnJournalTable), DataEventType::Inserting)]\npublic static void onInserting(Common _sender, DataEventArgs _e)\n{\n}"),
                },
                targetModelName: "XvsTargetModel",
                decision: spoof);
            Assert.False(dataHandler.IsValid);
            Assert.Contains(dataHandler.Errors, e => e.Rule == "OwnershipPolicyViolation" && e.Message.Contains("DataEventHandler"));

            var controlHandler = validator.Validate(
                "XvsOwnFormControlHandler",
                "public class XvsOwnFormControlHandler\n{\n}",
                new[]
                {
                    Method("onPostClicked", "[FormControlEventHandler(formControlStr(XvsOwnJournalForm, PostButton), FormControlEventType::Clicked)]\npublic static void onPostClicked(FormControl _sender, FormControlEventArgs _e)\n{\n}"),
                },
                targetModelName: "XvsTargetModel",
                decision: spoof);
            Assert.False(controlHandler.IsValid);
            Assert.Contains(controlHandler.Errors, e => e.Rule == "OwnershipPolicyViolation" && e.Message.Contains("Controls/PostButton"));

            var postHandler = validator.Validate(
                "XvsOwnPostHandler",
                "public class XvsOwnPostHandler\n{\n}",
                new[]
                {
                    Method("afterPost", "[PostHandlerFor(classStr(XvsOwnJournalPoster), methodStr(XvsOwnJournalPoster, postJournal))]\npublic static void afterPost(XppPrePostArgs _args)\n{\n}"),
                },
                targetModelName: "XvsTargetModel",
                decision: spoof);
            Assert.False(postHandler.IsValid);
            Assert.Contains(postHandler.Errors, e => e.Rule == "OwnershipPolicyViolation" && e.Message.Contains("postJournal"));
        }

        [Fact]
        public void SubTargetFormControlAndDataFieldCocAndEventHandlersValidateSubElementExistence()
        {
            var (world, validator) = CreateAgentValidatorFixture();
            world.AddTable("SalesLine", ownerModel: "ApplicationSuite", fields: new AxTableField[] { new AxTableFieldString { Name = "ItemId" } });
            var salesLineDs = new AxFormDataSourceRoot { Name = "SalesLine", Table = "SalesLine" };
            var headerBtn = new AxFormButtonControl { Name = "ButtonHeader" };
            world.AddForm("SalesTable", ownerModel: "ApplicationSuite", dataSources: new[] { salesLineDs }, controls: new AxFormControl[] { headerBtn });

            var validFieldCoc = validator.Validate(
                "SalesTable_SalesLine_ItemId_Xvs_Extension",
                "[ExtensionOf(formDataFieldStr(SalesTable, SalesLine, ItemId))]\nfinal class SalesTable_SalesLine_ItemId_Xvs_Extension\n{\n}",
                new[] { Method("modified", "public void modified()\n{\n    next modified();\n}") },
                targetModelName: "XvsTargetModel");
            Assert.True(validFieldCoc.IsValid);

            var missingControlCoc = validator.Validate(
                "SalesTable_MissingBtn_Xvs_Extension",
                "[ExtensionOf(formControlStr(SalesTable, NoSuchButton))]\nfinal class SalesTable_MissingBtn_Xvs_Extension\n{\n}",
                new[] { Method("clicked", "public void clicked()\n{\n    next clicked();\n}") },
                targetModelName: "XvsTargetModel");
            Assert.False(missingControlCoc.IsValid);
            Assert.Contains(missingControlCoc.Errors, e => e.Rule == "CocTargetMissing" && e.Message.Contains("NoSuchButton"));
        }
    }

    // ═══════════════════════════════════════════════════════════════════════════════
    // 4. Existing Complex Metadata Domain Rules Characterization (§2.2 #4 / §4.5 Tier 3)
    // ═══════════════════════════════════════════════════════════════════════════════

    public class MetadataDomainCharacterizationTests
    {
        [Theory]
        [InlineData("DateTime", "UtcDateTime")]
        [InlineData("datetime", "UtcDateTime")]
        [InlineData("UtcDateTime", "UtcDateTime")]
        [InlineData("utcdatetime", "UtcDateTime")]
        [InlineData("Int", "Int")]
        [InlineData("Int64", "Int64")]
        [InlineData("Real", "Real")]
        [InlineData("Date", "Date")]
        [InlineData("Enum", "Enum")]
        [InlineData("Container", "Container")]
        [InlineData("Guid", "Guid")]
        [InlineData("Time", "Time")]
        [InlineData("String", "String")]
        [InlineData(null, "String")]
        public void TableChanges_BaseTypeOfFieldDtoNormalizesDateTimeToUtcDateTimeAndAllFieldTypes(string inputType, string expectedBaseType)
        {
            string actual = (string)MetadataReflection.InvokeStatic(
                typeof(MetaModelBridge),
                "BaseTypeOfFieldDto",
                new FieldDto { Name = "SampleField", FieldType = inputType });

            Assert.Equal(expectedBaseType, actual);
        }

        [Fact]
        public void TableChanges_ValidateTableChangesRejectsBaseTypeChangeAndIndexOrRelationDependencies()
        {
            var world = new FakeMetadataWorld();
            world.AddModel("XvsModel", module: "XvsPkg", isCustom: true);
            var amountEdt = new AxEdtReal { Name = "AmountMST" };
            world.Edts["AmountMST"] = amountEdt;

            var codeField = new AxTableFieldString { Name = "GroupCode" };
            var stampedField = new AxTableFieldUtcDateTime { Name = "StampedAt" };
            var table = world.AddTable("XvsDemoGroup", ownerModel: "XvsModel", fields: new AxTableField[] { codeField, stampedField });

            var idx = new AxTableIndex { Name = "GroupCodeIdx" };
            MetadataReflection.AddItems(idx, "Fields", new AxTableIndexField { Name = "GroupCode", DataField = "GroupCode" });
            MetadataReflection.AddItems(table, "Indexes", idx);

            var rel = new AxTableRelation { Name = "StampedRel", RelatedTable = "XvsDemoGroup" };
            MetadataReflection.AddItems(rel, "Constraints", new AxTableRelationConstraintField { Name = "StampedAt_StampedAt", Field = "StampedAt", RelatedField = "StampedAt" });
            MetadataReflection.AddItems(table, "Relations", rel);

            var bridge = world.CreateBridge();

            // 1. Changing base type (String -> Int) or assigning Real EDT to String field is rejected.
            var typeChangeUpdate = new UpdateObjectRequest
            {
                ObjectType = "AxTable",
                ObjectName = "XvsDemoGroup",
                UpdateFields = new List<FieldDto>
                {
                    new FieldDto { Name = "GroupCode", FieldType = "Int", ExtendedDataType = "AmountMST" },
                },
            };
            string immutabilityError = (string)MetadataReflection.InvokeInstance(
                bridge,
                "ValidateTableChanges",
                "AxTable",
                "XvsDemoGroup",
                new List<FieldDto>(),
                typeChangeUpdate);
            Assert.NotNull(immutabilityError);
            Assert.Contains("base type cannot change (String -> Int)", immutabilityError);
            Assert.Contains("EDT 'AmountMST' is Real but the field is String", immutabilityError);

            // 2. Removing fields still referenced by an index or relation is rejected unless the index/relation is also removed/replaced.
            var blockedRemove = new UpdateObjectRequest
            {
                ObjectType = "AxTable",
                ObjectName = "XvsDemoGroup",
                RemoveFields = new List<string> { "GroupCode", "StampedAt" },
            };
            string depError = (string)MetadataReflection.InvokeInstance(
                bridge,
                "ValidateTableChanges",
                "AxTable",
                "XvsDemoGroup",
                new List<FieldDto>(),
                blockedRemove);
            Assert.NotNull(depError);
            Assert.Contains("index GroupCodeIdx uses it", depError);
            Assert.Contains("relation StampedRel uses it", depError);

            // 3. Removing the dependent index and relation in the same request succeeds cleanly.
            var cleanRemove = new UpdateObjectRequest
            {
                ObjectType = "AxTable",
                ObjectName = "XvsDemoGroup",
                RemoveFields = new List<string> { "GroupCode", "StampedAt" },
                RemoveIndexes = new List<string> { "GroupCodeIdx" },
                RemoveRelations = new List<string> { "StampedRel" },
            };
            Assert.Null(MetadataReflection.InvokeInstance(
                bridge,
                "ValidateTableChanges",
                "AxTable",
                "XvsDemoGroup",
                new List<FieldDto>(),
                cleanRemove));
        }

        [Fact]
        public void AxQuerySimple_RootAndEmbeddedDataSourcesWithRangesRoundTripViaTypedMetadataAndFullGraphJson()
        {
            const string inputJson = @"{
              ""Title"": ""@SYS1234"",
              ""DataSources"": [
                {
                  ""Name"": ""SalesTable"",
                  ""Table"": ""SalesTable"",
                  ""Ranges"": [
                    { ""Name"": ""SalesStatusRange"", ""Field"": ""SalesStatus"", ""Value"": ""OpenOrder"" }
                  ],
                  ""DataSources"": [
                    {
                      ""Name"": ""SalesLine"",
                      ""Table"": ""SalesLine"",
                      ""JoinMode"": ""InnerJoin"",
                      ""UseRelations"": ""Yes"",
                      ""Ranges"": [
                        { ""Name"": ""ItemIdRange"", ""Field"": ""ItemId"", ""Value"": ""A*"" }
                      ]
                    }
                  ]
                }
              ]
            }";

            var firstQuery = new AxQuerySimple { Name = "XvsOpenSalesQuery" };
            MetadataReflection.InvokeStatic(typeof(MetaModelBridge), "ApplyTypedMetadataGraph", firstQuery, "AxQuery", inputJson);

            var rootList = MetadataReflection.GetItems<AxQuerySimpleRootDataSource>(firstQuery, "DataSources");
            var rootDs = Assert.Single(rootList);
            Assert.IsType<AxQuerySimpleRootDataSource>(rootDs);
            Assert.Equal("SalesTable", rootDs.Name);
            Assert.Equal("SalesTable", rootDs.Table);
            var rootRange = Assert.Single(MetadataReflection.GetItems<AxQuerySimpleDataSourceRange>(rootDs, "Ranges"));
            Assert.Equal("SalesStatus", rootRange.Field);
            Assert.Equal("OpenOrder", rootRange.Value);

            var embeddedDs = Assert.Single(MetadataReflection.GetItems<AxQuerySimpleEmbeddedDataSource>(rootDs, "DataSources"));
            Assert.IsType<AxQuerySimpleEmbeddedDataSource>(embeddedDs);
            Assert.Equal("SalesLine", embeddedDs.Name);
            Assert.Equal("SalesLine", embeddedDs.Table);
            var childRange = Assert.Single(MetadataReflection.GetItems<AxQuerySimpleDataSourceRange>(embeddedDs, "Ranges"));
            Assert.Equal("ItemId", childRange.Field);
            Assert.Equal("A*", childRange.Value);

            // Serialize via BuildFullGraphJson and re-apply to a brand-new AxQuerySimple to guarantee lossless round-trip.
            string exportedJson = (string)MetadataReflection.InvokeStatic(typeof(MetaModelBridge), "BuildFullGraphJson", firstQuery);
            Assert.False(string.IsNullOrWhiteSpace(exportedJson));

            var roundTripped = new AxQuerySimple { Name = "XvsOpenSalesQueryCopy" };
            MetadataReflection.InvokeStatic(typeof(MetaModelBridge), "ApplyTypedMetadataGraph", roundTripped, "AxQuery", exportedJson);

            var rtRoot = Assert.Single(MetadataReflection.GetItems<AxQuerySimpleRootDataSource>(roundTripped, "DataSources"));
            Assert.Equal("SalesTable", rtRoot.Table);
            Assert.Equal("OpenOrder", Assert.Single(MetadataReflection.GetItems<AxQuerySimpleDataSourceRange>(rtRoot, "Ranges")).Value);

            var rtEmbedded = Assert.Single(MetadataReflection.GetItems<AxQuerySimpleEmbeddedDataSource>(rtRoot, "DataSources"));
            Assert.Equal("SalesLine", rtEmbedded.Table);
            Assert.Equal("InnerJoin", rtEmbedded.GetType().GetProperty("JoinMode").GetValue(rtEmbedded).ToString());
            Assert.Equal("A*", Assert.Single(MetadataReflection.GetItems<AxQuerySimpleDataSourceRange>(rtEmbedded, "Ranges")).Value);
        }

        [Fact]
        public void AxForm_ParseTypedMetadataToNodeStripsDesignName_AndUnknownNestedPropertyNamesAxFormDataSourceReferenced()
        {
            const string formJsonWithDesignName = @"{
              ""Name"": ""XvsDemoForm"",
              ""Design"": {
                ""Name"": ""Design"",
                ""Pattern"": ""SimpleList"",
                ""Caption"": ""@XvsLabels:DemoTitle"",
                ""Controls"": [
                  { ""Name"": ""MainGrid"", ""Type"": ""Grid"" }
                ]
              }
            }";

            var parsed = (Dictionary<string, object>)MetadataReflection.InvokeStatic(
                typeof(MetaModelBridge),
                "ParseTypedMetadataToNode",
                "AxForm",
                formJsonWithDesignName);
            var designDict = (Dictionary<string, object>)parsed["Design"];
            Assert.False(designDict.Keys.Any(k => string.Equals(k, "Name", StringComparison.OrdinalIgnoreCase)));
            Assert.Equal("SimpleList", designDict["Pattern"]);

            // FormDesignPropertyName routes Label -> Caption and Design scalar properties while ignoring AxForm-own or invalid keys.
            Assert.Equal("Caption", MetaModelBridge.FormDesignPropertyName("Label"));
            Assert.Equal("Caption", MetaModelBridge.FormDesignPropertyName("Caption"));
            Assert.Equal("Pattern", MetaModelBridge.FormDesignPropertyName("Pattern"));
            Assert.Null(MetaModelBridge.FormDesignPropertyName("Name"));
            Assert.Null(MetaModelBridge.FormDesignPropertyName("NoSuchDesignProperty"));

            // Passing root-only AllowEdit on ReferencedDataSources MUST fail pre-apply naming AxFormDataSourceReferenced!
            const string badReferencedDsJson = @"{
              ""DataSources"": [
                {
                  ""Name"": ""CustTable"",
                  ""Table"": ""CustTable"",
                  ""ReferencedDataSources"": [
                    {
                      ""Name"": ""DirPartyTable"",
                      ""Table"": ""DirPartyTable"",
                      ""JoinRelation"": ""DirPartyTable_FK"",
                      ""AllowEdit"": ""No""
                    }
                  ]
                }
              ]
            }";

            var targetForm = new AxForm { Name = "XvsBrokenForm" };
            var ex = Assert.Throws<InvalidOperationException>(() =>
                MetadataReflection.InvokeStatic(typeof(MetaModelBridge), "ApplyTypedMetadataGraph", targetForm, "AxForm", badReferencedDsJson));
            Assert.Contains("not a property of AxFormDataSourceReferenced", ex.Message);
            Assert.Contains("AllowEdit", ex.Message);
            Assert.Contains("Nothing was applied", ex.Message);
            Assert.Empty(MetadataReflection.GetItems<AxFormDataSourceRoot>(targetForm, "DataSources"));
        }

        [Fact]
        public void DataEntityExtensions_ResolveSourceFieldFollowsEntityToViewToExtendedTableField()
        {
            var world = new FakeMetadataWorld();
            world.AddModel("ApplicationSuite", module: "ApplicationSuite", isCustom: false);
            world.AddModel("XvsModel", module: "XvsPkg", isCustom: true);

            // Base table + table extension adding XvsCreditCode
            world.AddTable("CustTable", ownerModel: "ApplicationSuite", fields: new AxTableField[] { new AxTableFieldString { Name = "AccountNum" } });
            var extField = new AxTableFieldString { Name = "XvsCreditCode" };
            world.AddTableExtension("CustTable.XvsExt", ownerModel: "XvsModel", fields: new AxTableField[] { extField });

            // View reading from CustTable + mapped field CreditCode -> CustTable.XvsCreditCode
            var view = new AxView { Name = "XvsCustSummaryView" };
            view.ViewMetadata = new AxQuerySimple { Name = "XvsCustSummaryView" };
            MetadataReflection.AddItems(view.ViewMetadata, "DataSources", new AxQuerySimpleRootDataSource { Name = "CustTable", Table = "CustTable" });
            MetadataReflection.AddItems(view, "Fields", new AxViewFieldBound { Name = "CreditCode", DataSource = "CustTable", DataField = "XvsCreditCode" });
            world.Views["XvsCustSummaryView"] = view;

            // Parent entity reading from XvsCustSummaryView
            var parentEntity = world.AddDataEntity(
                "XvsCustSummaryEntity",
                ownerModel: "XvsModel",
                stagingTable: "XvsCustSummaryStaging",
                new AxQuerySimpleRootDataSource { Name = "SummaryView", Table = "XvsCustSummaryView" });
            MetadataReflection.AddItems(parentEntity, "Fields", new AxDataEntityViewMappedField
            {
                Name = "CustomerCreditCode",
                DataSource = "SummaryView",
                DataField = "CreditCode",
            });

            var bridge = world.CreateBridge();
            object resolution = MetadataReflection.InvokeInstance(bridge, "ResolveSourceField", "XvsCustSummaryEntity", "CustomerCreditCode", 0);
            Assert.True((bool)resolution.GetType().GetField("Found").GetValue(resolution));
            Assert.Same(extField, resolution.GetType().GetField("TableField").GetValue(resolution));
            string path = (string)resolution.GetType().GetField("Path").GetValue(resolution);
            Assert.Equal("XvsCustSummaryEntity.CustomerCreditCode -> XvsCustSummaryView.CreditCode -> CustTable.XvsCreditCode", path);
        }

        [Fact]
        public void EdtAndRelationsAndSecurityCharacterizationRulesHoldBeforeRefactoring()
        {
            var world = new FakeMetadataWorld();
            world.AddModel("XvsModel", module: "XvsPkg", isCustom: true);
            world.Edts["RecIdParentEdt"] = new AxEdtInt64 { Name = "RecIdParentEdt" };
            world.AddTable("XvsHeader", ownerModel: "XvsModel", fields: new AxTableField[] { new AxTableFieldString { Name = "HeaderId" } });
            world.AddTable("XvsLine", ownerModel: "XvsModel");
            world.DisplayMenuItems["XvsHeaderDisplay"] = new AxMenuItemDisplay { Name = "XvsHeaderDisplay" };

            var bridge = world.CreateBridge();
            var saveInfo = new ModelSaveInfo();

            // 1. CreateEdt subtype resolution: DateTime -> AxEdtUtcDateTime, Extends -> parent's AxEdtInt64, EnumType -> AxEdtEnum.
            var dtRes = (MetaModelResult)MetadataReflection.InvokeInstance(bridge, "CreateEdt", new CreateObjectRequest
            {
                ObjectType = "AxEdt",
                ObjectName = "XvsStampedEdt",
                Properties = new Dictionary<string, string> { ["EdtType"] = "DateTime" },
            }, saveInfo);
            Assert.True(dtRes.Success);
            Assert.IsType<AxEdtUtcDateTime>(world.Edts["XvsStampedEdt"]);

            var extRes = (MetaModelResult)MetadataReflection.InvokeInstance(bridge, "CreateEdt", new CreateObjectRequest
            {
                ObjectType = "AxEdt",
                ObjectName = "XvsChildRecIdEdt",
                Properties = new Dictionary<string, string> { ["Extends"] = "RecIdParentEdt" },
            }, saveInfo);
            Assert.True(extRes.Success);
            Assert.IsType<AxEdtInt64>(world.Edts["XvsChildRecIdEdt"]);

            var enumRes = (MetaModelResult)MetadataReflection.InvokeInstance(bridge, "CreateEdt", new CreateObjectRequest
            {
                ObjectType = "AxEdt",
                ObjectName = "XvsStatusEdt",
                Properties = new Dictionary<string, string> { ["EnumType"] = "NoYes" },
            }, saveInfo);
            Assert.True(enumRes.Success);
            Assert.IsType<AxEdtEnum>(world.Edts["XvsStatusEdt"]);

            // 2. ValidateRelations checks related table existence and both constraint endpoints (including newFields in same request).
            string okRel = (string)MetadataReflection.InvokeInstance(
                bridge,
                "ValidateRelations",
                "XvsLine",
                new List<FieldDto> { new FieldDto { Name = "HeaderRef", FieldType = "String" } },
                new List<RelationDto>
                {
                    new RelationDto
                    {
                        Name = "XvsHeaderRel",
                        RelatedTable = "XvsHeader",
                        Constraints = new List<RelationConstraintDto> { new RelationConstraintDto { Field = "HeaderRef", RelatedField = "HeaderId" } },
                    },
                });
            Assert.Null(okRel);

            string badRel = (string)MetadataReflection.InvokeInstance(
                bridge,
                "ValidateRelations",
                "XvsLine",
                new List<FieldDto>(),
                new List<RelationDto>
                {
                    new RelationDto
                    {
                        Name = "BrokenRel",
                        RelatedTable = "XvsHeader",
                        Constraints = new List<RelationConstraintDto> { new RelationConstraintDto { Field = "MissingLocal", RelatedField = "MissingTarget" } },
                    },
                });
            Assert.NotNull(badRel);
            Assert.Contains("field 'MissingLocal' is not on XvsLine", badRel);
            Assert.Contains("field 'MissingTarget' is not on XvsHeader", badRel);

            // 3. ValidateSecurityRequest checks entry point target existence and grant names.
            string validSec = (string)MetadataReflection.InvokeInstance(
                bridge,
                "ValidateSecurityRequest",
                new UpdateObjectRequest
                {
                    ObjectType = "AxSecurityPrivilege",
                    ObjectName = "XvsHeaderView",
                    EntryPoints = new List<EntryPointDto>
                    {
                        new EntryPointDto { Name = "XvsHeaderDisplay", ObjectType = "MenuItemDisplay", ObjectName = "XvsHeaderDisplay", Grant = "Read,Update" },
                    },
                },
                null);
            Assert.Null(validSec);

            string invalidSec = (string)MetadataReflection.InvokeInstance(
                bridge,
                "ValidateSecurityRequest",
                new UpdateObjectRequest
                {
                    ObjectType = "AxSecurityPrivilege",
                    ObjectName = "XvsHeaderView",
                    Privileges = new List<string> { "NotAllowedOnPrivilege" },
                    EntryPoints = new List<EntryPointDto>
                    {
                        new EntryPointDto { Name = "MissingItem", ObjectType = "MenuItemDisplay", ObjectName = "NoSuchMenuItem", Grant = "BogusGrant" },
                    },
                },
                null);
            Assert.NotNull(invalidSec);
            Assert.Contains("privileges apply only to AxSecurityDuty", invalidSec);
            Assert.Contains("MenuItemDisplay 'NoSuchMenuItem' not found", invalidSec);
            Assert.Contains("unknown grant 'BogusGrant'", invalidSec);
        }

        [Fact]
        public void FormExtensionControlModificationsAndQueryDynamicFieldsGuardHold()
        {
            var world = new FakeMetadataWorld();
            world.AddModel("ApplicationSuite", module: "ApplicationSuite", isCustom: false);
            world.AddModel("XvsModel", module: "XvsPkg", isCustom: true);

            var baseFieldCtl = new AxFormStringControl { Name = "AccountNum", DataSource = "CustTable", DataField = "AccountNum" };
            world.AddForm("CustTable", ownerModel: "ApplicationSuite", controls: new AxFormControl[] { baseFieldCtl });

            var ownExtCtl = new AxFormExtensionControl
            {
                Name = "XvsAddedGroupEntry",
                FormControl = new AxFormButtonControl { Name = "XvsOwnButton" },
            };
            var formExt = new AxFormExtension { Name = "CustTable.XvsExt" };
            MetadataReflection.AddItems(formExt, "Controls", ownExtCtl);
            world.FormExtensions["CustTable.XvsExt"] = formExt;

            var bridge = world.CreateBridge();
            object effective = MetadataReflection.InvokeInstance(bridge, "BuildEffectiveForm", "CustTable", null, null);

            var modErrors = new List<string>();
            MetadataReflection.InvokeStatic(
                typeof(MetaModelBridge),
                "ValidateControlModifications",
                effective,
                new UpdateObjectRequest
                {
                    ObjectType = "AxFormExtension",
                    ObjectName = "CustTable.XvsExt",
                    ControlModifications = new List<ControlModificationDto>
                    {
                        new ControlModificationDto
                        {
                            Name = "AccountNum",
                            Properties = new Dictionary<string, string> { ["Visible"] = "No", ["DataField"] = "Blocked" },
                        },
                        new ControlModificationDto
                        {
                            Name = "XvsOwnButton",
                            Properties = new Dictionary<string, string> { ["Visible"] = "No" },
                        },
                    },
                },
                modErrors);

            Assert.Contains(modErrors, e => e.Contains("DataField") && e.Contains("UnsupportedPropertyForModification"));
            Assert.Contains(modErrors, e => e.Contains("XvsOwnButton") && e.Contains("updateControls"));

            // Query DTO DynamicFields = false with empty Fields is rejected (FieldListEmpty guard).
            var query = new AxQuerySimple { Name = "XvsEmptyFieldsQuery" };
            var emptyFieldsEx = Assert.Throws<InvalidOperationException>(() =>
                MetadataReflection.InvokeStatic(
                    typeof(MetaModelBridge),
                    "ApplyQueryDataSources",
                    query,
                    new List<QueryDataSourceDto>
                    {
                        new QueryDataSourceDto { Name = "CustTable", Table = "CustTable", DynamicFields = false },
                    }));
            Assert.Contains("FieldListEmpty", emptyFieldsEx.Message);
        }
    }
}
