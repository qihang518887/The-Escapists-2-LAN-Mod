using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

internal sealed class LanPeerInfo
{
    internal int ActorId;
    internal string UserId;
    internal string Name;
}

internal sealed class LanGameEvent
{
    internal int SenderActorId;
    internal byte EventCode;
    internal byte[] Payload;
    internal bool Reliable;
    internal byte Receivers;
    internal byte Channel;
    internal byte InterestGroup;
    internal byte CachingOption;
    internal int[] TargetActors;

    internal bool IsFor(int actorId)
    {
        if (TargetActors != null && TargetActors.Length > 0)
            return Array.IndexOf(TargetActors, actorId) >= 0;
        if (Receivers == 2) // MasterClient
            return actorId == 1;
        return Receivers == 1 || actorId != SenderActorId; // All or Others
    }
}

// Host-authoritative TCP relay for PUN business events. The protocol is tiny on purpose:
// every frame is an int length followed by a body whose first byte is the frame kind.
internal sealed class LanSession
{
    private const byte JoinRequest = 1;
    private const byte JoinAccepted = 2;
    private const byte GameEvent = 3;
    private const byte PeerJoinedMessage = 4;
    private const byte RoomStateMessage = 5;
    private const byte PeerLeftMessage = 7;
    private const byte ReconnectExpired = 8;
    private const byte JoinRejected = 9;
    private const byte RoomDeltaMessage = 10;
    internal const int ProtocolVersion = 6;
    // Photon's DisconnectTimeout is 60s; the keepalive probes below expire an
    // unresponsive link in 20s + 10 probes x 4s, so a short stall stays alive.
    private const int SendTimeoutMs = 30000;
    private const int MaxFrameBytes = 8 * 1024 * 1024;
    private const int MaxCachedEvents = 4096;
    // Mirrors ExitGames.Client.Photon.EventCaching; kept numeric so LanSession
    // still compiles in the standalone transport test without Photon.
    private const byte AddToRoomCache = 4;
    private const byte AddToRoomCacheGlobal = 5;
    private const byte RemoveFromRoomCache = 6;
    private const byte RemoveFromRoomCacheForActorsLeft = 7;

    private sealed class Client
    {
        internal int ActorId;
        internal string UserId;
        internal string Name;
        internal Guid Token;
        internal TcpClient Tcp;
        internal NetworkStream Stream;
        internal readonly Queue<byte[]> Outgoing = new Queue<byte[]>();
        internal int QueuedBytes;
        internal bool Writing;
        internal bool Closed;
        internal bool AdmissionComplete;
    }

    private sealed class CachedEvent
    {
        internal int Sender;
        internal byte Code;
        internal byte[] Payload;
        internal byte Receivers;
        internal byte Channel;
        internal byte InterestGroup;
        internal int[] Targets;
        internal bool Global;
    }

    private sealed class ReconnectInfo
    {
        internal string UserId;
        internal string Name;
        internal Guid Token;
        internal DateTime Deadline;
    }

    private readonly object _gate = new object();
    private readonly Dictionary<int, Client> _clients = new Dictionary<int, Client>();
    private readonly List<CachedEvent> _cache = new List<CachedEvent>();
    private readonly Dictionary<int, ReconnectInfo> _disconnected = new Dictionary<int, ReconnectInfo>();
    private readonly List<byte[]> _outbox = new List<byte[]>();
    private volatile bool _needsReconnect;
    private int _reconnectStarted;
    private readonly Guid _connectionToken = Guid.NewGuid();
    private int _serverTimeOffset;
    private int _reconnectCount;
    private string _joinAddress;
    private int _joinPort;
    private int _generation;
    internal bool AllowReconnect = true;
    internal double ReconnectGraceSeconds = 60;
    // Host only, main thread: returns a reason to refuse a new join, or null.
    internal Func<string> AdmissionCheck;
    private bool CanReconnect { get { return AllowReconnect && ReconnectGraceSeconds > 0; } }
    private static readonly bool LogCache = Environment.GetEnvironmentVariable("ESCAPISTS2_LAN_LOGCACHE") == "1";
    private readonly Queue<Action> _mainThread = new Queue<Action>();
    private TcpListener _listener;
    private TcpClient _upstream;
    private Client _upstreamWriter;
    private Thread _acceptThread;
    private Thread _readerThread;
    private bool _isHost;
    private volatile bool _running;
    private volatile bool _joined;
    private int _nextActorId = 2;
    private int _localActorId;
    private string _localUserId;
    private string _localName;
    private byte[] _roomSnapshot;

    internal readonly List<LanPeerInfo> Peers = new List<LanPeerInfo>();

    internal event Action<LanPeerInfo> PeerJoined;
    internal event Action<int> PeerLeft;
    internal event Action<LanGameEvent> EventReceived;
    internal event Action<string> StatusChanged;
    internal event Action<byte[]> RoomStateReceived;
    internal event Action<byte[]> RoomDeltaReceived;

    internal bool IsHost { get { return _isHost; } }
    internal bool IsRunning { get { return _running; } }
    internal bool HasJoined { get { return _joined; } }
    internal bool NeedsReconnect { get { return _needsReconnect; } }
    internal int LocalActorId { get { return _localActorId; } }
    internal int ReconnectCount { get { return _reconnectCount; } }
    internal int ServerTimestamp { get { return unchecked(Environment.TickCount + (_isHost ? 0 : _serverTimeOffset)); } }
    internal byte[] RoomSnapshot { get { lock (_gate) return _roomSnapshot; } }

