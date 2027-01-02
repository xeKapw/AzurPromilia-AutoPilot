using System.Security.Cryptography;

namespace Apap.Core;

public sealed record CommunityItem(string Id, string Version, string Title, string Author, string Description,
    string Digest, string ManifestDigest, string[] Capabilities, string MinHost, string? Workspace = null);
public sealed record CommunityBlock(string Id, string Version, string Digest);
public sealed record CommunityCatalog(CommunityItem[] Packages, CommunityBlock[] Blocked);
public sealed record CommunityInstall(string Source, CommunityItem Item, bool Enabled = false, string? Generation = null)
{
    public CommunityInstall Select(bool enable)
    {
        if (!enable) return this with { Enabled = false, Generation = null };
        return Enabled && Generation is { Length: 32 } ? this :
            this with { Enabled = true, Generation = Guid.NewGuid().ToString("N") };
    }
}

public sealed record CommunityApproval(CommunityBinding Binding, string Profile, string Generation, string? RouteKey)
{
    public bool Matches(CommunityInstall row) =>
        row.Enabled && row.Generation is { Length: 32 } && row.Generation == Generation &&
        row.Source == Binding.Source && row.Item.Id == Binding.Id &&
        row.Item.Version == Binding.Version && row.Item.Digest == Binding.Digest;

    public static (CommunityApproval[] Approvals, CommunityBinding Binding) Issue(CommunityApproval[] approvals,
        CommunityInstall row, string profile, string plan, string? routeKey)
    {
        if (!row.Enabled || row.Generation is not { Length: 32 } generation)
            throw new DataError("community.expired");
        var previous = approvals.FirstOrDefault(a => a.Profile == profile && a.Binding.Plan == plan && a.Matches(row));
        if (previous != null && previous.RouteKey == routeKey) return (approvals, previous.Binding);
        if (previous == null && approvals.Length >= 256) throw new DataError("community.approvalLimit");
        var binding = new CommunityBinding(row.Source, row.Item.Id, row.Item.Version, row.Item.Digest, plan,
            Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)));
        return ([.. approvals.Where(a => a != previous), new(binding, profile, generation, routeKey)], binding);
    }
}

// Serialized by the workbench change gate. A new download never switches the active version.
public sealed class CommunityShelf(string root)
{
    private sealed record Index(CommunityInstall[] Installed, CommunityCatalog Catalog, CommunityApproval[]? Approvals = null);
    private string IndexFile => Path.Combine(root, "index.json");
    private Index _index = File.Exists(Path.Combine(root, "index.json"))
        ? JsonFile.Read<Index>(Path.Combine(root, "index.json")) : new([], new([], []));

    public CommunityItem[] Available => _index.Catalog.Packages;
    public IEnumerable<CommunityInstall> Enabled(string capability) => _index.Installed.Where(i =>
        i.Enabled && !Blocked(i) && i.Item.Capabilities.Contains(capability));
    public bool Blocked(CommunityInstall row) => _index.Catalog.Blocked.Any(b =>
        b.Digest == row.Item.Digest || row.Source == "hub" && b.Id == row.Item.Id && b.Version == row.Item.Version);

    public object List(string? source = null, string? digest = null) => new
    {
        Imported = source == null ? null : new { Source = source, Digest = digest },
        Installed = _index.Installed.Select(row => new { row.Source, row.Item, row.Enabled, Blocked = Blocked(row) }),
        Available
    };

    public CommunityInstall Find(string source, string digest, bool requireEnabled = false)
    {
        var row = _index.Installed.SingleOrDefault(i => i.Source == source && i.Item.Digest == digest);
        if (row == null || !PackFiles.IsHash(digest) || source is not ("local" or "hub") ||
            !CommunityArchive.ValidId(row.Item.Id) || !CommunityArchive.ValidVersion(row.Item.Version))
            throw new DataError("pack.missing");
        if (requireEnabled && (!row.Enabled || Blocked(row))) throw new DataError("community.disabled");
        return row;
    }

    private void Save(Index next)
    {
        // Persist revocation and the installation change in one replacement, even on a crash.
        if (next.Approvals != null)
            next = next with { Approvals = next.Approvals.Where(a => next.Installed.Any(a.Matches)).ToArray() };
        JsonFile.Save(IndexFile, next);
        _index = next;
    }

    public CommunityBinding Authorize(CommunityInstall row, string profile, string plan, string? routeKey)
    {
        var current = Find(row.Source, row.Item.Digest, true);
        if (current.Generation != row.Generation || current.Item.Id != row.Item.Id ||
            current.Item.Version != row.Item.Version) throw new DataError("community.expired");
        // Upgrade pre-generation installations in the same write as their first approval.
        var active = current.Select(true);
        var (approvals, binding) = CommunityApproval.Issue(_index.Approvals ?? [], active, profile, plan, routeKey);
        if (approvals != _index.Approvals)
            Save(_index with { Installed = _index.Installed.Select(i => i == current ? active : i).ToArray(),
                Approvals = approvals });
        return binding;
    }

