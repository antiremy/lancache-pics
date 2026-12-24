using System.Text.Json;
using PicsDataCollector.Models;
using PicsDataCollector.Services;
using SteamKit2;
using Xunit;

namespace PicsDataCollector.Tests;

public sealed class KnownAppsTests
{
    private const string Banner = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/1422450/abc/header.jpg";

    private static readonly KnownApp Deadlock = new(1422450, "Deadlock", "game", "abc/header.jpg", [1422451, 1422452]);

    [Fact]
    public void KnownApp_NamesItsDepotsAndKeepsItsBanner()
    {
        var service = new DepotMappingService(new SteamConnectionService());
        // Steam answers for an app it hides, but without a name or depots.
        service.ProcessAppDepots(1422450, new KeyValue("appinfo"));

        service.AddKnownApps([Deadlock]);

        var data = Build(service);
        foreach (var depot in new[] { "1422451", "1422452" })
        {
            var mapping = data.DepotMappings![depot];
            Assert.Equal(1422450u, mapping.OwnerId);
            Assert.Equal(["Deadlock"], mapping.AppNames!);
            Assert.Equal(["game"], mapping.AppTypes!);
            Assert.Equal([Banner], mapping.AppHeaderImages!);
        }
    }

    [Fact]
    public void KnownApp_ReplacesTheBannerSavedByAnEarlierRun()
    {
        var first = new DepotMappingService(new SteamConnectionService());
        first.AddKnownApps([Deadlock with { HeaderImage = "old/header.jpg" }]);
        var (mappings, names, owners, types, images, relationships) =
            new DataPersistenceService().ExtractMappingsFromData(Build(first));

        var second = new DepotMappingService(new SteamConnectionService());
        second.LoadExistingMappings(mappings, names, owners, types, images, relationships);
        second.AddKnownApps([Deadlock]);

        Assert.Equal(Banner, second.AppHeaderImages[1422450]);
        Assert.Equal(1422450u, second.DepotOwners[1422451]);
    }

    [Fact]
    public void SteamsOwnAnswerWins()
    {
        var service = new DepotMappingService(new SteamConnectionService());
        service.ProcessAppDepots(1422450, new KeyValue("app")
        {
            Children =
            {
                new KeyValue("common") { Children = { new KeyValue("name", "Renamed"), new KeyValue("type", "game") } },
                new KeyValue("depots")
                {
                    Children =
                    {
                        new KeyValue("1422451")
                        {
                            Children =
                            {
                                new KeyValue("manifests")
                                {
                                    Children = { new KeyValue("public") { Children = { new KeyValue("gid", "1") } } }
                                }
                            }
                        }
                    }
                }
            }
        });

        service.AddKnownApps([Deadlock]);

        Assert.Equal("Renamed", service.AppNames[1422450]);
        Assert.False(service.DepotMappings.ContainsKey(1422452));
    }

    [Fact]
    public void KnownAppsFile_Loads()
    {
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "known-apps.json"));

        var apps = JsonSerializer.Deserialize<List<KnownApp>>(File.ReadAllText(path), JsonSerializerOptions.Web)!;

        Assert.NotEmpty(apps);
        Assert.All(apps, app =>
        {
            Assert.NotEqual(0u, app.AppId);
            Assert.False(string.IsNullOrEmpty(app.Name));
            Assert.False(string.IsNullOrEmpty(app.Type));
            Assert.False(string.IsNullOrEmpty(app.HeaderImage));
            Assert.NotEmpty(app.Depots);
        });
    }

    private static PicsJsonData Build(DepotMappingService service) =>
        new DataPersistenceService().BuildPicsData(
            service.DepotMappings.ToDictionary(kvp => kvp.Key, kvp => kvp.Value),
            service.AppNames.ToDictionary(kvp => kvp.Key, kvp => kvp.Value),
            1,
            service.DepotOwners.ToDictionary(kvp => kvp.Key, kvp => kvp.Value),
            service.AppTypes.ToDictionary(kvp => kvp.Key, kvp => kvp.Value),
            service.AppHeaderImages.ToDictionary(kvp => kvp.Key, kvp => kvp.Value));
}
