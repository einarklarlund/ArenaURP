using FishNet.Managing;
using FishNet.Transporting.CanoeWebRTC.Client;
using FishNet.Transporting.CanoeWebRTC.Server;
using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
#if !UNITY_WEBGL || UNITY_EDITOR
using Unity.WebRTC;
#endif
using UnityEngine;



namespace FishNet.Transporting.CanoeWebRTC
{

    [DisallowMultipleComponent]
    [AddComponentMenu("FishNet/Transport/CanoeWebRTC")]
    public class CanoeWebRTC : Transport
    {

#if !UNITY_WEBGL || UNITY_EDITOR
        public static ClientSocket _client = new ClientSocket();
        public static ServerSocket _server = new ServerSocket();

#else
    public static WebGLClientSocket _client = new WebGLClientSocket();
    public static WebGLServerSocket _server = new WebGLServerSocket();
#endif





        public override string GetConnectionAddress(int connectionId)
        {
            InstanceFinder.NetworkManager.LogWarning("Connection Address is not implemented.");
            return string.Empty;
        }



        /// <summary>RFC 8261 §5 safe SCTP-over-DTLS path MTU ceiling (avoids IPv4/IPv6 fragmentation).</summary>
        public const int Rfc8261SafeMaxMtu = 1200;

        /// <summary>RFC 8841 §6.2 default max-message-size when omitted from remote SDP.</summary>
        public const int Rfc8841DefaultReliableMaxMessageSize = 65536;

        public override int GetMTU(byte channel)
        {
            // Keep Unreliable payloads within RFC 8261 §5 (1200B minus 2-byte Packet length prefix).
            _MTU = Math.Min(MTU, Rfc8261SafeMaxMtu - sizeof(ushort));
            return _MTU;
        }



        public int MTU = 1180;
        public static int _MTU;


        public bool filterLocalConnections = false;
        public static bool _filterLocalConnections;

        public bool onlyAllowRelay = false;
        public static bool _onlyAllowRelay;

        public int maxIceRestarts = 2;
        public static int _maxIceRestarts;

        public int iceRestartDelayMs = 4000;
        public static int _iceRestartDelayMs;

        public List<ICEServer> iceServers = new List<ICEServer>();
        public static List<ICEServer> _iceServers;



        public override bool StartConnection(bool server)
        {
            _instance = this;
            _iceServers = iceServers;
            _filterLocalConnections = filterLocalConnections;
            _onlyAllowRelay = onlyAllowRelay;
            _maxIceRestarts = maxIceRestarts;
            _iceRestartDelayMs = iceRestartDelayMs;

            _operationTimeoutDurationMilliseconds = operationTimeoutDurationMilliseconds;
            _signalTimeoutDurationMilliseconds = signalTimeoutDurationMilliseconds;

            if (server)
            {
                InstanceFinder.NetworkManager.Log($"<color=#FFA500>[Server]</color> Starting");
                return _server.StartServer(this, GetMTU(0));
            }
            else if (_server.GetLocalConnectionState() == LocalConnectionState.Started)
            {
                InstanceFinder.NetworkManager.Log($"<color=#77DD77>[Client]</color> Starting as the host's own client, in memory");
                return StartLocalHostClient();
            }
            else
            {
                InstanceFinder.NetworkManager.Log($"<color=#77DD77>[Client]</color> Starting");
                return _client.StartClient(this, GetMTU(0));
            }
        }


        public override bool StopConnection(bool server)
        {

            if (server)
            {
                InstanceFinder.NetworkManager.Log($"<color=#FFA500>[Server]</color> Stopping");
                //The host's own client cannot outlive the server it lives in.
                StopLocalHostClient();
                return _server.StopServer();
            }
            else if (_localClientState != LocalConnectionState.Stopped)
            {
                InstanceFinder.NetworkManager.Log($"<color=#77DD77>[Client]</color> Stopping the host's own client");
                return StopLocalHostClient();
            }
            else
            {
                InstanceFinder.NetworkManager.Log($"<color=#77DD77>[Client]</color> Stopping");
                return _client.StopClient();
            }
        }

        public override bool StopConnection(int connectionId, bool immediately)
        {
            InstanceFinder.NetworkManager.Log($"<color=#FFA500>[Server]</color> Stopping client <b><i><color=#DDA0DD>{connectionId}</color></i></b>");
            if (connectionId == LocalHostConnectionID)
                return StopLocalHostClient();
            return _server.CloseConnection(connectionId);




        }


        public override LocalConnectionState GetConnectionState(bool server)
        {
            if (server)
            {
                return _server.GetLocalConnectionState();
            }
            else if (_localClientState != LocalConnectionState.Stopped)
            {
                return _localClientState;
            }
            else
            {
                return _client.GetLocalConnectionState();
            }
        }

