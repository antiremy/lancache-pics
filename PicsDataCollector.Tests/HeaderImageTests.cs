using PicsDataCollector.Services;
using SteamKit2;
using Xunit;

namespace PicsDataCollector.Tests;

public sealed class HeaderImageTests
{
    [Fact]
    public void LanguageKeyedHeaderImage_KeepsTheHashFolder()
    {
        var headerImage = new KeyValue("header_image")
        {
            Children =
            {
                new KeyValue("english", "53102adf431b15696af222c482939ba449c7169e/header.jpg"),
                new KeyValue("russian", "7ab39e8f6f19eaa3fdbac03c0747caaa4994b787/header_russian.jpg")
            }
        };
        var service = new DepotMappingService(new SteamConnectionService());

        service.ProcessAppDepots(3578040, App(headerImage));

        Assert.Equal(
            "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/3578040/53102adf431b15696af222c482939ba449c7169e/header.jpg",
            service.AppHeaderImages[3578040]);
    }

    [Fact]
    public void FlatHeaderImage_StillLoads()
    {
        var service = new DepotMappingService(new SteamConnectionService());

        service.ProcessAppDepots(70, App(new KeyValue("header_image", "header.jpg")));

        Assert.Equal(
            "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/70/header.jpg",
            service.AppHeaderImages[70]);
    }

    [Fact]
    public void MissingHeaderImage_LeavesNoUrl()
    {
        var service = new DepotMappingService(new SteamConnectionService());

        service.ProcessAppDepots(10, App(null));

        Assert.False(service.AppHeaderImages.ContainsKey(10));
    }

    private static KeyValue App(KeyValue? headerImage)
    {
        var common = new KeyValue("common")
        {
            Children = { new KeyValue("name", "Test game"), new KeyValue("type", "game") }
        };
        if (headerImage != null) common.Children.Add(headerImage);

        return new KeyValue("app") { Children = { common } };
    }
}
