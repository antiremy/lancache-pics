using PicsDataCollector.Services;
using SteamKit2;
using Xunit;

namespace PicsDataCollector.Tests;

public sealed class StrippedAnswerTests
{
    private static KeyValue Parse(string text)
    {
        var kv = new KeyValue();
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text));
        Assert.True(kv.ReadAsText(stream));
        return kv;
    }

    [Fact]
    public void AppWithDepotsHasDepots()
    {
        Assert.True(DepotMappingService.HasDepots(Parse("""
            "appinfo" { "common" { "name" "Game" } "depots" { "2767031" { "manifests" { } } "branches" { } } }
            """)));
    }

    [Fact]
    public void AppWithoutAppinfoWrapperHasDepots()
    {
        Assert.True(DepotMappingService.HasDepots(Parse("""
            "2767030" { "common" { "name" "Game" } "depots" { "2767031" { } } }
            """)));
    }

    [Fact]
    public void StrippedAnswerHasNoDepots()
    {
        Assert.False(DepotMappingService.HasDepots(Parse("""
            "appinfo" { "common" { "name" "Game" } }
            """)));
        Assert.False(DepotMappingService.HasDepots(Parse("""
            "appinfo" { "common" { "name" "Game" } "depots" { "branches" { "public" { } } } }
            """)));
    }
}