        public override RemoteConnectionState GetConnectionState(int connectionId)
        {
            if (connectionId == LocalHostConnectionID)
                return _localClientState == LocalConnectionState.Started ? RemoteConnectionState.Started : RemoteConnectionState.Stopped;
            return _server.GetConnectionState(connectionId);
        }


        //The host's own client
        //
        //A host's client used to join its own room like any remote player: a full WebRTC handshake
        //through the signal server between two halves of the same page. That can only connect over a
        //LAN or loopback path, so it failed whenever Chrome could not resolve the page's own mDNS
        //(.local) name and the router did not hairpin the public address - the host's loading screen
        //then ended in "Could not connect". Now a client started while this transport's server runs
        //is the host's own and is wired to the server in memory, as Tugboat's host client is over
        //loopback; it never touches the signal server or WebRTC.

        /// <summary>
        /// The server-side connection id of the host's own client. Remote connections count up from 0
        /// and skip it; FishNet reserves <c>int.MaxValue</c> for its simulated client.
        /// </summary>
        public const int LocalHostConnectionID = int.MaxValue - 1;

        private static CanoeWebRTC _instance;
        private static LocalConnectionState _localClientState = LocalConnectionState.Stopped;
        //Starting is announced at once; Started on the next incoming iteration of each side, server
        //first, so the server knows the connection before the client sends on it.
        private static bool _localStartPendingOnServer, _localStartPendingOnClient;
        private static readonly Queue<(Channel channel, byte[] data)> _toLocalServer = new Queue<(Channel, byte[])>();
        private static readonly Queue<(Channel channel, byte[] data)> _toLocalClient = new Queue<(Channel, byte[])>();

        /// <summary>True while this peer's client is the host's own, connected in memory.</summary>
        public static bool IsLocalHostClient => _localClientState != LocalConnectionState.Stopped;

        private bool StartLocalHostClient()
        {
            if (_localClientState != LocalConnectionState.Stopped)
                return false;
            _toLocalServer.Clear();
            _toLocalClient.Clear();
            _localStartPendingOnServer = _localStartPendingOnClient = true;
            SetLocalClientState(LocalConnectionState.Starting);
            return true;
        }

        private bool StopLocalHostClient()
        {
            if (_localClientState == LocalConnectionState.Stopped)
                return false;
            bool serverKnewIt = !_localStartPendingOnServer;
            _localStartPendingOnServer = _localStartPendingOnClient = false;
            _toLocalServer.Clear();
            _toLocalClient.Clear();
            SetLocalClientState(LocalConnectionState.Stopping);
            SetLocalClientState(LocalConnectionState.Stopped);
            if (serverKnewIt && _server.GetLocalConnectionState() == LocalConnectionState.Started)
                HandleRemoteConnectionState(new RemoteConnectionStateArgs(RemoteConnectionState.Stopped, LocalHostConnectionID, Index));
            return true;
        }

        private void SetLocalClientState(LocalConnectionState state)
        {
            _localClientState = state;
            InstanceFinder.NetworkManager.Log($"<color=#77DD77>[Client]</color> Local connection state set to <b><i><color=#DDA0DD>{state}</color></i></b> (host's own client)");
            HandleClientConnectionState(new ClientConnectionStateArgs(state, Index));
        }

        private static ArraySegment<byte> Copy(ArraySegment<byte> segment, out byte[] bytes)
        {
            bytes = new byte[segment.Count];
            Buffer.BlockCopy(segment.Array, segment.Offset, bytes, 0, segment.Count);
            return new ArraySegment<byte>(bytes);
        }

        private void IterateLocalHostClient(bool server)
        {
            if (_localClientState == LocalConnectionState.Stopped)
                return;

            if (server)
            {
                if (_localStartPendingOnServer)
                {
                    _localStartPendingOnServer = false;
                    HandleRemoteConnectionState(new RemoteConnectionStateArgs(RemoteConnectionState.Started, LocalHostConnectionID, Index));
                }
                while (_localClientState != LocalConnectionState.Stopped && _toLocalServer.Count > 0)
                {
                    var (channel, data) = _toLocalServer.Dequeue();
                    HandleServerReceivedDataArgs(new ServerReceivedDataArgs(new ArraySegment<byte>(data), channel, LocalHostConnectionID, Index));
                }
            }
            else
            {
                if (_localStartPendingOnClient && !_localStartPendingOnServer)
                {
                    _localStartPendingOnClient = false;
                    SetLocalClientState(LocalConnectionState.Started);
                }
                while (_localClientState == LocalConnectionState.Started && _toLocalClient.Count > 0)
                {
                    var (channel, data) = _toLocalClient.Dequeue();
                    HandleClientReceivedDataArgs(new ClientReceivedDataArgs(new ArraySegment<byte>(data), channel, Index));
                }
            }
        }


