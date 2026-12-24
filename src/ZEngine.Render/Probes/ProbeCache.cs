using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using ZEngine.Core;

namespace ZEngine.Render;

/// <summary>
/// Bake cache <c>&lt;bake dir&gt;/&lt;scene&gt;.probes</c> (derived data, binary little-endian): magic, format version,
/// SHA-256 key, grid origin / spacing / dims, density levels (1 = not graded; else the level of every finest brick
/// follows), whether the louver has two states, then open L1, closed L1 (only with two states), sky L1 (float32), the aux bytes and the walls of the baked probes; the interpolated ones of a graded
/// grid are filled in again on loading (<see cref="ProbeBricks"/>). The key hashes
/// <see cref="Scene.SourceHash"/> (scene file, its external buffers / images and the applied .materials file, computed at
/// load time) and every bake input of <see cref="BakeKey"/> and <see cref="LightKey"/>; runtime-only values (exposure,
/// louver.openness, probe.intensity / normal_bias / ao_strength) are left out so tuning them never re-bakes.
/// </summary>
public static class ProbeCache
{
    /// <summary>Part of the key too: raise it when the file layout or what a bake computes (the rule of <see cref="ProbeBricks"/> included) changes.</summary>
    public const int FormatVersion = 9;
    public const string Extension = ".probes";

    private static ReadOnlySpan<byte> Magic => "ZPRB"u8;

    /// <summary>
    /// Bake inputs of the params and the bounce rows of the lights (all formatted invariantly): changes here re-bake. Each
    /// bounce row is written with its index in <paramref name="palette"/> (the open palette, -1 when missing), the value
    /// the bake stores in the aux texture.
    /// </summary>
    public static string BakeKey(RenderSettings settings, IReadOnlyList<Light> lights, Palette palette)
    {
        var text = new StringBuilder();
        Append(text, "version", FormatVersion);
        Append(text, "probe.spacing", settings.ProbeSpacing);
        Append(text, "probe.levels", ProbeBricks.LevelsFor(settings.ProbeSpacing, settings.ProbeMaxSpacing));
        Append(text, "probe.max_count", settings.ProbeMaxCount);
        Append(text, "probe.rays", settings.ProbeRays);
        Append(text, "probe.bounces", settings.ProbeBounces);
        Append(text, "probe.sky_radiance", settings.ProbeSkyRadiance);
        Append(text, "probe.albedo_scale", settings.ProbeAlbedoScale);
        Append(text, "probe.ao_radius", settings.ProbeAoRadius);
        Append(text, "clear.color", settings.ClearColor);
        Append(text, "light.main_cookie", settings.MainCookie ? 1 : 0);
        // Only where it changes the bake, so that the caches of other scenes stay.
        if (settings.ProbeSunApart != settings.MainCookie)
            Append(text, "probe.sun_apart", 1);
        Append(text, "cookie.world_size", settings.CookieWorldSize);
        Append(text, "cookie.louver_period_px", settings.CookieLouverPeriod);
        foreach (var light in lights)
        {
            if (light.BounceRow.Length > 0)
                text.Append(CultureInfo.InvariantCulture, $"light.{light.Name}.bounce_row={light.BounceRow}@{palette.FindRow(light.BounceRow)?.Index ?? -1}\n");
        }
        return text.ToString();
    }

    /// <summary>Where the lights stand and how they shine, as text: part of the cache key, so a light edited while the window runs never reuses an old bake.</summary>
    public static string LightKey(IReadOnlyList<Light> lights)
    {
        var text = new StringBuilder();
        foreach (var light in lights.Where(light => !light.IsGlow))
        {
            text.Append(CultureInfo.InvariantCulture, $"light {light.Type} {light.Position} {light.Direction} {light.Color} {light.Intensity} {light.Range} {light.InnerConeAngle} {light.OuterConeAngle}\n");
            if (light.FollowsSky)
                text.Append("follows sky\n");
        }
        return text.ToString();
    }

    private static void Append(StringBuilder text, string key, float value) => text.Append(CultureInfo.InvariantCulture, $"{key}={value:R}\n");

    private static void Append(StringBuilder text, string key, int value) => text.Append(CultureInfo.InvariantCulture, $"{key}={value}\n");

    private static void Append(StringBuilder text, string key, Vector3 value) => text.Append(CultureInfo.InvariantCulture, $"{key}={value.X:R} {value.Y:R} {value.Z:R}\n");

