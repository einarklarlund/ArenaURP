
const RemoteConnections = {};

const ClientConnection = null;

// Anonymous on purpose: Emscripten 4 (Unity 6.6) emits a `$Connection` class symbol as "class Connection" plus the
// source after the `class` keyword, so a named class comes out as `class Connection Connection {` and the whole
// framework.js fails to parse. The emitted name is still Connection, so Connection.isIPv4 etc. resolve.
const Connection = class {
   constructor() {
      this.closing = false;
      this.connectionID = -1;
      this.peerConnection = null;
      this.channelsOpened = 0;
      this.channelsReadyEmitted = false;
      this.local_unreliableDataChannel = null;
      this.local_reliableDataChannel = null;
      this.remote_unreliableDataChannel = null;
      this.remote_reliableDataChannel = null;

      // Trickle ICE state. Mirrors the standalone transport's Connection +
      // InboundCandidateQueue: candidates go out as they are gathered, inbound ones wait
      // here until this connection has a remote description to attach them to.
      this.inboundCandidates = [];
      this.endOfCandidatesBuffered = false;
      this.remoteDescriptionSet = false;
      this.endOfCandidatesEmitted = false;
      this.hasHandledOffer = false;

      // RFC 8829 §5.2.1 (a=mid), RFC 8838 §10/§13 (ICE generation isolation),
      // RFC 8841 §6.1-6.2 (a=max-message-size), and RFC 8863 (PAC remote EoC tracking).
      this.remoteMid = "0";
      this.remoteUfrag = null;
      this.previousRemoteUfrag = null;
      this.remoteMaxMessageSize = 65536;
      this.remoteEndOfCandidates = false;
      this.renegotiating = false;

      // RFC 8831 §6.6 reliable channel backpressure queue (FIFO).
      this.reliablePendingQueue = [];
      this.reliablePendingBytes = 0;

      // RFC 8829 §4.1.10 / RFC 3264 §4: serialize overlapping remote offers.
      this.offerQueue = Promise.resolve();

      // RFC 8445 §9.1.1.1 ICE restart state (host-initiated + client restart grace window).
      this.iceRestartCount = 0;
      this.iceRestartTimer = null;
      this.iceRestartInFlight = false;
      this.clientRestartGraceTimer = null;
      this.clientRestartRequested = false;

      // Always-on lightweight diagnostics ring buffer, flushed with getStats() on failure
      // or pre-connect teardown so host, client, and signal-server views correlate by sessionToken.
      this.diagStartedAt = (typeof performance !== "undefined" && performance.now) ? performance.now() : Date.now();
      this.diagStartedAtWallMs = Date.now();
      this.diagEvents = [];
      this.diagSessionToken = null;
      this.lastConnectingStats = null;
      this.statsPollTimer = null;
      this.everConnected = false;
      this.diagEmitted = false;
      Connection.fetchBuildInfoOnce();
    }

    static readQueryFlag(name) {
       if (typeof window === "undefined" || !window.location || !window.location.search) return null;
       try {
          const val = new URLSearchParams(window.location.search).get(name);
          if (val === null) return null;
          return val === "1" || val.toLowerCase() === "true";
       } catch (e) {
          return null;
       }
    }

    static fetchBuildInfoOnce() {
       if (Connection._buildInfoFetched) return;
       Connection._buildInfoFetched = true;
       Connection._buildInfo = null;
       if (typeof fetch !== "function") return;
       try {
          fetch("./build-info.json", { cache: "no-store" })
             .then(function (r) { return r.ok ? r.json() : null; })
             .then(function (info) { if (info) Connection._buildInfo = info; })
             .catch(function () {});
       } catch (e) {}
    }

    recordDiag(event, details) {
       if (this.diagEvents.length >= 150) return;
       const now = (typeof performance !== "undefined" && performance.now) ? performance.now() : Date.now();
       const entry = { t: Math.round(now - this.diagStartedAt), event: event };
       if (details) {
          for (const k in details) {
             if (details[k] !== undefined) entry[k] = details[k];
          }
       }
       this.diagEvents.push(entry);
    }

    static classifyAddress(address) {
       if (!address) return null;
       if (address.endsWith(".local")) return "mdns";
       if (address.indexOf(":") !== -1) return "ipv6";
       if (Connection.isIPv4(address)) return "ipv4";
       return "other";
    }

    static summarizeLocalCandidate(candidate, kept) {
       return {
          kept: kept,
          type: candidate.type || null,
          protocol: candidate.protocol || null,
          family: Connection.classifyAddress(candidate.address),
          port: candidate.port || null,
          relatedPort: candidate.relatedPort !== undefined ? candidate.relatedPort : null,
          foundation: candidate.foundation || null,
          url: candidate.url || null
       };
    }

    static summarizeCandidateLine(candidateStr) {
       if (Connection.isEndOfCandidates(candidateStr)) {
          return { endOfCandidates: true };
       }
       const parts = candidateStr.trim().split(/\s+/);
       const protocol = parts[2] ? parts[2].toLowerCase() : null;
       const address = parts[4] || null;
       const portNum = parts[5] ? Number(parts[5]) : NaN;
       const typIndex = parts.indexOf("typ");
       const type = (typIndex >= 0 && parts[typIndex + 1]) ? parts[typIndex + 1] : null;
       return {
          endOfCandidates: false,
          type: type,
          protocol: protocol,
          family: Connection.classifyAddress(address),
          port: isFinite(portNum) ? portNum : null
       };
    }

    static distillStats(report) {
       const out = {
          localCandidates: [],
          remoteCandidates: [],
          candidatePairs: [],
          transports: [],
          dataChannels: []
       };
       if (!report || typeof report.forEach !== "function") return out;

       report.forEach(function (s) {
          if (s.type === "local-candidate") {
             out.localCandidates.push({
                id: s.id,
                type: s.candidateType,
                protocol: s.protocol,
                relayProtocol: s.relayProtocol || null,
                address: s.address || s.ip || "",
                port: s.port,
                foundation: s.foundation || null,
                relatedAddress: s.relatedAddress || null,
                relatedPort: s.relatedPort !== undefined ? s.relatedPort : null,
                url: s.url || null,
                networkType: s.networkType || null
             });
          } else if (s.type === "remote-candidate") {
             out.remoteCandidates.push({
                id: s.id,
                type: s.candidateType,
                protocol: s.protocol,
                address: s.address || s.ip || "",
                port: s.port,
                foundation: s.foundation || null,
                relatedPort: s.relatedPort !== undefined ? s.relatedPort : null
             });
          } else if (s.type === "candidate-pair") {
             out.candidatePairs.push({
                id: s.id,
                localCandidateId: s.localCandidateId,
                remoteCandidateId: s.remoteCandidateId,
                state: s.state,
                nominated: !!s.nominated,
                writable: !!s.writable,
                requestsSent: s.requestsSent || 0,
                requestsReceived: s.requestsReceived || 0,
                responsesSent: s.responsesSent || 0,
                responsesReceived: s.responsesReceived || 0,
                bytesSent: s.bytesSent || 0,
                bytesReceived: s.bytesReceived || 0,
                currentRoundTripTime: s.currentRoundTripTime !== undefined ? s.currentRoundTripTime : null
             });
          } else if (s.type === "transport") {
             out.transports.push({
                id: s.id,
                iceRole: s.iceRole || null,
                iceState: s.iceState || null,
                dtlsRole: s.dtlsRole || null,
                dtlsState: s.dtlsState || null,
                selectedCandidatePairId: s.selectedCandidatePairId || null,
                bytesSent: s.bytesSent || 0,
                bytesReceived: s.bytesReceived || 0
             });
          } else if (s.type === "data-channel") {
             out.dataChannels.push({
                label: s.label,
                state: s.state,
                messagesSent: s.messagesSent || 0,
                messagesReceived: s.messagesReceived || 0
             });
          }
       });
       return out;
    }

    emitDiagnostics(jsonString) {
       if (!TelemetryUrl || typeof fetch !== "function") return;
       try {
          fetch(TelemetryUrl, {
             method: "POST",
             headers: { "Content-Type": "application/json" },
             body: jsonString,
             keepalive: true
          }).catch(function (err) {
             console.warn("[WebRTC Diag] Failed to upload report:", err);
          });
       } catch (e) {
          console.warn("[WebRTC Diag] Failed to initiate report upload:", e);
       }
    }

    snapshotConnectingStats() {
       const pc = this.peerConnection;
       if (!pc || typeof pc.getStats !== "function" || this.everConnected || this.diagEmitted) return;
       const self = this;
       try {
          pc.getStats().then(function (report) {
             if (self.everConnected || self.diagEmitted) return;
             const distilled = Connection.distillStats(report);
             if (distilled.candidatePairs.length > 0 || !self.lastConnectingStats) {
                self.lastConnectingStats = distilled;
             }
          }).catch(function () {});
       } catch (e) {}
    }

    startConnectingStatsPoll() {
       if (this.statsPollTimer !== null || this.everConnected || this.diagEmitted) return;
       const self = this;
       this.snapshotConnectingStats();
       this.statsPollTimer = setInterval(function () {
          if (self.everConnected || self.diagEmitted || self.closing) {
             self.stopConnectingStatsPoll();
             return;
          }
          self.snapshotConnectingStats();
       }, 3000);
    }

    stopConnectingStatsPoll() {
       if (this.statsPollTimer !== null) {
          clearInterval(this.statsPollTimer);
          this.statsPollTimer = null;
       }
    }

    clearIceRestartTimer() {
       if (this.iceRestartTimer !== null) {
          clearTimeout(this.iceRestartTimer);
          this.iceRestartTimer = null;
       }
    }

    clearClientRestartGraceTimer() {
       if (this.clientRestartGraceTimer !== null) {
          clearTimeout(this.clientRestartGraceTimer);
          this.clientRestartGraceTimer = null;
       }
    }

    scheduleIceRestart(reason) {
       if (this.closing || this.connectionID === -1) return;
       if (MaxIceRestarts <= 0 || this.iceRestartCount >= MaxIceRestarts || this.iceRestartInFlight) return;
       if (this.iceRestartTimer !== null) return;

       // RFC 8863 PAC: while remote candidates are still trickling during initial checking,
       // wait patiently (longer fallback cap) instead of aborting valid connectivity checks at 4s.
       // Once remote end-of-candidates arrives, re-arm with the normal IceRestartDelayMs.
       let delayMs = IceRestartDelayMs;
       if (reason === "checking_timeout" && !this.remoteEndOfCandidates) {
          delayMs = Math.max(IceRestartDelayMs * 3, 12000);
       }

       const self = this;
       this.iceRestartTimer = setTimeout(function () {
          self.iceRestartTimer = null;
          if (self.closing || !self.peerConnection) return;
          const iceState = self.peerConnection.iceConnectionState;
          if (iceState === "connected" || iceState === "completed" || iceState === "closed") return;
          self.triggerIceRestart(reason);
       }, delayMs);
    }

    triggerIceRestart(reason) {
       if (this.closing || this.connectionID === -1 || !this.peerConnection) return false;
       if (MaxIceRestarts <= 0 || this.iceRestartCount >= MaxIceRestarts || this.iceRestartInFlight) return false;
       if (this.peerConnection.signalingState !== "stable") return false;
       if (typeof IceRestartRequested_Server !== "function") return false;

       this.clearIceRestartTimer();
       this.iceRestartCount++;
       this.iceRestartInFlight = true;
       this.recordDiag("ice_restart_requested", { attempt: this.iceRestartCount, reason: reason });
       console.log(`SERVER -- Requesting ICE restart #${this.iceRestartCount} for connection ${this.connectionID} (${reason}).`);
       IceRestartRequested_Server(this.connectionID);
       return true;
    }

    static analyzeTurnFallback(stats, prePruneStats, onlyAllowRelay) {
       if (!stats) return null;

       const localById = {};
       const remoteById = {};
       const addCands = function (src) {
          if (!src) return;
          for (let i = 0; i < (src.localCandidates || []).length; i++) {
             localById[src.localCandidates[i].id] = src.localCandidates[i];
          }
          for (let i = 0; i < (src.remoteCandidates || []).length; i++) {
             remoteById[src.remoteCandidates[i].id] = src.remoteCandidates[i];
          }
       };
       addCands(prePruneStats);
       addCands(stats);

       const pairs = stats.candidatePairs || [];
       let selected = null;
       const selectedId = (stats.transports && stats.transports[0]) ? stats.transports[0].selectedCandidatePairId : null;
       if (selectedId) {
          for (let i = 0; i < pairs.length; i++) {
             if (pairs[i].id === selectedId) { selected = pairs[i]; break; }
          }
       }
       if (!selected) {
          for (let i = 0; i < pairs.length; i++) {
             if (pairs[i].nominated && pairs[i].state === "succeeded") { selected = pairs[i]; break; }
          }
       }
       if (!selected) {
          for (let i = 0; i < pairs.length; i++) {
             if (pairs[i].state === "succeeded") { selected = pairs[i]; break; }
          }
       }
       if (!selected) return null;

       const localCand = localById[selected.localCandidateId] || null;
       const remoteCand = remoteById[selected.remoteCandidateId] || null;
       const isRelay = (localCand && localCand.type === "relay") || (remoteCand && remoteCand.type === "relay");
       if (!isRelay) return null;

       const uniqueIpv4Srflx = function (candMap) {
          const ports = [];
          const addrs = [];
          for (const id in candMap) {
             const c = candMap[id];
             if (c && c.type === "srflx" && Connection.isIPv4(c.address)) {
                if (ports.indexOf(c.port) === -1) ports.push(c.port);
                if (addrs.indexOf(c.address) === -1) addrs.push(c.address);
             }
          }
          return { ports: ports, addrs: addrs };
       };

       const localSrflx = uniqueIpv4Srflx(localById);
       const remoteSrflx = uniqueIpv4Srflx(remoteById);
       let samePublicIpv4 = false;
       for (let i = 0; i < localSrflx.addrs.length; i++) {
          if (remoteSrflx.addrs.indexOf(localSrflx.addrs[i]) !== -1) {
             samePublicIpv4 = true;
             break;
          }
       }

       // Merge direct (non-relay) candidate pairs from prePruneStats + final stats so pruned attempts are preserved.
       const directById = {};
       const collectDirect = function (src) {
          if (!src || !src.candidatePairs) return;
          for (let i = 0; i < src.candidatePairs.length; i++) {
             const p = src.candidatePairs[i];
             const lc = localById[p.localCandidateId] || null;
             const rc = remoteById[p.remoteCandidateId] || null;
             if ((lc && lc.type === "relay") || (rc && rc.type === "relay")) continue;
             directById[p.id] = {
                id: p.id,
                localType: lc ? lc.type : null,
                localFamily: lc ? Connection.classifyAddress(lc.address) : null,
                remoteType: rc ? rc.type : null,
                remoteFamily: rc ? Connection.classifyAddress(rc.address) : null,
                state: p.state,
                requestsSent: p.requestsSent || 0,
                requestsReceived: p.requestsReceived || 0,
                responsesReceived: p.responsesReceived || 0
             };
          }
       };
       collectDirect(prePruneStats);
       collectDirect(stats);

       const directPairs = [];
       for (const id in directById) directPairs.push(directById[id]);

       const reasons = [];
       if (onlyAllowRelay) reasons.push("only_allow_relay_forced");
       if (localCand && (localCand.relayProtocol === "tcp" || localCand.relayProtocol === "tls")) {
          reasons.push("udp_blocked_to_turn");
       }
       if (localSrflx.ports.length >= 2) reasons.push("local_symmetric_nat");
       if (remoteSrflx.ports.length >= 2) reasons.push("remote_symmetric_nat");
       if (!onlyAllowRelay && localSrflx.ports.length === 0) reasons.push("no_local_srflx_gathered");
       if (samePublicIpv4) {
          const hostWorked = directPairs.some(function (p) { return p.localType === "host" && p.remoteType === "host" && p.responsesReceived > 0; });
          if (!hostWorked) reasons.push("same_lan_mdns_or_no_hairpin");
       }

       const hasOneWayDrop = directPairs.some(function (p) {
          return p.requestsSent > 0 && p.requestsReceived > 0 && p.responsesReceived === 0;
       });
       const hasNoInbound = directPairs.some(function (p) {
          return p.requestsSent > 0 && p.requestsReceived === 0 && p.responsesReceived === 0;
       });
       if (hasOneWayDrop) reasons.push("one_way_direct_udp_drop");
       else if (hasNoInbound && !samePublicIpv4) reasons.push("direct_hole_punch_failed");

       if (reasons.length === 0) reasons.push("relay_won_ice_race_or_unknown");

       return {
          selectedPairId: selected.id,
          localType: localCand ? localCand.type : null,
          localProtocol: localCand ? localCand.protocol : null,
          localRelayProtocol: localCand ? (localCand.relayProtocol || null) : null,
          remoteType: remoteCand ? remoteCand.type : null,
          remoteProtocol: remoteCand ? remoteCand.protocol : null,
          rttMs: (selected.currentRoundTripTime !== null && selected.currentRoundTripTime !== undefined)
             ? Math.round(selected.currentRoundTripTime * 1000) : null,
          localSrflxPorts: localSrflx.ports,
          remoteSrflxPorts: remoteSrflx.ports,
          samePublicIpv4: samePublicIpv4,
          directPairsAttempted: directPairs,
          likelyReasons: reasons
       };
    }

    buildDiagnosticPayload(outcome, statsObj, prePruneObj, extra) {
       const pc = this.peerConnection;
       const now = (typeof performance !== "undefined" && performance.now) ? performance.now() : Date.now();
       const payload = {
          sessionToken: this.diagSessionToken || null,
          role: this.connectionID === -1 ? "client" : "host",
          outcome: outcome,
          startedAt: new Date(this.diagStartedAtWallMs).toISOString(),
          startedAtMs: this.diagStartedAtWallMs,
          durationMs: Math.round(now - this.diagStartedAt),
          userAgent: typeof navigator !== "undefined" ? navigator.userAgent : null,
          build: Connection._buildInfo || null,
          filterLocalConnections: FilterLocalConnections === 1,
          onlyAllowRelay: OnlyAllowRelay === 1,
          iceServers: IceServers.map(function (s) { return s.urls; }),
          finalStates: pc ? {
             signalingState: pc.signalingState,
             iceGatheringState: pc.iceGatheringState,
             iceConnectionState: pc.iceConnectionState,
             connectionState: pc.connectionState
          } : null,
          events: this.diagEvents,
          stats: statsObj,
          prePruneStats: prePruneObj || null
       };
       if (extra) {
          for (const k in extra) {
             if (extra[k] !== undefined) payload[k] = extra[k];
          }
       }
       return payload;
    }

    publishDiagnosticPayload(payload) {
       if (typeof window !== "undefined") {
          window.__lastWebRTCDiag = payload;
          if (!window.copyLastWebRTCDiag) {
             window.copyLastWebRTCDiag = function () {
                const text = JSON.stringify(window.__lastWebRTCDiag, null, 2);
                if (navigator.clipboard && navigator.clipboard.writeText) {
                   return navigator.clipboard.writeText(text);
                }
                return text;
             };
          }
       }
       this.emitDiagnostics(JSON.stringify(payload));
    }

    checkAndEmitRelayDiagnostics() {
       const savedPrePrune = this.lastConnectingStats;
       this.lastConnectingStats = null;
       const pc = this.peerConnection;
       if (!pc || typeof pc.getStats !== "function" || this.diagEmitted) return;

       const self = this;
       try {
          pc.getStats().then(function (report) {
             if (self.diagEmitted) return;
             const distilled = Connection.distillStats(report);
             const turnSummary = Connection.analyzeTurnFallback(distilled, savedPrePrune, OnlyAllowRelay === 1);
             if (!turnSummary) return;

             self.diagEmitted = true;
             const payload = self.buildDiagnosticPayload("connected_via_relay", distilled, savedPrePrune, {
                turnSummary: turnSummary
             });
             self.publishDiagnosticPayload(payload);
          }).catch(function (err) {
             console.warn("[WebRTC Diag] Failed to check relay fallback:", err);
          });
       } catch (e) {
          console.warn("[WebRTC Diag] Failed to inspect connected stats:", e);
       }
    }

    captureAndEmitDiagnostics(outcome, closeAfter) {
       this.stopConnectingStatsPoll();
       this.clearIceRestartTimer();
       this.clearClientRestartGraceTimer();
       if (this.diagEmitted) {
          if (closeAfter && this.peerConnection) {
             try { this.peerConnection.close(); } catch (e) {}
          }
          return Promise.resolve();
       }
       this.diagEmitted = true;

       const self = this;
       const pc = this.peerConnection;
       const savedPrePrune = this.lastConnectingStats;

       const statsPromise = (pc && typeof pc.getStats === "function")
          ? Promise.race([
               pc.getStats().then(function (r) { return Connection.distillStats(r); }).catch(function () { return null; }),
               new Promise(function (resolve) { setTimeout(function () { resolve(null); }, 500); })
            ])
          : Promise.resolve(null);

       return statsPromise.then(function (distilled) {
          try {
             const payload = self.buildDiagnosticPayload(outcome, distilled, savedPrePrune, null);
             self.publishDiagnosticPayload(payload);
          } catch (e) {
             console.warn("[WebRTC Diag] Failed to emit diagnostics:", e);
          }
       }).finally(function () {
          if (closeAfter && pc) {
             try { pc.close(); } catch (e) {}
          }
       });
    }


    // Candidates - outbound

    /**
     * The single emit/drop predicate for locally gathered candidates on this transport, and the
     * twin of Connection.ShouldTrickle on the standalone side. It reads the candidate's typed
     * fields rather than splitting the SDP line, which is what the old bundled-array scrub did.
     * FilterLocalConnections is an off-by-default diagnostic for forcing traffic off the LAN: it
     * drops host candidates and anything whose address is not a literal IP (an mDNS .local name).
     */
    static shouldTrickle(candidate) {
       // TCP candidates were never signalled by this transport and still are not.
       if (candidate.protocol !== "udp") return false;

       if (FilterLocalConnections !== 1) return true;

       if (candidate.type === "host") return false;

       return Connection.isIPv4(candidate.address) || Connection.isIPv6(candidate.address);
    }

    /**
     * Tell the far side gathering is done so it can stop waiting on candidates that are never
     * coming. Emitted exactly once per connection: a browser announces completion both by an
     * onicecandidate event with a null/empty candidate and by onicegatheringstatechange reaching
     * "complete", either of which may fire (or fire more than once), and the wire form of the
     * marker - an empty candidate - carries no way to tell duplicates apart.
     */
    emitEndOfCandidates() {
       if (this.endOfCandidatesEmitted) return;
       this.endOfCandidatesEmitted = true;

       this.recordDiag("local_end_of_candidates");
       console.log(`ICE gathering complete on connection ${this.connectionID}; sending end-of-candidates.`);

       this.emitLocalCandidate("");
    }

    /** Hand one candidate to the signalling layer. connectionID -1 is our connection to the host. */
    emitLocalCandidate(candidate) {
       if (this.connectionID === -1) {
          if (typeof LocalIceCandidate_Client !== "function") return;
          LocalIceCandidate_Client(candidate);
       } else {
          if (typeof LocalIceCandidate_Server !== "function") return;
          LocalIceCandidate_Server(this.connectionID, candidate);
       }
    }


    // Candidates - inbound & SDP metadata (RFC 8829 §5.2.1, RFC 8838 §10 & §13)

    /** An empty (or absent) candidate is the end-of-candidates marker. */
    static isEndOfCandidates(candidate) {
       return candidate === null || candidate === undefined || candidate === "";
    }

    /** Extract the remote SDP's media section identifier (RFC 8829 §5.2.1), falling back to "0". */
    static extractSdpMid(sdp) {
       if (!sdp) return "0";
       const match = sdp.match(/^a=mid:([^\r\n]+)/m);
       return match ? match[1].trim() : "0";
    }

    /** Extract the remote SDP's ICE ufrag (RFC 8838 §10) to detect stale-generation candidates. */
    static extractSdpUfrag(sdp) {
       if (!sdp) return null;
       const match = sdp.match(/^a=ice-ufrag:([^\r\n]+)/m);
       return match ? match[1].trim() : null;
    }

    /**
     * Extract RFC 8841 §6.1-6.2 a=max-message-size from remote SDP.
     * Absent defaults to 65536 bytes (§6.2); 0 means unlimited (§6.1).
     */
    static extractSdpMaxMessageSize(sdp) {
       if (!sdp) return 65536;
       const match = sdp.match(/^a=max-message-size:(\d+)/m);
       if (!match) return 65536;
       const parsed = parseInt(match[1], 10);
       return isFinite(parsed) && parsed >= 0 ? parsed : 65536;
    }

    /** Extract the ufrag extension attribute from a trickled ICE candidate line, if present. */
    static extractCandidateUfrag(candidate) {
       if (!candidate) return null;
       const match = candidate.match(/\bufrag\s+(\S+)/);
       return match ? match[1] : null;
    }

    /**
     * Format an outbound RTCIceCandidate for signaling (RFC 8838 §10 & §10.2).
     * Appends `ufrag <x>` when omitted (Firefox) and wraps `{ candidate, sdpMid, sdpMLineIndex }`
     * so multi-m-line SDPs route candidates to the exact media section.
     */
    static formatOutboundCandidate(candidate) {
       let line = candidate.candidate;
       const ufrag = candidate.usernameFragment;
       if (ufrag && !/\bufrag\s+\S+/.test(line)) {
          line = `${line} ufrag ${ufrag}`;
       }
       const sdpMid = (candidate.sdpMid !== undefined && candidate.sdpMid !== null) ? String(candidate.sdpMid) : "0";
       const sdpMLineIndex = (typeof candidate.sdpMLineIndex === "number" && isFinite(candidate.sdpMLineIndex)) ? candidate.sdpMLineIndex : 0;
       return JSON.stringify({
          candidate: line,
          sdpMid: sdpMid,
          sdpMLineIndex: sdpMLineIndex
       });
    }

    /**
     * Parse an inbound wire trickle payload. Accepts both RFC 8838 §10.2 JSON envelopes
     * `{ candidate, sdpMid, sdpMLineIndex }` and legacy raw `candidate:...` strings.
     */
    static parseInboundCandidate(raw) {
       if (Connection.isEndOfCandidates(raw)) {
          return { isEnd: true, candidate: "", sdpMid: null, sdpMLineIndex: null };
       }
       const trimmed = String(raw).trim();
       if (trimmed.length === 0) {
          return { isEnd: true, candidate: "", sdpMid: null, sdpMLineIndex: null };
       }
       if (trimmed.charCodeAt(0) === 123) { // '{'
          try {
             const parsed = JSON.parse(trimmed);
             if (parsed && typeof parsed.candidate === "string") {
                const cand = parsed.candidate;
                return {
                   isEnd: cand.length === 0,
                   candidate: cand,
                   sdpMid: typeof parsed.sdpMid === "string" ? parsed.sdpMid : null,
                   sdpMLineIndex: typeof parsed.sdpMLineIndex === "number" ? parsed.sdpMLineIndex : null
                };
             }
          } catch (e) {}
       }
       return { isEnd: false, candidate: trimmed, sdpMid: null, sdpMLineIndex: null };
    }

    /** Update remote SDP metadata (a=mid, a=ice-ufrag, a=max-message-size) after setRemoteDescription. */
    updateRemoteSdpMetadata(sdp) {
       this.remoteMid = Connection.extractSdpMid(sdp);
       const ufrag = Connection.extractSdpUfrag(sdp);
       if (ufrag) this.remoteUfrag = ufrag;
       this.remoteMaxMessageSize = Connection.extractSdpMaxMessageSize(sdp);
    }

    /** Effective max message size combining RFC 8841 SDP a=max-message-size and pc.sctp.maxMessageSize (0 = unlimited). */
    getEffectiveMaxMessageSize() {
       const sdpMax = this.remoteMaxMessageSize;
       const sctpMax = (this.peerConnection && this.peerConnection.sctp && typeof this.peerConnection.sctp.maxMessageSize === "number" && isFinite(this.peerConnection.sctp.maxMessageSize) && this.peerConnection.sctp.maxMessageSize > 0)
          ? this.peerConnection.sctp.maxMessageSize
          : 0;
       if (sdpMax === 0) return sctpMax; // 0 means unlimited in SDP; still respect browser sctp limit if finite
       if (sctpMax === 0) return sdpMax;
       return Math.min(sdpMax, sctpMax);
    }

    /** Reset per-generation trickle state when entering an ICE restart renegotiation. */
    beginRenegotiation() {
       this.previousRemoteUfrag = this.remoteUfrag;
       this.renegotiating = true;
       this.remoteDescriptionSet = false;
       this.remoteEndOfCandidates = false;
       this.inboundCandidates = [];
       this.endOfCandidatesBuffered = false;
       this.endOfCandidatesEmitted = false;
       this.clearClientRestartGraceTimer();
       this.clientRestartRequested = false;
    }

    /**
     * RFC 8831 §6.2 & §6.5: notify Unity once both pre-negotiated bidirectional channels
     * (Unreliable id=0 and Reliable id=1) have reached readyState === "open".
     */
    notifyIfAllChannelsOpen(onReady) {
       if (this.closing || this.channelsReadyEmitted) return;
       const lu = this.local_unreliableDataChannel;
       const lr = this.local_reliableDataChannel;
       if (lu && lu.readyState === "open" && lr && lr.readyState === "open") {
          this.channelsReadyEmitted = true;
          this.recordDiag("channels_open");
          onReady();
       }
    }

    /** Drain queued Reliable messages in strict FIFO order once SCTP bufferedAmount drops (RFC 8831 §6.6). */
    drainReliableQueue(channel) {
       const RELIABLE_HIGH_WATER = 262144;
       if (this.closing || !channel || channel.readyState !== "open") return;
       while (this.reliablePendingQueue.length > 0 && channel.bufferedAmount < RELIABLE_HIGH_WATER) {
          const next = this.reliablePendingQueue.shift();
          this.reliablePendingBytes = Math.max(0, this.reliablePendingBytes - next.byteLength);
          try {
             channel.send(next);
          } catch (e) {
             this.recordDiag("channel_send_error", { unreliable: false, error: String(e) });
             console.warn("DataChannel reliable drain failed:", e);
             break;
          }
       }
    }

    /**
     * RFC 8831 §6.5 & §6.6 and RFC 8841 §6.1-6.2: guard DataChannel readyState, enforce remote
     * max-message-size, shed stale Unreliable packets under backpressure, and FIFO-queue Reliable
     * packets when SCTP bufferedAmount exceeds the high-water mark.
     */
    sendOnChannel(channel, dataArray, isUnreliable) {
       const UNRELIABLE_MAX_BUFFERED = 65536;
       const RELIABLE_HIGH_WATER = 262144;
       const RELIABLE_MAX_PENDING = 4 * 1024 * 1024;

       if (this.closing || !channel || channel.readyState !== "open") {
          return false;
       }

       const maxMsgSize = this.getEffectiveMaxMessageSize();
       if (maxMsgSize > 0 && dataArray.byteLength > maxMsgSize) {
          this.recordDiag("channel_message_too_large", {
             unreliable: !!isUnreliable,
             bytes: dataArray.byteLength,
             maxMessageSize: maxMsgSize
          });
          console.warn(`Refused DataChannel send of ${dataArray.byteLength}B exceeding RFC 8841 max-message-size (${maxMsgSize}B).`);
          return false;
       }

       if (isUnreliable) {
          if (channel.bufferedAmount >= UNRELIABLE_MAX_BUFFERED) {
             return false;
          }
          try {
             channel.send(dataArray);
             return true;
          } catch (e) {
             this.recordDiag("channel_send_error", { unreliable: true, error: String(e) });
             console.warn("DataChannel send failed:", e);
             return false;
          }
       }

       // Reliable channel: preserve strict FIFO ordering across bufferedAmount backpressure.
       if (this.reliablePendingQueue.length > 0) {
          this.drainReliableQueue(channel);
       }
       if (this.reliablePendingQueue.length > 0 || channel.bufferedAmount >= RELIABLE_HIGH_WATER) {
          if (this.reliablePendingBytes + dataArray.byteLength > RELIABLE_MAX_PENDING) {
             this.recordDiag("reliable_queue_overflow", { queuedBytes: this.reliablePendingBytes });
             console.error("Reliable DataChannel backpressure queue exceeded 4MB cap.");
             return false;
          }
          const copy = new Uint8Array(dataArray.byteLength);
          copy.set(dataArray);
          this.reliablePendingQueue.push(copy);
          this.reliablePendingBytes += copy.byteLength;
          return true;
       }

       try {
          channel.send(dataArray);
          return true;
       } catch (e) {
          this.recordDiag("channel_send_error", { unreliable: false, error: String(e) });
          console.warn("DataChannel send failed:", e);
          return false;
       }
    }

    /**
     * A candidate the remote peer trickled to us. Applied at once if this connection already has a
     * remote description, otherwise buffered until it does (ADR 0011).
     */
    receiveRemoteCandidate(rawCandidate) {
       if (this.closing || this.peerConnection === null) return;

       const parsed = Connection.parseInboundCandidate(rawCandidate);
       const isEnd = parsed.isEnd;
       const candUfrag = isEnd ? null : Connection.extractCandidateUfrag(parsed.candidate);

       if (!this.remoteDescriptionSet) {
          // RFC 8838 §10 & §13: drop late Gen-1 end-of-candidates and candidates carrying the
          // previous generation's ufrag while waiting for the new generation's remote SDP.
          if (this.renegotiating && isEnd) {
             this.recordDiag("remote_eoc_stale_dropped");
             return;
          }
          if (!isEnd && this.previousRemoteUfrag && candUfrag === this.previousRemoteUfrag) {
             this.recordDiag("remote_candidate_stale_dropped", { ufrag: candUfrag });
             return;
          }

          this.recordDiag("remote_candidate_buffered", Connection.summarizeCandidateLine(parsed.candidate));
          if (isEnd) {
             this.endOfCandidatesBuffered = true;
          } else {
             this.inboundCandidates.push(rawCandidate);
          }
          return;
       }

       this.applyRemoteCandidate(rawCandidate);
    }

    /**
     * This connection's remote description is now set: apply everything that arrived early, in
     * arrival order, then let later candidates through untouched. The end-of-candidates marker is
     * always released last - telling ICE gathering is complete before applying the candidates it
     * completes would throw away paths. Idempotent.
     */
    markRemoteDescriptionSet() {
       this.remoteDescriptionSet = true;
       this.renegotiating = false;

       const buffered = this.inboundCandidates;
       this.inboundCandidates = [];

       for (let i = 0; i < buffered.length; i++) {
          this.applyRemoteCandidate(buffered[i]);
       }

       if (this.endOfCandidatesBuffered) {
          this.endOfCandidatesBuffered = false;
          this.applyRemoteCandidate("");
       }
    }

    /** Hand one already-releasable candidate to the ICE agent. */
    applyRemoteCandidate(rawCandidate) {
       if (this.closing || this.peerConnection === null) return;

       const parsed = Connection.parseInboundCandidate(rawCandidate);
       const isEnd = parsed.isEnd;
       const candLine = parsed.candidate;
       const candUfrag = isEnd ? null : Connection.extractCandidateUfrag(candLine);

       // RFC 8838 §10: ignore late candidates from a superseded ICE generation.
       if (!isEnd && this.remoteUfrag && candUfrag && candUfrag !== this.remoteUfrag) {
          this.recordDiag("remote_candidate_stale_dropped", { ufrag: candUfrag, expectedUfrag: this.remoteUfrag });
          return;
       }

       if (isEnd) {
          this.remoteEndOfCandidates = true;
          // RFC 8863 PAC: remote gathering has finished; if host already armed the patient
          // fallback timer while waiting for EoC (in 'new' or 'checking'), re-arm with IceRestartDelayMs.
          const iceState = this.peerConnection.iceConnectionState;
          if (this.connectionID !== -1 && !this.everConnected && (iceState === "checking" || iceState === "new")) {
             this.clearIceRestartTimer();
             this.scheduleIceRestart("checking_timeout");
          }
       }

       this.recordDiag("remote_candidate_apply", Connection.summarizeCandidateLine(candLine));

       const init = {
          candidate: isEnd ? "" : candLine,
          sdpMid: parsed.sdpMid !== null ? parsed.sdpMid : this.remoteMid,
          sdpMLineIndex: parsed.sdpMLineIndex !== null ? parsed.sdpMLineIndex : 0
       };
       const effectiveUfrag = (!isEnd && candUfrag) || this.remoteUfrag;
       if (effectiveUfrag) {
          init.usernameFragment = effectiveUfrag;
       }

       const self = this;
       this.peerConnection.addIceCandidate(init).catch(function (error) {
          self.recordDiag("remote_candidate_error", { error: String(error) });
          // A candidate we cannot apply costs us one path, not the connection.
          console.warn("Discarded an unusable remote ICE candidate:", error);
       });
    }


    // Address shape, for the filterLocalConnections diagnostic only.

    static isIPv4(address) {
       if (!address) return false;

       const octets = address.split(".");
       return octets.length === 4 && octets.every(function (octet) {
          return /^\d{1,3}$/.test(octet) && Number(octet) <= 255;
       });
    }

    static isIPv6(address) {
       if (!address) return false;
       let addr = address;
       const zoneIdx = addr.indexOf("%");
       if (zoneIdx !== -1) addr = addr.slice(0, zoneIdx);

       // Handle RFC 4291 IPv4-mapped / IPv4-embedded IPv6 addresses (e.g. ::ffff:192.0.2.1).
       let expectedMaxHextets = 8;
       const lastColon = addr.lastIndexOf(":");
       if (addr.indexOf(".") !== -1) {
          if (lastColon === -1) return false;
          const ipv4Tail = addr.slice(lastColon + 1);
          if (!Connection.isIPv4(ipv4Tail)) return false;
          addr = addr.slice(0, lastColon);
          if (addr === "" || addr === ":") addr += "::";
          expectedMaxHextets = 6;
       }

       const doubleColonCount = addr.split("::").length - 1;
       if (doubleColonCount > 1) return false;

       const parts = addr.split(":").filter(function (part) {
          return part.length > 0;
       });

       if (!parts.every(function (part) { return /^[0-9a-fA-F]{1,4}$/.test(part); })) return false;
       if (parts.length > expectedMaxHextets) return false;
       if (doubleColonCount === 0 && parts.length !== expectedMaxHextets) return false;

       return true;
    }


    /**
     * Make sure a description advertises that this peer will trickle (RFC 8839 section 5.4), so
     * the far side treats the candidate-less SDP as the start of gathering rather than the end of
     * it. Handles multi-token `a=ice-options:` lines without inserting duplicate attributes.
     */
    static ensureTrickleIceOption(sdp) {
       if (!sdp) return sdp;

       const existing = sdp.match(/^a=ice-options:([^\r\n]*)/m);
       if (existing) {
          const tokens = existing[1].trim().split(/\s+/).filter(Boolean);
          if (tokens.indexOf("trickle") !== -1) return sdp;
          const replacement = tokens.length > 0
             ? `a=ice-options:${tokens.join(" ")} trickle`
             : "a=ice-options:trickle";
          return sdp.slice(0, existing.index) + replacement + sdp.slice(existing.index + existing[0].length);
       }

       // Session-level attributes follow the timing line, so insert directly after the first "t=".
       // If the description is not shaped the way SDP requires, leave it well alone.
       const timing = sdp.indexOf("\r\nt=");
       if (timing < 0) return sdp;

       const endOfTiming = sdp.indexOf("\r\n", timing + 2);
       if (endOfTiming < 0) return sdp;

       return sdp.slice(0, endOfTiming + 2) + "a=ice-options:trickle\r\n" + sdp.slice(endOfTiming + 2);
    }
 }

 const MemoryManager = {
   pool: [],
   maxPoolSize: 250,
 
   grab: function (array) {
     let size = array.length;
     let allocatedPtr;
 
     if (this.pool.length > 0) {
       let lastBlock = this.pool[this.pool.length - 1];
 
       if (lastBlock.size >= size) {
         let block = this.pool.pop();
         allocatedPtr = block.ptr;
 
         if (block.size > size) {
           let leftoverBlock = {
             ptr: allocatedPtr + size,
             size: block.size - size,
           };
           this.done(leftoverBlock.ptr, leftoverBlock.size);
         }
       } else {
         if (this.pool.length >= this.maxPoolSize) {
           let blockToFree = this.pool.pop();
           _free(blockToFree.ptr);
         }
         allocatedPtr = _malloc(size);
       }
     } else {
       allocatedPtr = _malloc(size);
     }
 
     HEAPU8.set(array, allocatedPtr);
 
     return { ptr: allocatedPtr, length: size };
   },
 
   done: function (ptr, size) {
     if (this.pool.length < this.maxPoolSize) {
       this.pool.push({ ptr, size });
     } else {
       _free(ptr);
     }
   },
 
   clean: function () {
     for (let block of this.pool) {
       _free(block.ptr);
     }
     this.pool = [];
   },
 };
 


 let IceServers = []; 
 // Must be null (not ""): Emscripten emits string $Symbol values verbatim as raw JS source,
 // so "" compiles into `var TelemetryUrl = ;` and breaks webgl.framework.js parsing.
 let TelemetryUrl = null;
 let MaxIceRestarts = 2;
 let IceRestartDelayMs = 4000;
 // RFC 8827 §5.2-5.3: disable ?stun= / ?filterLocal= / ?onlyRelay= URL overrides in Release builds.
 let AllowUrlOverrides = 1;

 function SetTelemetryUrl(url) {
    TelemetryUrl = UTF8ToString(url) || "";
 }

 function SetDiagnosticSessionToken(connectionID, token) {
    const tokenString = UTF8ToString(token) || null;
    if (connectionID === -1) {
       if (ClientConnection) ClientConnection.diagSessionToken = tokenString;
    } else if (RemoteConnections[connectionID]) {
       RemoteConnections[connectionID].diagSessionToken = tokenString;
    }
 }

 function RegisterICEServers(iceServers) {
   const iceServersString = UTF8ToString(iceServers);
   
   if (!iceServersString || iceServersString.trim() === "") {
       IceServers = [];
   } else {
       IceServers = iceServersString.split(";;").map(entry => {
           const [url, username, credential] = entry.split("__");

           if (url && url.trim() !== "") {
               const server = { urls: url };
               if (username && credential) {
                   server.username = username;
                   server.credential = credential;
               }
               return server;
           }

           return null; 
       }).filter(server => server !== null);
   }

   if (AllowUrlOverrides === 1 && typeof window !== "undefined" && window.location && window.location.search) {
       try {
           const stunOverride = new URLSearchParams(window.location.search).get("stun");
           if (stunOverride) {
               const parsed = stunOverride.split(",").map(s => s.trim()).filter(Boolean).map(u => ({ urls: u }));
               if (parsed.length > 0) IceServers = parsed;
           }
       } catch (e) {}
   }

};




