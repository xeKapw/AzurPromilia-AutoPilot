using System.Reflection;
using Apap.Games.AzurPromilia;
using Apap.Games.AzurPromilia.Vision;
using Apap.Community.ChestHost;
using Apap.Plugins.JapaneseClient;
using Apap.Plugins.DailyChests;
using Apap.Plugins.Patrol;
using Apap.Plugins.Rewards;
using Apap.Windows;

namespace Apap.Desktop;

internal sealed partial class Workbench
{
    private sealed record BoardRun(string Digest, string Entry, string MapId, string[] Ids)
    {
        public Guid RunId { get; } = Guid.NewGuid();
        public ChestVisit[]? History { get; init; }
        public object[]? Lines { get; init; }
    }
    private volatile BoardRun? _communityRun;
    private int _communityRequest;
    private int _communityIntent;
    private CancellationTokenSource? _communityStop;
    private sealed record CommunityOffer(string Token, int Request, int Intent, long Expires,
        CommunityInstall Package, string Entry, string Node, JsonElement Args, string Op, Job Job, string? RouteKey,
        AtlasInfo? Atlas, ChestRequest? Chests, string[]? Targets = null, DateOnly? Day = null)
    {
        public RouteRoutine? Routine { get; init; }
        public bool Destination => Op == "nav.goto";
    }
    private CommunityOffer? _communityOffer;
    private sealed record CommunityLaunch(CommunityOffer Offer, Route? Route)
    {
        public Job Job => Offer.Job;
        public BoardRun? Board => Offer.Chests == null ? null : new(Offer.Package.Item.Digest, Offer.Entry, Offer.Chests.MapId, Offer.Targets ?? []);
    }

    // Each confirmed start owns its callback. No lookup by most recent patrol or by the active UI job.
    // Only the engine worker writes the receipt. RunCommunity waits for SessionIdle before reading it.
    private sealed class CommunityReceipt(CommunityOffer offer)
    {
        public CommunityOffer Offer => offer;
        public CommunityProgram.TaskResult? Result { get; private set; }
        public long Ended { get; private set; }

        public void Report(ModuleLog entry, bool retrying)
        {
            Result = !retrying && entry.FlowId == null && entry.Plugin == offer.Job.Plugin &&
                entry.Category == offer.Job.Category && entry.RouteId == offer.Job.RouteId
                ? CommunityProgram.TaskResult.From(entry) : null;
        }

        public void Finish(long before, long through, bool early)
        {
            if (Result is not { } result || result.AttemptId <= before || result.AttemptId > through ||
                early && result.Status != "stopped") Result = null;
            Ended = Environment.TickCount64;
        }

        public bool Matches(CommunityInstall row, string action, string node) =>
            Offer.Entry == action && Offer.Node == node && Offer.Package.Source == row.Source &&
            Offer.Package.Item.Digest == row.Item.Digest && Offer.Package.Item.Id == row.Item.Id &&
            Offer.Package.Item.Version == row.Item.Version;
    }
    private readonly List<CommunityReceipt> _communityResults = [];

    private void ForgetResults(CommunityInstall row) => _communityResults.RemoveAll(r =>
        r.Offer.Package.Item.Id == row.Item.Id);

    private CommunityProgram.TaskResult? ReadCommunityResult(CommunityInstall row, CommunityProgram program,
        CommunityProgram.TaskQuery query, JsonElement args)
    {
        var receipt = _communityResults.Find(r => r.Matches(row, query.Action, query.Node));
        if (receipt?.Result == null || Environment.TickCount64 - receipt.Ended > query.MaxAgeSec * 1000L) return null;
        var offer = receipt.Offer;
        if (offer.Args.EnumerateObject().Any(p => !args.TryGetProperty(p.Name, out var value) ||
            !JsonElement.DeepEquals(value, p.Value))) return null;
        try
        {
            ResolveOffer(program, offer);
            return receipt.Result;
        }
        catch (DataError) { return null; } // Removed or incompatible target.
    }

    private void StartCommunity(CommunityLaunch launch, Job[] queue, Func<Job, IActivity> create, string locale,
        Func<RunContext, CancellationToken, Task?>? prepare)
    {
        var offer = launch.Offer;
        var receipt = new CommunityReceipt(offer);
        void Ended(long before, long through, bool early)
        {
            receipt.Finish(before, through, early);
            if (offer.Op == "task.patrol") ReportPatrol(before, through, early);
        }
        _engine.Start(queue, create, gameLocale: locale, ended: Ended, queueReport: receipt.Report, prepareDevice: prepare);
        _communityResults.RemoveAll(r => r.Matches(offer.Package, offer.Entry, offer.Node) ||
            Environment.TickCount64 - r.Ended > 3600000);
        if (offer.Package.Item.Capabilities.Contains("task.read")) _communityResults.Add(receipt);
    }

