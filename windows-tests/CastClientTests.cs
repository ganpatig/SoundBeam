using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using SoundBeam.Speakers.Streaming;

namespace SoundBeam.Tests;

/// <summary>
/// The Cast sender against a pretend Chromecast on this PC: a TLS server with a self-signed certificate, as real
/// ones have, speaking the Cast v2 framing. Its media player answers LOAD the way each test says.
/// </summary>
public class CastClientTests
{
    private const string Media = "urn:x-cast:com.google.cast.media";
    private const string ReceiverNs = "urn:x-cast:com.google.cast.receiver";

    /// <summary>A pretend Chromecast running the Default Media Receiver once asked to.</summary>
    private sealed class FakeCast : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly X509Certificate2 _cert;
        private readonly object _write = new();
        private SslStream? _ssl;
        private bool _running;

        /// <summary>"namespace type destination" of everything the sender sent, in order.</summary>
        public readonly List<string> Got = [];

        /// <summary>What the media player does with LOAD: gets the request, sends its answers through <see cref="Send"/>.</summary>
        public Action<FakeCast, JsonObject>? OnLoad;

        public FakeCast()
        {
            using var rsa = RSA.Create(2048);
            var req = new CertificateRequest("CN=Pretend Chromecast", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using X509Certificate2 c = req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(1));
            _cert = X509CertificateLoader.LoadPkcs12(c.Export(X509ContentType.Pfx), null);
            _listener.Start();
            new Thread(Serve) { IsBackground = true, Name = "Pretend Chromecast" }.Start();
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        private void Serve()
        {
            try
            {
                using TcpClient tcp = _listener.AcceptTcpClient();
                _ssl = new SslStream(tcp.GetStream());
                _ssl.AuthenticateAsServer(_cert);
                var len = new byte[4];
                while (true)
                {
                    _ssl.ReadExactly(len);
                    var buf = new byte[BinaryPrimitives.ReadInt32BigEndian(len)];
                    _ssl.ReadExactly(buf);
                    Dictionary<int, string> f = CastClient.ParseFields(buf);
                    JsonObject m = JsonNode.Parse(f[6])!.AsObject();
                    string type = m["type"]!.GetValue<string>();
                    lock (Got) Got.Add($"{f[4][(f[4].LastIndexOf('.') + 1)..]} {type} {f[3]}");
                    Answer(f[4], f[3], type, m);
                }
            }
            catch
            {
                // The sender hung up.
            }
        }

        private void Answer(string ns, string to, string type, JsonObject m)
        {
            int id = m["requestId"]?.GetValue<int>() ?? 0;
            switch (type)
            {
                case "PING":
                    Send("urn:x-cast:com.google.cast.tp.heartbeat", "receiver-0", new JsonObject { ["type"] = "PONG" });
                    break;
                case "GET_STATUS" when ns == ReceiverNs:
                    Status(id);
                    break;
                case "LAUNCH":
                    _running = true;
                    Status(id);
                    break;
                case "STOP":
                    _running = false;
                    Status(id);
                    break;
                case "LOAD" when to == "t1":
                    OnLoad?.Invoke(this, m);
                    break;
            }
        }

        /// <summary>RECEIVER_STATUS: the Default Media Receiver if it runs.</summary>
        public void Status(int requestId = 0)
        {
            var apps = new JsonArray();
            if (_running)
                apps.Add(new JsonObject { ["appId"] = "CC1AD845", ["sessionId"] = "s1", ["transportId"] = "t1", ["displayName"] = "Default Media Receiver" });
            Send(ReceiverNs, "receiver-0", new JsonObject
            {
                ["type"] = "RECEIVER_STATUS",
                ["requestId"] = requestId,
                ["status"] = new JsonObject { ["applications"] = apps, ["volume"] = new JsonObject { ["level"] = 0.79 } },
            });
        }

        /// <summary>Someone else's app took the speaker: the media player is gone.</summary>
        public void OtherAppStarted()
        {
            _running = false;
            Status();
        }

        public void Send(string ns, string from, JsonObject msg)
        {
            byte[] frame = CastClient.Frame(from, "sender-0", ns, msg.ToJsonString());
            lock (_write)
            {
                _ssl!.Write(frame);
                _ssl.Flush();
            }
        }

        public static JsonObject MediaStatus(int requestId, string state, string? idleReason = null, string? url = null, int session = 7)
        {
            var s = new JsonObject { ["mediaSessionId"] = session, ["playerState"] = state };
            if (idleReason != null) s["idleReason"] = idleReason;
            if (url != null) s["media"] = new JsonObject { ["contentId"] = url };
            return new JsonObject { ["type"] = "MEDIA_STATUS", ["requestId"] = requestId, ["status"] = new JsonArray(s) };
        }

        public void Dispose()
        {
            try { _ssl?.Dispose(); } catch { }
            _listener.Stop();
        }
    }

