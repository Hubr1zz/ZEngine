using System.Numerics;
using ZEngine.Core;
using ZEngine.Render;
using ZEngine.Runtime;
using ZEngine.Simulation;
using ZEngine.Streaming;
using ZEngine.Tools;

namespace ZTestbed;

/// <summary>Fills the 流式格子 panel from a streamed world.</summary>
internal sealed class StreamView(StreamSession stream)
{
    private StreamPanel? _panel;

    public void Show(StreamPanel panel, CameraPose camera, World? world, IGame game)
    {
        panel.Available = true;
        if (_panel == null)
        {
            _panel = panel;
            foreach (var region in stream.Content.Map.Regions)
                panel.AddRegion(region.Name, region.Min, region.Max);
        }
        panel.Camera = camera.Position;
        panel.CameraForward = MathUtil.ForwardFromYawPitch(camera.Yaw, camera.Pitch);
        panel.Queue = stream.Pending;
        panel.Waits = stream.Waits;
        panel.GpuBudget = WorldPresentation.GpuBudget;
        if (stream.Picture is { } stats)
        {
            panel.UploadedBytes = stats.UploadedBytes;
            panel.GpuBytes = stats.GpuBytes;
            panel.Shown = stats.Shown;
            panel.Wanted = stats.Wanted;
            panel.Cards = stats.Cards;
            panel.Decals = stats.Decals;
        }
        panel.Rain = Rain(stream.Scene?.RainWindow);
        panel.Moisture = Box(stream.Scene?.MoistureWindow);
        panel.Probes = Box(stream.Scene?.ProbeWindow);
        panel.ClearCells();
        ShowBake(panel);
        if (!panel.Open || world?.Get<WorldStream>() is not { } cells)
            return;
        panel.Focus = game.Focus(world);
        var size = stream.Content.File.Stream.Cell;
        foreach (var (cell, state) in cells.Cells)
        {
            var phase = state.Phase switch
            {
                CellPhase.Active => StreamPanelPhase.Active,
                CellPhase.Requested => StreamPanelPhase.Requested,
                _ => StreamPanelPhase.Released,
            };
            panel.AddCell(phase, cell.Min(size), cell.Max(size));
        }
    }

    private void ShowBake(StreamPanel panel)
    {
        if (stream.Probes is not { } probes)
        {
            panel.Bake = default;
            return;
        }
        var (ready, failed, baking) = (0, 0, "");
        for (var i = 0; i < probes.States.Count; i++)
        {
            var state = probes.States[i];
            if (state == ProbeState.Ready)
            {
                ready++;
                continue;
            }
            panel.AddUnlit(probes.Regions[i].Min, probes.Regions[i].Max);
            if (state == ProbeState.Failed)
                failed++;
            else if (state == ProbeState.Baking)
                baking = probes.Regions[i].Name;
        }
        panel.Bake = new StreamPanelBake(ready, failed, probes.States.Count, baking);
    }

    // The near layer is drawn; the far one reaches out of the map.
    private static StreamPanelWindow Rain(RainWindow? window)
    {
        if (window == null)
            return default;
        var size = window.TileSize(0);
        var (x, z) = window.First(0);
        var min = new Vector3(x, 0f, z) * size;
        var loaded = BitOperations.PopCount(window.Loaded(0)) + BitOperations.PopCount(window.Loaded(RainWindow.FarLayer));
        return new StreamPanelWindow(loaded, 2 * RainWindow.Side * RainWindow.Side, min, min + new Vector3(RainWindow.Side * size));
    }

    private static StreamPanelWindow Box(BoxWindow? window)
    {
        if (window == null)
            return default;
        var min = new Vector3(window.First.X, window.First.Y, window.First.Z) * window.TileSize;
        return new StreamPanelWindow(window.LoadedTiles, BoxWindow.Tiles, min, min + new Vector3(BoxWindow.Side * window.TileSize));
    }

    /// <summary>The world is closed: the panel shows nothing of it any more.</summary>
    public void Reset() => _panel?.Reset();
}
