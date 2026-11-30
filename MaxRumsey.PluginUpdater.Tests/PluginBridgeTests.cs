using System;
using System.Linq;
using System.Reflection;
using MaxRumsey.PluginUpdater.Interop;
using Xunit;

namespace MaxRumsey.PluginUpdater.Tests
{
    public class PluginBridgeTests
    {
        // Runs against the installed vatSys.exe: proves every reflected member resolves. The only thing missing
        // in a test host is the live Plugins instance, so that must be the reported reason.
        [Fact]
        public void Reflection_matches_installed_vatsys() =>
            Assert.Equal("vatSys has not loaded its plugins yet.", PluginBridge.UnsupportedReason);

        [Fact]
        public void Resolver_is_put_ahead_of_earlier_simple_name_handlers()
        {
            // Mimics Costura.Fody's handler in vatSys's GeoVR.Client.dll: any loaded assembly with the same simple
            // name, whatever its version. Registered first, it would win.
            ResolveEventHandler costura = (_, e) =>
                AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == new AssemblyName(e.Name).Name);
            var domain = AppDomain.CurrentDomain;
            domain.AssemblyResolve += costura;
            try
            {
                Assert.Null(PluginBridge.EnsureResolverFirst(domain));
                Assert.True(PluginBridge.ResolverIsFirst(domain));

                // A handler registered later goes behind ours; re-ordering puts ours back in front, exactly once.
                ResolveEventHandler late = (_, _) => null;
                domain.AssemblyResolve += late;
                try
                {
                    Assert.Null(PluginBridge.EnsureResolverFirst(domain));
                    Assert.Null(PluginBridge.EnsureResolverFirst(domain));
                    Assert.True(PluginBridge.ResolverIsFirst(domain));
                }
                finally
                {
                    domain.AssemblyResolve -= late;
                }
            }
            finally
            {
                domain.AssemblyResolve -= costura;
            }
        }
    }
}
