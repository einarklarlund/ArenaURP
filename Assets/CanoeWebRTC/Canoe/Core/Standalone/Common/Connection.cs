#if !UNITY_WEBGL || UNITY_EDITOR
using FishNet.Managing;
using FishNet.Transporting.CanoeWebRTC.Client;
using FishNet.Transporting.CanoeWebRTC.Server;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Unity.WebRTC;
using UnityEngine;
using UnityEngine.Profiling;

namespace FishNet.Transporting.CanoeWebRTC
{
    public class Connection
    {

        public int ConnectionID = -1;

        public bool closing = false;

        public RTCPeerConnection localConnection;

        RTCDataChannel reliableDataChannel;
        RTCDataChannel unreliableDataChannel;

        //purely for keeping alive...
        RTCDataChannel REMOTE_reliableDataChannel;
        RTCDataChannel REMOTE_unreliableDataChannel;


        /// <summary>
        /// Candidates the remote peer trickled in, held until this connection has a remote
        /// description to attach them to. The <b>wrapper owns the queue</b> (ADR 0011) — the
        /// signalling layer routes candidates here and never inspects negotiation state.
        /// </summary>
        public readonly InboundCandidateQueue inboundCandidates = new InboundCandidateQueue();

        /// <summary>Guards the end-of-candidates marker so it is emitted once per ICE generation.</summary>
        private bool _endOfCandidatesEmitted;
        private bool _hasHandledOffer;
        private bool _everConnected;
        private bool _channelsReadyEmitted;
        private int _iceRestartCount;
        private bool _iceRestartInFlight;
        private bool _clientRestartRequested;
        private Timer _clientRestartGraceTimer;

        // RFC 8829 §5.2.1 (a=mid), RFC 8838 §10/§13 (ICE generation isolation),
        // and RFC 8841 §6.1-6.2 (a=max-message-size).
        private string _remoteMid = "0";
        private string _remoteUfrag;
        private string _previousRemoteUfrag;
        private int _remoteMaxMessageSize = CanoeWebRTC.Rfc8841DefaultReliableMaxMessageSize;
        private bool _renegotiating;
        private const ulong UnreliableMaxBufferedBytes = 64 * 1024;
        private const ulong ReliableHighWaterBytes = 256 * 1024;

        public ClientSocket _clientSocket;
        public ServerSocket _serverSocket;


        public int currentRemoteChannels = 0;

