using System.Reflection;
using System.Text.RegularExpressions;
using Xunit.Abstractions;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>
/// The C# structs written into uniform and storage buffers have the layout the shaders read them with: same size, a
/// scalar of the same kind at every offset, and the same fields by name in the same order. The shader side is parsed
/// from the WGSL sources and laid out by the rules of the language (<see cref="WgslLayout"/>). Every struct a shader
/// keeps in a buffer is either in <see cref="Mirrors"/> or in <see cref="NotMirrored"/> with the reason.
/// </summary>
public sealed partial class GpuStructMirrorTests(ITestOutputHelper output)
{
    /// <summary>
    /// A WGSL struct and the C# struct uploaded for it. <paramref name="Names"/> lists the places where the two do not
    /// pair up one field to one field of the same name: shader members and C# fields, each a comma separated list.
    /// </summary>
    public sealed record Mirror(string File, string Struct, Type Clr, params (string Shader, string Clr)[] Names)
    {
        public override string ToString() => $"{File} {Struct} = {Clr.Name}";
    }

    private static readonly Mirror[] Mirrors =
    [
        new("common.wgsl", "PaletteRegion", typeof(GpuPaletteRegion)),
        new("common.wgsl", "PaletteBorder", typeof(GpuPaletteBorder)),
        new("common.wgsl", "AtmosphereRows", typeof(GpuAtmosphere)),
        new("common.wgsl", "Frame", typeof(FrameUniforms), ("camera_pos", "CameraPosition"), ("decal_rows", "DecalRowR,DecalRowG,DecalRowB,AmbientRow")),
        new("common.wgsl", "Material", typeof(GpuMaterial), ("avg_color", "AverageColor"), ("ao_small", "SmallAoStrength")),
        new("common.wgsl", "Instance", typeof(GpuMeshInstance)),
        new("geometry.wgsl", "InstanceMotion", typeof(GpuMeshMotion)),
        new("taa_resolve.wgsl", "Taa", typeof(TaaUniforms)),
        new("taa_sharpen.wgsl", "Taa", typeof(TaaUniforms)),
        new("scene_common.wgsl", "Fog", typeof(FogUniforms), ("prev_camera_pos", "PrevCameraPosition")),
        new("scene_common.wgsl", "Light", typeof(GpuLight)),
        new("scene_common.wgsl", "Shadow", typeof(ShadowUniforms)),
        new("scene_common.wgsl", "Probe", typeof(ProbeUniforms), ("low", "LowX,LowY,LowZ"), ("high", "HighX,HighY,HighZ"), ("wrap", "WrapX,WrapY,WrapZ")),
        new("scene_common.wgsl", "PaletteRow", typeof(GpuPaletteRow)),
        new("froxel_inject.wgsl", "FroxelDispatch", typeof(FroxelDispatch)),
        new("moisture.wgsl", "Moisture", typeof(GpuMoisture), ("inv_size", "InverseSize")),
        new("weathering.wgsl", "Weathering", typeof(GpuWeathering), ("rows", "MossRow,StreakRow,DustRow,Enabled"), ("grime_row", "GrimeRow,Pad0,Pad1,Pad2")),
        new("decal.wgsl", "Decal", typeof(GpuDecal), ("core", "CoreWeights")),
        new("ao_common.wgsl", "Ao", typeof(AoUniforms)),
        new("ao_common.wgsl", "CapsuleGroup", typeof(GpuCapsuleGroup)),
        new("ao_common.wgsl", "Capsule", typeof(GpuCapsule)),
        new("cluster.wgsl", "Cluster", typeof(ClusterUniforms)),
        new("gpu_instances.wgsl", "DrawInstance", typeof(GpuDrawInstance), ("pos", "Position")),
        new("gpu_instances.wgsl", "DrawSlot", typeof(GpuDrawSlot)),
        new("grass_common.wgsl", "GrassUniforms", typeof(GrassUniforms), ("ground_dims", "GroundWidth,GroundHeight"), ("density_dims", "DensityWidth,DensityHeight"), ("shift", "ShiftX,ShiftZ"), ("movers", "Mover0,Mover1,Mover2,Mover3")),
        new("grass_gen.wgsl", "Job", typeof(GrassJob), ("cx", "ChunkX"), ("cz", "ChunkZ")),
        new("instance_cull.wgsl", "Cull", typeof(CullUniforms), ("planes", "Plane0,Plane1,Plane2,Plane3,Plane4,Plane5")),
        new("instance_cull.wgsl", "Cell", typeof(GpuCullCell)),
        new("instance_cull.wgsl", "Segment", typeof(GpuCullSegment), ("draws", "DrawMain,DrawAlt,DrawShadow,Pad")),
        new("instance_cull.wgsl", "DrawInfo", typeof(GpuDrawInfo)),
        new("mesh_cull.wgsl", "MeshCull", typeof(MeshCullUniforms)),
        new("mesh_cull.wgsl", "Run", typeof(GpuMeshRun)),
        new("mesh_lod.wgsl", "MeshLod", typeof(MeshLodUniforms)),
        new("water_common.wgsl", "WaterUniforms", typeof(WaterUniforms), ("n", "Resolution"), ("movers", "Mover0,Mover1,Mover2,Mover3")),
        new("hatch.wgsl", "Hatch", typeof(HatchUniforms), ("blank", "Patch")),
        new("outline.wgsl", "OutlineStyle", typeof(GpuOutlineStyle)),
        new("outline.wgsl", "Outline", typeof(OutlineUniforms)),
        new("particle_struct.wgsl", "Particle", typeof(GpuParticle), ("pos", "Position"), ("vel", "Velocity")),
        new("particle_common.wgsl", "Emitter", typeof(GpuParticleEmitter)),
        new("particle_common.wgsl", "ParticleStep", typeof(GpuParticleStep)),
        new("particle_common.wgsl", "WindVolume", typeof(GpuWindVolume)),
        new("particle_common.wgsl", "Collider", typeof(GpuParticleCollider)),
        new("storm.wgsl", "Storm", typeof(StormUniforms)),
        new("rain_map.wgsl", "Rain", typeof(RainUniforms), ("size", "Width,Height"), ("first_cell", "NearX,NearZ,FarX,FarZ"), ("tiles", "NearTiles,FarTiles")),
        new("sheet_common.wgsl", "GrassSheetParams", typeof(GrassSheetParams)),
        new("sheet_common.wgsl", "GrassSheet", typeof(GrassSheetUniforms), ("min_cell", "MinCellX,MinCellZ"), ("p", "Params")),
        new("voxel_gi_common.wgsl", "GiLight", typeof(GiLight)),
        new("voxel_gi_common.wgsl", "GiObject", typeof(GiObjectPlace)),
        new("voxel_gi_common.wgsl", "GiUniforms", typeof(GiUniforms), ("slot_rows", "Rows")),
        new("voxel_gi_common.wgsl", "GiDispatch", typeof(UInt4), ("first", "X"), ("count", "Y"), ("mode", "Z"), ("pad", "W")),
        new("voxel_gi_common.wgsl", "Surfel", typeof(VoxelSurfel)),
        new("voxel_gi_common.wgsl", "FarTriangle", typeof(FarTriangle)),
        new("Editor/grid.wgsl", "Uniforms", Nested("ZEngine.Editor.GridPass+Uniforms, ZEngine.Editor"), ("line_color", "Line")),
        new("Editor/outline.wgsl", "Uniforms", Nested("ZEngine.Editor.OutlinePass+Uniforms, ZEngine.Editor"), ("active_one", "Active")),
        new("Editor/outline.wgsl", "Item", Nested("ZEngine.Editor.OutlinePass+Item, ZEngine.Editor")),
        new("Tools/imgui.wgsl", "Uniforms", Nested("ZEngine.Tools.ImGuiRenderer+Uniforms, ZEngine.Tools")),
        new("UI/ui.wgsl", "Uniforms", Nested("ZEngine.UI.UiRenderer+Uniforms, ZEngine.UI")),
    ];