    internal List<LanPeerInfo> GetPeersSnapshot()
    {
        lock (_gate)
            return _isHost ? GetHostPeers(1) : new List<LanPeerInfo>(Peers);
    }

    internal void Host(int port, string userId, string name)
    {
        _isHost = true;
        _running = true;
        _joined = true;
        _localActorId = 1;
        _localUserId = userId;
        _localName = name;
        _listener = new TcpListener(IPAddress.Any, port);
        _listener.Start();
        _acceptThread = new Thread(AcceptClients);
        _acceptThread.IsBackground = true;
        _acceptThread.Start();
        QueueMain(delegate { RaiseStatus("Hosting on port " + port); });
    }

    internal void Join(string address, int port, string userId, string name)
    {
        TcpClient tcp = PrepareJoin(address, port, userId, name);
        try
        {
            CompleteJoin(tcp, null);
        }
        catch
        {
            Stop();
            throw;
        }
    }

    internal void BeginJoin(string address, int port, string userId, string name, Action<Exception> completion)
    {
        TcpClient tcp = PrepareJoin(address, port, userId, name);
        Thread joinThread = new Thread(delegate()
        {
            try
            {
                CompleteJoin(tcp, completion);
            }
            catch (Exception ex)
            {
                tcp.Close();
                lock (_gate)
                {
                    if (_running && _upstream == tcp)
                        QueueMain(delegate { if (_running) completion(ex); });
                }
            }
        });
        joinThread.IsBackground = true;
        joinThread.Start();
    }

    private TcpClient PrepareJoin(string address, int port, string userId, string name)
    {
        lock (_gate)
        {
            _isHost = false;
            _joinAddress = address;
            _joinPort = port;
            _localUserId = userId;
            _localName = name;
            _upstream = new TcpClient();
            _running = true;
            return _upstream;
        }
    }

    private void CompleteJoin(TcpClient tcp, Action<Exception> completion)
    {
        IAsyncResult connect = tcp.BeginConnect(IPAddress.Parse(_joinAddress), _joinPort, null, null);
        using (WaitHandle ready = connect.AsyncWaitHandle)
        {
            if (!ready.WaitOne(5000, false))
                throw new TimeoutException("Connect to " + _joinAddress + ":" + _joinPort + " timed out");
            tcp.EndConnect(connect);
        }
        ConfigureKeepAlive(tcp);
        tcp.ReceiveTimeout = 5000;
        tcp.SendTimeout = 3000;
        NetworkStream stream = tcp.GetStream();
        List<LanPeerInfo> peers = new List<LanPeerInfo>();
        byte[] snapshot;
        int offset;
        int actor = Handshake(stream, 0, peers, out snapshot, out offset);
        lock (_gate)
        {
            if (!_running || _upstream != tcp)
                return;
            _localActorId = actor;
            Peers.AddRange(peers);
            _roomSnapshot = snapshot;
            _serverTimeOffset = offset;
            _joined = true;
            if (completion != null)
            {
                QueueMain(delegate { if (_running) completion(null); });
                if (snapshot != null)
                    QueueMain(delegate { if (_running) RaiseRoomState(snapshot); });
            }
            StartUpstreamReader(stream);
        }
    }

    // Same-process transport reconnect: the host keeps our actor slot for
    // ReconnectGraceSeconds, so the game never sees a player leave or join.
    internal void TryReconnect()
    {
        if (_isHost || !_running || !_needsReconnect || !CanReconnect)
            return;
        if (unchecked((uint)(Environment.TickCount - _reconnectStarted)) >= ReconnectGraceSeconds * 1000)
        {
            Stop();
            QueueMain(delegate { RaiseStatus("Reconnect timed out; stop LAN and join again."); });
            return;
        }
        TcpClient tcp = null;
        try
        {
            tcp = new TcpClient();
            IAsyncResult connect = tcp.BeginConnect(IPAddress.Parse(_joinAddress), _joinPort, null, null);
            if (!connect.AsyncWaitHandle.WaitOne(2000, false))
                throw new TimeoutException("Reconnect timed out");
            tcp.EndConnect(connect);
            ConfigureKeepAlive(tcp);
            tcp.ReceiveTimeout = 2000;
            NetworkStream stream = tcp.GetStream();
            tcp.SendTimeout = 2000;
            List<LanPeerInfo> peers = new List<LanPeerInfo>();
            byte[] snapshot;
            int offset;
            int actorId = Handshake(stream, _localActorId, peers, out snapshot, out offset);
            if (actorId != _localActorId)
            {
                tcp.Close();
                Stop();
                QueueMain(delegate { RaiseStatus("Reconnect slot expired; stop LAN and join again."); });
                return;
            }

            lock (_gate)
            {
                if (!_running)
                {
                    tcp.Close();
                    return;
                }
                _upstream = tcp;
                _serverTimeOffset = offset;
                _needsReconnect = false;
                // The old reader can't queue anything after this snapshot.
                QueueMain(delegate { ReconcilePeers(peers); });
                if (snapshot != null)
                {
                    _roomSnapshot = snapshot;
                    QueueMain(delegate { RaiseRoomState(snapshot); });
                }
                QueueMain(delegate { RaiseStatus("Reconnected to host as actor " + actorId + "."); });
                StartUpstreamReader(stream);
                foreach (byte[] frame in _outbox)
                    EnqueueFrame(_upstreamWriter, frame);
                _outbox.Clear();
                _reconnectCount++;
            }
        }
        catch (Exception ex)
        {
            if (tcp != null)
                tcp.Close();
            QueueMain(delegate { RaiseStatus("Reconnect failed: " + ex.Message); });
        }
    }

