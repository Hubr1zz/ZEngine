using System.Numerics;
using ZEngine.Animation;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Render;
using ZEngine.Simulation;

namespace ZEngine.Runtime;

/// <summary>
/// A creature scene of the current <see cref="IGame"/> (S3 procedural animation; Proto: lizard, creatures). Builds
/// the render scene of its creature field and draws the creatures from simulation state. The terrain mesh is derived
/// from the scene text at load (nothing derived is committed); each creature is one instanced box per bone of its
/// <see cref="CreatureRig"/> pose (hidden rigs collapse to nothing), plus debug geometry: a post at the game's marked point
/// (<see cref="IGame.Marker"/>) and a small marker at each foot target of the creature in slot 0. The rigs run under a
/// <see cref="CreatureAnimator"/> with the scene's animation budget. Every frame the body chunks of each visible
/// creature go to the renderer as D22 occluder capsules (one per pair of consecutive chunks). Creatures that come and go
/// while the world runs take over the boxes of others (<see cref="CreatureBodies"/>). It only reads the <see cref="World"/>.
/// </summary>
public sealed class CreatureView
{
    private static readonly Vector4 GoalColor = new(1f, 0.75f, 0.1f, 1f);
    private static readonly Vector4 FootColor = new(0.2f, 0.8f, 1f, 1f);
    private static readonly Vector4[] PlanColors = [new(0.3f, 0.42f, 0.18f, 1f), new(0.45f, 0.22f, 0.12f, 1f), new(0.55f, 0.48f, 0.16f, 1f), new(0.2f, 0.3f, 0.45f, 1f)];

    private readonly ulong _seed;
    private readonly ComposedScene _source;
    private readonly WorldFile? _world;
    private readonly Func<string, ParamFile> _load;
    // By body: its plan, and its bone instances in the scene.
    private readonly int[] _planOf;
    private readonly int[] _firstBone;
    private readonly int[] _boneCount;
    private readonly bool[] _isHidden;
    private CreatureBodies _bodies;
    private bool _warnedUndrawn;
    private int _goal;
    private int _firstFoot;
    private int _footMarkers;
    private readonly List<CreaturePlan> _plans;
    private readonly List<CreatureRigParams> _rigParams;
    private Pose _pose = new(0);
    private readonly List<OccluderCapsule> _capsules = [];
    private readonly Vector4[] _movers = new Vector4[PresentationMovers.Max];
    private readonly float[] _moverDistances = new float[PresentationMovers.Max];
    private Vector3[] _chunkCenters = [];
    private float[] _chunkRadii = [];
    private Vector3 _chase;
    private bool _hasChase;

    private CreatureView(IGame game, ComposedScene source, Func<string, ParamFile> load, CreatureField field, List<CreatureRigParams> rigParams, List<string> planFiles, List<(string Path, string FullPath)> gameFiles, AnimationBudgetParams budget, ulong seed, WorldFile? world)
    {
        _world = world;
        Game = game;
        PlanFiles = planFiles;
        GameFiles = gameFiles;
        Budget = budget;
        _source = source;
        _load = load;
        _plans = [.. field.Plans];
        _rigParams = rigParams;
        _seed = seed;
        // The creatures of the scene first, so the ones it starts with have the body of their slot.
        _planOf = [.. field.Creatures.Select(creature => creature.PlanIndex), .. Enumerable.Range(0, game.SpareCreatures * _plans.Count).Select(spare => spare % _plans.Count)];
        _bodies = new CreatureBodies(_planOf, field.Capacity);
        _firstBone = new int[_planOf.Length];
        _boneCount = new int[_planOf.Length];
        _isHidden = new bool[_planOf.Length];
    }

