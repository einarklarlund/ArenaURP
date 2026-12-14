using FishNet;
using FishNet.Transporting;
using JamesFrowen.SimpleWeb;
using UnityEngine;

public class RoomManager : MonoBehaviour
{
    public static string CurrentRoom { get; private set; }
    public static RoomManager Instance { get; private set; }

    /// <summary>
    /// True between the local peer asking to join a room and that attempt resolving. Only while it
    /// is set does a stopped client mean the join <em>failed</em> rather than the player leaving.
    /// </summary>
    private bool joinInFlight;
#if UNITY_WEBGL && !UNITY_EDITOR
    [System.Runtime.InteropServices.DllImport("__Internal")]
    private static extern string Arena_GetLocationHash();

    private bool pendingAutoHost;
    private string pendingAutoJoinCode;
    private bool waitingForAutoJoinHash;
#endif

    private void Start()
    {
        SignalManager.OnRoomCreated += HandleRoomCreated;
        SignalManager.OnRoomJoined += HandleRoomJoined;
        InstanceFinder.ClientManager.OnClientConnectionState += PublishClientConnectionState;
        Instance = this;
#if UNITY_WEBGL && !UNITY_EDITOR
        InitWebGLAutoAction();
#endif
    }

    private void OnDestroy()
    {
        if (InstanceFinder.ServerManager != null)
            InstanceFinder.ServerManager.OnServerConnectionState -= HandleServerConnectionState;

        if (InstanceFinder.ClientManager != null)
        {
            InstanceFinder.ClientManager.OnClientConnectionState -= HandleClientConnectionState;
            InstanceFinder.ClientManager.OnClientConnectionState -= PublishClientConnectionState;
        }

        SignalManager.OnRoomCreated -= HandleRoomCreated;
        SignalManager.OnRoomJoined -= HandleRoomJoined;
        SignalManager.OnClientStateChanged -= HandleSignalClientState;
#if UNITY_WEBGL && !UNITY_EDITOR
        SignalManager.OnSignalConnected -= HandleSignalConnectedForAutoAction;
#endif
    }

#if UNITY_WEBGL && !UNITY_EDITOR
    private void InitWebGLAutoAction()
    {
        string url = Application.absoluteURL;
        pendingAutoHost = UrlQuery.GetFlag(url, "autoHost");
        if (!pendingAutoHost && UrlQuery.TryGet(url, "autoJoin", out string code) && !string.IsNullOrWhiteSpace(code))
        {
            string trimmed = code.Trim();
            if (string.Equals(trimmed, "wait", System.StringComparison.OrdinalIgnoreCase))
            {
                waitingForAutoJoinHash = true;
                return;
            }
            pendingAutoJoinCode = trimmed.ToUpperInvariant();
        }

        if (!pendingAutoHost && string.IsNullOrEmpty(pendingAutoJoinCode))
            return;

        if (SignalManager.IsSignalConnected)
            HandleSignalConnectedForAutoAction();
        else
            SignalManager.OnSignalConnected += HandleSignalConnectedForAutoAction;
    }

    private void Update()
    {
        if (!waitingForAutoJoinHash || !SignalManager.IsSignalConnected)
            return;

        string hash = Arena_GetLocationHash();
        if (UrlQuery.TryGetFragment(hash, "autoJoin", out string hashCode)
            && !string.IsNullOrWhiteSpace(hashCode))
        {
            waitingForAutoJoinHash = false;
            string code = hashCode.Trim().ToUpperInvariant();
            Debug.Log($"[RoomManager] Auto-joining room {code} from URL hash (#autoJoin=).");
            JoinRoom(code);
        }
    }

    private void HandleSignalConnectedForAutoAction()
    {
        SignalManager.OnSignalConnected -= HandleSignalConnectedForAutoAction;
        if (pendingAutoHost)
        {
            pendingAutoHost = false;
            Debug.Log("[RoomManager] Auto-hosting room from URL query (?autoHost=1).");
            CreateRoom();
        }
        else if (!string.IsNullOrEmpty(pendingAutoJoinCode))
        {
            string code = pendingAutoJoinCode;
            pendingAutoJoinCode = null;
            Debug.Log($"[RoomManager] Auto-joining room {code} from URL query (?autoJoin=).");
            JoinRoom(code);
        }
    }
#endif

    public void CreateRoom()
    {
        LocalUIEvents.OnHostInitiated?.Invoke();

        // SignalManager refuses to create a room until the server is started.
        InstanceFinder.ServerManager.OnServerConnectionState += HandleServerConnectionState;
        InstanceFinder.ServerManager.StartConnection();
    }

    public void JoinRoom(string roomCode)
    {
        LocalUIEvents.OnJoinInitiated?.Invoke();

        joinInFlight = true;

        // Connected and Failed are transport-level transitions, published from here because the
        // CanoeWebRTC assembly cannot see LocalUIEvents.
        InstanceFinder.ClientManager.OnClientConnectionState -= HandleClientConnectionState;
        InstanceFinder.ClientManager.OnClientConnectionState += HandleClientConnectionState;

        // A join that never reaches the signal server has nothing else to end it: the 39.5s signal
        // timeout only starts once an offer arrives.
        SignalManager.OnClientStateChanged -= HandleSignalClientState;
        SignalManager.OnClientStateChanged += HandleSignalClientState;

        SetCurrentRoom(roomCode);
        InstanceFinder.ClientManager.StartConnection();
        SignalManager.Instance.JoinRoom(roomCode);
    }