        public override event Action<ClientReceivedDataArgs> OnClientReceivedData;
        public override void HandleClientReceivedDataArgs(ClientReceivedDataArgs receivedDataArgs)
        {
            OnClientReceivedData?.Invoke(receivedDataArgs);
        }

        public override void SendToServer(byte channelId, ArraySegment<byte> segment)
        {
            if (_localClientState != LocalConnectionState.Stopped)
            {
                if (_localClientState == LocalConnectionState.Started)
                {
                    Copy(segment, out byte[] bytes);
                    _toLocalServer.Enqueue(((Channel)channelId, bytes));
                }
                return;
            }

            _client.Send(0, channelId, segment);
        }


        public override event Action<ServerReceivedDataArgs> OnServerReceivedData;
        public override void HandleServerReceivedDataArgs(ServerReceivedDataArgs receivedDataArgs)
        {
            OnServerReceivedData?.Invoke(receivedDataArgs);
        }

        public override void SendToClient(byte channelId, ArraySegment<byte> segment, int connectionId)
        {
            if (connectionId == LocalHostConnectionID)
            {
                if (_localClientState == LocalConnectionState.Started || _localStartPendingOnClient)
                {
                    Copy(segment, out byte[] bytes);
                    _toLocalClient.Enqueue(((Channel)channelId, bytes));
                }
                return;
            }

            _server.Send(connectionId, channelId, segment);
        }




        public override event Action<ClientConnectionStateArgs> OnClientConnectionState;
        public override void HandleClientConnectionState(ClientConnectionStateArgs connectionStateArgs)
        {
            if (connectionStateArgs.ConnectionState == LocalConnectionState.Started)
            {
                StopSignalTimeout(ClientConnectionID);
            }
            else if (connectionStateArgs.ConnectionState == LocalConnectionState.Stopped && !IsLocalHostClient)
            {
                StopSignalTimeout(ClientConnectionID);
                RaiseConnectionClosed(ClientConnectionID);
            }

            OnClientConnectionState?.Invoke(connectionStateArgs);
        }

        public override event Action<ServerConnectionStateArgs> OnServerConnectionState;
        public override void HandleServerConnectionState(ServerConnectionStateArgs connectionStateArgs)
        {
            OnServerConnectionState?.Invoke(connectionStateArgs);

        }

        public override event Action<RemoteConnectionStateArgs> OnRemoteConnectionState;
        public override void HandleRemoteConnectionState(RemoteConnectionStateArgs connectionStateArgs)
        {
            //The signal timeout is only cancelled once the remote connection actually *starts*.
            //Cancelling it earlier (on answer receipt) left a connection that negotiated but never
            //established alive forever - wrapper and RTCPeerConnection both (ADR 0012).
            if (connectionStateArgs.ConnectionState == RemoteConnectionState.Started)
            {
                StopSignalTimeout(connectionStateArgs.ConnectionId);
            }
            else if (connectionStateArgs.ConnectionState == RemoteConnectionState.Stopped && connectionStateArgs.ConnectionId != LocalHostConnectionID)
            {
                StopSignalTimeout(connectionStateArgs.ConnectionId);
                RaiseConnectionClosed(connectionStateArgs.ConnectionId);
            }

            OnRemoteConnectionState?.Invoke(connectionStateArgs);

        }


        public override void IterateIncoming(bool server)
        {
            if (server)
            {
                _server.IterateIncoming();
            }
            else if (_localClientState == LocalConnectionState.Stopped)
            {
                _client.IterateIncoming();
            }
            IterateLocalHostClient(server);
        }

        public override void IterateOutgoing(bool server)
        {

            if (server)
            {
                _server.IterateOutgoing();
            }
            else
            {
                _client.IterateOutgoing();
            }
        }


        public override void Shutdown()
        {
            InstanceFinder.NetworkManager.Log("Shutting Down");
            if (_server.GetLocalConnectionState() != LocalConnectionState.Stopped)
                StopConnection(true);
            if (GetConnectionState(false) != LocalConnectionState.Stopped)
                StopConnection(false);
        }


        /// <summary>
        /// The connection id of a peer's own connection to its host — the single connection a
        /// client has, and never one of a host's remote clients. Distinct from
        /// <see cref="TrickledICE.NoConnectionId"/>, which happens to share its value but means
        /// "this wire form stamps no connection id".
        /// </summary>
        public const int ClientConnectionID = -1;

        public static int CreateNewRemoteConnection()
        {
            InstanceFinder.NetworkManager.Log($"<color=#FFA500>[Server]</color> Creating new remote connection");
            return _server.CreateConnection();
        }


        //Trickled ICE candidates
        //
        //The transport gathers and applies; the signalling layer addresses and relays. These three
        //members are the whole seam between them, and it only runs one way at compile time: the
        //transport raises an event it does not know who listens to, and exposes two entry points
        //the signal manager calls. SignalManager lives in Assembly-CSharp, which references this
        //assembly and cannot be referenced back.