//This parameter list is the same declaration as WebGLWebRTC.RegisterClientCallbacks in C#.
//Change one without the other and the WebGL build silently mis-marshals.
function RegisterClientCallbacks(
    remoteChannelClosedCallback_Client,
    remoteChannelOpenedCallback_Client,
    reliableMessageReceivedCallback_Client,
    unreliableMessageReceivedCallback_Client,
    respondToOfferCallback,
    localIceCandidateCallback_Client,
    filterLocalConnections,
    onlyAllowRelay,
    clientIceRestartRequestedCallback_Client,
    allowUrlOverrides
 ) {
    var unity_remoteChannelClosedCallback_Client = {{{ makeDynCall('v', 'remoteChannelClosedCallback_Client') }}};
    RemoteChannelsClosed_Client = function () {
      if (ClientConnection){
         ClientConnection.closing = true;
      
      unity_remoteChannelClosedCallback_Client();
      }
    };
 
    var unity_remoteChannelOpenedCallback_Client = {{{ makeDynCall('v', 'remoteChannelOpenedCallback_Client') }}};
    RemoteChannelsOpened_Client = function () {
       unity_remoteChannelOpenedCallback_Client();
    };
 
    var unity_reliableMessageReceivedCallback_Client = {{{ makeDynCall('vii', 'reliableMessageReceivedCallback_Client') }}};
    ReceivedReliableMessage_Client = function (event) {
       handleReceivedMessage_Client(event, unity_reliableMessageReceivedCallback_Client);
    };
 
    var unity_unreliableMessageReceivedCallback_Client = {{{ makeDynCall('vii', 'unreliableMessageReceivedCallback_Client') }}};
    ReceivedUnreliableMessage_Client = function (event) {
       handleReceivedMessage_Client(event, unity_unreliableMessageReceivedCallback_Client);
    };

    var unity_respondToOfferCallback = {{{ makeDynCall('vi', 'respondToOfferCallback') }}};
    RespondToOfferCallback = function (jsonString) {
       unity_respondToOfferCallback(jsonString);
    };

    var unity_localIceCandidateCallback_Client = {{{ makeDynCall('vi', 'localIceCandidateCallback_Client') }}};
    LocalIceCandidate_Client = function (candidate) {
       let ptr = stringToNewUTF8(candidate);
       unity_localIceCandidateCallback_Client(ptr);
       _free(ptr);
    };

    if (clientIceRestartRequestedCallback_Client) {
       var unity_clientIceRestartRequestedCallback_Client = {{{ makeDynCall('v', 'clientIceRestartRequestedCallback_Client') }}};
       ClientIceRestartRequested = function () {
          unity_clientIceRestartRequestedCallback_Client();
       };
    } else {
       ClientIceRestartRequested = null;
    }

    if (allowUrlOverrides !== undefined) {
       AllowUrlOverrides = allowUrlOverrides ? 1 : 0;
    }

    function handleReceivedMessage_Client(event, unityCallback) {       
         if (event.data instanceof ArrayBuffer) {
            let array = new Uint8Array(event.data);

            let { ptr, length } = MemoryManager.grab(array);
            unityCallback(ptr, length);
            MemoryManager.done(ptr, length);

         } else if (event.data instanceof Blob) {
               // firefox sends blobs instead of arraybuffers
               let reader = new FileReader();
               reader.onload = function() {
                  let arrayBuffer = reader.result;
                  let array = new Uint8Array(arrayBuffer);

                  let { ptr, length } = MemoryManager.grab(array);
                  unityCallback(ptr, length);
                  MemoryManager.done(ptr, length);
               };
               reader.readAsArrayBuffer(event.data);

         } else {
               console.error("Message type not supported");
         }
    }

    const filterOverride = AllowUrlOverrides === 1 ? Connection.readQueryFlag("filterLocal") : null;
    const relayOverride = AllowUrlOverrides === 1 ? Connection.readQueryFlag("onlyRelay") : null;
    FilterLocalConnections = filterOverride !== null ? (filterOverride ? 1 : 0) : filterLocalConnections;
    OnlyAllowRelay = relayOverride !== null ? (relayOverride ? 1 : 0) : onlyAllowRelay;

 }