        public string debugHeader = "";
        public Connection(ClientSocket clientSocket, ServerSocket serverSocket, int connectionID = -1)
        {
            if (connectionID == -1)
            {
                //Debug.Log("New Local Client Created");
                debugHeader = "<color=#77DD77>[Client]</color>";
            }
            else
            {
                //Debug.Log("New Remote Client Created");
                debugHeader = "<color=#FFA500>[Server]</color>";

            }

            _clientSocket = clientSocket;
            _serverSocket = serverSocket;
            ConnectionID = connectionID;

            var iceServers = new List<RTCIceServer>();
            foreach (ICEServer s in CanoeWebRTC._iceServers)
            {
                if (s.username == null || s.username == "")
                    iceServers.Add(new RTCIceServer
                    {
                        urls = new[] { s.url }
                    });
                else
                    iceServers.Add(new RTCIceServer
                    {
                        urls = new[] { s.url },
                        username = s.username,
                        credential = s.credential,
                        credentialType = RTCIceCredentialType.Password
                    });
            }

            var configuration = new RTCConfiguration
            {
                iceTransportPolicy = (CanoeWebRTC._onlyAllowRelay ? RTCIceTransportPolicy.Relay : RTCIceTransportPolicy.All),
                iceServers = iceServers.ToArray()
            };

            localConnection = new RTCPeerConnection();

            localConnection.SetConfiguration(ref configuration);

            // RFC 8831 §6.2 & RFC 8832 §4: two pre-negotiated bidirectional channels (id 0/1) eliminate
            // redundant unidirectional DCEP channels and avoid DCEP handshake RTT.
            unreliableDataChannel = localConnection.CreateDataChannel("Unreliable", new RTCDataChannelInit()
            {
                ordered = false,
                maxRetransmits = 0,
                negotiated = true,
                id = 0
            });

            reliableDataChannel = localConnection.CreateDataChannel("Reliable", new RTCDataChannelInit()
            {
                ordered = true,
                negotiated = true,
                id = 1
            });

            unreliableDataChannel.OnMessage = ReceiveUnreliableMessage;
            reliableDataChannel.OnMessage = ReceiveReliableMessage;
            unreliableDataChannel.OnOpen = TryNotifyChannelsOpen;
            reliableDataChannel.OnOpen = TryNotifyChannelsOpen;
            unreliableDataChannel.OnClose = () =>
            {
                InstanceFinder.NetworkManager.Log($"{debugHeader} Unreliable Channel Closed");
                if (!closing)
                    RemoteChannelsClosed();
            };
            reliableDataChannel.OnClose = () =>
            {
                InstanceFinder.NetworkManager.Log($"{debugHeader} Reliable Channel Closed");
                if (!closing)
                    RemoteChannelsClosed();
            };

            reliableDataChannel.OnError = (e) => HandleChannelError("Local Reliable", e);
            unreliableDataChannel.OnError = (e) => HandleChannelError("Local Unreliable", e);


            // Fallback handler if a peer ever opens a legacy DCEP channel.
            localConnection.OnDataChannel = (RTCDataChannel channel) =>
            {

                if (channel.Label == "Unreliable")
                {
                    InstanceFinder.NetworkManager.Log($"{debugHeader} Remote Unreliable Channel received");
                    REMOTE_unreliableDataChannel = channel;
                    channel.OnMessage = ReceiveUnreliableMessage;
                    channel.OnError = (e) => HandleChannelError("Remote Unreliable", e);

                    channel.OnOpen = TryNotifyChannelsOpen;
                    channel.OnClose = () =>
                    {
                        InstanceFinder.NetworkManager.Log($"{debugHeader} Remote Unreliable Channel Closed");
                        if (!closing)
                            RemoteChannelsClosed();
                    };
                }
                else
                {
                    InstanceFinder.NetworkManager.Log($"{debugHeader} Remote Reliable Channel received");
                    REMOTE_reliableDataChannel = channel;
                    channel.OnMessage = ReceiveReliableMessage;
                    channel.OnError = (e) => HandleChannelError("Remote Reliable", e);

                    channel.OnOpen = TryNotifyChannelsOpen;
                    channel.OnClose = () =>
                    {
                        InstanceFinder.NetworkManager.Log($"{debugHeader} Remote Reliable Channel Closed");
                        if (!closing)
                            RemoteChannelsClosed();
                    };
                }

                currentRemoteChannels++;
                TryNotifyChannelsOpen();
            };

            //Handle new ICE candidates generated locally. Each one is signalled the moment it
            //appears rather than collected into the offer/answer, which is what makes the join
            //fast: negotiation no longer waits on gathering.
            localConnection.OnIceCandidate = (RTCIceCandidate candidate) =>
            {
                //libwebrtc's other way of saying gathering is over.
                if (candidate == null)
                {
                    EmitEndOfCandidates();
                    return;
                }

                if (!ShouldTrickle(candidate))
                    return;

                string formatted = FormatOutboundCandidate(candidate);
                Debug.Log($"{debugHeader} New local ICE candidate: {formatted}");

                CanoeWebRTC.RaiseLocalIceCandidate(ConnectionID, formatted);
            };

            localConnection.OnIceGatheringStateChange = (RTCIceGatheringState state) =>
            {
                if (state == RTCIceGatheringState.Complete)
                    EmitEndOfCandidates();
            };

            localConnection.OnIceConnectionChange = (RTCIceConnectionState state) =>
            {
                InstanceFinder.NetworkManager.Log($"{debugHeader} ICE Connection State changed to: <b><i><color=#DDA0DD>{state}</color></i></b>");
                if (state == RTCIceConnectionState.Failed && !closing)
                {
                    if (ConnectionID != -1)
                        TryRequestIceRestart("ice_failed");
                    else
                        TryRequestClientIceRestart();
                }
            };

            localConnection.OnConnectionStateChange = (RTCPeerConnectionState state) =>
            {
                InstanceFinder.NetworkManager.Log($"{debugHeader} Peer Connection State changed to: <b><i><color=#DDA0DD>{state}</color></i></b>");

                if (state == RTCPeerConnectionState.Connected)
                {
                    _everConnected = true;
                    _iceRestartInFlight = false;
                    _iceRestartCount = 0;
                    _clientRestartRequested = false;
                    ClearClientRestartGraceTimer();
                }
                else if (state == RTCPeerConnectionState.Failed)
                {
                    if (!closing && ConnectionID != -1 && TryRequestIceRestart("connection_failed"))
                        return;

                    if (!closing && ConnectionID == -1 && TryRequestClientIceRestart())
                        return;

                    if (!closing)
                        RemoteChannelsClosed();
                }
            };


        }


