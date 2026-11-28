
using Lumina.Excel.Sheets;
using System;
using System.Numerics;

namespace BodyCount;


public readonly record struct PlayerEncounter(
    ulong PlayerId,
    string Name,
    string HomeWorld,
    Vector3 Position,
    float Distance,
    string ClassJob,
    uint TerritoryId,
    DateTime TimestampUtc
);

public sealed class PlayerTrackState
{
    public DateTime LastLoggedUtc { get; set; }
    public bool WasPresentLastTick { get; set; }
    public DateTime? LeftAtUtc { get; set; }
}

public sealed record PlayerLeaderboardRow(
    ulong PlayerId,
    string Name,
    string HomeWorld,
    int EncounterCount,
    DateTime FirstSeenUtc,
    DateTime LastSeenUtc,
    string LastJob,
    uint LastTerritoryId,
    float AvgDistance
);

public sealed record EncounterFeedRow(
    long Id,
    ulong PlayerId,
    string Name,
    string HomeWorld,
    string ClassJob,
    float Distance,
    uint TerritoryId,
    DateTime TimestampUtc
);
