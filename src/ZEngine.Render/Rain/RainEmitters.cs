using System.Numerics;

namespace ZEngine.Render;

/// <summary>
/// The falling drops of a streamed world (docs/雨淋潮湿.md 12.2) or of a scene with rain.fall_follow:
/// keeps one box of falling rain around the camera and one ahead of it (<see cref="RainScene.WorldFallCenter"/>), that of the splashes of a storm on the water near it, and gives the fixed drip emitters of <see cref="RainScene.AddWorldEmitters"/> to the nearest eaves of the <see cref="RainWindow"/>.
/// An emitter whose eave is no longer among them stops, and moves only when its last drops are down: they end at the
/// ground below their eave. A single scene's drips stay at their eaves. Render thread; allocates
/// nothing after construction.
/// </summary>
internal sealed class RainEmitters
{
    /// <summary>The nearest eaves are looked for again after the camera moved this far (m).</summary>
    private const float ReselectDistance = 1f;

    private struct Slot
    {
        public RainEave Eave;
        public bool IsUsed;
        /// <summary>Seconds until the drops of the last eave are down.</summary>
        public float Busy;
    }

    private readonly RainWindow? _window;
    private readonly int _fall;
    private readonly int _storm;
    private readonly int _fallAhead;
    private readonly int _stormAhead;
    /// <summary>The first of its two emitters, which follow each other; -1 = none.</summary>
    private readonly int _stormWater;
    private readonly WaterPatch? _water;
    private readonly int _firstDrip;
    private readonly float _dripRate;
    private readonly float _dripLifetime;
    private readonly Slot[] _slots;
    private readonly (float Distance, RainEave Eave)[] _nearest;
    private int _nearestCount;
    private Vector3 _selectedAt = new(float.NaN);
    private int _selectedVersion = -1;

    private RainEmitters(RainWindow? window, WaterPatch? water, ParticleScene particles)
    {
        _window = window;
        (_fall, _storm, _fallAhead, _stormAhead) = (-1, -1, -1, -1);
        _water = water;
        _stormWater = -1;
        var drips = 0;
        for (var i = 0; i < particles.Emitters.Count; i++)
        {
            var emitter = particles.Emitters[i];
            if (emitter.Floor == ParticleEmitter.RainMapFloor && emitter.Name == RainScene.FallName)
                _fall = i;
            if (emitter.Floor == ParticleEmitter.RainMapFloor && emitter.Name == RainScene.StormName)
                _storm = i;
            if (emitter.Floor == ParticleEmitter.RainMapFloor && emitter.Name == RainScene.FallAheadName)
                _fallAhead = i;
            if (emitter.Floor == ParticleEmitter.RainMapFloor && emitter.Name == RainScene.StormAheadName)
                _stormAhead = i;
            if (emitter.Name == RainScene.StormWaterName && water != null)
                _stormWater = i;
            if (window == null || !emitter.Name.StartsWith(RainScene.DripPrefix, StringComparison.Ordinal))
                continue;
            if (drips++ == 0)
                _firstDrip = i;
            _dripRate = emitter.Rate;
            _dripLifetime = particles.Types[emitter.Type].MaxLifetime;
        }
        _slots = new Slot[drips];
        _nearest = new (float, RainEave)[drips];
    }

    /// <summary>Null for a scene without particles or without anything to place.</summary>
    public static RainEmitters? Create(Scene scene)
    {
        if (scene.Particles == null)
            return null;
        var emitters = new RainEmitters(scene.RainWindow, scene.Water, scene.Particles);
        if (scene.RainWindow == null && emitters._fall < 0 && emitters._stormWater < 0)
            return null;
        return emitters;
    }

