using Shared.Logging;

namespace Shared.Plugin;

public static class Common
{
    public const string Name = "AntiClangDrive";

    public static readonly IPluginLogger Logger = new PluginLogger(Name);
}
