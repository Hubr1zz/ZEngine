using ZEngine.Audio;
using ZEngine.Runtime;
using ZEngine.Simulation;
using ZEngine.Tests;

namespace ZEngine.Games.Proto.Tests;

/// <summary>
/// Sound events come out of a running world without touching it (D28): footsteps are heard, the state hash is the same
/// with and without sound, and the same replay gives the same samples. Uses the runtime's own way of the events (Presentation.cs, CreatureSounds.cs) and the game's sounds.
/// </summary>
public sealed class AudioReplayTests
{
    private const int Ticks = 240;

    private static readonly string Footstep = OfflineAudio.Sound("gen:thud 90 0.12", "pitch_min = 0.8", "pitch_max = 1.2", "volume_min = 0.4");

    [Fact]
    public void SoundDoesNotChangeTheSimulation()
    {
        using var silent = CreatureScenes.NewWorld("lizard_flat");
        using var heard = CreatureScenes.NewWorld("lizard_flat");
        using var backend = new NullAudioBackend();
        using var bank = new SoundBank(backend, Path.Combine(CreatureScenes.Root, TestGame.Game.AssetRoot, "audio", "sounds"), TextWriter.Null);
        using var audio = new AudioSystem(backend, bank, TextWriter.Null);
        var presentation = new Presentation(TestGame.Game, null, TextWriter.Null) { Audio = audio };
        for (var i = 0; i < Ticks; i++)
        {
            silent.Step(InputFrame.Neutral(TestGame.Layout));
            heard.Step(InputFrame.Neutral(TestGame.Layout));
            presentation.AfterTick(heard);
            audio.Update(default, -System.Numerics.Vector3.UnitZ, System.Numerics.Vector3.UnitY, OfflineAudio.Step);
        }
        Assert.Equal(silent.ComputeHash(), heard.ComputeHash());
    }

    [MiniaudioFact]
    public void TheSameReplaySoundsTheSame()
    {
        var (first, hash) = Listen(1);
        var (second, sameHash) = Listen(1);
        Assert.Equal(first, second);
        Assert.Equal(hash, sameHash);
        Assert.True(OfflineAudio.Rms(first, 0, 1f, 4f) > 0.001f, "no footsteps heard");

        using var silent = CreatureScenes.NewWorld("lizard_flat");
        for (var i = 0; i < Ticks; i++)
            silent.Step(InputFrame.Neutral(TestGame.Layout));
        Assert.Equal(silent.ComputeHash(), hash);
    }

    private static (float[] Mix, ulong Hash) Listen(ulong seed)
    {
        using var world = CreatureScenes.NewWorld("lizard_flat", seed);
        using var audio = new OfflineAudio(("footstep", Footstep));
        audio.System.SetMix(AudioMix.Default with { Events = new Dictionary<string, string> { [CreatureSounds.FootDown] = "footstep" } });
        var presentation = new Presentation(TestGame.Game, null, TextWriter.Null) { Audio = audio.System };
        var mix = new List<float>();
        for (var i = 0; i < Ticks; i++)
        {
            world.Step(InputFrame.Neutral(TestGame.Layout));
            presentation.AfterTick(world);
            audio.Listener = world.Field.Creatures[0].Limbs.Limbs[0].Foot + new System.Numerics.Vector3(0f, 1.5f, 2f);
            mix.AddRange(audio.Frame());
        }
        Assert.InRange(audio.System.Started, 8, Ticks);
        return ([.. mix], world.ComputeHash());
    }
}
