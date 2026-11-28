using Dalamud.Configuration;
using System;

namespace BodyCount;

[Serializable]
public class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 0;

    public bool IsConfigWindowMovable { get; set; } = true;
    public bool SomePropertyToBeSavedAndWithADefault { get; set; } = true;
    public int CooldownPlayerCheckMs { get; set; } = 1000;
    public int DistancePlayerCheck { get; set; } = 40;


    // The below exists just to make saving less cumbersome
    public void Save()
    {
        Plugin.PluginInterface.SavePluginConfig(this);
    }
}