    public (CommunityInstall Row, string? RouteKey) ApprovalFor(CommunityBinding binding, string profile)
    {
        var approval = _index.Approvals?.FirstOrDefault(a => a.Profile == profile && a.Binding == binding);
        if (approval == null) throw new DataError("community.expired");
        var row = Find(binding.Source, binding.Digest, true);
        if (!approval.Matches(row)) throw new DataError("community.expired");
        return (row, approval.RouteKey);
    }

    public void Refresh(CommunityCatalog value)
    {
        static bool Valid(CommunityItem? item) => item != null && CommunityArchive.ValidId(item.Id) &&
            CommunityArchive.ValidVersion(item.Version) && CommunityArchive.ValidVersion(item.MinHost) &&
            item.MinHost != "0.0.0" && CommunityArchive.Label(item.Title) && CommunityArchive.Label(item.Author) &&
            CommunityArchive.Label(item.Description, 500) && PackFiles.IsHash(item.Digest) &&
            PackFiles.IsHash(item.ManifestDigest) && item.Capabilities is { Length: <= 16 } && item.Capabilities.Distinct().Count() == item.Capabilities.Length
            && (item.Workspace == "chestRoute" ? item.Capabilities is ["task.chests"] :
                item.Workspace == null && item.Capabilities.All(c => c is "scene.read" or "nav.read" or "task.patrol" or "nav.goto" or "task.read"
                or "task.daily" or "task.mail" or "codex.read" or "state.write" or "map.layer"
                or "workflow.add" or "task.home" or "home.revisit"));
        if (value.Packages == null || value.Blocked == null || !value.Packages.All(Valid) ||
            value.Packages.DistinctBy(i => i.Id).Count() != value.Packages.Length ||
            value.Packages.DistinctBy(i => i.Digest).Count() != value.Packages.Length ||
            value.Blocked.Any(b => b == null || !CommunityArchive.ValidId(b.Id) ||
                !CommunityArchive.ValidVersion(b.Version) || !PackFiles.IsHash(b.Digest)))
            throw new DataError("community.schema");
        // Never clear a known block on an older or incomplete response.
        var blocks = _index.Catalog.Blocked.Union(value.Blocked).ToArray();
        var rows = _index.Installed.Select(i => blocks.Any(b => b.Digest == i.Item.Digest ||
            i.Source == "hub" && i.Item.Id == b.Id && i.Item.Version == b.Version) ? i.Select(false) : i);
        Save(_index with { Installed = rows.ToArray(), Catalog = new(value.Packages, blocks) });
    }

    private string Zip(string digest) => Path.Combine(root, digest + ".zip");

    public byte[] Read(CommunityInstall row)
    {
        if (!PackFiles.IsHash(row.Item.Digest)) throw new DataError("community.digest");
        var bytes = CommunityArchive.Read(Zip(row.Item.Digest));
        if (CommunityArchive.Hash(bytes) != row.Item.Digest) throw new DataError("community.digest");
        return bytes;
    }

    public void Install(string source, CommunityItem item, byte[] data)
    {
        if (source is not ("local" or "hub") || item.Digest != CommunityArchive.Hash(data))
            throw new DataError("community.digest");
        var row = new CommunityInstall(source, item);
        if (Blocked(row)) throw new DataError("community.disabled");
        // Local rebuilds may reuse a version. Keep the active digest until the user
        // explicitly approves its replacement. Hub versions remain immutable.
        var old = _index.Installed.SingleOrDefault(i => i.Source == source && i.Item.Id == item.Id &&
            i.Item.Version == item.Version && (source == "hub" || i.Item.Digest == item.Digest));
        if (old != null && old.Item.Digest != item.Digest) throw new DataError("community.conflict");
        Directory.CreateDirectory(root);
        var file = Zip(item.Digest);
        if (!File.Exists(file) || PackFiles.Digest(file) != item.Digest)
        {
            var tmp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(tmp, data);
                File.Move(tmp, file, true);
            }
            finally { File.Delete(tmp); }
        }
        if (old == null) Save(_index with { Installed = [.. _index.Installed, row] });
    }

    public void Select(CommunityInstall row, bool enable)
    {
        row = Find(row.Source, row.Item.Digest);
        if (enable && Blocked(row)) throw new DataError("community.disabled");
        var next = _index.Installed.Select(i => i == row ? i.Select(enable)
            : enable && i.Item.Id == row.Item.Id ? i.Select(false) : i);
        Save(_index with { Installed = next.ToArray() });
    }

    public void Remove(CommunityInstall row)
    {
        row = Find(row.Source, row.Item.Digest);
        var keep = _index.Installed.Where(i => i != row).ToArray();
        Save(_index with { Installed = keep });
        if (keep.All(i => i.Item.Digest != row.Item.Digest)) File.Delete(Zip(row.Item.Digest));
    }
}