    /// <summary>
    /// Aborts an in-flight join and returns the local peer to the menu (ADR 0012). Stopping through
    /// FishNet runs the transport's own teardown, so a cancelled join leaves no half-open peer
    /// connection behind.
    /// </summary>
    public void CancelJoin()
    {
        StopNetworking();
        LocalUIEvents.OnJoinCancelled?.Invoke();
    }

    /// <summary>
    /// Leaves the match this peer is in. The stopped client takes the UI back to the menu and
    /// DefaultScene back to the offline scene; a host's leaving ends the match for everyone.
    /// </summary>
    public void Leave()
    {
        StopNetworking();
    }

    private void StopNetworking()
    {
        // Cleared first: the stop below is deliberate, not a failure, and must not report one.
        joinInFlight = false;
        // Read before the client stops, which clears it.
        bool inRoom = !string.IsNullOrEmpty(CurrentRoom);

        var transport = InstanceFinder.TransportManager != null
            ? InstanceFinder.TransportManager.Transport
            : null;

        // Client before server: DefaultScene loads the offline scene once the last of them stops,
        // and a client stopping after its server would queue that load a second time.
        if (transport != null && transport.GetConnectionState(false) != LocalConnectionState.Stopped)
            InstanceFinder.ClientManager.StopConnection();

        if (InstanceFinder.ServerManager != null)
        {
            // A host cancelling before its server came up would otherwise still create a room.
            InstanceFinder.ServerManager.OnServerConnectionState -= HandleServerConnectionState;

            if (transport != null && transport.GetConnectionState(true) != LocalConnectionState.Stopped)
            {
                InstanceFinder.ServerManager.StopConnection(true);
                // The signal server takes a room down only when its host's socket closes.
                if (inRoom && SignalManager.Instance != null)
                    SignalManager.Instance.Reconnect();
            }
        }

        SetCurrentRoom("");
    }

    /// <summary>
    /// Settled connection changes only. A join still in flight reports its outcome through
    /// <see cref="LocalUIEvents.OnJoinPhaseChanged"/> instead, and the transient Starting/Stopping
    /// states would otherwise read as a disconnect and pull the loading screen back to the menu.
    /// </summary>
    private void PublishClientConnectionState(ClientConnectionStateArgs args)
    {
        if (joinInFlight) return;

        if (args.ConnectionState == LocalConnectionState.Started)
            NetworkUIEvents.OnClientConnectionChanged?.Invoke(true);
        else if (args.ConnectionState == LocalConnectionState.Stopped)
        {
            // However the connection ended - leaving, or the host going away - this peer is in no room now.
            SetCurrentRoom("");
            NetworkUIEvents.OnClientConnectionChanged?.Invoke(false);
        }
    }

    private void HandleClientConnectionState(ClientConnectionStateArgs args)
    {
        if (!joinInFlight)
            return;

        if (args.ConnectionState == LocalConnectionState.Started)
        {
            joinInFlight = false;
            LocalUIEvents.OnJoinPhaseChanged?.Invoke(JoinPhase.Connected);
        }
        else if (args.ConnectionState == LocalConnectionState.Stopped)
        {
            joinInFlight = false;
            LocalUIEvents.OnJoinPhaseChanged?.Invoke(JoinPhase.Failed);
        }
    }

    /// <summary>
    /// The signal socket dropping mid-join kills the attempt: every remaining step of the handshake
    /// is relayed through it. Only <see cref="ClientState.NotConnected"/> is a verdict here -
    /// <c>StartSignalClient</c> announces <c>Connected</c> before it has connected, so that state
    /// says nothing about whether the server is actually reachable.
    /// </summary>
    private void HandleSignalClientState(ClientState state)
    {
        if (!joinInFlight || state != ClientState.NotConnected)
            return;

        joinInFlight = false;
        LocalUIEvents.OnJoinPhaseChanged?.Invoke(JoinPhase.Failed);
    }

    private void HandleServerConnectionState(ServerConnectionStateArgs args)
    {
        if (args.ConnectionState == LocalConnectionState.Started)
        {
            InstanceFinder.ServerManager.OnServerConnectionState -= HandleServerConnectionState;
            SignalManager.Instance.CreateRoom();
        }
    }

    /// <summary>
    /// The host's own client joins without the signal server: the transport connects a client
    /// started next to its running server in memory. Joining over WebRTC like a remote player needed
    /// the page to reach itself over the network, which failed when Chrome couldn't resolve its own
    /// mDNS name and the router didn't hairpin.
    /// </summary>
    private void HandleRoomCreated(string roomCode)
    {
        LocalUIEvents.OnJoinInitiated?.Invoke();
        joinInFlight = true;
        InstanceFinder.ClientManager.OnClientConnectionState -= HandleClientConnectionState;
        InstanceFinder.ClientManager.OnClientConnectionState += HandleClientConnectionState;
        SetCurrentRoom(roomCode);
        InstanceFinder.ClientManager.StartConnection();
    }

    private void HandleRoomJoined(bool succeeded)
    {
        if (!succeeded)
        {
            SetCurrentRoom("");
        }
    }

    private static void SetCurrentRoom(string room)
    {
        CurrentRoom = room;
        NetworkUIEvents.OnCurrentRoomChanged?.Invoke(room);
    }
}