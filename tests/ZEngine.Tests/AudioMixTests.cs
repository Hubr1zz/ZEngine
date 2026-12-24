using System.Numerics;
using ZEngine.Audio;

namespace ZEngine.Tests;

/// <summary>
/// What comes out of the mixer (D28), measured on the offline miniaudio backend: distance, panning, Doppler, reverb,
/// echo, limits, pause, determinism, and no managed allocation. Nobody has to listen for these.
/// </summary>
public sealed class AudioMixTests
{
    private static readonly string Tone = OfflineAudio.Sound("gen:sine 480 1", "loop = 1");
    private static readonly string Ping = OfflineAudio.Sound("gen:ping 1000 0.2", "attenuation = none");

    [MiniaudioFact]
    public void LoudnessFollowsTheAttenuationCurve()
    {
        foreach (var model in (string[])["inverse", "linear", "exponential"])
        {
            using var audio = new OfflineAudio(("tone", OfflineAudio.Sound("gen:sine 480 1", "loop = 1", $"attenuation = {model}", "distance_min = 2", "distance_max = 50")));
            var curve = audio.Bank.Find("tone")!.Definition.Attenuation;
            var voice = audio.System.Play("tone", 0, 0, At(-2f));
            var reference = OfflineAudio.Rms(audio.Run(0.5f), 0, 0.2f, 0.5f);
            Assert.True(reference > 0.1f);
            foreach (var distance in (float[])[4f, 10f, 25f, 45f])
            {
                audio.System.Place(voice, At(-distance));
                var level = OfflineAudio.Rms(audio.Run(0.5f), 0, 0.2f, 0.5f);
                Assert.Equal(curve.Gain(distance), level / reference, 0.005f);
            }
        }
    }

    [MiniaudioFact]
    public void SoundsComeFromTheirSide()
    {
        using var audio = new OfflineAudio(("tone", Tone));
        var voice = audio.System.Play("tone", 0, 0, new VoicePlacement(new Vector3(5f, 0f, 0f)));
        var right = audio.Run(0.3f);
        Assert.True(OfflineAudio.Rms(right, 1, 0.1f, 0.3f) > 3f * OfflineAudio.Rms(right, 0, 0.1f, 0.3f));

        audio.System.Place(voice, At(-5f));
        var front = audio.Run(0.3f);
        Assert.Equal(OfflineAudio.Rms(front, 0, 0.1f, 0.3f), OfflineAudio.Rms(front, 1, 0.1f, 0.3f), 0.001f);

        // Turning the head to the right moves what was ahead to the left ear.
        audio.Forward = Vector3.UnitX;
        var turned = audio.Run(0.3f);
        Assert.True(OfflineAudio.Rms(turned, 0, 0.1f, 0.3f) > 3f * OfflineAudio.Rms(turned, 1, 0.1f, 0.3f));
    }

    [MiniaudioFact]
    public void DopplerShiftsByTheSpeedOfSound()
    {
        using var audio = new OfflineAudio(("tone", OfflineAudio.Sound("gen:sine 480 1", "loop = 1", "doppler = 1")));
        const float speed = 30f;
        const float sound = EchoEstimator.SpeedOfSound;
        var voice = audio.System.Play("tone", 0, 0, new VoicePlacement(new Vector3(0f, 0f, -20f), new Vector3(0f, 0f, speed)));
        Assert.Equal(480f * sound / (sound - speed), OfflineAudio.Pitch(audio.Run(0.5f), 0.1f, 0.5f), 0.5f);
        audio.System.Place(voice, new VoicePlacement(new Vector3(0f, 0f, -20f), new Vector3(0f, 0f, -speed)));
        Assert.Equal(480f * sound / (sound + speed), OfflineAudio.Pitch(audio.Run(0.5f), 0.1f, 0.5f), 0.5f);
        audio.System.Place(voice, At(-20f));
        Assert.Equal(480f, OfflineAudio.Pitch(audio.Run(0.5f), 0.1f, 0.5f), 0.5f);

        // A listener moving toward it hears the same kind of shift; a cut of the camera does not bend the pitch.
        var moving = new float[OfflineAudioFrames(30)];
        for (var i = 0; i < 30; i++)
        {
            audio.Listener += new Vector3(0f, 0f, -speed / 60f);
            audio.Frame().CopyTo(moving.AsSpan(i * OfflineAudioFrames(1)));
        }
        Assert.Equal(480f * (sound + speed) / sound, OfflineAudio.Pitch(moving, 0.1f, 0.45f), 0.5f);
        audio.Listener = new Vector3(0f, 0f, -25f);
        Assert.Equal(480f, OfflineAudio.Pitch(audio.Run(0.2f), 0.02f, 0.2f), 2f);
    }