    private void MarkDisconnected()
    {
        lock (_gate)
        {
            if (!_running || _needsReconnect)
                return;
            _reconnectStarted = Environment.TickCount;
            _needsReconnect = true;
            CloseClient(_upstreamWriter);
            QueueMain(delegate { RaiseStatus(CanReconnect ? "Host connection lost; reconnecting..." : "Host connection lost; join again."); });
        }
    }

    private int Handshake(NetworkStream stream, int expectedActor, List<LanPeerInfo> peers, out byte[] snapshot, out int offset)
    {
        int started = Environment.TickCount;
        WriteFrame(stream, delegate(BinaryWriter w)
        {
            w.Write(JoinRequest);
            w.Write(ProtocolVersion);
            w.Write(_localUserId ?? String.Empty);
            w.Write(_localName ?? String.Empty);
            w.Write(_connectionToken.ToByteArray());
            w.Write(expectedActor);
        });

        byte[] body = ReadBody(stream, ReadFrameLength(stream));
        int finished = Environment.TickCount;
        using (BinaryReader reader = new BinaryReader(new MemoryStream(body), Encoding.UTF8))
        {
            byte kind = reader.ReadByte();
            snapshot = null;
            offset = 0;
            if (kind == ReconnectExpired && expectedActor != 0)
                return 0;
            if (kind == JoinRejected)
                throw new InvalidDataException(reader.ReadString());
            if (kind != JoinAccepted)
                throw new InvalidDataException("Host did not accept the LAN join");
            int actorId = reader.ReadInt32();
            int hostTick = reader.ReadInt32();
            // Approximate the time at the host's reply by the local RTT midpoint.
            offset = unchecked(hostTick - (started + (finished - started) / 2));
            int count = reader.ReadInt32();
            for (int i = 0; i < count; i++)
                peers.Add(new LanPeerInfo { ActorId = reader.ReadInt32(), UserId = reader.ReadString(), Name = reader.ReadString() });
            int snapshotLength = reader.ReadInt32();
            if (snapshotLength > 0)
                snapshot = ReadBody(reader, snapshotLength);
            return actorId;
        }
    }

    private static void ConfigureKeepAlive(TcpClient tcp)
    {
        // Small game events must not wait for Nagle plus the peer's delayed ACK.
        tcp.NoDelay = true;
        byte[] values = new byte[12];
        Buffer.BlockCopy(new uint[] { 1, 20000, 4000 }, 0, values, 0, values.Length); // enabled, idle ms, probe interval ms
        // The game's Mono only implements the integer IOControl overload.
        tcp.Client.IOControl(unchecked((int)IOControlCode.KeepAliveValues), values, null);
    }

    private void StartUpstreamReader(NetworkStream stream)
    {
        _upstream.ReceiveTimeout = 0;
        // A stalled write must outlast a GC pause or a Wi-Fi roam, like the
        // native 60s disconnect window; the keepalive probes still expire a dead peer.
        _upstream.SendTimeout = SendTimeoutMs;
        _upstreamWriter = new Client { Tcp = _upstream, Stream = stream };
        int generation = ++_generation;
        _readerThread = new Thread(delegate() { ReadUpstream(stream, generation); });
        _readerThread.IsBackground = true;
        _readerThread.Start();
    }

    internal void DisconnectForTest()
    {
        if (_upstream != null)
            _upstream.Close();
    }

    internal void SendGameEvent(LanGameEvent gameEvent)
    {
        if (!_running)
            return;
        gameEvent.SenderActorId = _localActorId;
        byte[] frame = MakeGameEventFrame(gameEvent);
        if (_isHost)
        {
            RelayGameEvent(gameEvent, frame);
        }
        else
        {
            lock (_gate)
            {
                if (!_running)
                    return;
                if (!_needsReconnect && _upstreamWriter != null)
                    EnqueueFrame(_upstreamWriter, frame);
                else if (CanReconnect)
                {
                    if (_outbox.Count >= 4096)
                        _outbox.RemoveAt(0);
                    _outbox.Add(frame);
                }
            }
        }
    }

    private void RelayGameEvent(LanGameEvent gameEvent, byte[] frame)
    {
        lock (_gate)
        {
            CacheGameEvent(gameEvent);
            if (gameEvent.CachingOption == RemoveFromRoomCache || gameEvent.CachingOption == RemoveFromRoomCacheForActorsLeft)
                return;
            if (gameEvent.IsFor(_localActorId))
                QueueMain(delegate { RaiseEvent(gameEvent); });
            Broadcast(frame, 0, gameEvent);
            // 203 is Photon's server-side kick; the LAN host is the server, so it
            // drops the target socket and lets the native leave path clean up.
            if (gameEvent.EventCode == 203 && gameEvent.TargetActors != null)
            {
                foreach (int actorId in gameEvent.TargetActors)
                {
                    Client kicked;
                    if (_clients.TryGetValue(actorId, out kicked))
                        CloseClient(kicked);
                }
            }
        }
    }

