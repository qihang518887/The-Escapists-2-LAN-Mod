using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using BepInEx;
using BepInEx.Logging;
using ExitGames.Client.Photon;
using HarmonyLib;
using UnityEngine;
using PhotonHashtable = ExitGames.Client.Photon.Hashtable;

[BepInPlugin("local.escapists2.lan", "Escapists 2 LAN", "0.5.7")]
public sealed class LanModPlugin : BaseUnityPlugin
{
    internal static LanModPlugin Instance;
    internal static ManualLogSource LogSource;
    internal static LanSession Session;
    internal static bool GameRoomReady;

    private Harmony _harmony;
    private bool _showWindow = true;
    private Rect _window = new Rect(24, 24, 520, 280);
    private string _hostAddress = "127.0.0.1";
    private string _status = "F9 host, F10 join, F7 host+start, F8 toggle window.";
    private int _configuredActorId;
    private bool _clientJoinStarted;
    private float _clientJoinStartedAt;
    private int _joinedSerial;
    private LanRoomState _pendingRoom;
    private bool _clientLevelPending;
    private bool _quickHostPending;
    private bool _stopPending;
    private bool _photonPrepared;
    private byte[] _pendingJoinSnapshot;
    private PhotonHashtable _hostRoomProperties;
    private readonly Queue<LanGameEvent> _pendingGameEvents = new Queue<LanGameEvent>();
    private readonly List<EventData> _pendingViewBindings = new List<EventData>();
    private string _stopStatus;
    private bool _autoStarted;
    private float _autoDelay;
    private string _autoJoinAddress;
    private string _localUserId;
    private string _localName;

    internal static bool LanActive { get { return Session != null && Session.IsRunning && Session.HasJoined; } }

    private void Awake()
    {
        Instance = this;
        LogSource = Logger;
        _harmony = new Harmony("local.escapists2.lan");
        _harmony.PatchAll(typeof(LanModPlugin).Assembly);
        Logger.LogInfo("Escapists2 LAN plugin loaded.");
        ReadAutoTestEnvironment();
    }

    private void ReadAutoTestEnvironment()
    {
        string host = Environment.GetEnvironmentVariable("ESCAPISTS2_LAN_AUTOHOST");
        _autoJoinAddress = Environment.GetEnvironmentVariable("ESCAPISTS2_LAN_AUTOJOIN");
        string delay = Environment.GetEnvironmentVariable("ESCAPISTS2_LAN_AUTODELAY");
        _autoDelay = String.IsNullOrEmpty(delay) ? 12f : float.Parse(delay);
        _autoStarted = host == "1";
        if (_autoStarted || !String.IsNullOrEmpty(_autoJoinAddress))
            Logger.LogInfo("LAN autotest enabled: host=" + _autoStarted + " join=" + _autoJoinAddress);
    }

    private void Update()
    {
        if (Input.GetKeyDown(KeyCode.F8))
            _showWindow = !_showWindow;
        if (Session != null && (_stopPending || Session.NeedsReconnect || !Session.IsRunning || (GameRoomReady && !ClientJoinInFlight() &&
            (!PhotonNetwork.offlineMode || PhotonNetwork.room == null || PhotonNetwork.room.Name == "offline room"))))
        {
            StopLan(Session.NeedsReconnect ? "LAN disconnected; join again from the main menu." : null);
            return;
        }
        if (Input.GetKeyDown(KeyCode.F9) && !LanActive)
            StartHost();
        if (Input.GetKeyDown(KeyCode.F10) && !LanActive)
            JoinHost();
        if (Input.GetKeyDown(KeyCode.F7) && LanActive)
            QuickHost();

        TryAutoTest();

        if (Session == null)
            return;

        if (LanActive && PhotonNetwork.offlineMode)
        {
            if (Session.IsHost && Session.LocalActorId > 0 && _configuredActorId != Session.LocalActorId)
                ConfigureLocalActor(Session.LocalActorId);
            if (_quickHostPending)
                QuickHost();
            if (_pendingJoinSnapshot != null)
            {
                byte[] snapshot = _pendingJoinSnapshot;
                _pendingJoinSnapshot = null;
                OnRoomStateReceived(snapshot);
            }
        }

        FlushGameEvents();
        Session.DrainMainThreadQueue();
        if (!LanActive || !GameRoomReady)
            return;
        if (Session.IsHost && T17NetLoadSync.Instance != null)
            T17NetLoadSync.Instance.Update();
        if (_clientLevelPending && !String.IsNullOrEmpty(NetBluePrintDetails.Instance.LevelSceneName))
        {
            _clientLevelPending = false;
            SetStatus("Joined LAN room; loading level.");
            GlobalStart start = GlobalStart.GetInstance();
            start.SetSelectedLevelToNetRoomCurrent();
            start.StartGameWithModeAndCurrentConfig(GlobalStart.GLOBALSTART_GAME_MODES.ONLINE);
        }
    }

    private void TryAutoTest()
    {
        if (_autoDelay > 0f && Time.time < _autoDelay)
            return;
        if (!_autoStarted && String.IsNullOrEmpty(_autoJoinAddress))
            return;
        if (GlobalStart.GetInstance() == null || !Helpers.IsInFrontEndScene() || GlobalStart.GetInstance().IsWithinLevel())
            return;

        if (_autoStarted)
        {
            _autoStarted = false;
            StartHost();
            QuickHost();
        }
        else if (!String.IsNullOrEmpty(_autoJoinAddress))
        {
            string address = _autoJoinAddress;
            _autoJoinAddress = null;
            JoinHostTo(address);
        }
    }

    private void OnGUI()
    {
        if (!_showWindow)
            return;
        _window = GUILayout.Window(641990, _window, DrawWindow, "The Escapists 2 LAN prototype");
    }

