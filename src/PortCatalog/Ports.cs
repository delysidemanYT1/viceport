using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PortCatalog;

internal sealed class PortManager(StateStore db, string root, string library)
{
    public GraphicsProfiles Graphics { get; } = new(db, root);
    public ConsoleProfiles Consoles { get; } = new(db);
    public static string DefaultLibrary => @"C:\Game\Ports GTA VI";
    public static string DefaultRoot
    {
        get
        {
            var current = Path.Combine(Local, "VicePort");
            var previous = Path.Combine(Local, "CatalogueGtaVI");
            // Installed profiles and pending transfers can contain absolute paths into the existing data directory.
            return !Directory.Exists(current) && Directory.Exists(previous) ? previous : current;
        }
    }
    private static string Local => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    public PortInstall[] Installed(PortSpec port) => db.Get<PortInstall[]>("versions:" + port.Id) ?? [];
    public PortChoice Choice(PortSpec port) => db.Get<PortChoice>("choice:" + port.Id) ?? new();
    public PortInstall? Active(PortSpec port) => Installed(port).FirstOrDefault(i => i.Version == Choice(port).Active && IsUsable(port, i));
    public RemoteVersion? Remote(PortSpec port) => db.Get<RemoteVersion>("remote:" + port.Id);
    public string Profile(PortSpec port) => Installed(port).FirstOrDefault()?.Profile
                                                ?? Path.Combine(root, "profils", Files.Segment(port.Id));
    public string? Output(PortSpec port) => db.Get<string>("resolution:" + port.Id);
    public void SetOutput(PortSpec port, string? value)
    {
        if (value is not (null or "1280x720" or "1600x900" or "1920x1080"))
            throw new InvalidDataException("Sélectionne une résolution dans la liste.");
        db.Set("resolution:" + port.Id, value);
    }

    public void Detect(PortSpec port)
    {
        if (port.Adapter is "demo" or "tracked" || string.IsNullOrWhiteSpace(port.LocalFolder)) return;
        var profile = port.Adapter == "trustno1" ? Path.Combine(root, "profils", port.Id) : Files.Inside(Local, port.LocalFolder);
        var candidate = port.Adapter switch
        {
            "coldfox" or "flamingo" => profile,
            "trustno1" => Files.Inside(Local, port.LocalFolder),
            "fxceless" => Path.Combine(library, "Binaires des ports"),
            _ => Path.Combine(profile, "Sources")
        };
        var launchers = Path.Combine(library, "Lanceurs");
        // Existing wrappers point at the versioned local runner. Import its profile directly.
        var marker = Directory.Exists(launchers) && Directory.EnumerateFiles(launchers, "*.cmd")
            .Any(p => Path.GetFileName(p).StartsWith(port.LibraryMarker, StringComparison.OrdinalIgnoreCase));
        if (!marker && !Directory.Exists(candidate)) return;
        var commit = TryLocalVersion(candidate);
        var version = commit is { Length: >= 7 } ? commit[..7] : port.LocalVersion;
        var installed = Installed(port);
        var installation = new PortInstall(port.Id, version, candidate, installed.FirstOrDefault()?.Profile ?? profile, false, 0);
        if (!IsUsable(port, installation)) return;
        if (installed.Any(i => i.Version == installation.Version)) return;
        var choice = Choice(port);
        Save(port, [.. installed, installation], choice.Active is null ? choice with { Active = installation.Version } : choice);
    }

    private static string? TryLocalVersion(string candidate)
    {
        var git = Path.Combine(candidate, ".git");
        var head = Path.Combine(git, "HEAD");
        if (!File.Exists(head)) return null;
        var value = File.ReadAllText(head).Trim();
        if (!value.StartsWith("ref: ", StringComparison.Ordinal)) return value;
        var reference = value[5..];
        var path = Files.Inside(git, reference);
        if (File.Exists(path)) return File.ReadAllText(path).Trim();
        var packed = Path.Combine(git, "packed-refs");
        return File.Exists(packed)
            ? File.ReadLines(packed).FirstOrDefault(l => l.EndsWith(" " + reference, StringComparison.Ordinal))?.Split(' ')[0]
            : null;
    }

    public PortRelease? Candidate(PortSpec port)
    {
        var choice = Choice(port);
        var active = Active(port);
        if (choice.Pinned) return null;
        var packages = port.Packages.AsEnumerable();
        if (Remote(port)?.Package is { } latest) packages = packages.Append(latest);
        return packages.Where(p => active == null || p.Version != active.Version && p.Revision > active.Revision)
            .OrderByDescending(p => p.Revision).FirstOrDefault();
    }

