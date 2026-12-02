using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

internal static class LanSessionTests
{
    private static int Main()
    {
        try
        {
            return Run();
        }
        catch (Exception ex)
        {
            Console.WriteLine("FAIL " + ex.GetType().FullName + ": " + ex.Message);
            return 1;
        }
    }

    private static int Run()
    {
        TcpListener probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        LanSession host = new LanSession();
        LanGameEvent fromClient = null;
        LanGameEvent fromHost = null;
        LanGameEvent cachedEvent = null;
        LanGameEvent afterReconnect = null;
        List<byte> atHost = new List<byte>();
        List<byte> atClient = new List<byte>();
        int peerLeftCount = 0;
        byte[] roomUpdate = null;
        bool joinedInCallback = false;
        host.EventReceived += delegate(LanGameEvent value)
        {
            atHost.Add(value.EventCode);
            if (value.EventCode == 201)
                fromClient = value;
        };
        host.PeerLeft += delegate(int actorId) { peerLeftCount++; Console.WriteLine("HOST peer left " + actorId); };
        host.StatusChanged += delegate(string value) { Console.WriteLine("HOST " + value); };
        host.Host(port, "host-user", "Host");
        host.PublishRoomState(Encoding.UTF8.GetBytes("room-one"));
        host.SendGameEvent(new LanGameEvent
        {
            EventCode = 211,
            Payload = new byte[] { 7, 7 },
            Reliable = true,
            Receivers = 1,
            Channel = 0,
            InterestGroup = 5,
            CachingOption = 5,
            TargetActors = new int[0]
        });

        LanSession client = new LanSession();
        client.EventReceived += delegate(LanGameEvent value)
        {
            atClient.Add(value.EventCode);
            if (value.EventCode == 211)
            {
                Assert(roomUpdate != null && Encoding.UTF8.GetString(roomUpdate) == "room-one", "cache delivered after the initial snapshot");
                cachedEvent = value;
            }
            else if (value.EventCode == 212)
                afterReconnect = value;
            else
                fromHost = value;
        };
        client.StatusChanged += delegate(string value) { Console.WriteLine("CLIENT " + value); };
        client.RoomStateReceived += delegate(byte[] value)
        {
            Assert(joinedInCallback, "initial snapshot after join completion");
            roomUpdate = value;
        };
        client.BeginJoin("127.0.0.1", port, "client-user", "Client", delegate(Exception error)
        {
            if (error != null)
                throw error;
            Assert(client.HasJoined, "join state committed before callback");
            Assert(roomUpdate == null && cachedEvent == null, "snapshot and cache not dispatched before join callback");
            joinedInCallback = true;
        });
        WaitUntil(delegate
        {
            host.DrainMainThreadQueue();
            client.DrainMainThreadQueue();
            return joinedInCallback;
        }, "async join while pumping host admission");

        Assert(client.LocalActorId == 2, "guest actor assignment");
        Assert(Math.Abs((long)unchecked(client.ServerTimestamp - host.ServerTimestamp)) < 500, "host clock on join");
        Assert(client.Peers.Count == 1 && client.Peers[0].ActorId == 1, "host listed as peer");
        Assert(client.RoomSnapshot != null && Encoding.UTF8.GetString(client.RoomSnapshot) == "room-one", "room snapshot on join");

        host.DrainMainThreadQueue();
        client.DrainMainThreadQueue();

        host.SendGameEvent(new LanGameEvent
        {
            EventCode = 200,
            Payload = new byte[] { 9, 8, 7 },
            Reliable = false,
            Receivers = 0,
            Channel = 1,
            TargetActors = new int[] { 2 }
        });
        WaitUntil(delegate { client.DrainMainThreadQueue(); return fromHost != null; }, "host-to-client event");
        Assert(atClient.Count == 2 && atClient[0] == 211 && atClient[1] == 200, "admission cache once before live event");
        Assert(cachedEvent.SenderActorId == 1 && cachedEvent.Payload[1] == 7 && cachedEvent.InterestGroup == 5, "admission cache payload and interest group preserved");
        Assert(fromHost.SenderActorId == 1, "host actor preserved");
        Assert(fromHost.EventCode == 200, "host event code preserved");
        Assert(fromHost.Payload.Length == 3 && fromHost.Payload[0] == 9, "host payload preserved");

        client.SendGameEvent(new LanGameEvent
        {
            EventCode = 201,
            Payload = new byte[] { 1, 2, 3, 0, 255 },
            Reliable = true,
            Receivers = 0,
            Channel = 0,
            InterestGroup = 5,
            TargetActors = new int[0]
        });
        WaitUntil(delegate { host.DrainMainThreadQueue(); return fromClient != null; }, "client-to-host event");
        Assert(fromClient.SenderActorId == 2 && fromClient.InterestGroup == 5, "guest actor and interest group preserved");
        Assert(fromClient.Payload.Length == 5 && fromClient.Payload[4] == 255, "payload preserved");

        host.SendGameEvent(new LanGameEvent { EventCode = 20, Receivers = 1 });
        client.SendGameEvent(new LanGameEvent { EventCode = 19, Receivers = 1 });
        client.SendGameEvent(new LanGameEvent { EventCode = 21, TargetActors = new int[] { 2 } });
        client.SendGameEvent(new LanGameEvent { EventCode = 22, Receivers = 2 });
        client.SendGameEvent(new LanGameEvent { EventCode = 23, Receivers = 1 });
        WaitUntil(delegate
        {
            host.DrainMainThreadQueue();
            client.DrainMainThreadQueue();
            return atHost.Contains(23) && atClient.Contains(23);
        }, "host and client receive synchronized events");
        Assert(!atHost.Contains(200) && !atClient.Contains(201), "targeted event and Others do not echo to sender");
        Assert(atHost.Contains(20) && atClient.Contains(20) && atHost.Contains(19) && atClient.Contains(19), "All includes sender on either side");
        Assert(!atHost.Contains(21) && atClient.Contains(21), "explicit self target only");
        Assert(atHost.Contains(22) && !atClient.Contains(22), "MasterClient is host only");

        host.PublishRoomState(Encoding.UTF8.GetBytes("room-two"));
        WaitUntil(delegate { client.DrainMainThreadQueue(); return Encoding.UTF8.GetString(roomUpdate) == "room-two"; }, "room state update");
        Assert(Encoding.UTF8.GetString(roomUpdate) == "room-two", "room state update payload");

        // Transport reconnect: the host keeps the actor slot, so the game never
        // sees a leave/join; queued events are flushed after reattach.
        client.DisconnectForTest();
        WaitUntil(delegate { return client.NeedsReconnect; }, "client notices dropped host");
        Thread.Sleep(300);
        host.DrainMainThreadQueue();
        Assert(peerLeftCount == 0, "no peer-left inside reconnect grace");
        client.SendGameEvent(new LanGameEvent { EventCode = 213, Receivers = 2 });
        PumpHostWhile(host, client.TryReconnect);
        client.SendGameEvent(new LanGameEvent { EventCode = 214, Receivers = 2 });
        WaitUntil(delegate { host.DrainMainThreadQueue(); return atHost.Contains(214); }, "reconnected guest sends");
        Assert(atHost.Contains(213) && atHost.IndexOf(213) < atHost.IndexOf(214), "queued guest event precedes live send on reconnect");
        WaitUntil(delegate { client.DrainMainThreadQueue(); return client.LocalActorId == 2 && !client.NeedsReconnect; }, "client reattach");
        Assert(Encoding.UTF8.GetString(client.RoomSnapshot) == "room-two", "room snapshot after reconnect");
        Assert(client.ReconnectCount == 1, "successful reconnect generation");
        Assert(Math.Abs((long)unchecked(client.ServerTimestamp - host.ServerTimestamp)) < 500, "host clock on reconnect");

        host.SendGameEvent(new LanGameEvent
        {
            EventCode = 212,
            Payload = new byte[] { 5, 5 },
            Reliable = true,
            Receivers = 0,
            Channel = 0,
            TargetActors = new int[0]
        });
        WaitUntil(delegate { client.DrainMainThreadQueue(); return afterReconnect != null; }, "event after reconnect");
        Assert(afterReconnect.SenderActorId == 1, "host actor after reconnect");

        // After the grace expires the host must report the peer as gone.
        LanSession lateClient = new LanSession();
        PumpHostWhile(host, delegate { lateClient.Join("127.0.0.1", port, "late-user", "Late"); });
        lateClient.DrainMainThreadQueue();
        host.DrainMainThreadQueue();
        host.ReconnectGraceSeconds = 0.2;
        lateClient.DisconnectForTest();
        WaitUntil(delegate { return lateClient.NeedsReconnect; }, "expiry client notices disconnect");
        Thread.Sleep(500);
        // A reconnect processed after the host's deadline cannot reclaim the slot.
        PumpHostWhile(host, lateClient.TryReconnect);
        Assert(!lateClient.IsRunning && !lateClient.NeedsReconnect && lateClient.ReconnectCount == 0, "expired token cannot allocate a replacement slot");
        host.DrainMainThreadQueue();
        Assert(peerLeftCount == 1, "peer-left after reconnect grace expires");

        int stalledActor = 0;
        host.PeerJoined += delegate(LanPeerInfo peer) { stalledActor = peer.ActorId; };
        using (TcpClient stalled = new TcpClient())
        {
            stalled.ReceiveBufferSize = 4096;
            stalled.Connect(IPAddress.Loopback, port);
            WriteJoin(stalled.GetStream(), "stalled-user", Guid.NewGuid(), 0);
            WaitUntil(delegate { host.DrainMainThreadQueue(); return stalledActor != 0; }, "non-reading peer joined");
            byte[] bulk = new byte[4 * 1024 * 1024];
            Stopwatch elapsed = Stopwatch.StartNew();
            for (int i = 0; i < 6; i++)
                host.SendGameEvent(new LanGameEvent { EventCode = 24, TargetActors = new int[] { stalledActor }, Payload = bulk });
            Assert(elapsed.ElapsedMilliseconds < 2000, "host does not block on a non-reading socket");
            host.SendGameEvent(new LanGameEvent { EventCode = 25, TargetActors = new int[] { 2 } });
            WaitUntil(delegate { client.DrainMainThreadQueue(); return atClient.Contains(25); }, "healthy peer still receives events");
            WaitUntil(delegate { host.DrainMainThreadQueue(); return peerLeftCount >= 2; }, "stalled peer removed without breaking host");
        }

        host.ReconnectGraceSeconds = 60;
        LanSession observer = new LanSession();
        PumpHostWhile(host, delegate { observer.Join("127.0.0.1", port, "observer", "Observer"); });
        List<string> hostChanges = new List<string>();
        List<string> observerChanges = new List<string>();
        host.DrainMainThreadQueue();
        host.PeerJoined += delegate(LanPeerInfo peer) { hostChanges.Add("join " + peer.ActorId); };
        host.PeerLeft += delegate(int actor)
        {
            hostChanges.Add("left " + actor);
            host.PublishRoomState(Encoding.UTF8.GetBytes("after-left-" + actor));
        };
        observer.PeerJoined += delegate(LanPeerInfo peer) { observerChanges.Add("join " + peer.ActorId); };
        observer.PeerLeft += delegate(int actor) { observerChanges.Add("left " + actor); };

        // A new game process uses the same user ID but a different connection token.
        LanSession restarted = new LanSession();
        PumpHostWhile(host, delegate { restarted.Join("127.0.0.1", port, "client-user", "Restarted"); });
        int restartedActor = restarted.LocalActorId;
        Assert(Encoding.UTF8.GetString(restarted.RoomSnapshot) == "after-left-2", "replacement receives snapshot published by native leave callback");
        Assert(restartedActor != 2, "new token gets a new actor even while the old socket is active");
        WaitUntil(delegate { return client.NeedsReconnect; }, "old socket evicted");
        PumpHostWhile(host, client.TryReconnect);
        Assert(!client.IsRunning && client.ReconnectCount == 1, "old reconnect cannot evict the replacement");
        WaitUntil(delegate { host.DrainMainThreadQueue(); observer.DrainMainThreadQueue(); return observerChanges.Count == 2; }, "observer receives replacement");
        Assert(hostChanges.Count == 2 && hostChanges[0] == "left 2" && hostChanges[1] == "join " + restartedActor, "host leaves old actor before joining replacement");
        Assert(observerChanges[0] == "left 2" && observerChanges[1] == "join " + restartedActor, "observers receive ordered replacement notifications");
        restarted.SendGameEvent(new LanGameEvent { EventCode = 26, Receivers = 2 });
        WaitUntil(delegate { host.DrainMainThreadQueue(); return atHost.Contains(26); }, "replacement keeps routing after old reader exits");

        restarted.DisconnectForTest();
        WaitUntil(delegate { return restarted.NeedsReconnect; }, "replacement disconnect");
        Thread.Sleep(150);
        LanSession fresh = new LanSession();
        PumpHostWhile(host, delegate { fresh.Join("127.0.0.1", port, "client-user", "Fresh"); });
        Assert(fresh.LocalActorId > restartedActor, "fresh process does not reuse reserved prior slot");
        Assert(Encoding.UTF8.GetString(fresh.RoomSnapshot) == "after-left-" + restartedActor, "reserved slot cleanup is in initial snapshot");
        PumpHostWhile(host, restarted.TryReconnect);
        Assert(!restarted.IsRunning, "replaced reserved token rejected");
        WaitUntil(delegate { host.DrainMainThreadQueue(); observer.DrainMainThreadQueue(); return observerChanges.Count == 4; }, "observer receives reserved replacement");
        Assert(hostChanges.Count == 4 && hostChanges[2] == "left " + restartedActor && hostChanges[3] == "join " + fresh.LocalActorId, "reserved slot retired before fresh join");

        // Reconnecting before the old reader sees EOF must preserve the same slot.
        Guid token = Guid.NewGuid();
        using (TcpClient oldSocket = new TcpClient("127.0.0.1", port))
        using (TcpClient newSocket = new TcpClient("127.0.0.1", port))
        {
            oldSocket.ReceiveTimeout = newSocket.ReceiveTimeout = 2000;
            WriteJoin(oldSocket.GetStream(), "fast-user", token, 0);
            int actor = 0;
            PumpHostWhile(host, delegate { actor = ReadJoinActor(oldSocket.GetStream()); });
            WriteJoin(newSocket.GetStream(), "fast-user", token, actor);
            int rejoined = 0;
            PumpHostWhile(host, delegate { rejoined = ReadJoinActor(newSocket.GetStream()); });
            Assert(rejoined == actor, "overlapping same-token sockets preserve actor");
            BinaryReader oldIncoming = new BinaryReader(oldSocket.GetStream());
            byte[] initialCache = oldIncoming.ReadBytes(oldIncoming.ReadInt32());
            Assert(initialCache.Length > 5 && initialCache[0] == 3 && initialCache[5] == 211, "initial socket receives cache before close");
            Assert(oldSocket.GetStream().ReadByte() == -1, "old host-side socket closed on same-token reconnect");
            Assert(host.GetPeersSnapshot().Exists(delegate(LanPeerInfo peer) { return peer.ActorId == actor; }), "old reader cannot remove replacement");
            host.SendGameEvent(new LanGameEvent { EventCode = 27, TargetActors = new int[] { actor } });
            using (BinaryReader incoming = new BinaryReader(newSocket.GetStream()))
            {
                byte[] body = incoming.ReadBytes(incoming.ReadInt32());
                Assert(body.Length > 5 && body[0] == 3 && body[5] == 27, "targeted event reaches same-actor replacement");
            }
        }

        client.Stop();
        lateClient.Stop();
        restarted.Stop();
        fresh.Stop();
        observer.ReconnectGraceSeconds = 0.1;
        host.Stop();
        WaitUntil(delegate { return observer.NeedsReconnect; }, "guest notices host shutdown");
        Thread.Sleep(150);
        observer.TryReconnect();
        Assert(!observer.IsRunning && !observer.NeedsReconnect, "unreachable host expires guest's local reconnect window");
        observer.Stop();
        TestClockOffset();
        TestNoReconnect();
        TestGuestBackpressure();
        TestAdmissionAndKick();
        TestRoomDeltaAndCapacity();
        Console.WriteLine("PASS: asynchronous admission, clean snapshot, ordered initial cache, routing, clock offset, reconnect policy, expiry, and non-reading peer isolation in both directions.");
        return 0;
    }

