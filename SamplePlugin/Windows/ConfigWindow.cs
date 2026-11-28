using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Lumina.Excel.Sheets;

namespace BodyCount.Windows;

public class ConfigWindow : Window, IDisposable
{
    private readonly Plugin plugin;
    private readonly Configuration configuration;

    private bool _confirmResetChecked = false;
    private string _confirmResetText = string.Empty;
    private string _resetStatusMessage = string.Empty;

    private static readonly string[] PositionLabels =
    {
        "Right of Name   (Adda Ajisai · 10×)",
        "Left of Name    (10× · Adda Ajisai)",
        "Right of FC     («hm..?» · 10×)",
        "Title Sub-Line  (Below Name)"
    };

    // Verified real FFXIV UIColor sheet row IDs
    private static readonly (ushort ColorId, string Name)[] TextColorPresets =
    {
        (0,  "Inherit Name Color"),
        (1,  "Pure Snow White"),
        (3,  "Soft Silver Mist"),
        (48, "Pastel Sky Blue"),
        (37, "Cerulean Blue"),
        (43, "Mint Leaf Green"),
        (45, "Pastel Sage"),
        (31, "Warm Honey Gold"),
        (25, "Soft Peach"),
        (66, "Sakura Pink"),
        (68, "Lavender Lilac"),
        (17, "Coral Rose"),
    };

    private static readonly (ushort ColorId, string Name)[] GlowColorPresets =
    {
        (2,  "Crisp Dark Outline (Recommended)"),
        (0,  "Inherit Default Glow"),
        (38, "Deep Navy Glow"),
        (49, "Deep Teal Glow"),
        (44, "Forest Shadow Glow"),
        (32, "Warm Amber Glow"),
        (67, "Plum Violet Glow"),
        (18, "Crimson Shadow Glow"),
    };

    private static readonly (string Label, string RightFmt, string LeftFmt)[] CutePresets =
    {
        ("· 10×",   " · {count}×",   "{count}× · "),
        ("《10》",  " 《{count}》",  "《{count}》 "),
        ("‹10×›",   " ‹{count}×›",   "‹{count}×› "),
        ("(10)",    " ({count})",    "({count}) "),
        ("★ 10×",   " {star}{count}×", "{star}{count}× "),
    };