//This parameter list is the same declaration as WebGLWebRTC.RegisterServerCallbacks in C#.
//Change one without the other and the WebGL build silently mis-marshals.
function RegisterServerCallbacks(
    remoteChannelClosedCallback_Server,
    remoteChannelOpenedCallback_Server,
    reliableMessageReceivedCallback_Server,
    unreliableMessageReceivedCallback_Server,
    createOfferCallback,
    localIceCandidateCallback_Server,
    iceRestartRequestedCallback_Server,
    filterLocalConnections,
    onlyAllowRelay,
    maxIceRestarts,
    iceRestartDelayMs,
    allowUrlOverrides
 ) {
    var unity_remoteChannelClosedCallback_Server = {{{ makeDynCall('vi', 'remoteChannelClosedCallback_Server') }}};
    RemoteChannelsClosed_Server = function (connectionID) {
      if(RemoteConnections[connectionID]){
         RemoteConnections[connectionID].closing = true;
         unity_remoteChannelClosedCallback_Server(connectionID);
      }
    };
 
    var unity_remoteChannelOpenedCallback_Server = {{{ makeDynCall('vi', 'remoteChannelOpenedCallback_Server') }}};
    RemoteChannelsOpened_Server = function (connectionID) {
       unity_remoteChannelOpenedCallback_Server(connectionID);
    };
 
    var unity_reliableMessageReceivedCallback_Server = {{{ makeDynCall('viii', 'reliableMessageReceivedCallback_Server') }}};
    ReceivedReliableMessage_Server = function (event, connectionID) {
       handleReceivedMessage_Server(event, connectionID, unity_reliableMessageReceivedCallback_Server);
    };
 
    var unity_unreliableMessageReceivedCallback_Server = {{{ makeDynCall('viii', 'unreliableMessageReceivedCallback_Server') }}};
    ReceivedUnreliableMessage_Server = function (event, connectionID) {
       handleReceivedMessage_Server(event, connectionID, unity_unreliableMessageReceivedCallback_Server);
    };
    
    var unity_createOfferCallback = {{{ makeDynCall('vii', 'createOfferCallback') }}};
    CreateOfferCallback = function (connectionID, jsonString) {
       unity_createOfferCallback(connectionID, jsonString);
    };

    var unity_localIceCandidateCallback_Server = {{{ makeDynCall('vii', 'localIceCandidateCallback_Server') }}};
    LocalIceCandidate_Server = function (connectionID, candidate) {
       let ptr = stringToNewUTF8(candidate);
       unity_localIceCandidateCallback_Server(connectionID, ptr);
       _free(ptr);
    };

    var unity_iceRestartRequestedCallback_Server = {{{ makeDynCall('vi', 'iceRestartRequestedCallback_Server') }}};
    IceRestartRequested_Server = function (connectionID) {
       unity_iceRestartRequestedCallback_Server(connectionID);
    };

    if (allowUrlOverrides !== undefined) {
       AllowUrlOverrides = allowUrlOverrides ? 1 : 0;
    }

    function handleReceivedMessage_Server(event, connectionID, unityCallback) {
       
 
         if (event.data instanceof ArrayBuffer) {
               let array = new Uint8Array(event.data);
      
               let { ptr, length } = MemoryManager.grab(array);
               unityCallback(connectionID, ptr, length);
               MemoryManager.done(ptr, length);
      
         } else if (event.data instanceof Blob) {
               // firefox
               let reader = new FileReader();
               reader.onload = function() {
                  let arrayBuffer = reader.result;
                  let array = new Uint8Array(arrayBuffer);
      
                  let { ptr, length } = MemoryManager.grab(array);
                  unityCallback(connectionID, ptr, length);
                  MemoryManager.done(ptr, length);
               };
               reader.readAsArrayBuffer(event.data);
      
         } else {
               console.error("Message type not supported");
         }
    }

    const filterOverride = AllowUrlOverrides === 1 ? Connection.readQueryFlag("filterLocal") : null;
    const relayOverride = AllowUrlOverrides === 1 ? Connection.readQueryFlag("onlyRelay") : null;
    FilterLocalConnections = filterOverride !== null ? (filterOverride ? 1 : 0) : filterLocalConnections;
    OnlyAllowRelay = relayOverride !== null ? (relayOverride ? 1 : 0) : onlyAllowRelay;
    MaxIceRestarts = maxIceRestarts > 0 ? maxIceRestarts : 0;
    IceRestartDelayMs = iceRestartDelayMs > 0 ? iceRestartDelayMs : 4000;
 }




