using System.Text.Json;
using Apap.Patrol;
using Apap.RouteMigration;

if (args is not [string source, string destination])
{
    Console.Error.WriteLine("Usage: Apap.RouteMigration <factory-catalog.json> <new-output-directory>");
    return 2;
}

try
{
    if (Directory.Exists(destination) || File.Exists(destination))
        throw new IOException("The output path already exists. Use a new directory.");

    var result = FactoryRouteMigration.Convert(File.ReadAllText(source));
    foreach (var route in result.Skipped)
        Console.WriteLine($"Skipped {route.MapId}/{route.RouteId}: {route.Reason}");
    if (result.Routes.Count == 0)
        return 1;

    var output = Directory.CreateDirectory(Path.Combine(destination, "routes"));
    foreach (var (route, index) in result.Routes.Select((route, index) => (route, index)))
        Create(Path.Combine(output.FullName, $"route-{index + 1:D3}.json"), RouteJson.Write(route));

    Create(Path.Combine(destination, "migration-report.json"), JsonSerializer.Serialize(new
    {
        source = Path.GetFullPath(source),
        converted = result.Routes.Select(route => new { mapId = route.MapId, routeId = route.Id }),
        skipped = result.Skipped,
    }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));

    Console.WriteLine($"Converted {result.Routes.Count} ordinary routes to {output.FullName}.");
    return 0;
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

static void Create(string path, string contents)
{
    using var stream = new FileStream(path, FileMode.CreateNew);
    using var writer = new StreamWriter(stream);
    writer.WriteLine(contents);
}