    [MiniaudioFact]
    public void EchoRepeatsAfterTheDelayAndDecays()
    {
        using var audio = new OfflineAudio(("ping", Ping));
        audio.System.SetScene(new AudioScene([], [new EchoZone("canyon", Everywhere, false, new EchoSettings(0.5f, 0.4f, 0.5f))], []), null);
        audio.Run(0.2f);
        audio.System.Play("ping", 0, 0, default);
        var mix = audio.Run(1.6f);
        var direct = OfflineAudio.Rms(mix, 0, 0f, 0.1f);
        Assert.Equal(0.5f, OfflineAudio.Rms(mix, 0, 0.4f, 0.5f) / direct, 0.01f);
        Assert.Equal(0.25f, OfflineAudio.Rms(mix, 0, 0.8f, 0.9f) / direct, 0.01f);
        Assert.Equal(0.125f, OfflineAudio.Rms(mix, 0, 1.2f, 1.3f) / direct, 0.01f);
        Assert.Equal(0f, OfflineAudio.Rms(mix, 0, 0.3f, 0.395f), 0.001f);
    }

    [MiniaudioFact]
    public void ReverbRingsOutInItsDecayTime()
    {
        foreach (var decay in (float[])[0.6f, 2f])
        {
            using var audio = new OfflineAudio(("noise", OfflineAudio.Sound("gen:noise 0.3", "attenuation = none")));
            audio.System.SetScene(new AudioScene([new ReverbZone("hall", Everywhere, new ReverbSettings(0.5f, decay, 0f, 0f))], [], []), null);
            audio.Run(0.5f);
            audio.System.Play("noise", 0, 0, default);
            var mix = audio.Run(0.4f + decay);
            var early = OfflineAudio.Rms(mix, 0, 0.35f, 0.45f);
            var late = OfflineAudio.Rms(mix, 0, 0.35f + decay * 0.5f, 0.45f + decay * 0.5f);
            Assert.True(early > 0.005f, $"no tail: {early}");
            Assert.Equal(-30f, 20f * MathF.Log10(late / early), 3f);
        }
    }

    [MiniaudioFact]
    public void MusicAndInterfaceStayDry()
    {
        foreach (var (bus, wet) in new[] { ("music", false), ("interface", false), ("ambient", true), ("effects", true) })
        {
            using var audio = new OfflineAudio(("ping", OfflineAudio.Sound("gen:ping 1000 0.2", "attenuation = none", $"bus = {bus}")));
            audio.System.SetScene(new AudioScene([new ReverbZone("hall", Everywhere, new ReverbSettings(0.5f, 2f, 0f, 0f))], [], []), null);
            audio.Run(0.2f);
            audio.System.Play("ping", 0, 0, default);
            Assert.Equal(wet, OfflineAudio.Rms(audio.Run(0.8f), 0, 0.5f, 0.8f) > 0.0005f);
        }
    }

    /// <summary>Walking into a reverb zone raises the tail gradually, and even a cut into it makes no click.</summary>
    [MiniaudioFact]
    public void EnteringAZoneIsSmooth()
    {
        using var audio = new OfflineAudio(("tone", OfflineAudio.Sound("gen:sine 200 1", "loop = 1", "attenuation = none", "volume_min = 0.3", "volume_max = 0.3")));
        var volume = new ZoneVolume(Vector3.Zero, new Vector3(10f), 10f, 0);
        audio.System.SetScene(new AudioScene([new ReverbZone("cave", volume, new ReverbSettings(0.5f, 2f, 0.2f, 0.02f))], [new EchoZone("cave", volume, false, new EchoSettings(0.4f, 0.1f, 0.4f))], []), null);
        audio.Listener = new Vector3(40f, 0f, 0f);
        audio.System.Play("tone", 0, 0, default);
        audio.Run(0.5f);
        Assert.Equal(0f, audio.System.Reverb.Wet);
        var wet = 0f;
        for (var x = 20f; x >= 0f; x -= 0.25f)
        {
            audio.Listener = new Vector3(x, 0f, 0f);
            Assert.True(LargestStep(audio.Frame()) < 0.05f, $"click at {x} m");
            Assert.InRange(audio.System.Reverb.Wet, wet, wet + 0.05f);
            wet = audio.System.Reverb.Wet;
        }
        Assert.Equal(0.5f, wet);
        audio.Listener = new Vector3(40f, 0f, 0f);
        Assert.True(LargestStep(audio.Run(0.5f)) < 0.05f, "click when cut out of the zone");
        audio.Listener = Vector3.Zero;
        Assert.True(LargestStep(audio.Run(0.5f)) < 0.05f, "click when cut into the zone");
    }