function CreateClientConnection() {


   if (window.adapter) {
      console.log("WebRTC Adapter is available and can be used.");
    } else {
      console.log("WebRTC Adapter is not available.");
    }


   if (ClientConnection != null) {
      console.error("[Client] Can't create another client, one already exists.");
      return;
   }

   let newConn = new Connection();

   newConn.connectionID = -1;


   newConn.peerConnection = new RTCPeerConnection({
      iceTransportPolicy: (OnlyAllowRelay === 1 ? 'relay' : 'all'),
      iceServers: IceServers
   });

   // RFC 8831 §6.2 & RFC 8832 §4: two pre-negotiated bidirectional channels (id 0/1) eliminate
   // the extra pair of unidirectional DCEP channels and avoid DCEP handshake RTT.
   // RFC 8831 §6.1: binaryType = "arraybuffer" prevents Firefox Blob/FileReader reordering on Reliable.
   newConn.local_unreliableDataChannel = newConn.peerConnection.createDataChannel("Unreliable", {
      ordered: false,
      maxRetransmits: 0,
      negotiated: true,
      id: 0
   });
   newConn.local_unreliableDataChannel.binaryType = "arraybuffer";

   newConn.local_reliableDataChannel = newConn.peerConnection.createDataChannel("Reliable", {
      ordered: true,
      negotiated: true,
      id: 1
   });
   newConn.local_reliableDataChannel.binaryType = "arraybuffer";
   newConn.local_reliableDataChannel.bufferedAmountLowThreshold = 65536;

   const onClientChannelsReady = function () {
      RemoteChannelsOpened_Client();
   };

   newConn.local_unreliableDataChannel.onmessage = function (event) {
      ReceivedUnreliableMessage_Client(event);
   };
   newConn.local_reliableDataChannel.onmessage = function (event) {
      ReceivedReliableMessage_Client(event);
   };
   newConn.local_reliableDataChannel.onbufferedamountlow = function () {
      newConn.drainReliableQueue(newConn.local_reliableDataChannel);
   };

   newConn.local_reliableDataChannel.onopen = function () {
      newConn.notifyIfAllChannelsOpen(onClientChannelsReady);
   };

   newConn.local_unreliableDataChannel.onopen = function () {
      newConn.notifyIfAllChannelsOpen(onClientChannelsReady);
   };

   newConn.local_reliableDataChannel.onclose = function () {
      if (!newConn.closing && !newConn.clientRestartGraceTimer) {
         RemoteChannelsClosed_Client();
      }
   };

   newConn.local_unreliableDataChannel.onclose = function () {
      if (!newConn.closing && !newConn.clientRestartGraceTimer) {
         RemoteChannelsClosed_Client();
      }
   };

   newConn.local_reliableDataChannel.onerror = function (event) {
      console.error(`ERROR - Local Reliable Channel\nType: ${event.type} Message: ${event.message}`);
      
      if(!newConn.closing){
         RemoteChannelsClosed_Client();
      }
   };
   

   newConn.local_unreliableDataChannel.onerror = function (event) {
      console.error(`ERROR - Local Unreliable Channel\nType: ${event.type} Message: ${event.message}`);
      if(!newConn.closing){
         RemoteChannelsClosed_Client();
      }
   };

   newConn.peerConnection.ondatachannel = function (event) {
      const channel = event.channel;
      channel.binaryType = "arraybuffer";

      if (channel.label === "Unreliable") {
         newConn.remote_unreliableDataChannel = channel;
         channel.onmessage = function(event) { ReceivedUnreliableMessage_Client(event); };
         channel.onerror = function (event) {
            console.error("Error... Remote Unreliable Channel", event);
            if(!newConn.closing) RemoteChannelsClosed_Client();
         };
         channel.onopen = function () { newConn.notifyIfAllChannelsOpen(onClientChannelsReady); };
         channel.onclose = function () { if(!newConn.closing) RemoteChannelsClosed_Client(); };
      } else if (channel.label === "Reliable") {
         newConn.remote_reliableDataChannel = channel;
         channel.onmessage = function(event) { ReceivedReliableMessage_Client(event); };
         channel.onerror = function (event) {
            console.error("Error... Remote Reliable Channel", event);
            if(!newConn.closing) RemoteChannelsClosed_Client();
         };
         channel.onopen = function () { newConn.notifyIfAllChannelsOpen(onClientChannelsReady); };
         channel.onclose = function () { if(!newConn.closing) RemoteChannelsClosed_Client(); };
      }

      newConn.channelsOpened++;
      newConn.notifyIfAllChannelsOpen(onClientChannelsReady);
   };

   // Each candidate is signalled the moment it appears rather than collected into the answer,
   // which is what makes the join fast: negotiation no longer waits on gathering.
   newConn.peerConnection.onicecandidate = function (event) {
      // The browser's other way of saying gathering is over.
      if (!event.candidate || !event.candidate.candidate) {
         newConn.emitEndOfCandidates();
         return;
      }

      const candidate = event.candidate;

      if (!Connection.shouldTrickle(candidate)) {
         newConn.recordDiag("local_candidate", Connection.summarizeLocalCandidate(candidate, false));
         console.log(`Ignored local ICE candidate: ${candidate.candidate}`);
         return;
      }

      const formattedCandidate = Connection.formatOutboundCandidate(candidate);
      newConn.recordDiag("local_candidate", Connection.summarizeLocalCandidate(candidate, true));
      console.log(`New local ICE candidate: ${formattedCandidate}`);
      newConn.emitLocalCandidate(formattedCandidate);
   };

   newConn.peerConnection.onicecandidateerror = function (event) {
      newConn.recordDiag("ice_candidate_error", { url: event.url || null, address: event.address || null, errorCode: event.errorCode || null, errorText: event.errorText || null, port: event.port || null });
   };

   newConn.peerConnection.onsignalingstatechange = function () {
      newConn.recordDiag("signaling_state", { state: newConn.peerConnection.signalingState });
   };

   newConn.peerConnection.oniceconnectionstatechange = function () {
      const state = newConn.peerConnection.iceConnectionState;
      newConn.recordDiag("ice_connection_state", { state: state });
      if (state === 'checking') newConn.startConnectingStatsPoll();
      else if (state === 'disconnected') newConn.snapshotConnectingStats();
      else if (state === 'connected' || state === 'completed') newConn.stopConnectingStatsPoll();
      console.log(`CLIENT -- ICE Connection State changed to: ${state}`);
   };

   newConn.peerConnection.onicegatheringstatechange = function () {
      const state = newConn.peerConnection.iceGatheringState;
      newConn.recordDiag("ice_gathering_state", { state: state });
      console.log(`CLIENT -- ICE Gathering State changed to: ${state}`);

      if (state === "complete") {
         newConn.emitEndOfCandidates();
      }
   };

   newConn.peerConnection.onconnectionstatechange = function () {
      const state = newConn.peerConnection.connectionState;
      newConn.recordDiag("connection_state", { state: state });
      console.log(`Peer Connection State changed to: ${state}`);

      if (state === 'connected') {
         newConn.clearClientRestartGraceTimer();
         newConn.clientRestartRequested = false;
         if (!newConn.everConnected) {
            newConn.everConnected = true;
            newConn.stopConnectingStatsPoll();
            newConn.checkAndEmitRelayDiagnostics();
         }
      }

      // RFC 8445 §9.1.1.1: on client-side failure after receiving an offer, ask the host to
      // initiate an ICE restart and hold a grace window so the restart offer can rescue the match
      // instead of tearing down before the host even detects the drop.
      if (state === 'failed' && !newConn.closing) {
         if (newConn.hasHandledOffer && !newConn.clientRestartRequested && typeof ClientIceRestartRequested === "function") {
            newConn.clientRestartRequested = true;
            newConn.recordDiag("client_ice_restart_requested");
            console.log("CLIENT -- Connection failed; requesting host-initiated ICE restart and holding grace window.");
            ClientIceRestartRequested();
            newConn.clearClientRestartGraceTimer();
            newConn.clientRestartGraceTimer = setTimeout(function () {
               newConn.clientRestartGraceTimer = null;
               if (newConn.closing || !newConn.peerConnection) return;
               if (newConn.peerConnection.connectionState === 'connected') return;
               newConn.closing = true;
               if (!newConn.everConnected) {
                  newConn.captureAndEmitDiagnostics('ice_failed', false).finally(function () {
                     RemoteChannelsClosed_Client();
                  });
               } else {
                  RemoteChannelsClosed_Client();
               }
            }, 8000);
            return;
         }
         newConn.closing = true;
         if (!newConn.everConnected) {
            newConn.captureAndEmitDiagnostics('ice_failed', false).finally(function () {
               RemoteChannelsClosed_Client();
            });
         } else {
            RemoteChannelsClosed_Client();
         }
      } else if (state === 'closed') {
         if (!newConn.closing) {
            newConn.closing = true;
            if (!newConn.everConnected) {
               newConn.captureAndEmitDiagnostics('pc_closed', false).finally(function () {
                  RemoteChannelsClosed_Client();
               });
            } else {
               RemoteChannelsClosed_Client();
            }
         }
      }
      
   };

   ClientConnection = newConn;
}


