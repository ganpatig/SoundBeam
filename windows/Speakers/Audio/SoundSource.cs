using SoundBeam.Speakers.Streaming;

namespace SoundBeam.Speakers.Audio;

/// <summary>Where the sound for the speakers comes from: this PC (<see cref="LoopbackFeed"/>), or a tone in the tests.</summary>
internal interface ISoundSource : IDisposable
{
    Equalizer Eq { get; }
    WavRecorder? Recorder { get; set; }
    /// <summary>Windows' output whose sound is taken.</summary>
    string? OutputId { get; }
    event Action<string?>? OutputChanged;
    /// <summary>For a phone that listens to a film: the sound as soon as it's there, at whatever rate it has, while <paramref name="wanted"/> says so.</summary>
    void AtOnce(Func<bool> wanted, Action<PcmBlock> sink);
    /// <summary>There has been something to hear lately (looked at only while someone wants it at once).</summary>
    bool Plays { get; }
    void Start();
}
