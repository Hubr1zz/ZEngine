using System.Text.RegularExpressions;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>
/// The lighting pass binds the most sampled textures of any shader stage, and a device with the default limits takes
/// <see cref="LightingPass.SampledTextureLimit"/> of them: one more and its pipeline cannot be created. Two branches
/// that each add one pass alone and fail together, so the count is pinned here and listed in docs/架构地图.md.
/// </summary>
public sealed class TextureBudgetTests
{
    /// <summary>Sampled textures the lighting shader declares now; change it together with the list in docs/架构地图.md.</summary>
    private const int Used = 15;

    [Fact]
    public void TheLightingShaderStaysInsideTheSampledTextureLimit()
    {
        var source = LightingPass.SourceFor(GBufferLayout.Default);
        var textures = Regex.Matches(source, @"^\s*@group\(\d+\)\s*@binding\(\d+\)\s*var\s+(\w+)\s*:\s*texture_(?!storage)", RegexOptions.Multiline).Select(match => match.Groups[1].Value).ToArray();
        Assert.True(textures.Length <= LightingPass.SampledTextureLimit, $"{textures.Length} sampled textures, the limit is {LightingPass.SampledTextureLimit}: {string.Join(", ", textures)}");
        Assert.True(textures.Length == Used, $"the lighting shader binds {textures.Length} sampled textures, the budget in docs/架构地图.md says {Used}: {string.Join(", ", textures)}");
    }
}
