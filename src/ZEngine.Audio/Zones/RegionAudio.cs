using System.Numerics;
using ZEngine.Core;
using ZEngine.Core.Scenes;

namespace ZEngine.Audio;

/// <summary>
/// The zones and sources that are heard from a place: those of the regions within their view distance of the listener, as
/// the picture has it. A scene without regions is heard everywhere.
/// </summary>
public sealed class RegionAudio
{
    /// <summary>A region is let go this much farther away than it was taken (m), so that standing on the line does not switch it.</summary>
    public const float Margin = 2f;

    private readonly ComposedScene _scene;
    private readonly Region[] _regions;
    private readonly bool[] _heard;
    private bool _started;

    public RegionAudio(ComposedScene scene)
    {
        _scene = scene;
        _regions = scene.Each<RegionComponent>().Any() ? [.. RegionMap.FromScene(scene).Regions] : [];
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
        if (changed)
            Heard = AudioScene.From(_scene, IsHeard);
        return changed;
    }

    private bool IsHeard(ComposedEntity entity)
    {
        var region = Array.FindIndex(_regions, candidate => candidate.File == entity.Source.File);
        return region < 0 || _heard[region];
    }
}
