using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;

namespace BodyCount.Windows;

public class ConfigWindow : Window, IDisposable
{
    private readonly Configuration configuration;

    public ConfigWindow(Plugin plugin)
        : base("BodyCount — Settings###BodyCountConfigWindow")
    {
        Flags = ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoScrollbar |
                ImGuiWindowFlags.NoScrollWithMouse;

        Size = new Vector2(460, 440);
        SizeCondition = ImGuiCond.Always;

        configuration = plugin.Configuration;
    }

    public void Dispose() { }

    public override void PreDraw()
    {
        if (configuration.IsConfigWindowMovable)
            Flags &= ~ImGuiWindowFlags.NoMove;
        else
            Flags |= ImGuiWindowFlags.NoMove;
    }

    public override void Draw()
    {
        float scale = ImGuiHelpers.GlobalScale;

        ImGui.TextColored(new Vector4(0.45f, 0.85f, 1.0f, 1.0f), "Scanner & Cooldowns");
        ImGui.Separator();

        var trackingEnabled = configuration.TrackingEnabled;
        if (ImGui.Checkbox("Enable Background Player Tracking", ref trackingEnabled))
        {
            configuration.TrackingEnabled = trackingEnabled;
            configuration.Save();
        }

        ImGui.SetNextItemWidth(160 * scale);
        var scanInterval = configuration.CooldownPlayerCheckMs;
        if (ImGui.DragInt("Scan Interval (ms)", ref scanInterval, 50f, 250, 10000))
        {
            configuration.CooldownPlayerCheckMs = Math.Clamp(scanInterval, 250, 10000);
            configuration.Save();
        }

        ImGui.SetNextItemWidth(160 * scale);
        var maxDist = configuration.MaxDistance;
        if (ImGui.DragInt("Max Detection Distance (yalms)", ref maxDist, 1f, 5, 150))
        {
            configuration.MaxDistance = Math.Clamp(maxDist, 5, 150);
            configuration.Save();
        }

        ImGui.SetNextItemWidth(160 * scale);
        var zoneCd = configuration.ZoneSwitchCooldownMinutes;
        if (ImGui.DragInt("Zone/Range Separation Cooldown (min)", ref zoneCd, 1f, 1, 120))
        {
            configuration.ZoneSwitchCooldownMinutes = Math.Clamp(zoneCd, 1, 120);
            configuration.Save();
        }

        ImGui.SetNextItemWidth(160 * scale);
        var sameZoneCd = configuration.SameZoneCooldownMinutes;
        if (ImGui.DragInt("Same-Zone Cooldown (min)", ref sameZoneCd, 5f, 5, 1440))
        {
            configuration.SameZoneCooldownMinutes = Math.Clamp(sameZoneCd, 5, 1440);
            configuration.Save();
        }

        ImGui.Spacing();
        ImGui.TextColored(new Vector4(0.55f, 1.0f, 0.65f, 1.0f), "Alerts & Chat Notifications");
        ImGui.Separator();

        var notifyFav = configuration.NotifyOnFavoriteNearby;
        if (ImGui.Checkbox("Chat Alert When a Starred (★) Player is Logged", ref notifyFav))
        {
            configuration.NotifyOnFavoriteNearby = notifyFav;
            configuration.Save();
        }

        var notifyRepeat = configuration.NotifyOnRepeatEncounter;
        if (ImGui.Checkbox("Chat Alert on Repeat Encounters", ref notifyRepeat))
        {
            configuration.NotifyOnRepeatEncounter = notifyRepeat;
            configuration.Save();
        }

        using (ImRaii.Disabled(!configuration.NotifyOnRepeatEncounter))
        {
            ImGui.SetNextItemWidth(160 * scale);
            var repeatThreshold = configuration.RepeatThresholdForAlert;
            if (ImGui.DragInt("Repeat Alert Threshold (encounters)", ref repeatThreshold, 1f, 2, 100))
            {
                configuration.RepeatThresholdForAlert = Math.Clamp(repeatThreshold, 2, 100);
                configuration.Save();
            }
        }

        ImGui.Spacing();
        ImGui.TextColored(new Vector4(1.0f, 0.85f, 0.45f, 1.0f), "Window & UI");
        ImGui.Separator();

        var movable = configuration.IsConfigWindowMovable;
        if (ImGui.Checkbox("Movable Config Window", ref movable))
        {
            configuration.IsConfigWindowMovable = movable;
            configuration.Save();
        }

        ImGui.SetNextItemWidth(160 * scale);
        var uiRefresh = configuration.UiRefreshIntervalSeconds;
        if (ImGui.SliderFloat("Dashboard Auto-Refresh (sec)", ref uiRefresh, 1.0f, 15.0f, "%.1fs"))
        {
            configuration.UiRefreshIntervalSeconds = uiRefresh;
            configuration.Save();
        }

        ImGui.Spacing();
        if (ImGui.Button("Reset Defaults"))
        {
            configuration.TrackingEnabled = true;
            configuration.CooldownPlayerCheckMs = 1000;
            configuration.MaxDistance = 40;
            configuration.ZoneSwitchCooldownMinutes = 10;
            configuration.SameZoneCooldownMinutes = 60;
            configuration.NotifyOnFavoriteNearby = true;
            configuration.NotifyOnRepeatEncounter = false;
            configuration.RepeatThresholdForAlert = 5;
            configuration.UiRefreshIntervalSeconds = 3.0f;
            configuration.Save();
        }
    }
}
