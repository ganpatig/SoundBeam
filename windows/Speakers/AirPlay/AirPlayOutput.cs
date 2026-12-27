using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using SoundBeam.Speakers.Discovery;
using SoundBeam.Speakers.Streaming;

namespace SoundBeam.Speakers.AirPlay;

/// <summary>
/// One AirPlay receiver. AirPlay 2 receivers are paired (transient, or PIN for Apple TV), the control
/// channel is encrypted and audio packets are ChaCha20-Poly1305 sealed. AirPlay 1 (RAOP) receivers get
/// the classic ANNOUNCE / SETUP / RECORD flow with unencrypted ALAC. An AirPlay 2 speaker that stalls
/// during setup is retried over AirPlay 1, and Sonos speakers go straight to AirPlay 1, the way the phone
/// has played on a Sonos Move 2 (see <see cref="PrefersAirPlay1"/>).
/// </summary>
public sealed class AirPlayOutput : NetOutput
{
    private const string Plist = "application/x-apple-binary-plist";
    private const long FlagPin = 1L << 3, FlagPassword = 1L << 7, FlagOneTimePairing = 1L << 9;

    /// <summary>Also the number its remote control has to name, so it mustn't be one that can be guessed.</summary>
    private readonly long _sessionId = System.Security.Cryptography.RandomNumberGenerator.GetInt32(1, int.MaxValue);
    private bool _v2;
    private bool _fallback;
    private string _step = "connect";
    private RtspConnection? _rtsp;
    private string _sessionUrl = "";
    private Socket? _data;
    private int _remoteControlPort;
    private byte[]? _audioKey;
    private ChaChaKey? _audioCipher;
    private volatile bool _active;
    private byte[]? _silent;
    private TcpClient? _events;
    private UpnpRenderer? _twin;
    /// <summary>The speaker's UPnP volume and AirPlay's are the same number: known for Sonos, else found out by trying.</summary>
    private volatile bool _sameScale;
    private int _scaleTries;
    private volatile bool _canSetVolume;

    public AirPlayOutput(NetDevice device) : base(device) => _v2 = device.Protocol == NetProtocol.AirPlay2;

    public override double MinDelaySeconds => Session?.Options.AirPlayBufferSeconds ?? 0.5;

    public IPAddress? RemoteAddress { get; private set; }

    /// <summary>Whether this receiver ended up on AirPlay 2 (false after a fallback to AirPlay 1).</summary>
    public bool IsAirPlay2 => _v2;

    /// <summary>What the speaker's remote control requests have to carry (the Active-Remote header).</summary>
    internal string RemoteId => _sessionId.ToString(CultureInfo.InvariantCulture);

    protected override void Start()
    {
        RemoteAddress = Dns.GetHostAddresses(Device.Host).First(a => a.AddressFamily == AddressFamily.InterNetwork);
        int? raopPort = int.TryParse(Device.TxtValue("raopport"), out int rp) ? rp : null;
        _twin = Session.Options.Twin(Device);
        _sameScale = _twin?.IsSonos == true;
        Session.StartRemoteControl(Device.Host); // announced before the speaker looks for it

        if (_v2 && raopPort != null && (Session.Options.NeedsAirPlay1(Device) || PrefersAirPlay1(Device)))
        {
            _v2 = false;
            _fallback = true;
            RunStep(() => { Connect(raopPort.Value); StartV1(); });
        }
        else if (!_v2)
        {
            RunStep(() => { Connect(Device.Port); StartV1(); });
        }
        else
        {
            try
            {
                RunStep(() => { Connect(Device.Port); StartV2(); });
            }
            catch (Exception e) when (!Stopping && raopPort != null && !(e is PairingException { NeedsPin: true }))
            {
                // Some AirPlay 2 speakers stall on parts of the AirPlay 2 setup.
                // Retry the same speaker with classic AirPlay 1, which they also accept.
                Session.Log($"{Device.Name}: AirPlay 2 failed ({e.Message}); trying AirPlay 1");
                string first = e.Message;
                ResetSession();
                _v2 = false;
                _fallback = true;
                try
                {
                    RunStep(() => { Connect(raopPort.Value); StartV1(); });
                    Session.Options.NoteAirPlay1(Device);
                }
                catch (Exception e2)
                {
                    throw new IOException($"AirPlay 2 ({first}), AirPlay 1 ({e2.Message})");
                }
            }
        }
        if (Stopping) return;
        SettleVolume();
        Session.AirPlay.Activate(this);
        _active = true;
        Session.Log($"{Device.Name}: playing over AirPlay {(_v2 ? "2" : "1")}");
        StartKeepAlive();
    }

