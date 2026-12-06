using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using PortCatalog;

if (args.Length is 9 or 10 && args[0] == "--apply-viceport-update")
{
    await VicePortUpdate.RunWorkerAsync(args);
    return;
}

Console.InputEncoding = Encoding.UTF8;
Console.OutputEncoding = new UTF8Encoding(false);
var wireJson = new JsonSerializerOptions(Catalog.Json) { WriteIndented = false };
try
{
    var testRoot = args.Length >= 2 && args[0] == "--test-root" ? args[1] : null;
    var service = new LibraryService(testRoot, testRoot is null || args.Contains("--online"));
    while (await Console.In.ReadLineAsync() is { } line)
    {
        try
        {
            using var request = JsonDocument.Parse(line);
            var action = request.RootElement.GetProperty("action").GetString() ?? "";
            var data = await service.DispatchAsync(action, request.RootElement.GetProperty("args"));
            await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new { data }, wireJson));
            if (action == "shutdown") break;
        }
        catch (Exception ex)
        {
            await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new { error = ex.Message }, wireJson));
        }
    }
    await service.DisposeAsync();
}
catch (Exception ex)
{
    await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new { error = ex.Message }, wireJson));
}

internal sealed class LibraryService : IAsyncDisposable
{
    private readonly string root;
    private readonly string catalogDirectory = Path.Combine(AppContext.BaseDirectory, "Catalog");
    private readonly StateStore db;
    private readonly PortManager ports;
    private readonly LiveCatalogFeed feed;
    private readonly ForkDiscovery forks;
    private readonly PublishedCatalog published;
    private readonly VicePortUpdate appUpdate;
    private readonly string? lastAppUpdate;
    private readonly bool online;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Task? feedLoop;
    private readonly Task? scanLoop;
    private readonly object scanGate = new();
    private readonly Dictionary<string, Process> games = [];
    private volatile Catalog catalog;
    private volatile ImportedBuild? build;
    private volatile TransferJob? pending;
    private volatile CancellationTokenSource? cancellation;
    private volatile TransferProgress? progress;
    private volatile string? transferError;
    private volatile string? notice;
    private Task? transferTask;
    private Task? scanTask;
    private Task? initialImport;

    public LibraryService(string? rootOverride, bool online)
    {
        root = rootOverride ?? PortManager.DefaultRoot;
        db = new(root);
        this.online = online;
        appUpdate = new(root, online, lifetime.Token);
        lastAppUpdate = appUpdate.LastResult();
        published = new(db, online, rootOverride is null || online ? null : Path.Combine(root, "catalog.published.test.json"));
        catalog = published.WithCache(Catalog.Load(catalogDirectory, root));
        feed = new(db);
        forks = new(db);
        ports = new(db, root, db.Get<string>("library") ?? PortManager.DefaultLibrary);
        foreach (var port in catalog.Ports) ports.Detect(port);
        pending = db.Get<TransferJob>("pending");
        var previous = db.Get<string>("build");
        var folder = Directory.Exists(previous) ? previous : catalog.Xbox.DefaultPath;
        if (folder is not null && Directory.Exists(folder))
            initialImport = ImportInitiallyAsync(folder);
        if (rootOverride is null)
        {
            appUpdate.Check();
            feedLoop = TrackFeedAsync(lifetime.Token);
            scanLoop = TrackVersionsAsync(lifetime.Token);
        }
    }

