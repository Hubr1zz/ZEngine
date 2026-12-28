using System.Numerics;
using ZEngine.Core;
using ZEngine.Core.Scenes;

namespace ZEngine.Audio;

/// <summary>
/// The zones and sources that are heard from a place: those of the regions within their view distance of the listener, as
/// the picture has it, and what the region the listener is in says about rain and music. A scene without regions is heard everywhere.
/// </summary>
public sealed class RegionAudio
{
    /// <summary>A region is let go this much farther away than it was taken (m), so that standing on the line does not switch it.</summary>
    public const float Margin = 2f;

    /// <summary>The listener has to be this deep inside another region (m; at most a quarter of its size) for its sound to take over.</summary>
    private const float Depth = 1f;

    private readonly ComposedScene _scene;
    private readonly RegionMap? _map;
    private readonly Region[] _regions;
    private readonly RegionSound[] _sounds;
    private Region? _current;
    private readonly bool[] _heard;
    private bool _started;

    public RegionAudio(ComposedScene scene)
    {
        _scene = scene;
        _map = scene.Each<RegionComponent>().Any() ? RegionMap.FromScene(scene) : null;
        _regions = _map == null ? [] : [.. _map.Regions];
        _sounds = [.. _regions.Select(region => SoundOf(scene.Find(region.Id)!))];
        _heard = new bool[_regions.Length];
    }

    /// <summary>What is heard as of the last <see cref="Update"/>.</summary>
    public AudioScene Heard { get; private set; } = AudioScene.Empty;

    /// <summary>True when <see cref="Heard"/> changed; always the first time.</summary>
    public bool Update(Vector3 listener)
    {
        var changed = !_started;
        _started = true;
        for (var i = 0; i < _regions.Length; i++)
        {
            var region = _regions[i];
            var reach = region.ViewDistance + (_heard[i] ? Margin : 0f);
            var heard = !region.FarOnly && CellId.BoxDistance(listener, region.Min, region.Max) <= reach;
            changed |= heard != _heard[i];
            _heard[i] = heard;
        }
        var before = SoundOf(_current);
        Follow(listener);
        changed |= SoundOf(_current) != before;
        if (changed)
            Heard = AudioScene.From(_scene, IsHeard, SoundOf(_current));
        return changed;
    }

    // Keeps the region until the listener is clearly in another one or clearly out of it, so that a doorway does not switch the music to and fro.
    private void Follow(Vector3 listener)
    {
        var next = _map?.RegionAt(listener);
        if (next == _current)
            return;
        if (_current != null)
        {
            var left = CellId.BoxDistance(listener, _current.Min, _current.Max) > Margin;
            if (!left && (next == null || DepthIn(next, listener) < 1f))
                return;
        }
        _current = next;
    }

    // 1 = as deep as it takes.
    private static float DepthIn(Region region, Vector3 point)
    {
        var size = region.Max - region.Min;
        var inside = Vector3.Min(point - region.Min, region.Max - point) / Vector3.Max(Vector3.Min(size * 0.25f, new Vector3(Depth)), new Vector3(1e-3f));
        return MathF.Min(inside.X, MathF.Min(inside.Y, inside.Z));
    }

    private RegionSound SoundOf(Region? region) => region == null ? RegionSound.Default : _sounds[Array.IndexOf(_regions, region)];

    private static RegionSound SoundOf(ComposedEntity region) => region.TryGet<RegionSoundComponent>(out var sound) ? new RegionSound(sound.Music, sound.Rain, sound.Sky) : RegionSound.Default;

    private bool IsHeard(ComposedEntity entity)
    {
        var region = Array.FindIndex(_regions, candidate => candidate.File == entity.Source.File);
        return region < 0 || _heard[region];
    }
}