    /// <summary>Runs <paramref name="block"/>, labelling any failure with the protocol step it happened in.</summary>
    private void RunStep(Action block)
    {
        try
        {
            block();
        }
        catch (PairingException e)
        {
            throw new PairingException($"{_step}: {e.Message}", e.NeedsPin);
        }
        catch (Exception e)
        {
            string why = e is SocketException or IOException { InnerException: SocketException } ? "no reply from the speaker" : e.Message;
            throw new IOException($"{_step}: {why}", e);
        }
    }

    private void Connect(int port)
    {
        _step = "connect";
        _rtsp = OpenRtsp(port);
        _sessionUrl = $"rtsp://{_rtsp.LocalAddress}/{_sessionId}";
    }

    private void ResetSession()
    {
        _rtsp?.Dispose();
        _rtsp = null;
        _data?.Dispose();
        _data = null;
        _remoteControlPort = 0;
        _audioKey = null;
        _songKey = null;
        Interlocked.Exchange(ref _audioCipher, null)?.Dispose();
    }

    private RtspConnection OpenRtsp(int port)
    {
        var c = new RtspConnection(Device.Host, port);
        c.Connect();
        string clientId = Session.Options.Identity.PairingId;
        c.CommonHeaders["User-Agent"] = "AirPlay/381.13";
        c.CommonHeaders["Client-Instance"] = clientId;
        c.CommonHeaders["DACP-ID"] = clientId;
        c.CommonHeaders["Active-Remote"] = RemoteId;
        return c;
    }

    // ------------------------------------------------------------------------------ AirPlay 2

    private void StartV2()
    {
        RtspConnection rtsp = _rtsp!;
        _step = "GET /info";
        RtspResponse info = rtsp.Request("GET", "/info");
        long flags = 0;
        if (info.Ok)
        {
            try { flags = (Bplist.Decode(info.Body) as Dictionary<string, object?>)?.GetValueOrDefault("statusFlags") as long? ?? 0; } catch { }
        }
        bool needsPin = (flags & (FlagPin | FlagPassword | FlagOneTimePairing)) != 0;
        PairingIdentity identity = Session.Options.Identity;
        _step = "pairing";
        byte[] secret;
        if (needsPin)
        {
            secret = PinPairAndVerify(identity);
        }
        else
        {
            try
            {
                secret = Pairing.Transient(rtsp);
            }
            catch (PairingException e) when (e.NeedsPin)
            {
                // Reconnect: the receiver may have dropped the half-done transient attempt.
                rtsp.Dispose();
                _rtsp = rtsp = OpenRtsp(Device.Port);
                secret = PinPairAndVerify(identity);
            }
        }
        rtsp.EnableEncryption(secret);
        _audioKey = secret.AsSpan(0, 32).ToArray();
        _audioCipher = new ChaChaKey(_audioKey);

        // Sender description as iOS sends it; some receivers won't answer a bare request.
        _step = "SETUP session";
        var setupSession = rtsp.Request("SETUP", _sessionUrl, Bplist.Encode(new Dictionary<string, object?>
        {
            ["deviceID"] = identity.DeviceIdColon,
            ["macAddress"] = identity.DeviceIdColon,
            ["sessionUUID"] = Guid.NewGuid().ToString().ToUpperInvariant(),
            ["groupUUID"] = Guid.NewGuid().ToString().ToUpperInvariant(),
            ["groupContainsGroupLeader"] = false,
            ["name"] = Session.Options.SenderName,
            ["model"] = "Windows",
            ["sourceVersion"] = "366.0",
            ["timingPort"] = Session.AirPlay.TimingPort,
            ["timingProtocol"] = "NTP",
        }), Plist);
        if (!setupSession.Ok) throw new IOException($"rejected (RTSP {setupSession.Status})");
        OpenEvents(setupSession.Body);

        long latency = (long)(Session.AirPlay.BufferSeconds * AirPlayTimeline.Rate);
        var stream = new Dictionary<string, object?>
        {
            ["audioFormat"] = 0x40000,          // ALAC 44100/16/2
            ["audioMode"] = "default",
            ["controlPort"] = Session.AirPlay.ControlPort,
            ["ct"] = 2,                         // ALAC
            ["isMedia"] = true,
            ["latencyMax"] = Math.Max(88200L, latency + 22050),
            ["latencyMin"] = Math.Min(11025L, latency),
            ["shk"] = _audioKey,
            ["spf"] = 352,
            ["sr"] = AirPlayTimeline.Rate,
            ["type"] = 96,                      // real-time audio
            ["supportsDynamicStreamID"] = false,
            ["streamConnectionID"] = _sessionId,
        };
        _step = "SETUP stream";
        var setupStream = rtsp.Request("SETUP", _sessionUrl,
            Bplist.Encode(new Dictionary<string, object?> { ["streams"] = new List<object?> { stream } }), Plist);
        if (!setupStream.Ok) throw new IOException($"rejected (RTSP {setupStream.Status})");
        var resp = Bplist.Decode(setupStream.Body) as Dictionary<string, object?>;
        var s0 = (resp?.GetValueOrDefault("streams") as List<object?>)?.FirstOrDefault() as Dictionary<string, object?>;
        int dataPort = (int)(s0?.GetValueOrDefault("dataPort") as long? ?? 0);
        _remoteControlPort = (int)(s0?.GetValueOrDefault("controlPort") as long? ?? 0);
        Session.Log($"{Device.Name}: stream SETUP reply [{string.Join(", ", s0?.Select(kv => $"{kv.Key}={kv.Value}") ?? [])}]");
        if (dataPort == 0) throw new IOException("Receiver did not return a data port");
        OpenData(dataPort);

        // RECORD comes last, after the stream is set up (as pyatv does); receivers wait for it before playing.
        _step = "RECORD";
        var (seq, rtp) = Session.AirPlay.NextPosition();
        var record = rtsp.Request("RECORD", _sessionUrl, headers: new Dictionary<string, string>
        {
            ["X-Apple-ProtocolVersion"] = "1",
            ["Range"] = "npt=0-",
            ["RTP-Info"] = $"seq={seq};rtptime={rtp}",
        });
        if (!record.Ok) throw new IOException($"rejected (RTSP {record.Status})");
        LogLatency(record);
    }