    public async Task<object?> DispatchAsync(string action, JsonElement args)
    {
        string? Arg(string key) => args.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        string Required(string key) => Arg(key) ?? throw new IOException("Information manquante.");
        bool Enabled() => args.TryGetProperty("enabled", out var value) && value.ValueKind == JsonValueKind.True;
        PortSpec Port() => catalog.Ports.FirstOrDefault(p => p.Id == Required("port")) ?? throw new IOException("Port absent du catalogue.");
        switch (action)
        {
            case "catalog":
                var currentCatalog = catalog;
                return new { version = CatalogRevision(currentCatalog), ports = CatalogPorts(currentCatalog),
                    benchmarks = currentCatalog.Benchmarks.Concat(db.Get<Benchmark[]>("benchmarks") ?? []) };
            case "sync-feed":
                if (online) _ = RefreshFeedsAsync(lifetime.Token, force: true);
                break;
            case "snapshot":
                return Snapshot();
            case "check-app-update":
                appUpdate.Check();
                break;
            case "download-app-update":
                appUpdate.Download();
                break;
            case "apply-app-update":
                if (!args.TryGetProperty("appPid", out var appId) || !appId.TryGetInt32(out var appPid))
                    throw new IOException("Ouvre la mise à jour depuis la fenêtre de VicePort.");
                if (AnyGameRunning()) throw new IOException("Ferme les ports en cours avant de redémarrer VicePort.");
                lock (transferGate)
                {
                    if (cancellation is not null) throw new IOException("Attends la fin du transfert ou mets-le en pause avant de redémarrer.");
                    appUpdate.PrepareRestart(appPid);
                }
                break;
            case "build":
                if (initialImport is not null) await initialImport;
                await ImportBuildAsync(Required("folder"));
                break;
            case "acquire":
                StartBuildTransfer();
                break;
            case "exe":
                _ = Begin(new("executable", Target: Required("folder")));
                break;
            case "demo":
                _ = Begin(new("demo"));
                break;
            case "pause":
                PauseTransfer();
                break;
            case "resume":
                if (pending is { } job) _ = Begin(job);
                break;
            case "dismiss":
                if (cancellation is not null) throw new IOException("Mets le transfert en pause avant de le retirer.");
                db.Set<TransferJob?>("pending", null);
                pending = null;
                progress = null;
                transferError = null;
                break;
            case "setting":
                var setting = Required("key");
                if (setting is not ("torrentPath" or "torrentDestination" or "torrentExecutable" or "aria2"))
                    throw new IOException("Réglage inconnu.");
                db.Set(setting, Required("path"));
                break;
            case "scan":
                _ = StartScan();
                break;
            case "import-port":
                ports.Import(Port(), Required("version"), Required("folder"));
                notice = "Version importée.";
                break;
            case "play":
                await PlayAsync(Port());
                break;
            case "save-sync":
                db.Set("syncSaves", Enabled());
                break;
            case "save-backups":
                var backups = SaveSync.Backups(ports.Saves(Port()));
                if (!Directory.Exists(backups)) throw new IOException("Aucune copie de secours créée pour ce port.");
                Open(backups);
                break;
            case "install-port":
                var port = Port();
                _ = Begin(InstallJob(port) ?? throw new IOException(port.InstallNote ?? "Aucune méthode d’installation automatique disponible pour ce port."));
                break;
            case "pin":
                ports.SetPinned(Port(), Enabled());
                break;
            case "auto":
                var enabled = Enabled();
                ports.SetAuto(Port(), enabled);
                if (enabled) _ = StartScan();
                break;
            case "activate":
                ports.Activate(Port(), Required("version"));
                break;
            case "rollback":
                ports.Rollback(Port());
                break;
            case "resolution":
                ports.SetOutput(Port(), Arg("value"));
                break;
            case "console-profile":
                var consolePort = Port();
                var consoleInstall = ports.Active(consolePort) ?? throw new IOException("Installe d’abord une version du port.");
                ports.Consoles.Set(consolePort, consoleInstall, Arg("value"));
                break;
            case "graphics":
                var graphicsPort = Port();
                var graphicsInstall = ports.Active(graphicsPort) ?? throw new IOException("Installe d’abord une version du port.");
                ports.Graphics.Set(graphicsPort, graphicsInstall, Required("field"), Arg("value"));
                break;
            case "graphics-component":
                ports.Graphics.SetComponent(Required("component"), Required("folder"));
                break;
            case "copy-save":
                if (AnyGameRunning()) throw new IOException("Ferme les ports avant de copier une sauvegarde.");
                var destination = catalog.Ports.FirstOrDefault(p => p.Id == Required("target") && ports.Active(p) is not null)
                    ?? throw new IOException("Le port de destination doit être installé.");
                notice = "Sauvegarde copiée. " + await ports.CopySaveAsync(Port(), destination, Required("folder"));
                break;
            case "import-measures":
                ImportMeasures(Required("path"));
                break;
            case "open-root":
                Open(root);
                break;
            case "open-catalog":
                Open(catalogDirectory);
                break;
            case "open-template":
                Open(Path.Combine(catalogDirectory, "exemple-mesures.json"));
                break;
            case "shutdown":
                return null;
            default:
                throw new IOException("Action inconnue.");
        }
        return Snapshot();
    }