    /// <summary>SHA-256 of the scene's <see cref="Scene.SourceHash"/> and the bake key.</summary>
    public static byte[] ComputeHash(ReadOnlySpan<byte> sourceHash, string bakeKey)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(sourceHash);
        hash.AppendData(Encoding.UTF8.GetBytes(bakeKey));
        return hash.GetHashAndReset();
    }

    public static string PathFor(string directory, string sceneName) => Path.Combine(directory, sceneName + Extension);

    /// <summary>Loads <paramref name="path"/> when it exists, has this format version and key <paramref name="hash"/>.</summary>
    public static bool TryLoad(string path, byte[] hash, out ProbeVolume? volume)
    {
        volume = null;
        if (!File.Exists(path))
            return false;
        try
        {
            using var reader = new BinaryReader(File.OpenRead(path));
            if (!reader.ReadBytes(Magic.Length).AsSpan().SequenceEqual(Magic) || reader.ReadInt32() != FormatVersion)
                return false;
            if (!reader.ReadBytes(hash.Length).AsSpan().SequenceEqual(hash))
                return false;
            var origin = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            var spacing = reader.ReadSingle();
            var x = reader.ReadInt32();
            var y = reader.ReadInt32();
            var z = reader.ReadInt32();
            if (x <= 0 || y <= 0 || z <= 0 || (long)x * y * z > int.MaxValue / 16)
                return false;
            var levels = reader.ReadInt32();
            ProbeBricks? bricks = null;
            if (levels != 1)
                bricks = new ProbeBricks(x, y, z, levels, ReadBytes(reader, (int)ProbeBricks.BrickCount(x, y, z)));
            var result = new ProbeVolume(origin, spacing, x, y, z, bricks);
            if (reader.ReadBoolean())
                result.SplitStates();
            ReadFloats(reader, result.ShOpen, bricks);
            if (result.HasTwoStates)
                ReadFloats(reader, result.ShClosed, bricks);
            ReadFloats(reader, result.Sky, bricks);
            ReadBytes(reader, result.Aux, ProbeVolume.AuxBytes, bricks);
            ReadBytes(reader, MemoryMarshal.AsBytes(result.Walls.AsSpan()), ProbeVolume.WallBytes, bricks);
            if (bricks != null)
            {
                bricks.ExpandAux(result);
                bricks.Expand(result, result.ShOpen);
                if (result.HasTwoStates)
                    bricks.Expand(result, result.ShClosed);
                bricks.Expand(result, result.Sky);
            }
            volume = result;
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false; // brick levels that do not fit the grid
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Writes the cache file (directory created as needed; written to a temporary file first, then moved).</summary>
    public static void Save(string path, byte[] hash, ProbeVolume volume)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporary = path + ".tmp";
        using (var writer = new BinaryWriter(File.Create(temporary)))
        {
            writer.Write(Magic);
            writer.Write(FormatVersion);
            writer.Write(hash);
            writer.Write(volume.Origin.X);
            writer.Write(volume.Origin.Y);
            writer.Write(volume.Origin.Z);
            writer.Write(volume.Spacing);
            writer.Write(volume.DimX);
            writer.Write(volume.DimY);
            writer.Write(volume.DimZ);
            writer.Write(volume.Bricks?.Levels ?? 1);
            if (volume.Bricks != null)
                writer.Write(volume.Bricks.BrickLevels);
            writer.Write(volume.HasTwoStates);
            WriteFloats(writer, volume.ShOpen, volume.Bricks);
            if (volume.HasTwoStates)
                WriteFloats(writer, volume.ShClosed, volume.Bricks);
            WriteFloats(writer, volume.Sky, volume.Bricks);
            WriteBytes(writer, volume.Aux, ProbeVolume.AuxBytes, volume.Bricks);
            WriteBytes(writer, MemoryMarshal.AsBytes(volume.Walls.AsSpan()), ProbeVolume.WallBytes, volume.Bricks);
        }
        SafeFile.Move(temporary, path, true);
    }

    private static byte[] ReadBytes(BinaryReader reader, int count)
    {
        var bytes = reader.ReadBytes(count);
        if (bytes.Length != count)
            throw new EndOfStreamException();
        return bytes;
    }

    // Floats and bytes of all probes, or of the baked ones of a graded grid.
    private static void ReadFloats(BinaryReader reader, float[] values, ProbeBricks? bricks)
    {
        const int size = ProbeVolume.Coefficients * sizeof(float);
        var bytes = ReadBytes(reader, (bricks?.Baked.Length ?? values.Length / ProbeVolume.Coefficients) * size);
        for (var i = 0; i < bytes.Length / size; i++)
        {
            var probe = (bricks?.Baked[i] ?? i) * ProbeVolume.Coefficients;
            for (var c = 0; c < ProbeVolume.Coefficients; c++)
                values[probe + c] = BitConverter.ToSingle(bytes, i * size + c * sizeof(float));
        }
    }

    private static void WriteFloats(BinaryWriter writer, float[] values, ProbeBricks? bricks)
    {
        const int size = ProbeVolume.Coefficients * sizeof(float);
        var bytes = new byte[(bricks?.Baked.Length ?? values.Length / ProbeVolume.Coefficients) * size];
        for (var i = 0; i < bytes.Length / size; i++)
        {
            var probe = (bricks?.Baked[i] ?? i) * ProbeVolume.Coefficients;
            for (var c = 0; c < ProbeVolume.Coefficients; c++)
                BitConverter.TryWriteBytes(bytes.AsSpan(i * size + c * sizeof(float)), values[probe + c]);
        }
        writer.Write(bytes);
    }

    private static void ReadBytes(BinaryReader reader, Span<byte> values, int size, ProbeBricks? bricks)
    {
        var bytes = ReadBytes(reader, (bricks?.Baked.Length ?? values.Length / size) * size);
        for (var i = 0; i < bytes.Length / size; i++)
            bytes.AsSpan(i * size, size).CopyTo(values[((bricks?.Baked[i] ?? i) * size)..]);
    }

    private static void WriteBytes(BinaryWriter writer, ReadOnlySpan<byte> values, int size, ProbeBricks? bricks)
    {
        if (bricks == null)
        {
            writer.Write(values);
            return;
        }
        foreach (var probe in bricks.Baked)
            writer.Write(values.Slice(probe * size, size));
    }
}