    /// <summary>Structs a shader keeps in a buffer that have no C# struct to compare with, and why.</summary>
    private static readonly (string File, string Struct, string Reason)[] NotMirrored =
    [
        ("grass_common.wgsl", "Mover", "only inside GrassUniforms.movers, compared there against Mover0..Mover3 (xyz position, w radius)"),
        ("hiz.wgsl", "HizLevel", "HiZPass writes four uints per level into a uint buffer, there is no C# struct"),
        ("particle_struct.wgsl", "LiveParticles", "ends in an array without a length; only its 32 byte head is uploaded, as GpuLiveParticles (eight uints in the same order)"),
        ("particle_live.wgsl", "LiveParticlesOut", "LiveParticles with the count atomic, for the compute stage that fills it; same head, see there"),
        ("sheet_blade.wgsl", "Blade", "written by sheet_generate.wgsl on the GPU, never uploaded"),
    ];

    private static readonly Lazy<Dictionary<string, WgslLayout>> Shaders = new(LoadShaders);

    public static TheoryData<Mirror> AllMirrors() => new(Mirrors);

    [Theory]
    [MemberData(nameof(AllMirrors))]
    public void MirrorHasTheLayoutOfTheShaderStruct(Mirror mirror)
    {
        var problems = Compare(mirror);
        Assert.True(problems.Count == 0, $"{mirror}:\n  " + string.Join("\n  ", problems));
    }

