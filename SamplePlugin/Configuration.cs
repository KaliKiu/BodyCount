using System;
using Dalamud.Configuration;

namespace BodyCount;

[Serializable]
public class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    public bool IsConfigWindowMovable { get; set; } = true;
    public bool TrackingEnabled { get; set; } = true;
    public int CooldownPlayerCheckMs { get; set; } = 1000;
    public int MaxDistance { get; set; } = 40;
    public int ZoneSwitchCooldownMinutes { get; set; } = 10;
    public int SameZoneCooldownMinutes { get; set; } = 60;
    public bool NotifyOnFavoriteNearby { get; set; } = true;
    public bool NotifyOnRepeatEncounter { get; set; } = false;
    public int RepeatThresholdForAlert { get; set; } = 5;
    public float UiRefreshIntervalSeconds { get; set; } = 3.0f;

    public void Save()
    {
        Plugin.PluginInterface.SavePluginConfig(this);
    }
}
