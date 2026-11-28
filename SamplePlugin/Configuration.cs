using System;
using Dalamud.Configuration;

namespace BodyCount;

[Serializable]
public class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 0;

    // Scanner & Cooldowns
    public bool TrackingEnabled { get; set; } = true;
    public bool KeepPartyDurationActive { get; set; } = true;
    public int CooldownPlayerCheckMs { get; set; } = 1000;
    public int MaxDistance { get; set; } = 40;
    public int ZoneSwitchCooldownMinutes { get; set; } = 10;
    public int SameZoneCooldownMinutes { get; set; } = 60;

    // Alerts
    public bool NotifyOnFavoriteNearby { get; set; } = true;
    public bool NotifyOnRepeatEncounter { get; set; } = false;
    public int RepeatThresholdForAlert { get; set; } = 5;

    // Nameplate Badge
    public bool ShowNameplateCounter { get; set; } = true;
    public int NameplatePosition { get; set; } = 0; // 0 = Right of Name, 1 = Left of Name, 2 = Right of FC, 3 = Title Line
    public string NameplateFormat { get; set; } = " · {count}×";
    public int NameplateMinEncounters { get; set; } = 1;
    public ushort NameplateTextColorId { get; set; } = 48; // Soft Sky Cyan (real UIColor ID)
    public ushort NameplateGlowColorId { get; set; } = 2;  // Dark Outline Shadow (real UIColor ID)
    public bool NameplateGoldForFavorites { get; set; } = true;
    public bool HideNameplateInCombat { get; set; } = false;

    // UI
    public bool IsConfigWindowMovable { get; set; } = true;
    public float UiRefreshIntervalSeconds { get; set; } = 3.0f;

    public void Save()
    {
        Plugin.PluginInterface.SavePluginConfig(this);
    }
}