    public PortRelease? Package(PortSpec port, string? version) =>
        port.Packages.FirstOrDefault(p => p.Version == version) ??
        (version is not null ? db.Get<PortRelease>($"release-package:{port.Id}:{version}") : null);

    public SourceBuild? SourceCandidate(PortSpec port)
    {
        var active = Active(port);
        return !Choice(port).Pinned && port.SourceBuild is { } source &&
               (active is null || source.Version != active.Version && source.Revision > active.Revision)
            ? source : null;
    }

    public async Task InstallAsync(PortSpec port, PortRelease release, Transfers transfers, IProgress<TransferProgress> progress,
                                   CancellationToken token)
    {
        var existing = Installed(port).FirstOrDefault(install => install.Managed && install.Version == release.Version &&
            IsUsable(port, install));
        if (existing is not null)
        {
            token.ThrowIfCancellationRequested();
            Register(port, existing, respectPin: true);
            return;
        }
        var staging = await transfers.PackageAsync(port.Id, release, progress, token);
        var install = new PortInstall(port.Id, release.Version, staging, Profile(port), true, release.Revision, release.Runtime);
        if (!IsUsable(port, install))
            throw new InvalidDataException("Le paquet ne contient pas la disposition attendue par cet adaptateur. Vérifie le contenu du ZIP.");
        token.ThrowIfCancellationRequested();
        var committed = transfers.CommitPackage(staging, port.Id, release.Version);
        Register(port, install with { Root = committed }, respectPin: true);
    }

    public async Task InstallSourceAsync(PortSpec port, SourceBuild source, IProgress<TransferProgress> progress, CancellationToken token)
    {
        var version = Files.Segment(source.Version);
        var work = Path.Combine(root, "ports", Files.Segment(port.Id), version);
        var install = new PortInstall(port.Id, version, work, Profile(port), true, source.Revision, source.Runtime);
        var receipt = Path.Combine(work, ".catalogue-installation");
        if (!File.Exists(receipt) || File.ReadAllText(receipt) != source.Commit || !IsUsable(port, install))
            await SourceInstaller.BuildAsync(root, port, source, work, progress, token);
        if (!IsUsable(port, install))
            throw new IOException(@"La compilation a abouti sans produire le lanceur attendu. Consulte le journal du port.");
        token.ThrowIfCancellationRequested();
        File.WriteAllText(receipt, source.Commit);
        Register(port, install, respectPin: true);
    }

    public void Import(PortSpec port, string version, string folder)
    {
        Files.Segment(version);
        var installation = new PortInstall(port.Id, version, folder, Profile(port), false, 0,
            port.Adapter == "runtime" ? port.SourceBuild?.Runtime ?? port.Packages.FirstOrDefault()?.Runtime : null);
        if (!IsUsable(port, installation))
            throw new IOException($"Sélectionne le dossier qui contient {RequiredLayout(port)}.");
        var existing = Installed(port).FirstOrDefault(i => i.Version == version);
        if (existing is not null && !existing.Root.Equals(folder, StringComparison.OrdinalIgnoreCase) && IsUsable(port, existing))
            throw new IOException("Cette version est déjà inscrite avec un autre dossier. Indique un identifiant différent.");
        Register(port, installation);
    }

    private void Register(PortSpec port, PortInstall install, bool respectPin = false)
    {
        var choice = Choice(port);
        if (!respectPin || !choice.Pinned || choice.Active is null)
            choice = Switch(choice, install.Version);
        Save(port, [.. Installed(port).Where(i => i.Version != install.Version), install], choice);
    }

    public void Activate(PortSpec port, string version)
    {
        if (!Installed(port).Any(i => i.Version == version && IsUsable(port, i)))
            throw new IOException("Les fichiers de cette version sont absents. Réimporte-la.");
        db.Set("choice:" + port.Id, Switch(Choice(port), version) with { Pinned = true });
    }

    public void Rollback(PortSpec port)
    {
        var previous = Choice(port).Previous;
        if (previous is null) throw new IOException("Aucune version précédente n’est enregistrée.");
        Activate(port, previous);
    }

    public void SetPinned(PortSpec port, bool value) => db.Set("choice:" + port.Id, Choice(port) with { Pinned = value });
    public void SetAuto(PortSpec port, bool value) => db.Set("choice:" + port.Id, Choice(port) with { AutoUpdate = value });

