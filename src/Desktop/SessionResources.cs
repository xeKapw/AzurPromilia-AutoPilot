using System.Globalization;

namespace Apap.Desktop;

internal enum ResourceKind { Icon, Cursor, Kibo, Codex, Overview, Tile, InvalidTile, Found, Current, ChestView }

internal sealed record SessionResource(ResourceKind Kind, string Name = "", string? Map = null,
    int Z = 0, int X = 0, int Y = 0, bool Versioned = false)
{
    public string ContentType => Kind switch
    {
        ResourceKind.Found or ResourceKind.ChestView => "image/jpeg",
        ResourceKind.Kibo when Name.EndsWith(".jpg", StringComparison.Ordinal) => "image/jpeg",
        ResourceKind.Icon when Name.EndsWith(".webp", StringComparison.Ordinal) => "image/webp",
        _ => "image/png"
    };

    private string CacheControl => Kind switch
    {
        ResourceKind.Current or ResourceKind.Tile or ResourceKind.Overview when Versioned => "private, max-age=31536000, immutable",
        ResourceKind.Cursor or ResourceKind.Codex => "private, max-age=3600",
        ResourceKind.Icon => "private, max-age=300",
        ResourceKind.Kibo when ContentType != "image/jpeg" => "private, max-age=300",
        _ => "no-store"
    };

    public string Headers(string? contentType = null) =>
        $"Content-Type: {contentType ?? ContentType}\r\nCache-Control: {CacheControl}\r\nX-Content-Type-Options: nosniff";

    public bool Generated => Kind is ResourceKind.Cursor or ResourceKind.Kibo or ResourceKind.Codex or ResourceKind.Tile or ResourceKind.Overview;

    public async Task<(byte[] Bytes, string ContentType)?> Generate(Workbench w, CancellationToken token) => Kind switch
    {
        ResourceKind.Cursor => await w.CursorImage(Name, token),
        ResourceKind.Kibo when w.KiboImage(Name) is { } bytes => (bytes, ContentType),
        ResourceKind.Codex when w.CodexImage(Name) is { } bytes => (bytes, ContentType),
        ResourceKind.Tile => w.AtlasTile(Map, Z, X, Y),
        ResourceKind.Overview => w.AtlasOverview(Map),
        _ => null
    };

    public string? FilePath(Workbench workspace) => Kind switch
    {
        ResourceKind.Icon => workspace.IconPath(Name),
        ResourceKind.Found => workspace.FoundImage(Name),
        ResourceKind.ChestView => workspace.ChestImagePath(Name),
        ResourceKind.Current => workspace.AtlasPath(Map),
        _ => null
    };

    public static SessionResource? Parse(Uri uri)
    {
        if (uri.Scheme != "https" || uri.Host != "atlas.next.invalid" || !uri.IsDefaultPort) return null;
        string path = uri.AbsolutePath;
        if (path is "/icons/egg.webp" or "/icons/special.webp" or "/icons/cursor-500185.png" or "/icons/cursor-500360.png")
            return new(ResourceKind.Icon, Path.GetFileName(path));
        if (path.StartsWith("/cursors/", StringComparison.Ordinal) && path.EndsWith(".png", StringComparison.Ordinal))
            return new(ResourceKind.Cursor, path[9..^4]);
        if (path.StartsWith("/codex/", StringComparison.Ordinal))
            return new(ResourceKind.Codex, Uri.UnescapeDataString(path[7..]));
        if (path.StartsWith("/kibo/", StringComparison.Ordinal)) return new(ResourceKind.Kibo, path);

        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        bool versioned = !string.IsNullOrEmpty(query["v"]);
        bool Coord(string key, out int value) => int.TryParse(query[key], NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        return path switch
        {
            "/found.jpg" => new(ResourceKind.Found, query["name"] ?? ""),
            "/chest.jpg" => new(ResourceKind.ChestView, query["name"] ?? ""),
            "/current.png" => new(ResourceKind.Current, Map: query["map"], Versioned: versioned),
            "/overview.jpg" => new(ResourceKind.Overview, Map: query["map"], Versioned: versioned),
            "/tile" when Coord("z", out int z) && Coord("x", out int x) && Coord("y", out int y)
                => new(ResourceKind.Tile, Map: query["map"], Z: z, X: x, Y: y, Versioned: versioned),
            "/tile" => new(ResourceKind.InvalidTile),
            _ => null
        };
    }
}