function CreateRemoteConnection(connectionID) {

   if (window.adapter) {
      //console.log("WebRTC Adapter is available and can be used.");
    } else {
      //console.log("WebRTC Adapter is not available.");
    }

   let newConn = new Connection();

   newConn.connectionID = connectionID;


   newConn.peerConnection = new RTCPeerConnection({
      iceTransportPolicy: (OnlyAllowRelay === 1 ? 'relay' : 'all'),
      iceServers: IceServers
   });

   // RFC 8831 §6.2 & RFC 8832 §4: two pre-negotiated bidirectional channels (id 0/1).
   // RFC 8831 §6.1: binaryType = "arraybuffer" prevents Firefox Blob/FileReader reordering on Reliable.
   newConn.local_unreliableDataChannel = newConn.peerConnection.createDataChannel("Unreliable", {
      ordered: false,
      maxRetransmits: 0,
      negotiated: true,
      id: 0
   });
   newConn.local_unreliableDataChannel.binaryType = "arraybuffer";

   newConn.local_reliableDataChannel = newConn.peerConnection.createDataChannel("Reliable", {
      ordered: true,
      negotiated: true,
      id: 1
   });
   newConn.local_reliableDataChannel.binaryType = "arraybuffer";
   newConn.local_reliableDataChannel.bufferedAmountLowThreshold = 65536;

   const onServerChannelsReady = function () {
      RemoteChannelsOpened_Server(connectionID);
   };

   newConn.local_unreliableDataChannel.onmessage = function (event) {
      ReceivedUnreliableMessage_Server(event, connectionID);
   };
   newConn.local_reliableDataChannel.onmessage = function (event) {
      ReceivedReliableMessage_Server(event, connectionID);
   };
   newConn.local_reliableDataChannel.onbufferedamountlow = function () {
      newConn.drainReliableQueue(newConn.local_reliableDataChannel);
   };

   newConn.local_reliableDataChannel.onopen = function () {
      newConn.notifyIfAllChannelsOpen(onServerChannelsReady);
   };

   newConn.local_unreliableDataChannel.onopen = function () {
      newConn.notifyIfAllChannelsOpen(onServerChannelsReady);
   };

   newConn.local_reliableDataChannel.onclose = function () {
      if (!newConn.closing) {
         RemoteChannelsClosed_Server(connectionID);
      }
   };

   newConn.local_unreliableDataChannel.onclose = function () {
      if (!newConn.closing) {
         RemoteChannelsClosed_Server(connectionID);
      }
   };

   newConn.local_reliableDataChannel.onerror = function (event) {
      console.error(`ERROR - Local Reliable Channel\nType: ${event.type} Message: ${event.message}`);
      if(!newConn.closing){
         RemoteChannelsClosed_Server(connectionID);
      }
   };

   newConn.local_unreliableDataChannel.onerror = function (event) {
      console.error(`ERROR - Local Unreliable Channel\nType: ${event.type} Message: ${event.message}`);
      if(!newConn.closing){
         RemoteChannelsClosed_Server(connectionID);
      }
   };

   newConn.peerConnection.ondatachannel = function (event) {
      const channel = event.channel;
      channel.binaryType = "arraybuffer";

      if (channel.label === "Unreliable") {
         newConn.remote_unreliableDataChannel = channel;
         channel.onmessage = function(event) { ReceivedUnreliableMessage_Server(event, connectionID); };
         channel.onerror = function (event) {
            console.error("Error... Remote Unreliable Channel", event);
            if(!newConn.closing) RemoteChannelsClosed_Server(connectionID);
         };
         channel.onopen = function () { newConn.notifyIfAllChannelsOpen(onServerChannelsReady); };
         channel.onclose = function () { if(!newConn.closing) RemoteChannelsClosed_Server(connectionID); };
      } else if (channel.label === "Reliable") {
         newConn.remote_reliableDataChannel = channel;
         channel.onmessage = function(event) { ReceivedReliableMessage_Server(event, connectionID); };
         channel.onerror = function (event) {
            console.error("Error... Remote Reliable Channel", event);
            if(!newConn.closing) RemoteChannelsClosed_Server(connectionID);
         };
         channel.onopen = function () { newConn.notifyIfAllChannelsOpen(onServerChannelsReady); };
         channel.onclose = function () { if(!newConn.closing) RemoteChannelsClosed_Server(connectionID); };
      }

      newConn.channelsOpened++;
      newConn.notifyIfAllChannelsOpen(onServerChannelsReady);
   };

   // Each candidate is signalled the moment it appears rather than collected into the offer,
   // which is what makes the join fast: negotiation no longer waits on gathering.
   newConn.peerConnection.onicecandidate = function (event) {
      // The browser's other way of saying gathering is over.
      if (!event.candidate || !event.candidate.candidate) {
         newConn.emitEndOfCandidates();
         return;
      }

      const candidate = event.candidate;

      if (!Connection.shouldTrickle(candidate)) {
         newConn.recordDiag("local_candidate", Connection.summarizeLocalCandidate(candidate, false));
         console.log(`ON SERVER -- Ignored ICE candidate for remote connection: ${candidate.candidate}`);
         return;
      }

      const formattedCandidate = Connection.formatOutboundCandidate(candidate);
      newConn.recordDiag("local_candidate", Connection.summarizeLocalCandidate(candidate, true));
      console.log(`ON SERVER -- New ICE candidate for remote connection: ${formattedCandidate}`);
      newConn.emitLocalCandidate(formattedCandidate);
   };

   newConn.peerConnection.onicecandidateerror = function (event) {
      newConn.recordDiag("ice_candidate_error", { url: event.url || null, address: event.address || null, errorCode: event.errorCode || null, errorText: event.errorText || null, port: event.port || null });
   };

   newConn.peerConnection.onsignalingstatechange = function () {
      newConn.recordDiag("signaling_state", { state: newConn.peerConnection.signalingState });
   };

   newConn.peerConnection.oniceconnectionstatechange = function () {
      const state = newConn.peerConnection.iceConnectionState;
      newConn.recordDiag("ice_connection_state", { state: state });
      if (state === 'checking') {
         newConn.startConnectingStatsPoll();
         if (!newConn.everConnected) newConn.scheduleIceRestart("checking_timeout");
      } else if (state === 'disconnected') {
         newConn.snapshotConnectingStats();
         newConn.scheduleIceRestart("disconnected_timeout");
      } else if (state === 'failed') {
         newConn.clearIceRestartTimer();
         newConn.triggerIceRestart("ice_failed");
      } else if (state === 'connected' || state === 'completed') {
         newConn.stopConnectingStatsPoll();
         newConn.clearIceRestartTimer();
         newConn.iceRestartInFlight = false;
         if (newConn.everConnected) newConn.iceRestartCount = 0;
      }
      console.log(`SERVER -- ICE Connection State changed to: ${state}`);
   };

   newConn.peerConnection.onicegatheringstatechange = function () {
      const state = newConn.peerConnection.iceGatheringState;
      newConn.recordDiag("ice_gathering_state", { state: state });
      console.log(`SERVER -- ICE Gathering State changed to: ${state}`);

      if (state === "complete") {
         newConn.emitEndOfCandidates();
      }
   };

   newConn.peerConnection.onconnectionstatechange = function () {
      const state = newConn.peerConnection.connectionState;
      newConn.recordDiag("connection_state", { state: state });
      //console.log(`Peer Connection State changed to: ${state}`);

      if (state === 'connected') {
         newConn.clearIceRestartTimer();
         newConn.iceRestartInFlight = false;
         if (!newConn.everConnected) {
            newConn.everConnected = true;
            newConn.stopConnectingStatsPoll();
            newConn.checkAndEmitRelayDiagnostics();
         } else {
            newConn.iceRestartCount = 0;
         }
      }

      // Only 'failed' is terminal, so try an RFC 8445 ICE restart first while budget remains,
      // and tear down once restarts are exhausted. 'disconnected' is transient and handled by
      // oniceconnectionstatechange's grace timer.
      if (state === 'failed' || state === 'closed') {
         if (state === 'failed' && newConn.triggerIceRestart("connection_failed")) {
            return;
         }
         if (!newConn.closing) {
            newConn.closing = true;
            if (!newConn.everConnected) {
               newConn.captureAndEmitDiagnostics(state === 'failed' ? 'ice_failed' : 'pc_closed', false).finally(function () {
                  RemoteChannelsClosed_Server(connectionID);
               });
            } else {
               RemoteChannelsClosed_Server(connectionID);
            }
         }
      }
      
   };

   RemoteConnections[connectionID] = newConn;
}