    private void Save(PortSpec port, PortInstall[] versions, PortChoice choice) =>
        db.SetMany(("versions:" + port.Id, versions), ("choice:" + port.Id, choice));

    private static PortChoice Switch(PortChoice choice, string version) =>
        choice.Active == version ? choice : choice with { Active = version, Previous = choice.Active };

    public static string RequiredLayout(PortSpec port) => port.Adapter switch
    {
        "coldfox" or "doubleghosty" => @"Play-VIctory.cmd et son binaire (ou target\release\victory.exe)",
        "belobug" => @"scripts\play.ps1 et target\diag\victory.exe",
        "trustno1" => @"scripts\play-foxhound.ps1 et target\release\victory.exe",
        "flamingo" or "fxceless" => "le binaire Windows du port",
        "runtime" => "le lanceur ou le runtime Windows déclaré par le catalogue",
        "demo" => "demo.txt",
        _ => throw new InvalidDataException("Adaptateur non pris en charge.")
    };

    public static bool IsUsable(PortSpec port, PortInstall install) => install.Runtime is { } runtime
        ? File.Exists(Files.Inside(install.Root, runtime.Path))
          && (runtime.RequiredFiles ?? []).All(path => File.Exists(Files.Inside(install.Root, path)))
        : port.Adapter switch
    {
        "coldfox" or "doubleghosty" => File.Exists(Path.Combine(install.Root, "Play-VIctory.cmd")) &&
            (File.Exists(Path.Combine(install.Root, "victory-3d-rtx-pareto-residency.exe")) ||
             File.Exists(Path.Combine(install.Root, "target", "release", "victory.exe"))),
        "belobug" => File.Exists(Path.Combine(install.Root, "scripts", "play.ps1")) &&
            File.Exists(Path.Combine(install.Root, "target", "diag", "victory.exe")),
        "trustno1" => File.Exists(Path.Combine(install.Root, "scripts", "play-foxhound.ps1")) &&
            File.Exists(Path.Combine(install.Root, "target", "release", "victory.exe")),
        "flamingo" or "fxceless" => DirectRunner(port, install) is not null,
        "demo" => File.Exists(Path.Combine(install.Root, "demo.txt")),
        _ => false
    };

    private static string? DirectRunner(PortSpec port, PortInstall install)
    {
        var file = Path.Combine(install.Root, "victory.exe");
        if (File.Exists(file)) return file;
        return Directory.Exists(install.Root) && !string.IsNullOrEmpty(port.LibraryMarker)
            ? Directory.EnumerateFiles(install.Root, "*.exe")
                .FirstOrDefault(p => Path.GetFileName(p).StartsWith(port.LibraryMarker, StringComparison.OrdinalIgnoreCase))
            : null;
    }

