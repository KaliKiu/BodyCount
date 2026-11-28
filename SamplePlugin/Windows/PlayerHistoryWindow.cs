using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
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
    private bool _partyOnly = false;
    private string _saveBanner = string.Empty;

    private EncounterFeedRow? _coLocationTarget;
    private int _coLocationWindowMin = 5;
    private List<EncounterFeedRow> _coLocatedPlayers = new();

    public PlayerHistoryWindow(Plugin plugin)
        : base("Player Encounter History###BodyCountPlayerHistory", ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse)
    {
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(860, 480),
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
        _partyOnly = false;
        _saveBanner = string.Empty;
        _coLocationTarget = null;

        WindowName = $"{name}@{homeWorld} — Full Encounter History###BodyCountPlayerHistory";
        Reload();
        IsOpen = true;
    }

    public void Reload()
    {
        if (string.IsNullOrEmpty(_playerName))
            return;

        var pname = _playerName;
        var world = _homeWorld;

        Task.Run(() =>
        {
            var meta = Plugin.Database.GetPlayerMetaAndCount(pname, world);
            var hist = Plugin.Database.GetPlayerHistory(pname, world);
            if (_playerName == pname && _homeWorld == world)
            {
                _isFavorite = meta.IsFavorite;
                _note = meta.Note;
                _history = hist;
            }
        });
    }

    private void LoadCoLocation(EncounterFeedRow target)
    {
        _coLocationTarget = target;
        int win = _coLocationWindowMin;
        Task.Run(() =>
        {
            var rows = Plugin.Database.GetCoLocatedEncounters(target.TerritoryId, target.TimestampUtc, win, target.Name, target.HomeWorld);
            _coLocatedPlayers = rows;
        });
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
        var activeState = plugin.GetActivePlayerState(_playerName, _homeWorld);
        bool isLiveNow = activeState != null && activeState.WasPresentLastTick;

        if (_isFavorite)
            ImGui.TextColored(new Vector4(1.0f, 0.85f, 0.2f, 1.0f), "★");
        else
            ImGui.TextDisabled("☆");

        ImGui.SameLine();
        ImGui.TextColored(new Vector4(0.45f, 0.85f, 1.0f, 1.0f), $"{_playerName}@{_homeWorld}");

        if (_history.Count > 0 && !string.IsNullOrWhiteSpace(_history[0].FcTag))
        {
            ImGui.SameLine();
            ImGui.TextColored(new Vector4(0.95f, 0.75f, 0.35f, 1.0f), $"«{_history[0].FcTag}»");
        }

        ImGui.SameLine();
        ImGui.TextDisabled($"| ID: {_playerId}");

        if (isLiveNow)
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

        if (_history.Count > 0)
        {
            var first = _history[^1].TimestampUtc.ToLocalTime();
            var last = _history[0].TimestampUtc.ToLocalTime();
            var distinctZones = _history.Select(x => x.TerritoryId).Distinct().Count();
            var partyCount = _history.Count(x => x.IsPartyMember);
            long totalSec = _history.Sum(x => (long)x.DurationSec);
            if (isLiveNow && activeState != null)
            {
                long liveTotal = activeState.BaseDurationSec + Math.Max(0, (long)(DateTime.UtcNow - activeState.SegmentStartedUtc).TotalSeconds);
                totalSec += Math.Max(0, liveTotal - _history[0].DurationSec);
            }

            var topZone = _history
                .GroupBy(x => x.TerritoryId)
                .OrderByDescending(g => g.Count())
                .First();

            ImGui.Text($"Encounters: {_history.Count}  |  Total Time: {FormatDuration(totalSec)}  |  Party: {partyCount}x  |  Zones: {distinctZones}  |  Top Zone: {GetZoneName(topZone.Key)} ({topZone.Count()}x)");
            ImGui.TextDisabled($"First Met: {first:yyyy-MM-dd HH:mm:ss}   •   Last Met: {last:yyyy-MM-dd HH:mm:ss}");
        }

        var cdText = plugin.GetCooldownText(_playerName, _homeWorld);
        bool isReady = cdText.StartsWith("Ready", StringComparison.Ordinal);
        ImGui.TextColored(
            isReady ? new Vector4(0.4f, 1.0f, 0.5f, 1.0f) : new Vector4(1.0f, 0.85f, 0.45f, 1.0f),
            $"Next Encounter Log: {cdText}"
        );

        ImGui.Separator();

        if (ImGui.Checkbox("Starred (★)", ref _isFavorite))
        {
            Plugin.Database.SetPlayerMeta(_playerName, _homeWorld, _isFavorite, _note);
            plugin.SetPlayerFavoriteCache(_playerName, _homeWorld, _isFavorite);
            _saveBanner = "Updated star.";
        }

        ImGui.SameLine();
        ImGui.SetNextItemWidth(420 * scale);
        ImGui.InputTextWithHint("##PlayerNote", "Add personal note (e.g. FC mate, PF static, Limsa AFK)...", ref _note, 256);

        ImGui.SameLine();
        if (ImGui.Button("Save Note"))
        {
            Plugin.Database.SetPlayerMeta(_playerName, _homeWorld, _isFavorite, _note);
            plugin.SetPlayerFavoriteCache(_playerName, _homeWorld, _isFavorite);
            _saveBanner = "Note saved.";
        }

        if (!string.IsNullOrEmpty(_saveBanner))
        {
            ImGui.SameLine();
            ImGui.TextColored(new Vector4(0.5f, 1.0f, 0.5f, 1.0f), _saveBanner);
        }

        ImGui.Separator();

        ImGui.SetNextItemWidth(175 * scale);
        ImGui.InputTextWithHint("##HistZoneFilter", "Filter by zone...", ref _zoneFilter, 64);

        ImGui.SameLine();
        var jobs = new List<string> { "All Jobs" };
        jobs.AddRange(_history.Select(x => x.ClassJob).Where(j => !string.IsNullOrWhiteSpace(j)).Distinct().OrderBy(j => j));
        ImGui.SetNextItemWidth(135 * scale);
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

        ImGui.SameLine();
        ImGui.Checkbox("Party Only", ref _partyOnly);

        var filtered = _history.Where(h =>
        {
            if (_partyOnly && !h.IsPartyMember)
                return false;
            if (_jobFilter != "All Jobs" && !string.Equals(h.ClassJob, _jobFilter, StringComparison.OrdinalIgnoreCase))
                return false;
            if (!string.IsNullOrWhiteSpace(_zoneFilter) && !GetZoneName(h.TerritoryId).Contains(_zoneFilter, StringComparison.OrdinalIgnoreCase))
                return false;
            return true;
        }).ToList();

        ImGui.SameLine();
        ImGui.TextDisabled($"Showing {filtered.Count} of {_history.Count}");

        const ImGuiTableFlags flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollY;
        using var table = ImRaii.Table("##FullPlayerHistoryTable", 9, flags, Vector2.Zero);
        if (!table.Success)
            return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("#", ImGuiTableColumnFlags.None, 38);
        ImGui.TableSetupColumn("Date & Time", ImGuiTableColumnFlags.None, 145);
        ImGui.TableSetupColumn("Duration", ImGuiTableColumnFlags.None, 85);
        ImGui.TableSetupColumn("Zone", ImGuiTableColumnFlags.None, 165);
        ImGui.TableSetupColumn("Job", ImGuiTableColumnFlags.None, 105);
        ImGui.TableSetupColumn("Status", ImGuiTableColumnFlags.None, 95);
        ImGui.TableSetupColumn("Party", ImGuiTableColumnFlags.None, 48);
        ImGui.TableSetupColumn("Dist", ImGuiTableColumnFlags.None, 55);
        ImGui.TableSetupColumn("Co-Location", ImGuiTableColumnFlags.None, 110);
        ImGui.TableHeadersRow();

        for (int i = 0; i < filtered.Count; i++)
        {
            var h = filtered[i];
            int origIdx = _history.IndexOf(h);
            int encounterNumber = _history.Count - origIdx;
            bool isRowLive = origIdx == 0 && isLiveNow && activeState != null;

            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextDisabled($"#{encounterNumber}");

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(h.TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"));
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip($"Coordinates: ({h.Position.X:F1}, {h.Position.Y:F1}, {h.Position.Z:F1})\nHome: {h.HomeWorld} | Current: {h.CurrentWorld}\nFC: {(string.IsNullOrEmpty(h.FcTag) ? "None" : $"«{h.FcTag}»")}");

            ImGui.TableNextColumn();
            if (isRowLive && activeState != null)
            {
                long liveSec = activeState.BaseDurationSec + Math.Max(0, (long)(DateTime.UtcNow - activeState.SegmentStartedUtc).TotalSeconds);
                ImGui.TextColored(new Vector4(0.4f, 1.0f, 0.5f, 1.0f), $"{FormatDuration(liveSec)} ●");
            }
            else
            {
                ImGui.TextUnformatted(FormatDuration(h.DurationSec));
            }

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(GetZoneName(h.TerritoryId));

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(h.ClassJob);

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(h.OnlineStatus);

            ImGui.TableNextColumn();
            if (h.IsPartyMember)
                ImGui.TextColored(new Vector4(0.45f, 0.85f, 1.0f, 1.0f), "Yes");
            else
                ImGui.TextDisabled("No");

            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{h.Distance:F1}m");

            ImGui.TableNextColumn();
            if (ImGui.SmallButton($"Who Was There##coloc_{h.Id}"))
            {
                LoadCoLocation(h);
                ImGui.OpenPopup("CoLocationModal");
            }
        }

        DrawCoLocationModal();
    }

    private void DrawCoLocationModal()
    {
        bool open = true;
        ImGui.SetNextWindowSize(new Vector2(680, 400) * ImGuiHelpers.GlobalScale, ImGuiCond.FirstUseEver);
        using var popup = ImRaii.PopupModal("CoLocationModal", ref open);
        if (!popup.Success || _coLocationTarget == null)
            return;

        var target = _coLocationTarget;
        ImGui.TextColored(new Vector4(0.45f, 0.85f, 1.0f, 1.0f), $"Who Else Was in {GetZoneName(target.TerritoryId)}?");
        ImGui.TextDisabled($"Around {target.TimestampUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss} (with {target.Name}@{target.HomeWorld})");

        ImGui.SetNextItemWidth(160 * ImGuiHelpers.GlobalScale);
        if (ImGui.SliderInt("Time Window (± min)", ref _coLocationWindowMin, 1, 30))
            LoadCoLocation(target);

        ImGui.SameLine();
        ImGui.TextDisabled($"Found {_coLocatedPlayers.Count} player(s)");

        ImGui.SameLine(ImGui.GetWindowWidth() - 85 * ImGuiHelpers.GlobalScale);
        if (ImGui.Button("Close"))
            ImGui.CloseCurrentPopup();

        ImGui.Separator();

        using var table = ImRaii.Table("##CoLocTable", 6, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY, Vector2.Zero);
        if (!table.Success)
            return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Offset", ImGuiTableColumnFlags.None, 70);
        ImGui.TableSetupColumn("Player", ImGuiTableColumnFlags.None, 175);
        ImGui.TableSetupColumn("FC", ImGuiTableColumnFlags.None, 65);
        ImGui.TableSetupColumn("World", ImGuiTableColumnFlags.None, 95);
        ImGui.TableSetupColumn("Job", ImGuiTableColumnFlags.None, 105);
        ImGui.TableSetupColumn("Party", ImGuiTableColumnFlags.None, 50);
        ImGui.TableHeadersRow();

        foreach (var row in _coLocatedPlayers)
        {
            ImGui.TableNextRow();
            var delta = row.TimestampUtc - target.TimestampUtc;
            string sign = delta.TotalSeconds >= 0 ? "+" : "-";
            var abs = delta.Duration();

            ImGui.TableNextColumn();
            ImGui.TextDisabled($"{sign}{(int)abs.TotalMinutes}m {abs.Seconds:D2}s");

            ImGui.TableNextColumn();
            if (ImGui.Selectable($"{row.Name}##coloc_jump_{row.Id}", false, ImGuiSelectableFlags.SpanAllColumns))
            {
                ImGui.CloseCurrentPopup();
                OpenForPlayer(row.PlayerId, row.Name, row.HomeWorld);
            }

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(string.IsNullOrEmpty(row.FcTag) ? "-" : $"«{row.FcTag}»");

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(row.HomeWorld);

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(row.ClassJob);

            ImGui.TableNextColumn();
            if (row.IsPartyMember)
                ImGui.TextColored(new Vector4(0.45f, 0.85f, 1.0f, 1.0f), "Yes");
            else
                ImGui.TextDisabled("No");
        }
    }

    public static string FormatDuration(long totalSeconds)
    {
        if (totalSeconds <= 0)
            return "< 1m";
        var ts = TimeSpan.FromSeconds(totalSeconds);
        if (ts.TotalHours >= 1)
            return $"{(int)ts.TotalHours}h {ts.Minutes:D2}m";
        if (ts.TotalMinutes >= 1)
            return $"{ts.Minutes}m {ts.Seconds:D2}s";
        return $"{ts.Seconds}s";
    }
}