    private static void Plays(FakeCast f, JsonObject load)
    {
        int id = load["requestId"]!.GetValue<int>();
        string url = load["media"]!["contentId"]!.GetValue<string>();
        f.Send(Media, "t1", FakeCast.MediaStatus(id, "BUFFERING", url: url));
        f.Send(Media, "t1", FakeCast.MediaStatus(0, "PLAYING"));
    }

    private static CastClient Connect(FakeCast f, List<string>? log = null)
    {
        var c = new CastClient("127.0.0.1", f.Port, m => { if (log != null) lock (log) log.Add(m); });
        c.Connect();
        return c;
    }

    [Fact]
    public void ConnectsOverTlsAndReadsTheStatus()
    {
        // 0.8.3 failed here: it gave .NET the certificate check twice, which .NET refuses before connecting.
        using var f = new FakeCast();
        var c = Connect(f);
        JsonObject? s = c.GetStatus(TimeSpan.FromSeconds(5));
        Assert.Equal(0.79, s?["volume"]?["level"]?.GetValue<double>());
        c.Close();
    }

    [Fact]
    public void StartsThePlayerAndReturnsOnceItPlays()
    {
        using var f = new FakeCast { OnLoad = Plays };
        var c = Connect(f);
        c.Load("http://10.0.0.5:8765/stream.aac", "audio/aac", "Song", "Artist", null);
        lock (f.Got)
        {
            Assert.Contains("connection CONNECT receiver-0", f.Got);
            Assert.Contains("receiver LAUNCH receiver-0", f.Got);
            Assert.Contains("connection CONNECT t1", f.Got);
            Assert.Contains("media LOAD t1", f.Got);
        }
        c.Stop();
        Thread.Sleep(200);
        lock (f.Got) Assert.Contains("receiver STOP receiver-0", f.Got);
    }

    [Fact]
    public void AFormatTheSpeakerCantPlayIsReportedSoAnotherCanBeTried()
    {
        using var f = new FakeCast
        {
            OnLoad = (f, load) =>
            {
                int id = load["requestId"]!.GetValue<int>();
                if (load["media"]!["contentType"]!.GetValue<string>() == "audio/aac")
                {
                    f.Send(Media, "t1", FakeCast.MediaStatus(0, "IDLE", "ERROR"));
                    f.Send(Media, "t1", new JsonObject { ["type"] = "LOAD_FAILED", ["requestId"] = id, ["detailedErrorCode"] = 104 });
                }
                else Plays(f, load);
            },
        };
        var c = Connect(f);
        var e = Assert.Throws<CastException>(() => c.Load("http://10.0.0.5:8765/stream.aac", "audio/aac", "Song", null, null));
        Assert.True(e.Format);
        Assert.Contains("can't play this kind of audio", e.Message);
        Assert.Contains("104", e.Message);
        c.Load("http://10.0.0.5:8765/stream.wav", "audio/wav", "Song", null, null);   // the WAV stream then plays
        c.Stop();
    }

    [Fact]
    public void AStreamTheSpeakerCantFetchIsReportedWithTheReason()
    {
        // What the phone's wrong address did: the speaker tries, fails after a while, and says so.
        using var f = new FakeCast
        {
            OnLoad = (f, load) =>
            {
                int id = load["requestId"]!.GetValue<int>();
                string url = load["media"]!["contentId"]!.GetValue<string>();
                f.Send(Media, "t1", FakeCast.MediaStatus(id, "BUFFERING", url: url));
                f.Send(Media, "t1", FakeCast.MediaStatus(0, "IDLE", "ERROR"));
            },
        };
        var c = Connect(f);
        var e = Assert.Throws<CastException>(() => c.Load("http://10.99.0.2:8765/stream.aac", "audio/aac", "Song", null, null));
        Assert.Contains("couldn't play the audio", e.Message);
        c.Close();
    }

