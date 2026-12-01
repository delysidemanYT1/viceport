using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using PortCatalog;

internal sealed record AppRelease(string Version, long Size, string Digest, string Url, bool Installer);
internal sealed record AppUpdateStatus(string Current, string? Available = null, string Phase = "idle",
    TransferProgress? Progress = null, string? Error = null);

internal sealed class VicePortUpdate(string root, bool online, CancellationToken token)
{
    private const string Releases = "https://github.com/delysidemanYT1/viceport/releases";
    private const string Latest = "https://api.github.com/repos/delysidemanYT1/viceport/releases/latest";
    private static readonly string[] PackageFiles =
    [
        "VicePort.exe", "VicePort.Service.exe", "Catalog/catalog.json", "Catalog/exemple-mesures.json",
        "README.md", "README.fr.md", "LICENSE", "docs/assets/viceport-banner.jpg",
        "Licences/dotnet/LICENSE.TXT", "Licences/dotnet/THIRD-PARTY-NOTICES.TXT"
    ];
    private static readonly string Version = typeof(VicePortUpdate).Assembly.GetName().Version!.ToString(3);
    private readonly object gate = new();
    private readonly string workspace = Path.Combine(root, "mises-a-jour");
    private volatile AppUpdateStatus status = new(Version);
    private AppRelease? release;
    private Task? work;

    public AppUpdateStatus Status => status;
    public Task? Work => work;

    public void Check()
    {
        lock (gate)
        {
            if (!online || work is { IsCompleted: false } || status.Phase is "ready" or "restarting") return;
            status = new(Version, Phase: "checking");
            work = Task.Run(CheckAsync);
        }
    }

