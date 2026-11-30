using System;
using System.Collections.Generic;
using System.ComponentModel.Composition.Hosting;
using System.IO;
using System.Linq;
using System.Reflection;
using MaxRumsey.PluginUpdater.Diagnostics;
using vatsys.Plugin;

namespace MaxRumsey.PluginUpdater.Interop
{
    /// <summary>
    /// Reflection into vatSys's internal plugin host (<c>vatsys.Plugin.Plugins</c> / <c>vatsys.Plugin.Plugin</c>).
    /// <para>
    /// vatSys internals can change between releases. Members are resolved lazily and by type rather than by
    /// compiler-generated names. If anything expected is missing, <see cref="IsSupported"/> is false and
    /// <see cref="UnsupportedReason"/> says why. Nothing here throws from a static constructor.
    /// </para>
    /// Must be called on the vatSys UI thread (plugins create forms and menu items in their constructors and Dispose).
    /// </summary>
    internal static class PluginBridge
    {
        private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        private static readonly object Gate = new();
        private static readonly Dictionary<string, Assembly> Loaded = new(StringComparer.OrdinalIgnoreCase);
        private static readonly List<CompositionContainer> Containers = new(); // keeps composed parts alive
        private static readonly Lazy<Members?> Resolved = new(Resolve);
        private static string? _resolveError;

        private sealed class Members
        {
            public Type WrapperType = null!;
            public FieldInfo InstanceField = null!;      // static Plugins instance
            public FieldInfo PluginsField = null!;       // Plugin[] (readonly auto-property backing field)
            public FieldInfo DllNamesField = null!;      // AssemblyName[]
            public FieldInfo WrapperPluginField = null!; // Plugin.plugin (IPlugin)
            public ConstructorInfo WrapperCtor = null!;  // Plugin(IPlugin)
        }

        /// <summary>True when vatSys's plugin host has the expected shape and has been created.</summary>
        public static bool IsSupported => UnsupportedReason is null;

        public static string? UnsupportedReason
        {
            get
            {
                var m = Resolved.Value;
                if (m is null) return _resolveError ?? "vatSys plugin host not recognised.";
                if (ResolveHandlersField() is null)
                    return "Cannot order AssemblyResolve handlers (AppDomain._AssemblyResolve not found), so new plugin code could bind to the wrong dependency versions.";
                try
                {
                    return m.InstanceField.GetValue(null) is null ? "vatSys has not loaded its plugins yet." : null;
                }
                catch (Exception ex) when (ex is FieldAccessException or TargetException or ArgumentException)
                {
                    return "Cannot read vatSys plugin host: " + ex.Message;
                }
            }
        }

        private static Members? Resolve()
        {
            try
            {
                var asm = typeof(IPlugin).Assembly;
                var hostType = asm.GetType("vatsys.Plugin.Plugins", throwOnError: false);
                var wrapperType = asm.GetType("vatsys.Plugin.Plugin", throwOnError: false);
                if (hostType is null || wrapperType is null) return Fail("vatsys.Plugin.Plugins/Plugin types not found.");

                var instance = hostType.GetFields(Any).Where(f => f.IsStatic && f.FieldType == hostType).ToList();
                var plugins = hostType.GetFields(Any).Where(f => !f.IsStatic && f.FieldType == wrapperType.MakeArrayType()).ToList();
                var names = hostType.GetFields(Any).Where(f => !f.IsStatic && f.FieldType == typeof(AssemblyName[])).ToList();
                var inner = wrapperType.GetFields(Any).Where(f => !f.IsStatic && f.FieldType == typeof(IPlugin)).ToList();
                var ctor = wrapperType.GetConstructor(Any & ~BindingFlags.Static, null, new[] { typeof(IPlugin) }, null);

                if (instance.Count != 1) return Fail($"Expected 1 static Plugins instance field, found {instance.Count}.");
                if (plugins.Count != 1) return Fail($"Expected 1 Plugin[] field, found {plugins.Count}.");
                if (names.Count != 1) return Fail($"Expected 1 AssemblyName[] field, found {names.Count}.");
                if (inner.Count != 1) return Fail($"Expected 1 IPlugin field on Plugin, found {inner.Count}.");
                if (ctor is null) return Fail("Plugin(IPlugin) constructor not found.");

                return new Members
                {
                    WrapperType = wrapperType,
                    InstanceField = instance[0],
                    PluginsField = plugins[0],
                    DllNamesField = names[0],
                    WrapperPluginField = inner[0],
                    WrapperCtor = ctor,
                };
            }
            catch (Exception ex)
            {
                return Fail("Reflection into vatSys failed: " + ex.Message);
            }

            static Members? Fail(string why)
            {
                _resolveError = why;
                UpdaterLog.Warn(null, "bridge.unsupported", "Hot-swap unavailable: vatSys plugin host not recognised: {Reason}", ("Reason", why));
                return null;
            }
        }