        /// <summary>
        /// Raised as each local ICE candidate is gathered, and once more with
        /// <see cref="TrickledICE.EndOfCandidates"/> when gathering completes.
        /// <c>connectionId</c> is <see cref="ClientConnectionID"/> for the local client's connection
        /// to its host, and the server-side connection id otherwise — which is also what selects
        /// the trickle direction.
        /// </summary>
        public static Action<int, string> OnLocalIceCandidate;

        internal static void RaiseLocalIceCandidate(int connectionId, string candidate)
        {
            OnLocalIceCandidate?.Invoke(connectionId, candidate);
        }

        /// <summary>
        /// Raised on the host when a remote peer connection requests an RFC 8445 §9.1.1.1 ICE
        /// restart (stalled in checking/disconnected or hit failed while restart budget remains).
        /// </summary>
        public static Action<int> OnIceRestartRequested;

        internal static void RaiseIceRestartRequested(int connectionId)
        {
            OnIceRestartRequested?.Invoke(connectionId);
        }

        /// <summary>
        /// Raised on the client when its peer connection hits ICE/connection failure and asks the
        /// host (via signal opcode 0x0B) to initiate an RFC 8445 §9.1.1.1 ICE restart.
        /// </summary>
        public static Action OnClientIceRestartRequested;

        internal static void RaiseClientIceRestartRequested()
        {
            OnClientIceRestartRequested?.Invoke();
        }

        /// <summary>
        /// Raised when a peer connection closes so the signalling layer can retire its trickle route.
        /// </summary>
        public static Action<int> OnConnectionClosed;

        internal static void RaiseConnectionClosed(int connectionId)
        {
            OnConnectionClosed?.Invoke(connectionId);
        }

        /// <summary>
        /// Sets the HTTPS endpoint where WebGL peer connections POST diagnostic snapshots on
        /// failure or pre-connect teardown (independent of the signaling WebSocket).
        /// </summary>
        public static void SetTelemetryUrl(string url)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            WebGLWebRTC._SetTelemetryUrl(url ?? "");
#endif
        }