    /// <summary>Adds the bone boxes and debug markers to <paramref name="scene"/>; the editor calls it again whenever it draws another scene.</summary>
    public void AddTo(Scene scene)
    {
        Scene = scene;
        Array.Clear(_isHidden);
        var material = scene.DefaultMaterialIndex();
        var markerMaterial = scene.Materials.Count;
        scene.Materials.Add(scene.Materials[material] with { Name = "creature.debug", Emissive = true, CastsShadows = false });
        var boneMesh = scene.Meshes.Count;
        scene.Meshes.Add(BuiltinScenes.Box("creature.bone", new Vector3(-0.5f, -0.5f, 0f), new Vector3(0.5f, 0.5f, 1f)));
        var unitMesh = scene.Meshes.Count;
        scene.Meshes.Add(BuiltinScenes.Box("creature.marker", new Vector3(-0.5f), new Vector3(0.5f)));
        for (var i = 0; i < _planOf.Length; i++)
        {
            var planIndex = _planOf[i];
            var rig = new CreatureRig(_rigParams[planIndex], _plans[planIndex], 0);
            var color = PlanColors[planIndex % PlanColors.Length];
            _firstBone[i] = scene.Instances.Count;
            _boneCount[i] = rig.Skeleton.Count;
            for (var bone = 0; bone < rig.Skeleton.Count; bone++)
            {
                var tint = rig.Group(bone) == BoneGroup.Limb ? color * new Vector4(0.8f, 0.8f, 0.8f, 1f) : color;
                scene.Instances.Add(new MeshInstance(boneMesh, Matrix4x4.Identity, tint, material));
            }
        }
        _goal = scene.Instances.Count;
        scene.Instances.Add(new MeshInstance(unitMesh, Matrix4x4.Identity, GoalColor, markerMaterial));
        _firstFoot = scene.Instances.Count;
        _footMarkers = _planOf.Length > 0 ? _plans[_planOf[0]].LimbCount : 0;
        for (var limb = 0; limb < _footMarkers; limb++)
            scene.Instances.Add(new MeshInstance(unitMesh, Matrix4x4.Identity, FootColor, markerMaterial));
    }

    public IGame Game { get; }

    public Scene Scene { get; private set; } = null!;

    /// <summary>Full paths of the creature (body) files, in plan order (hot reloaded while playing).</summary>
    public IReadOnlyList<string> PlanFiles { get; }

    /// <summary>The other files the game read for the scene (path as the game asked for it, full path); hot reloaded through <see cref="IGame.Reload"/>.</summary>
    public IReadOnlyList<(string Path, string FullPath)> GameFiles { get; }

    public AnimationBudgetParams Budget { get; }

    public IReadOnlyList<CreatureRigParams> RigParams => _rigParams;

    public CreatureAnimator? Animator { get; private set; }

    public static bool IsScene(IGame game, string name) => game.Scenes.ContainsKey(name);

    /// <summary>
    /// Loads scene <paramref name="sceneName"/> of <paramref name="game"/> and every file it reads (strict) under
    /// <paramref name="root"/>, and builds the render scene: lights, cameras, models and boxes of the scene text plus the
    /// terrain mesh. The game builds one world here to learn the field's layout (terrain, plans, creatures); the body
    /// files are the plans of the scene's creatures (<see cref="CreatureSetup.PlanPaths"/>).
    /// </summary>
    public static CreatureView Load(string? root, IGame game, SceneHost host, string sceneName, ulong seed)
    {
        var scenePath = ContentPaths.Resolve(game.Scenes[sceneName], root) ?? throw new FileNotFoundException($"scene file not found: {game.Scenes[sceneName]}");
        var source = host.Load(scenePath);
        var view = Load(root, game, source, seed);
        var scene = SceneLoader.Load(source, host.AssetRoot, Console.Out);
        TerrainView.Add(scene, source);
        scene.SourcePath = null; // its hash does not cover the terrain and creature boxes, so probe bakes are not cached
        view.AddTo(scene);
        return view;
    }

