using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Simulation;

namespace ZEngine.Tests;

/// <summary><see cref="EntityStore{T}"/> in a whole world, with the <see cref="SparkGame"/>.</summary>
public sealed class EntityStoreTests : IDisposable
{
    private const long Ticks = 600;

    private readonly SparkGame _game = new();

    public void Dispose() => _game.Dispose();

    [Fact]
    public void EntitiesComeAndGoAtTheEndOfTheTick()
    {
        using var world = _game.NewWorld();
        var sparks = Sparks(world);
        Assert.True(sparks.TrySpawn(new Spark { Speed = 1f, Target = Handle.First }, out var handle));
        Assert.False(sparks.IsAlive(handle));
        Assert.False(sparks.TryGet(handle, out _));
        Assert.Throws<InvalidOperationException>(() => sparks[handle].Speed);
        Assert.Equal(0, sparks.Count);
        Step(world);
        Assert.True(sparks.TryGet(handle, out var spark));
        Assert.Equal(1f, spark.Speed);
        Assert.Contains(handle, sparks.Spawned.ToArray());
        sparks[handle].Speed = 2f;
        Assert.Equal(2f, sparks[handle].Speed);

        Assert.True(sparks.Remove(handle));
        Assert.Equal(2f, sparks[handle].Speed);
        Step(world);
        Assert.Contains(handle, sparks.Removed.ToArray());
        Assert.False(sparks.IsAlive(handle));
        Assert.Throws<InvalidOperationException>(() => sparks[handle].Speed);
        Assert.False(sparks.Remove(handle));
        Step(world);
        Assert.DoesNotContain(handle, sparks.Removed.ToArray());
    }

    [Fact]
    public void ForeachVisitsLivingEntitiesInSlotOrderInPlace()
    {
        using var world = Run(_game.NewWorld(), 200);
        var sparks = Sparks(world);
        // Requests between two ticks: neither the one that spawns nor the one that goes changes who is there now.
        var gone = sparks.HandleAt(Enumerable.Range(0, sparks.HighWater).First(i => !sparks.HandleAt(i).IsNone));
        sparks.Remove(gone);
        sparks.TrySpawn(default, out var spawning);
        var met = new List<Handle>();
        foreach (var spark in sparks)
        {
            spark.Value.Speed = 7f;
            met.Add(spark.Handle);
        }
        Assert.Equal(sparks.Count, met.Count);
        Assert.True(met.Count > 1);
        Assert.Equal(met.Select(handle => handle.Index).Order(), met.Select(handle => handle.Index));
        Assert.All(met, handle => Assert.Equal(7f, sparks[handle].Speed));
        Assert.Contains(gone, met);
        Assert.DoesNotContain(spawning, met);
    }

    [Fact]
    public void SceneEntitiesAreFoundAndCanReferToEachOther()
    {
        using var world = _game.NewWorld();
        AssertPosts(Posts(world));
        using var loaded = _game.ImportState(world.ExportState());
        AssertPosts(Posts(loaded));

        static void AssertPosts(EntityStore<Post> posts)
        {
            var a = posts.Find("entity.a");
            var b = posts.Find("entity.b");
            Assert.Equal((b, a, a), (posts[a].Next, posts[b].Next, posts[posts.Find("entity.c")].Next));
            Assert.Equal(Handle.None, posts[posts.Find(new EntityRef("entity.d"))].Next);
            Assert.Equal(Handle.None, posts.Find(default(EntityRef)));
            Assert.Equal(Handle.None, posts.Find("entity.nobody"));
            Assert.Equal("entity.b", posts.SceneIdOf(b));
            Assert.Equal((4, 4), (posts.Count, posts.Capacity));
        }
    }