        /// <summary>
        /// Attaches the signaling session token to a peer connection so any diagnostic report it
        /// uploads can be correlated with the other peer and the signal-server trace.
        /// </summary>
        public static void SetDiagnosticSessionToken(int connectionId, string sessionToken)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            WebGLWebRTC._SetDiagnosticSessionToken(connectionId, sessionToken ?? "");
#endif
        }

        /// <summary>
        /// A candidate the host trickled to us. We are the client, so there is exactly one peer
        /// connection it can belong to and the connection id the server stamped is redundant.
        /// </summary>
        public static void AddRemoteCandidateToClient(string candidate)
        {
#if !UNITY_WEBGL || UNITY_EDITOR
            Connection connection = _client.connectionWithServer;

            if (connection == null)
            {
                InstanceFinder.NetworkManager.LogWarning($"<color=#77DD77>[Client]</color> Dropped a trickled ICE candidate: no connection to the host.");
                return;
            }

            connection.ReceiveRemoteCandidate(candidate);
#else
            //Same shape one language over: the jslib's Connection owns the queue and decides
            //whether this can be applied yet.
            WebGLWebRTC._AddRemoteCandidateToClient(candidate ?? TrickledICE.EndOfCandidates);
#endif
        }

        /// <summary>
        /// A candidate a client trickled to us. We are the host, so the connection id the server
        /// stamped picks which of our peer connections it belongs to.
        /// </summary>
        public static void AddRemoteCandidateToServer(int connectionId, string candidate)
        {
#if !UNITY_WEBGL || UNITY_EDITOR
            if (!_server.connections.TryGetValue(connectionId, out Connection connection))
            {
                //Routine, not alarming: a candidate can still be in flight when the attempt it
                //belongs to is torn down.
                InstanceFinder.NetworkManager.Log($"<color=#FFA500>[Server]</color> Dropped a trickled ICE candidate for unknown connection <b><i><color=#DDA0DD>{connectionId}</color></i></b>.");
                return;
            }

            connection.ReceiveRemoteCandidate(candidate);
#else
            //An unknown connection id is dropped inside the jslib, where the connection table lives.
            WebGLWebRTC._AddRemoteCandidateToServer(connectionId, candidate ?? TrickledICE.EndOfCandidates);
#endif
        }



        //Handle Signalling

        public static void SignalShutdown()
        {
            //The signal socket going down ends hosting, and the host's own client with it.
            _instance?.StopLocalHostClient();
            if (_server.GetLocalConnectionState() != LocalConnectionState.Stopped)
                _server.StopServer();
            if (_client.GetLocalConnectionState() != LocalConnectionState.Stopped)
                _client.StopClient();
        }


        public int operationTimeoutDurationMilliseconds = 2500; //this is the per operation timeout duration
        private static int _operationTimeoutDurationMilliseconds; //this is the per operation timeout duration

        //Handling timeout for signalling
        //ADR 0012: 39.5s matches RFC 8863's recommended PAC timer, so the app never declares a join
        //dead while the ICE agent is still legitimately allowed to be working. Keep the Boot-scene
        //serialized value in step with this default.
        public int signalTimeoutDurationMilliseconds = 39500; //this is the overall process timeout duration
        private static int _signalTimeoutDurationMilliseconds; 

        public static CancellationTokenSource clientCancellationTokenSource;
        public static Dictionary<int, CancellationTokenSource> remoteCancellationTokenSources = new Dictionary<int, CancellationTokenSource>();

        private static CancellationToken StartSignalTimeout(int connectionID)
        {
            InstanceFinder.NetworkManager.Log("Starting signal timeout");
            CancellationToken token;

            if (connectionID != ClientConnectionID)
            {
                CancellationTokenSource remoteClientCancellationTokenSources = new CancellationTokenSource();
                remoteCancellationTokenSources.Add(connectionID, remoteClientCancellationTokenSources);
                token = remoteClientCancellationTokenSources.Token;

                _ = SignalTimeoutAsync(connectionID, token);
            }
            else
            {
                clientCancellationTokenSource = new CancellationTokenSource();
                token = clientCancellationTokenSource.Token;
                _ = SignalTimeoutAsync(connectionID, token);

            }

            return token;
        }

        //this occurs once the connection is actually established -- the client cancels when its local
        //connection starts, the host when the remote connection starts. Idempotent: the timer may
        //already have been stopped (or never started) by the time the connection reports Started.
        private static void StopSignalTimeout(int connectionID)
        {
            if (connectionID != ClientConnectionID)
            {
                if (!remoteCancellationTokenSources.TryGetValue(connectionID, out CancellationTokenSource remoteSource))
                    return;

                remoteSource.Cancel();
                remoteSource.Dispose();
                remoteCancellationTokenSources.Remove(connectionID);
            }
            else
            {
                if (clientCancellationTokenSource == null)
                    return;

                clientCancellationTokenSource.Cancel();
                clientCancellationTokenSource.Dispose();
                clientCancellationTokenSource = null;
            }
        }

        private static async Task SignalTimeoutAsync(int connectionID, CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(_signalTimeoutDurationMilliseconds, cancellationToken);
                InstanceFinder.NetworkManager.LogWarning("Signal timeout occured! - consider extending the timeout duration");

                if (connectionID != ClientConnectionID)
                {
                    remoteCancellationTokenSources[connectionID].Cancel();

                    await Task.Delay(_operationTimeoutDurationMilliseconds + 100); //allow the operation to have time or to timeout on its own

                    if (remoteCancellationTokenSources.ContainsKey(connectionID))
                    {
                        HandleSignalTimeout(connectionID);
                    }

                }
                else
                {
                    clientCancellationTokenSource.Cancel();

                    await Task.Delay(_operationTimeoutDurationMilliseconds + 100);

                    if (clientCancellationTokenSource != null)
                    {
                        HandleSignalTimeout(ClientConnectionID);
                    }
                }
            }
            catch (TaskCanceledException)
            {
                //timeout cancelled -- connection successful
                InstanceFinder.NetworkManager.Log("Signal timeout was canceled since connection was successful!");
            }
        }

        //this occurs if it times out - needs to be handled by the server on offer creation up until handle recevied answer at which point we consider a success in the signalling (before the handling but after receiving)
        private static void HandleSignalTimeout(int connectionID)
        {
            if (connectionID != ClientConnectionID)
            {
                if (remoteCancellationTokenSources.TryGetValue(connectionID, out CancellationTokenSource remoteSource))
                {
                    remoteSource.Dispose();
                    remoteCancellationTokenSources.Remove(connectionID);
                }

                _server.CloseConnection(connectionID);
            }
            else
            {
                clientCancellationTokenSource?.Dispose();
                clientCancellationTokenSource = null;
                _client.StopClient();
            }
        }

        /// <summary>
        /// Make sure a description advertises that this peer will trickle (RFC 8839 §5.4), so the
        /// far side treats the candidate-less SDP as the start of gathering rather than the end of
        /// it. Handles multi-token <c>a=ice-options:</c> lines without duplicating the attribute.
        /// </summary>
        private static string EnsureTrickleIceOption(string sdp)
        {
            const string attribute = "a=ice-options:trickle\r\n";

            if (string.IsNullOrEmpty(sdp))
                return sdp;

            Match existing = Regex.Match(sdp, @"^a=ice-options:([^\r\n]*)", RegexOptions.Multiline);
            if (existing.Success)
            {
                string[] tokens = existing.Groups[1].Value.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < tokens.Length; i++)
                {
                    if (string.Equals(tokens[i], "trickle", StringComparison.Ordinal))
                        return sdp;
                }

                string trimmed = existing.Groups[1].Value.Trim();
                string updated = string.IsNullOrEmpty(trimmed)
                    ? "a=ice-options:trickle"
                    : $"a=ice-options:{trimmed} trickle";
                return sdp.Substring(0, existing.Index) + updated + sdp.Substring(existing.Index + existing.Length);
            }

            //Session-level attributes follow the timing line, so insert directly after the first
            //"t=". If the description is not shaped the way SDP requires, leave it well alone.
            int timing = sdp.IndexOf("\r\nt=", StringComparison.Ordinal);
            if (timing < 0)
                return sdp;

            int endOfTiming = sdp.IndexOf("\r\n", timing + 2, StringComparison.Ordinal);
            if (endOfTiming < 0)
                return sdp;

            return sdp.Insert(endOfTiming + 2, attribute);
        }

        //Server

        //Create Offer For a client from the server (us). Set iceRestart=true for RFC 8445 §9.1.1.1 ICE restart.
        public static async Task<OfferAnswer> CreateOfferForClient(int connectionID, bool iceRestart = false)
        {

            if (_server.GetLocalConnectionState() != LocalConnectionState.Started)
            {
                return new OfferAnswer("", true, "Server not started");
            }

            // Keep any existing overall join timeout running across pre-connect ICE restarts so
            // restarts cannot stretch a dead join indefinitely; only start a new one on initial offer.
            CancellationToken token;
            if (iceRestart)
            {
                token = remoteCancellationTokenSources.TryGetValue(connectionID, out CancellationTokenSource existing)
                    ? existing.Token
                    : CancellationToken.None;
            }
            else
            {
                token = StartSignalTimeout(connectionID);
            }

            var timeoutTask = Task.Delay(_operationTimeoutDurationMilliseconds);

            Task<OfferAnswer> operationTask;

#if !UNITY_WEBGL || UNITY_EDITOR
            if (!_server.connections.TryGetValue(connectionID, out Connection connection))
            {
                return new OfferAnswer("", true, $"Unknown connection {connectionID}");
            }
            operationTask = CreateOfferAsync(connection, token, iceRestart);
#else
    TaskCompletionSource<OfferAnswer> offerCompletionSource = new TaskCompletionSource<OfferAnswer>();
    WebGLServerSocket.CreateOffer(connectionID, offerCompletionSource, iceRestart);
    operationTask = offerCompletionSource.Task;
#endif

            var completedTask = await Task.WhenAny(operationTask, timeoutTask);


            if (completedTask == operationTask)
            {
                if (token.IsCancellationRequested)
                {
                    HandleSignalTimeout(connectionID);
                    return new OfferAnswer("", true, "Operation was cancelled before starting");

                }
                return await operationTask;
            }
            else
            {
                _server.CloseConnection(connectionID);
                InstanceFinder.NetworkManager.LogError("Timeout occurred while creating offer.");
                return new OfferAnswer("", true, "Timeout occurred while creating offer");
            }
        }