        /// <summary>
        /// Every data channel error ends the connection. The peer closing its end is one too: it
        /// aborts the SCTP association, and libwebrtc reports that on this end's channels as a
        /// "User-Initiated Abort". That is how a graceful leave looks from here, not a fault.
        /// </summary>
        private void HandleChannelError(string channel, RTCError e)
        {
            string text = $"{debugHeader} {channel} Channel closed\nType:{e.errorType} Message:{e.message}";
            if (e.message != null && e.message.Contains("User-Initiated Abort"))
                InstanceFinder.NetworkManager.Log(text);
            else
                InstanceFinder.NetworkManager.LogError(text);

            if (!closing)
                RemoteChannelsClosed();
        }


        public bool TryRequestIceRestart(string reason)
        {
            if (closing || ConnectionID == -1 || localConnection == null)
                return false;
            if (CanoeWebRTC._maxIceRestarts <= 0 || _iceRestartCount >= CanoeWebRTC._maxIceRestarts || _iceRestartInFlight)
                return false;
            if (localConnection.SignalingState != RTCSignalingState.Stable)
                return false;

            _iceRestartCount++;
            _iceRestartInFlight = true;
            InstanceFinder.NetworkManager.Log($"{debugHeader} Requesting ICE restart #{_iceRestartCount} for connection {ConnectionID} ({reason}).");
            CanoeWebRTC.RaiseIceRestartRequested(ConnectionID);
            return true;
        }

        public void PrepareForIceRestartOffer()
        {
            _previousRemoteUfrag = _remoteUfrag;
            _renegotiating = true;
            _endOfCandidatesEmitted = false;
            inboundCandidates.Reset();
        }

        private void TryNotifyChannelsOpen()
        {
            if (closing || _channelsReadyEmitted)
                return;
            if (unreliableDataChannel != null && unreliableDataChannel.ReadyState == RTCDataChannelState.Open
                && reliableDataChannel != null && reliableDataChannel.ReadyState == RTCDataChannelState.Open)
            {
                _channelsReadyEmitted = true;
                RemoteChannelsOpened();
            }
        }

        private bool TryRequestClientIceRestart()
        {
            if (closing || ConnectionID != -1 || !_hasHandledOffer || _clientRestartRequested)
                return false;

            _clientRestartRequested = true;
            InstanceFinder.NetworkManager.Log($"{debugHeader} Connection failed; requesting host-initiated ICE restart and holding grace window.");
            CanoeWebRTC.RaiseClientIceRestartRequested();
            ClearClientRestartGraceTimer();
            _clientRestartGraceTimer = new Timer(_ =>
            {
                if (!closing && localConnection != null && localConnection.ConnectionState != RTCPeerConnectionState.Connected)
                    RemoteChannelsClosed();
            }, null, 8000, Timeout.Infinite);
            return true;
        }

        private void ClearClientRestartGraceTimer()
        {
            _clientRestartGraceTimer?.Dispose();
            _clientRestartGraceTimer = null;
        }

        public void PrepareForRemoteOffer()
        {
            bool isRenegotiation = _hasHandledOffer;
            _hasHandledOffer = true;
            _endOfCandidatesEmitted = false;
            _clientRestartRequested = false;
            ClearClientRestartGraceTimer();
            if (isRenegotiation)
            {
                _previousRemoteUfrag = _remoteUfrag;
                _renegotiating = true;
                inboundCandidates.Reset();
            }
        }

        public void SetRemoteSdpMetadata(string sdp)
        {
            _remoteMid = ExtractSdpMid(sdp);
            string ufrag = ExtractSdpUfrag(sdp);
            if (!string.IsNullOrEmpty(ufrag))
                _remoteUfrag = ufrag;
            _remoteMaxMessageSize = ExtractSdpMaxMessageSize(sdp);
        }

