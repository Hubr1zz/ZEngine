using ZEngine.Render;

namespace ZEngine.Tests;

public sealed class RenderGraphTests
{
    private sealed class FakePass(string name, string[] reads, string[] writes) : IRenderPass
    {
        public string Name => name;

        public IReadOnlyList<string> Reads => reads;

        public IReadOnlyList<string> Writes => writes;

        public void Setup(RenderGraph graph)
        {
        }

        public void Execute(in PassContext context)
        {
        }

        public void Dispose()
        {
        }
    }

    private static RenderGraph CreateGraph() => new(null!, GBufferLayout.Default);

    [Fact]
    public void AcceptsDeferredOrder()
    {
        using var graph = CreateGraph();
        graph.Declare("hdr", default);
        var gbuffer = GBufferLayout.Default.All.Select(c => c.Name).ToArray();
        graph.Add(new FakePass("Geometry", [], gbuffer));
        graph.Add(new FakePass("Lighting", gbuffer, ["hdr"]));
        graph.Add(new FakePass("Present", ["hdr"], [RenderGraph.Target]));
        graph.Validate();
    }

    [Fact]
    public void RejectsReadBeforeWrite()
    {
        using var graph = CreateGraph();
        graph.Declare("hdr", default);
        graph.Add(new FakePass("Lighting", ["gbuffer.albedo"], ["hdr"]));
        graph.Add(new FakePass("Present", ["hdr"], [RenderGraph.Target]));
        var error = Assert.Throws<InvalidOperationException>(graph.Validate);
        Assert.Contains("'Lighting' reads 'gbuffer.albedo'", error.Message);
    }

    [Fact]
    public void LightingBindingsAreGeneratedFromLayoutTable()
    {
        var wgsl = GBufferLayout.Default.WgslBindings(1);
        Assert.Contains("@group(1) @binding(0) var gbuffer_material: texture_2d<u32>;", wgsl);
        Assert.Contains("@group(1) @binding(4) var gbuffer_decal: texture_2d<f32>;", wgsl);
        Assert.Contains("@group(1) @binding(5) var depth: texture_depth_2d;", wgsl);
    }
}
