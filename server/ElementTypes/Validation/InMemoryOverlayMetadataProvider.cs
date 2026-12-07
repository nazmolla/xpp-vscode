using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Remoting;
using System.Runtime.Remoting.Messaging;
using System.Runtime.Remoting.Proxies;
using System.Threading;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using Microsoft.Dynamics.AX.Metadata.Storage;

namespace XppVsCode.Server.ElementTypes
{
    /// <summary>
    /// Single unsaved element overlaid in memory on top of the disk <see cref="IMetadataProvider"/>.
    /// </summary>
    public sealed class OverlayEntry
    {
        public OverlayEntry(string objectType, string objectName, object instance, ModelInfo modelInfo = null, byte[] contentBytes = null)
        {
            if (string.IsNullOrWhiteSpace(objectType)) throw new ArgumentNullException(nameof(objectType));
            if (string.IsNullOrWhiteSpace(objectName)) throw new ArgumentNullException(nameof(objectName));
            Instance = instance ?? throw new ArgumentNullException(nameof(instance));
            ObjectType = objectType.Trim();
            ObjectName = objectName.Trim();
            ModelInfo = modelInfo;
            ContentBytes = contentBytes;
        }

        public string ObjectType { get; }
        public string ObjectName { get; }
        public object Instance { get; }
        public ModelInfo ModelInfo { get; }
        public byte[] ContentBytes { get; }
    }

    /// <summary>
    /// Wraps a real <see cref="IMetadataProvider"/> using .NET Framework 4.8's <see cref="RealProxy"/>
    /// so platform <c>Validator&lt;T&gt;</c> and <c>ExtensionLoader&lt;T&gt;</c> classes observe unsaved
    /// candidate elements (<c>Read</c>, <c>Exists</c>, <c>GetPrimaryKeys</c>, <c>GetPrimaryKeysFilteredByType</c>,
    /// <c>GetPrimaryKeysWithModelInfo</c>, <c>ListObjects</c>, <c>ListObjectsForModel</c>, <c>GetModelInfo</c>,
    /// and <c>this[Type]</c>) without writing a single byte to disk.
    /// </summary>
    public sealed class InMemoryOverlayMetadataProvider
    {
        private readonly IMetadataProvider _inner;
        private readonly IElementTypeRegistry _registry;
        private readonly Dictionary<string, Dictionary<string, OverlayEntry>> _overlaysByProviderProp =
            new Dictionary<string, Dictionary<string, OverlayEntry>>(StringComparer.Ordinal);
        private readonly Dictionary<Type, Dictionary<string, OverlayEntry>> _overlaysByElementType =
            new Dictionary<Type, Dictionary<string, OverlayEntry>>();
        private readonly ConcurrentDictionary<string, object> _subProviderProxies =
            new ConcurrentDictionary<string, object>(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<Type, IMetadataObjectProvider> _objectProviderProxies =
            new ConcurrentDictionary<Type, IMetadataObjectProvider>();
        private readonly IMetadataProvider _transparentProvider;

        public InMemoryOverlayMetadataProvider(
            IMetadataProvider inner,
            IEnumerable<OverlayEntry> entries = null,
            IElementTypeRegistry registry = null)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _registry = registry ?? new ElementTypeRegistry();

            if (entries != null)
            {
                foreach (var entry in entries)
                {
                    if (entry != null)
                        Overlay(entry);
                }
            }

            _transparentProvider = (IMetadataProvider)new ProviderRootProxy(this).GetTransparentProxy();
        }

        public IMetadataProvider Inner => _inner;

        public IMetadataProvider AsProvider() => _transparentProvider;

        public static IMetadataProvider Wrap(IMetadataProvider inner, params OverlayEntry[] entries) =>
            new InMemoryOverlayMetadataProvider(inner, entries).AsProvider();