    [Fact]
    public async Task AnEndedEarlierSessionOfTheSameStreamIsNotTakenForTheNewOne()
    {
        // A reconnect loads the same address again, and the speaker reports its earlier session ending as the new one starts
        using var f = new FakeCast
        {
            OnLoad = (f, load) =>
            {
                string url = load["media"]!["contentId"]!.GetValue<string>();
                f.Send(Media, "t1", FakeCast.MediaStatus(0, "IDLE", "INTERRUPTED", url, session: 6));
                Plays(f, load);
            },
        };
        var c = Connect(f);
        var ended = new TaskCompletionSource<(string, bool)>();
        c.Closed += (why, byTheSpeaker) => ended.TrySetResult((why, byTheSpeaker));
        c.Load("http://10.0.0.5:8765/stream.aac", "audio/aac", "Song", null, null);
        await Task.Delay(300);
        Assert.False(ended.Task.IsCompleted);
        c.Stop();
    }

    [Fact]
    public void ASpeakerThatNeverAnswersTimesOut()
    {
        TimeSpan was = CastClient.LoadTimeout;
        CastClient.LoadTimeout = TimeSpan.FromSeconds(1);
        try
        {
            using var f = new FakeCast { OnLoad = (_, _) => { } };
            var c = Connect(f);
            var e = Assert.Throws<CastException>(() => c.Load("http://10.0.0.5:8765/stream.aac", "audio/aac", "Song", null, null));
            Assert.Equal("the speaker didn't answer the request to play", e.Message);
            c.Close();
        }
        finally
        {
            CastClient.LoadTimeout = was;
        }
    }

    [Fact]
    public async Task AnotherAppTakingOverEndsPlaybackWithoutStoppingIt()
    {
        using var f = new FakeCast { OnLoad = Plays };
        var c = Connect(f);
        var ended = new TaskCompletionSource<(string, bool)>();
        c.Closed += (why, byTheSpeaker) => ended.TrySetResult((why, byTheSpeaker));
        c.Load("http://10.0.0.5:8765/stream.aac", "audio/aac", "Song", null, null);
        f.Send(Media, "t1", FakeCast.MediaStatus(0, "IDLE", "INTERRUPTED"));
        Assert.Equal(("another app took over the speaker", true), await ended.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        c.Stop();   // must not stop the other app's player
        await Task.Delay(200);
        lock (f.Got) Assert.DoesNotContain("receiver STOP receiver-0", f.Got);
    }

    [Fact]
    public async Task ThePlayerClosingEndsPlayback()
    {
        using var f = new FakeCast { OnLoad = Plays };
        var c = Connect(f);
        var ended = new TaskCompletionSource<(string, bool)>();
        c.Closed += (why, byTheSpeaker) => ended.TrySetResult((why, byTheSpeaker));
        c.Load("http://10.0.0.5:8765/stream.aac", "audio/aac", "Song", null, null);
        f.OtherAppStarted();
        Assert.True((await ended.Task.WaitAsync(TimeSpan.FromSeconds(5))).Item2);
        c.Close();
    }

    [Fact]
    public async Task AStreamThatStopsArrivingIsADropOut()
    {
        using var f = new FakeCast { OnLoad = Plays };
        var c = Connect(f);
        var ended = new TaskCompletionSource<(string, bool)>();
        c.Closed += (why, byTheSpeaker) => ended.TrySetResult((why, byTheSpeaker));
        c.Load("http://10.0.0.5:8765/stream.aac", "audio/aac", "Song", null, null);
        f.Send(Media, "t1", FakeCast.MediaStatus(0, "IDLE", "FINISHED"));
        // A drop-out: reconnected, not given up
        Assert.Equal(("the audio stopped reaching the speaker", false), await ended.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        c.Close();
    }

    [Theory]
    [InlineData("""{"type":"LOAD_FAILED","detailedErrorCode":104}""", "can't play this kind of audio", true)]
    [InlineData("""{"type":"LOAD_FAILED","detailedErrorCode":301}""", "couldn't fetch the audio", false)]
    [InlineData("""{"type":"LOAD_CANCELLED"}""", "another app took over", false)]
    [InlineData("""{"type":"INVALID_REQUEST","reason":"INVALID_PARAMS"}""", "INVALID_PARAMS", false)]
    public void ErrorsAreExplained(string json, string says, bool format)
    {
        var (text, f) = CastClient.Explain(JsonNode.Parse(json)!.AsObject());
        Assert.Contains(says, text);
        Assert.Equal(format, f);
    }
}
