#if DEBUG
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using ZEngine.Analyzers;
using ZEngine.Core.Scenes;
using ZEngine.Editor;
using ZEngine.Tools.Kit;

namespace ZEngine.Tests;

/// <summary><see cref="ExtensionGenerator"/>: every kind of editor extension is found, and one that cannot be registered is an error.</summary>
public sealed class ExtensionGeneratorTests
{
    private const string Usings = """
        using System.Numerics;
        using ZEngine.Core.Scenes;
        using ZEngine.Editor;
        using ZEngine.Tools.Kit;

        namespace Probe.Game;

        """;

    private const string EveryKind = Usings + """
        public struct Door;

        internal sealed class DoorGizmo : IGizmo<Door>
        {
            public void Draw(GizmoContext gizmo, in Door door)
            {
            }
        }

        [Inspector(typeof(Door))]
        public sealed class DoorInspector : IInspector
        {
            public void Draw(InspectorContext inspector) => inspector.Fields();
        }

        [Panel("doors", "门 \"全部\"", Side = UiDockSide.Bottom, Open = true)]
        public sealed class DoorsPanel : EditorPanel
        {
            public override void Draw(EditorContext editor, Ui ui)
            {
            }
        }

        [Overlay("doors", "门", Open = true)]
        internal sealed class DoorsOverlay : EditorOverlay
        {
            public override void Draw(EditorContext editor, OverlayContext overlay)
            {
            }
        }

        public static class DoorMenu
        {
            [MenuItem("工具/关门")]
            internal static void Close(EditorContext editor)
            {
            }

            [MenuItem("工具/开门")]
            public static void Open(EditorContext editor)
            {
            }

            [AssetItem("door", "门", "建筑", Icon = UiIcon.Room, Clearance = 0.5f)]
            public static string Place(SceneEdit edit, System.Numerics.Matrix4x4 world) => edit.Add("door", null, world);
        }

        public sealed class DoorImporter : IAssetImporter
        {
            public string Extensions => ".door";

            public string Group => "门";

            public UiIcon Icon => UiIcon.Cube;

            public string Place(SceneEdit edit, AssetFile file, Matrix4x4 world) => edit.Add(file.Name, null, world);
        }
        """;

    [Fact]
    public void EveryKindIsRegistered()
    {
        var (compilation, diagnostics) = Generate(EveryKind);
        Assert.Empty(diagnostics);
        using var image = new MemoryStream();
        var result = compilation.Emit(image);
        Assert.True(result.Success, string.Join('\n', result.Diagnostics));
        image.Position = 0;
        // In the context of this assembly, so that the probe sees the same EditorExtensions.
        var context = new AssemblyLoadContext("editor probe", isCollectible: true);
        context.Resolving += static (_, name) => AssemblyLoadContext.GetLoadContext(typeof(ExtensionGeneratorTests).Assembly)!.LoadFromAssemblyName(name);
        var extensions = new EditorExtensions();
        context.LoadFromStream(image).GetType("Probe.Game.GeneratedExtensions")!.GetMethod("Register")!.Invoke(null, [extensions]);
        Assert.Equal("DoorGizmo", Assert.Single(extensions.Gizmos).Name);
        var panel = Assert.Single(extensions.Panels);
        Assert.Equal(("doors", "门 \"全部\"", UiDockSide.Bottom, true), (panel.Id, panel.Title, panel.Side, panel.Open));
        var overlay = Assert.Single(extensions.Overlays);
        Assert.Equal(("doors", "门", true, "DoorsOverlay"), (overlay.Id, overlay.Title, overlay.Open, overlay.Content.GetType().Name));
        var (menu, entries) = Assert.Single(extensions.Menus);
        Assert.Equal("工具", menu);
        Assert.Equal(["关门", "开门"], entries.Select(entry => entry.Label));
        var item = Assert.Single(extensions.Items);
        Assert.Equal(("door", "门", "建筑", UiIcon.Room, 0.5f), (item.Name, item.Label, item.Group, item.Icon, item.Clearance));
        Assert.Equal("DoorImporter", extensions.ImporterOf("games/a/b.door")!.GetType().Name);
        Assert.Null(extensions.ImporterOf("games/a/b.window"));
    }

    [Theory]
    [InlineData("internal static class Tools { [MenuItem(\"工具/a\")] public static int Run(EditorContext editor) => 0; }", "static void Name")]
    [InlineData("internal static class Tools { [AssetItem(\"a\", \"A\", \"B\")] public static void Place(SceneEdit edit, System.Numerics.Matrix4x4 world) { } }", "static string Name")]
    [InlineData("internal static class Tools { [MenuItem(\"工具/a\")] private static void Run(EditorContext editor) { } }", "public or internal")]
    [InlineData("internal sealed class Board(int size) : EditorPanel { public int Size = size; public override void Draw(EditorContext editor, Ui ui) { } }", "")]
    [InlineData("[Panel(\"a\", \"A\")] internal sealed class Board(int size) : EditorPanel { public int Size = size; public override void Draw(EditorContext editor, Ui ui) { } }", "constructor")]
    [InlineData("[Panel(\"a\", \"A\")] internal sealed class Board { }", "EditorPanel")]
    [InlineData("[Overlay(\"a\", \"A\")] internal sealed class Board { }", "EditorOverlay")]
    [InlineData("internal static class Outer { private struct Door; private sealed class DoorGizmo : IGizmo<Door> { public void Draw(GizmoContext gizmo, in Door door) { } } }", "public or internal")]
    public void OneThatCannotBeRegisteredIsAnError(string source, string expected)
    {
        var (_, diagnostics) = Generate(Usings + source);
        if (expected.Length == 0)
        {
            Assert.Empty(diagnostics);
            return;
        }
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(ExtensionGenerator.ExtensionId, diagnostic.Id);
        Assert.Contains(expected, diagnostic.GetMessage());
    }

    [Fact]
    public void TwoPanelsWithOneIdAreRefused()
    {
        var extensions = new EditorExtensions();
        extensions.AddPanel("a", "A", UiDockSide.Left, false, new Blank());
        Assert.Throws<ArgumentException>(() => extensions.AddPanel("a", "B", UiDockSide.Left, false, new Blank()));
        Assert.Throws<ArgumentException>(() => extensions.AddMenuItem("没有斜杠", _ => { }));
        extensions.AddOverlay("a", "A", false, new Nothing());
        Assert.Throws<ArgumentException>(() => extensions.AddOverlay("a", "B", true, new Nothing()));
    }

    private sealed class Nothing : EditorOverlay
    {
        public override void Draw(EditorContext editor, OverlayContext overlay)
        {
        }
    }

    private sealed class Blank : EditorPanel
    {
        public override void Draw(EditorContext editor, Ui ui)
        {
        }
    }

    private static (Compilation Compilation, IReadOnlyList<Diagnostic> Diagnostics) Generate(string source)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Where(path => path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)).Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create("Probe.Game", [CSharpSyntaxTree.ParseText(source)], references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        CSharpGeneratorDriver.Create(new ExtensionGenerator()).RunGeneratorsAndUpdateCompilation(compilation, out var generated, out var diagnostics);
        return (generated, diagnostics);
    }
}
#endif