        public InMemoryOverlayMetadataProvider Overlay(string objectType, string objectName, object candidate, ModelInfo modelInfo = null) =>
            Overlay(new OverlayEntry(objectType, objectName, candidate, modelInfo));

        public InMemoryOverlayMetadataProvider Overlay(OverlayEntry entry)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));

            if (!_registry.TryGetProviderMapping(entry.ObjectType, out var mapping)
                && !_registry.TryGetProviderMapping(entry.Instance.GetType().Name, out mapping))
            {
                throw new ArgumentException("Unknown provider mapping for overlay objectType '" + entry.ObjectType + "'.");
            }

            if (!_overlaysByProviderProp.TryGetValue(mapping.ProviderPropertyName, out var byName))
            {
                byName = new Dictionary<string, OverlayEntry>(StringComparer.OrdinalIgnoreCase);
                _overlaysByProviderProp[mapping.ProviderPropertyName] = byName;
            }
            byName[entry.ObjectName] = entry;

            // Index by both canonical provider element type (e.g. AxEdt, AxQuery) and runtime concrete type (e.g. AxEdtString, AxQuerySimple)
            // so provider[typeof(AxEdt)] and provider[typeof(AxEdtString)] both see the overlaid candidate!
            foreach (Type typeKey in new[] { mapping.ElementClrType, entry.Instance.GetType() }.Distinct())
            {
                if (!_overlaysByElementType.TryGetValue(typeKey, out var typeMap))
                {
                    typeMap = new Dictionary<string, OverlayEntry>(StringComparer.OrdinalIgnoreCase);
                    _overlaysByElementType[typeKey] = typeMap;
                }
                typeMap[entry.ObjectName] = entry;
            }

            _subProviderProxies.Clear();
            _objectProviderProxies.Clear();
            return this;
        }

        private object GetSubProviderProxyOrInner(PropertyInfo providerProp, object innerSubProvider)
        {
            if (innerSubProvider == null) return null;
            if (!_overlaysByProviderProp.TryGetValue(providerProp.Name, out var overlays) || overlays.Count == 0)
                return innerSubProvider;

            return _subProviderProxies.GetOrAdd(
                providerProp.Name,
                _ => SubProviderOverlayFactory.CreateProxy(providerProp.PropertyType, innerSubProvider, overlays));
        }

        private IMetadataObjectProvider GetObjectProviderProxyOrInner(Type requestedType, IMetadataObjectProvider innerObjProvider)
        {
            if (innerObjProvider == null || requestedType == null) return innerObjProvider;
            if (!_overlaysByElementType.TryGetValue(requestedType, out var overlays) || overlays.Count == 0)
            {
                // Also check if requestedType is assignable from any overlaid concrete type.
                var matching = new Dictionary<string, OverlayEntry>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in _overlaysByElementType)
                {
                    if (requestedType.IsAssignableFrom(kv.Key))
                    {
                        foreach (var entryKv in kv.Value)
                            matching[entryKv.Key] = entryKv.Value;
                    }
                }
                if (matching.Count == 0)
                    return innerObjProvider;
                overlays = matching;
            }

            var captured = overlays;
            return _objectProviderProxies.GetOrAdd(
                requestedType,
                _ => (IMetadataObjectProvider)SubProviderOverlayFactory.CreateProxy(typeof(IMetadataObjectProvider), innerObjProvider, captured));
        }

        // ── RealProxy for IMetadataProvider ──

        private sealed class ProviderRootProxy : RealProxy, IRemotingTypeInfo
        {
            private readonly InMemoryOverlayMetadataProvider _owner;

            public ProviderRootProxy(InMemoryOverlayMetadataProvider owner)
                : base(typeof(IMetadataProvider))
            {
                _owner = owner;
            }

            public string TypeName
            {
                get => _owner._inner.GetType().FullName;
                set { }
            }

            public bool CanCastTo(Type fromType, object o)
            {
                if (fromType == null) return false;
                if (fromType.IsAssignableFrom(typeof(IMetadataProvider))) return true;
                if (!RemotingServices.IsTransparentProxy(_owner._inner))
                    return fromType.IsAssignableFrom(_owner._inner.GetType());
                return RemotingServices.GetRealProxy(_owner._inner) is IRemotingTypeInfo rti
                    && rti.CanCastTo(fromType, _owner._inner);
            }

            public override IMessage Invoke(IMessage msg)
            {
                var mcm = (IMethodCallMessage)msg;
                var method = (MethodInfo)mcm.MethodBase;
                object[] args = mcm.Args;

                try
                {
                    if (method.Name == "get_Item" && args.Length == 1 && args[0] is Type itemType)
                    {
                        var innerObjProv = _owner._inner[itemType];
                        object wrapped = _owner.GetObjectProviderProxyOrInner(itemType, innerObjProv);
                        return new ReturnMessage(wrapped, null, 0, mcm.LogicalCallContext, mcm);
                    }

                    if (method.Name.StartsWith("get_", StringComparison.Ordinal) && args.Length == 0)
                    {
                        string propName = method.Name.Substring(4);
                        var prop = typeof(IMetadataProvider).GetProperty(propName, BindingFlags.Public | BindingFlags.Instance);
                        object innerSub = method.Invoke(_owner._inner, null);
                        if (prop != null)
                        {
                            object wrappedSub = _owner.GetSubProviderProxyOrInner(prop, innerSub);
                            return new ReturnMessage(wrappedSub, null, 0, mcm.LogicalCallContext, mcm);
                        }
                        return new ReturnMessage(innerSub, null, 0, mcm.LogicalCallContext, mcm);
                    }

                    if (method.Name == "GetEnumerator" && args.Length == 0)
                    {
                        var list = new List<IMetadataObjectProvider>();
                        foreach (var innerItem in _owner._inner)
                        {
                            Type mType = innerItem?.MetadataType;
                            list.Add(_owner.GetObjectProviderProxyOrInner(mType, innerItem));
                        }
                        object enumerator = method.ReturnType.IsGenericType
                            ? (object)list.GetEnumerator()
                            : ((IEnumerable)list).GetEnumerator();
                        return new ReturnMessage(enumerator, null, 0, mcm.LogicalCallContext, mcm);
                    }

                    object ret = method.Invoke(_owner._inner, args);
                    return BuildReturnMessage(ret, method, args, mcm);
                }
                catch (TargetInvocationException tie)
                {
                    return new ReturnMessage(tie.InnerException ?? tie, mcm);
                }
                catch (Exception ex)
                {
                    return new ReturnMessage(ex, mcm);
                }
            }
        }

        // ── Reflection.Emit Interface Proxy for IMeta*Provider and IMetadataObjectProvider ──
        // Avoids .NET Framework 4.8 RealProxy.ValidateReturnArg System.__Canon InvalidCastException on generic Read() -> T!

        private static class SubProviderOverlayFactory
        {
            private static readonly Lazy<ModuleBuilder> DynamicModule = new Lazy<ModuleBuilder>(() =>
            {
                var asmName = new AssemblyName("XppVsCode.Server.DynamicOverlayProxies");
                var asmBuilder = AppDomain.CurrentDomain.DefineDynamicAssembly(asmName, AssemblyBuilderAccess.Run);
                return asmBuilder.DefineDynamicModule("MainModule");
            });

            private static readonly object EmitLock = new object();
            private static readonly ConcurrentDictionary<string, Func<Func<MethodInfo, object[], object>, object>> ProxyFactories =
                new ConcurrentDictionary<string, Func<Func<MethodInfo, object[], object>, object>>(StringComparer.Ordinal);

            private static int _typeCounter;

            public static object CreateProxy(
                Type primaryInterfaceType,
                object innerSubProvider,
                IReadOnlyDictionary<string, OverlayEntry> overlays)
            {
                var interfaces = CollectPublicInterfaces(primaryInterfaceType, innerSubProvider);
                string cacheKey = string.Join("|", interfaces.Select(i => i.AssemblyQualifiedName).OrderBy(s => s, StringComparer.Ordinal));
                if (!ProxyFactories.TryGetValue(cacheKey, out var factory))
                {
                    lock (EmitLock)
                    {
                        if (!ProxyFactories.TryGetValue(cacheKey, out factory))
                        {
                            factory = BuildProxyFactory(interfaces);
                            ProxyFactories[cacheKey] = factory;
                        }
                    }
                }
                var handler = new SubProviderCallHandler(innerSubProvider, overlays);
                return factory(handler.Invoke);
            }

            private static Type[] CollectPublicInterfaces(Type primaryInterface, object innerTarget)
            {
                var set = new HashSet<Type>();
                void AddWithParents(Type iface)
                {
                    if (iface == null || !iface.IsInterface || !iface.IsVisible) return;
                    if (!set.Add(iface)) return;
                    foreach (var parent in iface.GetInterfaces())
                        AddWithParents(parent);
                }

                AddWithParents(primaryInterface);
                if (innerTarget != null && !RemotingServices.IsTransparentProxy(innerTarget))
                {
                    foreach (var iface in innerTarget.GetType().GetInterfaces())
                        AddWithParents(iface);
                }
                return set.OrderBy(t => t.FullName, StringComparer.Ordinal).ToArray();
            }

            private static Func<Func<MethodInfo, object[], object>, object> BuildProxyFactory(Type[] interfaces)
            {
                int id = Interlocked.Increment(ref _typeCounter);
                var tb = DynamicModule.Value.DefineType(
                    "OverlaySubProviderProxy_" + id,
                    TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.Sealed,
                    typeof(object),
                    interfaces);

                var handlerField = tb.DefineField("_handler", typeof(Func<MethodInfo, object[], object>), FieldAttributes.Private | FieldAttributes.InitOnly);
                var methodsField = tb.DefineField("_methods", typeof(MethodInfo[]), FieldAttributes.Public | FieldAttributes.Static);

                // Constructor(Func<MethodInfo, object[], object> handler)
                var ctor = tb.DefineConstructor(
                    MethodAttributes.Public,
                    CallingConventions.Standard,
                    new[] { typeof(Func<MethodInfo, object[], object>) });
                var ctorIl = ctor.GetILGenerator();
                ctorIl.Emit(OpCodes.Ldarg_0);
                ctorIl.Emit(OpCodes.Call, typeof(object).GetConstructor(Type.EmptyTypes));
                ctorIl.Emit(OpCodes.Ldarg_0);
                ctorIl.Emit(OpCodes.Ldarg_1);
                ctorIl.Emit(OpCodes.Stfld, handlerField);
                ctorIl.Emit(OpCodes.Ret);

                var invokeDelegate = typeof(Func<MethodInfo, object[], object>).GetMethod("Invoke");
                var castOrDefaultOpen = typeof(OverlayProxyRuntimeHelpers).GetMethod(nameof(OverlayProxyRuntimeHelpers.CastOrDefault), BindingFlags.Public | BindingFlags.Static);

                var allMethods = new List<MethodInfo>();
                foreach (Type iface in interfaces)
                {
                    foreach (MethodInfo ifaceMethod in iface.GetMethods())
                    {
                        int methodIndex = allMethods.Count;
                        allMethods.Add(ifaceMethod);

                        var parameters = ifaceMethod.GetParameters();
                        Type[] paramTypes = parameters.Select(p => p.ParameterType).ToArray();

                        var mb = tb.DefineMethod(
                            iface.FullName + "." + ifaceMethod.Name + "_" + methodIndex,
                            MethodAttributes.Private | MethodAttributes.HideBySig | MethodAttributes.NewSlot | MethodAttributes.Virtual | MethodAttributes.Final,
                            ifaceMethod.ReturnType,
                            paramTypes);

                        var il = mb.GetILGenerator();
                        var argsLocal = il.DeclareLocal(typeof(object[]));
                        var retLocal = il.DeclareLocal(typeof(object));

                        // object[] args = new object[paramTypes.Length];
                        il.Emit(OpCodes.Ldc_I4, paramTypes.Length);
                        il.Emit(OpCodes.Newarr, typeof(object));
                        il.Emit(OpCodes.Stloc, argsLocal);

                        for (int i = 0; i < parameters.Length; i++)
                        {
                            Type pt = paramTypes[i];
                            if (pt.IsByRef)
                            {
                                if (!parameters[i].IsOut)
                                {
                                    Type elemType = pt.GetElementType();
                                    il.Emit(OpCodes.Ldloc, argsLocal);
                                    il.Emit(OpCodes.Ldc_I4, i);
                                    il.Emit(OpCodes.Ldarg, i + 1);
                                    il.Emit(OpCodes.Ldobj, elemType);
                                    il.Emit(OpCodes.Box, elemType);
                                    il.Emit(OpCodes.Stelem_Ref);
                                }
                            }
                            else
                            {
                                il.Emit(OpCodes.Ldloc, argsLocal);
                                il.Emit(OpCodes.Ldc_I4, i);
                                il.Emit(OpCodes.Ldarg, i + 1);
                                if (pt.IsValueType)
                                    il.Emit(OpCodes.Box, pt);
                                il.Emit(OpCodes.Stelem_Ref);
                            }
                        }

                        // object ret = _handler(_methods[methodIndex], args);
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldfld, handlerField);
                        il.Emit(OpCodes.Ldsfld, methodsField);
                        il.Emit(OpCodes.Ldc_I4, methodIndex);
                        il.Emit(OpCodes.Ldelem_Ref);
                        il.Emit(OpCodes.Ldloc, argsLocal);
                        il.Emit(OpCodes.Callvirt, invokeDelegate);
                        il.Emit(OpCodes.Stloc, retLocal);

                        // Copy back any ref/out parameters.
                        for (int i = 0; i < parameters.Length; i++)
                        {
                            Type pt = paramTypes[i];
                            if (!pt.IsByRef) continue;
                            Type elemType = pt.GetElementType();
                            il.Emit(OpCodes.Ldarg, i + 1);
                            il.Emit(OpCodes.Ldloc, argsLocal);
                            il.Emit(OpCodes.Ldc_I4, i);
                            il.Emit(OpCodes.Ldelem_Ref);
                            il.Emit(OpCodes.Call, castOrDefaultOpen.MakeGenericMethod(elemType));
                            il.Emit(OpCodes.Stobj, elemType);
                        }

                        if (ifaceMethod.ReturnType != typeof(void))
                        {
                            il.Emit(OpCodes.Ldloc, retLocal);
                            il.Emit(OpCodes.Call, castOrDefaultOpen.MakeGenericMethod(ifaceMethod.ReturnType));
                        }
                        il.Emit(OpCodes.Ret);

                        tb.DefineMethodOverride(mb, ifaceMethod);
                    }
                }

                Type builtType = tb.CreateType();
                builtType.GetField("_methods", BindingFlags.Public | BindingFlags.Static).SetValue(null, allMethods.ToArray());
                var builtCtor = builtType.GetConstructor(new[] { typeof(Func<MethodInfo, object[], object>) });
                return fn => builtCtor.Invoke(new object[] { fn });
            }
        }

        private sealed class SubProviderCallHandler
        {
            private readonly object _innerSubProvider;
            private readonly IReadOnlyDictionary<string, OverlayEntry> _overlays;

            public SubProviderCallHandler(object innerSubProvider, IReadOnlyDictionary<string, OverlayEntry> overlays)
            {
                _innerSubProvider = innerSubProvider;
                _overlays = overlays;
            }

            public object Invoke(MethodInfo method, object[] args)
            {
                try
                {
                    switch (method.Name)
                    {
                        case "Exists" when args.Length == 1 && args[0] is string existsName:
                            if (_overlays.ContainsKey(existsName))
                                return true;
                            break;

                        case "ExistsContent" when args.Length >= 1 && args[0] is INamedObject contentOwner:
                            if (_overlays.TryGetValue(contentOwner.Name ?? "", out var existsContentEntry) && existsContentEntry.ContentBytes != null)
                                return true;
                            break;

                        case "GetContent" when args.Length >= 1 && args[0] is INamedObject getContentOwner:
                            if (_overlays.TryGetValue(getContentOwner.Name ?? "", out var getContentEntry) && getContentEntry.ContentBytes != null)
                                return new System.IO.MemoryStream(getContentEntry.ContentBytes, writable: false);
                            break;

                        case "Read" when args.Length >= 1 && args[0] is string readName:
                            if (_overlays.TryGetValue(readName, out var readEntry))
                            {
                                object cloned = CloneOverlayInstance(readEntry.Instance);
                                var parameters = method.GetParameters();
                                for (int i = 0; i < parameters.Length; i++)
                                {
                                    if (parameters[i].ParameterType.IsByRef
                                        && parameters[i].ParameterType.GetElementType() == typeof(MetaReadHeader))
                                    {
                                        args[i] = new MetaReadHeader { Name = readEntry.ObjectName };
                                    }
                                }
                                return cloned;
                            }
                            break;

                        case "GetModelInfo" when args.Length == 1 && args[0] is string modelTargetName:
                            if (_overlays.TryGetValue(modelTargetName, out var modelEntry))
                                return BuildModelInfoCollection(modelEntry, method, args);
                            break;

                        case "GetPrimaryKeys" when args.Length == 0:
                            {
                                var innerKeys = (InvokeOnTarget(_innerSubProvider, method, null) as IList<string>) ?? new List<string>();
                                return MergeNames(innerKeys, _overlays.Values.Select(e => e.ObjectName));
                            }

                        case "GetPrimaryKeysFilteredByType" when args.Length == 1 && args[0] is string filterTypeName:
                            {
                                var innerKeys = (InvokeOnTarget(_innerSubProvider, method, args) as IList<string>) ?? new List<string>();
                                var matchingNames = _overlays.Values
                                    .Where(e => string.Equals(e.Instance.GetType().Name, filterTypeName, StringComparison.OrdinalIgnoreCase))
                                    .Select(e => e.ObjectName);
                                return MergeNames(innerKeys, matchingNames);
                            }

                        case "GetPrimaryKeysWithModelInfo" when args.Length == 0:
                            {
                                var innerTuples = (InvokeOnTarget(_innerSubProvider, method, null) as IList<Tuple<string, ModelInfoCollection>>)
                                    ?? new List<Tuple<string, ModelInfoCollection>>();
                                var resultList = new List<Tuple<string, ModelInfoCollection>>(innerTuples.Count + _overlays.Count);
                                var replaced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                                foreach (var t in innerTuples)
                                {
                                    if (t != null && _overlays.TryGetValue(t.Item1, out var ov))
                                    {
                                        resultList.Add(Tuple.Create(ov.ObjectName, CreateSingleModelCollection(ov.ModelInfo, t.Item2)));
                                        replaced.Add(ov.ObjectName);
                                    }
                                    else
                                    {
                                        resultList.Add(t);
                                    }
                                }

                                foreach (var ov in _overlays.Values)
                                {
                                    if (!replaced.Contains(ov.ObjectName))
                                        resultList.Add(Tuple.Create(ov.ObjectName, CreateSingleModelCollection(ov.ModelInfo, null)));
                                }

                                return resultList;
                            }

                        case "ListObjects" when args.Length == 1 && args[0] is string moduleName:
                            {
                                var innerList = (InvokeOnTarget(_innerSubProvider, method, args) as IList<string>) ?? new List<string>();
                                var matching = _overlays.Values
                                    .Where(e => e.ModelInfo != null && string.Equals(e.ModelInfo.Module, moduleName, StringComparison.OrdinalIgnoreCase))
                                    .Select(e => e.ObjectName);
                                return MergeNames(innerList, matching);
                            }

                        case "ListObjectsForModel" when args.Length == 1 && args[0] is string modelName:
                            {
                                var innerList = (InvokeOnTarget(_innerSubProvider, method, args) as IList<string>) ?? new List<string>();
                                var matching = _overlays.Values
                                    .Where(e => e.ModelInfo != null && string.Equals(e.ModelInfo.Name, modelName, StringComparison.OrdinalIgnoreCase))
                                    .Select(e => e.ObjectName);
                                return MergeNames(innerList, matching);
                            }
                    }

                    return InvokeOnTarget(_innerSubProvider, method, args);
                }
                catch (TargetInvocationException tie) when (tie.InnerException != null)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
                    throw;
                }
            }

            private static object InvokeOnTarget(object target, MethodInfo method, object[] args)
            {
                if (target == null) throw new ArgumentNullException(nameof(target));
                return method.Invoke(target, args);
            }

            private ModelInfoCollection BuildModelInfoCollection(OverlayEntry entry, MethodInfo getModelInfoMethod, object[] args)
            {
                ModelInfoCollection existing = null;
                try { existing = InvokeOnTarget(_innerSubProvider, getModelInfoMethod, args) as ModelInfoCollection; }
                catch { }
                return CreateSingleModelCollection(entry.ModelInfo, existing);
            }

            private static ModelInfoCollection CreateSingleModelCollection(ModelInfo overlayModel, ModelInfoCollection fallback)
            {
                if (overlayModel != null)
                {
                    var col = new ModelInfoCollection();
                    col.Add(overlayModel);
                    return col;
                }
                return fallback ?? new ModelInfoCollection();
            }

            private static IList<string> MergeNames(IList<string> baseNames, IEnumerable<string> overlayNames)
            {
                var list = new List<string>(baseNames.Count + 4);
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string n in baseNames)
                {
                    list.Add(n);
                    if (n != null) seen.Add(n);
                }
                foreach (string ov in overlayNames)
                {
                    if (!string.IsNullOrEmpty(ov) && seen.Add(ov))
                        list.Add(ov);
                }
                return list;
            }

            private static object CloneOverlayInstance(object instance)
            {
                if (instance == null) return null;
                try
                {
                    MethodInfo genericClone = typeof(ObjectCloner)
                        .GetMethods(BindingFlags.Public | BindingFlags.Static)
                        .FirstOrDefault(m => m.Name == "MakeCopy" && m.IsGenericMethodDefinition);
                    if (genericClone != null)
                        return genericClone.MakeGenericMethod(instance.GetType()).Invoke(null, new[] { instance });
                }
                catch
                {
                    // Fall back to returning the candidate reference if a type is not DataContract-clonable.
                }
                return instance;
            }
        }

        private static ReturnMessage BuildReturnMessage(
            object returnValue,
            MethodInfo method,
            object[] args,
            IMethodCallMessage mcm)
        {
            var parameters = method.GetParameters();
            bool hasByRef = false;
            for (int i = 0; i < parameters.Length; i++)
            {
                if (parameters[i].ParameterType.IsByRef) { hasByRef = true; break; }
            }

            return hasByRef
                ? new ReturnMessage(returnValue, args, args.Length, mcm.LogicalCallContext, mcm)
                : new ReturnMessage(returnValue, null, 0, mcm.LogicalCallContext, mcm);
        }
    }

    public static class OverlayProxyRuntimeHelpers
    {
        public static T CastOrDefault<T>(object value) =>
            value == null ? default : (T)value;
    }
}