    /// <param name="seconds">Simulated since the last call.</param>
    public void Update(ParticlePass particles, in CameraPose pose, RainState weather, RainSettings settings, float seconds)
    {
        var camera = pose.Position;
        var (around, ahead) = (camera + RainScene.WorldFallOffset, RainScene.WorldFallCenter(pose));
        PlaceFall(particles, _fall, around, settings.FallShare(weather.Rain));
        PlaceFall(particles, _storm, around, settings.StormShare(weather.Rain));
        PlaceFall(particles, _fallAhead, ahead, settings.FallShare(weather.Rain));
        PlaceFall(particles, _stormAhead, ahead, settings.StormShare(weather.Rain));
        if (_stormWater >= 0)
        {
            var half = MathF.Min(_water!.Size * 0.5f, RainScene.StormWaterReach);
            var center = RainScene.StormWaterCenter(_water, half, camera);
            var extent = new Vector3(half, RainScene.StormWaterHeight, half);
            var (first, more) = RainScene.StormWaterShares(settings, weather.Rain);
            particles.Place(_stormWater, center, extent, ParticleEmitter.RainMapFloor, first);
            particles.Place(_stormWater + 1, center, extent, ParticleEmitter.RainMapFloor, more);
        }
        if (_window == null || _slots.Length == 0)
            return;
        if (_selectedVersion != _window.EavesVersion || !(Vector3.Distance(camera, _selectedAt) < ReselectDistance))
            Select(camera);
        for (var i = 0; i < _slots.Length; i++)
        {
            ref var slot = ref _slots[i];
            if (!slot.IsUsed)
            {
                slot.Busy -= seconds;
                if (slot.Busy <= 0f && _nearestCount > 0)
                {
                    slot.Eave = _nearest[--_nearestCount].Eave;
                    slot.IsUsed = true;
                }
            }
            var share = slot.IsUsed ? RainScene.DripRate(slot.Eave.Length, settings) / _dripRate : 0f;
            particles.Place(_firstDrip + i, slot.Eave.A, slot.Eave.B, slot.Eave.Floor, share * weather.Surface);
        }
    }

    private static void PlaceFall(ParticlePass particles, int emitter, Vector3 middle, float share)
    {
        if (emitter >= 0)
            particles.Place(emitter, middle, RainScene.WorldFallExtent, ParticleEmitter.RainMapFloor, share);
    }

    /// <summary>Stops the emitters whose eave is not one of the nearest any more; those without an emitter stay in <see cref="_nearest"/>.</summary>
    private void Select(Vector3 camera)
    {
        _selectedAt = camera;
        _selectedVersion = _window!.EavesVersion;
        FindNearest(camera);
        for (var i = 0; i < _slots.Length; i++)
        {
            ref var slot = ref _slots[i];
            if (!slot.IsUsed || TakeNearest(slot.Eave))
                continue;
            slot.IsUsed = false;
            slot.Busy = _dripLifetime;
        }
        // Taken from the end, so the nearest get the first free emitters.
        Array.Reverse(_nearest, 0, _nearestCount);
    }

    private void FindNearest(Vector3 camera)
    {
        _nearestCount = 0;
        var (firstX, firstZ) = _window!.First(0);
        for (var z = firstZ; z < firstZ + RainWindow.Side; z++)
        {
            for (var x = firstX; x < firstX + RainWindow.Side; x++)
            {
                foreach (var eave in _window.Eaves(x, z))
                    Insert(Vector3.DistanceSquared(camera, (eave.A + eave.B) * 0.5f), eave);
            }
        }
    }

    private void Insert(float distance, RainEave eave)
    {
        if (_nearestCount == _nearest.Length && distance >= _nearest[^1].Distance)
            return;
        var at = Math.Min(_nearestCount, _nearest.Length - 1);
        for (; at > 0 && _nearest[at - 1].Distance > distance; at--)
            _nearest[at] = _nearest[at - 1];
        _nearest[at] = (distance, eave);
        _nearestCount = Math.Min(_nearestCount + 1, _nearest.Length);
    }

    private bool TakeNearest(RainEave eave)
    {
        for (var i = 0; i < _nearestCount; i++)
        {
            if (_nearest[i].Eave != eave)
                continue;
            Array.Copy(_nearest, i + 1, _nearest, i, --_nearestCount - i);
            return true;
        }
        return false;
    }
}