        private static Members Require()
        {
            var reason = UnsupportedReason;
            if (reason != null) throw new NotSupportedException(reason);
            return Resolved.Value!;
        }

        /// <summary>Snapshot of what vatSys removed, so it can be put back if the swap fails before disposal.</summary>
        public sealed class Removal
        {
            internal Removal(List<object> wrappers, List<IPlugin> plugins, List<AssemblyName> names)
            {
                Wrappers = wrappers;
                Plugins = plugins;
                Names = names;
            }

            internal List<object> Wrappers { get; }
            public IReadOnlyList<IPlugin> Plugins { get; }
            internal List<AssemblyName> Names { get; }
        }

        /// <summary>
        /// Stops vatSys dispatching to every plugin whose IPlugin type lives in one of <paramref name="assemblies"/>
        /// (by identity: two same-named assemblies may be loaded after an earlier swap). Publishes the new array first,
        /// so the old plugin gets no further calls. Does not dispose.
        /// </summary>
        public static Removal Remove(IEnumerable<Assembly> assemblies)
        {
            var m = Require();
            var set = new HashSet<Assembly>(assemblies);
            lock (Gate)
            {
                var host = m.InstanceField.GetValue(null)!;
                var current = GetWrappers(m, host);
                var removed = current.Where(w => GetIPlugin(m, w) is { } p && set.Contains(p.GetType().Assembly)).ToList();
                SetWrappers(m, host, current.Where(w => !removed.Contains(w)));

                var names = GetNames(m, host);
                var fullNames = new HashSet<string>(set.Select(a => a.FullName), StringComparer.OrdinalIgnoreCase);
                var removedNames = names.Where(n => fullNames.Contains(n.FullName)).ToList();
                m.DllNamesField.SetValue(host, names.Where(n => !fullNames.Contains(n.FullName)).ToArray());

                return new Removal(removed, removed.Select(w => GetIPlugin(m, w)!).ToList(), removedNames);
            }
        }

        /// <summary>Disposes each plugin, logging (not throwing) failures. Returns the failures.</summary>
        public static List<Exception> Dispose(IEnumerable<IPlugin> plugins, string? pluginName = null)
        {
            var errors = new List<Exception>();
            foreach (var p in plugins)
            {
                try { (p as IDisposable)?.Dispose(); }
                catch (Exception ex)
                {
                    UpdaterLog.Error(pluginName, "hotswap.dispose_failed", ex, "Old plugin {PluginType} threw from Dispose", ("PluginType", p.GetType().FullName));
                    errors.Add(ex);
                }
            }
            return errors;
        }