        public static int ExtractSdpMaxMessageSize(string sdp)
        {
            if (string.IsNullOrEmpty(sdp))
                return CanoeWebRTC.Rfc8841DefaultReliableMaxMessageSize;
            Match match = Regex.Match(sdp, @"^a=max-message-size:(\d+)", RegexOptions.Multiline);
            if (match.Success && int.TryParse(match.Groups[1].Value, out int parsed) && parsed >= 0)
                return parsed;
            return CanoeWebRTC.Rfc8841DefaultReliableMaxMessageSize;
        }

        [Serializable]
        private struct CandidateEnvelope
        {
            public string candidate;
            public string sdpMid;
            public int sdpMLineIndex;
        }

        private static string FormatOutboundCandidate(RTCIceCandidate candidate)
        {
            string line = candidate.Candidate ?? "";
            string ufrag = candidate.UserNameFragment;
            if (!string.IsNullOrEmpty(ufrag) && !Regex.IsMatch(line, @"\bufrag\s+\S+"))
                line = $"{line} ufrag {ufrag}";
            return JsonUtility.ToJson(new CandidateEnvelope
            {
                candidate = line,
                sdpMid = string.IsNullOrEmpty(candidate.SdpMid) ? "0" : candidate.SdpMid,
                sdpMLineIndex = candidate.SdpMLineIndex ?? 0
            });
        }

        private static void ParseInboundCandidate(string raw, out string candidateLine, out string sdpMid, out int? sdpMLineIndex)
        {
            candidateLine = raw ?? "";
            sdpMid = null;
            sdpMLineIndex = null;
            string trimmed = candidateLine.Trim();
            if (trimmed.Length == 0 || trimmed[0] != '{')
                return;

            try
            {
                CandidateEnvelope env = JsonUtility.FromJson<CandidateEnvelope>(trimmed);
                if (env.candidate != null)
                {
                    candidateLine = env.candidate;
                    if (!string.IsNullOrEmpty(env.sdpMid))
                        sdpMid = env.sdpMid;
                    sdpMLineIndex = env.sdpMLineIndex;
                }
            }
            catch
            {
                // Fall back to raw candidate line.
            }
        }

        private static string ExtractSdpMid(string sdp)
        {
            if (string.IsNullOrEmpty(sdp))
                return "0";
            Match match = Regex.Match(sdp, @"^a=mid:([^\r\n]+)", RegexOptions.Multiline);
            return match.Success ? match.Groups[1].Value.Trim() : "0";
        }

        private static string ExtractSdpUfrag(string sdp)
        {
            if (string.IsNullOrEmpty(sdp))
                return null;
            Match match = Regex.Match(sdp, @"^a=ice-ufrag:([^\r\n]+)", RegexOptions.Multiline);
            return match.Success ? match.Groups[1].Value.Trim() : null;
        }

        private static string ExtractCandidateUfrag(string candidate)
        {
            if (string.IsNullOrEmpty(candidate))
                return null;
            Match match = Regex.Match(candidate, @"\bufrag\s+(\S+)");
            return match.Success ? match.Groups[1].Value : null;
        }

        public void MarkIceRestartNegotiationFinished()
        {
            _iceRestartInFlight = false;
        }

        //ICE candidates - outbound

        /// <summary>
        /// The single emit/drop predicate for locally gathered candidates on this transport.
        /// <para>
        /// It replaces the SDP-string scrub that used to run over the bundled candidate array:
        /// under trickle there is no array to scrub, so the decision is made once, here, as each
        /// candidate appears. <c>filterLocalConnections</c> is an off-by-default diagnostic for
        /// forcing traffic off the LAN — it drops host candidates and anything whose address is
        /// not a literal IP (an mDNS <c>.local</c> name, say).
        /// </para>
        /// </summary>
        private static bool ShouldTrickle(RTCIceCandidate candidate)
        {
            //TCP candidates were never signalled by this transport and still are not.
            if (candidate.Protocol != RTCIceProtocol.Udp)
                return false;

            if (!CanoeWebRTC._filterLocalConnections)
                return true;

            if (candidate.Type == RTCIceCandidateType.Host)
                return false;

            return IsIPv4(candidate.Address) || IsIPv6(candidate.Address);
        }

        /// <summary>
        /// Tell the far side that gathering is done, so it can stop waiting on candidates that are
        /// never coming. Emitted <b>exactly once per connection</b>: libwebrtc signals completion
        /// both by a null candidate and by the gathering-state transition, either of which may fire
        /// (or fire more than once), and the wire form of the marker — an empty candidate — carries
        /// no way for a receiver to tell duplicates apart.
        /// </summary>
        private void EmitEndOfCandidates()
        {
            if (_endOfCandidatesEmitted)
                return;

            _endOfCandidatesEmitted = true;

            Debug.Log($"{debugHeader} ICE gathering complete; sending end-of-candidates.");

            CanoeWebRTC.RaiseLocalIceCandidate(ConnectionID, TrickledICE.EndOfCandidates);
        }