    private void DrawWindow(int id)
    {
        GUILayout.Label(_status);
        GUILayout.BeginHorizontal();
        GUILayout.Label("Host IP", GUILayout.Width(55));
        _hostAddress = GUILayout.TextField(_hostAddress, GUILayout.Width(160));
        if (Session == null)
        {
            if (GUILayout.Button("Host LAN"))
                StartHost();
            if (GUILayout.Button("Join IP"))
                JoinHost();
        }
        else if (GUILayout.Button("Stop LAN"))
        {
            StopLan();
        }
        GUILayout.EndHorizontal();
        if (LanActive)
        {
            GUILayout.Label((Session.IsHost ? "Host" : "Client") + " | actor " + Session.LocalActorId +
                " | room " + (GameRoomReady ? "ready" : "not created yet"));
            GUILayout.BeginHorizontal();
            if (Session.IsHost && GUILayout.Button("Host + start current prison"))
                QuickHost();
            if (GUILayout.Button("Send LAN test event"))
                SendTestEvent();
            GUILayout.EndHorizontal();
        }
        GUILayout.Label("TCP port 25711. Start the host first; game messages are relayed by the host.");
        GUI.DragWindow(new Rect(0, 0, 10000, 24));
    }

    private void StartHost()
    {
        if (Session != null || !Helpers.IsInFrontEndScene())
            return;
        try
        {
            Session = new LanSession { AllowReconnect = false };
            Session.PeerJoined += OnPeerJoined;
            Session.PeerLeft += OnPeerLeft;
            Session.EventReceived += OnLanEvent;
            Session.StatusChanged += SetStatus;
            Session.RoomStateReceived += OnRoomStateReceived;
            Session.RoomDeltaReceived += OnRoomDeltaReceived;
            Session.AdmissionCheck = GetJoinRejection;
            _localUserId = GetLocalUserId();
            _localName = GetLocalName();
            Session.Host(25711, _localUserId, _localName);
            PrepareLocalPhoton();
            SetStatus("LAN host listening on port 25711.");
        }
        catch (Exception ex)
        {
            Session = null;
            SetStatus("Host failed: " + ex.Message);
        }
    }

    private void JoinHost()
    {
        JoinHostTo(_hostAddress);
    }

    private void JoinHostTo(string address)
    {
        if (Session != null || !Helpers.IsInFrontEndScene())
            return;
        try
        {
            Session = new LanSession { AllowReconnect = false };
            Session.PeerJoined += OnPeerJoined;
            Session.PeerLeft += OnPeerLeft;
            Session.EventReceived += OnLanEvent;
            Session.StatusChanged += SetStatus;
            Session.RoomStateReceived += OnRoomStateReceived;
            Session.RoomDeltaReceived += OnRoomDeltaReceived;
            _localUserId = GetLocalUserId();
            _localName = GetLocalName();
            LanSession joiningSession = Session;
            SetStatus("Connecting to " + address + "...");
            joiningSession.BeginJoin(address, 25711, _localUserId, _localName, delegate(Exception error)
            {
                if (Session != joiningSession)
                    return;
                if (error != null || !Helpers.IsInFrontEndScene())
                {
                    joiningSession.Stop();
                    Session = null;
                    SetStatus(error != null ? "Join failed: " + error.Message : "Join cancelled: left the main menu.");
                    return;
                }
                PrepareLocalPhoton();
                SetStatus("Connected as actor " + joiningSession.LocalActorId + "; waiting for LAN room data.");
            });
        }
        catch (Exception ex)
        {
            if (Session != null)
                Session.Stop();
            Session = null;
            SetStatus("Join failed: " + ex.Message);
        }
    }

    private void QuickHost()
    {
        if (!LanActive || !Session.IsHost)
        {
            SetStatus("Start LAN host first.");
            return;
        }
        if (GlobalStart.GetInstance() == null || !Helpers.IsInFrontEndScene() || GameRoomReady)
        {
            SetStatus("Wait until the frontend is ready.");
            return;
        }
        _quickHostPending = !PhotonNetwork.offlineMode;
        if (_quickHostPending)
        {
            SetStatus("Waiting for the local Photon room...");
            return;
        }
        ForceOnlineState();
        EnsureDefaultPlaylist();
        SetStatus("Creating LAN room...");
        LanSession creatingSession = Session;
        NetCreateRoomHelper.RequestCreateRoom(T17NetRoomGameView.GameRoomType.Private, PrisonConfig.ConfigType.Cooperative,
            delegate(bool ok)
            {
                if (Session != creatingSession || !LanActive)
                    return;
                if (!ok)
                {
                    SetStatus("Create room failed.");
                    return;
                }
                SetStatus("LAN room created; loading level.");
                GlobalStart.GetInstance().StartGameWithModeAndCurrentConfig(GlobalStart.GLOBALSTART_GAME_MODES.ONLINE);
            }, showDialogs: false);
    }

    private void EnsureDefaultPlaylist()
    {
        GlobalStart start = GlobalStart.GetInstance();
        if (start.GetCurrentSelectedPrisonData() != null)
            return;
        LevelDataManager manager = LevelDataManager.GetInstance();
        if (manager == null)
            return;
        List<PlaylistData> playlists = manager.GetCampaignPlaylists();
        for (int i = 0; i < playlists.Count; i++)
        {
            PlaylistData playlist = playlists[i];
            if (playlist == null || playlist.m_Prisons == null || playlist.m_Prisons.Count == 0)
                continue;
            PlaylistData.PrisonSetup setup = playlist.m_Prisons[0];
            if (setup == null || setup.m_PrisonData == null || setup.m_PrisonData.m_LevelInfo == null)
                continue;
            if (setup.m_PrisonData.m_LevelInfo.m_PrisonEnum == LevelScript.PRISON_ENUM.Tutorial)
                continue;
            start.SetSelectedPlaylist(playlist);
            return;
        }
    }

    private void OnRoomStateReceived(byte[] snapshot)
    {
        if (!LanActive || Session.IsHost)
            return;
        if (!PhotonNetwork.offlineMode)
        {
            _pendingJoinSnapshot = snapshot;
            return;
        }
        LanRoomState room = LanRoomState.Parse(snapshot);
        if (room == null)
            return;
        if (GameRoomReady && room.Serial == _joinedSerial)
        {
            ApplyRemoteProperties(room.PropertyTable);
            return;
        }
        // A new serial means a new level; the previous level's queued events and
        // unresolved view IDs belong to objects that no longer exist.
        _pendingGameEvents.Clear();
        _pendingViewBindings.Clear();
        _pendingRoom = room;
        if (!room.HasGameData)
        {
            SetStatus("Host room '" + room.Name + "' is not in a level yet; waiting...");
            return;
        }
        GameRoomReady = false;
        JoinHostRoom(room);
    }

