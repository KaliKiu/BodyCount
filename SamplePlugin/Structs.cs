
using System;

namespace BodyCount;


struct PlayerEncounter
{
    public string Name;
    public float Distance;
    public uint TerritoryId;
    public DateTime TimestampUtc;
    public PlayerEncounter(string name, float distance, uint territoryId)
    {
        Name = name;    
        Distance = distance;
        TerritoryId = territoryId;
        TimestampUtc = DateTime.UtcNow;
    }
}
