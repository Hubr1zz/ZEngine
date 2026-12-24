using System.Numerics;
using ZEngine.Audio;
using ZEngine.Core.Scenes;

namespace ZEngine.Tests;

/// <summary>Zones and sources of a world come and go with the distance to their region.</summary>
public sealed class RegionAudioTests
{
    private const string Near = """
        entity.near.transform.position = 0 2 0
        entity.near.region.size = 8 4 8
        entity.near.region.view_distance = 10
        entity.hum.sound_source.sound = a/hum.sound
        entity.hall.reverb_zone.preset = hall
        """;

    private const string Far = """
        entity.far.transform.position = 30 2 0
        entity.far.region.size = 8 4 8
        entity.far.region.view_distance = 10
        entity.fan.transform.position = 30 1 0
        entity.fan.sound_source.sound = a/fan.sound
        """;

    private static ComposedScene Compose(params string[] texts) => ComposedScene.Compose([.. texts.Select((text, i) => SceneFile.Parse(text + "\n", $"{i}.scene", TestScenes.Registry))], new PrefabLibrary(TestScenes.Registry));

    [Fact]
    public void OnlyRegionsWithinTheirViewDistanceAreHeard()
    {
        var audio = new RegionAudio(Compose(Near, Far));
        Assert.True(audio.Update(Vector3.Zero));
        Assert.Equal("hum", Assert.Single(audio.Heard.Sources).Sound);
        Assert.Single(audio.Heard.Reverbs);
        Assert.False(audio.Update(new Vector3(1f, 0f, 0f)));
        // 10 m before the far room's wall at x = 26: heard together.
        Assert.True(audio.Update(new Vector3(16f, 2f, 0f)));
        Assert.Equal(["fan"], audio.Heard.Sources.Select(source => source.Sound).Except(["hum"]));
        Assert.True(audio.Update(new Vector3(30f, 2f, 0f)));
        Assert.Equal("fan", Assert.Single(audio.Heard.Sources).Sound);
        Assert.Empty(audio.Heard.Reverbs);
    }

    [Fact]
    public void StandingOnTheLineDoesNotSwitch()
    {
        var audio = new RegionAudio(Compose(Near));
        Assert.True(audio.Update(new Vector3(13.9f, 2f, 0f)));
        Assert.Single(audio.Heard.Sources);
        Assert.False(audio.Update(new Vector3(14.5f, 2f, 0f)));
        Assert.True(audio.Update(new Vector3(16.1f, 2f, 0f)));
        Assert.Empty(audio.Heard.Sources);
        Assert.False(audio.Update(new Vector3(14.5f, 2f, 0f)));
    }

    [Fact]
    public void ARegionOnlyForTheDistanceIsSilentAndASceneWithoutRegionsIsHeardEverywhere()
    {
        var far = new RegionAudio(Compose(Near + "\nentity.near.region.far_only = 1"));
        Assert.True(far.Update(Vector3.Zero));
        Assert.Empty(far.Heard.Sources);
        var plain = new RegionAudio(Compose("entity.hum.sound_source.sound = a/hum.sound"));
        Assert.True(plain.Update(new Vector3(1000f, 0f, 0f)));
        Assert.Single(plain.Heard.Sources);
        Assert.False(plain.Update(Vector3.Zero));
    }
}