    private static void TestRoomDeltaAndCapacity()
    {
        TcpListener probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        LanSession host = new LanSession { AllowReconnect = false };
        LanSession guest = new LanSession { AllowReconnect = false };
        LanSession overflow = new LanSession { AllowReconnect = false };
        try
        {
            byte[] full = Encoding.UTF8.GetBytes("full-room");
            byte[] delta = Encoding.UTF8.GetBytes("just-changed-keys");
            byte[] received = null;
            List<int> left = new List<int>();
            host.PeerLeft += delegate(int actor) { left.Add(actor); };
            host.Host(port, "host", "Host");
            host.PublishRoomState(full);
            PumpHostWhile(host, delegate { guest.Join("127.0.0.1", port, "guest", "Guest"); });
            guest.RoomDeltaReceived += delegate(byte[] value) { received = value; };
            host.PublishRoomDelta(delta);
            WaitUntil(delegate
            {
                guest.DrainMainThreadQueue();
                return received != null;
            }, "room delta reaches the guest");
            Assert(Encoding.UTF8.GetString(received) == "just-changed-keys", "room delta payload preserved");
            Assert(Encoding.UTF8.GetString(host.RoomSnapshot) == "full-room", "delta does not replace the join snapshot");
            host.UpdateRoomSnapshot(full);
            Assert(Encoding.UTF8.GetString(guest.RoomSnapshot) == "full-room", "guest keeps its own snapshot");

            PumpHostWhile(host, delegate { overflow.Join("127.0.0.1", port, "overflow", "Overflow"); });
            Assert(overflow.LocalActorId == 3, "second guest gets actor 3");
            host.TrimToCapacity(1);
            WaitUntil(delegate
            {
                host.DrainMainThreadQueue();
                return overflow.NeedsReconnect;
            }, "capacity trim disconnects the newest guest");
            Assert(guest.NeedsReconnect == false, "capacity trim keeps the first guest");
            Console.WriteLine("PASS: room delta is delivered separately; capacity trim drops the newest guest only.");
        }
        finally
        {
            guest.Stop();
            overflow.Stop();
            host.Stop();
        }
    }

