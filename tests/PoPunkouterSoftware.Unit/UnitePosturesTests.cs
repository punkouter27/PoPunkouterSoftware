using System.Text.Json;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Unit;

/// <summary>UnitePostures copies the skill-to-posture map of docs/unite/postures.json; this fails when the two drift.</summary>
public sealed class UnitePosturesTests
{
    [Fact]
    public void Of_MatchesPosturesJson_AndDefaultsToFreeStanding()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(RepoPaths.At("docs", "unite", "postures.json")));
        var drift = doc.RootElement.GetProperty("skills").EnumerateObject()
            .Select(s => (Skill: s.Name, Json: s.Value.GetProperty("posture").GetString(), Code: UnitePostures.Of(s.Name)))
            .Where(x => x.Json != x.Code)
            .Select(x => $"{x.Skill}: postures.json says {x.Json}, UnitePostures says {x.Code}")
            .ToList();
        Assert.Empty(drift);

        Assert.Equal(UnitePostures.Standing, UnitePostures.Of("stand"));
        Assert.Equal(UnitePostures.Standing, UnitePostures.Of("walk"));
        Assert.Null(UnitePostures.Of(""));
        Assert.Equal("On stand", UnitePostures.Label(UnitePostures.Of("air_kick")));
        Assert.Equal("Lying down", UnitePostures.Label(UnitePostures.Of("supine_glute_bridge")));
        Assert.Equal("Free standing", UnitePostures.Label(UnitePostures.Of("walk")));
    }
}
