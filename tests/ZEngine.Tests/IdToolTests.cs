using ZEngine.Core.Ids;

namespace ZEngine.Tests;

public sealed class IdToolTests : IDisposable
{
    private const string ActionsSourceText = """"
        namespace Game;

        /// <summary>Hero actions, e.g. hero.jump.</summary>
        public static class Actions
        {
            [Id("hero.jump")] public const string Jump = "hero.jump";
            [Id("hero.run")]
            public const string Run = "hero.run";
            // [Id("hero.old")] public const string Old = "hero.old";
            public const string Probe = """[Id("hero.probe")]""";
            public static int Code(Hero hero) => hero.jump;
            public const string Key = "input.000001.hero.jump = 1";
            public const string Other = "hero.jumps";
        }
        """";

    // Raw literals follow the line endings of this file's checkout; the fixtures use LF.
    private static readonly string ActionsSource = ActionsSourceText.ReplaceLineEndings("\n");

    private const string ParamsText = "hero.jump.height = 2\nui.cursor = hero.jumper\nui.action = hero.jump\n";
    private const string ReplayText = "replay.format = 1\ninput.000003.hero.jump = 1\ninput.000004.hero.run = 1\n";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "zengine-ids-" + Path.GetRandomFileName());

    public IdToolTests()
    {
        Write("src/Actions.cs", ActionsSource);
        Write("data/a.params", ParamsText);
        Write("data/r.replay", ReplayText);
        Write("docs/notes.md", "hero.jump\n");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void FindsDeclarationsOutsideCommentsAndLiterals()
    {
        var workspace = Open();
        Assert.Equal(["hero.jump", "hero.run"], workspace.Declarations.Select(d => d.Id).ToArray());
        Assert.Equal("src/Actions.cs:6", workspace.Declarations[0].Location);
        Assert.Equal("src/Actions.cs:7", workspace.Declarations[1].Location);
    }

    [Fact]
    public void ReferencesAreLiteralsAndDataButNotDeclarationsCommentsOrCode()
    {
        var references = Open().References("hero.jump");
        Assert.Equal(["data/a.params:3", "data/r.replay:2", "src/Actions.cs:12"], references.Select(r => $"{r.Path}:{r.Line}").ToArray());
        Assert.DoesNotContain(Open().References("hero.run"), r => r.Path.EndsWith(".cs", StringComparison.Ordinal));
    }

    [Fact]
    public void RenameRewritesReferencesAndAppendsRecord()
    {
        var baseline = Open().Declarations;
        var result = Open().Rename("hero.jump", "hero.leap");
        Assert.True(result.Success, string.Join("\n", result.Messages));

        var source = Read("src/Actions.cs");
        Assert.Contains("""[Id("hero.leap")] public const string Jump = "hero.leap";""", source);
        Assert.Contains("e.g. hero.leap.", source);
        Assert.Contains("\"input.000001.hero.leap = 1\"", source);
        Assert.Contains("=> hero.jump;", source);
        Assert.Contains("\"hero.jumps\"", source);
        Assert.Equal("hero.jump.height = 2\nui.cursor = hero.jumper\nui.action = hero.leap\n", Read("data/a.params"));
        Assert.Equal("replay.format = 1\ninput.000003.hero.leap = 1\ninput.000004.hero.run = 1\n", Read("data/r.replay"));
        Assert.Equal("hero.jump\n", Read("docs/notes.md"));
        Assert.EndsWith("\nrenamed.hero.jump = hero.leap\n", Read("ids/hero.ids"));

        Assert.Empty(Open().Check(baseline));
    }

    [Theory]
    [InlineData("hero.jump", "hero.run", "already declared")]
    [InlineData("hero.jump", "Hero.leap", "not a valid id")]
    [InlineData("hero.nope", "hero.leap", "not declared")]
    [InlineData("hero.jump", "hero.gone", "may not be used")]
    [InlineData("hero.jump", "ext.hero.jump", "contains 'hero.jump'")]
    [InlineData("hero.run", "hero.sprint", "ends with 'hero.run'")]
    public void RenameRefuses(string oldId, string newId, string reason)
    {
        Write("ids/hero.ids", "reserved.hero.gone = deleted\n");
        Write("src/Other.cs", "namespace Game; [Id(\"ext.hero.run\")] public struct Other { }\n");
        var before = Read("src/Actions.cs");
        var result = Open().Rename(oldId, newId);
        Assert.False(result.Success);
        Assert.Contains(reason, result.Messages[0]);
        Assert.Equal(before, Read("src/Actions.cs"));
    }

    [Fact]
    public void DeleteRefusesWhileReferencedThenReserves()
    {
        var baseline = Open().Declarations;
        var refused = Open().Delete("hero.run", new HashSet<string>());
        Assert.False(refused.Success);
        Assert.Contains(refused.Messages, m => m.Contains("data/r.replay:3", StringComparison.Ordinal));
        Assert.False(File.Exists(Path.Combine(_root, "ids/hero.ids")));

        Write("data/r.replay", "replay.format = 1\ninput.000003.hero.jump = 1\n");
        var deleted = Open().Delete("hero.run", new HashSet<string>());
        Assert.True(deleted.Success, string.Join("\n", deleted.Messages));
        Assert.Contains(deleted.Messages, m => m.Contains("src/Actions.cs:7", StringComparison.Ordinal));
        Assert.EndsWith("\nreserved.hero.run = deleted\n", Read("ids/hero.ids"));

        // Still declared: reported until the declaration is removed.
        Assert.Contains(Open().Check(baseline), p => p.Contains("may not be declared", StringComparison.Ordinal));
        Write("src/Actions.cs", ActionsSource.Replace("    [Id(\"hero.run\")]\n    public const string Run = \"hero.run\";\n", "", StringComparison.Ordinal));
        Assert.Empty(Open().Check(baseline));
        Assert.False(Open().Delete("hero.run", new HashSet<string>()).Success);
    }

    [Fact]
    public void DeleteAcceptsIdKnownOnlyFromBaseline()
    {
        Assert.False(Open().Delete("hero.nope", new HashSet<string>()).Success);
        Assert.True(Open().Delete("hero.nope", new HashSet<string> { "hero.nope" }).Success);
    }

    [Fact]
    public void CheckCatchesIdsChangedWithoutTheTool()
    {
        var baseline = Open().Declarations;
        Write("src/Actions.cs", ActionsSource.Replace("\"hero.run\"", "\"hero.sprint\"", StringComparison.Ordinal));
        var problems = Open().Check(baseline);
        Assert.Contains(problems, p => p.StartsWith("src/Actions.cs:7 (base): 'hero.run' disappeared", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.StartsWith("data/r.replay:3: input action 'hero.run' does not resolve", StringComparison.Ordinal));
        Assert.Equal(2, problems.Count);
    }

    [Fact]
    public void CheckFollowsRenameChainToADeclaredId()
    {
        var baseline = Open().Declarations;
        Assert.True(Open().Rename("hero.jump", "hero.leap").Success);
        Assert.True(Open().Rename("hero.leap", "hero.hop").Success);
        Assert.Empty(Open().Check(baseline));

        Write("src/Actions.cs", Read("src/Actions.cs").Replace("hero.hop", "hero.skip", StringComparison.Ordinal));
        var problem = Assert.Single(Open().Check(baseline), p => p.Contains("(base)", StringComparison.Ordinal));
        Assert.Contains("renamed to 'hero.hop', which is not declared", problem);
    }

    [Fact]
    public void CheckReportsDuplicatesAndStaleNames()
    {
        Assert.True(Open().Rename("hero.jump", "hero.leap").Success);
        Write("src/More.cs", "namespace Game; [Id(\"hero.run\")] public struct Run2 { }\n");
        Write("data/b.params", "hero.jump = 1\n");
        var problems = Open().Check([]);
        Assert.Contains(problems, p => p.Contains("'hero.run' is declared 2 times", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.StartsWith("data/b.params:1: 'hero.jump' is renamed to 'hero.leap'", StringComparison.Ordinal));
        Assert.Equal(2, problems.Count);
    }

    [Fact]
    public void BrokenRegistryFailsCheckAndBlocksCommands()
    {
        Write("ids/hero.ids", "reserved.other.x = deleted\n");
        var workspace = Open();
        Assert.Contains("belongs to module 'other'", Assert.Single(workspace.Check([])));
        Assert.False(workspace.Rename("hero.jump", "hero.leap").Success);
    }

    [Fact]
    public void RegistryFileRoundTripsSorted()
    {
        var registry = new IdRegistryFile("hero");
        registry.Reserved.Add("hero.fly", IdRegistryFile.Deleted);
        registry.Renames.Add("hero.walk", "hero.stroll");
        registry.Renames.Add("hero.jump", "hero.leap");
        var text = registry.ToText();
        Assert.Equal("renamed.hero.jump = hero.leap\nrenamed.hero.walk = hero.stroll\nreserved.hero.fly = deleted\n", string.Join("\n", text.Split('\n').Skip(1)));
        Assert.StartsWith("# ", text);
        Assert.Equal(text, IdRegistryFile.Parse(text, "hero", "hero.ids").ToText());
        Assert.Equal("hero", IdRegistryFile.ModuleOfPath("ids/hero.ids"));
        Assert.Null(IdRegistryFile.ModuleOfPath("ids/sub/hero.ids"));
        Assert.Null(IdRegistryFile.ModuleOfPath("src/hero.ids"));
    }

    [Theory]
    [InlineData("hero", "renamed.other.jump = other.leap\n", "belongs to module 'other'")]
    [InlineData("hero", "hero.jump = 1\n", "unknown key")]
    [InlineData("hero", "reserved.hero.fly = gone\n", "must be 'deleted' or 'renamed'")]
    [InlineData("hero", "renamed.hero.jump = Leap\n", "must name the new id")]
    [InlineData("hero", "renamed.hero.jump = hero.jump\n", "must name the new id")]
    [InlineData("hero", "renamed.hero.jump = hero.leap\nreserved.hero.jump = deleted\n", "both renamed and reserved")]
    [InlineData("Hero", "", "not a valid module name")]
    [InlineData("hero", "renamed.hero = hero.x\n", "valid id")]
    public void RegistryFileRejects(string module, string text, string message)
    {
        var error = Assert.Throws<FormatException>(() => IdRegistryFile.Parse(text, module, "ids/x.ids"));
        Assert.Contains("ids/x.ids", error.Message);
        Assert.Contains(message, error.Message);
    }

    [Fact]
    public void LexerFindsCommentsAndAllLiteralKinds()
    {
        const string source = """"
            var a = "q\"uote" + @"verb""atim" + 'x' + '"' + '\'';
            // line "comment"
            /* block 'comment' */
            var b = $"hole {d["key"]} {{braces}}" + $@"v{x}" + """raw "quoted" text""";
            var c = $$"""{{x}}""";
            """";
        var regions = CSharpText.Regions(source.ReplaceLineEndings("\n"));
        var texts = regions.Select(r => (r.Kind, source.ReplaceLineEndings("\n")[r.Start..r.End])).ToArray();
        Assert.Equal(
            [
                (CSharpRegionKind.Literal, "\"q\\\"uote\""),
                (CSharpRegionKind.Literal, "@\"verb\"\"atim\""),
                (CSharpRegionKind.Literal, "'x'"),
                (CSharpRegionKind.Literal, "'\"'"),
                (CSharpRegionKind.Literal, "'\\''"),
                (CSharpRegionKind.Comment, "// line \"comment\""),
                (CSharpRegionKind.Comment, "/* block 'comment' */"),
                (CSharpRegionKind.Literal, "$\"hole {d[\"key\"]} {{braces}}\""),
                (CSharpRegionKind.Literal, "$@\"v{x}\""),
                (CSharpRegionKind.Literal, "\"\"\"raw \"quoted\" text\"\"\""),
                (CSharpRegionKind.Literal, "$$\"\"\"{{x}}\"\"\""),
            ],
            texts);
        Assert.True(CSharpText.IsRegularString(source, regions[0]));
        Assert.Equal("q\"uote", CSharpText.RegularStringValue(source, regions[0]));
        Assert.False(CSharpText.IsRegularString(source, regions[1]));
        Assert.False(CSharpText.IsRegularString(source, regions[9]));
    }

    [Fact]
    public void DeclarationFormsMatchTheAnalyzer()
    {
        const string source = """
            [Id("a.one")] class A { }
            [Serializable, ZEngine.Id( "a.two" )] class B { }
            [field: global::ZEngine.IdAttribute("a.three")] int C;
            [Id(@"a.verbatim")] class D { }
            [Id(Names.Constant)] class E { }
            var x = GetId("a.call");
            var y = Id("a.free");
            """;
        Assert.Equal(["a.one", "a.two", "a.three"], IdScan.Declarations("x.cs", source, CSharpText.Regions(source)).Select(d => d.Id).ToArray());
    }

    [Fact]
    public void TokensMatchWholeIds()
    {
        const string text = "hero.jump input.1.hero.jump hero.jump.x hero.jumps xhero.jump hero.jump_2 [hero.jump] hero.jump.";
        Assert.Equal([0, 18, 75, 86], IdScan.FindTokens(text, "hero.jump", 0, text.Length).ToArray());
    }

    [Fact]
    public void ReplayActionNames()
    {
        const string text = "replay.format = 1 # input.0.not.this = 1\n\ninput.000001.hero.jump = 1\nstart.world.tick = 3\ninput.2.hero.move_x = 5\n";
        Assert.Equal([("hero.jump", 3), ("hero.move_x", 5)], IdScan.ReplayActions(text).ToArray());
    }

    [Fact]
    public void ConditionalDeclarationsAreFlaggedAndFailTheCheck()
    {
        const string source = """"
            #if DEBUG
            [Id("a.debug")] class A { }
            #  if TRACE
            [Id("a.trace")] class T { }
            #  endif
            #else
            [Id("a.release")] class R { }
            #endif
            const string Text = """
            #if NOT_A_DIRECTIVE
            """;
            [Id("a.plain")] class B { }
            """";
        var declarations = IdScan.Declarations("x.cs", source.ReplaceLineEndings("\n"), CSharpText.Regions(source.ReplaceLineEndings("\n")));
        Assert.Equal(["a.debug", "a.trace", "a.release"], declarations.Where(d => d.Conditional).Select(d => d.Id).ToArray());
        Assert.False(declarations.Single(d => d.Id == "a.plain").Conditional);

        Write("src/Debug.cs", "namespace Game;\n#if DEBUG\n[Id(\"hero.debug\")] public struct Debug { }\n#endif\n");
        var problem = Assert.Single(Open().Check([]));
        Assert.StartsWith("src/Debug.cs:3: 'hero.debug' is declared inside #if", problem);
    }

    [Fact]
    public void DocsMentionsAreReportedButNotRewritten()
    {
        Assert.Equal(["docs/notes.md:1"], Open().DocumentMentions("hero.jump").Select(m => $"{m.Path}:{m.Line}").ToArray());
        var result = Open().Rename("hero.jump", "hero.leap");
        Assert.True(result.Success);
        Assert.Contains(result.Messages, m => m.StartsWith("docs still mention 'hero.jump'", StringComparison.Ordinal));
        Assert.Contains(result.Messages, m => m.Trim() == "docs/notes.md:1: hero.jump");
        Assert.Equal("hero.jump\n", Read("docs/notes.md"));
        Assert.DoesNotContain(Open().References("hero.jump"), r => r.Path.EndsWith(".md", StringComparison.Ordinal));
    }

    [Fact]
    public void ApplyRewritesLeftoverOldNamesToTheChainEnd()
    {
        var baseline = Open().Declarations;
        Assert.True(Open().Rename("hero.jump", "hero.leap").Success);
        Assert.True(Open().Rename("hero.leap", "hero.hop").Success);
        // Written on another branch before the renames were merged, then rebased.
        Write("data/late.replay", "replay.format = 1\ninput.000001.hero.jump = 1\ninput.000002.hero.leap = 0\n");
        Write("src/Late.cs", "namespace Game; static class Late { const string Key = \"hero.jump\"; }\n");
        var problems = Open().Check(baseline);
        Assert.Equal(3, problems.Count);
        Assert.All(problems, p => Assert.Contains("run 'ZTestbed ids apply'", p));

        var result = Open().ApplyRenames();
        Assert.True(result.Success, string.Join("\n", result.Messages));
        Assert.Contains("data/late.replay: 2 occurrence(s)", result.Messages);
        Assert.Equal("replay.format = 1\ninput.000001.hero.hop = 1\ninput.000002.hero.hop = 0\n", Read("data/late.replay"));
        Assert.Contains("\"hero.hop\"", Read("src/Late.cs"));
        Assert.Empty(Open().Check(baseline));
        Assert.Equal(["nothing to rewrite"], Open().ApplyRenames().Messages.Take(1).ToArray());
    }

    [Fact]
    public void ApplyLeavesNamesWhoseChainEndsNowhere()
    {
        Write("ids/hero.ids", "renamed.hero.gone = hero.missing\n");
        Write("data/c.params", "ui.key = hero.gone\n");
        var result = Open().ApplyRenames();
        Assert.True(result.Success);
        Assert.Contains(result.Messages, m => m.Contains("chain ends at 'hero.missing'", StringComparison.Ordinal));
        Assert.Equal("ui.key = hero.gone\n", Read("data/c.params"));
        Assert.DoesNotContain("ids apply", Assert.Single(Open().Check([])));
    }

    // Scene text (docs/场景格式.md): components and fields are declared in C# by their short names, entities by the scene.
    private const string ComponentSource = "namespace Game;\n/// <summary>Not [Component(\"fake\")].</summary>\n[Component(\"lamp\", Hint = \"x\")]\npublic struct Lamp\n{\n    [Field(\"range\")] public float Range;\n    [Field(\"target\", Hint = \"range\")] public EntityRef Target;\n}\n";
    private const string SceneText = "# entity.hall is dark\nentity.hall.lamp.range = 2 # range\nentity.hall.lamp.target = entity.hall_door\nentity.hall_door.parent = entity.hall\nentity.hall_door.prefab = prefab.door\nentity.hall_door.override.knob.lamp.range = 3\n";

    private void WriteScene()
    {
        Write("src/Lamp.cs", ComponentSource);
        Write("data/a.scene", SceneText);
        Write("data/door.prefab", "entity.hall.lamp.range = 1\nentity.hall.lamp.target = entity.hall\n");
    }

    [Fact]
    public void ComponentsAndFieldsAreDeclaredIds()
    {
        WriteScene();
        var workspace = Open();
        Assert.Equal(["component.lamp", "component.lamp.range", "component.lamp.target"], workspace.Declarations.Select(d => d.Id).Where(id => id.StartsWith("component.", StringComparison.Ordinal)).ToArray());
        Assert.Equal(["data/a.scene:2", "data/a.scene:6", "data/door.prefab:1"], workspace.References("component.lamp.range").Select(r => $"{r.Path}:{r.Line}").ToArray());
        Assert.Empty(workspace.Check([]));
    }

    [Fact]
    public void RenamingAFieldRewritesItsAttributeAndSceneKeys()
    {
        WriteScene();
        var result = Open().Rename("component.lamp.range", "component.lamp.reach");
        Assert.True(result.Success, string.Join('\n', result.Messages));
        Assert.Equal(ComponentSource.Replace("Field(\"range\")", "Field(\"reach\")"), Read("src/Lamp.cs"));
        Assert.Equal(SceneText.Replace("lamp.range", "lamp.reach"), Read("data/a.scene"));
        Assert.EndsWith("\nrenamed.component.lamp.range = component.lamp.reach\n", Read("ids/component.ids"));
        Assert.Empty(Open().Check([new IdDeclaration("component.lamp.range", "src/Lamp.cs", 6, 0, 0)]));
    }

    [Fact]
    public void RenamingAComponentTakesItsFieldsAlong()
    {
        WriteScene();
        var result = Open().Rename("component.lamp", "component.lantern");
        Assert.True(result.Success, string.Join('\n', result.Messages));
        Assert.Equal(SceneText.Replace(".lamp.", ".lantern."), Read("data/a.scene"));
        Assert.Contains("[Component(\"lantern\"", Read("src/Lamp.cs"));
        Assert.Contains("renamed.component.lamp.range = component.lantern.range\n", Read("ids/component.ids"));
        // A scene that comes in late with the old names is reported and brought up to date.
        Write("data/late.scene", "entity.late.lamp.range = 1\n");
        Assert.Contains("ids apply", Assert.Single(Open().Check([])));
        Assert.True(Open().ApplyRenames().Success);
        Assert.Equal("entity.late.lantern.range = 1\n", Read("data/late.scene"));
        Assert.Empty(Open().Check([]));
    }

    [Theory]
    [InlineData("component.lamp", "hero.lamp", "belong to scene components")]
    [InlineData("component.lamp", "component.lamp.x", "component.<name>")]
    [InlineData("component.lamp.range", "component.other.range", "component.lamp.<name>")]
    [InlineData("component.lamp", "component.override", "keyword")]
    [InlineData("entity.nobody", "entity.x", "no .scene file has")]
    [InlineData("entity.hall", "entity.hall_door", "already exists")]
    [InlineData("entity.hall", "hall", "not an entity id")]
    public void SceneRenamesRefuse(string oldId, string newId, string reason)
    {
        WriteScene();
        var result = Open().Rename(oldId, newId);
        Assert.False(result.Success);
        Assert.Contains(reason, result.Messages[0]);
        Assert.Equal(SceneText, Read("data/a.scene"));
    }

    [Fact]
    public void RenamingAnEntityLeavesOtherNamesAndPrefabsAlone()
    {
        WriteScene();
        var result = Open().Rename("entity.hall", "entity.lobby");
        Assert.True(result.Success, string.Join('\n', result.Messages));
        Assert.Equal("# entity.hall is dark\nentity.lobby.lamp.range = 2 # range\nentity.lobby.lamp.target = entity.hall_door\nentity.hall_door.parent = entity.lobby\nentity.hall_door.prefab = prefab.door\nentity.hall_door.override.knob.lamp.range = 3\n", Read("data/a.scene"));
        Assert.Equal("entity.hall.lamp.range = 1\nentity.hall.lamp.target = entity.hall\n", Read("data/door.prefab"));
        Assert.False(File.Exists(Path.Combine(_root, "ids/entity.ids")));
    }

    [Fact]
    public void DeletingAComponentNeedsItsKeysGoneAndReservesItsFields()
    {
        WriteScene();
        Assert.False(Open().Delete("component.lamp", new HashSet<string>()).Success);
        Write("data/a.scene", "");
        Write("data/door.prefab", "");
        var result = Open().Delete("component.lamp", new HashSet<string>());
        Assert.True(result.Success, string.Join('\n', result.Messages));
        Assert.EndsWith("\nreserved.component.lamp = deleted\nreserved.component.lamp.range = deleted\nreserved.component.lamp.target = deleted\n", Read("ids/component.ids"));
    }

    private IdWorkspace Open()
    {
        var files = Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(_root, p).Replace('\\', '/'));
        return new IdWorkspace(_root, files);
    }

    private void Write(string relativePath, string text)
    {
        var path = Path.Combine(_root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private string Read(string relativePath) => File.ReadAllText(Path.Combine(_root, relativePath));
}
