using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using ExitGames.Client.Photon;

internal static class LanSessionGameProbe
{
    private static int Main(string[] args)
    {
        string address = args.Length > 0 ? args[0] : "127.0.0.1";
        Console.WriteLine("Connecting to " + address + ":25711");
        LanSession client = new LanSession();
        client.StatusChanged += delegate(string status) { Console.WriteLine("STATUS " + status); };
        client.PeerJoined += delegate(LanPeerInfo peer) { Console.WriteLine("PEER " + peer.ActorId + " " + peer.Name); };
        List<LanGameEvent> received = new List<LanGameEvent>();
        client.EventReceived += delegate(LanGameEvent value)
        {
            received.Add(value);
            Console.WriteLine("EVENT code=" + value.EventCode + " sender=" + value.SenderActorId + " bytes=" + (value.Payload == null ? 0 : value.Payload.Length));
        };
        try
        {
            client.Join(address, 25711, "probe-user", "Probe Client");
        }
        catch (Exception ex)
        {
            Console.WriteLine("JOIN FAILED: " + ex.GetType().Name + ": " + ex.Message);
            return 2;
        }
        Console.WriteLine("ACTOR " + client.LocalActorId);
        Console.WriteLine("PEERS " + client.Peers.Count);
        byte[] snapshot = client.RoomSnapshot;
        if (snapshot == null || snapshot.Length == 0)
        {
            Console.WriteLine("ROOM snapshot: none (host has no LAN room)");
            client.Stop();
            return 3;
        }
        using (BinaryReader reader = new BinaryReader(new MemoryStream(snapshot), Encoding.UTF8))
        {
            string name = reader.ReadString();
            bool visible = reader.ReadBoolean();
            bool open = reader.ReadBoolean();
            int max = reader.ReadInt32();
            int length = reader.ReadInt32();
            byte[] props = reader.ReadBytes(length);
            length = reader.ReadInt32();
            reader.ReadBytes(length);
            ExitGames.Client.Photon.Hashtable table = (ExitGames.Client.Photon.Hashtable)Protocol.Deserialize(props);
            Console.WriteLine("ROOM '" + name + "' visible=" + visible + " open=" + open + " max=" + max + " props=" + table.Count);
            List<string> keys = new List<string>();
            foreach (object key in table.Keys)
                keys.Add(key.ToString());
            keys.Sort();
            Console.WriteLine("PROPKEYS " + String.Join(",", keys.ToArray()));
            Console.WriteLine("HAS_BLUEPRINT " + table.ContainsKey("9") + " HAS_STATE " + table.ContainsKey("C2"));
        }

        client.SendGameEvent(new LanGameEvent
        {
            EventCode = 199,
            Payload = Protocol.Serialize("LAN-PROBE"),
            Reliable = true,
            Receivers = 0,
            Channel = 0,
            CachingOption = 0,
            TargetActors = new int[0]
        });
        DateTime deadline = DateTime.UtcNow.AddSeconds(4);
        while (DateTime.UtcNow < deadline)
        {
            client.DrainMainThreadQueue();
            Thread.Sleep(20);
        }
        Console.WriteLine("RECEIVED " + received.Count + " event(s)");
        client.Stop();
        Console.WriteLine("PASS: connected to the in-game LAN host, read room snapshot, sent a Photon-serialized event.");
        return 0;
    }
}