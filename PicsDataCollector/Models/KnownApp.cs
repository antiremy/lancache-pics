namespace PicsDataCollector.Models;

public record KnownApp(uint AppId, string Name, string Type, string HeaderImage, List<uint> Depots);