    public Process Launch(PortSpec port, PortInstall install, string build, string executable)
    {
        if (!IsUsable(port, install)) throw new IOException("Le lanceur a disparu. Réimporte le port.");
        var game = Files.Inside(build, executable);
        if (!File.Exists(game)) throw new IOException("Sélectionne de nouveau le dossier du build Xbox.");
        if (install.Runtime is { } runtime) return LaunchRuntime(port, install, build, game, runtime);
        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var powerShell = port.Adapter is "belobug" or "trustno1";
        var direct = port.Adapter is "flamingo" or "fxceless";
        var runner = direct ? DirectRunner(port, install)! : Path.Combine(system, powerShell ? @"WindowsPowerShell\v1.0\powershell.exe" : "cmd.exe");
        var start = new ProcessStartInfo(runner)
        {
            WorkingDirectory = install.Root, StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("VICTORY_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(key);
        start.Environment["VICTORY_GAME_DIR"] = build;
        var trustno1 = port.Adapter == "trustno1";
        var trustHome = Path.Combine(Local, "VIctory-NVIDIA-Ports");
        var useTrustProfile = trustno1 && install.Root.StartsWith(trustHome + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        start.Environment["VICTORY_CACHE_DIR"] = useTrustProfile ? Path.Combine(trustHome, "Cache", "Trustno1-Foxhound") : Path.Combine(install.Profile, "Cache");
        start.Environment["VICTORY_DATA_DIR"] = useTrustProfile ? Path.Combine(trustHome, "Data", "Trustno1-Foxhound") : Path.Combine(install.Profile, "Data");
        Directory.CreateDirectory(start.Environment["VICTORY_CACHE_DIR"]!);
        Directory.CreateDirectory(start.Environment["VICTORY_DATA_DIR"]!);
        start.Environment["CATALOGUE_GTA_EXE"] = game;
        var output = Output(port) ?? (port.Adapter is "coldfox" or "flamingo" or "fxceless" or "trustno1" ? null : "1920x1080");
        if (output != null) start.Environment["VICTORY_OUTPUT"] = output;
        if (port.Adapter == "doubleghosty")
        {
            foreach (var (key, value) in new Dictionary<string, string>
            {
                ["AMBIENT"] = "constant:0.8", ["AMBIENT_AIR"] = "1.5", ["TEXTURE_NO_WAIT"] = "0",
                ["TEXTURE_GUARD"] = "0", ["THIN"] = "0", ["JOIN_PARTS"] = "0", ["PORT_CONSTANTS"] = "0",
                ["PORT_CBV"] = "0", ["TEXTURE_BACK"] = "1", ["LOG"] = "warn,victory_gpu::texback=info"
            })
                start.Environment["VICTORY_" + key] = value;
        }
        if (port.Adapter == "flamingo")
        {
            foreach (var (key, value) in new Dictionary<string, string>
            {
                ["VICTORY_PIPELINE_WAIT_MS"] = "24", ["VICTORY_RELAY"] = "1", ["VICTORY_LATE_WAIT"] = "3",
                ["VICTORY_CARD_BUFFERS_MIN_MB"] = "1", ["VICTORY_CARD_BUFFERS_MB"] = "1024",
                ["VICTORY_INDIRECT_WINDOW"] = "1", ["VICTORY_SHADER_OPT"] = "0", ["VICTORY_WIDE_MERGE"] = "1",
                ["FLAMINGO_OSD"] = "1", ["FLAMINGO_DISCORD"] = "0"
            })
                start.Environment[key] = value;
        }
        if (direct)
        {
            var profile = Consoles.Selected(port, install) ?? (port.Adapter == "flamingo" ? "series-s" : "series-x");
            foreach (var arg in new[] { "run", game, "--execute", "--console", profile })
                start.ArgumentList.Add(arg);
        }
        else if (powerShell)
        {
            var command = trustno1
                ? "& '.\\scripts\\play-foxhound.ps1' -Exe $env:CATALOGUE_GTA_EXE -Build release -Res 1440 -Dlss quality -NoFrameGenReady; exit $LASTEXITCODE"
                : "& '.\\scripts\\play.ps1' -Exe $env:CATALOGUE_GTA_EXE -Safe -More @{VICTORY_D3D12_ADAPTER='RTX 5070 Ti'; VICTORY_OUTPUT=$env:VICTORY_OUTPUT}; exit $LASTEXITCODE";
            if (trustno1) start.Environment["VICTORY_STREAMLINE_DIR"] = Path.Combine(install.Root, "nvidia-sdk", "Streamline", "bin", "x64");
            foreach (var arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command",
                         command })
                start.ArgumentList.Add(arg);
        }
        else
        {
            start.Arguments = "/d /c Play-VIctory.cmd pareto-residency";
        }

        return LaunchAndLog(port, install, start);
    }

    private Process LaunchRuntime(PortSpec port, PortInstall install, string build, string game, RuntimeSpec runtime)
    {
        var runner = Files.Inside(install.Root, runtime.Path);
        var launch = new ProcessStartInfo(runner)
        {
            WorkingDirectory = runtime.WorkingDirectory is null ? install.Root : Files.Inside(install.Root, runtime.WorkingDirectory),
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var key in launch.Environment.Keys.Where(key => key.StartsWith("VICTORY_", StringComparison.OrdinalIgnoreCase)).ToArray())
            launch.Environment.Remove(key);
        var cache = Path.Combine(install.Profile, "Cache");
        var data = Path.Combine(install.Profile, "Data");
        foreach (var (key, value) in runtime.Environment ?? [])
            launch.Environment[key] = value switch
            {
                "{cache}" => cache, "{data}" => data, "{build}" => build, "{profile}" => install.Profile, _ => value
            };
        launch.Environment["VICTORY_GAME_DIR"] = build;
        launch.Environment["VICTORY_CACHE_DIR"] = cache;
        launch.Environment["VICTORY_DATA_DIR"] = data;
        Directory.CreateDirectory(cache);
        Directory.CreateDirectory(data);
        if (Output(port) is { } output) launch.Environment["VICTORY_OUTPUT"] = output;
        var profile = Consoles.Selected(port, install);
        foreach (var arg in ConsoleProfiles.ApplyArguments(port, install, profile))
            launch.ArgumentList.Add(arg switch { "{exe}" => game, "{build}" => build, "{profile}" => install.Profile, _ => arg });
        Graphics.Apply(port, install, launch, profile);
        return LaunchAndLog(port, install, launch);
    }

    private Process LaunchAndLog(PortSpec port, PortInstall install, ProcessStartInfo start)
    {
        var logs = Path.Combine(root, "journaux");
        Directory.CreateDirectory(logs);
        var log = Path.Combine(logs, $"{port.Id}-{DateTime.Now:yyyyMMdd-HHmmss-fff}.log");
        var process = Process.Start(start) ?? throw new IOException("Impossible de démarrer le port.");
        _ = CollectLogsAsync(process, log, install.Version);
        return process;
    }

    private static async Task CollectLogsAsync(Process process, string log, string version)
    {
        try
        {
            using var writer = new StreamWriter(log, append: false) { AutoFlush = true };
            writer.WriteLine($"Session {version} · {DateTimeOffset.Now:O}");
            async Task Pump(StreamReader reader)
            {
                while (await reader.ReadLineAsync() is { } line)
                {
                    lock (writer) writer.WriteLine(line);
                }
            }
            await Task.WhenAll(Pump(process.StandardOutput), Pump(process.StandardError));
            await process.WaitForExitAsync();
            writer.WriteLine($"Code de sortie : {process.ExitCode}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Debug.WriteLine(ex);
        }
    }

    public async Task CheckRemoteAsync(PortSpec port, CancellationToken token = default)
    {
        if (port.ReleaseRepo is null) return;
        var repo = port.ReleaseRepo;
        if (!Regex.IsMatch(repo, @"\A[\w.-]+/[\w.-]+\z")) throw new InvalidDataException("Dépôt GitHub invalide.");
        var cached = Remote(port);
        var now = DateTimeOffset.UtcNow;
        if (port.FollowPackageAsset is null && cached?.Checked is { } checkedAt &&
            now - checkedAt < TimeSpan.FromHours(1)) return;
        try
        {
            if (port.FollowPackageAsset is not null)
            {
                using var releases = await GitHubAsync(repo, "releases?per_page=8", token);
                var package = releases is null ? null : PublishedPackage(port, repo, releases.RootElement);
                var previous = cached?.Package;
                var publishedTag = releases?.RootElement.EnumerateArray().FirstOrDefault() is { ValueKind: JsonValueKind.Object } recent
                    ? recent.GetProperty("tag_name").GetString() : null;
                if (previous is not null && (package is null || previous.Revision > package.Revision)) package = previous;
                var note = publishedTag is not null && publishedTag == package?.Version
                    ? "Publication Windows vérifiée par SHA-256."
                    : "Dernière publication sans paquet compatible vérifiable. La dernière version prise en charge reste disponible.";
                if (package is not null)
                {
                    db.SetMany(($"release-package:{port.Id}:{package.Version}", package),
                        ("remote:" + port.Id, new RemoteVersion(publishedTag, null, note, package)));
                    return;
                }
                db.Set("remote:" + port.Id, new RemoteVersion(publishedTag, null, note));
                return;
            }

            var followRelease = port.Packages.Length > 0;
            var followCommit = port.SourceBuild is not null || !followRelease;
            using var release = followRelease ? await GitHubAsync(repo, "releases?per_page=1", token) : null;
            using var commit = followCommit ? await GitHubAsync(repo, "commits/HEAD", token) : null;
            var tag = release?.RootElement.EnumerateArray().FirstOrDefault() is { ValueKind: JsonValueKind.Object } latest
                ? latest.GetProperty("tag_name").GetString() : null;
            var head = commit?.RootElement.GetProperty("sha").GetString();
            db.Set("remote:" + port.Id, new RemoteVersion(tag, head,
                tag != null ? "Version publiée détectée." : head != null ? "Dernier commit détecté." : "Dépôt ou version non accessible.",
                Checked: now));
        }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is HttpRequestException or TaskCanceledException or JsonException or IOException or InvalidOperationException or KeyNotFoundException)
        {
            db.Set("remote:" + port.Id, new RemoteVersion(cached?.Version, cached?.Commit,
                "Vérification indisponible. Réessaie depuis Réglages.", cached?.Package, cached?.Checked));
        }
    }

    private static PortRelease? PublishedPackage(PortSpec port, string repo, JsonElement releases)
    {
        var reference = port.Packages.OrderByDescending(package => package.Revision).FirstOrDefault();
        if (port.FollowPackageAsset is not { } pattern || reference?.Runtime is not { } runtime)
            return null;

        PortRelease? latest = null;
        foreach (var release in releases.EnumerateArray())
        {
            if (release.GetProperty("draft").GetBoolean() ||
                release.GetProperty("tag_name").GetString() is not { } tag ||
                !Regex.IsMatch(tag, @"\Av?[0-9]+(?:\.[0-9]+){1,3}(?:-[a-zA-Z0-9]+(?:[.-][a-zA-Z0-9]+)*)?\z") ||
                !release.GetProperty("published_at").TryGetDateTimeOffset(out var date))
                continue;
            var revision = date.ToUnixTimeSeconds();
            if (revision <= reference.Revision || revision > int.MaxValue || revision <= latest?.Revision) continue;
            var name = pattern.Replace("{tag}", tag).Replace("{version}", tag.TrimStart('v'));
            var matches = release.GetProperty("assets").EnumerateArray().Where(asset =>
            {
                var assetName = asset.GetProperty("name").GetString();
                return assetName == name || (assetName is not null && name.Contains("{sha8}", StringComparison.Ordinal) &&
                    Regex.IsMatch(assetName, @"\A" + Regex.Escape(name).Replace(@"\{sha8}", "[a-fA-F0-9]{8}") + @"\z"));
            }).Take(2).ToArray();
            if (matches.Length != 1) continue;
            var asset = matches[0];
            var expectedUrl = $"https://github.com/{repo}/releases/download/{tag}/{Uri.EscapeDataString(asset.GetProperty("name").GetString()!)}";
            if (!asset.TryGetProperty("digest", out var digest) || digest.GetString() is not { } hash ||
                    !Regex.IsMatch(hash, @"\Asha256:[0-9a-fA-F]{64}\z") ||
                    !asset.GetProperty("size").TryGetInt64(out var size) || size <= 0 ||
                    !string.Equals(asset.GetProperty("browser_download_url").GetString(), expectedUrl, StringComparison.OrdinalIgnoreCase))
                    continue;
            latest = new(tag, (int)revision, reference.Package with { Uri = expectedUrl, Bytes = size, Sha256 = hash[7..] }, runtime);
        }
        return latest ?? reference;
    }

    private static async Task<JsonDocument?> GitHubAsync(string repo, string endpoint, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{repo}/{endpoint}");
        request.Headers.UserAgent.ParseAdd("VicePort/0.6.3");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await Transfers.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token), cancellationToken: token);
    }