    private void OnRoomDeltaReceived(byte[] delta)
    {
        if (!LanActive || Session.IsHost || !PhotonNetwork.offlineMode)
            return;
        LanRoomState change = LanRoomState.ParseDelta(delta);
        if (change == null)
            return;
        if (GameRoomReady && change.Serial == _joinedSerial)
        {
            // A delta carries only changed keys, so it is applied as-is instead of diffed.
            foreach (DictionaryEntry entry in change.PropertyTable)
            {
                if (!(entry.Key is string))
                    continue;
                if (entry.Value == null)
                    _hostRoomProperties.Remove(entry.Key);
                else
                    _hostRoomProperties[entry.Key] = entry.Value;
            }
            ApplyRoomChanges(change.PropertyTable);
            return;
        }
        // The host announces a new room before the blueprint exists; the rest of that
        // room's properties arrive as deltas, so keep merging until it is joinable.
        if (_pendingRoom == null || _pendingRoom.Serial != change.Serial)
            return;
        foreach (DictionaryEntry entry in change.PropertyTable)
        {
            if (!(entry.Key is string))
                continue;
            if (entry.Value == null)
                _pendingRoom.PropertyTable.Remove(entry.Key);
            else
                _pendingRoom.PropertyTable[entry.Key] = entry.Value;
        }
        _pendingRoom.Properties = Protocol.Serialize(_pendingRoom.PropertyTable);
        if (_pendingRoom.HasGameData)
            JoinHostRoom(_pendingRoom);
    }

    // Rejoining leaves the current room on purpose; give that window a few seconds
    // before the "left the room" guard tears LAN down.
    private bool ClientJoinInFlight()
    {
        if (!_clientJoinStarted)
            return false;
        if (Time.realtimeSinceStartup - _clientJoinStartedAt < 10f)
            return true;
        _clientJoinStarted = false;
        return false;
    }

    private void JoinHostRoom(LanRoomState room)
    {
        if (_clientJoinStarted)
            return;
        _clientJoinStarted = true;
        _clientJoinStartedAt = Time.realtimeSinceStartup;
        ForceOnlineState();
        LanPatchState.JoinRoomState = room;
        _hostRoomProperties = room.PropertyTable;
        // Set before the join so property deltas for the new room are not dropped.
        _joinedSerial = room.Serial;
        _pendingRoom = null;
        SetStatus("Joining host room '" + room.Name + "'...");
        LanSession joiningSession = Session;
        NetJoinRoomHelper.JoinRoomNoDialogs(room.Name, delegate(bool ok)
        {
            if (Session != joiningSession || !LanActive)
                return;
            _clientJoinStarted = false;
            if (!ok)
            {
                StopLan("Game rejected the LAN room; join again from the main menu.");
                return;
            }
            _clientLevelPending = true;
        });
    }

    private void ApplyRemoteProperties(PhotonHashtable properties)
    {
        PhotonHashtable changes = LanRoomState.GetPropertyChanges(_hostRoomProperties, properties);
        _hostRoomProperties = properties;
        ApplyRoomChanges(changes);
    }

    private void ApplyRoomChanges(PhotonHashtable changes)
    {
        Room room = PhotonNetwork.room;
        if (changes.Count == 0 || room == null)
            return;
        room.SetCustomProperties(changes);
        // Offline PUN caches the null values again when raising the property callback.
        room.CustomProperties.StripKeysWithNullValues();
    }

    private void SendTestEvent()
    {
        byte[] payload = Protocol.Serialize("LAN-PROBE");
        PhotonNetwork.RaiseEvent(199, "LAN-PROBE", true, new RaiseEventOptions { Receivers = ReceiverGroup.Others });
        SetStatus("Sent LAN test event (" + payload.Length + " bytes).");
    }

    // The LAN host plays the server's admission role: a full or closed room refuses
    // the actor before it is assigned, instead of accepting one with no load slot.
    private static string GetJoinRejection()
    {
        Room room = PhotonNetwork.room;
        if (room == null || room.Name == "offline room")
            return null;
        if (!room.IsOpen)
            return "Host LAN room is closed.";
        if (room.PlayerCount >= room.MaxPlayers)
            return "Host LAN room is full.";
        return null;
    }

    internal void OnPeerJoined(LanPeerInfo peer)
    {
        if (!LanActive || !PhotonNetwork.offlineMode || peer.ActorId == Session.LocalActorId)
            return;
        if (!GameRoomReady)
            return;
        AddPeer(peer, notify: true);
        SetStatus("Peer actor " + peer.ActorId + " (" + peer.Name + ") joined.");
    }

    private void OnPeerLeft(int actorId)
    {
        if (!LanActive || !GameRoomReady || !PhotonNetwork.offlineMode || actorId <= 1 || actorId == Session.LocalActorId)
            return;
        object networkPeer = AccessTools.Field(typeof(PhotonNetwork), "networkingPeer").GetValue(null);
        PhotonPlayer player = (PhotonPlayer)AccessTools.Method(networkPeer.GetType(), "GetPlayerWithId", new Type[] { typeof(int) }).Invoke(networkPeer, new object[] { actorId });
        if (player == null)
            return;
        if (PhotonNetwork.room.AutoCleanUp)
            AccessTools.Method(networkPeer.GetType(), "DestroyPlayerObjects").Invoke(networkPeer, new object[] { actorId, true });
        AccessTools.Method(networkPeer.GetType(), "RemovePlayer", new Type[] { typeof(int), typeof(PhotonPlayer) })
            .Invoke(networkPeer, new object[] { actorId, player });
        Type messageType = AccessTools.TypeByName("PhotonNetworkingMessage");
        object callback = Enum.Parse(messageType, "OnPhotonPlayerDisconnected");
        AccessTools.Method(networkPeer.GetType(), "SendMonoMessage").Invoke(null, new object[] { callback, new object[] { player } });
        if (Session.IsHost)
        {
            T17NetLoadSync.Instance.Update();
            LanPatchState.PublishRoom();
        }
        SetStatus("Peer actor " + actorId + " left.");
    }

    private void OnLanEvent(LanGameEvent gameEvent)
    {
        if (!LanActive)
            return;
        _pendingGameEvents.Enqueue(gameEvent);
        FlushGameEvents();
    }

    private static bool CanDispatchGameEvents()
    {
        return LanActive && GameRoomReady && PhotonNetwork.offlineMode && PhotonNetwork.room != null && PhotonNetwork.isMessageQueueRunning;
    }