    /// <summary>
    /// AirPlay 2 receivers expect the sender to open their event channel (the "eventPort" in the session
    /// SETUP reply); some will not go on to play until it is open. Events are not needed, so it is only kept open.
    /// </summary>
    private void OpenEvents(byte[] setupReply)
    {
        try
        {
            var reply = Bplist.Decode(setupReply) as Dictionary<string, object?>;
            int port = (int)(reply?.GetValueOrDefault("eventPort") as long? ?? 0);
            Session.Log($"{Device.Name}: session SETUP reply keys [{string.Join(", ", reply?.Keys ?? Enumerable.Empty<string>())}], event port {port}");
            if (port == 0) return;
            var events = new TcpClient();
            events.Connect(RemoteAddress!, port);
            _events = events;
            new Thread(() =>
            {
                var buf = new byte[4096];
                try
                {
                    NetworkStream st = events.GetStream();
                    while (!Stopping && st.Read(buf) > 0) { }
                }
                catch
                {
                }
            }) { IsBackground = true, Name = "AirPlay events" }.Start();
        }
        catch (Exception ex)
        {
            Session.Log($"{Device.Name}: event channel: {ex.Message}");
        }
    }

    private byte[] PinPairAndVerify(PairingIdentity identity)
    {
        RtspConnection rtsp = _rtsp!;
        PairedAccessory? accessory = Session.Options.LoadPairing(Device.Id);
        if (accessory == null)
        {
            Func<NetDevice, string?> ask = Session.Options.AskPin ?? throw new PairingException("Receiver requires a PIN", needsPin: true);
            if (!Session.Options.MayAskPin(Device)) throw new PairingException("Receiver requires a PIN", needsPin: true);
            Pairing.PinStart(rtsp);
            SetState(OutputState.WaitingForPin);
            string pin = ask(Device) ?? throw new IOException("Pairing cancelled");
            SetState(OutputState.Connecting);
            accessory = Pairing.PinSetup(rtsp, pin, identity);
            Session.Options.SavePairing(Device.Id, accessory);
        }
        try
        {
            return Pairing.Verify(rtsp, identity, accessory);
        }
        catch (PairingException e) when (e.NeedsPin)
        {
            Session.Options.SavePairing(Device.Id, null);
            throw;
        }
    }

