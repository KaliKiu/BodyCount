using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Lumina.Excel.Sheets;

namespace BodyCount.Windows;

public class PlayerHistoryWindow : Window, IDisposable
{
    private readonly Plugin plugin;
    private readonly Dictionary<uint, string> _zoneNameCache = new();

    private ulong _playerId;
    private string _playerName = string.Empty;
    private string _homeWorld = string.Empty;
    private bool _isFavorite;
    private string _note = string.Empty;
    private List<EncounterFeedRow> _history = new();
    private string _zoneFilter = string.Empty;
    private string _jobFilter = "All Jobs";
    private string _saveBanner = string.Empty;

    public PlayerHistoryWindow(Plugin plugin)
        : base("Player Encounter History###BodyCountPlayerHistory", ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse)
    {
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(720, 440),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue)
        };

        this.plugin = plugin;
    }

    public void Dispose() { }

    public void OpenForPlayer(ulong playerId, string name, string homeWorld)
    {
        _playerId = playerId;
        _playerName = name;
        _homeWorld = homeWorld;
        _zoneFilter = string.Empty;
        _jobFilter = "All Jobs";
        _saveBanner = string.Empty;

        WindowName = $"{name}@{homeWorld} — Full Encounter History###BodyCountPlayerHistory";
        Reload();
        IsOpen = true;
    }

    public void Reload()
    {
        if (string.IsNullOrEmpty(_playerName))
            return;

        var meta = Plugin.Database.GetPlayerMetaAndCount(_playerId, _playerName, _homeWorld);
        _isFavorite = meta.IsFavorite;
        _note = meta.Note;
        _history = Plugin.Database.GetPlayerHistory(_playerId, _playerName, _homeWorld);
    }

    private string GetZoneName(uint territoryId)
    {
        if (territoryId == 0)
            return "Unknown Zone";

        if (_zoneNameCache.TryGetValue(territoryId, out var cached))
            return cached;

        string name = $"Zone #{territoryId}";
        if (Plugin.DataManager.GetExcelSheet<TerritoryType>().TryGetRow(territoryId, out var row))
        {
            var place = row.PlaceName.ValueNullable?.Name.ExtractText();
            if (!string.IsNullOrWhiteSpace(place))
                name = place;
        }

        _zoneNameCache[territoryId] = name;
        return name;
    }

    public override void Draw()
    {
        if (string.IsNullOrEmpty(_playerName))
        {
            ImGui.TextDisabled("Select a player from the main window to inspect their full history.");
            return;
        }

        float scale = ImGuiHelpers.GlobalScale;
        bool isNearby = plugin.NearbyPlayerIds.Contains(_playerId);

        // Header Identity
        if (_isFavorite)
            ImGui.TextColored(new Vector4(1.0f, 0.85f, 0.2f, 1.0f), "★");
        else
            ImGui.TextDisabled("☆");

        ImGui.SameLine();
        ImGui.TextColored(new Vector4(0.45f, 0.85f, 1.0f, 1.0f), $"{_playerName}@{_homeWorld}");

        ImGui.SameLine();
        ImGui.TextDisabled($"| ID: {_playerId}");

        if (isNearby)
        {
            ImGui.SameLine();
            ImGui.TextColored(new Vector4(0.4f, 1.0f, 0.5f, 1.0f), "● Nearby Right Now");
        }

        ImGui.SameLine(Math.Max(ImGui.GetCursorPosX(), ImGui.GetWindowWidth() - 165 * scale));
        if (ImGui.Button("Refresh"))
            Reload();

        ImGui.SameLine();
        if (ImGui.Button("Copy Name"))
            ImGui.SetClipboardText($"{_playerName}@{_homeWorld}");

        // Summary Stats Row
        if (_history.Count > 0)
        {
            var first = _history[^1].TimestampUtc.ToLocalTime();
            var last = _history[0].TimestampUtc.ToLocalTime();
            var distinctZones = _history.Select(x => x.TerritoryId).Distinct().Count();
            var distinctJobs = _history.Select(x => x.ClassJob).Distinct().Count();
            var topZone = _history
                .GroupBy(x => x.TerritoryId)
                .OrderByDescending(g => g.Count())
                .First();

            ImGui.Text($"Total Encounters: {_history.Count}  |  Zones Visited: {distinctZones}  |  Jobs Seen: {distinctJobs}  |  Most Frequent Zone: {GetZoneName(topZone.Key)} ({topZone.Count()}x)");
            ImGui.TextDisabled($"First Met: {first:yyyy-MM-dd HH:mm:ss}   •   Last Met: {last:yyyy-MM-dd HH:mm:ss}");
        }

        ImGui.Separator();

        // Star & Custom Note Editor
        if (ImGui.Checkbox("Starred (★)", ref _isFavorite))
        {
            Plugin.Database.SetPlayerMeta(_playerId, _playerName, _homeWorld, _isFavorite, _note);
            _saveBanner = "Updated star status.";
        }

        ImGui.SameLine();
        ImGui.SetNextItemWidth(380 * scale);
        ImGui.InputTextWithHint("##PlayerNote", "Add personal note (e.g. FC mate, PF tank, Limsa AFK)...", ref _note, 256);

        ImGui.SameLine();
        if (ImGui.Button("Save Note"))
        {
            Plugin.Database.SetPlayerMeta(_playerId, _playerName, _homeWorld, _isFavorite, _note);
            _saveBanner = "Note saved.";
        }

        if (!string.IsNullOrEmpty(_saveBanner))
        {
            ImGui.SameLine();
            ImGui.TextColored(new Vector4(0.5f, 1.0f, 0.5f, 1.0f), _saveBanner);
        }

        ImGui.Separator();

        // History Filter Row
        ImGui.SetNextItemWidth(180 * scale);
        ImGui.InputTextWithHint("##HistZoneFilter", "Filter by zone...", ref _zoneFilter, 64);

        ImGui.SameLine();
        var jobs = new List<string> { "All Jobs" };
        jobs.AddRange(_history.Select(x => x.ClassJob).Where(j => !string.IsNullOrWhiteSpace(j)).Distinct().OrderBy(j => j));
        ImGui.SetNextItemWidth(140 * scale);
        using (var combo = ImRaii.Combo("##HistJobFilter", _jobFilter))
        {
            if (combo.Success)
            {
                foreach (var j in jobs)
                {
                    if (ImGui.Selectable(j, j == _jobFilter))
                        _jobFilter = j;
                }
            }
        }

        var filtered = _history.Where(h =>
        {
            if (_jobFilter != "All Jobs" && !string.Equals(h.ClassJob, _jobFilter, StringComparison.OrdinalIgnoreCase))
                return false;
            if (!string.IsNullOrWhiteSpace(_zoneFilter) && !GetZoneName(h.TerritoryId).Contains(_zoneFilter, StringComparison.OrdinalIgnoreCase))
                return false;
            return true;
        }).ToList();

        ImGui.SameLine();
        ImGui.TextDisabled($"Showing {filtered.Count} of {_history.Count} logged encounters");

        // Full Encounter Table
        const ImGuiTableFlags flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollY;
        using var table = ImRaii.Table("##FullPlayerHistoryTable", 6, flags, Vector2.Zero);
        if (!table.Success)
            return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("#", ImGuiTableColumnFlags.None, 42);
        ImGui.TableSetupColumn("Date & Time (Local)", ImGuiTableColumnFlags.None, 155);
        ImGui.TableSetupColumn("Zone", ImGuiTableColumnFlags.None, 195);
        ImGui.TableSetupColumn("Class / Job", ImGuiTableColumnFlags.None, 120);
        ImGui.TableSetupColumn("Distance", ImGuiTableColumnFlags.None, 70);
        ImGui.TableSetupColumn("Coordinates (X, Y, Z)", ImGuiTableColumnFlags.None, 155);
        ImGui.TableHeadersRow();

        for (int i = 0; i < filtered.Count; i++)
        {
            var h = filtered[i];
            int encounterNumber = _history.Count - _history.IndexOf(h);

            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextDisabled($"#{encounterNumber}");

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(h.TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"));

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(GetZoneName(h.TerritoryId));

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(h.ClassJob);

            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{h.Distance:F1}m");

            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"({h.Position.X:F1}, {h.Position.Y:F1}, {h.Position.Z:F1})");
        }
    }
}