    private static void TestAdmissionAndKick()
    {
        TcpListener probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        LanSession host = new LanSession { AllowReconnect = false };
        LanSession rejected = new LanSession { AllowReconnect = false };
        LanSession guest = new LanSession { AllowReconnect = false };
        try
        {
            List<int> left = new List<int>();
            host.PeerLeft += delegate(int actor) { left.Add(actor); };
            host.AdmissionCheck = delegate { return "Host LAN room is full."; };
            host.Host(port, "host", "Host");

            Exception joinError = null;
            rejected.BeginJoin("127.0.0.1", port, "rejected", "Rejected", delegate(Exception error) { joinError = error; });
            WaitUntil(delegate
            {
                host.DrainMainThreadQueue();
                rejected.DrainMainThreadQueue();
                return joinError != null;
            }, "refused join surfaces as a join failure");
            Assert(joinError.Message == "Host LAN room is full.", "rejection reason reaches the guest");
            Assert(rejected.LocalActorId == 0 && !rejected.HasJoined, "refused join assigns no actor");
            Assert(host.GetPeersSnapshot().Count == 0, "refused join reserves no peer");

            host.AdmissionCheck = null;
            PumpHostWhile(host, delegate { guest.Join("127.0.0.1", port, "guest", "Guest"); });
            Assert(guest.LocalActorId == 2, "accepted join keeps actor 2");
            host.SendGameEvent(new LanGameEvent { EventCode = 203, Reliable = true, TargetActors = new int[] { 2 } });
            WaitUntil(delegate
            {
                host.DrainMainThreadQueue();
                return guest.NeedsReconnect && left.Count == 1;
            }, "kick closes the target socket");
            Assert(left[0] == 2, "kick retires the target actor");
            Console.WriteLine("PASS: refused join reports the host reason; 203 kick closes the target actor.");
        }
        finally
        {
            rejected.Stop();
            guest.Stop();
            host.Stop();
        }
    }