    /// <summary>
    /// Every 2 s, as iOS does (and the phone): AirPlay 2 gets POST /feedback, AirPlay 1 an OPTIONS request.
    /// Keeps the receiver's session alive and notices quickly when the speaker stops answering.
    /// </summary>
    private void StartKeepAlive()
    {
        bool v2 = _v2;
        new Thread(() =>
        {
            while (!Stopping)
            {
                Thread.Sleep(2000);
                if (Stopping) break;
                try
                {
                    if (v2) _rtsp?.Request("POST", "/feedback");
                    else _rtsp?.Request("OPTIONS", "*");
                }
                catch (Exception e)
                {
                    if (Stopping) break;
                    Session.Log($"{Device.Name}: AirPlay keep-alive: {e.Message}{(e.InnerException is { } i ? $" ({i.Message})" : "")}");
                    SetState(OutputState.Failed, "connection lost");
                    break;
                }
            }
        }) { IsBackground = true, Name = "AirPlay keep-alive" }.Start();
    }

    // ------------------------------------------------------------------------------ AirPlay 1

    private void StartV1()
    {
        RtspConnection rtsp = _rtsp!;
        if (_fallback || NeedsAuthSetup())
        {
            // Sonos and some AirPort firmware reject ANNOUNCE (403) unless auth-setup came first.
            // Send the "no encryption" flag plus a Curve25519 public key and ignore the reply.
            _step = "auth-setup";
            rtsp.Request("POST", "/auth-setup", [1, .. Crypto.X25519KeyPairNew().Public], "application/octet-stream");
        }
        _step = "ANNOUNCE";
        string local = rtsp.LocalAddress;
        string sdp = "v=0\r\n" +
            $"o=iTunes {_sessionId} 0 IN IP4 {local}\r\n" +
            "s=iTunes\r\n" +
            $"c=IN IP4 {Device.Host}\r\n" +
            "t=0 0\r\n" +
            "m=audio 0 RTP/AVP 96\r\n" +
            "a=rtpmap:96 AppleLossless\r\n" +
            "a=fmtp:96 352 0 16 40 10 14 2 255 0 0 44100\r\n";
        var announce = rtsp.Request("ANNOUNCE", _sessionUrl, Encoding.ASCII.GetBytes(sdp), "application/sdp");
        if (!announce.Ok) throw new IOException($"rejected (RTSP {announce.Status})");

        _step = "SETUP";
        var setup = rtsp.Request("SETUP", _sessionUrl, headers: new Dictionary<string, string>
        {
            ["Transport"] = "RTP/AVP/UDP;unicast;interleaved=0-1;mode=record;" +
                $"control_port={Session.AirPlay.ControlPort};timing_port={Session.AirPlay.TimingPort}",
        });
        if (!setup.Ok) throw new IOException($"rejected (RTSP {setup.Status})");
        if (setup.Header("Session")?.Split(';')[0].Trim() is { Length: > 0 } sess) rtsp.CommonHeaders["Session"] = sess;
        string transport = setup.Header("Transport") ?? "";
        int Param(string name) => Regex.Match(transport, name + @"=(\d+)") is { Success: true } m ? int.Parse(m.Groups[1].Value) : 0;
        int dataPort = Param("server_port");
        _remoteControlPort = Param("control_port");
        if (dataPort == 0) throw new IOException("Receiver did not return a server port");
        OpenData(dataPort);

        _step = "RECORD";
        var (seq, rtp) = Session.AirPlay.NextPosition();
        var record = rtsp.Request("RECORD", _sessionUrl, headers: new Dictionary<string, string>
        {
            ["Range"] = "npt=0-",
            ["RTP-Info"] = $"seq={seq};rtptime={rtp}",
        });
        if (!record.Ok) throw new IOException($"rejected (RTSP {record.Status})");
        LogLatency(record);
    }

    /// <summary>The speaker's own output latency (frames), as its RECORD reply states it: helps choose the AirPlay buffer.</summary>
    private void LogLatency(RtspResponse record)
    {
        if (record.Header("Audio-Latency") is { } frames) Session.Log($"{Device.Name}: speaker's own latency {frames} frames");
    }