    private void FlushGameEvents()
    {
        if (!CanDispatchGameEvents())
            return;
        FlushViewBindings();
        while (_pendingGameEvents.Count != 0 && CanDispatchGameEvents())
        {
            DispatchGameEvent(_pendingGameEvents.Dequeue());
            FlushViewBindings();
        }
    }

    private void FlushViewBindings()
    {
        for (int i = 0; i < _pendingViewBindings.Count && CanDispatchGameEvents();)
        {
            EventData binding = _pendingViewBindings[i];
            if (IsWaitingForViewBinding(binding))
            {
                i++;
                continue;
            }
            _pendingViewBindings.RemoveAt(i);
            InjectGameEvent(binding);
        }
    }

    private static bool IsWaitingForViewBinding(EventData ev)
    {
        if (ev.Code != 200)
            return false;
        PhotonHashtable rpc = ev.Parameters[245] as PhotonHashtable;
        if (rpc == null)
            return false;
        const string viewBinding = "RPC_SetNetViewIDs";
        if (rpc.ContainsKey((byte)5))
        {
            int index = (short)rpc[(byte)5];
            if (index < 0 || index >= PhotonNetwork.PhotonServerSettings.RpcList.Count ||
                PhotonNetwork.PhotonServerSettings.RpcList[index] != viewBinding)
                return false;
        }
        else if (!String.Equals(rpc[(byte)3] as string, viewBinding))
            return false;
        object[] args = (object[])rpc[(byte)4];
        return PhotonView.Find((int)rpc[(byte)0]) == null || T17NetView.Find<T17NetView>((int)args[0]) == null;
    }

    private void DispatchGameEvent(LanGameEvent gameEvent)
    {
        if (gameEvent.InterestGroup != 0)
        {
            object peer = AccessTools.Field(typeof(PhotonNetwork), "networkingPeer").GetValue(null);
            HashSet<int> groups = (HashSet<int>)AccessTools.Field(peer.GetType(), "allowedReceivingGroups").GetValue(peer);
            if (!groups.Contains(gameEvent.InterestGroup))
                return;
        }
        object payload = gameEvent.Payload == null || gameEvent.Payload.Length == 0 ? null : Protocol.Deserialize(gameEvent.Payload);
        if (gameEvent.EventCode == 199 && String.Equals(payload as string, "LAN-PROBE", StringComparison.Ordinal))
        {
            SetStatus("Received LAN test event from actor " + gameEvent.SenderActorId);
            return;
        }
        EventData eventData = new EventData();
        eventData.Code = gameEvent.EventCode;
        eventData.Parameters = new Dictionary<byte, object>();
        eventData.Parameters[245] = payload;
        eventData.Parameters[254] = gameEvent.SenderActorId;
        // Cached ID maps may arrive before the locally loaded prefab exists.
        if (IsWaitingForViewBinding(eventData))
            _pendingViewBindings.Add(eventData);
        else
            InjectGameEvent(eventData);
    }

    private static void InjectGameEvent(EventData eventData)
    {
        object networkPeer = AccessTools.Field(typeof(PhotonNetwork), "networkingPeer").GetValue(null);
        try
        {
            AccessTools.Method(networkPeer.GetType(), "OnEvent", new Type[] { typeof(EventData) }).Invoke(networkPeer, new object[] { eventData });
        }
        catch (TargetInvocationException ex)
        {
            LogSource.LogError("LAN event " + eventData.Code + " from actor " + eventData.Parameters[254] + ": " + ex.GetBaseException());
        }
    }

    internal static void AddPeer(LanPeerInfo peer, bool notify)
    {
        object networkPeer = AccessTools.Field(typeof(PhotonNetwork), "networkingPeer").GetValue(null);
        IDictionary<int, PhotonPlayer> actors = (IDictionary<int, PhotonPlayer>)AccessTools.Field(networkPeer.GetType(), "mActors").GetValue(networkPeer);
        if (actors.ContainsKey(peer.ActorId))
            return;
        PhotonPlayer player = new PhotonPlayer(false, peer.ActorId, peer.Name);
        AccessTools.Property(typeof(PhotonPlayer), "UserId").SetValue(player, peer.UserId, null);
        AccessTools.Method(networkPeer.GetType(), "AddNewPlayer").Invoke(networkPeer, new object[] { peer.ActorId, player });
        AccessTools.Method(networkPeer.GetType(), "ResetPhotonViewsOnSerialize").Invoke(networkPeer, null);
        if (notify)
        {
            Type messageType = AccessTools.TypeByName("PhotonNetworkingMessage");
            object callback = Enum.Parse(messageType, "OnPhotonPlayerConnected");
            AccessTools.Method(networkPeer.GetType(), "SendMonoMessage").Invoke(null, new object[] { callback, new object[] { player } });
            LogSource.LogInfo("Added LAN peer actor " + peer.ActorId + " (" + peer.Name + ")");
        }
    }

    internal void ConfigureLocalActor(int actorId)
    {
        object peer = AccessTools.Field(typeof(PhotonNetwork), "networkingPeer").GetValue(null);
        PhotonPlayer local = PhotonNetwork.player;
        if (local == null)
            return;
        IDictionary<int, PhotonPlayer> actors = (IDictionary<int, PhotonPlayer>)AccessTools.Field(peer.GetType(), "mActors").GetValue(peer);
        int previousId = local.ID;
        actors.Remove(previousId);
        AccessTools.Field(typeof(PhotonPlayer), "actorID").SetValue(local, actorId);
        AccessTools.Property(typeof(PhotonPlayer), "UserId").SetValue(local, _localUserId, null);
        actors[actorId] = local;
        AccessTools.Method(peer.GetType(), "RebuildPlayerListCopies").Invoke(peer, null);
        Room room = PhotonNetwork.room;
        if (room != null)
            AccessTools.Property(typeof(Room), "MasterClientId").SetValue(room, 1, null);
        _configuredActorId = actorId;
        LogSource.LogInfo("Local Photon actor mapped to LAN actor " + actorId);
    }

