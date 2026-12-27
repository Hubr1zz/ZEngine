using ZEngine.Core;
using ZEngine.Render;
using ZEngine.Runtime;

namespace ZTestbed;

/// <summary>Authoring commands: --import-materials and --derive-closed-palette.</summary>
internal static class Tools
{
    /// <summary>Spec values for the louver-closed palette: darker (OKLab L -0.08) and cooler (b -0.015).</summary>
    public const float ClosedDeltaL = -0.08f;
    public const float ClosedDeltaB = -0.015f;

    /// <summary>
    /// Writes the .materials mapping for <paramref name="scene"/>. An existing file is read leniently: hand-written
    /// row / row2 / row2_weight / shading / t / a / emissive / emissive_color / emissive_kind are kept, avg_color is refreshed, missing keys are added.
    /// Its include lines stay, and a material an included file has gets no entry unless the file already had one.
    /// </summary>
    /// <param name="root">The content root the include lines are relative to; null: the working directory.</param>
    public static int ImportMaterials(Scene scene, string outFile, Palette palette, string? root)
    {
        var path = Path.GetFullPath(outFile);
        ParamFile? existing = null;
        if (File.Exists(path))
            existing = ParamFile.Load(path);
        var includes = existing == null ? [] : MaterialsFile.Includes(existing);
        var entries = MaterialsFile.Import(scene, existing, palette, Console.Out, MaterialsLibrary.Load(includes, root ?? "", path));
        File.WriteAllText(path, MaterialsFile.Write(entries, includes));
        var mode = existing == null ? "new file" : "merged with existing";
        Console.WriteLine($"materials: wrote {entries.Count} material(s) ({mode}) -> {path}");
        return ExitCodes.Success;
    }

    /// <summary>Writes the louver-closed palette derived from an open one (all colors shifted in OKLab).</summary>
    public static int DeriveClosedPalette(string openFile, string outFile, string? root)
    {
        var openPath = ContentPaths.Resolve(openFile, root);
        if (openPath == null)
        {
            Console.Error.WriteLine($"error: palette file not found: {openFile}");
            return ExitCodes.ArgumentError;
        }
        Palette open;
        try
        {
            open = PaletteFile.Load(openPath);
        }
        catch (FormatException e)
        {
            Console.Error.WriteLine($"error: {e.Message}");
            return ExitCodes.RuntimeError;
        }
        var name = open.Name + ".closed";
        if (open.Name.EndsWith(".open", StringComparison.Ordinal))
            name = open.Name[..^".open".Length] + ".closed";
        var closed = PaletteFile.Derive(open, name, ClosedDeltaL, ClosedDeltaB);
        var path = Path.GetFullPath(outFile);
        File.WriteAllText(path, PaletteFile.Write(closed));
        Console.WriteLine($"palette: wrote {name} ({closed.Rows.Count} rows, OKLab L {ClosedDeltaL}, b {ClosedDeltaB}) -> {path}");
        return ExitCodes.Success;
    }
}
