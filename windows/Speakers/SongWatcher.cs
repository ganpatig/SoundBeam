using System.Windows.Media.Imaging;
using SoundBeam.Speakers.Audio;
using SoundBeam.Speakers.Streaming;
using Windows.Media.Control;

namespace SoundBeam.Speakers;

/// <summary>
/// The playing song as Windows' media controls tell it (the app in the volume flyout): title, artist, album, cover and
/// position, for speakers and TVs that show them. Windows pushes every change; nothing is polled. Only runs while
/// SoundBeam plays on speakers.
/// </summary>
sealed class SongWatcher : IDisposable
{
    readonly Action<NowPlaying> changed;
    readonly object gate = new();
    GlobalSystemMediaTransportControlsSessionManager? mgr;
    GlobalSystemMediaTransportControlsSession? current;
    string? artFor;
    byte[]? art;
    bool disposed;
    int version;

    public SongWatcher(Action<NowPlaying> changed)
    {
        this.changed = changed;
        _ = Start();
    }

    public NowPlaying? Song { get; private set; }

    async Task Start()
    {
        try
        {
            var m = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            lock (gate)
            {
                if (disposed) return;
                mgr = m;
                m.CurrentSessionChanged += OnSessionChanged;
            }
            Follow(m.GetCurrentSession());
        }
        catch (Exception e) { Log.Write("speakers: song info unavailable: " + e.Message); }
    }

    void OnSessionChanged(GlobalSystemMediaTransportControlsSessionManager m, CurrentSessionChangedEventArgs _) => Follow(m.GetCurrentSession());

    /// <summary>Listens to the app Windows shows in its media controls (it changes when another app starts playing).</summary>
    void Follow(GlobalSystemMediaTransportControlsSession? s)
    {
        lock (gate)
        {
            if (disposed || ReferenceEquals(s, current)) return;
            if (current != null) Unhook(current);
            current = s;
            if (s != null)
            {
                s.MediaPropertiesChanged += OnProps;
                s.PlaybackInfoChanged += OnPlayback;
                s.TimelinePropertiesChanged += OnTimeline;
            }
        }
        _ = Read();
    }

    void Unhook(GlobalSystemMediaTransportControlsSession s)
    {
        try
        {
            s.MediaPropertiesChanged -= OnProps;
            s.PlaybackInfoChanged -= OnPlayback;
            s.TimelinePropertiesChanged -= OnTimeline;
        }
        catch { } // the app closed
    }

    void OnProps(GlobalSystemMediaTransportControlsSession s, MediaPropertiesChangedEventArgs e) => _ = Read();
    void OnPlayback(GlobalSystemMediaTransportControlsSession s, PlaybackInfoChangedEventArgs e) => _ = Read();
    void OnTimeline(GlobalSystemMediaTransportControlsSession s, TimelinePropertiesChangedEventArgs e) => _ = Read();

    async Task Read()
    {
        GlobalSystemMediaTransportControlsSession? s;
        int v;
        lock (gate)
        {
            s = current;
            v = ++version;
        }
        if (s == null) return;
        try
        {
            var props = await s.TryGetMediaPropertiesAsync();
            var playback = s.GetPlaybackInfo();
            var timeline = s.GetTimelineProperties();
            string key = $"{s.SourceAppUserModelId}|{props?.Title}|{props?.Artist}|{props?.AlbumTitle}";
            byte[]? cover = art;
            if (key != artFor)
            {
                cover = props?.Thumbnail is { } thumb ? await Jpeg(thumb) : null;
                lock (gate)
                {
                    artFor = key;
                    art = cover;
                }
            }
            double now = LoopbackFeed.Now;
            double duration = 0, position = 0, at = now;
            if (timeline != null && timeline.EndTime > timeline.StartTime)
            {
                duration = (timeline.EndTime - timeline.StartTime).TotalSeconds;
                position = (timeline.Position - timeline.StartTime).TotalSeconds;
                // The position is as of the app's last update.
                if (timeline.LastUpdatedTime > DateTimeOffset.MinValue)
                    at = now - Math.Clamp((DateTimeOffset.Now - timeline.LastUpdatedTime).TotalSeconds, 0, 3600);
            }
            bool playing = playback?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            var song = new NowPlaying(Blank(props?.Title), Blank(props?.Artist), Blank(props?.AlbumTitle), duration, position, at, playing, cover);
            lock (gate)
            {
                if (disposed || v != version) return; // a newer read is on its way
                if (Song is { } old && old.Key == song.Key && old.Playing == song.Playing
                    && Math.Abs(old.PositionAtTime(now) - song.PositionAtTime(now)) < 2) return; // nothing a speaker would show differently
                Song = song;
            }
            changed(song);
        }
        catch (Exception e) { Log.Write("speakers: song info: " + e.Message); }
    }

    static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    /// <summary>The cover as a JPEG of at most 600 px (AirPlay wants JPEG; apps hand over PNG too).</summary>
    static async Task<byte[]?> Jpeg(Windows.Storage.Streams.IRandomAccessStreamReference thumb)
    {
        try
        {
            using var ras = await thumb.OpenReadAsync();
            using var src = ras.AsStreamForRead();
            var ms = new MemoryStream();
            await src.CopyToAsync(ms);
            byte[] bytes = ms.ToArray();
            if (bytes.Length == 0) return null;
            return await Task.Run(() =>
            {
                var frame = BitmapDecoder.Create(new MemoryStream(bytes), BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
                bool jpeg = bytes.Length > 2 && bytes[0] == 0xFF && bytes[1] == 0xD8;
                double scale = Math.Min(1, 600.0 / Math.Max(frame.PixelWidth, frame.PixelHeight));
                if (jpeg && scale >= 1) return bytes;
                BitmapSource img = scale < 1 ? new TransformedBitmap(frame, new System.Windows.Media.ScaleTransform(scale, scale)) : frame;
                var enc = new JpegBitmapEncoder { QualityLevel = 88 };
                enc.Frames.Add(BitmapFrame.Create(img));
                var outMs = new MemoryStream();
                enc.Save(outMs);
                return outMs.ToArray();
            });
        }
        catch (Exception e)
        {
            Log.Write("speakers: cover: " + e.Message);
            return null;
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            if (current != null) Unhook(current);
            current = null;
            if (mgr != null) try { mgr.CurrentSessionChanged -= OnSessionChanged; } catch { }
            mgr = null;
        }
    }
}