    private void StopLan(string reason = null)
    {
        GlobalStart start = GlobalStart.GetInstance();
        GlobalStart.GLOBALSTART_MODE mode = start.GetMode();
        bool loading = (mode >= GlobalStart.GLOBALSTART_MODE.START_LEVEL_LOAD && mode < GlobalStart.GLOBALSTART_MODE.IN_LEVEL) ||
            mode == GlobalStart.GLOBALSTART_MODE.WAIT_FOR_PROFANITY_FILTER;
        bool endLevel = GameRoomReady && (_stopPending || PhotonNetwork.offlineMode) && mode == GlobalStart.GLOBALSTART_MODE.IN_LEVEL;
        if (!_stopPending)
        {
            _stopStatus = reason ?? "LAN stopped.";
            Session.Stop();
            _stopPending = GameRoomReady && PhotonNetwork.offlineMode && loading;
            LanPatchState.JoinRoomState = null;
            if (_photonPrepared && PhotonNetwork.offlineMode)
            {
                Room room = PhotonNetwork.room;
                bool inLanRoom = room != null && room.Name != "offline room";
                if (inLanRoom)
                {
                    // Select the offline agent without disconnecting the synthetic room or retrying the old join.
                    bool wasOnline = T17NetManager.NetOnlineMode;
                    T17NetManager.NetOnlineMode = false;
                    NetConnectAndJoinRoom.RequestConnectionState(NetConnectionState.OfflineMode, silentErrorDialogMode: true);
                    T17NetManager.NetOnlineMode = wasOnline;
                }
                if (GameRoomReady || inLanRoom)
                {
                    object peer = AccessTools.Field(typeof(PhotonNetwork), "networkingPeer").GetValue(null);
                    AccessTools.Method(peer.GetType(), "LeftRoomCleanup").Invoke(peer, null);
                    if (inLanRoom)
                        PhotonNetwork.LeaveRoom();
                    else if (room != null)
                        AccessTools.Method(peer.GetType(), "ChangeLocalID").Invoke(peer, new object[] { 1 });
                }
                if (_stopPending)
                    start.CancelOnlineGameLoad();
                else
                    NetConnectAndJoinRoom.RequestConnectionState(NetConnectionState.OfflineMode, silentErrorDialogMode: true);
                PhotonNetwork.isMessageQueueRunning = true;
            }
            if (_stopPending)
                SetStatus("LAN closed; waiting for the game to finish leaving the level.");
        }
        if (_stopPending && loading)
            return;

        Session = null;
        _configuredActorId = 0;
        _clientJoinStarted = false;
        _clientLevelPending = false;
        _quickHostPending = false;
        _stopPending = false;
        _pendingJoinSnapshot = null;
        _hostRoomProperties = null;
        _joinedSerial = 0;
        _pendingRoom = null;
        _pendingGameEvents.Clear();
        _pendingViewBindings.Clear();
        GameRoomReady = false;
        _photonPrepared = false;
        if (endLevel)
            start.EndLevel(bShowResults: false);
        SetStatus(_stopStatus);
    }

    private void PrepareLocalPhoton()
    {
        _photonPrepared = true;
        if (!PhotonNetwork.offlineMode)
            NetConnectAndJoinRoom.RequestConnectionState(NetConnectionState.OfflineMode, silentErrorDialogMode: true);
        if (PhotonNetwork.offlineMode)
            ForceOnlineState();
    }

    private static void ForceOnlineState()
    {
        T17NetManager.NetOfflineMode = false;
        T17NetManager.NetOnlineMode = true;
    }

    private void SetStatus(string status)
    {
        _status = status;
        if (LogSource != null)
            LogSource.LogInfo(status);
    }

    private static string GetLocalUserId()
    {
        try
        {
            if (SteamManager.isInitialized)
                return Platform.GetInstance().GetUniqueID();
        }
        catch (Exception)
        {
        }
        return Guid.NewGuid().ToString("N");
    }

    private static string GetLocalName()
    {
        try
        {
            if (!String.IsNullOrEmpty(PhotonNetwork.playerName))
                return PhotonNetwork.playerName;
        }
        catch (Exception)
        {
        }
        return "Player";
    }

    private void OnDestroy()
    {
        if (Session != null)
            Session.Stop();
        if (_harmony != null)
            _harmony.UnpatchSelf();
    }
}

// Room snapshot shared between the host and joining clients. Properties are already
// Photon-serialized so the receiving game deserializes them with its own protocol code.
internal sealed class LanRoomState
{
    internal string Name;
    internal bool IsVisible;
    internal bool IsOpen;
    internal int MaxPlayers;
    // Every native room is created under the same config name ("Cooperative"), so a
    // counter, not the name, tells the guest that the host started a new level.
    internal int Serial;
    internal byte[] Properties;
    internal byte[] LobbyProperties;
    internal PhotonHashtable PropertyTable;

    internal bool HasGameData
    {
        get
        {
            string blueprint = ((byte)T17NetRoomGameView.CustomProperty.PrisonBlueprint).ToString();
            string gameState = NetMatchmakingConfig.GetMatchmakingParameterFromCustomProperty(T17NetRoomGameView.CustomProperty.GameState);
            return PropertyTable != null && PropertyTable.ContainsKey(blueprint) && PropertyTable.ContainsKey(gameState);
        }
    }

    internal static LanRoomState Capture()
    {
        Room room = PhotonNetwork.room;
        if (room == null)
            return null;
        LanRoomState state = new LanRoomState();
        state.Name = room.Name;
        state.IsVisible = room.IsVisible;
        state.IsOpen = room.IsOpen;
        state.MaxPlayers = room.MaxPlayers;
        state.PropertyTable = room.CustomProperties.StripToStringKeys();
        state.PropertyTable.StripKeysWithNullValues();
        state.PropertyTable[GamePropertyKey.CleanupCacheOnLeave] = room.AutoCleanUp;
        state.Properties = Protocol.Serialize(state.PropertyTable);
        state.LobbyProperties = Protocol.Serialize(room.PropertiesListedInLobby ?? new string[0]);
        return state;
    }

    internal static LanRoomState Parse(byte[] snapshot)
    {
        if (snapshot == null || snapshot.Length == 0)
            return null;
        using (BinaryReader reader = new BinaryReader(new MemoryStream(snapshot), Encoding.UTF8))
        {
            LanRoomState state = new LanRoomState();
            state.Name = reader.ReadString();
            state.IsVisible = reader.ReadBoolean();
            state.IsOpen = reader.ReadBoolean();
            state.MaxPlayers = reader.ReadInt32();
            state.Serial = reader.ReadInt32();
            int length = reader.ReadInt32();
            state.Properties = reader.ReadBytes(length);
            length = reader.ReadInt32();
            state.LobbyProperties = reader.ReadBytes(length);
            state.PropertyTable = (PhotonHashtable)Protocol.Deserialize(state.Properties);
            return state;
        }
    }