    private static void TestNoReconnect()
    {
        TcpListener probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        LanSession host = new LanSession { AllowReconnect = false };
        LanSession before = new LanSession { AllowReconnect = false };
        LanSession after = new LanSession { AllowReconnect = false };
        try
        {
            List<int> left = new List<int>();
            host.PeerLeft += delegate(int actor) { left.Add(actor); };
            host.Host(port, "host", "Host");
            PumpHostWhile(host, delegate { before.Join("127.0.0.1", port, "same", "Before"); });
            before.DisconnectForTest();
            WaitUntil(delegate
            {
                host.DrainMainThreadQueue();
                return before.NeedsReconnect && left.Count == 1;
            }, "non-resumable disconnect retires actor immediately");
            before.TryReconnect();
            Assert(before.NeedsReconnect && before.ReconnectCount == 0, "disabled resume leaves disconnect for the plugin to consume");
            Assert(host.GetPeersSnapshot().Count == 0, "disconnect reserves no actor in game mode");
            PumpHostWhile(host, delegate { after.Join("127.0.0.1", port, "same", "After"); });
            Assert(after.LocalActorId > before.LocalActorId, "fresh join gets a new actor");
            after.Stop();
            WaitUntil(delegate { host.DrainMainThreadQueue(); return left.Count == 2; }, "explicit guest stop immediately retires actor");
            Assert(left[0] == before.LocalActorId && left[1] == after.LocalActorId, "exactly one leave for each stopped actor");
        }
        finally
        {
            before.Stop();
            after.Stop();
            host.Stop();
        }
    }