#if !UNITY_WEBGL || UNITY_EDITOR
        private static async Task<OfferAnswer> CreateOfferAsync(Connection clientConnection, CancellationToken token, bool iceRestart)
        {

            if (token.IsCancellationRequested)
            {
                InstanceFinder.NetworkManager.Log("Operation was cancelled before starting.");
                return new OfferAnswer("", true, "Operation was cancelled");
            }

            if (iceRestart)
            {
                clientConnection.PrepareForIceRestartOffer();
            }

            RTCOfferAnswerOptions offerOptions = new RTCOfferAnswerOptions { iceRestart = iceRestart };
            RTCSessionDescriptionAsyncOperation offerOp = iceRestart
                ? clientConnection.localConnection.CreateOffer(ref offerOptions)
                : clientConnection.localConnection.CreateOffer();

            await WaitUntilOperationIsDone(offerOp);

            if (token.IsCancellationRequested)
            {
                InstanceFinder.NetworkManager.Log("Operation was cancelled after creating offer.");
                return new OfferAnswer("", true, "Operation was cancelled");
            }

            if (offerOp.IsError)
            {
                InstanceFinder.NetworkManager.LogError("Failed to create offer");
                return new OfferAnswer("", true, "Failed to create offer");

            }

            RTCSessionDescription desc = offerOp.Desc;


            var localDescOp = clientConnection.localConnection.SetLocalDescription(ref desc);

            await WaitUntilOperationIsDone(localDescOp);

            if (token.IsCancellationRequested)
            {
                InstanceFinder.NetworkManager.Log("Operation was cancelled after setting local description.");
                return new OfferAnswer("", true, "Operation was cancelled");
            }

            if (localDescOp.IsError)
            {
                InstanceFinder.NetworkManager.LogError("Failed to set local description");
                return new OfferAnswer("", true, "Failed to set local description");

            }

            //The offer goes out the instant the local description is set. Gathering has only just
            //begun and every candidate it produces is trickled separately, so there is nothing left
            //to wait for here - this is where the join's first multi-second stall used to be.
            return new OfferAnswer(EnsureTrickleIceOption(offerOp.Desc.sdp));

        }

        private static async Task WaitUntilOperationIsDone(RTCSessionDescriptionAsyncOperation operation)
        {
            while (!operation.IsDone)
            {
                await Task.Yield();
            }
        }

        private static async Task WaitUntilOperationIsDone(RTCSetSessionDescriptionAsyncOperation operation)
        {
            while (!operation.IsDone)
            {
                await Task.Yield();
            }
        }
