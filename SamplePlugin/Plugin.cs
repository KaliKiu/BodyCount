using BodyCount.Windows;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;
using System;
using System.Collections.Generic;
using System.Numerics;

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

    internal static EncounterDatabase Database { get; private set; } = null!;

    private readonly Dictionary<ulong, PlayerTrackState> _playerStates = new();
    public HashSet<ulong> NearbyPlayerIds { get; } = new();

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

        Framework.Update += OnUpdate;
    }

    public void OpenPlayerHistory(ulong playerId, string name, string homeWorld)
    {
        PlayerHistoryWindow.OpenForPlayer(playerId, name, homeWorld);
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

        var inRangeThisTick = new HashSet<ulong>();
        var newEncounters = new List<PlayerEncounter>();
        int visibleCount = 0;

        foreach (var obj in ObjectTable)
        {
            var encounter = FetchPlayer(obj, myPos, territoryId, localPlayer.EntityId);
            if (encounter == null)
                continue;

            visibleCount++;
            var e = encounter.Value;
            var who = $"{e.Name}@{e.HomeWorld}".PadRight(32);

            if (e.Distance > Configuration.MaxDistance)
            {
                Log.Debug($"[{e.PlayerId}] {who} | {e.Distance,5:F1}m | SKIP    | Out of range (> {Configuration.MaxDistance:F0}m)");
                continue;
            }

            inRangeThisTick.Add(e.PlayerId);

            if (CheckValidity(e))
                newEncounters.Add(e);
        }

        NearbyPlayerIds.Clear();
        NearbyPlayerIds.UnionWith(inRangeThisTick);

        int departedCount = 0;
        foreach (var (playerId, state) in _playerStates)
        {
            if (!inRangeThisTick.Contains(playerId) && state.WasPresentLastTick)
            {
                state.WasPresentLastTick = false;
                state.LeftAtUtc = now;
                departedCount++;
                Log.Debug($"[{playerId}] {"(Departed)".PadRight(32)} |   ---  | LEFT    | Left range or switched zone");
            }
        }

        if (newEncounters.Count > 0)
        {
            Database.InsertEncounters(newEncounters);
            HandleEncounterAlerts(newEncounters);
            if (PlayerHistoryWindow.IsOpen)
                PlayerHistoryWindow.Reload();
        }

        Log.Information($"=== TICK [Zone {territoryId}] Visible: {visibleCount} | InRange: {inRangeThisTick.Count} | Left: {departedCount} | Logged: {newEncounters.Count} ===");
    }

    private void HandleEncounterAlerts(List<PlayerEncounter> logged)
    {
        if (!Configuration.NotifyOnFavoriteNearby && !Configuration.NotifyOnRepeatEncounter)
            return;

        foreach (var e in logged)
        {
            var (isFav, note, count) = Database.GetPlayerMetaAndCount(e.PlayerId, e.Name, e.HomeWorld);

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
            Position: pc.Position,
            Distance: Vector3.Distance(myPos, pc.Position),
            ClassJob: pc.ClassJob.ValueNullable?.Name.ExtractText() ?? "Unknown",
            TerritoryId: territoryId,
            TimestampUtc: DateTime.UtcNow
        );
    }

    private bool CheckValidity(PlayerEncounter encounter)
    {
        var now = encounter.TimestampUtc;
        var who = $"{encounter.Name}@{encounter.HomeWorld}".PadRight(32);
        var prefix = $"[{encounter.PlayerId}] {who} | {encounter.Distance,5:F1}m";

        var zoneCooldown = TimeSpan.FromMinutes(Configuration.ZoneSwitchCooldownMinutes);
        var sameZoneCooldown = TimeSpan.FromMinutes(Configuration.SameZoneCooldownMinutes);

        if (!_playerStates.TryGetValue(encounter.PlayerId, out var state))
        {
            var lastTs = Database.LastEncounterTimestamp(encounter.PlayerId);
            if (lastTs == null)
            {
                _playerStates[encounter.PlayerId] = new PlayerTrackState
                {
                    LastLoggedUtc = now,
                    WasPresentLastTick = true
                };
                Log.Information($"{prefix} | VALID   | New encounter ({encounter.ClassJob})");
                return true;
            }

            state = new PlayerTrackState
            {
                LastLoggedUtc = lastTs.Value,
                LeftAtUtc = lastTs.Value
            };
            _playerStates[encounter.PlayerId] = state;
        }

        var sinceLastLog = now - state.LastLoggedUtc;
        var awayDuration = state.LeftAtUtc.HasValue ? now - state.LeftAtUtc.Value : TimeSpan.Zero;
        bool wasGone = !state.WasPresentLastTick;

        bool separated10Min = wasGone
                              && state.LeftAtUtc.HasValue
                              && awayDuration >= zoneCooldown
                              && sinceLastLog >= zoneCooldown;

        bool passedSameZone = sinceLastLog >= sameZoneCooldown;

        state.WasPresentLastTick = true;
        state.LeftAtUtc = null;

        if (separated10Min || passedSameZone)
        {
            state.LastLoggedUtc = now;
            string reason = separated10Min
                ? $"Returned after {awayDuration.TotalMinutes:F0}m"
                : $"{Configuration.SameZoneCooldownMinutes}m cooldown passed";
            Log.Information($"{prefix} | VALID   | {reason} ({encounter.ClassJob})");
            return true;
        }

        var remaining = (sameZoneCooldown - sinceLastLog).TotalMinutes;
        string skipReason = wasGone
            ? $"Short return ({awayDuration.TotalMinutes:F1}m < {Configuration.ZoneSwitchCooldownMinutes}m), {remaining:F0}m left"
            : $"On cooldown ({remaining:F0}m left)";

        Log.Debug($"{prefix} | INVALID | {skipReason}");
        return false;
    }

    public void Dispose()
    {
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
    {
        MainWindow.Toggle();
    }

    public void ToggleConfigUi() => ConfigWindow.Toggle();
    public void ToggleMainUi() => MainWindow.Toggle();
}
