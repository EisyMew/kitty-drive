using System.Text.Json;
using OpenCfDrive.App;

namespace OpenCfDrive.Tests;

public class KittyQuotaTests
{
    [Theory]
    [InlineData("""{"total":100,"used":20,"free":65,"other":15}""", 35, 65)]
    [InlineData("""{"total":100,"used":30}""", 30, 70)]
    [InlineData("""{"total":100,"used":130,"free":0}""", 130, 0)]
    [InlineData("""{"total":100,"free":100}""", 0, 100)]
    [InlineData("""{"total":100,"used":30,"free":150}""", 30, 70)]
    public void UsesAccountCapacity(string json, long used, long free)
    {
        var space = RcloneProbe.SpaceOf(JsonSerializer.Deserialize<JsonElement>(json));
        Assert.Equal(used, space.Used);
        Assert.Equal(free, space.Free);
        Assert.Equal((decimal)used, space.PercentUsed);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{"total":0,"used":0}""")]
    [InlineData("""{"total":100,"used":-1,"free":null}""")]
    [InlineData("""{"total":"unknown","used":10}""")]
    public void UnknownCapacityHidesMeter(string json) =>
        Assert.Null(RcloneProbe.SpaceOf(JsonSerializer.Deserialize<JsonElement>(json)).PercentUsed);

    [Fact]
    public void LargeAccountDoesNotOverflow()
    {
        var space = new RemoteSpace(long.MaxValue, long.MaxValue, 0);
        Assert.Equal(100m, space.PercentUsed);
    }
}