    /// <summary>The creatures of a composed scene and every file they need; <see cref="AddTo"/> makes them visible.</summary>
    /// <param name="world">The <c>.world</c> file when the scene is a world.</param>
    public static CreatureView Load(string? root, IGame game, ComposedScene source, ulong seed, WorldFile? world = null)
    {
        var files = new Dictionary<string, (string FullPath, ParamFile File)>(StringComparer.Ordinal);
        ParamFile Read(string path)
        {
            if (files.TryGetValue(path, out var known))
                return known.File;
            var full = ContentPaths.Resolve(path, root) ?? throw new FileNotFoundException($"creature scene file not found: {path}");
            var file = ParamFile.Load(full);
            files.Add(path, (full, file));
            return file;
        }
        var name = Path.GetFileName(source.Files[0].Path);
        using var probe = game.CreateSceneWorld(source, world, seed, FixedTimestep.DefaultTickRate, Read);
        var field = probe.Get<CreatureField>() ?? throw new FormatException($"scene '{name}' of game {game.Name} has no creature field");
        var planPaths = CreatureSetup.PlanPaths(source);
        var rigParams = planPaths.Select((path, i) => CreatureRigParams.FromFile(files[path].File, field.Plans[i])).ToList();
        var gameFiles = files.Where(entry => !planPaths.Contains(entry.Key)).Select(entry => (entry.Key, entry.Value.FullPath)).ToList();
        Console.WriteLine($"creatures: {game.Name} {name}, {field.Plans.Count} plan(s) ({string.Join(", ", field.Plans.Select(plan => plan.Name))}), {field.Creatures.Length} creature(s)");
        return new CreatureView(game, source, Read, field, rigParams, [.. planPaths.Select(path => files[path].FullPath)], gameFiles, AnimationBudgetParams.FromScene(source), seed, world);
    }

    /// <summary>A fresh world of the scene (files as loaded), without an animator.</summary>
    public World NewWorld(ulong seed, int tickRate) => Game.CreateSceneWorld(_source, _world, seed, tickRate, _load);

    /// <summary>A world of the scene with a fresh animator, posed for the spawn state.</summary>
    public World CreateWorld(ulong seed, int tickRate)
    {
        _hasChase = false;
        var world = NewWorld(seed, tickRate);
        var field = world.Get<CreatureField>()!;
        _bodies = new CreatureBodies(_planOf, field.Capacity);
        Animator = new CreatureAnimator(field, _rigParams, Budget, _seed) { Parallelism = Math.Min(8, WorkerPool.Shared.Threads) };
        field.Parallelism = Animator.Parallelism;
        AfterTick(world);
        return world;
    }

    /// <summary>The streamed world got its ground (<see cref="CreatureField.Connect"/>): poses the creatures on it.</summary>
    public void Connect(World world)
    {
        world.Get<CreatureField>()!.Connect(world);
        AfterTick(world);
    }

    /// <summary>Schedules and poses the rigs for the tick the world just ran. Call after every <see cref="World.Step"/>.</summary>
    public void AfterTick(World world)
    {
        // The player may get another creature while the world runs.
        Animator!.Focus = Game.PlayerCreature(world) ?? Handle.None;
        Animator.Tick(world.Tick, world.TickSeconds);
    }

    /// <summary>
    /// Hot reload of creature file <paramref name="plan"/>: the simulation part goes into the world (and so into its
    /// state and hash), the animation part rebuilds the rigs of that plan. Chunk and limb counts and the bone count are
    /// fixed by the state and the render instances, so changing them needs a restart. Returns false (and keeps
    /// everything) when the file does not parse or changes counts.
    /// </summary>
    public bool Reload(int plan, ParamFile creature, World world)
    {
        CreaturePlan body;
        CreatureRigParams rigParams;
        try
        {
            body = CreaturePlan.FromFile(creature);
            rigParams = CreatureRigParams.FromFile(creature, body);
        }
        catch (FormatException e)
        {
            Console.Error.WriteLine($"creatures: {Path.GetFileName(PlanFiles[plan])} not applied: {e.Message}");
            return false;
        }
        var bones = new CreatureRig(rigParams, body, 0).Skeleton.Count;
        if (bones != new CreatureRig(_rigParams[plan], _plans[plan], 0).Skeleton.Count || !world.Get<CreatureField>()!.SetPlan(plan, body))
        {
            Console.WriteLine($"creatures: {Path.GetFileName(PlanFiles[plan])} changes chunk, limb or bone counts; restart to apply");
            return false;
        }
        _plans[plan] = body;
        _rigParams[plan] = rigParams;
        Animator!.SetRigParams(plan, rigParams);
        Animator.RebuildAll();
        AfterTick(world);
        Console.WriteLine($"creatures: {Path.GetFileName(PlanFiles[plan])} reloaded");
        return true;
    }

