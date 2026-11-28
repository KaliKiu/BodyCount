using BodyCount.Windows;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Game.Command;
using Dalamud.Game.Gui.NamePlate;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;
using Lumina.Excel.Sheets;

namespace BodyCount;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ITextureProvider TextureProvider { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static IPlayerState PlayerState { get; private set; } = null!;
    [PluginService] internal static IDataManager DataManager { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IObjectTable ObjectTable { get; private set; } = null!;
    [PluginService] internal static IChatGui ChatGui { get; private set; } = null!;
    [PluginService] internal static INamePlateGui NamePlateGui { get; private set; } = null!;

    internal static EncounterDatabase Database { get; private set; } = null!;

    private readonly ConcurrentDictionary<string, PlayerTrackState> _playerStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _encounterCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> _favoritePlayers = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> NearbyPlayerKeys { get; } = new(StringComparer.OrdinalIgnoreCase);

    private const string CommandName = "/bodycount";

    public Configuration Configuration { get; init; }

    public readonly WindowSystem WindowSystem = new("BodyCount");
    private ConfigWindow ConfigWindow { get; init; }
    private MainWindow MainWindow { get; init; }
    private PlayerHistoryWindow PlayerHistoryWindow { get; init; }

    private DateTime _lastTick = DateTime.MinValue;

    public Plugin()
    {
        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        Database = new EncounterDatabase();

        var latestStates = Database.LoadAllLatestStates();
        foreach (var (key, dbState) in latestStates)
        {
            var estimatedEnd = dbState.TimestampUtc.AddSeconds(Math.Max(0, dbState.DurationSec));
            _playerStates[key] = new PlayerTrackState
            {
                LastLoggedUtc = dbState.TimestampUtc,
                SegmentStartedUtc = estimatedEnd,
                BaseDurationSec = dbState.DurationSec,
                ActiveDbRowId = dbState.RowId,
                LastTerritoryId = dbState.TerritoryId,
                LeftAtUtc = estimatedEnd
            };
        }

        var (counts, favorites) = Database.LoadNameplateCaches();
        foreach (var (key, cnt) in counts)
            _encounterCounts[key] = cnt;
        foreach (var favKey in favorites)
            _favoritePlayers[favKey] = true;

        Log.Information($"[BodyCount] Loaded {latestStates.Count} player state(s) and {_encounterCounts.Count} nameplate counter(s).");

        ConfigWindow = new ConfigWindow(this);
        MainWindow = new MainWindow(this);
        PlayerHistoryWindow = new PlayerHistoryWindow(this);

        WindowSystem.AddWindow(ConfigWindow);
        WindowSystem.AddWindow(MainWindow);
        WindowSystem.AddWindow(PlayerHistoryWindow);

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open the BodyCount encounter tracker window."
        });

        PluginInterface.UiBuilder.Draw += WindowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi += ToggleConfigUi;
        PluginInterface.UiBuilder.OpenMainUi += ToggleMainUi;

        NamePlateGui.OnNamePlateUpdate += OnNamePlateUpdate;
        NamePlateGui.RequestRedraw();