    [Fact]
    public void ReferencesToAnEntityThatIsGoneEndSafely()
    {
        using var world = Run(_game.NewWorld(), 100);
        var posts = Posts(world);
        var a = posts.Find("entity.a");
        posts.Remove(a);
        Run(world, 200);
        Assert.Equal(Handle.None, posts.Find("entity.a"));
        // b still names it, and what it throws has nowhere to go.
        Assert.Equal(a, posts[posts.Find("entity.b")].Next);
        foreach (var spark in Sparks(world))
            Assert.False(spark.Value.Target == a && !posts.IsAlive(a) && Sparks(world).Spawned.IndexOf(spark.Handle) < 0);
    }

    [Fact]
    public void AFullStoreRefusesAndTheGameHearsOfIt()
    {
        using var small = new SparkGame(capacity: 3);
        using var world = Run(small.NewWorld(), Ticks);
        Assert.True(world.Get<SparkRules>()!.Refused > 0);
        Assert.Equal(3, Sparks(world).Capacity);
        Assert.Contains("entity.d", Assert.Throws<FormatException>(() => new EntityStore<Post>("sparks.few", 3).Populate<TestPostComponent>(SparkGame.Compose(), (_, _) => default)).Message);
    }

    [Fact]
    public void TheSameRunGivesTheSameStateOnAnyNumberOfThreads()
    {
        using var first = Run(_game.NewWorld(), Ticks);
        using var second = Run(_game.NewWorld(), Ticks);
        using var four = new SparkGame(shards: 4);
        using var sharded = Run(four.NewWorld(), Ticks);
        Assert.Equal(first.ComputeHash(), second.ComputeHash());
        Assert.Equal(first.ExportState(), sharded.ExportState());
        Assert.Contains(Enumerable.Range(0, Sparks(first).HighWater), i => Sparks(first).HandleAt(i).Generation > 1);
    }

    [Fact]
    public void ARunContinuedFromItsStateEndsTheSame()
    {
        var contract = new StateContract(_game);
        contract.Check("sparks", () => _game.NewWorld(), _ => InputFrame.Neutral(_game.Input), Ticks, [0, 1, 150, 151, 400]);
        contract.AssertCoversRegistry();
    }

    /// <summary>Free slots, and requests that still wait for the end of a tick, are part of the state.</summary>
    [Fact]
    public void ARunContinuedWithWaitingRequestsEndsTheSame()
    {
        using var straight = Run(_game.NewWorld(), 300);
        var sparks = Sparks(straight);
        Assert.True(sparks.TrySpawn(new Spark { Speed = 3f, Target = Handle.First }, out _));
        Assert.True(sparks.TrySpawn(new Spark { Speed = 5f, Target = Handle.First }, out var given));
        Assert.True(sparks.Remove(given));
        foreach (var spark in sparks)
        {
            if (spark.Handle.Index % 2 == 0)
                sparks.Remove(spark.Handle);
        }
        var text = straight.ExportState();
        foreach (var phase in new[] { "free", "spawning", "alive", "removing" })
            Assert.Contains($".phase = {phase}\n", text);
        using var loaded = _game.ImportState(text);
        Assert.Equal(text, loaded.ExportState());
        Assert.Equal(Run(straight, 300).ExportState(), Run(loaded, 300).ExportState());
    }

    [Fact]
    public void SteadyTicksDoNotAllocate()
    {
        using var world = Run(_game.NewWorld(), 300);
        var input = InputFrame.Neutral(world.Layout);
        var came = 0;
        var perTick = ManagedAllocation.PerFrame(300, _ =>
        {
            world.Step(input);
            came += Sparks(world).Spawned.Length;
        });
        Assert.Equal(0.0, perTick);
        Assert.True(came > 10);
    }

    private static EntityStore<Spark> Sparks(World world) => world.Get<EntityStore<Spark>>()!;

    private static EntityStore<Post> Posts(World world) => world.Get<EntityStore<Post>>()!;

    private static void Step(World world) => world.Step(InputFrame.Neutral(world.Layout));

    private static World Run(World world, long ticks)
    {
        var input = InputFrame.Neutral(world.Layout);
        for (var i = 0; i < ticks; i++)
            world.Step(input);
        return world;
    }
}
