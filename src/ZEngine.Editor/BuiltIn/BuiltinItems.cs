using System.Numerics;
using ZEngine.Audio;
using ZEngine.Core.Scenes;
using ZEngine.Render;
using ZEngine.Simulation;
using ZEngine.Tools.Kit;

namespace ZEngine.Editor;

/// <summary>What the asset panel offers without a file: shapes, lights, cameras, volumes.</summary>
internal static class BuiltinItems
{
    private const string Shapes = "形状";
    private const string Lights = "灯和机位";
    private const string Effects = "风和水";
    internal const string Audio = "音频";
    private const string Offscreen = "镜头外";

    // What looks right at exposure 1; divided by the exposure, because some scenes use physical units and 0.01.
    internal const float SunIntensity = 2f;
    private const float PointIntensity = 5f;
    private const float SpotIntensity = 15f;

    public static void Register(EditorExtensions extensions, RenderSettings settings)
    {
        extensions.AddItem(new BuiltinItem("box", "盒子", Shapes, UiIcon.Cube, (edit, world) => Box(edit, "box", null, world, Vector3.One)));
        extensions.AddItem(new BuiltinItem("ground", "地面", Shapes, UiIcon.Cube, Ground));
        extensions.AddItem(new BuiltinItem("room", "房间", Shapes, UiIcon.Room, Room));
        extensions.AddItem(new BuiltinItem("point_light", "点光", Lights, UiIcon.Light, (edit, world) => Light(edit, "point_light", world, "point", PointIntensity / settings.Exposure, 8f), 1.5f));
        extensions.AddItem(new BuiltinItem("spot_light", "聚光", Lights, UiIcon.Light, (edit, world) => Light(edit, "spot_light", Down(world), "spot", SpotIntensity / settings.Exposure, 12f), 2.5f));
        extensions.AddItem(new BuiltinItem("sun", "太阳", Lights, UiIcon.Sun, (edit, world) => Light(edit, "sun", Matrix4x4.CreateFromYawPitchRoll(0.6f, -0.9f, 0f) * Matrix4x4.CreateTranslation(world.Translation), "directional", SunIntensity / settings.Exposure, 0f), 3f));
        extensions.AddItem(new BuiltinItem("camera", "机位", Lights, UiIcon.Camera, (edit, world) => With(edit, "camera", "camera", world), 1.6f));
        extensions.AddItem(new BuiltinItem("wind", "风", Effects, UiIcon.Wind, (edit, world) => With(edit, "wind", "wind_volume", world), 1f));
        extensions.AddItem(new BuiltinItem("water", "浅水", Effects, UiIcon.Water, (edit, world) => With(edit, "water", "water", world), 0.05f));
        // Half as high as they are, so that the box stands on the floor.
        extensions.AddItem(new BuiltinItem("reverb_zone", "混响区", Audio, UiIcon.Reverb, (edit, world) => With(edit, "reverb", "reverb_zone", world), new ReverbZoneComponent().Size.Y * 0.5f));
        extensions.AddItem(new BuiltinItem("echo_zone", "回声区", Audio, UiIcon.Echo, (edit, world) => With(edit, "echo", "echo_zone", world), new EchoZoneComponent().Size.Y * 0.5f));
        extensions.AddItem(new BuiltinItem("offscreen_node", "镜头外节点", Offscreen, UiIcon.Link, (edit, world) => With(edit, "node", "offscreen_node", world), 0.2f));
        extensions.AddItem(new BuiltinItem("offscreen", "镜头外模拟", Offscreen, UiIcon.Creature, OffscreenRules, 0.2f));
        extensions.AddItem(new BuiltinItem("sound_source", "声源", Audio, UiIcon.Sound, (edit, world) => With(edit, "sound", "sound_source", world), 1f));
    }

    private static string OffscreenRules(SceneEdit edit, Matrix4x4 world)
    {
        if (edit.Scene.Each<OffscreenComponent>().Any())
            throw new EditRefusedException("场景里已经有“镜头外模拟”了，只能有一个");
        return With(edit, "offscreen", "offscreen", world);
    }