        /// <summary>
        /// Loads the given DLLs with LoadFile and registers them by full name for the resolver, so references between
        /// them bind to each other rather than to the old copies. No types are touched, so this has no side effects.
        /// Throws if a DLL resolves to an already-loaded assembly (same identity: the old code would run).
        /// </summary>
        public static List<Assembly> LoadAssemblies(IEnumerable<string> dllPaths)
        {
            lock (Gate)
            {
                HookResolver(required: true); // before any load: a wrong bind here can't be undone
                var result = new List<Assembly>();
                foreach (var path in dllPaths)
                {
                    var full = Path.GetFullPath(path);
                    var expected = AssemblyName.GetAssemblyName(full).FullName;
                    var before = AppDomain.CurrentDomain.GetAssemblies();
                    var asm = Assembly.LoadFile(full);
                    if (!string.Equals(asm.FullName, expected, StringComparison.OrdinalIgnoreCase) || before.Contains(asm))
                        throw new InvalidOperationException($"'{full}' resolved to an already-loaded assembly ({asm.FullName}) instead of loading {expected}.");
                    Loaded[asm.FullName] = asm;
                    result.Add(asm);
                }
                return result;
            }
        }

        /// <summary>
        /// Instantiates every exported IPlugin in <paramref name="assemblies"/> (constructors run here) and adds them to
        /// vatSys, wrapped exactly as vatSys does. Uses our own MEF container (vatSys's rejects recomposition).
        /// </summary>
        public static IReadOnlyList<IPlugin> ComposeAndRegister(IEnumerable<Assembly> assemblies)
        {
            var m = Require();
            lock (Gate)
            {
                HookResolver(required: false); // also used to restart the old plugin on rollback: never block that
                var list = assemblies.ToList();
                List<IPlugin> created;
                CompositionContainer container;
                var catalog = new AggregateCatalog();
                try
                {
                    foreach (var a in list) catalog.Catalogs.Add(new AssemblyCatalog(a));
                    container = new CompositionContainer(catalog);
                    created = container.GetExportedValues<IPlugin>().ToList();
                }
                catch (ReflectionTypeLoadException ex)
                {
                    catalog.Dispose();
                    // Almost always a binding problem: surface the real cause.
                    throw new InvalidOperationException(string.Join("\n", ex.LoaderExceptions.Where(e => e != null).Select(e => e!.Message).Distinct()), ex);
                }

                if (created.Count == 0)
                {
                    container.Dispose();
                    catalog.Dispose();
                    throw new InvalidOperationException("The new assemblies export no IPlugin.");
                }

                var wrappers = created.Select(p => m.WrapperCtor.Invoke(new object[] { p })).ToList();
                var host = m.InstanceField.GetValue(null)!;
                SetWrappers(m, host, GetWrappers(m, host).Concat(wrappers));
                var known = new HashSet<string>(GetNames(m, host).Select(n => n.FullName), StringComparer.OrdinalIgnoreCase);
                m.DllNamesField.SetValue(host, GetNames(m, host).Concat(list.Select(a => a.GetName()).Where(n => !known.Contains(n.FullName))).ToArray());

                Containers.Add(container);
                return created;
            }
        }

        // ---- helpers ----

        private static List<object> GetWrappers(Members m, object host) =>
            (m.PluginsField.GetValue(host) as Array)?.Cast<object>().ToList() ?? new List<object>();

        private static List<AssemblyName> GetNames(Members m, object host) =>
            (m.DllNamesField.GetValue(host) as AssemblyName[] ?? Array.Empty<AssemblyName>()).ToList();

        private static void SetWrappers(Members m, object host, IEnumerable<object> items)
        {
            var list = items.ToList();
            var arr = Array.CreateInstance(m.WrapperType, list.Count);
            for (var i = 0; i < list.Count; i++) arr.SetValue(list[i], i);
            // A single reference write: vatSys's dispatch loops copy the array reference once, so they see old or new, never torn.
            m.PluginsField.SetValue(host, arr);
        }

        private static IPlugin? GetIPlugin(Members m, object wrapper) => m.WrapperPluginField.GetValue(wrapper) as IPlugin;

        private static readonly ResolveEventHandler Resolver = OnResolve;

        private static Assembly? OnResolve(object? sender, ResolveEventArgs e)
        {
            lock (Gate)
            {
                // New DLLs first, matched on FULL name.
                if (Loaded.TryGetValue(e.Name, out var a)) return a;
            }
            // Unchanged dependencies vatSys already loaded (LoadFile'd assemblies don't see its LoadFrom context).
            var already = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(x => string.Equals(x.FullName, e.Name, StringComparison.OrdinalIgnoreCase));
            if (already != null) return already;

            // Unchanged dependencies not loaded yet (used lazily): the new assemblies run from private copies, so
            // nothing probes the plugin directory for them. Exact identity only.
            return ProbePluginDirectories(e.Name);
        }

