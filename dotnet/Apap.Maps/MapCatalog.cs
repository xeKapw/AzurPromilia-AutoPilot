using System.Text.Json;

namespace Apap.Maps;

/// <summary>Display reference and horizontal scale; it makes no statement about traversable terrain.</summary>
public sealed record MapCalibration(string Id, string Name, double WidthUnits, double HeightUnits, double UnitsPerMeter);

public sealed class MapCatalog
{
    private static readonly Lazy<MapCatalog> BuiltIn = new(LoadOfficial);
    private readonly Dictionary<string, MapCalibration> _byId;

    private MapCatalog(MapCalibration[] maps)
    {
        Maps = Array.AsReadOnly(maps);
        _byId = maps.ToDictionary(map => map.Id, StringComparer.Ordinal);
    }

    public static MapCatalog Official => BuiltIn.Value;
    public IReadOnlyList<MapCalibration> Maps { get; }
    public MapCalibration? Find(string id) => _byId.GetValueOrDefault(id);

    private static MapCatalog LoadOfficial()
    {
        using var source = typeof(MapCatalog).Assembly.GetManifestResourceStream("Apap.Maps.map_scale_and_tp.json")
            ?? throw new InvalidOperationException("The bundled map calibration table is missing.");
        var file = JsonSerializer.Deserialize<MapFile>(source, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            AllowDuplicateProperties = false,
        });
        if (file?.Maps is not { Count: > 0 } maps)
            throw new JsonException("The map calibration table is empty.");

        return new MapCatalog(maps.Select(pair => Parse(pair.Key, pair.Value)).ToArray());
    }

    private static MapCalibration Parse(string id, CalibrationFile? map)
    {
        if (string.IsNullOrWhiteSpace(id) || map is null || string.IsNullOrWhiteSpace(map.Name)
            || map.MapSizePx is not [double width, double height]
            || !Positive(width) || !Positive(height) || !Positive(map.PxPerMeterX)
            || map.PxPerMeterX != map.PxPerMeterZ)
            throw new JsonException($"Invalid or non-uniform map calibration for '{id}'.");

        return new MapCalibration(id, map.Name, width, height, map.PxPerMeterX);
    }

    private static bool Positive(double value) => double.IsFinite(value) && value > 0;

    private sealed record MapFile(Dictionary<string, CalibrationFile?>? Maps);
    private sealed record CalibrationFile(string? Name, double[]? MapSizePx, double PxPerMeterX, double PxPerMeterZ);
}
