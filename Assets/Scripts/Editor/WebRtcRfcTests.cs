using System;
using System.IO;
using System.Text.RegularExpressions;
using FishNet.Transporting;
using FishNet.Transporting.CanoeWebRTC;
using NUnit.Framework;
using UnityEngine;

/// <summary>
/// EditMode unit tests validating WebRTC RFC invariants in ArenaURP's C# transport & signaling layer
/// (RFC 8261 §5 MTU, RFC 8841 §6.1-6.2 max-message-size, RFC 8839 §5.4 ice-options, RFC 8827 URL overrides).
/// </summary>
public class WebRtcRfcTests
{
    [Test]
    public void Rfc8261_BootSceneMtu_IsAtMost1200Bytes()
    {
        string bootPath = Path.GetFullPath("Assets/Scenes/Boot.unity");
        string yaml = File.ReadAllText(bootPath);
        Match m = Regex.Match(yaml, @"CanoeWebRTC[\s\S]{0,200}^\s*MTU:\s*(\d+)", RegexOptions.Multiline);
        Assert.IsTrue(m.Success, "Could not locate CanoeWebRTC MTU in Boot.unity");
        int mtu = int.Parse(m.Groups[1].Value);
        Assert.LessOrEqual(mtu, 1200, "RFC 8261 §5 recommends SCTP-over-DTLS path MTU <= 1200 bytes");
    }

    [Test]
    public void Rfc8261_Packet_DoesNotPadSmallPayloadToOversizedPooledBuffer()
    {
        // Seed the byte pool with a larger buffer (e.g. from a prior reliable message)
        CustomByteArrayPool.Store(new byte[4096]);

        byte[] payload = new byte[] { 1, 2, 3, 4, 5 };
        var packet = new Packet(0, new ArraySegment<byte>(payload), (byte)Channel.Unreliable, 1180);
        try
        {
            // Packet.GetArraySegment() returns exact payload; wire length must be payload + 2-byte length header
            ArraySegment<byte> seg = packet.GetArraySegment();
            Assert.AreEqual(5, seg.Count);
            Assert.LessOrEqual(packet.Data.Length, 1200,
                "Unreliable packet buffer should not transmit an oversized 4096-byte pooled array onto the wire");
        }
        finally
        {
            packet.Dispose();
        }
    }

    [Test]
    public void Rfc8839_EnsureTrickleIceOption_HandlesMultiTokenIceOptionsWithoutDuplicating()
    {
        var ensureMethod = typeof(CanoeWebRTC).GetMethod(
            "EnsureTrickleIceOption",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static
        );
        Assert.IsNotNull(ensureMethod, "Expected CanoeWebRTC.EnsureTrickleIceOption");

        string withBoth = "v=0\r\nt=0 0\r\na=ice-options:renomination trickle\r\nm=application 9 UDP/DTLS/SCTP webrtc-datachannel\r\n";
        string resBoth = (string)ensureMethod.Invoke(null, new object[] { withBoth });
        Assert.AreEqual(1, Regex.Matches(resBoth, @"^a=ice-options:", RegexOptions.Multiline).Count,
            "Must not insert duplicate a=ice-options when trickle follows another token");

        string withRenomOnly = "v=0\r\nt=0 0\r\na=ice-options:renomination\r\nm=application 9 UDP/DTLS/SCTP webrtc-datachannel\r\n";
        string resRenom = (string)ensureMethod.Invoke(null, new object[] { withRenomOnly });
        Assert.AreEqual(1, Regex.Matches(resRenom, @"^a=ice-options:", RegexOptions.Multiline).Count,
            "Must append trickle to existing a=ice-options line instead of duplicating");
        Assert.IsTrue(Regex.IsMatch(resRenom, @"^a=ice-options:renomination trickle\r?$", RegexOptions.Multiline));
    }

    [Test]
    public void Rfc8827_UrlOverrides_AreBlockedInReleaseBuilds_AndCannotDowngradeHttpsToRemoteWs()
    {
        var method = typeof(SignalManager).GetMethod(
            "TryApplyWebGLUrlOverrides",
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static
        );
        Assert.IsNotNull(method, "Expected SignalManager.TryApplyWebGLUrlOverrides for RFC 8827 URL override gating");

        // Release build: must ignore attacker ?signal= and ?telemetry= overrides completely
        object[] releaseArgs =
        {
            "https://einarklarlund.github.io/ArenaURP/?signal=wss://evil.example/Signal&telemetry=https://evil.example/t",
            false,
            "wss://einark.duckdns.org/Signal",
            "https://einark.duckdns.org/telemetry/webrtc"
        };
        method.Invoke(null, releaseArgs);
        Assert.AreEqual("wss://einark.duckdns.org/Signal", releaseArgs[2], "Release build must ignore ?signal= override");
        Assert.AreEqual("https://einark.duckdns.org/telemetry/webrtc", releaseArgs[3], "Release build must ignore ?telemetry= override");

        // Debug build on https:// page: must reject plaintext ws:// downgrade to non-loopback host
        object[] downgradeArgs =
        {
            "https://einarklarlund.github.io/ArenaURP/?signal=ws://remote.example/Signal",
            true,
            "wss://einark.duckdns.org/Signal",
            ""
        };
        method.Invoke(null, downgradeArgs);
        Assert.AreEqual("wss://einark.duckdns.org/Signal", downgradeArgs[2], "Must not allow ws:// downgrade to remote host from https:// page");

        // Debug build on local E2E http://127.0.0.1: allows loopback ws://127.0.0.1 override
        object[] localArgs =
        {
            "http://127.0.0.1:8080/?signal=ws://127.0.0.1:9001/Signal&telemetry=http://127.0.0.1:3001/telemetry/webrtc",
            true,
            "wss://einark.duckdns.org/Signal",
            ""
        };
        method.Invoke(null, localArgs);
        Assert.AreEqual("ws://127.0.0.1:9001/Signal", localArgs[2]);
        Assert.AreEqual("http://127.0.0.1:3001/telemetry/webrtc", localArgs[3]);
    }
}