    public ConfigWindow(Plugin plugin)
        : base("BodyCount — Settings###BodyCountConfigWindow")
    {
        Flags = ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoCollapse;

        Size = new Vector2(530, 680);
        SizeCondition = ImGuiCond.Always;

        this.plugin = plugin;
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

        DrawNameplateSection(scale);

        ImGui.Spacing();
        ImGui.TextColored(new Vector4(0.45f, 0.85f, 1.0f, 1.0f), "Scanner & Absence-Gap Cooldowns");
        ImGui.Separator();

        var trackingEnabled = configuration.TrackingEnabled;
        if (ImGui.Checkbox("Enable Background Player Tracking", ref trackingEnabled))
        {
            configuration.TrackingEnabled = trackingEnabled;
            configuration.Save();
        }

        var keepParty = configuration.KeepPartyDurationActive;
        if (ImGui.Checkbox("Keep Party Member Duration Running Regardless of Distance", ref keepParty))
        {
            configuration.KeepPartyDurationActive = keepParty;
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
        if (ImGui.DragInt("Away + Zone-Switch Cooldown (min)", ref zoneCd, 1f, 1, 120))
        {
            configuration.ZoneSwitchCooldownMinutes = Math.Clamp(zoneCd, 1, 120);
            configuration.Save();
        }

        ImGui.SetNextItemWidth(160 * scale);
        var sameZoneCd = configuration.SameZoneCooldownMinutes;
        if (ImGui.DragInt("Same-Zone Absence Cooldown (min)", ref sameZoneCd, 5f, 5, 1440))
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

        if (ImGui.Button("Reset Settings to Defaults"))
        {
            configuration.TrackingEnabled = true;
            configuration.KeepPartyDurationActive = true;
            configuration.CooldownPlayerCheckMs = 1000;
            configuration.MaxDistance = 40;
            configuration.ZoneSwitchCooldownMinutes = 10;
            configuration.SameZoneCooldownMinutes = 60;
            configuration.NotifyOnFavoriteNearby = true;
            configuration.NotifyOnRepeatEncounter = false;
            configuration.RepeatThresholdForAlert = 5;
            configuration.ShowNameplateCounter = true;
            configuration.NameplatePosition = 0;
            configuration.NameplateFormat = " · {count}×";
            configuration.NameplateMinEncounters = 1;
            configuration.NameplateTextColorId = 48;
            configuration.NameplateGlowColorId = 2;
            configuration.NameplateGoldForFavorites = true;
            configuration.HideNameplateInCombat = false;
            configuration.UiRefreshIntervalSeconds = 3.0f;
            configuration.Save();
            plugin.RequestNameplateRefresh();
        }

        ImGui.Spacing();
        ImGui.TextColored(new Vector4(1.0f, 0.4f, 0.4f, 1.0f), "Danger Zone");
        ImGui.Separator();

        using (ImRaii.PushColor(ImGuiCol.Button, new Vector4(0.65f, 0.15f, 0.15f, 1.0f)))
        using (ImRaii.PushColor(ImGuiCol.ButtonHovered, new Vector4(0.85f, 0.2f, 0.2f, 1.0f)))
        {
            if (ImGui.Button("Reset Database..."))
            {
                _confirmResetChecked = false;
                _confirmResetText = string.Empty;
                _resetStatusMessage = string.Empty;
                ImGui.OpenPopup("ConfirmDatabaseResetModal");
            }
        }

        if (!string.IsNullOrEmpty(_resetStatusMessage))
        {
            ImGui.SameLine();
            ImGui.TextColored(new Vector4(0.5f, 1.0f, 0.5f, 1.0f), _resetStatusMessage);
        }

        DrawResetConfirmModal();
    }

    private void DrawNameplateSection(float scale)
    {
        ImGui.TextColored(new Vector4(0.55f, 0.85f, 1.0f, 1.0f), "In-World Nameplate Counter");
        ImGui.Separator();

        var showNp = configuration.ShowNameplateCounter;
        if (ImGui.Checkbox("Show Encounter Counter on Player Nameplates", ref showNp))
        {
            configuration.ShowNameplateCounter = showNp;
            configuration.Save();
            plugin.RequestNameplateRefresh();
        }

        using (ImRaii.Disabled(!configuration.ShowNameplateCounter))
        {
            ImGui.SetNextItemWidth(285 * scale);
            var pos = Math.Clamp(configuration.NameplatePosition, 0, PositionLabels.Length - 1);
            if (ImGui.Combo("Position", ref pos, PositionLabels, PositionLabels.Length))
            {
                configuration.NameplatePosition = pos;
                if (pos == 1 && configuration.NameplateFormat.StartsWith(' '))
                    configuration.NameplateFormat = configuration.NameplateFormat.TrimStart() + " ";
                else if (pos != 1 && configuration.NameplateFormat.EndsWith(' '))
                    configuration.NameplateFormat = " " + configuration.NameplateFormat.TrimEnd();

                configuration.Save();
                plugin.RequestNameplateRefresh();
            }

            ImGui.SetNextItemWidth(145 * scale);
            var fmt = configuration.NameplateFormat;
            if (ImGui.InputText("Style", ref fmt, 32))
            {
                configuration.NameplateFormat = fmt;
                configuration.Save();
                plugin.RequestNameplateRefresh();
            }

            foreach (var preset in CutePresets)
            {
                ImGui.SameLine();
                if (ImGui.SmallButton(preset.Label))
                {
                    configuration.NameplateFormat = configuration.NameplatePosition == 1 ? preset.LeftFmt : preset.RightFmt;
                    configuration.Save();
                    plugin.RequestNameplateRefresh();
                }
            }

            ImGui.TextDisabled("Tokens: {count} = encounters, {star} = native ★ icon if starred");

            bool onlyRepeats = configuration.NameplateMinEncounters >= 2;
            if (ImGui.Checkbox("Only Show for Repeat Encounters (2+)", ref onlyRepeats))
            {
                configuration.NameplateMinEncounters = onlyRepeats ? 2 : 1;
                configuration.Save();
                plugin.RequestNameplateRefresh();
            }

            ImGui.SameLine();
            ImGui.SetNextItemWidth(110 * scale);
            var minNp = configuration.NameplateMinEncounters;
            if (ImGui.DragInt("Min Count", ref minNp, 1f, 1, 100))
            {
                configuration.NameplateMinEncounters = Math.Clamp(minNp, 1, 100);
                configuration.Save();
                plugin.RequestNameplateRefresh();
            }

            DrawColorPresetCombo("Text Color", true, TextColorPresets, scale);
            DrawColorPresetCombo("Outline Glow", false, GlowColorPresets, scale);

            var goldFav = configuration.NameplateGoldForFavorites;
            if (ImGui.Checkbox("Warm Honey Gold Highlight for Starred (★) Players", ref goldFav))
            {
                configuration.NameplateGoldForFavorites = goldFav;
                configuration.Save();
                plugin.RequestNameplateRefresh();
            }

            var hideCombat = configuration.HideNameplateInCombat;
            if (ImGui.Checkbox("Hide Counter While in Combat", ref hideCombat))
            {
                configuration.HideNameplateInCombat = hideCombat;
                configuration.Save();
                plugin.RequestNameplateRefresh();
            }

            // Live In-Game Color Preview
            string sampleBadge = Plugin.FormatNameplateBadge(configuration.NameplateFormat, 10, true)
                .Replace("\uE03C", "★");
            Vector4 swatch = GetRealUiColorSwatch(configuration.NameplateTextColorId, true);

            ImGui.TextDisabled("Preview:");
            ImGui.SameLine();
            if (configuration.NameplatePosition == 1)
            {
                ImGui.TextColored(swatch, sampleBadge);
                ImGui.SameLine(0, 0);
                ImGui.TextUnformatted("Adda Ajisai «hm..?»");
            }
            else if (configuration.NameplatePosition == 2)
            {
                ImGui.TextUnformatted("Adda Ajisai «hm..?»");
                ImGui.SameLine(0, 0);
                ImGui.TextColored(swatch, sampleBadge);
            }
            else
            {
                ImGui.TextUnformatted("Adda Ajisai");
                ImGui.SameLine(0, 0);
                ImGui.TextColored(swatch, sampleBadge);
                ImGui.SameLine(0, 0);
                ImGui.TextUnformatted(" «hm..?»");
            }
        }
    }

    private void DrawColorPresetCombo(string label, bool isTextColor, (ushort ColorId, string Name)[] presets, float scale)
    {
        ushort currentId = isTextColor ? configuration.NameplateTextColorId : configuration.NameplateGlowColorId;
        string currentName = $"Custom UIColor #{currentId}";
        Vector4 currentSwatch = GetRealUiColorSwatch(currentId, isTextColor);

        foreach (var preset in presets)
        {
            if (preset.ColorId == currentId)
            {
                currentName = preset.Name;
                break;
            }
        }

        ImGui.ColorButton($"##swatch_{label}", currentSwatch, ImGuiColorEditFlags.NoTooltip, new Vector2(18 * scale, 18 * scale));
        ImGui.SameLine();
        ImGui.SetNextItemWidth(210 * scale);
        using (var combo = ImRaii.Combo($"##combo_{label}", currentName))
        {
            if (combo.Success)
            {
                foreach (var preset in presets)
                {
                    var sw = GetRealUiColorSwatch(preset.ColorId, isTextColor);
                    ImGui.ColorButton($"##item_sw_{label}_{preset.ColorId}", sw, ImGuiColorEditFlags.NoTooltip, new Vector2(14 * scale, 14 * scale));
                    ImGui.SameLine();
                    if (ImGui.Selectable($"{preset.Name}##{label}_{preset.ColorId}", preset.ColorId == currentId))
                    {
                        if (isTextColor)
                            configuration.NameplateTextColorId = preset.ColorId;
                        else
                            configuration.NameplateGlowColorId = preset.ColorId;

                        configuration.Save();
                        plugin.RequestNameplateRefresh();
                    }
                }
            }
        }

        ImGui.SameLine();
        ImGui.SetNextItemWidth(75 * scale);
        int rawId = currentId;
        if (ImGui.InputInt($"{label}##raw_{label}", ref rawId, 0, 0))
        {
            ushort clamped = (ushort)Math.Clamp(rawId, 0, 750);
            if (isTextColor)
                configuration.NameplateTextColorId = clamped;
            else
                configuration.NameplateGlowColorId = clamped;

            configuration.Save();
            plugin.RequestNameplateRefresh();
        }
    }

    private static Vector4 GetRealUiColorSwatch(ushort colorId, bool isForeground)
    {
        if (colorId == 0)
            return isForeground ? new Vector4(0.65f, 0.85f, 1.0f, 1.0f) : new Vector4(0.15f, 0.25f, 0.35f, 1.0f);

        var sheet = Plugin.DataManager.GetExcelSheet<UIColor>();
        if (sheet != null && sheet.TryGetRow(colorId, out var row))
        {
            uint rgba = isForeground ? row.Dark : row.Light;
            if (rgba == 0)
                rgba = row.Dark;

            float r = ((rgba >> 24) & 0xFF) / 255f;
            float g = ((rgba >> 16) & 0xFF) / 255f;
            float b = ((rgba >> 8) & 0xFF) / 255f;
            return new Vector4(r, g, b, 1.0f);
        }

        return new Vector4(0.8f, 0.8f, 0.8f, 1.0f);
    }

    private void DrawResetConfirmModal()
    {
        bool open = true;
        ImGui.SetNextWindowSize(new Vector2(440, 225) * ImGuiHelpers.GlobalScale, ImGuiCond.Always);
        using var popup = ImRaii.PopupModal("ConfirmDatabaseResetModal", ref open, ImGuiWindowFlags.NoResize);
        if (!popup.Success)
            return;

        ImGui.TextColored(new Vector4(1.0f, 0.4f, 0.4f, 1.0f), "PERMANENTLY WIPE DATABASE?");
        ImGui.TextWrapped("This will delete ALL logged encounters, timestamps, stars, and custom notes. This cannot be undone.");
        ImGui.Spacing();

        ImGui.Checkbox("I understand this deletes everything permanently.", ref _confirmResetChecked);

        ImGui.SetNextItemWidth(200 * ImGuiHelpers.GlobalScale);
        ImGui.InputTextWithHint("##ResetConfirmInput", "Type RESET to confirm...", ref _confirmResetText, 16);

        ImGui.Spacing();
        bool canConfirm = _confirmResetChecked && string.Equals(_confirmResetText.Trim(), "RESET", StringComparison.Ordinal);

        using (ImRaii.Disabled(!canConfirm))
        using (ImRaii.PushColor(ImGuiCol.Button, new Vector4(0.75f, 0.15f, 0.15f, 1.0f)))
        using (ImRaii.PushColor(ImGuiCol.ButtonHovered, new Vector4(0.95f, 0.2f, 0.2f, 1.0f)))
        {
            if (ImGui.Button("Permanently Wipe Database"))
            {
                plugin.ResetDatabase();
                _resetStatusMessage = "Database wiped cleanly.";
                ImGui.CloseCurrentPopup();
            }
        }

        ImGui.SameLine();
        if (ImGui.Button("Cancel"))
            ImGui.CloseCurrentPopup();
    }
}