#endif

        //Handle Response - Server
        // this has 0 callbacks both on webgl and on standalones maybe add
        public static async Task HandleAnswerFromClient(int connectionID, OfferAnswer answer)
        {
            if (_server.GetLocalConnectionState() != LocalConnectionState.Started)
            {
                return;
            }

            if (remoteCancellationTokenSources.ContainsKey(connectionID))
            {
                if (remoteCancellationTokenSources[connectionID].IsCancellationRequested)
                {
                    Debug.Log($"<color=#FFA500>[Server]</color> Ignoring answer from client due to timeout.");
                    StopSignalTimeout(connectionID); //make sure it gets removed - maybe ignore and allow to go through even past timeout since this only gets called if its been completed already
                    return;
                }
            }

            //The signal timeout deliberately keeps running past the answer: an answer only means the
            //two peers negotiated, not that they connected. It is cancelled in
            //HandleRemoteConnectionState once the connection reports Started (ADR 0012).

            var timeoutTask = Task.Delay(_operationTimeoutDurationMilliseconds);

#if !UNITY_WEBGL || UNITY_EDITOR
            Connection connection = _server.connections[connectionID];
            Task operationTask = ServerReceiveAnswerAsync(connection, answer);

            var completedTask = await Task.WhenAny(operationTask, timeoutTask);
            if (completedTask == operationTask)
            {

                await operationTask;

            }
            else
            {
                _server.CloseConnection(connectionID);
                InstanceFinder.NetworkManager.Log("Timeout occurred while handling response from client.");

            }

#else

    WebGLServerSocket.HandleResponse(connectionID, answer);
    return; // No async operation to await in WebGL case

#endif

        }


#if !UNITY_WEBGL || UNITY_EDITOR
        private static async Task ServerReceiveAnswerAsync(Connection remoteConnection, OfferAnswer answer)
        {

            RTCSessionDescription desc = new RTCSessionDescription
            {
                type = RTCSdpType.Answer,
                sdp = answer.sdp
            };

            var remoteDescOp = remoteConnection.localConnection.SetRemoteDescription(ref desc);

            await WaitUntilOperationIsDone(remoteDescOp);

            if (remoteDescOp.IsError)
            {
                InstanceFinder.NetworkManager.LogError("Failed to set remote description");
                return;
            }

            //The client will already have trickled candidates at us - it starts gathering as soon
            //as it sets its own local description, which is before we ever see this answer. They
            //were buffered because there was nothing to attach them to; now there is.
            remoteConnection.MarkIceRestartNegotiationFinished();
            remoteConnection.SetRemoteSdpMetadata(answer.sdp);
            remoteConnection.RemoteDescriptionSet();

        }


#endif

        //CLIENT
        //Create answer for server / Recieve offer from server (handles both initial offer and ICE restart renegotiation)
        public static async Task<OfferAnswer> CreateAnswerForServer(OfferAnswer offer)
        {
            LocalConnectionState clientState = _client.GetLocalConnectionState();
            if (clientState != LocalConnectionState.Starting && clientState != LocalConnectionState.Started)
            {
                return new OfferAnswer("", true, "Client not started");
            }

            // Start the overall join timeout once during initial join; reuse it across pre-connect
            // ICE restarts and skip it for mid-match restarts on an already-Started connection.
            CancellationToken token;
            if (clientState == LocalConnectionState.Started)
            {
                token = CancellationToken.None;
            }
            else if (clientCancellationTokenSource != null)
            {
                token = clientCancellationTokenSource.Token;
            }
            else
            {
                token = StartSignalTimeout(ClientConnectionID);
            }


            var timeoutTask = Task.Delay(_operationTimeoutDurationMilliseconds);

            Task<OfferAnswer> operationTask;

#if !UNITY_WEBGL || UNITY_EDITOR
            Connection connection = _client.connectionWithServer;
            operationTask = CreateResponseAsync(connection, offer, token);
#else
        //Debug.Log("Received Offer from server1111");
        TaskCompletionSource<OfferAnswer> offerCompletionSource = new TaskCompletionSource<OfferAnswer>();
        WebGLClientSocket.ReceivedOffer(offer, offerCompletionSource);
        operationTask = offerCompletionSource.Task;
#endif

            // Wait for either the operation task or the timeout task to complete
            var completedTask = await Task.WhenAny(operationTask, timeoutTask);



            if (completedTask == operationTask)
            {
                if (token.IsCancellationRequested)
                {
                    HandleSignalTimeout(ClientConnectionID);
                    return new OfferAnswer("", true, "Signal timeout error");

                }

                // The main task completed within the timeout
                return await operationTask;
            }
            else
            {
                // Timeout occurred
                _client.StopClient();
                InstanceFinder.NetworkManager.LogError("Timeout occurred while creating answer for server.");
                return new OfferAnswer("", true, "Timeout occurred while creating offer");

            }
        }