        //ICE candidates - inbound

        /// <summary>
        /// A candidate the remote peer trickled to us. Applied at once if this connection already
        /// has a remote description, otherwise buffered until it does (ADR 0011).
        /// </summary>
        public void ReceiveRemoteCandidate(string rawCandidate)
        {
            if (closing || localConnection == null)
                return;

            ParseInboundCandidate(rawCandidate, out string candLine, out _, out _);
            bool isEnd = InboundCandidateQueue.IsEndOfCandidates(candLine);
            string candUfrag = isEnd ? null : ExtractCandidateUfrag(candLine);

            if (_renegotiating)
            {
                if (isEnd)
                    return;
                if (!string.IsNullOrEmpty(_previousRemoteUfrag) && candUfrag == _previousRemoteUfrag)
                    return;
            }

            if (inboundCandidates.TryApplyNow(rawCandidate))
                ApplyRemoteCandidate(rawCandidate);
        }

        /// <summary>
        /// This connection's remote description is now set: apply everything that arrived early, in
        /// arrival order, and let later candidates through untouched. Idempotent.
        /// </summary>
        public void RemoteDescriptionSet()
        {
            _renegotiating = false;
            foreach (string candidate in inboundCandidates.Release())
                ApplyRemoteCandidate(candidate);
        }

        /// <summary>Hand one already-releasable candidate to the ICE agent.</summary>
        private void ApplyRemoteCandidate(string rawCandidate)
        {
            if (closing || localConnection == null)
                return;

            ParseInboundCandidate(rawCandidate, out string candLine, out string sdpMid, out int? sdpMLineIndex);

            if (InboundCandidateQueue.IsEndOfCandidates(candLine))
            {
                //Unity.WebRTC documents AddIceCandidate(null) as the end-of-candidates indicator
                //but dereferences its argument regardless, and RTCIceCandidate refuses to construct
                //from an empty candidate string - so on this transport there is no way to hand the
                //marker to the agent. It is purely an optimisation (ICE concludes on its own
                //either way), so it is logged and dropped rather than faked.
                InstanceFinder.NetworkManager.Log($"{debugHeader} Remote peer finished gathering.");
                return;
            }

            string candUfrag = ExtractCandidateUfrag(candLine);
            if (!string.IsNullOrEmpty(_remoteUfrag) && !string.IsNullOrEmpty(candUfrag) && candUfrag != _remoteUfrag)
                return;

            try
            {
                localConnection.AddIceCandidate(new RTCIceCandidate(new RTCIceCandidateInit
                {
                    candidate = candLine,
                    sdpMid = sdpMid ?? _remoteMid,
                    sdpMLineIndex = sdpMLineIndex ?? 0
                }));
            }
            catch (Exception e)
            {
                //A candidate we cannot parse costs us one path, not the connection.
                InstanceFinder.NetworkManager.LogWarning($"{debugHeader} Discarded an unusable remote ICE candidate: {e.Message}");
            }
        }

        private static bool IsIPv4(string address)
        {
            if (string.IsNullOrEmpty(address))
                return false;

            var octets = address.Split('.');
            return octets.Length == 4 && octets.All(octet => byte.TryParse(octet, out _));
        }

        private static bool IsIPv6(string address)
        {
            if (string.IsNullOrEmpty(address))
                return false;

            string addr = address;
            int zoneIdx = addr.IndexOf('%');
            if (zoneIdx >= 0)
                addr = addr.Substring(0, zoneIdx);

            int expectedMaxHextets = 8;
            if (addr.Contains('.'))
            {
                int lastColon = addr.LastIndexOf(':');
                if (lastColon < 0)
                    return false;
                string ipv4Tail = addr.Substring(lastColon + 1);
                if (!IsIPv4(ipv4Tail))
                    return false;
                addr = addr.Substring(0, lastColon);
                if (addr == "" || addr == ":")
                    addr += "::";
                expectedMaxHextets = 6;
            }

            int doubleColonCount = addr.Split(new[] { "::" }, StringSplitOptions.None).Length - 1;
            if (doubleColonCount > 1)
                return false;

            var partsList = addr.Split(':').Where(part => !string.IsNullOrEmpty(part)).ToList();
            if (!partsList.All(p => p.Length >= 1 && p.Length <= 4 && Regex.IsMatch(p, "^[0-9a-fA-F]+$")))
                return false;
            if (partsList.Count > expectedMaxHextets || (doubleColonCount == 0 && partsList.Count != expectedMaxHextets))
                return false;

            return true;
        }


