using System;
using ExitGames.Client.Photon;

internal static class LanRoomStateTests
{
    private static void Main()
    {
        Hashtable before = new Hashtable
        {
            { "Gamers", "same" }, { "LoadStates", "loading" }, { "Removed", 1 },
            { "Array", new int[] { 1, 2 } }, { GamePropertyKey.CleanupCacheOnLeave, true }
        };
        Hashtable after = (Hashtable)Protocol.Deserialize(Protocol.Serialize(new Hashtable
        {
            { "Gamers", "same" }, { "LoadStates", "ready" }, { "Added", 2 },
            { "Array", new int[] { 1, 2 } }, { GamePropertyKey.CleanupCacheOnLeave, true }
        }));
        Hashtable changes = LanRoomState.GetPropertyChanges(before, after);
        if (changes.Count != 3 || !Equals(changes["LoadStates"], "ready") || !Equals(changes["Added"], 2) ||
            !changes.ContainsKey("Removed") || changes["Removed"] != null || LanRoomState.GetPropertyChanges(after, after).Count != 0)
            throw new InvalidOperationException("Room updates must contain only changed keys and deletion markers.");
        Console.WriteLine("PASS: room state delta, unchanged Gamers and arrays, additions and deletions.");

        LanRoomState sent = new LanRoomState { Name = "Cooperative", MaxPlayers = 4, Serial = 7 };
        LanRoomState received = LanRoomState.ParseDelta(LanRoomState.SerializeDelta(sent, new Hashtable { { "LoadStates", "ready" } }));
        if (received.Serial != 7 || received.Name != "Cooperative" || !Equals(received.PropertyTable["LoadStates"], "ready"))
            throw new InvalidOperationException("A room delta must carry the room serial so the guest can ignore stale levels.");
        Console.WriteLine("PASS: room delta carries the room serial.");
    }
}