#if !UNITY_WEBGL || UNITY_EDITOR
        private static async Task<OfferAnswer> CreateResponseAsync(Connection connection, OfferAnswer offer, CancellationToken token)
        {
            if (token.IsCancellationRequested)
            {
                InstanceFinder.NetworkManager.LogWarning("Operation was cancelled before starting.");
                return new OfferAnswer("", true, "Operation was cancelled before starting");
            }

            // Debug.Log("Received an Offer");

            RTCSessionDescription descOffer = new RTCSessionDescription
            {
                type = RTCSdpType.Offer,
                sdp = offer.sdp
            };

            connection.PrepareForRemoteOffer();

            // RFC 8829 §4.1.10 / RFC 3264 §4: politely roll back glare if a local offer is pending.
            if (connection.localConnection.SignalingState == RTCSignalingState.HaveLocalOffer)
            {
                RTCSessionDescription rollback = new RTCSessionDescription { type = RTCSdpType.Rollback, sdp = "" };
                var rollbackOp = connection.localConnection.SetLocalDescription(ref rollback);
                await WaitUntilOperationIsDone(rollbackOp);
                if (rollbackOp.IsError)
                {
                    InstanceFinder.NetworkManager.LogWarning("Failed to roll back glare offer before applying remote offer");
                    return new OfferAnswer("", true, "Failed to roll back glare offer");
                }
            }

            var remoteDescOp = connection.localConnection.SetRemoteDescription(ref descOffer);

            await WaitUntilOperationIsDone(remoteDescOp);

            if (token.IsCancellationRequested)
            {
                InstanceFinder.NetworkManager.LogWarning("Operation was cancelled after setting remote description.");
                return new OfferAnswer("", true, "Operation was cancelled after setting remote description");
            }

            if (remoteDescOp.IsError)
            {
                InstanceFinder.NetworkManager.LogWarning("Failed to set remote description");
                return new OfferAnswer("", true, "Failed to set remote description");
            }

            //The host began gathering the moment it set its own local description, so its first
            //candidates can beat its offer's arrival here. Release them now that there is a remote
            //description to attach them to; from here the queue passes everything straight through.
            connection.SetRemoteSdpMetadata(offer.sdp);
            connection.RemoteDescriptionSet();

            RTCSessionDescriptionAsyncOperation answerOp = connection.localConnection.CreateAnswer();

            await WaitUntilOperationIsDone(answerOp);

            if (token.IsCancellationRequested)
            {
                InstanceFinder.NetworkManager.LogWarning("Operation was cancelled after creating answer.");
                return new OfferAnswer("", true, "Operation was cancelled after creating answer");
            }

            if (answerOp.IsError)
            {
                InstanceFinder.NetworkManager.LogWarning("Failed to create answer");
                return new OfferAnswer("", true, "Failed to create answer");
            }

            RTCSessionDescription descAnswer = answerOp.Desc;

            var localDescOp = connection.localConnection.SetLocalDescription(ref descAnswer);

            await WaitUntilOperationIsDone(localDescOp);

            if (token.IsCancellationRequested)
            {
                InstanceFinder.NetworkManager.Log("Operation was cancelled after setting local description.");
                return new OfferAnswer("", true, "Operation was cancelled after setting local description");
            }

            if (localDescOp.IsError)
            {
                InstanceFinder.NetworkManager.LogError("Failed to set local description");
                return new OfferAnswer("", true, "Failed to set local description");
            }

            //The answer goes out the instant the local description is set - the second of the two
            //multi-second stalls the join used to sit through. Our own candidates follow as they
            //are gathered.
            return new OfferAnswer(EnsureTrickleIceOption(answerOp.Desc.sdp));
        }

#endif



        public void OnApplicationQuit()
        {
            Shutdown();
        }

    }
}