    private static void TestGuestBackpressure()
    {
        TcpListener server = new TcpListener(IPAddress.Loopback, 0);
        server.Server.ReceiveBufferSize = 4096;
        server.Start();
        LanSession guest = new LanSession { AllowReconnect = false };
        try
        {
            bool joined = false;
            guest.BeginJoin("127.0.0.1", ((IPEndPoint)server.LocalEndpoint).Port, "guest", "Guest",
                delegate(Exception error) { if (error != null) throw error; joined = true; });
            using (TcpClient nonReadingHost = server.AcceptTcpClient())
            {
                nonReadingHost.ReceiveTimeout = 5000;
                NetworkStream stream = nonReadingHost.GetStream();
                BinaryReader reader = new BinaryReader(stream);
                reader.ReadBytes(reader.ReadInt32());
                WriteFrame(stream, delegate(BinaryWriter w)
                {
                    w.Write((byte)2);
                    w.Write(2);
                    w.Write(Environment.TickCount);
                    w.Write(0);
                    w.Write(0);
                });
                WaitUntil(delegate { guest.DrainMainThreadQueue(); return joined; }, "guest joins non-reading host");
                LanGameEvent evt = new LanGameEvent { EventCode = 18, Payload = new byte[4 * 1024 * 1024] };
                Stopwatch elapsed = Stopwatch.StartNew();
                for (int i = 0; i < 6; i++)
                    guest.SendGameEvent(evt);
                long sendTime = elapsed.ElapsedMilliseconds;
                Assert(sendTime < 2000, "guest does not block on a non-reading host");
                WaitUntil(delegate { return guest.NeedsReconnect; }, "guest disconnects under sustained write backpressure");
                Console.WriteLine("PASS: guest submitted six sends in " + sendTime + " ms; stalled uplink disconnected.");
            }
        }
        finally
        {
            guest.Stop();
            server.Stop();
        }
    }