function CloseClientConnection() {
   //console.log("Attempting to close client connection");

   if (ClientConnection != null) {
      const conn = ClientConnection;
      ClientConnection = null;
      conn.closing = true;
      conn.stopConnectingStatsPoll();
      conn.clearIceRestartTimer();
      conn.clearClientRestartGraceTimer();
      conn.reliablePendingQueue = [];
      conn.reliablePendingBytes = 0;
      if (!conn.everConnected && !conn.diagEmitted) {
         conn.captureAndEmitDiagnostics("closed_before_connect", true);
      } else {
         conn.peerConnection.close();
      }
      MemoryManager.clean();
   } else {
      console.error("[Client] Trying to close client connection which doesn't exist.");
   }
}

//only from server
function GetRemoteConnectionState(connectionID){
    if(connectionID in RemoteConnections){
        //it exists
        if(RemoteConnections[connectionID].peerConnection.connectionState == 'connected'){
            return 1;
        }
    }

    return 0;
}

//only from server
function CloseRemoteConnection(connectionID) {
    //console.log("Attempting to close server connection ", connectionID);
    if (connectionID in RemoteConnections) {
      const conn = RemoteConnections[connectionID];
      RemoteConnections[connectionID] = null;
      delete RemoteConnections[connectionID];
      conn.closing = true;
      conn.stopConnectingStatsPoll();
      conn.clearIceRestartTimer();
      conn.clearClientRestartGraceTimer();
      conn.reliablePendingQueue = [];
      conn.reliablePendingBytes = 0;
      if (!conn.everConnected && !conn.diagEmitted) {
         conn.captureAndEmitDiagnostics("closed_before_connect", true);
      } else {
         conn.peerConnection.close();
      }
    } else {
        console.error("[Server] Trying to close a connection that doesn't exist.");
    }
}

