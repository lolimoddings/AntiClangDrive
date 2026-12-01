using HarmonyLib;
using Shared.Plugin;
using VRage.Plugins;
// Define assembly version when compiled by Pulsar
#if !LOCAL_BUILD
using System.Reflection;

[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

#endif

namespace ClientPlugin;

// ReSharper disable once UnusedType.Global
public class Plugin : IPlugin
{
    public void Init(object gameInstance)
    {
        new Harmony(Common.Name).PatchAll(typeof(Plugin).Assembly);
        Common.Logger.Info("Loaded");
    }

    // The patches stay: unpatching could break other plugins
    public void Dispose() { }

    public void Update() { }
}
