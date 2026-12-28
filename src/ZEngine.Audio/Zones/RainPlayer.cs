using System.Numerics;
using Roslyn.Utilities;

namespace ZEngine.Audio;

/// <summary>
/// The sound of the rain (<see cref="RainMix"/>): two loops, in the open and under a roof, that share its loudness by how much
/// sky there is above the listener. Rays upwards tell, a few each frame, unless the region says it.
/// </summary>
internal sealed class RainPlayer
{
    /// <summary>Rain below this is none (Weather.RainThreshold of the simulation).</summary>
    private const float Threshold = 0.01f;

    private const float Reach = 30f;
    private const int RaysPerFrame = 2;

    // Straight up, and eight around within 45 degrees.
    private static readonly Vector3[] _directions = [Vector3.UnitY, .. Enumerable.Range(0, 8).Select(i => Ray(i * MathF.PI / 4f, (i % 2 == 0 ? 25f : 45f) * MathF.PI / 180f))];

    private readonly bool[] _isOpen = new bool[_directions.Length];
    private int _next;
    private VoiceId _open;
    private VoiceId _roof;
    private bool _isRunning;

    public float Openness { get; private set; } = 1f;

    public float LoudnessOf(RainMix? mix, float rain) => rain < Threshold ? 0f : MathF.Pow(Math.Clamp(rain, 0f, 1f), mix?.Curve ?? 1f);

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Update(AudioSystem system, float deltaSeconds)
    {
        if (system.Mix.Rain is not { } mix)
            return;
        var region = system.Region;
        var loudness = LoudnessOf(mix, system.Rain) * region.Rain;
        if (loudness <= 0f)
        {
            if (_isRunning)
                Stop(system);
            return;
        }
        var target = region.Sky switch { SkyMode.Open => 1f, SkyMode.Roof => 0f, _ => Look(system, _isRunning ? RaysPerFrame : _directions.Length) };
        // The first drops are heard from where the listener is, not faded over from somewhere else.
        var step = _isRunning ? deltaSeconds / mix.FadeSeconds : 1f;
        Openness = Openness < target ? MathF.Min(Openness + step, target) : MathF.Max(Openness - step, target);
        _isRunning = true;
        // Equal power: the two are different recordings.
        Keep(system, ref _open, mix.Open, loudness * MathF.Sqrt(Openness));
        Keep(system, ref _roof, mix.Roof, loudness * MathF.Sqrt(1f - Openness));
    }

    public void Stop(AudioSystem system)
    {
        system.Stop(_open);
        system.Stop(_roof);
        _isRunning = false;
    }

    private static void Keep(AudioSystem system, ref VoiceId voice, string sound, float gain)
    {
        if (gain < 0.001f)
        {
            system.Stop(voice);
            voice = default;
            return;
        }
        if (!system.IsPlaying(voice))
            voice = system.StartReserved(sound, 0f, 0);
        system.SetGain(voice, gain);
    }

    private float Look(AudioSystem system, int rays)
    {
        if (system.Walls is not { } walls)
            return 1f;
        for (var i = 0; i < rays; i++)
        {
            _isOpen[_next] = !walls.Raycast(system.Listener, _directions[_next], Reach, out _);
            _next = (_next + 1) % _directions.Length;
        }
        var open = 0;
        foreach (var isOpen in _isOpen)
        {
            if (isOpen)
                open++;
        }
        return open / (float)_isOpen.Length;
    }

    private static Vector3 Ray(float around, float tilt) => new(MathF.Cos(around) * MathF.Sin(tilt), MathF.Cos(tilt), MathF.Sin(around) * MathF.Sin(tilt));
}
