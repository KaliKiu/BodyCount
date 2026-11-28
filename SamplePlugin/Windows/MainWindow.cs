using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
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
    private (int Total, int Unique, int Today, int RepeatPlayers, long TotalDurationSec) _stats;
    private (List<CategoryStatRow> TopZones, List<CategoryStatRow> TopWorlds, List<CategoryStatRow> TopFcs, List<CategoryStatRow> TopJobs, int[] HourlyBuckets) _analytics
        = (new(), new(), new(), new(), new int[24]);

    private DateTime _lastRefreshUtc = DateTime.MinValue;
    private int _isRefreshing = 0;
    private readonly Dictionary<uint, string> _zoneNameCache = new();

    private string _searchQuery = string.Empty;
    private string _selectedWorld = "All Worlds";
    private string _selectedFc = "All FCs";
    private string _selectedJob = "All Jobs";
    private string _zoneFilter = string.Empty;
    private int _minEncounters = 1;
    private int _timeFilterIdx = 0;
    private bool _pinNearbyToTop = true;
    private bool _onlyNearbyNow = false;
    private bool _onlyParty = false;
    private bool _onlyFavorites = false;
    private bool _onlyWithNotes = false;
    private string _statusBanner = string.Empty;

    private static readonly string[] TimeFilterLabels =
    {
        "All Time",
        "Last 1 Hour",
        "Last 24 Hours",
        "Last 7 Days",
        "Last 30 Days"
    };

    public MainWindow(Plugin plugin)
        : base("BodyCount — Encounter Tracker##BodyCountMain", ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse)
    {
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(920, 540),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue)
        };

        this.plugin = plugin;
    }

    public void Dispose() { }

    public void RefreshData(bool force = false)
    {
        float interval = Math.Max(0.5f, plugin.Configuration.UiRefreshIntervalSeconds);
        if (!force && (DateTime.UtcNow - _lastRefreshUtc).TotalSeconds < interval)
            return;

        if (Interlocked.CompareExchange(ref _isRefreshing, 1, 0) != 0)
            return;

        _lastRefreshUtc = DateTime.UtcNow;

        Task.Run(() =>
        {
            try
            {
                var stats = Plugin.Database.GetGlobalStats();
                var board = Plugin.Database.GetAllPlayerSummaries();
                var feed = Plugin.Database.GetRecentEncounters(1000);
                var analytics = Plugin.Database.GetAnalytics();

                _stats = stats;
                _cachedLeaderboard = board;
                _cachedFeed = feed;
                _analytics = analytics;
            }
            finally
            {
                Interlocked.Exchange(ref _isRefreshing, 0);
            }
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

            using (var tab = ImRaii.TabItem("Analytics & Insights"))
            {
                if (tab.Success)
                    DrawAnalyticsTab();
            }
        }
    }

    private void DrawTopBar()
    {
        float scale = ImGuiHelpers.GlobalScale;
        float repeatPct = _stats.Unique > 0 ? (_stats.RepeatPlayers * 100f / _stats.Unique) : 0f;

        ImGui.TextColored(new Vector4(0.45f, 0.85f, 1.0f, 1.0f), $"Unique: {_stats.Unique:N0}");
        ImGui.SameLine(0, 14 * scale);
        ImGui.TextColored(new Vector4(0.55f, 1.0f, 0.65f, 1.0f), $"Total: {_stats.Total:N0}");
        ImGui.SameLine(0, 14 * scale);
        ImGui.TextColored(new Vector4(1.0f, 0.85f, 0.45f, 1.0f), $"Today: {_stats.Today:N0}");
        ImGui.SameLine(0, 14 * scale);
        ImGui.TextColored(new Vector4(0.85f, 0.65f, 1.0f, 1.0f), $"Repeats: {_stats.RepeatPlayers:N0} ({repeatPct:F0}%)");
        ImGui.SameLine(0, 14 * scale);
        ImGui.TextColored(new Vector4(0.65f, 0.9f, 0.95f, 1.0f), $"Time: {PlayerHistoryWindow.FormatDuration(_stats.TotalDurationSec)}");
        ImGui.SameLine(0, 14 * scale);

        if (plugin.Configuration.TrackingEnabled)
            ImGui.TextColored(new Vector4(0.4f, 1.0f, 0.5f, 1.0f), $"● Active ({plugin.NearbyPlayerKeys.Count})");
        else
            ImGui.TextColored(new Vector4(1.0f, 0.45f, 0.45f, 1.0f), "❚❚ Paused");

        float rightButtonsWidth = 295 * scale;
        ImGui.SameLine(Math.Max(ImGui.GetCursorPosX(), ImGui.GetWindowWidth() - rightButtonsWidth));

        if (ImGui.Button(plugin.Configuration.TrackingEnabled ? "Pause" : "Resume"))
        {
            plugin.Configuration.TrackingEnabled = !plugin.Configuration.TrackingEnabled;
            plugin.Configuration.Save();
        }

        ImGui.SameLine();
        if (ImGui.Button("Refresh"))
            RefreshData(true);

        ImGui.SameLine();
        if (ImGui.Button("Export CSV"))
            ExportCsv();

        ImGui.SameLine();
        if (ImGui.Button("Settings"))
            plugin.ToggleConfigUi();

        if (!string.IsNullOrEmpty(_statusBanner))
            ImGui.TextColored(new Vector4(0.5f, 1.0f, 0.5f, 1.0f), _statusBanner);
    }

    private void DrawFilterBar()
    {
        float scale = ImGuiHelpers.GlobalScale;

        ImGui.SetNextItemWidth(185 * scale);
        ImGui.InputTextWithHint("##SearchName", "Name, FC, ID, or note...", ref _searchQuery, 64);

        ImGui.SameLine();
        var worlds = new List<string> { "All Worlds" };
        worlds.AddRange(_cachedLeaderboard.Select(x => x.HomeWorld).Where(w => !string.IsNullOrWhiteSpace(w)).Distinct().OrderBy(w => w));
        ImGui.SetNextItemWidth(120 * scale);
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
        var fcs = new List<string> { "All FCs" };
        fcs.AddRange(_cachedLeaderboard.Select(x => x.FcTag).Where(f => !string.IsNullOrWhiteSpace(f)).Distinct().OrderBy(f => f));
        ImGui.SetNextItemWidth(105 * scale);
        using (var combo = ImRaii.Combo("##FcFilter", _selectedFc))
        {
            if (combo.Success)
            {
                foreach (var f in fcs)
                {
                    if (ImGui.Selectable(f == "All FCs" ? f : $"«{f}»", f == _selectedFc))
                        _selectedFc = f;
                }
            }
        }

        ImGui.SameLine();
        var jobs = new List<string> { "All Jobs" };
        jobs.AddRange(_cachedLeaderboard.Select(x => x.LastJob).Where(j => !string.IsNullOrWhiteSpace(j)).Distinct().OrderBy(j => j));
        ImGui.SetNextItemWidth(120 * scale);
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
        ImGui.SetNextItemWidth(135 * scale);
        ImGui.InputTextWithHint("##ZoneFilter", "Filter zone...", ref _zoneFilter, 64);

        ImGui.SameLine();
        ImGui.SetNextItemWidth(125 * scale);
        ImGui.Combo("##TimeFilter", ref _timeFilterIdx, TimeFilterLabels, TimeFilterLabels.Length);

        ImGui.SetNextItemWidth(135 * scale);
        ImGui.SliderInt("Min Count", ref _minEncounters, 1, 50);

        ImGui.SameLine();
        ImGui.Checkbox("Pin Nearby", ref _pinNearbyToTop);

        ImGui.SameLine();
        ImGui.Checkbox("Nearby Now", ref _onlyNearbyNow);

        ImGui.SameLine();
        ImGui.Checkbox("Party Only", ref _onlyParty);

        ImGui.SameLine();
        ImGui.Checkbox("★ Favorites", ref _onlyFavorites);

        ImGui.SameLine();
        ImGui.Checkbox("Has Note", ref _onlyWithNotes);

        ImGui.SameLine();
        if (ImGui.Button("Reset"))
        {
            _searchQuery = string.Empty;
            _selectedWorld = "All Worlds";
            _selectedFc = "All FCs";
            _selectedJob = "All Jobs";
            _zoneFilter = string.Empty;
            _minEncounters = 1;
            _timeFilterIdx = 0;
            _pinNearbyToTop = true;
            _onlyNearbyNow = false;
            _onlyParty = false;
            _onlyFavorites = false;
            _onlyWithNotes = false;
        }
    }

    private DateTime GetCutoffUtc() => _timeFilterIdx switch
    {
        1 => DateTime.UtcNow.AddHours(-1),
        2 => DateTime.UtcNow.AddHours(-24),
        3 => DateTime.UtcNow.AddDays(-7),
        4 => DateTime.UtcNow.AddDays(-30),
        _ => DateTime.MinValue
    };

    private void DrawLeaderboardTab()
    {
        var cutoff = GetCutoffUtc();

        var filtered = _cachedLeaderboard.Where(p =>
        {
            if (p.EncounterCount < _minEncounters)
                return false;
            if (p.LastSeenUtc < cutoff)
                return false;
            if (_onlyNearbyNow && !plugin.IsPlayerNearby(p.Name, p.HomeWorld))
                return false;
            if (_onlyParty && p.PartyEncountersCount == 0)
                return false;
            if (_onlyFavorites && !p.IsFavorite)
                return false;
            if (_onlyWithNotes && string.IsNullOrWhiteSpace(p.Note))
                return false;
            if (_selectedWorld != "All Worlds" && !string.Equals(p.HomeWorld, _selectedWorld, StringComparison.OrdinalIgnoreCase))
                return false;
            if (_selectedFc != "All FCs" && !string.Equals(p.FcTag, _selectedFc, StringComparison.OrdinalIgnoreCase))
                return false;
            if (_selectedJob != "All Jobs" && !string.Equals(p.LastJob, _selectedJob, StringComparison.OrdinalIgnoreCase))
                return false;
            if (!string.IsNullOrWhiteSpace(_searchQuery))
            {
                bool matchName = p.Name.Contains(_searchQuery, StringComparison.OrdinalIgnoreCase);
                bool matchFc = p.FcTag.Contains(_searchQuery, StringComparison.OrdinalIgnoreCase);
                bool matchId = p.PlayerId.ToString().Contains(_searchQuery, StringComparison.OrdinalIgnoreCase);
                bool matchNote = p.Note.Contains(_searchQuery, StringComparison.OrdinalIgnoreCase);
                if (!matchName && !matchFc && !matchId && !matchNote)
                    return false;
            }
            if (!string.IsNullOrWhiteSpace(_zoneFilter))
            {
                if (!GetZoneName(p.LastTerritoryId).Contains(_zoneFilter, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            return true;
        }).ToList();

        ImGui.TextDisabled($"Showing {filtered.Count} of {_cachedLeaderboard.Count} players (click any row to pop open full history window)");

        if (!string.IsNullOrWhiteSpace(_searchQuery) && filtered.Count > 0)
        {
            var topMatch = filtered[0];
            ImGui.SameLine();
            if (ImGui.SmallButton($"Open Full History: {topMatch.Name} ({topMatch.EncounterCount})"))
                plugin.OpenPlayerHistory(topMatch.PlayerId, topMatch.Name, topMatch.HomeWorld);
        }

        const ImGuiTableFlags flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable
                                    | ImGuiTableFlags.ScrollY | ImGuiTableFlags.Sortable;

        using var table = ImRaii.Table("##LeaderboardTable", 10, flags, Vector2.Zero);
        if (!table.Success)
            return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("★", ImGuiTableColumnFlags.None, 26);
        ImGui.TableSetupColumn("Player", ImGuiTableColumnFlags.None, 175);
        ImGui.TableSetupColumn("FC", ImGuiTableColumnFlags.None, 65);
        ImGui.TableSetupColumn("World", ImGuiTableColumnFlags.None, 95);
        ImGui.TableSetupColumn("Count", ImGuiTableColumnFlags.DefaultSort | ImGuiTableColumnFlags.PreferSortDescending, 52);
        ImGui.TableSetupColumn("Time", ImGuiTableColumnFlags.PreferSortDescending, 72);
        ImGui.TableSetupColumn("Zones", ImGuiTableColumnFlags.PreferSortDescending, 48);
        ImGui.TableSetupColumn("Last Job", ImGuiTableColumnFlags.None, 100);
        ImGui.TableSetupColumn("Last Zone", ImGuiTableColumnFlags.None, 155);
        ImGui.TableSetupColumn("Last Seen", ImGuiTableColumnFlags.PreferSortDescending, 85);
        ImGui.TableHeadersRow();

        IOrderedEnumerable<PlayerLeaderboardRow> ordered = _pinNearbyToTop
            ? filtered.OrderByDescending(x => plugin.IsPlayerNearby(x.Name, x.HomeWorld))
            : filtered.OrderBy(_ => 0);

        var sortSpecs = ImGui.TableGetSortSpecs();
        if (sortSpecs.SpecsCount > 0)
        {
            var spec = sortSpecs.Specs;
            bool asc = spec.SortDirection == ImGuiSortDirection.Ascending;
            ordered = spec.ColumnIndex switch
            {
                0 => asc ? ordered.ThenBy(x => x.IsFavorite) : ordered.ThenByDescending(x => x.IsFavorite),
                1 => asc ? ordered.ThenBy(x => x.Name) : ordered.ThenByDescending(x => x.Name),
                2 => asc ? ordered.ThenBy(x => x.FcTag) : ordered.ThenByDescending(x => x.FcTag),
                3 => asc ? ordered.ThenBy(x => x.HomeWorld) : ordered.ThenByDescending(x => x.HomeWorld),
                4 => asc ? ordered.ThenBy(x => x.EncounterCount) : ordered.ThenByDescending(x => x.EncounterCount),
                5 => asc ? ordered.ThenBy(x => x.TotalDurationSec) : ordered.ThenByDescending(x => x.TotalDurationSec),
                6 => asc ? ordered.ThenBy(x => x.UniqueZonesCount) : ordered.ThenByDescending(x => x.UniqueZonesCount),
                7 => asc ? ordered.ThenBy(x => x.LastJob) : ordered.ThenByDescending(x => x.LastJob),
                8 => asc ? ordered.ThenBy(x => GetZoneName(x.LastTerritoryId)) : ordered.ThenByDescending(x => GetZoneName(x.LastTerritoryId)),
                9 => asc ? ordered.ThenBy(x => x.LastSeenUtc) : ordered.ThenByDescending(x => x.LastSeenUtc),
                _ => ordered.ThenByDescending(x => x.EncounterCount)
            };
        }
        else
        {
            ordered = ordered.ThenByDescending(x => x.EncounterCount);
        }

        filtered = ordered.ThenByDescending(x => x.LastSeenUtc).ToList();

        foreach (var row in filtered)
        {
            ImGui.TableNextRow();
            var activeState = plugin.GetActivePlayerState(row.Name, row.HomeWorld);
            bool isNearby = plugin.IsPlayerNearby(row.Name, row.HomeWorld);

            ImGui.TableNextColumn();
            if (row.IsFavorite)
                ImGui.TextColored(new Vector4(1.0f, 0.85f, 0.2f, 1.0f), "★");
            else
                ImGui.TextDisabled("☆");

            ImGui.TableNextColumn();
            if (isNearby)
                ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.4f, 1.0f, 0.5f, 1.0f));

            string noteBadge = string.IsNullOrWhiteSpace(row.Note) ? string.Empty : " [Note]";
            string label = isNearby
                ? $"● {row.Name}{noteBadge}##{row.Name}_{row.HomeWorld}"
                : $"{row.Name}{noteBadge}##{row.Name}_{row.HomeWorld}";

            if (ImGui.Selectable(label, false, ImGuiSelectableFlags.SpanAllColumns))
                plugin.OpenPlayerHistory(row.PlayerId, row.Name, row.HomeWorld);

            if (isNearby)
                ImGui.PopStyleColor();

            using (var ctx = ImRaii.ContextPopupItem($"ctx_{row.Name}_{row.HomeWorld}"))
            {
                if (ctx.Success)
                {
                    if (ImGui.MenuItem("Open Full History Window"))
                        plugin.OpenPlayerHistory(row.PlayerId, row.Name, row.HomeWorld);

                    if (ImGui.MenuItem(row.IsFavorite ? "Remove Star (☆)" : "Star Player (★)"))
                    {
                        bool nextFav = !row.IsFavorite;
                        Plugin.Database.SetPlayerMeta(row.Name, row.HomeWorld, nextFav, row.Note);
                        plugin.SetPlayerFavoriteCache(row.Name, row.HomeWorld, nextFav);
                        RefreshData(true);
                    }
                    if (ImGui.MenuItem("Copy Name@World"))
                    {
                        ImGui.SetClipboardText($"{row.Name}@{row.HomeWorld}");
                        _statusBanner = $"Copied {row.Name}@{row.HomeWorld}";
                    }
                    if (ImGui.MenuItem($"Filter by World: {row.HomeWorld}"))
                        _selectedWorld = row.HomeWorld;
                    if (!string.IsNullOrWhiteSpace(row.FcTag) && ImGui.MenuItem($"Filter by FC: «{row.FcTag}»"))
                        _selectedFc = row.FcTag;
                    if (ImGui.MenuItem($"Filter by Zone: {GetZoneName(row.LastTerritoryId)}"))
                        _zoneFilter = GetZoneName(row.LastTerritoryId);
                    ImGui.Separator();
                    if (ImGui.MenuItem("Delete Player Records"))
                    {
                        plugin.RemovePlayerFromCache(row.Name, row.HomeWorld);
                        Plugin.Database.DeletePlayerHistory(row.Name, row.HomeWorld);
                        RefreshData(true);
                    }
                }
            }

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(string.IsNullOrEmpty(row.FcTag) ? "-" : $"«{row.FcTag}»");

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(row.HomeWorld);

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(row.EncounterCount.ToString());

            ImGui.TableNextColumn();
            long displayDur = row.TotalDurationSec;
            if (activeState != null)
            {
                long latestLive = activeState.BaseDurationSec +
                    (isNearby && activeState.WasPresentLastTick
                        ? Math.Max(0, (long)(DateTime.UtcNow - activeState.SegmentStartedUtc).TotalSeconds)
                        : 0);
                displayDur = Math.Max(displayDur, latestLive);
            }
            ImGui.TextUnformatted(PlayerHistoryWindow.FormatDuration(displayDur));

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(row.UniqueZonesCount.ToString());

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(row.LastJob);

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(GetZoneName(row.LastTerritoryId));

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(FormatRelativeTime(row.LastSeenUtc));
            if (ImGui.IsItemHovered())
            {
                var tip = $"First seen: {row.FirstSeenUtc.ToLocalTime():yyyy-MM-dd HH:mm}\n" +
                          $"Last seen: {row.LastSeenUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}\n" +
                          $"Next log: {plugin.GetCooldownText(row.Name, row.HomeWorld)}\n" +
                          $"Last status: {row.LastStatus}\n" +
                          $"Party encounters: {row.PartyEncountersCount}\n" +
                          $"ID: {row.PlayerId}";
                if (!string.IsNullOrWhiteSpace(row.Note))
                    tip += $"\nNote: {row.Note}";
                ImGui.SetTooltip(tip);
            }
        }
    }

    private void DrawRecentFeedTab()
    {
        var cutoff = GetCutoffUtc();
        var filtered = _cachedFeed.Where(e =>
        {
            if (e.TimestampUtc < cutoff)
                return false;
            if (_onlyParty && !e.IsPartyMember)
                return false;
            if (_selectedWorld != "All Worlds" && !string.Equals(e.HomeWorld, _selectedWorld, StringComparison.OrdinalIgnoreCase))
                return false;
            if (_selectedFc != "All FCs" && !string.Equals(e.FcTag, _selectedFc, StringComparison.OrdinalIgnoreCase))
                return false;
            if (_selectedJob != "All Jobs" && !string.Equals(e.ClassJob, _selectedJob, StringComparison.OrdinalIgnoreCase))
                return false;
            if (!string.IsNullOrWhiteSpace(_searchQuery) && !e.Name.Contains(_searchQuery, StringComparison.OrdinalIgnoreCase))
                return false;
            if (!string.IsNullOrWhiteSpace(_zoneFilter) && !GetZoneName(e.TerritoryId).Contains(_zoneFilter, StringComparison.OrdinalIgnoreCase))
                return false;
            return true;
        }).ToList();

        ImGui.TextDisabled($"Showing {filtered.Count} recent encounters (click any row to inspect full player history)");

        const ImGuiTableFlags flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollY;
        using var table = ImRaii.Table("##RecentFeedTable", 9, flags, Vector2.Zero);
        if (!table.Success)
            return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Time", ImGuiTableColumnFlags.None, 130);
        ImGui.TableSetupColumn("Player", ImGuiTableColumnFlags.None, 165);
        ImGui.TableSetupColumn("FC", ImGuiTableColumnFlags.None, 65);
        ImGui.TableSetupColumn("World", ImGuiTableColumnFlags.None, 95);
        ImGui.TableSetupColumn("Job", ImGuiTableColumnFlags.None, 100);
        ImGui.TableSetupColumn("Status", ImGuiTableColumnFlags.None, 90);
        ImGui.TableSetupColumn("Party", ImGuiTableColumnFlags.None, 48);
        ImGui.TableSetupColumn("Duration", ImGuiTableColumnFlags.None, 75);
        ImGui.TableSetupColumn("Zone", ImGuiTableColumnFlags.None, 165);
        ImGui.TableHeadersRow();

        foreach (var item in filtered)
        {
            ImGui.TableNextRow();
            var activeState = plugin.GetActivePlayerState(item.Name, item.HomeWorld);
            bool isLive = activeState != null && activeState.WasPresentLastTick && activeState.ActiveDbRowId == item.Id;

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(item.TimestampUtc.ToLocalTime().ToString("MM-dd HH:mm:ss"));

            ImGui.TableNextColumn();
            if (ImGui.Selectable($"{item.Name}##feed_{item.Id}", false, ImGuiSelectableFlags.SpanAllColumns))
                plugin.OpenPlayerHistory(item.PlayerId, item.Name, item.HomeWorld);

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(string.IsNullOrEmpty(item.FcTag) ? "-" : $"«{item.FcTag}»");

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(item.HomeWorld);

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(item.ClassJob);

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(item.OnlineStatus);

            ImGui.TableNextColumn();
            if (item.IsPartyMember)
                ImGui.TextColored(new Vector4(0.45f, 0.85f, 1.0f, 1.0f), "Yes");
            else
                ImGui.TextDisabled("No");

            ImGui.TableNextColumn();
            if (isLive && activeState != null)
            {
                long liveSec = activeState.BaseDurationSec + Math.Max(0, (long)(DateTime.UtcNow - activeState.SegmentStartedUtc).TotalSeconds);
                ImGui.TextColored(new Vector4(0.4f, 1.0f, 0.5f, 1.0f), $"{PlayerHistoryWindow.FormatDuration(liveSec)} ●");
            }
            else
            {
                ImGui.TextUnformatted(PlayerHistoryWindow.FormatDuration(item.DurationSec));
            }

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(GetZoneName(item.TerritoryId));
        }
    }

    private void DrawAnalyticsTab()
    {
        using var child = ImRaii.Child("##AnalyticsScroll", Vector2.Zero, false);
        if (!child.Success)
            return;

        float scale = ImGuiHelpers.GlobalScale;
        float halfWidth = (ImGui.GetContentRegionAvail().X - 12 * scale) * 0.5f;
        float cardHeight = 225 * scale;

        using (var c1 = ImRaii.Child("##AnalyticsZones", new Vector2(halfWidth, cardHeight), true))
        {
            if (c1.Success)
            {
                ImGui.TextColored(new Vector4(0.45f, 0.85f, 1.0f, 1.0f), "Top 10 Zones");
                ImGui.Separator();
                int maxZone = _analytics.TopZones.Count > 0 ? _analytics.TopZones[0].Count : 1;
                foreach (var z in _analytics.TopZones)
                {
                    float frac = (float)z.Count / Math.Max(1, maxZone);
                    ImGui.ProgressBar(frac, new Vector2(-1, 0), $"{GetZoneName(z.NumericKey)} ({z.Count})");
                }
            }
        }

        ImGui.SameLine();

        using (var c2 = ImRaii.Child("##AnalyticsFcs", new Vector2(halfWidth, cardHeight), true))
        {
            if (c2.Success)
            {
                ImGui.TextColored(new Vector4(0.95f, 0.75f, 0.35f, 1.0f), "Top 10 Free Companies");
                ImGui.Separator();
                int maxFc = _analytics.TopFcs.Count > 0 ? _analytics.TopFcs[0].Count : 1;
                foreach (var f in _analytics.TopFcs)
                {
                    float frac = (float)f.Count / Math.Max(1, maxFc);
                    ImGui.ProgressBar(frac, new Vector2(-1, 0), $"«{f.Key}» ({f.Count})");
                }
            }
        }

        using (var c3 = ImRaii.Child("##AnalyticsWorlds", new Vector2(halfWidth, cardHeight), true))
        {
            if (c3.Success)
            {
                ImGui.TextColored(new Vector4(0.55f, 1.0f, 0.65f, 1.0f), "Top 10 Home Worlds");
                ImGui.Separator();
                int maxWorld = _analytics.TopWorlds.Count > 0 ? _analytics.TopWorlds[0].Count : 1;
                foreach (var w in _analytics.TopWorlds)
                {
                    float frac = (float)w.Count / Math.Max(1, maxWorld);
                    ImGui.ProgressBar(frac, new Vector2(-1, 0), $"{w.Key} ({w.Count})");
                }
            }
        }

        ImGui.SameLine();

        using (var c4 = ImRaii.Child("##AnalyticsHours", new Vector2(halfWidth, cardHeight), true))
        {
            if (c4.Success)
            {
                ImGui.TextColored(new Vector4(0.85f, 0.65f, 1.0f, 1.0f), "Activity by Hour of Day (Local Time)");
                ImGui.Separator();
                int maxHour = Math.Max(1, _analytics.HourlyBuckets.Max());
                for (int h = 0; h < 24; h++)
                {
                    int cnt = _analytics.HourlyBuckets[h];
                    float frac = (float)cnt / maxHour;
                    ImGui.ProgressBar(frac, new Vector2(-1, 14 * scale), $"{h:00}:00 — {cnt}");
                }
            }
        }
    }

    private void ExportCsv()
    {
        try
        {
            var path = Path.Combine(Plugin.PluginInterface.ConfigDirectory.FullName, $"bodycount_export_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
            var sb = new StringBuilder();
            sb.AppendLine("PlayerId,Name,HomeWorld,FcTag,EncounterCount,TotalDurationSec,UniqueZones,PartyEncounters,LastJob,LastStatus,LastZone,IsFavorite,Note,FirstSeenUtc,LastSeenUtc");
            foreach (var r in _cachedLeaderboard)
            {
                string safeNote = r.Note.Replace("\"", "\"\"");
                sb.AppendLine($"{r.PlayerId},\"{r.Name}\",\"{r.HomeWorld}\",\"{r.FcTag}\",{r.EncounterCount},{r.TotalDurationSec},{r.UniqueZonesCount},{r.PartyEncountersCount},\"{r.LastJob}\",\"{r.LastStatus}\",\"{GetZoneName(r.LastTerritoryId)}\",{r.IsFavorite},\"{safeNote}\",{r.FirstSeenUtc:O},{r.LastSeenUtc:O}");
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