        public void RemoteChannelsOpened()
        {

            if (ConnectionID != -1)
            {
                _serverSocket.UpdateRemoteConnectionState(RemoteConnectionState.Started, ConnectionID);
            }
            else
            {
                _clientSocket.UpdateLocalConnectionState(LocalConnectionState.Started);

            }

            //setup sending threads!

            Thread u = new Thread(() =>
            {
                sendThreadConfig sendThreadConfig = new sendThreadConfig(this, Channel.Unreliable);

                SendThread(sendThreadConfig);

            });
            unreliableSendThread = u;
            unreliableSendThread.IsBackground = true;
            unreliableSendThread.Name = $"UnreliableSendLoop {ConnectionID}";
            unreliableSendThread.Start();

            Thread r = new Thread(() =>
            {
                sendThreadConfig sendThreadConfig = new sendThreadConfig(this, Channel.Reliable);

                SendThread(sendThreadConfig);
            });
            reliableSendThread = r;
            reliableSendThread.IsBackground = true;
            reliableSendThread.Name = $"ReliableSendLoop {ConnectionID}";
            reliableSendThread.Start();

        }

        public void RemoteChannelsClosed()
        {
            closing = true;

            if (ConnectionID != -1)
            {
                //_serverSocket.UpdateRemoteConnectionState(somenewState, ConnectionID);
                _serverSocket.CloseConnection(ConnectionID);
            }
            else
            {
                _clientSocket.UpdateLocalConnectionState(LocalConnectionState.Stopped);
            }

        }

        //maybe split this so we are not doing an if check each time
        public void ReceiveUnreliableMessage(byte[] bytes)
        {
            //messages received here are from the other client
            //Debug.Log("Receiving a ureliable message");
            if (ConnectionID == -1)
            {
                _clientSocket._incoming.Enqueue(new Packet(0, bytes, (byte)Channel.Unreliable));

            }
            else
            {
                // RFC 8261 §5: Unreliable datagrams are bounded by the safe SCTP-over-DTLS path MTU.
                if (bytes.Length > CanoeWebRTC.Rfc8261SafeMaxMtu)
                {
                    _serverSocket.CloseConnection(ConnectionID);
                }
                else
                {
                    _serverSocket._incoming.Enqueue(new Packet(ConnectionID, bytes, (byte)Channel.Unreliable));
                }
            }

        }

        public void ReceiveReliableMessage(byte[] bytes)
        {
            //messages received here are from the other client


            if (ConnectionID == -1)
            {
                _clientSocket._incoming.Enqueue(new Packet(0, bytes, (byte)Channel.Reliable));

            }
            else
            {
                // RFC 8841 §6.2: Reliable SCTP messages may exceed unreliable MTU up to max-message-size.
                if (bytes.Length > CanoeWebRTC.Rfc8841DefaultReliableMaxMessageSize)
                {
                    _serverSocket.CloseConnection(ConnectionID);
                }
                else
                {
                    _serverSocket._incoming.Enqueue(new Packet(ConnectionID, bytes, (byte)Channel.Reliable));
                }
            }

        }

        //sending stuff
        public Thread unreliableSendThread;
        public Thread reliableSendThread;

        public ConcurrentQueue<byte[]> unreliableSends = new ConcurrentQueue<byte[]>();
        public ManualResetEventSlim unreliablePending = new ManualResetEventSlim(false);
        public ConcurrentQueue<byte[]> reliableSends = new ConcurrentQueue<byte[]>();
        public ManualResetEventSlim reliablePending = new ManualResetEventSlim(false);


        public struct sendThreadConfig
        {
            public readonly Channel channel;
            public readonly ConcurrentQueue<byte[]> sendQueue;
            public readonly ManualResetEventSlim sendPending;
            public readonly RTCDataChannel dataChannel;
            public readonly CommonSocket commonSocket;