    internal byte[] ToBytes()
    {
        using (MemoryStream stream = new MemoryStream())
        using (BinaryWriter writer = new BinaryWriter(stream, Encoding.UTF8))
        {
            writer.Write(Name);
            writer.Write(IsVisible);
            writer.Write(IsOpen);
            writer.Write(MaxPlayers);
            writer.Write(Serial);
            writer.Write(Properties.Length);
            writer.Write(Properties);
            writer.Write(LobbyProperties.Length);
            writer.Write(LobbyProperties);
            writer.Flush();
            return stream.ToArray();
        }
    }

    internal static byte[] SerializeDelta(LanRoomState state, PhotonHashtable changes)
    {
        using (MemoryStream stream = new MemoryStream())
        using (BinaryWriter writer = new BinaryWriter(stream, Encoding.UTF8))
        {
            writer.Write(state.Name);
            writer.Write(state.IsVisible);
            writer.Write(state.IsOpen);
            writer.Write(state.MaxPlayers);
            writer.Write(state.Serial);
            byte[] payload = Protocol.Serialize(changes);
            writer.Write(payload.Length);
            writer.Write(payload);
            writer.Flush();
            return stream.ToArray();
        }
    }

    internal static LanRoomState ParseDelta(byte[] delta)
    {
        if (delta == null || delta.Length == 0)
            return null;
        using (BinaryReader reader = new BinaryReader(new MemoryStream(delta), Encoding.UTF8))
        {
            LanRoomState state = new LanRoomState();
            state.Name = reader.ReadString();
            state.IsVisible = reader.ReadBoolean();
            state.IsOpen = reader.ReadBoolean();
            state.MaxPlayers = reader.ReadInt32();
            state.Serial = reader.ReadInt32();
            state.PropertyTable = (PhotonHashtable)Protocol.Deserialize(reader.ReadBytes(reader.ReadInt32()));
            return state;
        }
    }

    internal static PhotonHashtable GetPropertyChanges(PhotonHashtable previous, PhotonHashtable current)
    {
        PhotonHashtable changes = new PhotonHashtable();
        foreach (DictionaryEntry property in current)
        {
            if (!(property.Key is string))
                continue;
            object oldValue = previous[property.Key];
            if (object.Equals(oldValue, property.Value) ||
                (oldValue is Array && property.Value is Array && Protocol.Serialize(oldValue).SequenceEqual(Protocol.Serialize(property.Value))))
                continue;
            changes[property.Key] = property.Value;
        }
        foreach (DictionaryEntry property in previous)
        {
            if (property.Key is string && property.Value != null && !current.ContainsKey(property.Key))
                changes[property.Key] = null;
        }
        return changes;
    }

    internal RoomOptions ToRoomOptions()
    {
        RoomOptions options = new RoomOptions();
        options.MaxPlayers = (byte)MaxPlayers;
        options.IsVisible = IsVisible;
        options.IsOpen = IsOpen;
        options.PublishUserId = true;
        options.CustomRoomProperties = (PhotonHashtable)Protocol.Deserialize(Properties);
        options.CustomRoomPropertiesForLobby = (string[])Protocol.Deserialize(LobbyProperties);
        return options;
    }
}

internal static class LanPatchState
{
    internal static bool JoiningRoom;

    internal static LanRoomState JoinRoomState;

    // The host keeps the last table it delivered so a publish can send only the
    // keys that changed instead of the whole blueprint and prison JSON.
    private static PhotonHashtable _published;
    private static int _serial;

    internal static void PublishRoom()
    {
        if (!LanModPlugin.LanActive || !LanModPlugin.Session.IsHost || !LanModPlugin.GameRoomReady)
            return;
        LanRoomState state = LanRoomState.Capture();
        if (state == null)
            return;
        state.Serial = _serial;
        LanModPlugin.Session.UpdateRoomSnapshot(state.ToBytes());
        PhotonHashtable delta = _published == null ? state.PropertyTable : LanRoomState.GetPropertyChanges(_published, state.PropertyTable);
        _published = state.PropertyTable;
        if (delta.Count != 0)
            LanModPlugin.Session.PublishRoomDelta(LanRoomState.SerializeDelta(state, delta));
    }

    // A new room is announced in full; later updates only carry changed keys.
    internal static void AnnounceRoom()
    {
        LanRoomState state = LanRoomState.Capture();
        if (state == null)
            return;
        _serial++;
        state.Serial = _serial;
        _published = state.PropertyTable;
        LanModPlugin.Session.PublishRoomState(state.ToBytes());
    }
}
[HarmonyPatch]
internal static class PhotonRaiseEventLanPatch
{
    private static MethodBase TargetMethod()
    {
        Type peerType = AccessTools.TypeByName("NetworkingPeer");
        return AccessTools.Method(peerType, "OpRaiseEvent", new Type[] { typeof(byte), typeof(object), typeof(bool), typeof(RaiseEventOptions) });
    }

    private static bool Prefix(byte eventCode, object customEventContent, bool sendReliable, RaiseEventOptions raiseEventOptions, ref bool __result)
    {
        if (!LanModPlugin.LanActive || !LanModPlugin.GameRoomReady || !PhotonNetwork.offlineMode)
            return true;

        byte[] payload = customEventContent == null ? new byte[0] : Protocol.Serialize(customEventContent);
        LanGameEvent gameEvent = new LanGameEvent();
        gameEvent.EventCode = eventCode;
        gameEvent.Payload = payload;
        gameEvent.Reliable = sendReliable;
        if (raiseEventOptions != null)
        {
            gameEvent.Receivers = (byte)raiseEventOptions.Receivers;
            gameEvent.Channel = raiseEventOptions.SequenceChannel;
            gameEvent.InterestGroup = raiseEventOptions.InterestGroup;
            gameEvent.CachingOption = (byte)raiseEventOptions.CachingOption;
            gameEvent.TargetActors = raiseEventOptions.TargetActors;
        }
        LanModPlugin.Session.SendGameEvent(gameEvent);
        __result = true;
        return false;
    }
}