function CloseAllRemoteConnections() {

   //console.log("If server is not closing... something is wrong. we are closing all connections");
    for (let connectionID in RemoteConnections) {
      const conn = RemoteConnections[connectionID];
      RemoteConnections[connectionID] = null;
      delete RemoteConnections[connectionID];
      if (conn) {
         conn.closing = true;
         conn.stopConnectingStatsPoll();
         conn.clearIceRestartTimer();
         if (!conn.everConnected && !conn.diagEmitted) {
            conn.captureAndEmitDiagnostics("closed_before_connect", true);
         } else {
            conn.peerConnection.close();
         }
      }
        
    }
    MemoryManager.clean();

}

 

function SendUnreliable_ToServer(dataPtr, dataSize) {
   ////console.log("Attempting to send Unreliable");
   var dataArray = HEAPU8.subarray(dataPtr, dataPtr + dataSize);

   if(ClientConnection) {
      if(!ClientConnection.closing) {
         ClientConnection.sendOnChannel(ClientConnection.local_unreliableDataChannel, dataArray, true);
      }else{
         console.error("Tried to send to closing connection");
      }
   }
   else {
      console.error("Tried to send to nonexistant connection");
   }
}

function SendUnreliable_ToClient(connectionID, dataPtr, dataSize) {
   ////console.log("Attempting to send Unreliable");
   var dataArray = HEAPU8.subarray(dataPtr, dataPtr + dataSize);

   if(RemoteConnections[connectionID]) {
      if(!RemoteConnections[connectionID].closing) {
         RemoteConnections[connectionID].sendOnChannel(RemoteConnections[connectionID].local_unreliableDataChannel, dataArray, true);
      }else{
         console.error("Tried to send to closing connection");
      }
   }
   else {
      console.error("Tried to send to nonexistant connection");
   }
}

function SendUnreliable_ToAllClients(dataPtr, dataSize) {
    ////console.log("Attempting to send Unreliable to all clients");

    var dataArray = HEAPU8.subarray(dataPtr, dataPtr + dataSize);

    for (let connectionID in RemoteConnections) {
      if(RemoteConnections[connectionID]) {
         if(!RemoteConnections[connectionID].closing) {
            RemoteConnections[connectionID].sendOnChannel(RemoteConnections[connectionID].local_unreliableDataChannel, dataArray, true);
         }else{
            console.error("Tried to send to closing connection");
         }
      }
      else {
         console.error("Tried to send to nonexistant connection");
      }
   }
}


function SendReliable_ToServer(dataPtr, dataSize) {
   ////console.log("Attempting to send Reliable");

   var dataArray = HEAPU8.subarray(dataPtr, dataPtr + dataSize);

   if(ClientConnection) {
      if(!ClientConnection.closing) {
         ClientConnection.sendOnChannel(ClientConnection.local_reliableDataChannel, dataArray, false);
      }else{
         console.error("Tried to send to closing connection");
      }
   }
   else {
      console.error("Tried to send to nonexistant connection");
   }
}