    /// <summary>Hot reload of a game file (<see cref="GameFiles"/>) through <see cref="IGame.Reload"/>; returns true when the game applied it.</summary>
    public bool ReloadGameFile(string path, string fullPath, ParamFile file, World world)
    {
        try
        {
            if (!Game.Reload(world, path, file))
                return false;
        }
        catch (FormatException e)
        {
            Console.Error.WriteLine($"creatures: {Path.GetFileName(fullPath)} not applied: {e.Message}");
            return false;
        }
        Console.WriteLine($"creatures: {Path.GetFileName(fullPath)} reloaded");
        return true;
    }

    /// <summary>
    /// Places every visible creature's bone boxes at its interpolated pose (alpha of the way into the latest tick), the
    /// debug markers, and hands the visible creatures' body chunks to the renderer as occluder capsules. The creatures with
    /// a body push grass aside and displace water (<see cref="Renderer.SetMovers"/>): the player's first, then the ones
    /// nearest to it, next to the movers the scene scripts. The game writes nothing for it (docs/表现通道设计.md 第 4 节).
    /// </summary>
    public void Apply(Renderer renderer, World world, float alpha)
    {
        var field = world.Get<CreatureField>()!;
        var animator = Animator!;
        _capsules.Clear();
        _bodies.Follow(field);
        var moverCount = 0;
        var player = Game.PlayerCreature(world) is { } steered ? steered.Index : -1;
        var near = Game.Focus(world);
        if (_bodies.Undrawn > 0 && !_warnedUndrawn)
        {
            _warnedUndrawn = true;
            Console.Error.WriteLine($"creatures: {_bodies.Undrawn} creature(s) not drawn, all bodies of their plan are taken; raise {nameof(IGame)}.{nameof(IGame.SpareCreatures)} of game {Game.Name}");
        }
        for (var body = 0; body < _bodies.Count; body++)
        {
            if (_bodies.IsFree(body))
                Hide(renderer, body);
        }
        for (var i = 0; i < field.Creatures.Length; i++)
        {
            var body = _bodies.Of(i);
            if (body < 0)
                continue;
            moverCount = AddMover(field.Creatures[i], i == player, near, moverCount);
            var rig = animator.Rigs[i];
            if (!rig.Visible)
            {
                Hide(renderer, body);
                continue;
            }
            _isHidden[body] = false;
            AppendCapsules(field.Creatures[i]);
            if (_pose.Count != rig.Skeleton.Count)
                _pose = new Pose(rig.Skeleton.Count);
            rig.Interpolate(world.Tick, alpha, _pose);
            var bones = rig.Skeleton.Bones;
            for (var bone = 0; bone < bones.Length; bone++)
            {
                var width = 2f * bones[bone].Radius;
                var height = width;
                if (rig.Group(bone) == BoneGroup.Body)
                    height *= 0.75f;
                var scale = Matrix4x4.CreateScale(width, height, MathF.Max(_pose.Lengths[bone], 1e-3f));
                var place = scale * Matrix4x4.CreateFromQuaternion(_pose.Rotations[bone]) * Matrix4x4.CreateTranslation(_pose.Positions[bone]);
                if (_bodies.IsNew(body))
                    renderer.TeleportInstance(_firstBone[body] + bone, place);
                else
                    renderer.SetInstanceTransform(_firstBone[body] + bone, place);
            }
        }
        renderer.SetOccluders(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_capsules));
        renderer.SetMovers(_movers.AsSpan(0, moverCount), keepScripted: true);
        var goal = Matrix4x4.CreateScale(0f);
        if (Game.Marker(world) is { } focus)
            goal = Matrix4x4.CreateScale(0.04f, 0.6f, 0.04f) * Matrix4x4.CreateTranslation(focus + new Vector3(0f, 0.3f, 0f));
        renderer.SetInstanceTransform(_goal, goal);
        var limbs = field.IsAlive(field.HandleAt(0)) ? animator.Rigs[0].Plan.LimbCount : 0;
        for (var limb = 0; limb < _footMarkers; limb++)
        {
            var foot = Matrix4x4.CreateScale(0f);
            if (limb < limbs)
                foot = Matrix4x4.CreateScale(0.02f) * Matrix4x4.CreateTranslation(animator.Rigs[0].FootTarget(limb));
            renderer.SetInstanceTransform(_firstFoot + limb, foot);
        }
    }

    private void Hide(Renderer renderer, int body)
    {
        if (_isHidden[body])
            return;
        _isHidden[body] = true;
        for (var bone = 0; bone < _boneCount[body]; bone++)
            renderer.SetInstanceTransform(_firstBone[body] + bone, Matrix4x4.CreateScale(0f));
    }

    // D22 capsule occlusion: the creature's body chunks (physics spheres) chained into capsules.
    // Keeps the PresentationMovers.Max creatures that matter most as spheres (around the whole body), ordered: the player's, then by distance to the focus. Returns the new count.
    private int AddMover(Creature creature, bool isPlayer, Vector3? focus, int count)
    {
        // One sphere around the whole body: the middle of its chunks, out to the farthest chunk's surface.
        var chunks = creature.Body.Chunks;
        var center = Vector3.Zero;
        for (var i = 0; i < creature.Body.Count; i++)
            center += chunks[i].Position;
        center /= creature.Body.Count;
        var radius = 0f;
        for (var i = 0; i < creature.Body.Count; i++)
            radius = MathF.Max(radius, Vector3.Distance(center, chunks[i].Position) + creature.Plan.Chunks[i].Radius);
        var distance = focus is { } point ? Vector3.DistanceSquared(center, point) : count;
        if (isPlayer)
            distance = -1f;
        var place = count;
        while (place > 0 && _moverDistances[place - 1] > distance)
            place--;
        if (place == PresentationMovers.Max)
            return count;
        count = Math.Min(count + 1, PresentationMovers.Max);
        for (var i = count - 1; i > place; i--)
            (_movers[i], _moverDistances[i]) = (_movers[i - 1], _moverDistances[i - 1]);
        (_movers[place], _moverDistances[place]) = (new Vector4(center, radius), distance);
        return count;
    }

    private void AppendCapsules(Creature creature)
    {
        var chunks = creature.Chunks;
        if (_chunkCenters.Length < chunks.Length)
        {
            _chunkCenters = new Vector3[chunks.Length];
            _chunkRadii = new float[chunks.Length];
        }
        for (var c = 0; c < chunks.Length; c++)
        {
            _chunkCenters[c] = chunks[c].Position;
            _chunkRadii[c] = creature.Plan.Chunks[c].Radius;
        }
        AoMath.AppendChain(_chunkCenters.AsSpan(0, chunks.Length), _chunkRadii.AsSpan(0, chunks.Length), _capsules);
    }

    /// <summary>Camera behind, beside (three-quarter view) and above a creature, looking at its middle; the anchor eases toward the body so steps do not shake it.</summary>
    public CameraPose Chase(World world, int index, float deltaSeconds)
    {
        var field = world.Get<CreatureField>()!;
        var creature = field.Creatures[index];
        var center = field.PositionOf(index);
        var forward = creature.Frame.Forward with { Y = 0f };
        if (forward.LengthSquared() < 1e-4f)
            forward = Vector3.UnitZ;
        forward = Vector3.Normalize(forward);
        var side = Vector3.Cross(Vector3.UnitY, forward);
        var desired = center - forward * 1.0f + side * 1.0f + new Vector3(0f, 0.8f, 0f);
        if (!_hasChase)
        {
            _chase = desired;
            _hasChase = true;
        }
        _chase = Vector3.Lerp(_chase, desired, 1f - MathF.Exp(-2.5f * deltaSeconds));
        var (yaw, pitch) = MathUtil.YawPitchFromForward(center - _chase);
        return new CameraPose(_chase, yaw, pitch);
    }
}
