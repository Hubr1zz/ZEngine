using System.Numerics;
using ZEngine.Simulation;
using ZEngine.Tools;

namespace ZTestbed;

/// <summary>Fills the 导航 view (<see cref="NavPanel"/>) from the world that plays.</summary>
internal static class NavView
{
    /// <summary>Most points of the first walker's way that are shown.</summary>
    private const int WayPoints = 400;

    public static void Show(NavPanel panel, World? world, IGame game)
    {
        if (world?.Get<CreatureField>() is not { Nav: { } nav } field)
        {
            panel.Reset();
            return;
        }
        panel.Available = true;
        panel.Clear();
        var graph = nav.Graph;
        // The states are counted for the mark on the toolbar button even while the panel is closed.
        foreach (var walker in nav.Walkers)
        {
            var path = walker.Field;
            var state = NavPanelWalker.Idle;
            if (!path.Goal.IsNone)
            {
                state = NavPanelWalker.Searching;
                if (path.Current(walker.At))
                    state = NavPanelWalker.Walking;
                else if (path.Exhausted)
                    state = NavPanelWalker.NoWay;
            }
            panel.AddWalker(field.PositionOf(walker.Creature), graph.Contains(path.Goal) ? graph.Position(path.Goal) : null, state);
        }
        if (!panel.Open)
            return;
        panel.Center = game.Focus(world) ?? field.Creatures.FirstOrDefault()?.Center ?? Vector3.Zero;
        panel.Nodes = graph.NodeCount;
        panel.PortalNodes = graph.PortalCount;
        panel.Building = nav.ChunksBuilding;
        panel.Requested = nav.Requested;
        panel.Granted = nav.Granted;
        panel.Budget = nav.Budget.Expansions;
        var first = nav.Walkers.Length > 0 ? nav.Walkers[0] : null;
        var size = graph.ChunkVoxels * graph.Voxel;
        foreach (var (cell, slot) in graph.Slots)
        {
            panel.AddChunk(cell.Min(size), cell.Max(size), first != null && first.Field.IsFine(slot));
            var chunk = graph.Chunk(slot)!;
            foreach (var node in chunk.PortalNodes)
                panel.AddPortal(chunk.Position(node));
        }
        if (first == null)
            return;
        var at = first.At;
        for (var k = 0; k < WayPoints && first.Field.Covers(at); k++)
        {
            panel.AddWayPoint(graph.Position(at));
            at = first.Field.Next(at);
        }
    }
}