    // The host plays the room-cache role Photon Server normally provides. Caching is
    // driven entirely by PUN's own RaiseEventOptions.CachingOption flags.
    private void CacheGameEvent(LanGameEvent gameEvent)
    {
        string message = null;
        lock (_gate)
        {
            switch (gameEvent.CachingOption)
            {
            case AddToRoomCache:
                AddCachedEvent(gameEvent, false);
                message = "cache add code=" + gameEvent.EventCode + " count=" + _cache.Count;
                break;
            case AddToRoomCacheGlobal:
                AddCachedEvent(gameEvent, true);
                message = "cache add-global code=" + gameEvent.EventCode + " count=" + _cache.Count;
                break;
            case RemoveFromRoomCache:
                RemoveMatchingCache(gameEvent);
                message = "cache remove code=" + gameEvent.EventCode + " count=" + _cache.Count;
                break;
            case RemoveFromRoomCacheForActorsLeft:
                RemoveActorCache(gameEvent.SenderActorId);
                message = "cache remove-actor count=" + _cache.Count;
                break;
            }
        }
        if (LogCache && message != null)
        {
            string logged = message;
            QueueMain(delegate { RaiseStatus(logged); });
        }
    }

    private void AddCachedEvent(LanGameEvent gameEvent, bool global)
    {
        if (_cache.Count >= MaxCachedEvents)
            _cache.RemoveAt(0);
        CachedEvent cached = new CachedEvent();
        cached.Sender = gameEvent.SenderActorId;
        cached.Code = gameEvent.EventCode;
        cached.Payload = gameEvent.Payload;
        cached.Receivers = gameEvent.Receivers;
        cached.Channel = gameEvent.Channel;
        cached.InterestGroup = gameEvent.InterestGroup;
        cached.Targets = gameEvent.TargetActors;
        cached.Global = global;
        _cache.Add(cached);
    }

    private void RemoveMatchingCache(LanGameEvent gameEvent)
    {
        for (int i = _cache.Count - 1; i >= 0; i--)
        {
            CachedEvent cached = _cache[i];
            if (cached.Code != gameEvent.EventCode)
                continue;
            if (gameEvent.Payload != null && gameEvent.Payload.Length > 0 &&
                (cached.Payload == null || !BytesEqual(cached.Payload, gameEvent.Payload)))
                continue;
            _cache.RemoveAt(i);
        }
    }

    private void RemoveActorCache(int actorId)
    {
        for (int i = _cache.Count - 1; i >= 0; i--)
        {
            if (!_cache[i].Global && _cache[i].Sender == actorId)
                _cache.RemoveAt(i);
        }
    }

    // Called with _gate held, before the new client can receive live frames.
    private void SendCacheTo(Client client, int actorId)
    {
        int sent = 0;
        for (int i = 0; i < _cache.Count; i++)
        {
            CachedEvent cached = _cache[i];
            LanGameEvent gameEvent = new LanGameEvent();
            gameEvent.SenderActorId = cached.Sender;
            gameEvent.EventCode = cached.Code;
            gameEvent.Payload = cached.Payload;
            gameEvent.Reliable = true;
            gameEvent.Receivers = cached.Receivers;
            gameEvent.Channel = cached.Channel;
            gameEvent.InterestGroup = cached.InterestGroup;
            gameEvent.TargetActors = cached.Targets;
            if (gameEvent.IsFor(actorId))
            {
                EnqueueFrame(client, MakeGameEventFrame(gameEvent));
                sent++;
            }
        }
        if (LogCache)
            QueueMain(delegate { RaiseStatus("Queued " + sent + " admission cache event(s) to actor " + actorId + "."); });
    }

    private static bool BytesEqual(byte[] left, byte[] right)
    {
        if (left.Length != right.Length)
            return false;
        for (int i = 0; i < left.Length; i++)
        {
            if (left[i] != right[i])
                return false;
        }
        return true;
    }

    // Host only: remember and publish the room description used by joining clients.
    internal void PublishRoomState(byte[] snapshot)
    {
        if (!_running || !_isHost)
            return;
        lock (_gate)
        {
            _roomSnapshot = snapshot;
            Broadcast(MakeFrame(delegate(BinaryWriter w)
            {
                w.Write(RoomStateMessage);
                w.Write(snapshot.Length);
                w.Write(snapshot);
            }), 0);
        }
    }

    // Host only: refresh the snapshot new joiners receive without re-broadcasting it.
    internal void UpdateRoomSnapshot(byte[] snapshot)
    {
        if (!_running || !_isHost)
            return;
        lock (_gate)
            _roomSnapshot = snapshot;
    }

    // Host only: only the property keys that changed, so a Gamer or LoadStates
    // update does not resend the blueprint and prison JSON to every guest.
    internal void PublishRoomDelta(byte[] delta)
    {
        if (!_running || !_isHost)
            return;
        Broadcast(MakeFrame(delegate(BinaryWriter w)
        {
            w.Write(RoomDeltaMessage);
            w.Write(delta.Length);
            w.Write(delta);
        }), 0);
    }

    // The room cache belongs to the room: the next level must not replay this one.
    internal void ResetRoomCache()
    {
        lock (_gate)
            _cache.Clear();
    }

    // Photon refuses joins beyond MaxPlayers; connections made before the room
    // existed never passed that check.
    internal void TrimToCapacity(int maxGuests)
    {
        List<Client> extra = new List<Client>();
        lock (_gate)
        {
            List<Client> clients = new List<Client>(_clients.Values);
            clients.Sort(delegate(Client left, Client right) { return left.ActorId.CompareTo(right.ActorId); });
            for (int i = maxGuests; i < clients.Count; i++)
                extra.Add(clients[i]);
        }
        foreach (Client client in extra)
            CloseClient(client);
    }

