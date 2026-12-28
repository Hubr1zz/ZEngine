using System.Globalization;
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
            var own = nav.GridOf(walker).Graph;
            panel.AddWalker(field.PositionOf(walker.Creature), own.Contains(path.Goal) ? own.Position(path.Goal) : null, state);
        }
        if (!panel.Open)
            return;
        if (panel.Grids.Length != nav.Grids.Length || !panel.Grids.Zip(nav.Grids).All(pair => pair.First == NameOf(pair.Second)))
            panel.Grids = [.. nav.Grids.Select(NameOf)];
        var grid = nav.Grids[panel.Grid];
        var graph = grid.Graph;
        var first = nav.Walkers.FirstOrDefault(walker => nav.GridOf(walker) == grid);
        panel.Voxel = grid.Build.Cell;
        panel.MaxRadius = grid.MaxRadius;
        panel.BodyRadius = first != null && field.TryGet(first.Creature, out var body) ? body.Plan.NavRadius : 0f;
        panel.Center = game.Focus(world) ?? field.Creatures.FirstOrDefault()?.Center ?? Vector3.Zero;
        panel.Nodes = graph.NodeCount;
        panel.PortalNodes = graph.PortalCount;
        panel.Building = nav.ChunksBuilding;
        panel.Requested = nav.Requested;
        panel.Granted = nav.Granted;
        panel.Budget = nav.Budget.Expansions;
        var clearance = NavCostTable.ClearanceOf(panel.Radius, graph.Voxel);
        var size = graph.ChunkVoxels * graph.Voxel;
        foreach (var (cell, slot) in graph.Slots)
        {
            panel.AddChunk(cell.Min(size), cell.Max(size), first != null && first.Field.IsFine(slot));
            var chunk = graph.Chunk(slot)!;
            foreach (var node in chunk.PortalNodes)
                panel.AddPortal(chunk.Position(node), chunk.Clearance(node) >= clearance);
        }
        if (panel.ShowsNodes)
            AddNodes(panel, graph, clearance);
        if (first == null)
            return;
        var at = first.At;
        for (var k = 0; k < WayPoints && first.Field.Covers(at); k++)
        {
            panel.AddWayPoint(graph.Position(at));
            at = first.Field.Next(at);
        }
    }

    private static string NameOf(NavGrid grid) => string.Create(CultureInfo.InvariantCulture, $"{grid.Name}（{grid.Build.Cell:0.###} m）");

    // Surface nodes: ground as strips for the plan, and those around the middle one by one for the picture. Only when
    // something they depend on changed; the middle counts in steps of two meters.
    private static void AddNodes(NavPanel panel, NavGraph graph, int clearance)
    {
        var near = panel.Center / 2f;
        var middle = new Vector3(MathF.Round(near.X), MathF.Round(near.Y), MathF.Round(near.Z)) * 2f;
        if (!panel.TakesNodes((graph, graph.Version, clearance, middle)))
            return;
        var fitting = 0;
        var half = new Vector3(graph.Voxel * 0.5f);
        foreach (var (_, slot) in graph.Slots)
        {
            var chunk = graph.Chunk(slot)!;
            var (from, to, fitted) = (Vector3.Zero, Vector3.Zero, false);
            var open = false;
            for (var node = 0; node < chunk.NodeCount; node++)
            {
                var fits = chunk.Clearance(node) >= clearance;
                if (fits)
                    fitting++;
                var position = chunk.Position(node);
                var surface = chunk.Class(node);
                if (Vector3.DistanceSquared(position, middle) < NavPanel.PictureRange * NavPanel.PictureRange)
                    panel.AddPatch(position, chunk.Normal(node), (NavPanelSurface)(int)surface, fits);
                if (surface != SurfaceClass.Ground)
                    continue;
                // Nodes along the first axis follow one another.
                if (open && fits == fitted && position.Z == to.Z && MathF.Abs(position.X - to.X - graph.Voxel) < graph.Voxel * 0.1f && MathF.Abs(position.Y - to.Y) < graph.Voxel)
                {
                    to = position;
                    continue;
                }
                if (open)
                    panel.AddGround(from - half, to + half, fitted);
                (from, to, fitted, open) = (position, position, fits, true);
            }
            if (open)
                panel.AddGround(from - half, to + half, fitted);
        }
        panel.Fitting = fitting;
    }
}