    [Fact]
    public void EveryStructInABufferIsMirroredOrSaysWhyNot()
    {
        var inBuffers = Shaders.Value.SelectMany(group => group.Value.BufferStructs()).ToHashSet();
        var listed = Mirrors.Select(mirror => (mirror.File, Name: mirror.Struct)).Concat(NotMirrored.Select(entry => (entry.File, Name: entry.Struct))).ToList();
        foreach (var mirror in Mirrors.OrderBy(mirror => mirror.File, StringComparer.Ordinal))
            output.WriteLine($"{mirror.File,-28} {mirror.Struct,-18} {LayoutOf(mirror.File).Struct(mirror.File, mirror.Struct).Size,5} bytes  {mirror.Clr.Name}");
        foreach (var (file, name, reason) in NotMirrored)
            output.WriteLine($"{file,-28} {name,-18} not compared: {reason}");
        var missing = inBuffers.Except(listed).Select(entry => $"{entry.File} {entry.Name} ({LayoutOf(entry.File).Struct(entry.File, entry.Name).Size} bytes) is in a buffer but neither in Mirrors nor in NotMirrored");
        var stale = listed.Except(inBuffers).Select(entry => $"{entry.File} {entry.Name} is listed but no shader keeps it in a buffer");
        var twice = listed.GroupBy(entry => entry).Where(group => group.Count() > 1).Select(group => $"{group.Key.File} {group.Key.Name} is listed {group.Count()} times");
        var problems = missing.Concat(stale).Concat(twice).Order(StringComparer.Ordinal).ToList();
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [Fact]
    public void LayoutRulesGiveTheOffsetsOfTheSpecification()
    {
        // The example of the WGSL specification, section "Structure Member Layout".
        var layout = new WgslLayout();
        layout.Add("spec.wgsl", """
            const COUNT = 3u;
            struct A { u: f32, v: f32, w: vec2<f32>, x: f32 }
            struct B { a: vec2<f32>, b: vec3<f32>, c: f32, d: f32, e: A, f: vec3<f32>, g: array<A, COUNT>, h: i32 }
            struct C { @size(16) a: f32, @align(16) b: u32, m: mat3x3<f32>, n: mat2x2f, /* rows */ o: mat4x4f, tail: array<vec3f> }
            @group(0) @binding(0) var<uniform> b: B;
            @group(0) @binding(1) var<storage, read> c: array<C>;
            """);
        var a = layout.Struct("spec.wgsl", "A");
        Assert.Equal((24, 8), (a.Size, a.Align));
        var b = layout.Struct("spec.wgsl", "B");
        Assert.Equal((160, 16), (b.Size, b.Align));
        Assert.Equal([0, 16, 28, 32, 40, 64, 80, 152], b.Members.Select(member => member.Offset));
        var c = layout.Struct("spec.wgsl", "C");
        Assert.Equal([0, 16, 32, 80, 96, 160], c.Members.Select(member => member.Offset));
        Assert.Equal([16, 4, 48, 16, 64, 16], c.Members.Select(member => member.Size));
        Assert.True(c.RuntimeSized);
        Assert.Equal([("spec.wgsl", "A"), ("spec.wgsl", "B"), ("spec.wgsl", "C")], layout.BufferStructs());
        var scalars = new List<LayoutScalar>();
        layout.Flatten("spec.wgsl", "B", 0, "", scalars);
        Assert.Equal(31, scalars.Count);
        Assert.Contains(new LayoutScalar(136, "f32", "g[2].w.x"), scalars);
        Assert.Contains(new LayoutScalar(152, "i32", "h"), scalars);
    }

    [Fact]
    public void ComparisonCatchesAShiftedFieldAWrongKindAndARename()
    {
        var layout = new WgslLayout();
        layout.Add("probe.wgsl", "struct S { origin: vec3f, count: u32, scale: f32, pad0: f32, size: vec2f }");
        Assert.Empty(Compare(layout, new Mirror("probe.wgsl", "S", typeof(Good))));
        Assert.Contains(Compare(layout, new Mirror("probe.wgsl", "S", typeof(Shifted))), problem => problem.Contains("size", StringComparison.Ordinal));
        Assert.Contains(Compare(layout, new Mirror("probe.wgsl", "S", typeof(WrongKind))), problem => problem.Contains("count", StringComparison.Ordinal) && problem.Contains("f32", StringComparison.Ordinal));
        Assert.Contains(Compare(layout, new Mirror("probe.wgsl", "S", typeof(Renamed))), problem => problem.Contains("Zoom", StringComparison.Ordinal));
        Assert.Empty(Compare(layout, new Mirror("probe.wgsl", "S", typeof(Renamed), ("scale", "Zoom"))));
        Assert.Contains(Compare(layout, new Mirror("probe.wgsl", "S", typeof(Split))), problem => problem.Contains("\"size\", \"Width,Height\"", StringComparison.Ordinal));
        Assert.Empty(Compare(layout, new Mirror("probe.wgsl", "S", typeof(Split), ("size", "Width,Height"))));
    }

#pragma warning disable CS0649, CS0169 // the fields are only laid out, never written
    private struct Good { public System.Numerics.Vector3 Origin; public uint Count; public float Scale; public float Pad; public System.Numerics.Vector2 Size; }
    private struct Shifted { public System.Numerics.Vector3 Origin; public uint Count; public float Scale; public System.Numerics.Vector2 Size; }
    private struct WrongKind { public System.Numerics.Vector3 Origin; public float Count; public float Scale; public float Pad; public System.Numerics.Vector2 Size; }
    private struct Renamed { public System.Numerics.Vector3 Origin; public uint Count; public float Zoom; public float Pad; public System.Numerics.Vector2 Size; }
    private struct Split { public System.Numerics.Vector3 Origin; public uint Count; public float Scale; public float Pad; public float Width; public float Height; }
#pragma warning restore CS0649, CS0169

    private static List<string> Compare(Mirror mirror) => Compare(LayoutOf(mirror.File), mirror);

    private static List<string> Compare(WgslLayout layout, Mirror mirror)
    {
        var problems = new List<string>();
        var shader = layout.Struct(mirror.File, mirror.Struct);
        if (shader.File != mirror.File)
            problems.Add($"the struct is declared in {shader.File}, not in {mirror.File}");
        if (shader.RuntimeSized)
            problems.Add("the shader struct ends in an array without a length; compare its element instead");
        // A uniform buffer may be longer than its struct, the distance between the elements of an array may not.
        var size = ClrLayout.SizeOf(mirror.Clr);
        if (size < shader.Size || size > shader.Size && layout.IsArrayElement(shader.File, shader.Name))
            problems.Add($"size: shader {shader.Size} bytes, C# {size} bytes");

        // 1. A scalar of the same kind at every offset; C# may only have more where the shader has padding and the field says so.
        var shaderScalars = new List<LayoutScalar>();
        layout.Flatten(mirror.File, mirror.Struct, 0, "", shaderScalars);
        var clrScalars = new List<LayoutScalar>();
        ClrLayout.Flatten(mirror.Clr, 0, "", clrScalars);
        var clrAt = clrScalars.ToDictionary(scalar => scalar.Offset);
        var shaderOffsets = shaderScalars.Select(scalar => scalar.Offset).ToHashSet();
        var reported = new HashSet<string>();
        foreach (var scalar in shaderScalars)
        {
            // The elements of an array repeat the same difference: the first one is enough.
            if (clrAt.TryGetValue(scalar.Offset, out var clr) && (clr.Kind == scalar.Kind || clr.Kind == ClrLayout.EnumKind && scalar.Kind != "f32") || !reported.Add(ArrayIndex().Replace(scalar.Path, "[]")))
                continue;
            problems.Add($"offset {scalar.Offset}: shader {scalar.Kind} {scalar.Path}, " + (clr.Path == null ? "nothing in C#" : $"C# {clr.Kind} {clr.Path}"));
        }
        foreach (var scalar in clrScalars.Where(scalar => !shaderOffsets.Contains(scalar.Offset) && !IsPadding(scalar.Path)))
        {
            if (reported.Add(ArrayIndex().Replace(scalar.Path, "[]")))
                problems.Add($"offset {scalar.Offset}: C# {scalar.Kind} {scalar.Path} lies where the shader struct has padding");
        }

        // 2. Fields pair up by where they start. One to one, the names agree; anything else is declared in the mirror.
        var clrFields = ClrLayout.Fields(mirror.Clr).Where(field => shaderOffsets.Overlaps(Enumerable.Range(field.Offset, field.Size))).Select(field => (field.Name, field.Offset)).ToList();
        var shaderFields = shader.Members.Select(member => (member.Name, member.Offset)).ToList();
        var declared = mirror.Names.ToDictionary(entry => entry.Shader, entry => entry.Clr);
        var used = new HashSet<string>();
        int i = 0, j = 0;
        while (i < shaderFields.Count && j < clrFields.Count)
        {
            if (shaderFields[i].Offset != clrFields[j].Offset)
            {
                problems.Add($"shader {shaderFields[i].Name} starts at {shaderFields[i].Offset}, C# {clrFields[j].Name} at {clrFields[j].Offset}");
                break;
            }
            int nextI = i + 1, nextJ = j + 1;
            while (Start(shaderFields, nextI, shader.Size) != Start(clrFields, nextJ, shader.Size))
            {
                if (Start(shaderFields, nextI, shader.Size) < Start(clrFields, nextJ, shader.Size))
                    nextI++;
                else
                    nextJ++;
            }
            var shaderNames = string.Join(",", shaderFields[i..nextI].Select(field => field.Name));
            var clrNames = string.Join(",", clrFields[j..nextJ].Select(field => field.Name));
            if (declared.TryGetValue(shaderNames, out var expected))
            {
                used.Add(shaderNames);
                if (expected != clrNames)
                    problems.Add($"shader {shaderNames} is declared to be C# {expected}, but is {clrNames}");
            }
            else if (nextI - i != 1 || nextJ - j != 1)
                problems.Add($"shader {shaderNames} (offset {shaderFields[i].Offset}) covers C# {clrNames}: check the order by hand and declare it: (\"{shaderNames}\", \"{clrNames}\")");
            else if (Normalize(shaderNames) != Normalize(clrNames) && !(IsPadding(shaderNames) && IsPadding(clrNames)))
                problems.Add($"offset {shaderFields[i].Offset}: shader {shaderNames}, C# {clrNames}; rename one, or declare (\"{shaderNames}\", \"{clrNames}\")");
            i = nextI;
            j = nextJ;
        }
        foreach (var name in declared.Keys.Where(name => !used.Contains(name)))
            problems.Add($"the mirror declares names for shader {name}, which pairs up without it");
        return problems;
    }

    [GeneratedRegex(@"// #file (\S+)\n.*?// #end \1\n", RegexOptions.Singleline)]
    private static partial Regex IncludedFile();

    [GeneratedRegex(@"\[\d+\]")]
    private static partial Regex ArrayIndex();

    private static int Start(List<(string Name, int Offset)> fields, int index, int end) => index < fields.Count ? fields[index].Offset : end;

    private static string Normalize(string name) => name.Replace("_", "", StringComparison.Ordinal).ToLowerInvariant();

    /// <summary>A field that only fills space: its own name, the last part of its path, starts with "pad".</summary>
    private static bool IsPadding(string path) => Normalize(path.Split('.')[^1]).StartsWith("pad", StringComparison.Ordinal) || Normalize(path.Split('.')[0]).StartsWith("pad", StringComparison.Ordinal);

    private static Type Nested(string name) => Type.GetType(name, throwOnError: true)!;

    private static WgslLayout LayoutOf(string file) => Shaders.Value[file.Contains('/', StringComparison.Ordinal) ? file[..file.IndexOf('/', StringComparison.Ordinal)] : "Render"];

    /// <summary>The embedded shaders of each assembly that has any; the files of all but ZEngine.Render are named "Editor/grid.wgsl".</summary>
    private static Dictionary<string, WgslLayout> LoadShaders()
    {
        var layouts = new Dictionary<string, WgslLayout>();
        foreach (var group in new[] { "Render", "Editor", "Tools", "UI" })
        {
            var assembly = Assembly.Load(new AssemblyName($"ZEngine.{group}"));
            var layout = layouts[group] = new WgslLayout();
            var prefix = $"ZEngine.{group}.Shaders.";
            foreach (var resource in assembly.GetManifestResourceNames().Where(name => name.StartsWith(prefix, StringComparison.Ordinal) && name.EndsWith(".wgsl", StringComparison.Ordinal)))
            {
                using var reader = new StreamReader(assembly.GetManifestResourceStream(resource)!);
                layout.Add((group == "Render" ? "" : group + "/") + resource[prefix.Length..], reader.ReadToEnd());
            }
        }
        // The lighting pass declares its group 2 buffers in C#: what is left of its module without the included files.
        layouts["Render"].Add("LightingPass.cs", IncludedFile().Replace(LightingPass.SourceFor(GBufferLayout.Default), ""));
        return layouts;
    }
}