        Framework.Update += OnUpdate;
    }

    public bool IsPlayerNearby(string name, string homeWorld)
        => NearbyPlayerKeys.Contains(EncounterDatabase.BuildPlayerKey(name, homeWorld));

    public PlayerTrackState? GetActivePlayerState(string name, string homeWorld)
        => _playerStates.TryGetValue(EncounterDatabase.BuildPlayerKey(name, homeWorld), out var state) ? state : null;

    private bool _logNextNameplatePass = true;

    public void RequestNameplateRefresh()
    {
        _logNextNameplatePass = true;
        NamePlateGui.RequestRedraw();
    }

    public void SetPlayerFavoriteCache(string name, string homeWorld, bool isFavorite)
    {
        var key = EncounterDatabase.BuildPlayerKey(name, homeWorld);
        if (isFavorite)
            _favoritePlayers[key] = true;
        else
            _favoritePlayers.TryRemove(key, out _);

        RequestNameplateRefresh();
    }

    public void RemovePlayerFromCache(string name, string homeWorld)
    {
        var key = EncounterDatabase.BuildPlayerKey(name, homeWorld);
        _playerStates.TryRemove(key, out _);
        _encounterCounts.TryRemove(key, out _);
        _favoritePlayers.TryRemove(key, out _);
        RequestNameplateRefresh();
    }

    public void OpenPlayerHistory(ulong playerId, string name, string homeWorld)
        => PlayerHistoryWindow.OpenForPlayer(playerId, name, homeWorld);

    public void ResetDatabase()
    {
        _playerStates.Clear();
        _encounterCounts.Clear();
        _favoritePlayers.Clear();
        NearbyPlayerKeys.Clear();
        Database.ResetAllData();
        PlayerHistoryWindow.IsOpen = false;
        MainWindow.RefreshData(true);
        RequestNameplateRefresh();
        Log.Information("[BodyCount] Database reset completed.");
    }

    public string GetCooldownText(string name, string homeWorld)
    {
        var state = GetActivePlayerState(name, homeWorld);
        if (state == null)
            return "Ready (not seen yet)";

        if (state.WasPresentLastTick)
            return "In range now (timer starts when you separate)";

        var now = DateTime.UtcNow;
        var sameZoneCd = TimeSpan.FromMinutes(Configuration.SameZoneCooldownMinutes);
        var zoneCd = TimeSpan.FromMinutes(Configuration.ZoneSwitchCooldownMinutes);

        var away = state.LeftAtUtc.HasValue ? now - state.LeftAtUtc.Value : TimeSpan.Zero;
        var sameZoneLeft = sameZoneCd - away;

        if (sameZoneLeft <= TimeSpan.Zero)
            return "Ready to log";

        var zoneSwitchLeft = zoneCd - away;
        string sameZoneStr = FormatShortSpan(sameZoneLeft);

        if (zoneSwitchLeft <= TimeSpan.Zero)
            return $"{sameZoneStr} in same zone (Ready if zone changed)";

        return $"{sameZoneStr} same-zone (or {FormatShortSpan(zoneSwitchLeft)} + zone switch)";
    }

    private static string FormatShortSpan(TimeSpan ts)
    {
        if (ts.TotalHours >= 1)
            return $"{(int)ts.TotalHours}h {ts.Minutes:D2}m";
        if (ts.TotalMinutes >= 1)
            return $"{ts.Minutes}m {ts.Seconds:D2}s";
        return $"{Math.Max(1, ts.Seconds)}s";
    }

    public static string FormatNameplateBadge(string template, int count, bool isFavorite)
    {
        if (string.IsNullOrEmpty(template))
            template = " · {count}×";

        return template
            .Replace("{count}", count.ToString(), StringComparison.OrdinalIgnoreCase)
            .Replace("{star}", isFavorite ? "\uE03C " : string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    private int FindCountByNameFallback(string name)
    {
        string prefix = name.Trim().ToLowerInvariant() + "@";
        int total = 0;
        foreach (var (k, v) in _encounterCounts)
        {
            if (k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                total += v;
        }
        return total;
    }

    private void OnNamePlateUpdate(INamePlateUpdateContext context, IReadOnlyList<INamePlateUpdateHandler> handlers)
    {
        if (!Configuration.ShowNameplateCounter)
            return;

        var localPlayer = ObjectTable.LocalPlayer;
        uint localEntityId = localPlayer?.EntityId ?? 0;

        if (Configuration.HideNameplateInCombat && localPlayer != null && localPlayer.StatusFlags.HasFlag(StatusFlags.InCombat))
            return;

        int seenPlayers = 0;
        int matchedPlayers = 0;

        foreach (var handler in handlers)
        {
            var pc = handler.PlayerCharacter ?? handler.GameObject as IPlayerCharacter;
            if (pc == null || pc.EntityId == localEntityId)
                continue;

            seenPlayers++;
            string name = pc.Name.TextValue;
            if (string.IsNullOrWhiteSpace(name))
                continue;

            string world = pc.HomeWorld.ValueNullable?.Name.ExtractText() ?? string.Empty;
            string key = EncounterDatabase.BuildPlayerKey(name, string.IsNullOrWhiteSpace(world) ? "Unknown" : world);

            if (!_encounterCounts.TryGetValue(key, out int count))
                count = FindCountByNameFallback(name);

            if (count < Configuration.NameplateMinEncounters)
                continue;

            matchedPlayers++;
            bool isFav = _favoritePlayers.ContainsKey(key);
            string badgeText = FormatNameplateBadge(Configuration.NameplateFormat, count, isFav);
            if (string.IsNullOrEmpty(badgeText))
                continue;

            ushort textColor = (Configuration.NameplateGoldForFavorites && isFav)
                ? (ushort)31
                : Configuration.NameplateTextColorId;
            ushort glowColor = Configuration.NameplateGlowColorId;

            switch (Configuration.NameplatePosition)
            {
                case 1: // Left of Player Name
                    handler.NameParts.Text = PrependNameBadge(handler.NameParts.Text, pc.Name.TextValue, badgeText, textColor, glowColor);
                    break;

                case 2: // Right of FC Tag (fallback to Right of Name if no FC)
                    if (handler.FreeCompanyTag != null && !string.IsNullOrWhiteSpace(handler.FreeCompanyTag.TextValue))
                        handler.FreeCompanyTag = AppendBadge(handler.FreeCompanyTag, badgeText, textColor, glowColor);
                    else
                        handler.NameParts.Text = AppendNameBadge(handler.NameParts.Text, pc.Name.TextValue, badgeText, textColor, glowColor);
                    break;

                case 3: // Title / Sub-Line
                    string trimmedBadge = badgeText.Trim();
                    if (handler.TitleParts.Text == null || string.IsNullOrWhiteSpace(handler.TitleParts.Text.TextValue))
                        handler.TitleParts.Text = BuildStyledBadge(trimmedBadge, textColor, glowColor);
                    else
                        handler.TitleParts.Text = AppendBadge(handler.TitleParts.Text, " " + trimmedBadge, textColor, glowColor);
                    break;

                default: // 0: Right of Player Name
                    handler.NameParts.Text = AppendNameBadge(handler.NameParts.Text, pc.Name.TextValue, badgeText, textColor, glowColor);
                    break;
            }
        }

        if (_logNextNameplatePass && seenPlayers > 0)
        {
            _logNextNameplatePass = false;
            Log.Information($"[BodyCount] NamePlate pass: {seenPlayers} player(s) visible, {matchedPlayers} badge(s) applied.");
        }
    }

    private static void AppendStyledText(SeStringBuilder b, string text, ushort textColor, ushort glowColor)
    {
        var uiColors = DataManager.GetExcelSheet<UIColor>();
        bool validText = textColor > 0 && uiColors?.TryGetRow(textColor, out _) == true;
        bool validGlow = glowColor > 0 && uiColors?.TryGetRow(glowColor, out _) == true;

        if (validText)
            b.AddUiForeground(textColor);
        if (validGlow)
            b.AddUiGlow(glowColor);

        b.AddText(text);

        if (validGlow)
            b.AddUiGlowOff();
        if (validText)
            b.AddUiForegroundOff();
    }

    private static SeString BuildStyledBadge(string text, ushort textColor, ushort glowColor)
    {
        var b = new SeStringBuilder();
        AppendStyledText(b, text, textColor, glowColor);
        return b.Build();
    }

    private static SeString AppendBadge(SeString? original, string text, ushort textColor, ushort glowColor)
    {
        var b = new SeStringBuilder();
        if (original != null && original.Payloads.Count > 0)
            b.Append(original);
        AppendStyledText(b, text, textColor, glowColor);
        return b.Build();
    }

    private static SeString AppendNameBadge(SeString? original, string fallbackName, string text, ushort textColor, ushort glowColor)
    {
        var b = new SeStringBuilder();
        if (original != null && original.Payloads.Count > 0)
            b.Append(original);
        else
            b.AddText(fallbackName);

        AppendStyledText(b, text, textColor, glowColor);
        return b.Build();
    }

    private static SeString PrependNameBadge(SeString? original, string fallbackName, string text, ushort textColor, ushort glowColor)
    {
        var b = new SeStringBuilder();
        AppendStyledText(b, text, textColor, glowColor);

        if (original != null && original.Payloads.Count > 0)
            b.Append(original);
        else
            b.AddText(fallbackName);

        return b.Build();
    }

    public void OnUpdate(IFramework framework)
    {
        if (!Configuration.TrackingEnabled)
            return;

        if ((DateTime.UtcNow - _lastTick).TotalMilliseconds < Configuration.CooldownPlayerCheckMs)
            return;

        _lastTick = DateTime.UtcNow;
        CheckForPlayers();
    }

    public void CheckForPlayers()
    {
        var localPlayer = ObjectTable.LocalPlayer;
        if (localPlayer == null)
            return;

        var myPos = localPlayer.Position;
        var now = DateTime.UtcNow;
        var territoryId = ClientState.TerritoryType;

        var inRangeThisTick = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var newEncounters = new List<PlayerEncounter>();
        int visibleCount = 0;

        foreach (var obj in ObjectTable)
        {
            var encounter = FetchPlayer(obj, myPos, territoryId, localPlayer.EntityId);
            if (encounter == null)
                continue;

            visibleCount++;
            var e = encounter.Value;
            var key = EncounterDatabase.BuildPlayerKey(e.Name, e.HomeWorld);
            var who = $"{e.Name}@{e.HomeWorld}".PadRight(32);

            bool keepByParty = Configuration.KeepPartyDurationActive && e.IsPartyMember;
            if (e.Distance > Configuration.MaxDistance && !keepByParty)
            {
                Log.Debug($"[{e.PlayerId}] {who} | {e.Distance,5:F1}m | SKIP    | Out of range (> {Configuration.MaxDistance:F0}m)");
                continue;
            }

            inRangeThisTick.Add(key);

            if (CheckValidity(e, key))
            {
                newEncounters.Add(e);
                _encounterCounts.AddOrUpdate(key, 1, (_, c) => c + 1);
            }
        }

        NearbyPlayerKeys.Clear();
        NearbyPlayerKeys.UnionWith(inRangeThisTick);

        int departedCount = 0;
        var durationUpdates = new List<(long RowId, int DurationSec)>();

        foreach (var (key, state) in _playerStates)
        {
            if (!inRangeThisTick.Contains(key) && state.WasPresentLastTick)
            {
                state.WasPresentLastTick = false;
                state.LeftAtUtc = now;
                departedCount++;

                int segmentSec = Math.Max(0, (int)(now - state.SegmentStartedUtc).TotalSeconds);
                state.BaseDurationSec += segmentSec;
                state.SegmentStartedUtc = now;

                if (state.ActiveDbRowId > 0)
                    durationUpdates.Add((state.ActiveDbRowId, state.BaseDurationSec));

                Log.Debug($"[{key}] {"(Departed)".PadRight(32)} |   ---  | LEFT    | Session duration: {PlayerHistoryWindow.FormatDuration(state.BaseDurationSec)}");
            }
        }

        if (newEncounters.Count > 0)
            RequestNameplateRefresh();

        if (newEncounters.Count > 0 || durationUpdates.Count > 0)
        {
            Task.Run(() =>
            {
                if (newEncounters.Count > 0)
                {
                    var inserted = Database.InsertEncounters(newEncounters);
                    foreach (var (playerKey, rowId) in inserted)
                    {
                        if (_playerStates.TryGetValue(playerKey, out var st))
                            st.ActiveDbRowId = rowId;
                    }
                    HandleEncounterAlerts(newEncounters);
                }

                foreach (var (rowId, dur) in durationUpdates)
                    Database.UpdateEncounterDuration(rowId, dur);

                if (PlayerHistoryWindow.IsOpen)
                    PlayerHistoryWindow.Reload();
            });
        }

        Log.Information($"=== TICK [Zone {territoryId}] Visible: {visibleCount} | InRange: {inRangeThisTick.Count} | Left: {departedCount} | Logged: {newEncounters.Count} ===");
    }

    private void HandleEncounterAlerts(List<PlayerEncounter> logged)
    {
        if (!Configuration.NotifyOnFavoriteNearby && !Configuration.NotifyOnRepeatEncounter)
            return;

        foreach (var e in logged)
        {
            var (isFav, note, count) = Database.GetPlayerMetaAndCount(e.Name, e.HomeWorld);

            if (Configuration.NotifyOnFavoriteNearby && isFav)
            {
                string noteSuffix = string.IsNullOrWhiteSpace(note) ? string.Empty : $" ({note})";
                ChatGui.Print($"[BodyCount] ★ Starred player nearby: {e.Name}@{e.HomeWorld} — Encounter #{count}{noteSuffix}");
            }
            else if (Configuration.NotifyOnRepeatEncounter && count >= Configuration.RepeatThresholdForAlert)
            {
                ChatGui.Print($"[BodyCount] Repeat encounter: {e.Name}@{e.HomeWorld} — Encounter #{count}");
            }
        }
    }

    private PlayerEncounter? FetchPlayer(IGameObject obj, Vector3 myPos, uint territoryId, uint localEntityId)
    {
        if (obj is not IPlayerCharacter pc || pc.EntityId == localEntityId)
            return null;

        return new PlayerEncounter(
            PlayerId: pc.GameObjectId != 0 ? pc.GameObjectId : pc.EntityId,
            Name: pc.Name.TextValue,
            HomeWorld: pc.HomeWorld.ValueNullable?.Name.ExtractText() ?? "Unknown",
            CurrentWorld: pc.CurrentWorld.ValueNullable?.Name.ExtractText() ?? "Unknown",
            FcTag: pc.CompanyTag.TextValue,
            Position: pc.Position,
            Distance: Vector3.Distance(myPos, pc.Position),
            ClassJob: pc.ClassJob.ValueNullable?.Name.ExtractText() ?? "Unknown",
            OnlineStatus: pc.OnlineStatus.ValueNullable?.Name.ExtractText() ?? "None",
            IsPartyMember: pc.StatusFlags.HasFlag(StatusFlags.PartyMember),
            IsInCombat: pc.StatusFlags.HasFlag(StatusFlags.InCombat),
            TerritoryId: territoryId,
            TimestampUtc: DateTime.UtcNow
        );
    }

    private bool CheckValidity(PlayerEncounter encounter, string key)
    {
        var now = encounter.TimestampUtc;
        var who = $"{encounter.Name}@{encounter.HomeWorld}".PadRight(32);
        var prefix = $"[{encounter.PlayerId}] {who} | {encounter.Distance,5:F1}m";

        var zoneCooldown = TimeSpan.FromMinutes(Configuration.ZoneSwitchCooldownMinutes);
        var sameZoneCooldown = TimeSpan.FromMinutes(Configuration.SameZoneCooldownMinutes);

        if (!_playerStates.TryGetValue(key, out var state))
        {
            _playerStates[key] = new PlayerTrackState
            {
                LastLoggedUtc = now,
                SegmentStartedUtc = now,
                BaseDurationSec = 0,
                ActiveDbRowId = 0,
                LastTerritoryId = encounter.TerritoryId,
                WasPresentLastTick = true
            };
            Log.Information($"{prefix} | VALID   | New encounter ({encounter.ClassJob})");
            return true;
        }

        // Still continuously in range from previous tick -> keep active session running without splitting
        if (state.WasPresentLastTick)
        {
            state.LastTerritoryId = encounter.TerritoryId;
            return false;
        }

        // Returning after being away
        var awayDuration = state.LeftAtUtc.HasValue ? now - state.LeftAtUtc.Value : TimeSpan.Zero;
        bool zoneChanged = state.LastTerritoryId != 0 && state.LastTerritoryId != encounter.TerritoryId;

        bool passedZoneSwitch = zoneChanged && awayDuration >= zoneCooldown;
        bool passedSameZone = awayDuration >= sameZoneCooldown;

        state.SegmentStartedUtc = now;
        state.WasPresentLastTick = true;
        state.LeftAtUtc = null;
        state.LastTerritoryId = encounter.TerritoryId;

        if (passedZoneSwitch || passedSameZone)
        {
            state.LastLoggedUtc = now;
            state.BaseDurationSec = 0;
            state.ActiveDbRowId = 0;

            string reason = passedZoneSwitch
                ? $"Zone changed + {awayDuration.TotalMinutes:F0}m away"
                : $"{awayDuration.TotalMinutes:F0}m away (same-zone gap)";
            Log.Information($"{prefix} | VALID   | {reason} ({encounter.ClassJob})");
            return true;
        }

        var remaining = sameZoneCooldown - awayDuration;
        Log.Debug($"{prefix} | RESUME  | Resumed session ({FormatShortSpan(remaining)} left before new log)");
        return false;
    }

    public void Dispose()
    {
        NamePlateGui.OnNamePlateUpdate -= OnNamePlateUpdate;
        NamePlateGui.RequestRedraw();

        Database?.Dispose();
        PluginInterface.UiBuilder.Draw -= WindowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi -= ToggleConfigUi;
        PluginInterface.UiBuilder.OpenMainUi -= ToggleMainUi;
        Framework.Update -= OnUpdate;

        WindowSystem.RemoveAllWindows();

        ConfigWindow.Dispose();
        MainWindow.Dispose();
        PlayerHistoryWindow.Dispose();

        CommandManager.RemoveHandler(CommandName);
    }

    private void OnCommand(string command, string args)
        => MainWindow.Toggle();

    public void ToggleConfigUi() => ConfigWindow.Toggle();
    public void ToggleMainUi() => MainWindow.Toggle();
}