    private static void TestClockOffset()
    {
        const int skew = 19 * 60 * 1000;
        TcpListener server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        int port = ((IPEndPoint)server.LocalEndpoint).Port;
        Thread responder = new Thread(delegate()
        {
            using (TcpClient socket = server.AcceptTcpClient())
            {
                NetworkStream stream = socket.GetStream();
                BinaryReader reader = new BinaryReader(stream);
                reader.ReadBytes(reader.ReadInt32());
                WriteFrame(stream, delegate(BinaryWriter w)
                {
                    w.Write((byte)2);
                    w.Write(2);
                    w.Write(unchecked(Environment.TickCount + skew));
                    w.Write(0);
                    w.Write(0);
                });
            }
        });
        responder.IsBackground = true;
        responder.Start();
        LanSession guest = new LanSession();
        try
        {
            guest.Join("127.0.0.1", port, "test", "test");
            Assert(Math.Abs((long)unchecked(guest.ServerTimestamp - Environment.TickCount - skew)) < 500, "clock follows remote host even with different tick origin");
        }
        finally
        {
            guest.Stop();
            responder.Join();
            server.Stop();
        }
    }

    private static void WriteJoin(NetworkStream stream, string userId, Guid token, int actor)
    {
        WriteFrame(stream, delegate(BinaryWriter w)
        {
            w.Write((byte)1);
            w.Write(LanSession.ProtocolVersion);
            w.Write(userId);
            w.Write(userId);
            w.Write(token.ToByteArray());
            w.Write(actor);
        });
    }