/// <summary>
/// What <see cref="ProbeCache.BakeKey"/> was last made from, so that a frame can tell without building the text whether
/// the key would come out the same. Reads exactly the inputs BakeKey reads; a change there must be made here too.
/// </summary>
public sealed class ProbeBakeInputs
{
    private readonly List<(string Name, string BounceRow, int Row)> _lights = [];
    private (int, int, int, int, int, int, int, int) _numbers;
    private (int, int, int, bool, bool, int, int) _look;
    private bool _isTaken;

    /// <summary>Forgets what was taken: the next <see cref="Matches"/> is false.</summary>
    public void Clear() => _isTaken = false;

    /// <summary>True when BakeKey of these inputs is the text it was at the last <see cref="Take"/>.</summary>
    public bool Matches(RenderSettings settings, IReadOnlyList<Light> lights, Palette palette)
    {
        if (!_isTaken || _numbers != Numbers(settings) || _look != Look(settings))
            return false;
        var next = 0;
        for (var i = 0; i < lights.Count; i++)
        {
            var light = lights[i];
            if (light.BounceRow.Length == 0)
                continue;
            if (next == _lights.Count || _lights[next] != (light.Name, light.BounceRow, palette.FindRow(light.BounceRow)?.Index ?? -1))
                return false;
            next++;
        }
        return next == _lights.Count;
    }

    public void Take(RenderSettings settings, IReadOnlyList<Light> lights, Palette palette)
    {
        _numbers = Numbers(settings);
        _look = Look(settings);
        _lights.Clear();
        foreach (var light in lights)
        {
            if (light.BounceRow.Length > 0)
                _lights.Add((light.Name, light.BounceRow, palette.FindRow(light.BounceRow)?.Index ?? -1));
        }
        _isTaken = true;
    }

    // Floats by their bits: the key writes them round-trip, so -0 and 0 are different keys and a NaN equals itself.
    private static (int, int, int, int, int, int, int, int) Numbers(RenderSettings settings) => (Bits(settings.ProbeSpacing), ProbeBricks.LevelsFor(settings.ProbeSpacing, settings.ProbeMaxSpacing), settings.ProbeMaxCount, settings.ProbeRays, settings.ProbeBounces, Bits(settings.ProbeSkyRadiance), Bits(settings.ProbeAlbedoScale), Bits(settings.ProbeAoRadius));

    private static (int, int, int, bool, bool, int, int) Look(RenderSettings settings) => (Bits(settings.ClearColor.X), Bits(settings.ClearColor.Y), Bits(settings.ClearColor.Z), settings.MainCookie, settings.ProbeSunApart, Bits(settings.CookieWorldSize), Bits(settings.CookieLouverPeriod));

    private static int Bits(float value) => BitConverter.SingleToInt32Bits(value);
}