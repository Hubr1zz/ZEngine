using System.Globalization;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Render;
using ZEngine.Runtime;
using ZEngine.Simulation;
using ZEngine.Streaming;

namespace ZTestbed;

/// <summary><c>ZTestbed scenes stats x.world</c>: how many cells a world is cut into and what they weigh, all together and around one player.</summary>
internal static class WorldStats
{
    private const double Megabyte = 1 << 20;

    public static void Print(WorldFile file, SceneHost host, string? root)
    {
        var before = GC.GetTotalMemory(true);
        var content = WorldContent.Open(file, ComposedScene.Load(file, host.ScanPrefabs()), host.AssetRoot, ContentPaths.StreamCacheDirectory(root), Console.Out);
        var held = GC.GetTotalMemory(true) - before;
        var parts = content.Parts;
        var drawn = parts.Where(part => part.IsDrawn).ToArray();
        Line($"cells: {parts.Select(part => part.Cell).Distinct().Count()} of {file.Stream.Cell} m, {content.SolidCells.Count} with solids, {parts.Count} part(s)");
        Line($"solids: {parts.Sum(part => (long)part.ColliderTriangles)} triangle(s)");
        Line($"meshes: {parts.Sum(part => part.MeshBytes) / Megabyte:F1} MB as if no two parts shared one; textures: {content.Regions.SelectMany(region => region.Index.Textures).DistinctBy(texture => texture.Key).Sum(texture => texture.Bytes) / Megabyte:F1} MB");
        if (parts.Any(part => part.Dressing.Any))
        {
            var groups = Math.Min(parts.Sum(part => part.Dressing.Room.Groups), InstanceLayout.MaxGroups);
            // Per place: the instance, its cull flag and its entries in the visible lists of the picture and the shadows.
            Line($"dressing: {parts.Sum(part => part.Dressing.Flats)} flat, {parts.Sum(part => part.Dressing.Cards)} upright and {parts.Sum(part => part.Dressing.Hangs)} hanging card(s), {parts.Sum(part => part.Dressing.Decals)} decal(s); {groups * (long)InstanceLayout.GroupSize * (64 + 4 + 8) / Megabyte:F1} MB of graphics memory kept for the cards");
        }
        Line($"in memory for the whole world (text, regions, tables): {held / Megabyte:F1} MB");
        var keep = file.Stream.KeepRadius(FixedTimestep.DefaultTickRate);
        var most = content.Regions.Select(region => AroundMiddleOf(region.Region)).ToArray();
        Line($"around the middle of a region, most and average: {most.Max(around => around.Cells)} / {most.Average(around => around.Cells):F0} cell(s) held by the simulation with {most.Max(around => around.Triangles)} / {most.Average(around => around.Triangles):F0} triangle(s)");
        Line($"    picture: {most.Max(around => around.Parts)} / {most.Average(around => around.Parts):F0} part(s) with {most.Max(around => around.MeshBytes) / Megabyte:F1} / {most.Average(around => around.MeshBytes) / Megabyte:F1} MB of meshes");

        (int Cells, long Triangles, int Parts, long MeshBytes) AroundMiddleOf(Region region)
        {
            var middle = (region.Min + region.Max) * 0.5f;
            var near = content.SolidCells.Where(cell => cell.Key.Distance(middle, file.Stream.Cell) <= keep).ToArray();
            var visible = drawn.Where(part => CellId.BoxDistance(middle, part.Min, part.Max) <= content.Regions[part.Region].Region.ViewDistance).ToArray();
            return (near.Length, near.Sum(cell => cell.Value.Sum(part => (long)part.ColliderTriangles)), visible.Length, visible.Sum(part => part.MeshBytes));
        }
    }

    private static void Line(FormattableString text) => Console.WriteLine(text.ToString(CultureInfo.InvariantCulture));
}