    internal static string With(SceneEdit edit, string name, string component, Matrix4x4 world)
    {
        var id = edit.Add(name, null, world);
        edit.AddComponent(id, component);
        return id;
    }

    private static string Box(SceneEdit edit, string name, string? parent, Matrix4x4 world, Vector3 size)
    {
        var id = edit.Add(name, parent, world);
        edit.Set(id, "box", "size", FieldText.Format(size), human: false);
        edit.Set(id, "box", "material", "default", human: false);
        // Solid in a streamed world; a single scene does not read it.
        edit.Set(id, "collider", "shape", "box", human: false);
        edit.Set(id, "collider", "size", FieldText.Format(size), human: false);
        return id;
    }

    // What creatures stand on: in a world every solid box does, a single scene has one procedural ground around its origin.
    private static string Ground(SceneEdit edit, Matrix4x4 world)
    {
        const float thick = 0.2f;
        if (edit.IsWorld)
            return Box(edit, "ground", null, Matrix4x4.CreateTranslation(0f, -thick * 0.5f, 0f) * world, new Vector3(16f, thick, 16f));
        if (edit.Scene.Each<TerrainComponent>().Any())
            throw new EditRefusedException("场景里已经有地面了，一个场景只能有一块");
        var id = edit.Add("ground", null, Matrix4x4.Identity);
        edit.AddComponent(id, "terrain");
        return id;
    }

    // Floor, four walls and a ceiling of 0.2 m around a space of 8 x 3 x 6 m, its floor where it was dropped. The wall in
    // front has a gap of 1.2 m to walk through.
    private static string Room(SceneEdit edit, Matrix4x4 world)
    {
        const float thick = 0.2f;
        const float door = 1.2f;
        var inside = new Vector3(8f, 3f, 6f);
        var room = edit.Add("room", null, world);
        var outer = inside.X + 2f * thick;
        Part("floor", new Vector3(0f, -thick * 0.5f, 0f), new Vector3(outer, thick, inside.Z + 2f * thick));
        Part("ceiling", new Vector3(0f, inside.Y + thick * 0.5f, 0f), new Vector3(outer, thick, inside.Z + 2f * thick));
        Part("wall_back", new Vector3(0f, inside.Y * 0.5f, -(inside.Z + thick) * 0.5f), new Vector3(outer, inside.Y, thick));
        Part("wall_left", new Vector3(-(inside.X + thick) * 0.5f, inside.Y * 0.5f, 0f), new Vector3(thick, inside.Y, inside.Z));
        Part("wall_right", new Vector3((inside.X + thick) * 0.5f, inside.Y * 0.5f, 0f), new Vector3(thick, inside.Y, inside.Z));
        var half = (outer - door) * 0.5f;
        Part("wall_front_left", new Vector3(-(door + half) * 0.5f, inside.Y * 0.5f, (inside.Z + thick) * 0.5f), new Vector3(half, inside.Y, thick));
        Part("wall_front_right", new Vector3((door + half) * 0.5f, inside.Y * 0.5f, (inside.Z + thick) * 0.5f), new Vector3(half, inside.Y, thick));
        return room;

        void Part(string name, Vector3 center, Vector3 size) => Box(edit, name, room, Matrix4x4.CreateTranslation(center) * world, size);
    }

    private static string Light(SceneEdit edit, string name, Matrix4x4 world, string type, float intensity, float range)
    {
        var id = edit.Add(name, null, world);
        edit.Set(id, "light", "type", type, human: false);
        edit.Set(id, "light", "intensity", FieldText.Format(intensity), human: false);
        edit.Set(id, "light", "range", FieldText.Format(range), human: false);
        return id;
    }

    // Lights shine along -Z.
    private static Matrix4x4 Down(Matrix4x4 world) => Matrix4x4.CreateRotationX(-MathF.PI * 0.5f) * world;
}