    [MiniaudioFact]
    public void FinishedVoicesAreFreedAndLoopsStopSmoothly()
    {
        using var audio = new OfflineAudio(("ping", Ping), ("tone", OfflineAudio.Sound("gen:sine 200 1", "loop = 1", "attenuation = none", "volume_min = 0.3", "volume_max = 0.3")));
        var ping = audio.System.Play("ping", 0, 0, default);
        Assert.True(audio.System.IsPlaying(ping));
        audio.Run(0.3f);
        Assert.False(audio.System.IsPlaying(ping));
        var tone = audio.System.Play("tone", 0, 0, default);
        audio.Run(3f);
        Assert.True(audio.System.IsPlaying(tone));
        audio.System.Stop(tone);
        var mix = audio.Run(0.3f);
        Assert.True(LargestStep(mix) < 0.03f, "click when stopped");
        Assert.Equal(0f, OfflineAudio.Rms(mix, 0, 0.15f, 0.3f));
        Assert.Equal(0, audio.System.ActiveVoices);
    }

    [MiniaudioFact]
    public void PauseHoldsEffectsAndGoesOnWhereTheyWere()
    {
        using var audio = new OfflineAudio(("ping", OfflineAudio.Sound("gen:ping 1000 1", "attenuation = none")), ("click", OfflineAudio.Sound("gen:ping 1000 0.2", "attenuation = none", "bus = interface")));
        audio.Run(0.1f);
        audio.System.Play("ping", 0, 0, default);
        audio.System.SetPaused(true);
        Assert.Equal(0f, OfflineAudio.Rms(audio.Run(0.5f), 0, 0f, 0.5f));
        audio.System.Play("click", 0, 0, default);
        Assert.True(OfflineAudio.Rms(audio.Run(0.1f), 0, 0f, 0.1f) > 0.05f);
        audio.Run(0.5f);
        audio.System.SetPaused(false);
        Assert.True(OfflineAudio.Rms(audio.Run(0.1f), 0, 0f, 0.1f) > 0.05f);
    }

    [MiniaudioFact]
    public void VolumesOfTheMixApply()
    {
        using var audio = new OfflineAudio(("tone", OfflineAudio.Sound("gen:sine 480 1", "loop = 1", "attenuation = none")));
        audio.System.Play("tone", 0, 0, default);
        var full = OfflineAudio.Rms(audio.Run(0.3f), 0, 0.1f, 0.3f);
        audio.System.SetMix(AudioMix.Default with { Master = 0.5f, Effects = 0.5f });
        Assert.Equal(0.25f, OfflineAudio.Rms(audio.Run(0.3f), 0, 0.1f, 0.3f) / full, 0.005f);
    }

    /// <summary>Same events, same samples, bit for bit; another tick sounds different.</summary>
    [MiniaudioFact]
    public void SameEventsGiveTheSameSamples()
    {
        var first = Mix(100);
        Assert.Equal(first, Mix(100));
        Assert.NotEqual(first, Mix(101));

        static float[] Mix(long tick)
        {
            using var audio = new OfflineAudio(("step", OfflineAudio.Sound("gen:thud 90 0.12", "volume_min = 0.3", "pitch_min = 0.8", "pitch_max = 1.2", "doppler = 1")));
            audio.System.SetMix(AudioMix.Default with { Events = new Dictionary<string, string> { ["foot"] = "step" } });
            audio.System.SetScene(new AudioScene([new ReverbZone("hall", Everywhere, ReverbPresets.At(ReverbPreset.Hall))], [new EchoZone("hall", Everywhere, false, new EchoSettings(0.4f, 0.2f, 0.4f))], []), null);
            var mix = new List<float>();
            for (var i = 0; i < 60; i++)
            {
                audio.Listener = new Vector3(i * 0.05f, 0f, 0f);
                if (i % 10 == 0)
                    audio.System.Post(new SoundEvent("foot", tick + i, i, new Vector3(2f, 0f, -1f)));
                mix.AddRange(audio.Frame());
            }
            return [.. mix];
        }
    }