function SendReliable_ToClient(connectionID, dataPtr, dataSize) {
   ////console.log("Attempting to send Reliable");

   var dataArray = HEAPU8.subarray(dataPtr, dataPtr + dataSize);

   if(RemoteConnections[connectionID]) {
      if(!RemoteConnections[connectionID].closing) {
         RemoteConnections[connectionID].sendOnChannel(RemoteConnections[connectionID].local_reliableDataChannel, dataArray, false);
      }else{
         console.error("Tried to send to closing connection");
      }
   }
   else {
      console.error("Tried to send to nonexistant connection");
   }
}

function SendReliable_ToAllClients(dataPtr, dataSize) {
    ////console.log("Attempting to send Reliable to all clients");

    var dataArray = HEAPU8.subarray(dataPtr, dataPtr + dataSize);

    for (let connectionID in RemoteConnections) {
      if(RemoteConnections[connectionID]) {
         if(!RemoteConnections[connectionID].closing) {
            RemoteConnections[connectionID].sendOnChannel(RemoteConnections[connectionID].local_reliableDataChannel, dataArray, false);
         }else{
            console.error("Tried to send to closing connection");
         }
      }
      else {
         console.error("Tried to send to nonexistant connection");
      }
    }
}


//create offer for a client from the server (iceRestart=1 triggers RFC 8445 §9.1.1.1 ICE restart)
function CreateOffer(connectionID, iceRestart) {
   //console.log("Create Offer Called");

   const conn = RemoteConnections[connectionID];
   const isRestart = iceRestart === 1;

   if (isRestart) {
      conn.clearIceRestartTimer();
      conn.iceRestartInFlight = true;
      conn.beginRenegotiation();
      conn.recordDiag("ice_restart_offer_start", { attempt: conn.iceRestartCount });
   }

   const offerPromise = isRestart
      ? conn.peerConnection.createOffer({ iceRestart: true })
      : conn.peerConnection.createOffer();

   offerPromise.then(function (offer) {
      return conn.peerConnection.setLocalDescription(offer);
   }).then(function () {
         conn.recordDiag(isRestart ? "sdp_restart_offer_set" : "sdp_offer_set");

         //The offer goes out the instant the local description is set. Gathering has only just
         //begun and every candidate it produces is trickled separately, so there is nothing left
         //to wait for here - this is where the join's first multi-second stall used to be.
         var data = {
            sdp: Connection.ensureTrickleIceOption(conn.peerConnection.localDescription.sdp)
         };

         var jsonString = JSON.stringify(data);
         let ptr = stringToNewUTF8(jsonString);
         CreateOfferCallback(connectionID, ptr);
         _free(ptr);

      }).catch(function (error) {
            conn.iceRestartInFlight = false;
            conn.recordDiag("sdp_error", { stage: isRestart ? "createRestartOffer" : "createOffer", error: String(error) });
            console.error('Failed to create offer or set local description:', error);

            var erroredData = {
               sdp: "",
               error: true,
               errorMessage: "Failed to create offer or set local description: " + error
            };

            var erroredJsonString = JSON.stringify(erroredData);

            let errptr = stringToNewUTF8(erroredJsonString);
            CreateOfferCallback(connectionID, errptr);
            _free(errptr);

         });
}

//only done on server when receiving an answer from the client we sent an offer to
function HandleAnswer(connectionID, answerJSON) {

   var answerJSONHandled = UTF8ToString(answerJSON);
   var answerData = JSON.parse(answerJSONHandled);

   const conn = RemoteConnections[connectionID];

   var answer = new RTCSessionDescription({
       type: 'answer',
       sdp: answerData.sdp
   });

   conn.peerConnection.setRemoteDescription(answer).then(function () {
         conn.iceRestartInFlight = false;
         conn.recordDiag("sdp_remote_answer_set");

         //The client will already have trickled candidates at us - it starts gathering as soon as
         //it sets its own local description, which is before we ever see this answer. They were
         //buffered because there was nothing to attach them to; now there is.
         conn.updateRemoteSdpMetadata(answerData.sdp);
         conn.markRemoteDescriptionSet();

         // If an ICE restart just completed signaling and ICE is still checking, arm the
         // timer for the next restart attempt in case this generation also stalls.
         const iceState = conn.peerConnection.iceConnectionState;
         if (!conn.everConnected && (iceState === 'checking' || iceState === 'new')) {
            conn.scheduleIceRestart("checking_timeout");
         } else if (iceState === 'disconnected') {
            conn.scheduleIceRestart("disconnected_timeout");
         }

   }).catch(function (error) {
       conn.iceRestartInFlight = false;
       conn.recordDiag("sdp_error", { stage: "setRemoteAnswer", error: String(error) });
       console.error('Failed to set remote description:', error);
       conn.captureAndEmitDiagnostics("sdp_remote_answer_error", true);
   });
}

//done on client when server sends us an offer (initial or ICE restart renegotiation)
function HandleOffer(offerJSON) {
   //console.log("[Client] Handle Offer Called");

   var offerJSONHandled = UTF8ToString(offerJSON);

   var offerData = JSON.parse(offerJSONHandled);

   const conn = ClientConnection;
   if (!conn || conn.closing || !conn.peerConnection) return;

   // RFC 8829 §4.1.10 & RFC 3264 §4: serialize overlapping offers and politely roll back glare.
   conn.offerQueue = conn.offerQueue.then(function () {
   if (conn.closing || !conn.peerConnection) return;
   var peerConnection = conn.peerConnection;

   const isRenegotiation = conn.hasHandledOffer;
   conn.hasHandledOffer = true;
   if (isRenegotiation) {
      conn.beginRenegotiation();
      conn.recordDiag("ice_restart_offer_received");
   } else {
      conn.endOfCandidatesEmitted = false;
      conn.clearClientRestartGraceTimer();
      conn.clientRestartRequested = false;
   }

   var offer = new RTCSessionDescription({
       type: 'offer',
       sdp: offerData.sdp
   });

   const maybeRollback = (peerConnection.signalingState === 'have-local-offer')
      ? peerConnection.setLocalDescription({ type: 'rollback' }).then(function () {
           conn.recordDiag("sdp_glare_rollback");
        })
      : Promise.resolve();

   return maybeRollback.then(function () {
       return peerConnection.setRemoteDescription(offer);
   }).then(function () {
       conn.recordDiag(isRenegotiation ? "sdp_remote_restart_offer_set" : "sdp_remote_offer_set");

       //The host began gathering the moment it set its own local description, so its first
       //candidates can beat its offer's arrival here. Release them now that there is a remote
       //description to attach them to; from here the queue passes everything straight through.
       conn.updateRemoteSdpMetadata(offerData.sdp);
       conn.markRemoteDescriptionSet();

       return peerConnection.createAnswer();
   }).then(function (answer) {
       return peerConnection.setLocalDescription(answer);
      }).then(function () {
         conn.recordDiag(isRenegotiation ? "sdp_local_restart_answer_set" : "sdp_local_answer_set");

         //The answer goes out the instant the local description is set - the second of the two
         //multi-second stalls the join used to sit through. Our own candidates follow as they are
         //gathered.
         var responseData = {
            sdp: Connection.ensureTrickleIceOption(peerConnection.localDescription.sdp)
         };

         var jsonResponseString = JSON.stringify(responseData);

         let ptr = stringToNewUTF8(jsonResponseString);
         RespondToOfferCallback(ptr);
         _free(ptr);

         }).catch(function (error) {
            conn.recordDiag("sdp_error", { stage: "handleOffer", error: String(error) });
            console.error('Failed to handle server offer', error);
            var erroredData = {
               sdp: "",
               error: true,
               errorMessage: "Failed to handle server offer: " + error
            };

      var erroredJsonString = JSON.stringify(erroredData);

      let errptr = stringToNewUTF8(erroredJsonString);
      RespondToOfferCallback(errptr);
      _free(errptr);
      });
   });
}


//A candidate the host trickled to us. We are the client, so there is exactly one peer connection
//it can belong to and the connection id the server stamped is redundant. An empty string is the
//end-of-candidates marker.
function AddRemoteCandidateToClient(candidate) {
   const candidateString = UTF8ToString(candidate);

   if (ClientConnection === null) {
      console.warn("[Client] Dropped a trickled ICE candidate: no connection to the host.");
      return;
   }

   ClientConnection.receiveRemoteCandidate(candidateString);
}

//A candidate a client trickled to us. We are the host, so the connection id the server stamped
//picks which of our peer connections it belongs to.
function AddRemoteCandidateToServer(connectionID, candidate) {
   const candidateString = UTF8ToString(candidate);

   if (!RemoteConnections[connectionID]) {
      //Routine, not alarming: a candidate can still be in flight when the attempt it belongs to
      //is torn down.
      console.log(`[Server] Dropped a trickled ICE candidate for unknown connection ${connectionID}.`);
      return;
   }

   RemoteConnections[connectionID].receiveRemoteCandidate(candidateString);
}

function ClientAcknowledged() {

}

const WebGLWebRTCLib = {
   $Connection: Connection,
   $ClientConnection: ClientConnection,
   $RemoteConnections: RemoteConnections,
   $MemoryManager: MemoryManager,
   $IceServers: IceServers,
   $TelemetryUrl: TelemetryUrl,
   $MaxIceRestarts: MaxIceRestarts,
   $IceRestartDelayMs: IceRestartDelayMs,
   $AllowUrlOverrides: AllowUrlOverrides,
   RegisterICEServers,
   SetTelemetryUrl,
   SetDiagnosticSessionToken,
   RegisterClientCallbacks,
   RegisterServerCallbacks,
   CreateClientConnection,
   CreateRemoteConnection,
   CloseClientConnection,
   GetRemoteConnectionState,
   CloseRemoteConnection,
   CloseAllRemoteConnections,
   SendUnreliable_ToServer,
   SendUnreliable_ToClient,
   SendUnreliable_ToAllClients,
   SendReliable_ToServer,
   SendReliable_ToClient,
   SendReliable_ToAllClients,
   CreateOffer,
   HandleAnswer,
   HandleOffer,
   AddRemoteCandidateToClient,
   AddRemoteCandidateToServer
};

autoAddDeps(WebGLWebRTCLib, "$Connection");
autoAddDeps(WebGLWebRTCLib, "$ClientConnection");
autoAddDeps(WebGLWebRTCLib, "$RemoteConnections");
autoAddDeps(WebGLWebRTCLib, "$MemoryManager");
autoAddDeps(WebGLWebRTCLib, "$IceServers");
autoAddDeps(WebGLWebRTCLib, "$TelemetryUrl");
autoAddDeps(WebGLWebRTCLib, "$MaxIceRestarts");
autoAddDeps(WebGLWebRTCLib, "$IceRestartDelayMs");
autoAddDeps(WebGLWebRTCLib, "$AllowUrlOverrides");
mergeInto(LibraryManager.library, WebGLWebRTCLib);