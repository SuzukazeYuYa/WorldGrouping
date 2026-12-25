using Dalamud.Configuration;
using Dalamud.Plugin;
using Newtonsoft.Json;

namespace WorldGrouping;

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    /// <summary>是否在插件加载后立即启用大区分组补丁。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>分组服务器列表中是否隐藏当前无人的世界。</summary>
    public bool HideEmptyWorlds { get; set; } = true;

    [JsonIgnore]
    internal IDalamudPluginInterface PluginInterface { get; private set; } = null!;

    internal void Initialize(IDalamudPluginInterface pluginInterface)
    {
        PluginInterface = pluginInterface;
    }

    internal void Save()
    {
        PluginInterface.SavePluginConfig(this);
    }
}
