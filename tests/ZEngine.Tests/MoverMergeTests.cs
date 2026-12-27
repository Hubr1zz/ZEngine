using System.Numerics;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>Whose spheres push grass and water in a frame (<see cref="PresentationMovers"/>): the scene's scripted movers, a host's, or both.</summary>
public sealed class MoverMergeTests
{
    private static Vector4 Sphere(float x) => new(x, 0f, 0f, 1f);

    private static float[] Merged(PresentationMovers movers, params float[] scripted)
    {
        movers.Merge([.. scripted.Select(Sphere)]);
        return [.. Enumerable.Range(0, movers.Count).Select(i => movers[i].X)];
    }

    [Fact]
    public void WithoutAHostTheScriptedOnesAreAlone()
    {
        Assert.Equal([10f, 11f], Merged(new PresentationMovers(), 10f, 11f));
    }

    [Fact]
    public void TheHostsFirstStaysFirstAndTheScriptedOnesComeBeforeTheRest()
    {
        var movers = new PresentationMovers();
        movers.Set([Sphere(1f), Sphere(2f), Sphere(3f)], keepScripted: true);
        Assert.Equal([1f, 10f, 11f, 2f], Merged(movers, 10f, 11f));
        Assert.Equal([1f, 2f, 3f], Merged(movers));
        // More scripted ones than there is room for: the host's first still leads.
        Assert.Equal([1f, 10f, 11f, 12f], Merged(movers, 10f, 11f, 12f, 13f));
    }

    [Fact]
    public void AHostWithNobodyLeavesTheScriptedOnes()
    {
        var movers = new PresentationMovers();
        movers.Set([], keepScripted: true);
        Assert.Equal([10f], Merged(movers, 10f));
    }

    [Fact]
    public void AfterClearTheHostIsForgotten()
    {
        var movers = new PresentationMovers();
        movers.Set([Sphere(1f)], keepScripted: true);
        movers.Clear();
        Assert.Equal([10f], Merged(movers, 10f));
    }

    [Fact]
    public void NeverMoreThanTheShaderTakes()
    {
        var movers = new PresentationMovers();
        movers.Set([Sphere(1f), Sphere(2f), Sphere(3f), Sphere(4f), Sphere(5f)]);
        Assert.Equal([1f, 2f, 3f, 4f], Merged(movers));
    }
}