    // A local alpha can target an upcoming SDK without changing the application updater's version.
    private static readonly Version? PreviewHost = Version.TryParse(typeof(Workbench).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>().SingleOrDefault(x => x.Key == "CommunityPreviewHost")?.Value,
        out var target) && target.Build >= 0 ? target : null;
    internal static Version CommunityHost => PreviewHost ?? Build;
    internal static string CommunityCatalogPath => "catalog?schema=2&workspace=chestRoute&host=" + CommunityHost.ToString(3);
    internal const string CommunityAddress = "https://ap.88480721.xyz/api/next/plugins/";
    private static readonly HttpClient CommunityWeb = new(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false })
    {
        BaseAddress = new Uri(CommunityAddress),
        MaxResponseContentBufferSize = 4 * 1024 * 1024,
        Timeout = TimeSpan.FromSeconds(15)
    };

    private (CommunityItem Item, CommunityProgram Program) InspectCommunity(byte[] data, bool hub)
    {
        var archive = CommunityArchive.Parse(data, GameLibrary.GameId, CommunityHost, _settings.GameLocale, hub);
        var m = archive.Manifest;
        var program = CommunityProgram.Parse(archive.Program);
        if (hub && program.Capabilities.Contains("task.chests") &&
            (program.SchemaVersion != 2 || program.Workspace != "chestRoute" || program.Routine == null ||
             program.Capabilities is not ["task.chests"])) throw new DataError("community.permission");
        return (new(m.Id, m.Version, m.Title, m.Author, m.Description, archive.Digest, archive.ManifestDigest,
            program.Capabilities, m.MinHost, program.Workspace), program);
    }

    private static void VerifyCommunity(CommunityItem actual, CommunityItem expected)
    {
        if (actual with { Capabilities = expected.Capabilities } != expected ||
            !actual.Capabilities.SequenceEqual(expected.Capabilities)) throw new DataError("community.digest");
    }

    // Called under _changes. Only the native picker supplies local paths. Hub URLs are never read from a package.
    private async Task<object?> CommunityAsync(string command, JsonElement body, string? file, int intent,
        ToolOperation operation, CancellationToken cancel)
    {
        string action = operation.Action = command switch
        {
            "communityRun" => "run",
            "importCommunity" => "import",
            _ => ReadString(body, "action") switch
            {
                "list" or "refresh" or "download" or "enable" or "disable" or "remove" or "open" or "save" or "savePresets" or "authorizePlan" or "applyLayerUpdate"
                    => ReadString(body, "action"),
                _ => throw new DataError("error.command")
            }
        };
        string root = ProfileFile(_root, IsJapanese, "community-v1");
        CheckToolDirectory(root);
        var shelf = new CommunityShelf(root);
        if (action == "list") return shelf.List();
        if (Automating) throw new DataError("settings.running");
        if (action is "enable" or "disable" or "remove" or "refresh" or "applyLayerUpdate") _communityOffer = null;
        async Task<byte[]> Fetch(string path)
        {
            if (body.TryGetProperty("hubResponse", out var response)) return response.GetBytesFromBase64();
            try { return await CommunityWeb.GetByteArrayAsync(path, cancel).ConfigureAwait(false); }
            catch (HttpRequestException error) { throw new DataError("community.offline", error); }
            catch (OperationCanceledException error) when (!cancel.IsCancellationRequested)
            { throw new DataError("community.offline", error); }
        }
        if (action == "refresh")
        {
            byte[] raw = await Fetch(CommunityCatalogPath);
            var catalog = JsonSerializer.Deserialize<CommunityCatalog>(raw, JsonFile.Options) ?? throw new DataError("community.schema");
            shelf.Refresh(catalog);
            RevokeCommunityPlans(shelf);
            LoadCommunityLayers(shelf);
            _communityResults.RemoveAll(receipt => shelf.Blocked(receipt.Offer.Package));
            return shelf.List();
        }
        if (action is "import" or "download")
        {
            bool hub = action == "download";
            if (!hub && file == null) return null;
            CommunityItem? expected = hub ? shelf.Available.SingleOrDefault(i => i.Digest == ReadString(body, "digest"))
                ?? throw new DataError("pack.missing") : null;
            var bytes = expected == null ? CommunityArchive.Read(file!) :
                await Fetch("download/" + expected.Digest);
            var item = InspectCommunity(bytes, hub).Item;
            if (expected != null) VerifyCommunity(item, expected);
            operation.PackId = item.Id;
            operation.Version = item.Version;
            shelf.Install(hub ? "hub" : "local", item, bytes);
            return shelf.List(hub ? "hub" : "local", item.Digest);
        }
        var row = shelf.Find(ReadString(body, "source"), ReadString(body, "digest"), action is not ("enable" or "remove" or "disable"));
        operation.PackId = row.Item.Id;
        operation.Version = row.Item.Version;
        if (action is "disable" or "remove")
        {
            try
            {
                if (action == "remove") shelf.Remove(row);
                else shelf.Select(row, false);
            }
            finally
            {
                RevokeCommunityPlans(shelf);
                if (row.Item.Capabilities.Contains("map.layer")) LoadCommunityLayers(shelf);
            }
            ForgetResults(row);
            return shelf.List();
        }
        var (verified, program) = InspectCommunity(shelf.Read(row), row.Source == "hub");
        VerifyCommunity(verified, row.Item);
        var tool = ToolDirectory(_root, IsJapanese, "community-" + row.Source, row.Item.Id, community: true);
        int? format = PackFiles.ReadStateVersion(tool);
        if (format.HasValue && format != 1) throw new DataError("pack.stateIncompatible");
        if (action is "enable" or "applyLayerUpdate")
        {
            if (action == "enable") shelf.Select(row, true);
            else ApplyLayerUpdate(shelf, row, program, tool, body);
            RevokeCommunityPlans(shelf);
            LoadCommunityLayers(shelf);
            ForgetResults(row);
            return shelf.List();
        }
        if (action == "authorizePlan") return AuthorizeCommunityPlan(row, program, ReadString(body, "plan"));
        if (action == "run") return await RunCommunity(row, program, body, intent, cancel).ConfigureAwait(false);
        var directory = Path.Combine(tool, "state");
        CheckToolDirectory(directory);
        JsonElement? State(string fileName, string command, Action<JsonElement> validate, out string revision,
            Action<JsonElement>? read = null)
        {
            string path = Path.Combine(directory, fileName);
            string? prior = File.Exists(path) ? File.ReadAllText(path) : null;
            JsonElement? value = prior == null ? null : JsonElement.Parse(prior, new JsonDocumentOptions
                { AllowDuplicateProperties = false, MaxDepth = 8 });
            if (value.HasValue) (read ?? validate)(value.Value);
            if (action == command)
            {
                if (ReadString(body, "revision") != Revision(prior)) throw new DataError("storage.changed");
                value = body.GetProperty("state");
                validate(value.Value);
                string updated = value.Value.GetRawText();
                if (!format.HasValue) JsonFile.SaveSerialized(Path.Combine(directory, "version.json"), "1", null);
                JsonFile.SaveSerialized(path, updated, prior);
                prior = updated;
            }
            revision = Revision(prior);
            return value;
        }

        if ((action == "savePresets" && !program.Presets) || (action == "save" && program.View == null))
            throw new DataError("community.permission");
        string? source = program.View?.GetProperty("source").GetString();
        var entries = program.Capabilities.Contains("codex.read") ? CodexState().Entries : null;
        string revision = "", presetRevision = "";
        var state = program.View is { } view ? State(source == "codex" ? "watch.json" : row.Item.Digest + ".json",
            "save", v =>
            {
                if (source == "dashboard") CommunityDashboard.ValidateState(view, v, entries?.Select(e => e.Id).ToHashSet());
                else ValidatePanel(v, view, entries);
            }, out revision, source switch
            {
                "dashboard" => v => CommunityDashboard.ValidateState(view, v, null),
                "codex" => v => CommunityDashboard.Ids(v, null),
                _ => null
            }) : null;
        if (action == "save" && program.Capabilities.Contains("map.layer")) LoadCommunityLayers(shelf);
        var presets = program.Presets ? State(row.Item.Digest + ".presets.json",
            "savePresets", program.ValidatePresets, out presetRevision) : null;
        var routes = program.Workspace == "chestRoute" ? program.Actions.Values.Select(a =>
            ChestRequest.Read(a.GetProperty("nodes").GetProperty(a.GetProperty("entry").GetString()!)).MapId)
            .Distinct().ToDictionary(map => map, map => ChestPreview(map, program.Routine, row.Item.Id)) : null;
        return new { program, entries, state, revision, presets, presetRevision, routes };
    }

    private IActivity StartChestBoard(CommunityOffer offer, GameSession session, GameAssets target, DailyChestsCombatBridge bridge)
    {
        if (target.Atlas != offer.Atlas || offer.Chests == null) throw new DataError("community.expired");
        _chestDisplay = null;
        var plan = ReadChestPlan(target);
        var tour = NewTour(target, plan, offer.Routine, offer.Package.Item.Id);
        var stops = tour.Build(offer.Targets, offer.Chests.Limit);
        if (offer.Day != GameDay.Today || !stops.Select(p => p.Id).SequenceEqual(offer.Targets ?? []))
            throw new DataError("community.expired");
        var board = new BoardRun(offer.Package.Item.Digest, offer.Entry, target.Atlas.Id, offer.Targets!)
            { History = tour.History, Lines = ChestLines(stops) };
        _communityRun = board;
        return new DirectChests(session, target.Atlas, tour, stops, plan, _content, offer.Chests, bridge,
            session.Settings.GameLocale, IsJapanese ? JapaneseClient.ChestRules(_content) : null)
            { Recorded = history => _communityRun = board with { History = history } };
    }

    private ChestTour NewTour(GameAssets assets, DailyChestsFactory.Plan plan, RouteRoutine? routine, string id) =>
        new(assets.Atlas, assets.NavMesh, plan, ProfileFile(_root, IsJapanese,
            id == "local.chest-direct" ? "chest-direct" : "route-" + id), routine);

    private static object[] ChestLines(ChestStop[] stops) => stops.Select(p => (object)new
    {
        id = p.Id, segment = p.Segment,
        // Confirmation is serialized before the web bridge applies camel casing.
        path = p.Leg.Route.Points.Select(w => new { x = w.Position.X, y = w.Position.Y }).ToArray(),
        x = p.At.X, y = p.At.Y, z = p.Spec.ChestPosition.Z, walk = p.Walk != null,
        cave = p.Cave, connected = p.Leg.Connected
    }).ToArray();

    private object ChestPreview(string map, RouteRoutine? routine, string id)
    {
        var assets = _library.AssetsFor(map);
        if (assets.MapPath == null) return new { error = "atlas.required" };
        try
        {
            var tour = NewTour(assets, ReadChestPlan(assets), routine, id);
            return new { points = ChestLines(tour.Build()), history = tour.History, mesh = true };
        }
        catch (DataError e) { return new { error = e.Key }; }
    }

    private static string Revision(string? prior) => prior == null ? "" :
        CommunityArchive.Hash(System.Text.Encoding.UTF8.GetBytes(prior));

    private static void ValidatePanel(JsonElement state, JsonElement view, IReadOnlyList<CodexEntryDto>? entries)
    {
        if (state.ValueKind != JsonValueKind.Array) throw new DataError("community.schema");
        if (entries != null)
        {
            CommunityDashboard.Ids(state, entries.Select(e => e.Id).ToHashSet());
            return;
        }
        int count = view.GetProperty("groups").GetArrayLength() * view.GetProperty("slots").GetInt32();
        int max = view.GetProperty("choices").GetArrayLength();
        if (state.GetArrayLength() is < 1 or > 8 || state.EnumerateArray().Any(draft =>
            draft.ValueKind != JsonValueKind.Array || draft.GetArrayLength() != count ||
            draft.EnumerateArray().Any(v => v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out int n) || n < 0 || n > max)))
            throw new DataError("community.schema");
    }

    private (Job Job, Route? Route, AtlasInfo? Atlas) CommunityTarget(CommunityProgram program, string entry,
        string key, JsonElement args, string? routeId = null)
    {
        var node = program.Actions[entry].GetProperty("nodes").GetProperty(key);
        string op = ReadString(node, "op");
        if (!program.Capabilities.Contains(op)) throw new DataError("community.permission");
        if (op is "task.daily" or "task.mail")
            return (new(Rewards.Spec.Id, Category: op == "task.daily" ? "daily" : "mail"), null, null);
        if (op == "task.chests")
        {
            var request = ChestRequest.Read(node);
            var target = _library.AssetsFor(request.MapId);
            if (target.MapPath == null) throw new DataError("atlas.required");
            return (new(DailyChestsActivity.Spec.Id, Category: request.MapId), null, target.Atlas);
        }
        if (op is not ("task.patrol" or "nav.goto")) throw new DataError("community.permission");
        string map = ReadString(node, "mapId");
        var assets = _library.AssetsFor(map);
        var route = op == "nav.goto"
            ? program.Destination(entry, key, args, assets.Atlas, routeId ?? "goto-" + Guid.NewGuid().ToString("N"))
            : _library.Get(ReadString(node, "routeId"));
        if (route.MapId != map) throw new DataError("route.version");
        if (!RoutePurpose.Accepts(route, Patrol.Spec.Id)) throw new DataError("route.purpose");
        if (assets.MapPath == null) throw new DataError("atlas.required");
        route = route.Checked(assets.Atlas);
        if (route.PreviewReason(() => (assets.Atlas.Version, assets.Terrain)) is { } reason)
            throw new DataError(reason);
        return (new(Patrol.Spec.Id, route.Id), route, assets.Atlas);
    }

    private Route? ResolveOffer(CommunityProgram program, CommunityOffer offer)
    {
        var (job, route, atlas) = CommunityTarget(program, offer.Entry, offer.Node, offer.Args, offer.Job.RouteId);
        if (offer.Chests != null && offer.Chests != ChestRequest.Read(program.Actions[offer.Entry]
            .GetProperty("nodes").GetProperty(offer.Node))) throw new DataError("community.expired");
        if (job != offer.Job || atlas != offer.Atlas || route?.ContentKey() != offer.RouteKey)
            throw new DataError("community.expired");
        return route;
    }

    // The renderer can confirm one pending offer, never supply jobs or workflow options with it.
    // Called under _changes, before cloud preparation. Start takes one new intent on admission.
    private CommunityLaunch ConfirmCommunityTask(JsonElement body, int intent, ToolOperation operation)
    {
        CommunityArchive.Exact(body, "communityTask");
        var offer = _communityOffer;
        _communityOffer = null;
        lock (_control)
        {
            if (offer == null || ReadString(body, "communityTask") != offer.Token ||
                offer.Expires <= Environment.TickCount64 || offer.Request != _communityRequest ||
                offer.Intent + 1 != intent || intent != _intent || _closed) throw new DataError("community.expired");
            if (!SessionIdle || _interactive || _communityStop != null) throw new DataError("settings.running");
        }
        var expected = offer.Package;
        operation.Action = offer.Op.Split('.')[1];
        operation.PackId = expected.Item.Id;
        operation.Version = expected.Item.Version;
        var root = ProfileFile(_root, IsJapanese, "community-v1");
        CheckToolDirectory(root);
        var shelf = new CommunityShelf(root);
        var row = shelf.Find(expected.Source, expected.Item.Digest, true);
        var (verified, program) = InspectCommunity(shelf.Read(row), row.Source == "hub");
        VerifyCommunity(verified, expected.Item);
        VerifyCommunity(verified, row.Item);
        return new(offer, ResolveOffer(program, offer));
    }

    private async Task<JsonElement> RunCommunity(CommunityInstall row, CommunityProgram program, JsonElement body, int intent, CancellationToken cancel)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        lock (_control)
        {
            if (_closed || intent != _communityRequest || _communityIntent != _intent)
                throw new DataError("error.cancelled");
            if (!SessionIdle || _communityStop != null || _interactive) throw new DataError("settings.running");
            _communityOffer = null;
            _communityStop = stop;
        }
        GameVision? vision = null;
        bool configured = false;
        try
        {
            using var observation = new CommunityObservation();
            async Task<CommunityProgram.SceneResult?> Observe(CommunityProgram.SceneRequest request, CancellationToken token)
            {
                if (vision == null)
                {
                    lock (_control)
                    {
                        token.ThrowIfCancellationRequested();
                        if (_cloud != null && !_cloud.Ready) throw new DataError("cloud.notConnected");
                        if (_cloud == null && ChildGame == null)
                        {
                            var device = _settings.Device;
                            if (device.WindowId == 0 && string.IsNullOrWhiteSpace(device.ProcessName)) throw new DataError("shot.missing");
                            configured = true;
                            _local.Configure(device, previewOnly: true);
                        }
                    }
                    var assets = _library.Assets();
                    vision = new GameVision(assets.VisualRoot, _settings.GameLocale, GameDevice.ReadTextAsync,
                        assets.ModelRoot, assets.Pages, _settings.OcrEngine);
                }
                token.ThrowIfCancellationRequested();
                observation.Begin(request, BundledGameContent, request.Location is { } location
                    ? _library.AssetsFor(location.MapId) : null, _settings);
                token.ThrowIfCancellationRequested();
                long start = Environment.TickCount64;
                int timeout = request.TimeoutMs;
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(timeout);
                try
                {
                    while (true)
                    {
                        limit.Token.ThrowIfCancellationRequested();
                        using (var frame = _device.Acquire())
                        {
                            if (frame is { CaptureId: not 0 } && frame.CapturedMs >= start &&
                                frame.CaptureId == _device.Status.CaptureId && Environment.TickCount64 - frame.CapturedMs is >= 0 and <= 500)
                            {
                                var reading = await observation.ReadAsync(vision, frame, limit.Token).ConfigureAwait(false);
                                if (frame.CaptureId != _device.Status.CaptureId || Environment.TickCount64 - frame.CapturedMs > 1000)
                                    observation.Reset();
                                else if (reading != null && Environment.TickCount64 - start < timeout) return reading;
                            }
                        }
                        await Task.Delay(180, limit.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && limit.IsCancellationRequested)
                { return null; }
            }
            string entry = ReadString(body, "entry");
            var args = body.GetProperty("args");
            var result = await program.Run(entry, args,
                program.Capabilities.Any(c => c is "scene.read" or "nav.read") ? Observe : null, stop.Token,
                query => ReadCommunityResult(row, program, query, args)).ConfigureAwait(false);
            stop.Token.ThrowIfCancellationRequested();
            if (ReadString(result, "status") == "confirmation")
            {
                var key = ReadString(result, "node");
                var (job, route, atlas) = CommunityTarget(program, entry, key, args);
                string token = Guid.NewGuid().ToString("N");
                var offer = new CommunityOffer(token, intent, _communityIntent, Environment.TickCount64 + 60000,
                    row, entry, key, args.Clone(), ReadString(result, "op"), job, route?.ContentKey(), atlas,
                    ReadString(result, "op") == "task.chests"
                        ? ChestRequest.Read(program.Actions[entry].GetProperty("nodes").GetProperty(key)) : null);
                object[]? lines = null;
                if (offer.Chests is { } chest)
                {
                    var assets = _library.AssetsFor(chest.MapId);
                    var tour = NewTour(assets, ReadChestPlan(assets), program.Routine, row.Item.Id);
                    string[]? selected = null;
                    if (body.TryGetProperty("targets", out var input))
                    {
                        if (program.Workspace != "chestRoute" || input.ValueKind != JsonValueKind.Array ||
                            input.GetArrayLength() > chest.Limit || input.EnumerateArray().Any(e => e.ValueKind != JsonValueKind.String))
                            throw new DataError("community.schema");
                        selected = input.EnumerateArray().Select(e => e.GetString()!).ToArray();
                    }
                    var stops = tour.Build(selected, chest.Limit);
                    if (stops.Length == 0 || !tour.Current) throw new DataError("community.expired");
                    offer = offer with { Routine = program.Routine, Targets = stops.Select(s => s.Id).ToArray(), Day = GameDay.Today };
                    lines = ChestLines(stops);
                }
                stop.Token.ThrowIfCancellationRequested();
                _communityOffer = offer;
                result = JsonSerializer.SerializeToElement(new
                {
                    status = "confirmation", values = new { }, observations = result.GetProperty("observations"),
                    chests = offer.Chests is { } c ? new { token, mapId = c.MapId, limit = c.Limit, lines,
                        distanceCm = c.DistanceCm, fanDeg = c.FanDeg } : null,
                    reward = job.Plugin == Rewards.Spec.Id ? new { token, category = job.Category } : null,
                    patrol = route == null ? null : new { token, routeId = route.Id, mapId = route.MapId, mapVersion = route.MapVersion, name = route.Name,
                        target = offer.Destination ? new { x = route.Points[0].X, y = route.Points[0].Y,
                            radiusM = route.Points[0].Radius / atlas!.UnitsPerMeter } : null,
                        points = route.Points.Length, flight = route.Flight, teleport = route.Points[0].Teleport != null }
                });
            }
            _log.Add("community.result", ReadString(result, "status"));
            return result;
        }
        finally
        {
            try { vision?.Dispose(); }
            finally
            {
                lock (_control)
                {
                    _communityStop = null;
                    if (configured && !_closed && _cloud == null) BindIdle();
                }
            }
        }
    }
}