    public string Saves(PortSpec port) => Saves(port, Active(port));

    public string Saves(PortSpec port, PortInstall? install)
    {
        var trustHome = Path.Combine(Local, "VIctory-NVIDIA-Ports");
        var data = port.Adapter == "trustno1" && install?.Root.StartsWith(trustHome + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) == true
            ? Path.Combine(trustHome, "Data", "Trustno1-Foxhound") : Path.Combine(install?.Profile ?? Profile(port), "Data");
        return Path.Combine(data, "7952987A", "saves");
    }

    public async Task<string> CopySaveAsync(PortSpec from, PortSpec to, string container)
    {
        if (from.Id == to.Id) throw new IOException("Choisis un autre port de destination.");
        var sourceRoot = Saves(from);
        var targetRoot = Saves(to);
        var relative = Path.GetRelativePath(sourceRoot, container);
        if (!Path.GetFileName(container).StartsWith("SARC", StringComparison.OrdinalIgnoreCase) ||
            !Files.Inside(sourceRoot, relative).Equals(Path.GetFullPath(container), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Sélectionne un emplacement SARC dans le dossier des sauvegardes du port source.");
        var destination = Files.Inside(targetRoot, relative);
        var parent = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(parent);
        var stage = Path.Combine(parent, ".catalogue-copy-" + Guid.NewGuid().ToString("N"));
        await Transfers.CopyTreeAsync(container, stage, CancellationToken.None);
        string? backup = null;
        if (Directory.Exists(destination))
        {
            var backupRoot = Path.Combine(Profile(to), "Copies de sauvegardes", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(backupRoot);
            backup = Path.Combine(backupRoot, Path.GetFileName(destination));
            Directory.Move(destination, backup);
        }
        try { Directory.Move(stage, destination); }
        catch
        {
            if (backup != null && !Directory.Exists(destination)) Directory.Move(backup, destination);
            throw;
        }
        return backup is null ? destination : $"{destination}\nCopie de l’ancien emplacement : {backup}";
    }
}