    private async Task CheckAsync()
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Latest);
            request.Headers.UserAgent.ParseAdd("VicePort/" + Version);
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
            using var response = await Transfers.Http.SendAsync(request, token);
            response.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
            release = ReadRelease(document.RootElement, Version, RegisteredInstall(AppContext.BaseDirectory));
            status = release is null ? new(Version, Phase: "current") : new(Version, release.Version, "available");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or KeyNotFoundException or
            InvalidOperationException or OperationCanceledException)
        {
            release = null;
            status = new(Version, Phase: "error", Error: $"Impossible de vérifier GitHub. {ex.Message}");
        }
    }

    internal static AppRelease? ReadRelease(JsonElement body, string current, bool installer = false)
    {
        var tag = body.GetProperty("tag_name").GetString();
        if (body.GetProperty("draft").GetBoolean() || body.GetProperty("prerelease").GetBoolean() ||
            tag is null || !Regex.IsMatch(tag, @"\Av[0-9]+\.[0-9]+\.[0-9]+\z") ||
            !System.Version.TryParse(tag[1..], out var next) || next <= System.Version.Parse(current)) return null;
        var name = installer ? $"VicePort-{tag[1..]}-Setup-x64.exe" : PackageName(tag[1..]) + ".zip";
        var url = $"{Releases}/download/{tag}/{name}";
        foreach (var asset in body.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != name || asset.GetProperty("state").GetString() != "uploaded" ||
                asset.GetProperty("browser_download_url").GetString() != url ||
                !asset.TryGetProperty("digest", out var value) || value.GetString() is not { } digest ||
                !Regex.IsMatch(digest, @"\Asha256:[0-9a-fA-F]{64}\z") ||
                !asset.GetProperty("size").TryGetInt64(out var size) || size is <= 0 or > 200_000_000) continue;
            return new(tag[1..], size, digest[7..], url, installer);
        }
        throw new InvalidDataException("La version GitHub récente ne fournit pas de paquet Windows vérifiable pour cette installation.");
    }

    public void Download()
    {
        lock (gate)
        {
            if (work is { IsCompleted: false } || status.Phase is "ready" or "restarting") return;
            var candidate = release ?? throw new IOException("Recherche d’abord une nouvelle version de VicePort.");
            status = new(Version, candidate.Version, "downloading");
            work = Task.Run(() => DownloadAsync(candidate));
        }
    }

    private async Task DownloadAsync(AppRelease candidate)
    {
        try
        {
            var job = Job(candidate.Version);
            Directory.CreateDirectory(job);
            var path = Path.Combine(job, ReleaseFile(candidate.Installer));
            var transfers = new Transfers(root, null);
            await transfers.FetchReleaseAsync(new(candidate.Url, "zip", candidate.Size, candidate.Digest, null), path,
                new InlineProgress(p => status = new(Version, candidate.Version, "downloading", p)), token);
            status = new(Version, candidate.Version, "ready");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or HttpRequestException or UnauthorizedAccessException or OperationCanceledException)
        {
            status = new(Version, candidate.Version, "error", Error: $"Téléchargement de VicePort interrompu. {ex.Message}");
        }
    }

    public void PrepareRestart(int appPid)
    {
        lock (gate)
        {
            if (status.Phase != "ready" || release is not { } candidate) throw new IOException("Télécharge d’abord la mise à jour.");
            using var app = Process.GetProcessById(appPid);
            var install = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
            if (!string.Equals(app.MainModule?.FileName, Path.Combine(install, "VicePort.exe"), StringComparison.OrdinalIgnoreCase))
                throw new IOException("Le dossier de VicePort ne correspond pas au programme en cours.");
            var job = Job(candidate.Version);
            var helper = Path.Combine(job, "update-" + Guid.NewGuid().ToString("N") + ".exe");
            File.Copy(Environment.ProcessPath!, helper);
            var start = new ProcessStartInfo(helper) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = job };
            foreach (var arg in new[] { "--apply-viceport-update", install, job, candidate.Version, candidate.Digest,
                         candidate.Size.ToString(System.Globalization.CultureInfo.InvariantCulture), app.Id.ToString(),
                         Environment.ProcessId.ToString(), app.StartTime.ToUniversalTime().Ticks.ToString(),
                         candidate.Installer ? "setup" : "portable" })
                start.ArgumentList.Add(arg);
            using var process = Process.Start(start) ?? throw new IOException("Impossible de démarrer la mise à jour.");
            status = new(Version, candidate.Version, "restarting");
        }
    }

    internal static async Task RunWorkerAsync(string[] args)
    {
        var install = args[1];
        var job = args[2];
        var version = args[3];
        var installer = args.Length == 10 && args[9] == "setup";
        var statusFile = Path.Combine(job, "..", "dernier-resultat.txt");
        var canRestart = false;
        try
        {
            await WaitForExitAsync(int.Parse(args[6]), long.Parse(args[8]));
            await WaitForExitAsync(int.Parse(args[7]), null);
            canRestart = true;
            var archive = Path.Combine(job, ReleaseFile(installer));
            if (!await Files.Matches(archive, long.Parse(args[5]), args[4], CancellationToken.None))
                throw new IOException("Le paquet a changé après son téléchargement.");
            var guard = Path.Combine(install, ".viceport-update.lock");
            using (var updateLock = new FileStream(guard, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                if (installer) await InstallSetupAsync(archive, install, version);
                else InstallArchive(archive, install, version);
            }
            TryDelete(archive);
            TryDelete(guard);
            File.WriteAllText(statusFile, $"VicePort {version} a été installé.");
        }
        catch (Exception ex)
        {
            File.WriteAllText(statusFile, $"La mise à jour de VicePort a échoué. {ex.Message}");
        }
        if (canRestart)
            using (Process.Start(new ProcessStartInfo(Path.Combine(install, "VicePort.exe"))
            { UseShellExecute = false, WorkingDirectory = install })) { }
    }

    private static async Task WaitForExitAsync(int id, long? start)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            if (start is not null && process.StartTime.ToUniversalTime().Ticks != start) return;
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(45));
        }
        catch (ArgumentException) { }
    }

    internal static async Task InstallSetupAsync(string package, string install, string version)
    {
        if (!RegisteredInstall(install) || FileVersionInfo.GetVersionInfo(package).ProductVersion?.Trim() != version)
            throw new InvalidDataException("L’installateur ne correspond pas à cette version de VicePort.");
        var start = new ProcessStartInfo(package) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/DIR=" + install })
            start.ArgumentList.Add(arg);
        using var setup = Process.Start(start) ?? throw new IOException("Impossible de démarrer l’installateur.");
        await setup.WaitForExitAsync();
        if (setup.ExitCode != 0 || FileVersionInfo.GetVersionInfo(Path.Combine(install, "VicePort.exe")).ProductVersion != version)
            throw new IOException($"L’installateur n’a pas appliqué cette version (code {setup.ExitCode}).");
    }

    private static bool RegisteredInstall(string install)
    {
        using var settings = Registry.CurrentUser.OpenSubKey(@"Software\VicePort");
        return settings?.GetValue("InstallPath") is string registered &&
            string.Equals(Path.TrimEndingDirectorySeparator(registered), Path.TrimEndingDirectorySeparator(install),
                StringComparison.OrdinalIgnoreCase);
    }

    internal static void InstallArchive(string archive, string install, string version)
    {
        using var zip = ZipFile.OpenRead(archive);
        var prefix = PackageName(version) + "/";
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            var path = entry.FullName.Replace('\\', '/');
            if (!path.StartsWith(prefix, StringComparison.Ordinal) || path.EndsWith('/')) continue;
            var relative = path[prefix.Length..];
            if (PackageFiles.Contains(relative, StringComparer.Ordinal) &&
                (!entries.TryAdd(relative, entry) || entry.Length is <= 0 or > 150_000_000))
                throw new InvalidDataException("Le ZIP contient un fichier VicePort invalide ou dupliqué.");
        }
        if (PackageFiles.Take(3).Any(path => !entries.ContainsKey(path)))
            throw new InvalidDataException("Le ZIP ne contient pas les fichiers nécessaires à VicePort.");

        var stage = Path.Combine(install, ".viceport-update-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        var swaps = new List<(string Target, string Backup, bool Existed)>();
        try
        {
            foreach (var item in entries)
            {
                var target = Files.Inside(stage, item.Key);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                item.Value.ExtractToFile(target);
            }
            foreach (var exe in PackageFiles.Take(2))
                if (FileVersionInfo.GetVersionInfo(Files.Inside(stage, exe)).ProductVersion?.Split('+')[0] != version)
                    throw new InvalidDataException($"La version de {exe} ne correspond pas à la publication.");
            _ = Catalog.Load(Path.Combine(stage, "Catalog"), stage);

            var rollback = Path.Combine(stage, "previous");
            foreach (var relative in entries.Keys.OrderBy(path => path == "VicePort.exe" ? 2 : path == "VicePort.Service.exe" ? 1 : 0))
            {
                var target = Files.Inside(install, relative);
                for (var folder = new DirectoryInfo(Path.GetDirectoryName(target)!);
                     folder is not null && !string.Equals(folder.FullName, install, StringComparison.OrdinalIgnoreCase);
                     folder = folder.Parent)
                    if (folder.Exists && folder.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        throw new IOException($"Le dossier {folder.Name} redirige ailleurs. Extrais VicePort dans un dossier local.");
                if (File.Exists(target) && File.GetAttributes(target).HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException($"Le fichier {relative} est un lien. Extrais VicePort dans un dossier local.");
                var backup = Files.Inside(rollback, relative);
                var source = Files.Inside(stage, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                var existed = File.Exists(target);
                if (existed) File.Replace(source, target, backup, ignoreMetadataErrors: true);
                else File.Move(source, target);
                swaps.Add((target, backup, existed));
            }
        }
        catch
        {
            for (var i = swaps.Count - 1; i >= 0; i--)
            {
                var swap = swaps[i];
                if (swap.Existed) File.Move(swap.Backup, swap.Target, overwrite: true);
                else File.Delete(swap.Target);
            }
            throw;
        }
        try { Directory.Delete(stage, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public string? LastResult()
    {
        var path = Path.Combine(workspace, "dernier-resultat.txt");
        return File.Exists(path) ? File.ReadAllText(path) : null;
    }

    private string Job(string version) => Files.Inside(workspace, version);
    private static string PackageName(string version) => $"VicePort-{version}-Windows-x64";
    private static string ReleaseFile(bool installer) => installer ? "release.exe" : "release.zip";
    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
    private sealed class InlineProgress(Action<TransferProgress> report) : IProgress<TransferProgress>
    {
        public void Report(TransferProgress value) => report(value);
    }
}