    /// <summary>Features bit 26 ("Authentication_8") or a Sonos speaker means auth-setup is expected.</summary>
    private bool NeedsAuthSetup()
    {
        string? f = (Device.TxtValue("features") ?? Device.TxtValue("ft"))?.Split(',')[0].Trim();
        long features = f != null && long.TryParse(f.Replace("0x", "", StringComparison.OrdinalIgnoreCase), NumberStyles.HexNumber, null, out long v) ? v : 0;
        return (features & (1L << 26)) != 0 || IsSonos(Device);
    }

    private static bool IsSonos(NetDevice d) =>
        d.TxtValue("manufacturer")?.Contains("Sonos", StringComparison.OrdinalIgnoreCase) == true
        || d.Model?.Contains("Sonos", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// An AirPlay 2 speaker that plays over AirPlay 1 from the start: Sonos, when it also offers AirPlay 1. The phone
    /// has only ever played on a Sonos (a Move 2) over AirPlay 1, its AirPlay 2 setup stalls there; SoundBeam's AirPlay 2
    /// audio hasn't been heard on a Sonos yet.
    /// </summary>
    internal static bool PrefersAirPlay1(NetDevice d) =>
        d.Protocol == NetProtocol.AirPlay2 && int.TryParse(d.TxtValue("raopport"), out _) && IsSonos(d);

    private void OpenData(int port)
    {
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        s.Connect(new IPEndPoint(RemoteAddress!, port));
        _data = s;
    }

    // ------------------------------------------------------------------------------ streaming

    internal IPEndPoint? ControlTarget() =>
        RemoteAddress != null && _remoteControlPort > 0 ? new IPEndPoint(RemoteAddress, _remoteControlPort) : null;

    internal void SendPacket(int seq, byte[] plain)
    {
        if (!_active) return;
        Socket? sock = _data;
        if (sock == null) return;
        if (Muted)
        {
            byte[] silent = _silent ??= [.. plain.AsSpan(0, 12), .. Session.AirPlay.SilentPayload];
            plain.AsSpan(0, 12).CopyTo(silent);
            plain = silent;
        }
        byte[] out_;
        if (_audioCipher is { } key)
        {
            // Packets go out from the send thread and, for retransmits, the control thread.
            lock (key) out_ = Encrypt(key, seq, plain);
        }
        else out_ = plain;
        try { sock.Send(out_); } catch { }
    }

    /// <summary>AirPlay 2 realtime audio: ChaCha20-Poly1305 over the payload, AAD = timestamp + SSRC, nonce appended.</summary>
    public static byte[] Encrypt(ChaChaKey key, int seq, byte[] plain)
    {
        Span<byte> nonce = stackalloc byte[12];
        nonce.Clear();
        nonce[4] = (byte)seq;
        nonce[5] = (byte)(seq >> 8);
        int body = plain.Length - 12;
        var out_ = new byte[12 + body + 16 + 8];
        plain.AsSpan(0, 12).CopyTo(out_);
        key.Seal(nonce, plain.AsSpan(12), out_.AsSpan(12, body + 16), plain.AsSpan(4, 8));
        nonce.Slice(4, 8).CopyTo(out_.AsSpan(12 + body + 16));
        return out_;
    }

    public static byte[] Encrypt(byte[] key, int seq, byte[] plain)
    {
        using var k = new ChaChaKey(key);
        return Encrypt(k, seq, plain);
    }

    private readonly object _songGate = new();
    private string? _songKey;

    /// <summary>Title, artist, album and cover for the receiver's screen, and where the song is (its progress bar).</summary>
    protected internal override void OnSong(NowPlaying song)
    {
        if (!_active) return;
        Task.Run(() =>
        {
            lock (_songGate)
            {
                RtspConnection? rtsp = _rtsp;
                if (!_active || rtsp == null) return;
                try
                {
                    // What the receiver plays now was captured one delay ago.
                    double heard = Session.Now - DelaySeconds;
                    uint now = Session.AirPlay.RtpAt(heard);
                    var info = new Dictionary<string, string> { ["RTP-Info"] = $"rtptime={now}" };
                    if (song.Key != _songKey)
                    {
                        _songKey = song.Key;
                        rtsp.Request("SET_PARAMETER", _sessionUrl, Dmap(song), "application/x-dmap-tagged", info);
                        if (song.ArtJpeg is { } art) rtsp.Request("SET_PARAMETER", _sessionUrl, art, "image/jpeg", info);
                    }
                    if (song.DurationSeconds > 0)
                    {
                        uint start = unchecked(now - (uint)(long)(Math.Max(0, song.PositionAtTime(heard)) * AirPlayTimeline.Rate));
                        uint end = unchecked(start + (uint)(long)(song.DurationSeconds * AirPlayTimeline.Rate));
                        rtsp.Request("SET_PARAMETER", _sessionUrl, Encoding.ASCII.GetBytes($"progress: {start}/{now}/{end}\r\n"), "text/parameters", info);
                    }
                }
                catch (Exception e) { Session.Log($"{Device.Name}: song info: {e.Message}"); }
            }
        });
    }

    /// <summary>DMAP listing item: song name, artist, album.</summary>
    internal static byte[] Dmap(NowPlaying song)
    {
        var inner = new MemoryStream();
        void Tag(string name, string? value)
        {
            byte[] v = Encoding.UTF8.GetBytes(value ?? "");
            inner.Write(Encoding.ASCII.GetBytes(name));
            inner.Write([(byte)(v.Length >> 24), (byte)(v.Length >> 16), (byte)(v.Length >> 8), (byte)v.Length]);
            inner.Write(v);
        }
        Tag("minm", song.Title);
        Tag("asar", song.Artist);
        Tag("asal", song.Album);
        byte[] body = inner.ToArray();
        return [.. "mlit"u8, (byte)(body.Length >> 24), (byte)(body.Length >> 16), (byte)(body.Length >> 8), (byte)body.Length, .. body];
    }

    // AirPlay itself can't be asked for the volume. Its buttons come back through the remote control, but a Sonos and many
    // TVs and AV receivers also answer UPnP, which knows about every change. That only helps when its volume is on the same
    // scale as AirPlay's: else each reading would move the volume a little, on and on.
    protected override double VolumePollSeconds => _twin != null ? 2 : 0;
    protected override int? ReadVolume() => _sameScale && _twin is { } t ? Upnp.GetVolume(t) : null;

    /// <summary>
    /// Playing starts at the speaker's own volume if it can be read, else at the one used last. AirPlay wants to be told
    /// one before the sound starts (many speakers fall back to a volume of their own otherwise).
    /// </summary>
    private void SettleVolume()
    {
        _canSetVolume = true;
        TakeOverVolume();
        VolumeSent(Volume);
        try { Tell(Volume); } catch { }
    }

    protected override void ApplyVolume(int percent)
    {
        if (!_canSetVolume) return;
        Tell(percent);
        if (_twin is { } t && !_sameScale && percent is >= 5 and <= 95 && Interlocked.Increment(ref _scaleTries) <= 3) _ = CheckScale(t, percent);
    }

    /// <summary>Reads back over UPnP what AirPlay just set: the same number means UPnP's volume can be followed.</summary>
    private async Task CheckScale(UpnpRenderer t, int sent)
    {
        await Task.Delay(1500);
        if (Stopping || Volume != sent) return;
        int? back;
        try { back = await Task.Run(() => Upnp.GetVolume(t)); } catch { return; }
        if (back is not { } b || Stopping || Volume != sent) return;
        _sameScale = Math.Abs(b - sent) <= 2;
        Session.Log($"{Device.Name}: AirPlay set the volume to {sent} and the speaker's own says {b}" + (_sameScale ? "" : ": a different scale, so it isn't followed"));
    }

    private void Tell(int percent)
    {
        double db = percent <= 0 ? -144.0 : -30.0 + 30.0 * percent / 100.0;
        _rtsp?.Request("SET_PARAMETER", _sessionUrl,
            Encoding.ASCII.GetBytes(string.Format(CultureInfo.InvariantCulture, "volume: {0:F6}\r\n", db)), "text/parameters");
    }

    protected override void Stop()
    {
        // While it's still connecting, or after a drop-out, closing the connection says enough
        bool playing = _active && State != OutputState.Failed;
        _active = false;
        Session?.AirPlayIfStarted?.Deactivate(this);
        RtspConnection? rtsp = _rtsp;
        if (rtsp != null)
        {
            if (playing) try
            {
                rtsp.AnswerWithin(1500);
                if (_v2) rtsp.Request("TEARDOWN", _sessionUrl, Bplist.Encode(new Dictionary<string, object?>()), Plist);
                else rtsp.Request("TEARDOWN", _sessionUrl);
            }
            catch
            {
            }
            rtsp.Dispose();
        }
        _data?.Dispose();
        _events?.Dispose();
        Interlocked.Exchange(ref _audioCipher, null)?.Dispose();
    }
}