            public sendThreadConfig(Connection connection, Channel channel)
            {
                this.channel = channel;
                sendQueue = channel == Channel.Unreliable ? connection.unreliableSends : connection.reliableSends;
                sendPending = channel == Channel.Unreliable ? connection.unreliablePending : connection.reliablePending;
                dataChannel = channel == Channel.Unreliable ? connection.unreliableDataChannel : connection.reliableDataChannel;
                commonSocket = connection.ConnectionID == -1 ? connection._clientSocket : connection._serverSocket;
            }

            public void Deconstruct(out Channel channel, out ConcurrentQueue<byte[]> sendQueue, out ManualResetEventSlim sendPending, out RTCDataChannel dataChannel, out CommonSocket commonSocket)
            {
                channel = this.channel;
                sendQueue = this.sendQueue;
                sendPending = this.sendPending;
                dataChannel = this.dataChannel;
                commonSocket = this.commonSocket;
            }
        }


        void SendThread(sendThreadConfig config)
        {

            Profiler.BeginThreadProfiling("WebRTCConnection", $"SendLoop {ConnectionID}");

            bool dispose = false;

            var (channel, sendQueue, sendPending, dataChannel, socket) = config;

            try
            {

                // Survive transient Disconnected/Connecting states during mid-match RFC 8445 ICE restarts.
                while (!closing && localConnection != null && localConnection.ConnectionState != RTCPeerConnectionState.Closed)
                {
                    // wait for message
                    sendPending.Wait();
                    sendPending.Reset();

                    if (dataChannel != null && dataChannel.ReadyState == RTCDataChannelState.Open)
                    {
                        while (sendQueue.TryDequeue(out byte[] data))
                        {
                            if (_remoteMaxMessageSize > 0 && data.Length > _remoteMaxMessageSize)
                            {
                                InstanceFinder.NetworkManager.LogWarning($"{debugHeader} Refused send of {data.Length}B exceeding RFC 8841 max-message-size ({_remoteMaxMessageSize}B).");
                                continue;
                            }
                            if (channel == Channel.Unreliable && dataChannel.BufferedAmount >= UnreliableMaxBufferedBytes)
                                continue;
                            while (channel == Channel.Reliable && !closing && dataChannel.ReadyState == RTCDataChannelState.Open && dataChannel.BufferedAmount >= ReliableHighWaterBytes)
                                Thread.Sleep(2);
                            if (closing || dataChannel.ReadyState != RTCDataChannelState.Open)
                                break;
                            dataChannel.Send(data);
                        }
                    }

                }

                if (dispose)
                {
                    Profiler.EndThreadProfiling();
                    InstanceFinder.NetworkManager.LogError("ERROR Closing connection due to exception");

                    if (!closing)
                        RemoteChannelsClosed();
                }


            }
            catch (ThreadInterruptedException)
            {
                dispose = true;
                //Debug.Log(e);
            }
            catch (ThreadAbortException)
            {
                dispose = true;
                //Debug.Log(e);
            }
            catch (Exception)
            {
                dispose = true;
                //Debug.Log(e);
            }
        }









        readonly object disposedLock = new object();
        bool hasDisposed = false;

        public void CloseAll()
        {

            if (hasDisposed) { return; }

            lock (disposedLock)
            {

                if (hasDisposed) { return; }
                hasDisposed = true;

                //Disposing the peer connection can still fire state callbacks; flagging closing here
                //keeps them from re-entering the teardown path for a connection already gone.
                closing = true;
                ClearClientRestartGraceTimer();

                unreliableSendThread?.Interrupt();
                reliableSendThread?.Interrupt();

                try
                {
                    localConnection?.Dispose();
                    localConnection = null;
                    reliableDataChannel?.Dispose();
                    reliableDataChannel = null;
                    unreliableDataChannel?.Dispose();
                    unreliableDataChannel = null;
                    REMOTE_reliableDataChannel?.Dispose();
                    REMOTE_reliableDataChannel = null;
                    REMOTE_unreliableDataChannel?.Dispose();
                    REMOTE_unreliableDataChannel = null;
                }
                catch (Exception e)
                {
                    Debug.LogException(e);
                }

                unreliablePending.Dispose();
                reliablePending.Dispose();

                while (unreliableSends.TryDequeue(out byte[] someData))
                {

                }
                while (reliableSends.TryDequeue(out byte[] someData))
                {

                }

            }
        }

    }
}
#endif