[HarmonyPatch]
internal static class ChangeLocalIdLanPatch
{
    private static MethodBase TargetMethod()
    {
        Type peerType = AccessTools.TypeByName("NetworkingPeer");
        return AccessTools.Method(peerType, "ChangeLocalID", new Type[] { typeof(int) });
    }

    private static void Prefix(ref int newID)
    {
        if (LanPatchState.JoiningRoom && LanModPlugin.LanActive && LanModPlugin.Session != null &&
            !LanModPlugin.Session.IsHost && newID == 1)
            newID = LanModPlugin.Session.LocalActorId;
    }

    private static void Postfix()
    {
        if (!LanPatchState.JoiningRoom || !LanModPlugin.LanActive || LanModPlugin.Session == null || LanModPlugin.Session.IsHost)
            return;
        LanModPlugin.Instance.ConfigureLocalActor(LanModPlugin.Session.LocalActorId);
        foreach (LanPeerInfo peer in LanModPlugin.Session.GetPeersSnapshot())
            LanModPlugin.AddPeer(peer, notify: false);
        LanPatchState.JoiningRoom = false;
    }
}

[HarmonyPatch(typeof(PhotonNetwork), "ServerTimestamp", MethodType.Getter)]
internal static class PhotonServerTimestampLanPatch
{
    private static bool Prefix(ref int __result)
    {
        if (!LanModPlugin.LanActive || !LanModPlugin.GameRoomReady || !PhotonNetwork.offlineMode)
            return true;
        __result = LanModPlugin.Session.ServerTimestamp;
        return false;
    }
}

[HarmonyPatch]
internal static class PhotonMasterClientLanPatch
{
    private static MethodBase TargetMethod()
    {
        return AccessTools.PropertyGetter(typeof(PhotonNetwork), "isMasterClient");
    }

    private static bool Prefix(ref bool __result)
    {
        if (!LanModPlugin.LanActive || !PhotonNetwork.offlineMode)
            return true;
        __result = LanModPlugin.Session.LocalActorId == 1;
        return false;
    }
}

[HarmonyPatch]
internal static class PhotonMasterClientPlayerLanPatch
{
    private static MethodBase TargetMethod()
    {
        return AccessTools.PropertyGetter(typeof(PhotonNetwork), "masterClient");
    }

    private static bool Prefix(ref PhotonPlayer __result)
    {
        if (!LanModPlugin.LanActive || !PhotonNetwork.offlineMode)
            return true;
        object networkPeer = AccessTools.Field(typeof(PhotonNetwork), "networkingPeer").GetValue(null);
        __result = (PhotonPlayer)AccessTools.Method(networkPeer.GetType(), "GetPlayerWithId", new Type[] { typeof(int) }).Invoke(networkPeer, new object[] { 1 });
        return false;
    }
}

[HarmonyPatch]
internal static class NetworkingPeerMasterClientLanPatch
{
    private static MethodBase TargetMethod()
    {
        return AccessTools.PropertyGetter(AccessTools.TypeByName("NetworkingPeer"), "mMasterClientId");
    }

    private static bool Prefix(ref int __result)
    {
        if (!LanModPlugin.LanActive || !LanModPlugin.GameRoomReady || !PhotonNetwork.offlineMode)
            return true;
        __result = 1;
        return false;
    }
}

[HarmonyPatch(typeof(T17NetManager), "OfflineMode", MethodType.Getter)]
internal static class T17GameplayOfflineLanPatch
{
    private static void Postfix(ref bool __result)
    {
        if (LanModPlugin.LanActive && LanModPlugin.GameRoomReady)
            __result = false;
    }
}

[HarmonyPatch]
internal static class T17NetManagerUpdateStatusLanPatch
{
    private static MethodBase TargetMethod()
    {
        return AccessTools.Method(typeof(T17NetManager), "UpdateStatus");
    }

    private static void Postfix()
    {
        if (!LanModPlugin.LanActive || !PhotonNetwork.offlineMode)
            return;
        T17NetManager.NetOfflineMode = false;
        T17NetManager.NetOnlineMode = true;
        T17NetManager.IsMasterClient = LanModPlugin.Session.LocalActorId == 1;
        T17NetManager.MasterClientID = 1;
        T17NetManager.IsConnectedToGameServer = true;
        T17NetManager.IsConnectedToGameServerAndReady = true;
    }
}

[HarmonyPatch]
internal static class T17NetRoomManagerRoomTypeLanPatch
{
    private static MethodBase TargetMethod()
    {
        return AccessTools.PropertyGetter(typeof(T17NetRoomManager), "CurrentGameRoomType");
    }

    private static bool Prefix(ref T17NetRoomGameView.GameRoomType __result)
    {
        if (!LanModPlugin.LanActive || !PhotonNetwork.offlineMode)
            return true;
        Room room = PhotonNetwork.room;
        if (room == null)
            return true;
        __result = room.IsVisible ? T17NetRoomGameView.GameRoomType.Public : T17NetRoomGameView.GameRoomType.Private;
        return false;
    }
}

[HarmonyPatch]
internal static class PhotonCreateRoomLanPatch
{
    private static MethodBase TargetMethod()
    {
        return AccessTools.Method(typeof(PhotonNetwork), "CreateRoom", new Type[] { typeof(string), typeof(RoomOptions), typeof(TypedLobby), typeof(string[]) });
    }

    private static void Prefix(string roomName, ref RoomOptions roomOptions)
    {
        if (!LanModPlugin.LanActive || !LanModPlugin.Session.IsHost || !PhotonNetwork.offlineMode || roomName == "offline room")
            return;
        LanModPlugin.LogSource.LogInfo("CreateRoom requested: " + roomName + " (previous room " + (PhotonNetwork.room == null ? "none" : PhotonNetwork.room.Name) + ")");
        if (PhotonNetwork.room != null)
            PhotonNetwork.LeaveRoom();
        roomOptions = roomOptions ?? new RoomOptions();
        // Unlike the online join response, the offline Room constructor defaults this flag to false.
        PhotonHashtable roomProperties = new PhotonHashtable();
        roomProperties.Merge(roomOptions.CustomRoomProperties);
        roomProperties[GamePropertyKey.CleanupCacheOnLeave] = roomOptions.CleanupCacheOnLeave;
        roomOptions.CustomRoomProperties = roomProperties;
        LanModPlugin.GameRoomReady = true;
    }