    private object Snapshot()
    {
        foreach (var (id, game) in games.Where(pair => pair.Value.HasExited).ToArray())
        {
            games.Remove(id);
            if (game.ExitCode != 0) notice = $"Le port {id} s’est arrêté (code {game.ExitCode}). Consulte les journaux.";
        }
        var current = build;
        var currentCatalog = catalog;
        var activeTransfer = cancellation;
        var spec = catalog.Xbox.LocalTorrent;
        var destination = Destination();
        return new
        {
            version = CatalogRevision(currentCatalog),
            appUpdate = appUpdate.Status,
            lastAppUpdate,
            catalogVersion = currentCatalog.Version,
            publishedCatalog = published.Status,
            scanningVersions = scanTask is { IsCompleted: false },
            feed = feed.Status(),
            forkDiscovery = forks.Status(),
            build = current,
            checking = initialImport is { IsCompleted: false },
            notice,
            transfer = pending is null ? null : new
            {
                job = pending,
                active = activeTransfer is not null,
                progress,
                error = transferError
            },
            ports = currentCatalog.Ports.Where(p => p.Adapter != "tracked").ToDictionary(p => p.Id, p =>
            {
                var active = ports.Active(p);
                return new
                {
                    active, installed = ports.Installed(p), choice = ports.Choice(p),
                    candidate = InstallJob(p), remote = ports.Remote(p), playing = games.ContainsKey(p.Id),
                    output = ports.Output(p), saves = ports.Saves(p),
                    consoleProfile = active is null ? null : ports.Consoles.Describe(p, active),
                    graphics = active is null ? null : ports.Graphics.Describe(p, active),
                    canSyncSaves = SupportsSaveSync(p),
                    hasSaveBackups = Directory.Exists(SaveSync.Backups(ports.Saves(p)))
                };
            }),
            settings = new
            {
                torrent = db.Get<string>("torrentPath") ?? (spec is null ? null : TorrentPath()),
                destination, exe = ExecutableSource(),
                executableSourceConfigured = catalog.Xbox.Binary is not null || File.Exists(ExecutableSource()),
                engine = db.Get<string>("aria2") ?? TorrentEngine.BundledLocation,
                torrentBytes = spec?.Bytes,
                buildSourceConfigured = spec is not null || catalog.Xbox.Data is not null,
                free = SafeFreeSpace(destination), catalogDirectory,
                syncSaves = SaveSyncEnabled
            }
        };
    }