        /// <summary>Puts our resolver first. Throws only when <paramref name="required"/>; otherwise a failure is just logged.</summary>
        private static void HookResolver(bool required)
        {
            var error = EnsureResolverFirst(AppDomain.CurrentDomain);
            if (error != null && required) throw new NotSupportedException(error);
        }

        private static FieldInfo? ResolveHandlersField()
        {
            var field = typeof(AppDomain).GetField("_AssemblyResolve", BindingFlags.Instance | BindingFlags.NonPublic);
            return field?.FieldType == typeof(ResolveEventHandler) ? field : null;
        }

        /// <summary>
        /// Makes our exact-full-name resolver the FIRST AssemblyResolve handler. vatSys registers handlers at startup
        /// that match on simple name only (Costura.Fody's in GeoVR.Client.dll): run first, they hand LoadFile'd plugin
        /// code whatever same-named assembly is loaded, e.g. vatSys's Logging.Abstractions 5.0 for a 10.0 request.
        /// .NET Framework returns the first non-null result and ours returns null unless it has an exact match, so the
        /// other handlers keep working. Called on every swap: handlers registered later are appended after ours.
        /// Returns an error, or null.
        /// </summary>
        internal static string? EnsureResolverFirst(AppDomain domain)
        {
            lock (Gate)
            {
                try
                {
                    var field = ResolveHandlersField();
                    if (field is null) return Unorderable("AppDomain._AssemblyResolve not found.");

                    var list = (field.GetValue(domain) as ResolveEventHandler)?.GetInvocationList() ?? Array.Empty<Delegate>();
                    if (list.Length > 0 && Equals(list[0], Resolver) && list.Count(d => Equals(d, Resolver)) == 1)
                        return null; // already first, exactly once

                    var ordered = new Delegate[] { Resolver }.Concat(list.Where(d => !Equals(d, Resolver))).ToArray();
                    field.SetValue(domain, (ResolveEventHandler)Delegate.Combine(ordered)!);
                    return null;
                }
                catch (Exception ex) when (ex is FieldAccessException or ArgumentException or MemberAccessException or InvalidCastException)
                {
                    return Unorderable(ex.Message);
                }
            }

            static string Unorderable(string why)
            {
                var msg = "Cannot order AssemblyResolve handlers: " + why;
                UpdaterLog.Warn(null, "bridge.resolver_unordered", "Hot-swap unavailable: {Reason}", ("Reason", msg));
                return msg;
            }
        }

        /// <summary>Whether our resolver is currently the first AssemblyResolve handler.</summary>
        internal static bool ResolverIsFirst(AppDomain domain)
        {
            var list = (ResolveHandlersField()?.GetValue(domain) as ResolveEventHandler)?.GetInvocationList();
            return list is { Length: > 0 } && Equals(list[0], Resolver);
        }

        private static Assembly? ProbePluginDirectories(string requested)
        {
            AssemblyName name;
            try { name = new AssemblyName(requested); }
            catch (Exception ex) when (ex is ArgumentException or FileLoadException) { return null; }
            if (string.IsNullOrEmpty(name.Name)) return null;

            foreach (var dir in Hotswap.ShadowCopies.OriginalDirectories())
            {
                foreach (var ext in new[] { ".dll", ".exe" })
                {
                    var path = Path.Combine(dir, name.Name + ext);
                    try
                    {
                        if (File.Exists(path) && string.Equals(AssemblyName.GetAssemblyName(path).FullName, name.FullName, StringComparison.OrdinalIgnoreCase))
                            return Assembly.LoadFrom(path);
                    }
                    catch (Exception ex) when (ex is IOException or BadImageFormatException or UnauthorizedAccessException or System.Security.SecurityException)
                    {
                    }
                }
            }
            return null;
        }
    }
}