    private static void Postfix(string roomName, bool __result)
    {
        if (!LanModPlugin.LanActive || !LanModPlugin.Session.IsHost || !PhotonNetwork.offlineMode || roomName == "offline room")
            return;
        if (!__result)
        {
            LanModPlugin.LogSource.LogInfo("CreateRoom returned false");
            LanModPlugin.GameRoomReady = false;
            return;
        }
        LanModPlugin.LogSource.LogInfo("CreateRoom returned true: " + (PhotonNetwork.room == null ? "no room" : PhotonNetwork.room.Name));
        if (LanModPlugin.Session.IsHost)
        {
            // A new room is a new level: old cache entries would replay stale view IDs.
            LanModPlugin.Session.ResetRoomCache();
            LanModPlugin.Session.TrimToCapacity(PhotonNetwork.room.MaxPlayers - 1);
            foreach (LanPeerInfo peer in LanModPlugin.Session.GetPeersSnapshot())
                LanModPlugin.AddPeer(peer, notify: true);
        }
        LanPatchState.AnnounceRoom();
    }
}

[HarmonyPatch]
internal static class PhotonJoinRoomLanPatch
{
    private static MethodBase TargetMethod()
    {
        return AccessTools.Method(typeof(PhotonNetwork), "JoinRoom", new Type[] { typeof(string), typeof(string[]) });
    }

    private static bool Prefix(string roomName, ref bool __result)
    {
        if (!LanModPlugin.LanActive || !PhotonNetwork.offlineMode)
            return true;
        if (LanModPlugin.Session == null || LanModPlugin.Session.IsHost)
            return true;
        LanRoomState room = LanPatchState.JoinRoomState;
        if (room == null || !String.Equals(room.Name, roomName, StringComparison.Ordinal))
            return true;
        // Leaving the old room makes the native agent join again; that nested call is
        // this same join and must not re-enter the room a second time.
        if (LanPatchState.JoiningRoom)
        {
            __result = true;
            return false;
        }
        LanPatchState.JoiningRoom = true;
        try
        {
            if (PhotonNetwork.room != null)
                PhotonNetwork.LeaveRoom();
            LanModPlugin.GameRoomReady = true;
            AccessTools.Method(typeof(PhotonNetwork), "EnterOfflineRoom", new Type[] { typeof(string), typeof(RoomOptions), typeof(bool) })
                .Invoke(null, new object[] { room.Name, room.ToRoomOptions(), false });
        }
        finally
        {
            LanPatchState.JoiningRoom = false;
        }
        __result = true;
        return false;
    }
}

[HarmonyPatch]
internal static class RoomSetCustomPropertiesLanPatch
{
    private static MethodBase TargetMethod()
    {
        return AccessTools.Method(typeof(Room), "SetCustomProperties", new Type[] { typeof(PhotonHashtable), typeof(PhotonHashtable), typeof(bool) });
    }

    private static void Postfix(PhotonHashtable propertiesToSet)
    {
        if (PhotonNetwork.offlineMode && propertiesToSet != null)
            LanPatchState.PublishRoom();
    }
}

[HarmonyPatch]
internal static class GameplayOnlineBranchLanPatch
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        Type peer = AccessTools.TypeByName("NetworkingPeer");
        yield return AccessTools.Method(peer, "RunViewUpdate");
        yield return AccessTools.Method(peer, "RPC");
        yield return AccessTools.Method(typeof(T17NetRoomGameView), "SignalToRoomEvent", new Type[] { typeof(T17NetConfig.NetEventTypes), typeof(object), typeof(bool) });
        yield return AccessTools.Method(typeof(T17NetRoomGameView), "SignalToRoomEvent", new Type[] { typeof(T17NetConfig.NetEventTypes), typeof(T17NetConfig.NetSequenceChannel), typeof(object), typeof(bool), typeof(bool) });
        yield return AccessTools.Method(typeof(T17NetRoomGameView), "SignalEventToPeers");
        yield return AccessTools.Method(typeof(CharacterNetEvents), "SendEvent");
    }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        MethodInfo offline = AccessTools.PropertyGetter(typeof(PhotonNetwork), "offlineMode");
        MethodInfo useOfflineBranch = AccessTools.Method(typeof(GameplayOnlineBranchLanPatch), "UseOfflineBranch");
        foreach (CodeInstruction instruction in instructions)
        {
            if (instruction.opcode == OpCodes.Call && offline.Equals(instruction.operand))
                instruction.operand = useOfflineBranch;
            yield return instruction;
        }
    }

    private static bool UseOfflineBranch()
    {
        return PhotonNetwork.offlineMode && !(LanModPlugin.LanActive && LanModPlugin.GameRoomReady);
    }
}

[HarmonyPatch]
internal static class GlobalStartEndLevelLanPatch
{
    private static MethodBase TargetMethod()
    {
        return AccessTools.Method(typeof(GlobalStart), "EndLevel", new Type[] { typeof(bool) });
    }

    // The host's level ends with its room; the guest stays in the old room until the
    // host announces the next one, so only the host clears readiness here.
    private static void Postfix()
    {
        if (LanModPlugin.LanActive && LanModPlugin.Session != null && LanModPlugin.Session.IsHost)
            LanModPlugin.GameRoomReady = false;
    }
}

[HarmonyPatch]
internal static class PhotonViewTickLanPatch
{
    private static readonly FieldInfo Peer = AccessTools.Field(typeof(PhotonNetwork), "networkingPeer");
    private static readonly MethodInfo RunViewUpdate = AccessTools.Method(Peer.FieldType, "RunViewUpdate");

    private static MethodBase TargetMethod()
    {
        return AccessTools.Method(AccessTools.TypeByName("PhotonHandler"), "Update");
    }

    private static void Postfix(ref int ___nextSendTickCountOnSerialize, int ___updateIntervalOnSerialize)
    {
        if (!LanModPlugin.LanActive || !LanModPlugin.GameRoomReady || !PhotonNetwork.offlineMode || !PhotonNetwork.isMessageQueueRunning)
            return;
        int now = (int)(Time.realtimeSinceStartup * 1000f);
        if (now <= ___nextSendTickCountOnSerialize)
            return;
        ___nextSendTickCountOnSerialize = now + ___updateIntervalOnSerialize;
        RunViewUpdate.Invoke(Peer.GetValue(null), null);
    }
}
