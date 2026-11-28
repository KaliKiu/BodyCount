using System;
using System.Numerics;

namespace BodyCount;

public readonly record struct PlayerEncounter(
    ulong PlayerId,
    string Name,
    string HomeWorld,
    string CurrentWorld,
    string FcTag,
    Vector3 Position,
    float Distance,
    string ClassJob,
    string OnlineStatus,
    bool IsPartyMember,
    bool IsInCombat,
    uint TerritoryId,
    DateTime TimestampUtc
);

public sealed class PlayerTrackState
{
    public DateTime LastLoggedUtc { get; set; }
    public DateTime SegmentStartedUtc { get; set; }
    public int BaseDurationSec { get; set; }
    public long ActiveDbRowId { get; set; }
    public uint LastTerritoryId { get; set; }
    public bool WasPresentLastTick { get; set; }
    public DateTime? LeftAtUtc { get; set; }
}
