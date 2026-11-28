using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Lumina.Excel.Sheets;

namespace BodyCount.Windows;

public class MainWindow : Window, IDisposable
{
    private readonly Plugin plugin;

    private List<PlayerLeaderboardRow> _cachedLeaderboard = new();
    private List<EncounterFeedRow> _cachedFeed = new();
    private (int Total, int Unique, int Today) _stats;
    private DateTime _lastRefreshUtc = DateTime.MinValue;
    private readonly Dictionary<uint, string> _zoneNameCache = new();

    private string _searchQuery = string.Empty;
    private string _selectedWorld = "All Worlds";
    private string _selectedJob = "All Jobs";
    private string _zoneFilter = string.Empty;
    private int _minEncounters = 1;
    private int _timeFilterIdx = 0;
    private bool _onlyNearbyNow = false;

    private PlayerLeaderboardRow? _inspectedPlayer;
    private List<EncounterFeedRow> _inspectedHistory = new();
    private string _statusBanner = string.Empty;

    private static readonly string[] TimeFilterLabels =
    {
        "All Time",
        "Last 24 Hours",
        "Last 7 Days",
        "Last 30 Days"
    };

    public MainWindow(Plugin plugin)
        : base("BodyCount — Encounter Tracker##BodyCountMain", ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse)
    {
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(780, 480),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue)
        };

        this.plugin = plugin;
    }

    public void Dispose() { }

    private void RefreshData(bool force = false)
    {
        if (!force && (DateTime.UtcNow - _lastRefreshUtc).TotalSeconds < 3.0)
            return;

        _lastRefreshUtc = DateTime.UtcNow;
        _stats = Plugin.Database.GetGlobalStats();
        _cachedLeaderboard = Plugin.Database.GetAllPlayerSummaries();
        _cachedFeed = Plugin.Database.GetRecentEncounters(1000);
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
        RefreshData();

        DrawTopBar();
        ImGui.Separator();
        DrawFilterBar();
        ImGui.Separator();

        using var tabs = ImRaii.TabBar("##BodyCountTabs");
        if (tabs.Success)
        {
            using (var tab = ImRaii.TabItem("Player Leaderboard"))
            {
                if (tab.Success)
                    DrawLeaderboardTab();
            }

            using (var tab = ImRaii.TabItem("Live Encounter Feed"))
            {
                if (tab.Success)
                    DrawRecentFeedTab();
            }
        }

        DrawInspectorPopup();
    }

    private void DrawTopBar()
    {
        ImGui.TextColored(new Vector4(0.45f, 0.85f, 1.0f, 1.0f), $"Unique Players: {_stats.Unique:N0}");
        ImGui.SameLine(0, 20 * ImGuiHelpers.GlobalScale);
        ImGui.TextColored(new Vector4(0.55f, 1.0f, 0.65f, 1.0f), $"Total Encounters: {_stats.Total:N0}");
        ImGui.SameLine(0, 20 * ImGuiHelpers.GlobalScale);
        ImGui.TextColored(new Vector4(1.0f, 0.85f, 0.45f, 1.0f), $"Today: {_stats.Today:N0}");
        ImGui.SameLine(0, 20 * ImGuiHelpers.GlobalScale);
        ImGui.TextDisabled($"Nearby Now: {plugin.NearbyPlayerIds.Count}");

        float rightButtonsWidth = 235 * ImGuiHelpers.GlobalScale;
        ImGui.SameLine(Math.Max(ImGui.GetCursorPosX(), ImGui.GetWindowWidth() - rightButtonsWidth));

        if (ImGui.Button("Refresh"))
            RefreshData(true);

        ImGui.SameLine();
        if (ImGui.Button("Export CSV"))
            ExportCsv();

        ImGui.SameLine();
        if (ImGui.Button("Settings"))
            plugin.ToggleConfigUi();

        if (!string.IsNullOrEmpty(_statusBanner))
        {
            ImGui.TextColored(new Vector4(0.5f, 1.0f, 0.5f, 1.0f), _statusBanner);
        }
    }

    private void DrawFilterBar()
    {
        float scale = ImGuiHelpers.GlobalScale;

        ImGui.SetNextItemWidth(190 * scale);
        ImGui.InputTextWithHint("##SearchName", "Search player or ID...", ref _searchQuery, 64);

        ImGui.SameLine();
        var worlds = new List<string> { "All Worlds" };
        worlds.AddRange(_cachedLeaderboard.Select(x => x.HomeWorld).Where(w => !string.IsNullOrWhiteSpace(w)).Distinct().OrderBy(w => w));
        ImGui.SetNextItemWidth(135 * scale);
        using (var combo = ImRaii.Combo("##WorldFilter", _selectedWorld))
        {
            if (combo.Success)
            {
                foreach (var w in worlds)
                {
                    if (ImGui.Selectable(w, w == _selectedWorld))
                        _selectedWorld = w;
                }
            }
        }

        ImGui.SameLine();
        var jobs = new List<string> { "All Jobs" };
        jobs.AddRange(_cachedLeaderboard.Select(x => x.LastJob).Where(j => !string.IsNullOrWhiteSpace(j)).Distinct().OrderBy(j => j));
        ImGui.SetNextItemWidth(135 * scale);
        using (var combo = ImRaii.Combo("##JobFilter", _selectedJob))
        {
            if (combo.Success)
            {
                foreach (var j in jobs)
                {
                    if (ImGui.Selectable(j, j == _selectedJob))
                        _selectedJob = j;
                }
            }
        }

        ImGui.SameLine();
        ImGui.SetNextItemWidth(150 * scale);
        ImGui.InputTextWithHint("##ZoneFilter", "Filter zone...", ref _zoneFilter, 64);

        ImGui.SetNextItemWidth(150 * scale);
        ImGui.SliderInt("Min Encounters", ref _minEncounters, 1, 50);

        ImGui.SameLine();
        ImGui.SetNextItemWidth(135 * scale);
        ImGui.Combo("##TimeFilter", ref _timeFilterIdx, TimeFilterLabels, TimeFilterLabels.Length);

        ImGui.SameLine();
        ImGui.Checkbox("Nearby Right Now", ref _onlyNearbyNow);

        ImGui.SameLine();
        if (ImGui.Button("Reset Filters"))
        {
            _searchQuery = string.Empty;
            _selectedWorld = "All Worlds";
            _selectedJob = "All Jobs";
            _zoneFilter = string.Empty;
            _minEncounters = 1;
            _timeFilterIdx = 0;
            _onlyNearbyNow = false;
        }
    }

    private DateTime GetCutoffUtc() => _timeFilterIdx switch
    {
        1 => DateTime.UtcNow.AddHours(-24),
        2 => DateTime.UtcNow.AddDays(-7),
        3 => DateTime.UtcNow.AddDays(-30),
        _ => DateTime.MinValue
    };

    private void DrawLeaderboardTab()
    {
        var cutoff = GetCutoffUtc();
        var nearby = plugin.NearbyPlayerIds;

        var filtered = _cachedLeaderboard.Where(p =>
        {
            if (p.EncounterCount < _minEncounters)
                return false;
            if (p.LastSeenUtc < cutoff)
                return false;
            if (_onlyNearbyNow && !nearby.Contains(p.PlayerId))
                return false;
            if (_selectedWorld != "All Worlds" && !string.Equals(p.HomeWorld, _selectedWorld, StringComparison.OrdinalIgnoreCase))
                return false;
            if (_selectedJob != "All Jobs" && !string.Equals(p.LastJob, _selectedJob, StringComparison.OrdinalIgnoreCase))
                return false;
            if (!string.IsNullOrWhiteSpace(_searchQuery))
            {
                bool matchName = p.Name.Contains(_searchQuery, StringComparison.OrdinalIgnoreCase);
                bool matchId = p.PlayerId.ToString().Contains(_searchQuery, StringComparison.OrdinalIgnoreCase);
                if (!matchName && !matchId)
                    return false;
            }
            if (!string.IsNullOrWhiteSpace(_zoneFilter))
            {
                var zoneName = GetZoneName(p.LastTerritoryId);
                if (!zoneName.Contains(_zoneFilter, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            return true;
        }).ToList();

        ImGui.TextDisabled($"Showing {filtered.Count} of {_cachedLeaderboard.Count} players (click any row for full history)");

        const ImGuiTableFlags flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable
                                    | ImGuiTableFlags.ScrollY | ImGuiTableFlags.Sortable;

        using var table = ImRaii.Table("##LeaderboardTable", 7, flags, Vector2.Zero);
        if (!table.Success)
            return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Player", ImGuiTableColumnFlags.DefaultSort, 180);
        ImGui.TableSetupColumn("World", ImGuiTableColumnFlags.None, 100);
        ImGui.TableSetupColumn("Count", ImGuiTableColumnFlags.PreferSortDescending, 65);
        ImGui.TableSetupColumn("Last Job", ImGuiTableColumnFlags.None, 110);
        ImGui.TableSetupColumn("Last Zone", ImGuiTableColumnFlags.None, 160);
        ImGui.TableSetupColumn("Avg Dist", ImGuiTableColumnFlags.None, 70);
        ImGui.TableSetupColumn("Last Seen", ImGuiTableColumnFlags.PreferSortDescending, 130);
        ImGui.TableHeadersRow();

        var sortSpecs = ImGui.TableGetSortSpecs();
        if (sortSpecs.SpecsCount > 0)
        {
            var spec = sortSpecs.Specs;
            bool asc = spec.SortDirection == ImGuiSortDirection.Ascending;
            filtered = spec.ColumnIndex switch
            {
                0 => asc ? filtered.OrderBy(x => x.Name).ToList() : filtered.OrderByDescending(x => x.Name).ToList(),
                1 => asc ? filtered.OrderBy(x => x.HomeWorld).ToList() : filtered.OrderByDescending(x => x.HomeWorld).ToList(),
                2 => asc ? filtered.OrderBy(x => x.EncounterCount).ToList() : filtered.OrderByDescending(x => x.EncounterCount).ToList(),
                3 => asc ? filtered.OrderBy(x => x.LastJob).ToList() : filtered.OrderByDescending(x => x.LastJob).ToList(),
                4 => asc ? filtered.OrderBy(x => GetZoneName(x.LastTerritoryId)).ToList() : filtered.OrderByDescending(x => GetZoneName(x.LastTerritoryId)).ToList(),
                5 => asc ? filtered.OrderBy(x => x.AvgDistance).ToList() : filtered.OrderByDescending(x => x.AvgDistance).ToList(),
                6 => asc ? filtered.OrderBy(x => x.LastSeenUtc).ToList() : filtered.OrderByDescending(x => x.LastSeenUtc).ToList(),
                _ => filtered
            };
        }

        foreach (var row in filtered)
        {
            ImGui.TableNextRow();
            bool isNearby = nearby.Contains(row.PlayerId);

            ImGui.TableNextColumn();
            if (isNearby)
                ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.4f, 1.0f, 0.5f, 1.0f));

            string label = isNearby ? $"● {row.Name}##{row.PlayerId}" : $"{row.Name}##{row.PlayerId}";
            if (ImGui.Selectable(label, false, ImGuiSelectableFlags.SpanAllColumns))
            {
                _inspectedPlayer = row;
                _inspectedHistory = Plugin.Database.GetPlayerHistory(row.PlayerId, row.Name, row.HomeWorld);
                ImGui.OpenPopup("PlayerHistoryPopup");
            }

            if (isNearby)
                ImGui.PopStyleColor();

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(row.HomeWorld);

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(row.EncounterCount.ToString());

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(row.LastJob);

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(GetZoneName(row.LastTerritoryId));

            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{row.AvgDistance:F1}m");

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(FormatRelativeTime(row.LastSeenUtc));
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip($"First seen: {row.FirstSeenUtc.ToLocalTime():yyyy-MM-dd HH:mm}\nLast seen: {row.LastSeenUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}\nID: {row.PlayerId}");
        }
    }

    private void DrawRecentFeedTab()
    {
        var cutoff = GetCutoffUtc();
        var filtered = _cachedFeed.Where(e =>
        {
            if (e.TimestampUtc < cutoff)
                return false;
            if (_selectedWorld != "All Worlds" && !string.Equals(e.HomeWorld, _selectedWorld, StringComparison.OrdinalIgnoreCase))
                return false;
            if (_selectedJob != "All Jobs" && !string.Equals(e.ClassJob, _selectedJob, StringComparison.OrdinalIgnoreCase))
                return false;
            if (!string.IsNullOrWhiteSpace(_searchQuery) && !e.Name.Contains(_searchQuery, StringComparison.OrdinalIgnoreCase))
                return false;
            if (!string.IsNullOrWhiteSpace(_zoneFilter) && !GetZoneName(e.TerritoryId).Contains(_zoneFilter, StringComparison.OrdinalIgnoreCase))
                return false;
            return true;
        }).ToList();

        const ImGuiTableFlags flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollY;
        using var table = ImRaii.Table("##RecentFeedTable", 6, flags, Vector2.Zero);
        if (!table.Success)
            return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Time", ImGuiTableColumnFlags.None, 140);
        ImGui.TableSetupColumn("Player", ImGuiTableColumnFlags.None, 170);
        ImGui.TableSetupColumn("World", ImGuiTableColumnFlags.None, 100);
        ImGui.TableSetupColumn("Job", ImGuiTableColumnFlags.None, 110);
        ImGui.TableSetupColumn("Zone", ImGuiTableColumnFlags.None, 170);
        ImGui.TableSetupColumn("Distance", ImGuiTableColumnFlags.None, 70);
        ImGui.TableHeadersRow();

        foreach (var item in filtered)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(item.TimestampUtc.ToLocalTime().ToString("MM-dd HH:mm:ss"));

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(item.Name);

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(item.HomeWorld);

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(item.ClassJob);

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(GetZoneName(item.TerritoryId));

            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{item.Distance:F1}m");
        }
    }

    private void DrawInspectorPopup()
    {
        bool open = true;
        ImGui.SetNextWindowSize(new Vector2(620, 380) * ImGuiHelpers.GlobalScale, ImGuiCond.FirstUseEver);
        using var popup = ImRaii.PopupModal("PlayerHistoryPopup", ref open);
        if (!popup.Success || _inspectedPlayer == null)
            return;

        var p = _inspectedPlayer;
        ImGui.TextColored(new Vector4(0.45f, 0.85f, 1.0f, 1.0f), $"{p.Name}@{p.HomeWorld}");
        ImGui.SameLine();
        ImGui.TextDisabled($"(ID: {p.PlayerId})");
        ImGui.Text($"Total Encounters: {p.EncounterCount} | First Seen: {p.FirstSeenUtc.ToLocalTime():g} | Last Seen: {p.LastSeenUtc.ToLocalTime():g}");

        ImGui.SameLine(ImGui.GetWindowWidth() - 90 * ImGuiHelpers.GlobalScale);
        if (ImGui.Button("Close"))
            ImGui.CloseCurrentPopup();

        ImGui.Separator();

        using var table = ImRaii.Table("##InspectorHistoryTable", 4, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY, Vector2.Zero);
        if (table.Success)
        {
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableSetupColumn("Timestamp", ImGuiTableColumnFlags.None, 150);
            ImGui.TableSetupColumn("Zone", ImGuiTableColumnFlags.None, 200);
            ImGui.TableSetupColumn("Job", ImGuiTableColumnFlags.None, 120);
            ImGui.TableSetupColumn("Distance", ImGuiTableColumnFlags.None, 80);
            ImGui.TableHeadersRow();

            foreach (var h in _inspectedHistory)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(h.TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"));
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(GetZoneName(h.TerritoryId));
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(h.ClassJob);
                ImGui.TableNextColumn();
                ImGui.TextUnformatted($"{h.Distance:F1}m");
            }
        }
    }

    private void ExportCsv()
    {
        try
        {
            var path = Path.Combine(Plugin.PluginInterface.ConfigDirectory.FullName, $"bodycount_export_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
            var sb = new StringBuilder();
            sb.AppendLine("PlayerId,Name,HomeWorld,EncounterCount,LastJob,LastZone,AvgDistance,FirstSeenUtc,LastSeenUtc");
            foreach (var r in _cachedLeaderboard)
            {
                sb.AppendLine($"{r.PlayerId},\"{r.Name}\",\"{r.HomeWorld}\",{r.EncounterCount},\"{r.LastJob}\",\"{GetZoneName(r.LastTerritoryId)}\",{r.AvgDistance:F2},{r.FirstSeenUtc:O},{r.LastSeenUtc:O}");
            }
            File.WriteAllText(path, sb.ToString());
            _statusBanner = $"Exported {_cachedLeaderboard.Count} players to {Path.GetFileName(path)}";
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Failed to export CSV");
            _statusBanner = "CSV export failed (see /xllog)";
        }
    }

    private static string FormatRelativeTime(DateTime utc)
    {
        var diff = DateTime.UtcNow - utc;
        if (diff.TotalSeconds < 60)
            return "Just now";
        if (diff.TotalMinutes < 60)
            return $"{(int)diff.TotalMinutes}m ago";
        if (diff.TotalHours < 24)
            return $"{(int)diff.TotalHours}h ago";
        return $"{(int)diff.TotalDays}d ago";
    }
}