    internal void Stop()
    {
        lock (_gate)
        {
            _running = false;
            _joined = false;
            _needsReconnect = false;
            if (_listener != null)
                _listener.Stop();
            if (_upstreamWriter != null)
                CloseClient(_upstreamWriter);
            else if (_upstream != null)
                _upstream.Close();
            _outbox.Clear();
            foreach (Client client in _clients.Values)
                CloseClient(client);
            _clients.Clear();
            Monitor.PulseAll(_gate);
        }
    }

    internal void DrainMainThreadQueue()
    {
        ExpireDisconnectedPeers();
        while (true)
        {
            Action action;
            lock (_gate)
            {
                if (_mainThread.Count == 0)
                    return;
                action = _mainThread.Dequeue();
            }
            action();
        }
    }

    private void AcceptClients()
    {
        while (_running)
        {
            TcpClient tcp;
            try
            {
                tcp = _listener.AcceptTcpClient();
            }
            catch
            {
                if (!_running)
                    return;
                throw;
            }
            Thread thread = new Thread(delegate() { ReadHostClient(tcp); });
            thread.IsBackground = true;
            thread.Start();
        }
    }

    private void ReadHostClient(TcpClient tcp)
    {
        Client client = null;
        int actorId = 0;
        try
        {
            ConfigureKeepAlive(tcp);
            NetworkStream stream = tcp.GetStream();
            using (BinaryReader reader = new BinaryReader(stream, Encoding.UTF8))
            {
                int length = ReadFrameLength(reader);
                client = new Client { Tcp = tcp, Stream = stream };
                int expectedActor = ParseJoin(ReadBody(reader, length), client);
                tcp.SendTimeout = SendTimeoutMs;

                lock (_gate)
                {
                    if (!_running)
                        return;
                    QueueMain(delegate { AdmitClient(client, expectedActor); });
                    while (_running && !client.AdmissionComplete)
                        Monitor.Wait(_gate);
                    if (!_running)
                        return;
                    actorId = client.ActorId;
                }
                if (actorId == 0)
                {
                    WriteFrame(stream, delegate(BinaryWriter w) { w.Write(ReconnectExpired); });
                    return;
                }

                while (_running && tcp.Connected)
                {
                    length = ReadFrameLength(reader);
                    byte[] body = ReadBody(reader, length);
                    lock (_gate)
                    {
                        if (!IsCurrentClient(client))
                            break;
                        if (body[0] == RoomStateMessage)
                            continue; // room state is host-authoritative; ignore client deltas
                        using (BinaryReader eventReader = new BinaryReader(new MemoryStream(body), Encoding.UTF8))
                        {
                            LanGameEvent gameEvent = ReadGameEventBody(eventReader);
                            gameEvent.SenderActorId = actorId;
                            RelayGameEvent(gameEvent, MakeGameEventFrame(gameEvent));
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            if (!(ex is EndOfStreamException) && !(ex is IOException) && !(ex is SocketException) && !(ex is ObjectDisposedException))
                QueueMain(delegate { RaiseStatus("Client disconnected: " + ex.Message); });
        }
        finally
        {
            if (client == null)
                tcp.Close();
            else
            {
                CloseClient(client);
                if (actorId != 0)
                {
                    DateTime disconnectedAt = DateTime.UtcNow;
                    QueueMain(delegate { FinishClientDisconnect(client, disconnectedAt); });
                }
            }
        }
    }

    private bool IsCurrentClient(Client client)
    {
        Client current;
        return _clients.TryGetValue(client.ActorId, out current) && Object.ReferenceEquals(current, client);
    }

    private void AdmitClient(Client client, int expectedActor)
    {
        try
        {
            ExpireDisconnectedPeers();
            if (expectedActor == 0 && AdmissionCheck != null)
            {
                string rejection = AdmissionCheck();
                if (rejection != null)
                {
                    RejectClient(client, rejection);
                    return;
                }
            }
            int actorId, retiredActor;
            lock (_gate)
            {
                if (!_running)
                    return;
                actorId = ClaimActor(client, expectedActor, out retiredActor);
            }
            // Native leave callbacks update the authoritative room properties.
            if (retiredActor != 0)
                RaisePeerLeft(retiredActor);
            if (actorId == 0)
                return;

            bool isNew = expectedActor == 0;
            LanPeerInfo peer;
            lock (_gate)
            {
                if (!_running)
                    return;
                peer = AcceptActor(client, actorId, isNew);
            }
            if (peer != null)
                RaisePeerJoined(peer);
            else if (!isNew && client.ActorId != 0)
                RaiseStatus("Peer actor " + actorId + " reconnected.");
        }
        finally
        {
            lock (_gate)
            {
                client.AdmissionComplete = true;
                Monitor.PulseAll(_gate);
            }
        }
    }

    // The host answers the pending handshake, so the guest reports a join failure
    // like a refused Photon join instead of hanging or dropping silently.
    private static void RejectClient(Client client, string reason)
    {
        try
        {
            WriteFrame(client.Stream, delegate(BinaryWriter w)
            {
                w.Write(JoinRejected);
                w.Write(reason);
            });
        }
        catch (IOException) { }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
        CloseClient(client);
    }

    private void FinishClientDisconnect(Client client, DateTime disconnectedAt)
    {
        int actor = client.ActorId;
        lock (_gate)
        {
            if (!_running || !IsCurrentClient(client))
                return;
            _clients.Remove(actor);
            DateTime deadline = disconnectedAt.AddSeconds(ReconnectGraceSeconds);
            if (CanReconnect && DateTime.UtcNow < deadline)
            {
                _disconnected[actor] = new ReconnectInfo { UserId = client.UserId, Name = client.Name,
                    Token = client.Token, Deadline = deadline };
                return;
            }
            RetireActor(actor);
        }
        RaisePeerLeft(actor);
    }

    // Called with _gate held; a stale reconnect may not replace a newer token.
    private int ClaimActor(Client client, int expectedActor, out int retiredActor)
    {
        retiredActor = 0;
        if (expectedActor != 0)
        {
            if (!CanReconnect)
                return 0;
            Client active;
            if (_clients.TryGetValue(expectedActor, out active) && active.Token == client.Token && active.UserId == client.UserId)
            {
                CloseClient(active);
                return expectedActor;
            }
            ReconnectInfo reserved;
            if (_disconnected.TryGetValue(expectedActor, out reserved) && reserved.Token == client.Token && reserved.UserId == client.UserId)
            {
                _disconnected.Remove(expectedActor);
                return expectedActor;
            }
            return 0;
        }

        if (!String.IsNullOrEmpty(client.UserId))
        {
            int oldActor = 0;
            foreach (Client active in _clients.Values)
            {
                if (active.UserId == client.UserId)
                {
                    oldActor = active.ActorId;
                    CloseClient(active);
                    break;
                }
            }
            foreach (KeyValuePair<int, ReconnectInfo> entry in _disconnected)
            {
                if (entry.Value.UserId == client.UserId)
                {
                    oldActor = entry.Key;
                    break;
                }
            }
            if (oldActor != 0)
            {
                _clients.Remove(oldActor);
                _disconnected.Remove(oldActor);
                RetireActor(oldActor);
                retiredActor = oldActor;
            }
        }
        return _nextActorId++;
    }

    // Called with _gate held: the cache and live routing have a single boundary.
    private LanPeerInfo AcceptActor(Client client, int actorId, bool isNew)
    {
        List<LanPeerInfo> existing = GetHostPeers(actorId);
        byte[] snapshot = _roomSnapshot;
        lock (client.Outgoing)
        {
            EnqueueFrame(client, MakeFrame(delegate(BinaryWriter w)
            {
                w.Write(JoinAccepted);
                w.Write(actorId);
                w.Write(Environment.TickCount);
                w.Write(existing.Count);
                foreach (LanPeerInfo existingPeer in existing)
                    WritePeer(w, existingPeer);
                w.Write(snapshot == null ? 0 : snapshot.Length);
                if (snapshot != null)
                    w.Write(snapshot);
            }));
            if (isNew)
                SendCacheTo(client, actorId);
            if (client.Closed)
                return null;
            client.ActorId = actorId;
            _clients[actorId] = client;
        }
        if (!isNew)
            return null;
        LanPeerInfo peer = new LanPeerInfo { ActorId = actorId, UserId = client.UserId, Name = client.Name };
        Broadcast(MakeFrame(delegate(BinaryWriter w) { w.Write(PeerJoinedMessage); WritePeer(w, peer); }), actorId);
        return peer;
    }

    private List<LanPeerInfo> GetHostPeers(int exceptActor)
    {
        List<LanPeerInfo> peers = new List<LanPeerInfo>();
        if (exceptActor != 1)
            peers.Add(new LanPeerInfo { ActorId = 1, UserId = _localUserId, Name = _localName });
        foreach (Client item in _clients.Values)
        {
            if (item.ActorId != exceptActor)
                peers.Add(new LanPeerInfo { ActorId = item.ActorId, UserId = item.UserId, Name = item.Name });
        }
        foreach (KeyValuePair<int, ReconnectInfo> entry in _disconnected)
            peers.Add(new LanPeerInfo { ActorId = entry.Key, UserId = entry.Value.UserId, Name = entry.Value.Name });
        return peers;
    }

    private static void WritePeer(BinaryWriter w, LanPeerInfo peer)
    {
        w.Write(peer.ActorId);
        w.Write(peer.UserId ?? String.Empty);
        w.Write(peer.Name ?? String.Empty);
    }

    private void ReadUpstream(NetworkStream stream, int generation)
    {
        try
        {
            using (BinaryReader reader = new BinaryReader(stream, Encoding.UTF8))
            {
                while (_running)
                {
                    byte[] body = ReadBody(reader, ReadFrameLength(reader));
                    lock (_gate)
                    {
                        if (!_running || generation != _generation)
                            return;
                        ReadClientFrame(body);
                    }
                }
            }
        }
        catch (Exception)
        {
            lock (_gate)
            {
                if (generation == _generation)
                    MarkDisconnected();
            }
        }
    }

    private void ExpireDisconnectedPeers()
    {
        if (!_isHost)
            return;
        List<int> expired = null;
        lock (_gate)
        {
            if (!_running)
                return;
            DateTime now = DateTime.UtcNow;
            foreach (KeyValuePair<int, ReconnectInfo> entry in _disconnected)
            {
                if (CanReconnect && entry.Value.Deadline > now)
                    continue;
                if (expired == null)
                    expired = new List<int>();
                expired.Add(entry.Key);
            }
            if (expired != null)
            {
                foreach (int actorId in expired)
                {
                    _disconnected.Remove(actorId);
                    RetireActor(actorId);
                }
            }
        }
        if (expired != null)
            foreach (int actorId in expired)
                RaisePeerLeft(actorId);
    }

    private void RetireActor(int actorId)
    {
        RemoveActorCache(actorId);
        Broadcast(MakeFrame(delegate(BinaryWriter w) { w.Write(PeerLeftMessage); w.Write(actorId); }), actorId);
    }

    private void ReconcilePeers(List<LanPeerInfo> current)
    {
        foreach (LanPeerInfo peer in GetPeersSnapshot())
        {
            if (!current.Exists(delegate(LanPeerInfo p) { return p.ActorId == peer.ActorId; }))
                ApplyPeerLeft(peer.ActorId);
        }
        foreach (LanPeerInfo peer in current)
            ApplyPeerJoined(peer);
    }

    private void ApplyPeerJoined(LanPeerInfo peer)
    {
        lock (_gate)
        {
            if (Peers.Exists(delegate(LanPeerInfo p) { return p.ActorId == peer.ActorId; }))
                return;
            Peers.Add(peer);
        }
        RaisePeerJoined(peer);
    }

    private void ApplyPeerLeft(int actorId)
    {
        lock (_gate)
        {
            if (Peers.RemoveAll(delegate(LanPeerInfo p) { return p.ActorId == actorId; }) == 0)
                return;
        }
        RaisePeerLeft(actorId);
    }

    private void ReadClientFrame(byte[] body)
    {
        using (BinaryReader reader = new BinaryReader(new MemoryStream(body), Encoding.UTF8))
        {
            byte kind = reader.ReadByte();
            if (kind == PeerJoinedMessage)
            {
                LanPeerInfo peer = new LanPeerInfo { ActorId = reader.ReadInt32(), UserId = reader.ReadString(), Name = reader.ReadString() };
                QueueMain(delegate { ApplyPeerJoined(peer); });
            }
            else if (kind == PeerLeftMessage)
            {
                int actorId = reader.ReadInt32();
                QueueMain(delegate { ApplyPeerLeft(actorId); });
            }
            else if (kind == GameEvent)
            {
                LanGameEvent gameEvent = ReadGameEventFields(reader);
                QueueMain(delegate { RaiseEvent(gameEvent); });
            }
            else if (kind == RoomDeltaMessage)
            {
                int length = reader.ReadInt32();
                if (length < 0 || length > MaxFrameBytes)
                    throw new InvalidDataException("Invalid room delta length " + length);
                byte[] delta = reader.ReadBytes(length);
                QueueMain(delegate { RaiseRoomDelta(delta); });
            }
            else if (kind == RoomStateMessage)
            {
                int length = reader.ReadInt32();
                if (length < 0 || length > MaxFrameBytes)
                    throw new InvalidDataException("Invalid room state length " + length);
                byte[] snapshot = reader.ReadBytes(length);
                QueueMain(delegate
                {
                    lock (_gate)
                        _roomSnapshot = snapshot;
                    RaiseRoomState(snapshot);
                });
            }
        }
    }

    private static int ParseJoin(byte[] body, Client client)
    {
        using (BinaryReader reader = new BinaryReader(new MemoryStream(body), Encoding.UTF8))
        {
            if (reader.ReadByte() != JoinRequest)
                throw new InvalidDataException("Expected join request");
            int version = reader.ReadInt32();
            if (version != ProtocolVersion)
                throw new InvalidDataException("LAN protocol mismatch: host " + ProtocolVersion + ", client " + version);
            client.UserId = reader.ReadString();
            client.Name = reader.ReadString();
            client.Token = new Guid(ReadBody(reader, 16));
            return reader.ReadInt32();
        }
    }

    private static LanGameEvent ReadGameEventBody(BinaryReader reader)
    {
        if (reader.ReadByte() != GameEvent)
            throw new InvalidDataException("Expected game event");
        return ReadGameEventFields(reader);
    }

    private static LanGameEvent ReadGameEventFields(BinaryReader reader)
    {
        LanGameEvent gameEvent = new LanGameEvent();
        gameEvent.SenderActorId = reader.ReadInt32();
        gameEvent.EventCode = reader.ReadByte();
        gameEvent.Reliable = reader.ReadBoolean();
        gameEvent.Receivers = reader.ReadByte();
        gameEvent.Channel = reader.ReadByte();
        gameEvent.InterestGroup = reader.ReadByte();
        gameEvent.CachingOption = reader.ReadByte();
        int count = reader.ReadInt32();
        gameEvent.TargetActors = new int[count];
        for (int i = 0; i < count; i++)
            gameEvent.TargetActors[i] = reader.ReadInt32();
        int payloadLength = reader.ReadInt32();
        if (payloadLength < 0 || payloadLength > MaxFrameBytes)
            throw new InvalidDataException("Invalid payload length " + payloadLength);
        gameEvent.Payload = reader.ReadBytes(payloadLength);
        if (gameEvent.Payload.Length != payloadLength)
            throw new EndOfStreamException();
        return gameEvent;
    }

    private static byte[] MakeGameEventFrame(LanGameEvent gameEvent)
    {
        return MakeFrame(delegate(BinaryWriter w)
        {
            w.Write(GameEvent);
            w.Write(gameEvent.SenderActorId);
            w.Write(gameEvent.EventCode);
            w.Write(gameEvent.Reliable);
            w.Write(gameEvent.Receivers);
            w.Write(gameEvent.Channel);
            w.Write(gameEvent.InterestGroup);
            w.Write(gameEvent.CachingOption);
            int[] targets = gameEvent.TargetActors ?? new int[0];
            w.Write(targets.Length);
            for (int i = 0; i < targets.Length; i++)
                w.Write(targets[i]);
            w.Write(gameEvent.Payload == null ? 0 : gameEvent.Payload.Length);
            if (gameEvent.Payload != null)
                w.Write(gameEvent.Payload);
        });
    }

    private void Broadcast(byte[] frame, int excludedActor, LanGameEvent gameEvent = null)
    {
        List<Client> clients;
        lock (_gate)
            clients = new List<Client>(_clients.Values);
        foreach (Client client in clients)
        {
            if (client.ActorId != excludedActor && (gameEvent == null || gameEvent.IsFor(client.ActorId)))
                EnqueueFrame(client, frame);
        }
    }

    private static void EnqueueFrame(Client client, byte[] frame)
    {
        lock (client.Outgoing)
        {
            if (client.Closed)
                return;
            if (client.QueuedBytes + frame.Length <= 2 * MaxFrameBytes)
            {
                client.Outgoing.Enqueue(frame);
                client.QueuedBytes += frame.Length;
                if (!client.Writing)
                {
                    client.Writing = true;
                    ThreadPool.QueueUserWorkItem(delegate { WriteClientFrames(client); });
                }
                return;
            }
        }
        CloseClient(client);
    }

    private static void WriteClientFrames(Client client)
    {
        try
        {
            while (true)
            {
                byte[] frame;
                lock (client.Outgoing)
                {
                    if (client.Outgoing.Count == 0)
                    {
                        client.Writing = false;
                        return;
                    }
                    frame = client.Outgoing.Dequeue();
                    client.QueuedBytes -= frame.Length;
                }
                WriteFrame(client.Stream, frame);
            }
        }
        catch (IOException) { CloseClient(client); }
        catch (SocketException) { CloseClient(client); }
        catch (ObjectDisposedException) { CloseClient(client); }
    }

    private static void CloseClient(Client client)
    {
        lock (client.Outgoing)
        {
            if (client.Closed)
                return;
            client.Closed = true;
            client.Outgoing.Clear();
            client.QueuedBytes = 0;
        }
        client.Tcp.Close();
    }

    private static void WriteFrame(NetworkStream stream, byte[] frame)
    {
        // One write: with TCP_NODELAY a split header would still cost an extra packet.
        byte[] packet = new byte[frame.Length + 4];
        Buffer.BlockCopy(BitConverter.GetBytes(frame.Length), 0, packet, 0, 4);
        Buffer.BlockCopy(frame, 0, packet, 4, frame.Length);
        stream.Write(packet, 0, packet.Length);
    }

    private static void WriteFrame(NetworkStream stream, Action<BinaryWriter> writeBody)
    {
        WriteFrame(stream, MakeFrame(writeBody));
    }

    private static byte[] MakeFrame(Action<BinaryWriter> writeBody)
    {
        using (MemoryStream stream = new MemoryStream())
        using (BinaryWriter writer = new BinaryWriter(stream, Encoding.UTF8))
        {
            writeBody(writer);
            writer.Flush();
            return stream.ToArray();
        }
    }

    private static int ReadFrameLength(BinaryReader reader)
    {
        int length = reader.ReadInt32();
        if (length <= 0 || length > MaxFrameBytes)
            throw new InvalidDataException("Invalid LAN frame length " + length);
        return length;
    }

    private static int ReadFrameLength(NetworkStream stream)
    {
        byte[] buffer = new byte[4];
        ReadExact(stream, buffer, 4);
        int length = BitConverter.ToInt32(buffer, 0);
        if (length <= 0 || length > MaxFrameBytes)
            throw new InvalidDataException("Invalid LAN frame length " + length);
        return length;
    }

    private static byte[] ReadBody(BinaryReader reader, int length)
    {
        byte[] body = reader.ReadBytes(length);
        if (body.Length != length)
            throw new EndOfStreamException();
        return body;
    }

    private static byte[] ReadBody(NetworkStream stream, int length)
    {
        byte[] body = new byte[length];
        ReadExact(stream, body, length);
        return body;
    }

    private static void ReadExact(NetworkStream stream, byte[] buffer, int count)
    {
        int offset = 0;
        while (offset < count)
        {
            int read = stream.Read(buffer, offset, count - offset);
            if (read <= 0)
                throw new EndOfStreamException();
            offset += read;
        }
    }

    private void QueueMain(Action action)
    {
        lock (_gate)
            _mainThread.Enqueue(action);
    }

    private void RaisePeerJoined(LanPeerInfo peer)
    {
        Action<LanPeerInfo> handler = PeerJoined;
        if (handler != null)
            handler(peer);
    }

    private void RaisePeerLeft(int actorId)
    {
        Action<int> handler = PeerLeft;
        if (handler != null)
            handler(actorId);
    }

    private void RaiseEvent(LanGameEvent gameEvent)
    {
        if (_isHost && gameEvent.SenderActorId != _localActorId)
        {
            lock (_gate)
            {
                if (!_running || (!_clients.ContainsKey(gameEvent.SenderActorId) && !_disconnected.ContainsKey(gameEvent.SenderActorId)))
                    return;
            }
        }
        Action<LanGameEvent> handler = EventReceived;
        if (handler != null)
            handler(gameEvent);
    }

    private void RaiseRoomState(byte[] snapshot)
    {
        Action<byte[]> handler = RoomStateReceived;
        if (handler != null)
            handler(snapshot);
    }

    private void RaiseRoomDelta(byte[] delta)
    {
        Action<byte[]> handler = RoomDeltaReceived;
        if (handler != null)
            handler(delta);
    }

    private void RaiseStatus(string message)
    {
        Action<string> handler = StatusChanged;
        if (handler != null)
            handler(message);
    }
}