    private static int ReadJoinActor(NetworkStream stream)
    {
        BinaryReader reader = new BinaryReader(stream);
        using (BinaryReader body = new BinaryReader(new MemoryStream(reader.ReadBytes(reader.ReadInt32()))))
        {
            Assert(body.ReadByte() == 2, "expected accepted handshake");
            return body.ReadInt32();
        }
    }

    private static void WriteFrame(NetworkStream stream, Action<BinaryWriter> write)
    {
        using (MemoryStream body = new MemoryStream())
        {
            write(new BinaryWriter(body));
            byte[] length = BitConverter.GetBytes((int)body.Length);
            stream.Write(length, 0, length.Length);
            byte[] frame = body.ToArray();
            stream.Write(frame, 0, frame.Length);
        }
    }

    private static void PumpHostWhile(LanSession host, Action action)
    {
        Exception failure = null;
        Thread worker = new Thread(delegate()
        {
            try { action(); }
            catch (Exception ex) { failure = ex; }
        });
        worker.IsBackground = true;
        worker.Start();
        WaitUntil(delegate
        {
            host.DrainMainThreadQueue();
            return worker.Join(0);
        }, "host admission and client handshake");
        if (failure != null)
            throw failure;
    }

    private static void WaitUntil(Func<bool> condition, string name)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
                return;
            Thread.Sleep(10);
        }
        throw new Exception("Timed out waiting for " + name);
    }

    private static void Assert(bool condition, string name)
    {
        if (!condition)
            throw new Exception("Assertion failed: " + name);
    }
}