    /// <summary>
    /// Managed bytes per frame with events, moving voices, zones and mixing. The mix itself is native; offline it runs on
    /// this thread, so a managed callback that allocates would show up here.
    /// </summary>
    [MiniaudioFact]
    public void PlayingAllocatesNothing()
    {
        using var audio = new OfflineAudio(("step", OfflineAudio.Sound("gen:thud 90 0.12", "pitch_min = 0.8", "max_instances = 4")), ("tone", Tone));
        audio.System.SetMix(AudioMix.Default with { Events = new Dictionary<string, string> { ["foot"] = "step" } });
        audio.System.SetScene(new AudioScene([new ReverbZone("hall", Everywhere, ReverbPresets.At(ReverbPreset.Hall))], [new EchoZone("hall", Everywhere, false, new EchoSettings(0.4f, 0.2f, 0.4f))], [new SoundSource("hum", "tone", Vector3.One)]), null);
        var voice = audio.System.Play("tone", 0, 0, default);
        var tick = 0;
        for (var i = 0; i < 60; i++)
            Play();
        Assert.Equal(0.0, ManagedAllocation.PerFrame(240, _ => Play()));
        Assert.True(audio.System.Started > 100);

        void Play()
        {
            audio.System.Post(new SoundEvent("foot", tick, 0, new Vector3(2f, 0f, -1f)));
            audio.System.Place(voice, new VoicePlacement(new Vector3(tick * 0.1f, 0f, 0f), Vector3.UnitX));
            audio.Frame();
            tick++;
        }
    }

    [MiniaudioFact]
    public void PlaysWavFilesAtTheirOwnRateAndReloadsThem()
    {
        using var audio = new OfflineAudio();
        var samples = new float[22050];
        for (var i = 0; i < samples.Length; i++)
            samples[i] = 0.5f * MathF.Sin(MathF.Tau * 480f * i / 22050f);
        var wav = Path.Combine(audio.Folder, "音色.wav");
        WavFile.Write(wav, samples, 1, 22050);
        File.WriteAllText(Path.Combine(audio.Folder, "tone.sound"), OfflineAudio.Sound("音色.wav", "attenuation = none"));
        Assert.True(audio.Bank.Poll());
        var sample = audio.Bank.Find("tone")!.Sample;
        Assert.Equal((22050L, 1, 22050), MiniaudioBackend.Describe(sample));
        audio.System.Play("tone", 0, 0, default);
        Assert.Equal(480f, OfflineAudio.Pitch(audio.Run(0.5f), 0.1f, 0.5f), 0.5f);

        // Replacing the audio file is a change too, also while the old one plays.
        audio.System.Play("tone", 0, 0, default);
        WavFile.Write(wav, samples.AsSpan(0, 11025), 1, 22050);
        audio.System.ReloadSounds();
        Assert.Equal(11025, MiniaudioBackend.Describe(audio.Bank.Find("tone")!.Sample).Frames);
        audio.Run(0.5f);

        File.WriteAllText(wav, "not audio");
        audio.System.ReloadSounds();
        Assert.Contains("tone.sound:1: 'file' cannot be played", audio.Log.ToString());
        Assert.Equal(11025, MiniaudioBackend.Describe(audio.Bank.Find("tone")!.Sample).Frames);
    }

    private static ZoneVolume Everywhere => new(Vector3.Zero, new Vector3(1000f), 0f, 0);

    private static VoicePlacement At(float z) => new(new Vector3(0f, 0f, z));

    private static int OfflineAudioFrames(int frames) => frames * MiniaudioBackend.SampleRate / 60 * MiniaudioBackend.Channels;

    private static float LargestStep(ReadOnlySpan<float> mix)
    {
        var largest = 0f;
        for (var i = 2; i < mix.Length; i++)
            largest = MathF.Max(largest, MathF.Abs(mix[i] - mix[i - 2]));
        return largest;
    }
}