    private static long? SafeFreeSpace(string folder)
    {
        try { return Transfers.AvailableSpace(folder); }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return null; }
    }

    private async Task ImportInitiallyAsync(string folder)
    {
        try { await ImportBuildAsync(folder); }
        catch (Exception ex) { notice = ex.Message; }
    }

    private async Task ImportBuildAsync(string folder)
    {
        var path = Path.GetFullPath(folder);
        if (!Directory.Exists(path)) throw new IOException("Choisis un dossier accessible.");
        var check = await Transfers.CheckBuildAsync(catalog.Xbox, path);
        if (check.Ready)
        {
            db.Set("build", path);
            build = new(path, check);
        }
        else if (build?.Check.Ready != true) build = new(path, check);
        notice = check.Ready ? check.Details : $"{check.Status}. {check.Details}";
    }

    private void StartBuildTransfer()
    {
        if (catalog.Xbox.LocalTorrent is not null)
        {
            if (!File.Exists(TorrentPath())) throw new IOException("Sélectionne le fichier .torrent dans Réglages.");
            var destination = Destination();
            var need = Transfers.RemainingSpace(catalog.Xbox, destination);
            if (Transfers.AvailableSpace(destination) is { } free && free < need)
                throw new IOException($"Espace insuffisant sur {Path.GetPathRoot(destination)}. {free / 1e9:0.0} Go libres, {need / 1e9:0.0} Go requis. Choisis un autre disque dans Réglages.");
            _ = Begin(new("torrent", Target: destination));
        }
        else if (catalog.Xbox.Data is not null) _ = Begin(new("build"));
        else throw new IOException("Aucune source de téléchargement configurée. Sélectionne le dossier de ton build Xbox dans le catalogue.");
    }

    private TransferJob? InstallJob(PortSpec port)
    {
        if (ports.Candidate(port) is { } package) return new("port", port.Id, package.Version);
        return ports.SourceCandidate(port) is { } source ? new("port-source", port.Id, source.Version) : null;
    }

    private readonly object transferGate = new();

    private Task Begin(TransferJob job)
    {
        lock (transferGate)
        {
            lifetime.Token.ThrowIfCancellationRequested();
            if (appUpdate.Status.Phase == "restarting") throw new IOException("VicePort redémarre pour appliquer sa mise à jour.");
            if (cancellation is not null || pending is not null && pending != job)
                throw new IOException("Reprends ou retire le transfert en attente avant de continuer.");
            db.Set("pending", job);
            pending = job;
            progress = new("Préparation");
            transferError = null;
            var token = new CancellationTokenSource();
            cancellation = token;
            return transferTask = Task.Run(() => ExecuteTransferAsync(job, token));
        }
    }

    private void PauseTransfer()
    {
        lock (transferGate) cancellation?.Cancel();
    }

    private async Task ExecuteTransferAsync(TransferJob job, CancellationTokenSource source)
    {
        var token = source.Token;
        var settings = catalog;
        var report = new TransferReporter(p => progress = p);
        try
        {
            var transfer = new Transfers(root, db.Get<string>("aria2"));
            switch (job.Kind)
            {
                case "torrent":
                    var downloaded = await transfer.TorrentBuildAsync(settings.Xbox, TorrentPath(), job.Target ?? Destination(),
                        ExecutableSource(), report, token);
                    await ImportBuildAsync(downloaded);
                    break;
                case "executable":
                    var folder = job.Target ?? throw new IOException("Dossier du jeu manquant.");
                    var backup = await transfer.EnsureExecutableAsync(settings.Xbox, folder, ExecutableSource(), report, token);
                    if ((await Transfers.CheckBuildAsync(settings.Xbox, folder, token)).Ready) await ImportBuildAsync(folder);
                    notice = backup is null ? $"Exécutable vérifié dans {folder}." : $"Exécutable vérifié. Ancien fichier conservé dans {backup}.";
                    break;
                case "port":
                case "port-source":
                    var port = settings.Ports.FirstOrDefault(p => p.Id == job.Port) ?? throw new IOException("Port retiré du catalogue.");
                    if (job.Kind == "port-source")
                    {
                        if (port.SourceBuild is not { } sourceBuild || sourceBuild.Version != job.Version)
                            throw new IOException("Cette révision a été retirée du catalogue.");
                        await ports.InstallSourceAsync(port, sourceBuild, report, token);
                    }
                    else
                    {
                        var release = ports.Package(port, job.Version)
                            ?? throw new IOException("Paquet retiré du catalogue.");
                        await ports.InstallAsync(port, release, transfer, report, token);
                    }
                    notice = $"{port.Name} {job.Version} installé.";
                    break;
                default:
                    var demo = job.Kind == "demo";
                    var ready = await transfer.BuildAsync(demo ? settings.Demo : settings.Xbox, demo, report, token,
                        demo ? null : ExecutableSource());
                    if (demo) notice = "Le transfert de démonstration est terminé et contrôlé.";
                    else await ImportBuildAsync(ready);
                    break;
            }
            db.Set<TransferJob?>("pending", null);
            pending = null;
            progress = null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { transferError = ex.Message; }
        finally
        {
            lock (transferGate)
            {
                cancellation = null;
                source.Dispose();
            }
        }
    }

    private Task StartScan()
    {
        lock (scanGate)
            return scanTask is { IsCompleted: false } ? scanTask : scanTask = ScanAsync(lifetime.Token);
    }

    private async Task ScanAsync(CancellationToken token)
    {
        try
        {
            await published.RefreshAsync(token);
            if (pending is not { Kind: "port" or "port-source" })
            {
                var next = published.WithCache(pending is null ? Catalog.Load(catalogDirectory, root) : catalog);
                if (catalog.Version != next.Version)
                    foreach (var port in next.Ports) ports.Detect(port);
                catalog = next;
            }
            var candidates = catalog.Ports.Where(p => p.Adapter != "tracked").ToArray();
            if (online)
                await Parallel.ForEachAsync(candidates, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = token },
                    (port, stop) => new ValueTask(ports.CheckRemoteAsync(port, stop)));
            foreach (var port in candidates)
            {
                token.ThrowIfCancellationRequested();
                var choice = ports.Choice(port);
                if (choice.AutoUpdate && ports.Active(port) is not null && InstallJob(port) is { } install && pending is null)
                {
                    try { await Begin(install); }
                    catch (IOException) when (pending is not null) { }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { notice = $"Recherche des mises à jour interrompue. {ex.Message}"; }
    }

    private async Task TrackVersionsAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(LiveCatalogFeed.IntervalMinutes));
        try
        {
            do { await StartScan(); }
            while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task TrackFeedAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(LiveCatalogFeed.IntervalMinutes));
        try
        {
            do { await RefreshFeedsAsync(token); }
            while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private Task RefreshFeedsAsync(CancellationToken token, bool force = false) =>
        Task.WhenAll(feed.RefreshAsync(token), forks.RefreshAsync(token, force));

    private string CatalogRevision(Catalog source) => feed.Revision(source.Version) + ":" + forks.Revision;

    private PortSpec[] CatalogPorts(Catalog source) => forks.Merge(feed.Merge(source.Ports));

    private bool SaveSyncEnabled => db.Get<bool?>("syncSaves") ?? true;

    private static bool SupportsSaveSync(PortSpec port) => port.Adapter is not ("tracked" or "demo") && port.Id != "xcl";

    private async Task PlayAsync(PortSpec port)
    {
        if (games.TryGetValue(port.Id, out var previous) && !previous.HasExited) return;
        var active = ports.Active(port) ?? throw new IOException("Importe une version du port avant de le lancer.");
        var current = build;
        if (current?.Check.Ready != true) throw new IOException("Choisis un build Xbox complet avant de jouer.");
        SaveSyncResult? sync = null;
        if (SaveSyncEnabled && SupportsSaveSync(port))
        {
            void EnsureIdle()
            {
                if (AnyGameRunning())
                    throw new IOException("Ferme la session en cours pour synchroniser les sauvegardes avant de changer de port.");
            }

            var sources = catalog.Ports.Where(SupportsSaveSync)
                .SelectMany(p => ports.Installed(p).Select(installed => ports.Saves(p, installed)));
            sync = await SaveSync.PrepareAsync(ports.Saves(port, active), sources, EnsureIdle, lifetime.Token);
            EnsureIdle();
        }
        games[port.Id] = ports.Launch(port, active, current.Path, catalog.Xbox.Executable);
        notice = $"{port.Name} démarré." +
            (sync is { Imported: > 0 } ? $" {sync.Imported} emplacement(s) de progression synchronisé(s)." : "") +
            (sync is { BackedUp: > 0 } ? " Les versions précédentes sont dans les copies de secours du port." : "");
    }

    private bool AnyGameRunning()
    {
        if (games.Values.Any(game => !game.HasExited)) return true;
        var processes = Process.GetProcesses();
        try
        {
            string[] engines = ["victory", "vilocity", "scarlettport", "kelvaroq", "xcl"];
            return processes.Any(process => engines.Any(engine => process.ProcessName.StartsWith(engine, StringComparison.OrdinalIgnoreCase)));
        }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    private void ImportMeasures(string path)
    {
        var incoming = JsonSerializer.Deserialize<Benchmark[]>(File.ReadAllText(path), Catalog.Json) ?? [];
        var visiblePorts = CatalogPorts(catalog).Select(port => port.Id).ToHashSet(StringComparer.Ordinal);
        if (incoming.Length == 0 || incoming.Any(b => b is null || !visiblePorts.Contains(b.Port)
            || new[] { b.Version, b.Reference, b.Gpu, b.Cpu, b.Scene, b.Resolution }.Any(string.IsNullOrWhiteSpace)
            || b.Origin is not ("Test local" or "Rapport externe")
            || !DateOnly.TryParseExact(b.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
            || new[] { b.Fps, b.Low, b.FpsMax, b.Menu }.Any(v => v is <= 0 or > 10000)
            || (b.Fps is null && b.Low is null && new[] { b.Water, b.Textures, b.Lighting, b.Characters }.All(string.IsNullOrWhiteSpace))))
            throw new InvalidDataException("Vérifie le format JSON avec le modèle de mesures.");
        db.Set("benchmarks", (db.Get<Benchmark[]>("benchmarks") ?? []).Concat(incoming).Distinct().ToArray());
        notice = $"{incoming.Length} mesure(s) importée(s).";
    }

    private string TorrentPath() => db.Get<string>("torrentPath") ?? Path.Combine(Downloads,
        catalog.Xbox.LocalTorrent?.FileName ?? "");
    private string Destination() => db.Get<string>("torrentDestination") ?? Path.Combine(root, "builds");
    private static string Downloads => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    private string? ExecutableSource()
    {
        if (db.Get<string>("torrentExecutable") is { } selected) return selected;
        if (catalog.Xbox.LocalExecutable is { } local && File.Exists(Files.Inside(Downloads, local)))
            return Files.Inside(Downloads, local);
        var previous = db.Get<string>("build") ?? catalog.Xbox.DefaultPath;
        return previous is null ? null : Path.Combine(previous, catalog.Xbox.Executable);
    }

    private static void Open(string path) => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });

    public async ValueTask DisposeAsync()
    {
        lifetime.Cancel();
        PauseTransfer();
        if (transferTask is { } task)
        {
            try { await task.WaitAsync(TimeSpan.FromSeconds(8)); }
            catch (TimeoutException) { }
        }
        if (feedLoop is not null) await feedLoop;
        if (scanLoop is not null) await scanLoop;
        if (scanTask is not null) await scanTask;
        if (appUpdate.Work is { } updateWork) await updateWork;
    }

    private sealed record ImportedBuild(string Path, BuildCheck Check);
    private sealed record TransferJob(string Kind, string? Port = null, string? Version = null, string? Target = null);
    private sealed class TransferReporter(Action<TransferProgress> report) : IProgress<TransferProgress>
    {
        public void Report(TransferProgress value) => report(value);
    }
}
