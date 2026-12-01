using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace PortCatalog;

internal static class Files
{
    public static string Inside(string root, string relative)
    {
        var prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var result = Path.GetFullPath(Path.Combine(prefix, relative));
        if (relative.Contains(':') || !result.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Chemin de catalogue invalide ({relative}).");
        return result;
    }

    public static string Segment(string value)
    {
        if (!Regex.IsMatch(value, @"\A[A-Za-z0-9_-][A-Za-z0-9._-]{0,95}\z") || value.EndsWith('.'))
            throw new InvalidDataException($"Identifiant invalide ({value}).");
        return value;
    }

    public static async Task<bool> Matches(string path, long? bytes, string? hash, CancellationToken token)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length == 0 || (bytes.HasValue && file.Length != bytes.Value)) return false;
        if (string.IsNullOrEmpty(hash)) return true;
        await using var stream = File.OpenRead(path);
        return string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(stream, token)), hash, StringComparison.OrdinalIgnoreCase);
    }

    public static async Task ExtractAsync(string archive, string target, CancellationToken token)
    {
        using var zip = ZipFile.OpenRead(archive);
        foreach (var entry in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            var relative = entry.FullName.Replace('\\', '/');
            var path = Inside(target, relative.TrimEnd('/'));
            if (relative.EndsWith('/'))
            {
                Directory.CreateDirectory(path);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // Re-extract an unfinished entry into an isolated file; committed components are reused.
            var temp = path + ".extracting";
            await using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 131072, true))
            await using (var input = entry.Open())
                await input.CopyToAsync(output, token);
            File.Move(temp, path, true);
        }
    }
}

internal sealed class Transfers(string root, string? aria2)
{
    internal static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private readonly string tempRoot = Path.Combine(root, "transferts");

    public static async Task<BuildCheck> CheckBuildAsync(BuildSpec spec, string folder, CancellationToken token = default)
    {
        List<string> missing = [];
        foreach (var item in spec.DataFiles)
            if (!await Files.Matches(Files.Inside(folder, item.Path), item.Bytes, item.Sha256, token))
                missing.Add(item.Path);

        var binary = spec.ExecutableFile;
        var executable = await Files.Matches(Files.Inside(folder, spec.Executable), binary.Bytes, binary.Sha256, token);
        if (!executable) missing.Add(spec.Executable);
        var message = missing.Count == 0 ? $"{spec.DataFiles.Length + 1} fichiers contrôlés par taille et par empreinte disponible."
            : $"{missing.Count} fichier(s) manquant(s) ou différent(s). Vérifie {string.Join(", ", missing.Take(3))}.";
        return new(missing.Count == (executable ? 0 : 1), executable, message);
    }

    public async Task<string> BuildAsync(BuildSpec spec, bool demo, IProgress<TransferProgress> progress, CancellationToken token,
                                         string? localExecutable = null)
    {
        var name = Files.Segment(spec.Id);
        var destination = Path.Combine(root, demo ? "demonstration" : "builds", name);
        var initial = await CheckBuildAsync(spec, destination, token);
        if (initial.Ready) return destination;

        var work = Path.Combine(tempRoot, demo ? "demo-build" : "xbox-build", name);
        var staging = Path.Combine(work, "assembly");
        Directory.CreateDirectory(staging);
        var check = await CheckBuildAsync(spec, staging, token);
        if (!check.DataReady)
        {
            try
            {
                await MaterializeAsync(spec.Data ?? throw new IOException("Source des données absente du catalogue."),
                    Path.Combine(work, "data"), staging, null, "Données Xbox", progress, token);
                progress.Report(new("Contrôle des données"));
                check = await CheckBuildAsync(spec, staging, token);
                if (!check.DataReady)
                {
                    File.Delete(Path.Combine(work, "data", "payload"));
                    throw new IOException(check.Details);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new IOException($"Données incomplètes · {ex.Message}", ex);
            }
        }
        if (!check.ExecutableReady)
        {
            try
            {
                await EnsureExecutableAsync(spec, staging, localExecutable, progress, token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new IOException($"Données complètes · exécutable manquant · {ex.Message}", ex);
            }
        }

        progress.Report(new("Contrôle final du build"));
        check = await CheckBuildAsync(spec, staging, token);
        if (!check.Ready)
        {
            throw new IOException($"{check.Status}. {check.Details}");
        }
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        if (Directory.Exists(destination))
            throw new IOException($"Un dossier du build existe déjà à {destination}. Déplace-le, puis reprends le transfert.");
        Directory.Move(staging, destination);
        return destination;
    }

    public static long? AvailableSpace(string destination)
    {
        var drive = Path.GetPathRoot(Path.GetFullPath(destination));
        if (drive is null || drive.StartsWith(@"\\", StringComparison.Ordinal)) return null;
        return new DriveInfo(drive).AvailableFreeSpace;
    }

    public static long RemainingSpace(BuildSpec spec, string destination)
    {
        var torrent = spec.LocalTorrent ?? throw new IOException("Le catalogue ne décrit aucun torrent pour ce build.");
        var buildFolder = Files.Inside(destination, torrent.RootName);
        var remaining = spec.DataFiles.Sum(item =>
        {
            var file = new FileInfo(Files.Inside(buildFolder, item.Path));
            return item.Bytes - (file.Exists ? Math.Min(item.Bytes, file.Length) : 0);
        });
        var executable = new FileInfo(Files.Inside(buildFolder, spec.Executable));
        return remaining + (executable.Exists ? 0 : spec.ExecutableFile.Bytes);
    }

    public async Task<string> TorrentBuildAsync(BuildSpec spec, string source, string destination, string? localExecutable,
        IProgress<TransferProgress> progress, CancellationToken token)
    {
        var torrent = spec.LocalTorrent ?? throw new IOException("Aucun torrent configuré pour cette version.");
        var folder = Files.Inside(destination, torrent.RootName);
        var work = Path.Combine(tempRoot, "torrent-local", Files.Segment(spec.Id));
        Directory.CreateDirectory(work);
        var receipt = Path.Combine(work, "verified-data");
        var receiptValue = $"{torrent.Sha256}\n{Path.GetFullPath(destination)}";
        if (!File.Exists(receipt) || File.ReadAllText(receipt) != receiptValue ||
            !(await CheckBuildAsync(spec, folder, token)).DataReady)
        {
            progress.Report(new("Contrôle du fichier .torrent"));
            if (!await Files.Matches(source, null, torrent.Sha256, token))
                throw new IOException("Le fichier .torrent est absent ou ne correspond pas au catalogue. Sélectionne le fichier correspondant dans Réglages.");
            if ((AvailableSpace(destination) is { } free) && free < RemainingSpace(spec, destination))
                throw new IOException("Espace insuffisant. Choisis un dossier sur un autre disque dans Réglages.");
            await new TorrentEngine(aria2).DownloadAsync(source, destination, progress, token);
            var check = await CheckBuildAsync(spec, folder, token);
            if (!check.DataReady)
                throw new IOException($"Données BitTorrent reçues · inventaire incomplet. {check.Details}");
            File.WriteAllText(receipt, receiptValue);
        }

        progress.Report(new("Données contrôlées · Vérification de l’exécutable"));
        try { await EnsureExecutableAsync(spec, folder, localExecutable, progress, token); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new IOException($"Données complètes · exécutable manquant ou invalide · {ex.Message}", ex);
        }
        var final = await CheckBuildAsync(spec, folder, token);
        if (!final.Ready) throw new IOException($"{final.Status}. {final.Details}");
        return folder;
    }

    public async Task<string?> EnsureExecutableAsync(BuildSpec spec, string folder, string? localExecutable,
        IProgress<TransferProgress> progress, CancellationToken token)
    {
        var item = spec.ExecutableFile;
        var target = Files.Inside(folder, spec.Executable);
        progress.Report(new("Contrôle de l’exécutable Xbox"));
        if (await Files.Matches(target, item.Bytes, item.Sha256, token)) return null;
        var source = localExecutable;
        if (source is null || !await Files.Matches(source, item.Bytes, item.Sha256, token))
        {
            if (spec.Binary is null)
                throw new IOException("Sélectionne le fichier Xbox correspondant dans Réglages, puis clique sur Reprendre.");
            var work = Path.Combine(tempRoot, "executables", Files.Segment(spec.Id));
            var extracted = Path.Combine(work, "verified");
            Directory.CreateDirectory(extracted);
            source = Files.Inside(extracted, spec.Executable);
            if (!await Files.Matches(source, item.Bytes, item.Sha256, token))
            {
                await MaterializeAsync(spec.Binary, Path.Combine(work, "download"), extracted,
                    spec.Executable, "Exécutable Xbox", progress, token);
                if (!await Files.Matches(source, item.Bytes, item.Sha256, token))
                {
                    File.Delete(Path.Combine(work, "download", "payload"));
                    throw new IOException("L’exécutable reçu ne correspond pas à la taille ou au SHA-256 du catalogue.");
                }
            }
        }

        Directory.CreateDirectory(folder);
        var temporary = target + ".catalogue-copy";
        progress.Report(new("Installation de l’exécutable Xbox"));
        await using (var input = File.OpenRead(source))
        await using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 131072, true))
            await input.CopyToAsync(output, token);
        if (!await Files.Matches(temporary, item.Bytes, item.Sha256, token))
            throw new IOException("La copie de l’exécutable est invalide. Vérifie le disque et reprends.");
        token.ThrowIfCancellationRequested();
        if (!File.Exists(target))
        {
            File.Move(temporary, target);
            return null;
        }
        var backup = target + ".avant-catalogue-" + Guid.NewGuid().ToString("N")[..8];
        File.Replace(temporary, target, backup);
        return backup;
    }

    public async Task<string> PackageAsync(string id, PortRelease release, IProgress<TransferProgress> progress, CancellationToken token)
    {
        var target = Path.Combine(root, "ports", Files.Segment(id), Files.Segment(release.Version));
        if (Directory.Exists(target)) return target;
        var work = Path.Combine(tempRoot, "ports", id, release.Version);
        var staging = Path.Combine(work, "assembly");
        Directory.CreateDirectory(staging);
        if (release.Package.Format is not ("zip" or "file") ||
            (release.Package.Sha256 is not { Length: 64 } && !IsDemo(release.Package.Uri)))
            throw new InvalidDataException("Le paquet doit avoir une empreinte SHA-256 et être un ZIP ou un exécutable.");
        var output = release.Package.Format == "file"
            ? release.Runtime?.Path ?? throw new InvalidDataException("Le chemin du lanceur est absent du catalogue.")
            : null;
        await MaterializeAsync(release.Package, Path.Combine(work, "archive"), staging, output, "Paquet du port", progress, token);
        return staging;
    }

    public string CommitPackage(string staging, string id, string version)
    {
        var target = Path.Combine(root, "ports", Files.Segment(id), Files.Segment(version));
        if (target.Equals(staging, StringComparison.OrdinalIgnoreCase)) return target;
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        Directory.Move(staging, target);
        return target;
    }

    private async Task MaterializeAsync(SourceSpec source, string work, string target, string? outputName, string label,
                                         IProgress<TransferProgress> progress, CancellationToken token)
    {
        Directory.CreateDirectory(work);
        var path = Path.Combine(work, "payload");
        if (source.Format.StartsWith("torrent-", StringComparison.Ordinal))
        {
            if (outputName != null) throw new InvalidDataException("La source de l’exécutable doit être HTTPS.");
            await TorrentAsync(source, work, label, progress, token);
            path = Files.Inside(Path.Combine(work, "torrent"), source.Entry ?? throw new InvalidDataException("Indique le fichier ou dossier extrait du torrent."));
        }
        else
        {
            await DownloadAsync(source, path, label, progress, token);
        }

        progress.Report(new($"Extraction et contrôle · {label}"));
        if (source.Format == "torrent-folder")
        {
            await CopyTreeAsync(path, target, token);
        }
        else if (source.Format is "zip" or "torrent-zip")
        {
            if (source.Format == "torrent-zip" && !await Files.Matches(path, source.Bytes, source.Sha256, token))
                throw new InvalidDataException("L’archive du torrent ne correspond pas au catalogue.");
            if (source.Entry is not null && source.Format == "zip")
            {
                var unpacked = Path.Combine(work, "unpacked");
                await Files.ExtractAsync(path, unpacked, token);
                var entry = Files.Inside(unpacked, source.Entry);
                if (outputName is not null) File.Copy(entry, Files.Inside(target, outputName), true);
                else await CopyTreeAsync(entry, target, token);
            }
            else if (outputName is null) await Files.ExtractAsync(path, target, token);
            else throw new InvalidDataException("Indique le chemin de l’exécutable dans le ZIP.");
        }
        else if (source.Format == "file" && outputName is not null)
        {
            File.Copy(path, Files.Inside(target, outputName), true);
        }
        else throw new InvalidDataException("Format de source inconnu. Utilise file, zip, torrent-zip ou torrent-folder.");
    }

    internal static async Task CopyTreeAsync(string from, string to, CancellationToken token)
    {
        if (!Directory.Exists(from) || File.GetAttributes(from).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException($"Dossier source introuvable ou non pris en charge ({from}).");
        Directory.CreateDirectory(to);
        foreach (var entry in Directory.EnumerateFileSystemEntries(from))
        {
            token.ThrowIfCancellationRequested();
            var attributes = File.GetAttributes(entry);
            if (attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException($"Lien non pris en charge ({entry}).");
            var destination = Files.Inside(to, Path.GetFileName(entry));
            if (attributes.HasFlag(FileAttributes.Directory)) await CopyTreeAsync(entry, destination, token);
            else
            {
                await using var input = File.OpenRead(entry);
                await using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 131072, true);
                await input.CopyToAsync(output, token);
            }
        }
    }

    internal static bool IsDemo(string address) => address.StartsWith("demo://fixture/", StringComparison.Ordinal);

    internal Task FetchFileAsync(PreparedFile source, string path, IProgress<TransferProgress> progress, CancellationToken token) =>
        DownloadAsync(new(source.Uri, "file", null, source.Sha256, null), path, "Composant de compilation", progress, token);

    internal Task FetchReleaseAsync(SourceSpec source, string path, IProgress<TransferProgress> progress, CancellationToken token) =>
        DownloadAsync(source, path, "Mise à jour de VicePort", progress, token);

    private async Task DownloadAsync(SourceSpec source, string path, string stage, IProgress<TransferProgress> progress, CancellationToken token)
    {
        var demo = IsDemo(source.Uri);
        if (!demo && (!Uri.TryCreate(source.Uri, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps))
            throw new InvalidDataException("La source doit utiliser HTTPS.");
        var signature = $"{source.Uri}\n{source.Bytes}\n{source.Sha256}";
        var partial = path + ".part";
        var metadata = path + ".source";
        if (!File.Exists(metadata) || File.ReadAllText(metadata) != signature)
        {
            File.Delete(path);
            File.Delete(partial);
            File.Delete(path + ".etag");
            File.WriteAllText(metadata, signature);
        }
        if (await Files.Matches(path, source.Bytes, source.Sha256, token)) return;
        File.Delete(path);

        var offset = File.Exists(partial) ? new FileInfo(partial).Length : 0;
        var etag = File.Exists(path + ".etag") ? File.ReadAllText(path + ".etag") : null;
        if (offset > 0 && !demo && source.Sha256 is null && etag is null) offset = 0;
        if (offset > 0 && source.Bytes == offset && source.Sha256 != null
            && await Files.Matches(partial, source.Bytes, source.Sha256, token))
        {
            File.Move(partial, path);
            return;
        }
        progress.Report(new(stage, offset, source.Bytes));
        using var request = new HttpRequestMessage(HttpMethod.Get, source.Uri);
        if (offset > 0)
        {
            request.Headers.Range = new RangeHeaderValue(offset, null);
            if (EntityTagHeaderValue.TryParse(etag, out var tag) && !tag.IsWeak)
                request.Headers.IfRange = new RangeConditionHeaderValue(tag);
        }
        using var response = demo ? DemoResponse(source.Uri, offset) : await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (!demo && response.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps)
            throw new IOException("La source a redirigé vers une adresse non HTTPS.");
        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            File.Delete(partial);
            throw new IOException("La source a changé. Clique sur Reprendre pour recommencer ce composant.");
        }
        response.EnsureSuccessStatusCode();
        var append = response.StatusCode == HttpStatusCode.PartialContent;
        var range = response.Content.Headers.ContentRange;
        if (append && (range?.From != offset || range.Length == null || range.To != range.Length - 1))
            throw new IOException("La source a renvoyé une plage de données incompatible. Vérifie la source et réessaie.");
        if (!append) offset = 0;
        var responseTag = response.Headers.ETag;
        if (responseTag is { IsWeak: false }) File.WriteAllText(path + ".etag", responseTag.ToString());
        else File.Delete(path + ".etag");
        var total = range?.Length ?? response.Content.Headers.ContentLength ?? source.Bytes;
        var watch = Stopwatch.StartNew();
        var received = offset;
        var lastUpdate = -250L;
        await using (var input = await response.Content.ReadAsStreamAsync(token))
        await using (var output = new FileStream(partial, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.Read, 131072, true))
        {
            var buffer = new byte[131072];
            while (true)
            {
                var read = await input.ReadAsync(buffer, token).AsTask().WaitAsync(TimeSpan.FromSeconds(40), token);
                if (read == 0) break;
                await output.WriteAsync(buffer.AsMemory(0, read), token);
                received += read;
                if (watch.ElapsedMilliseconds - lastUpdate >= 200)
                {
                    progress.Report(new(stage, received, total, (received - offset) / Math.Max(.1, watch.Elapsed.TotalSeconds)));
                    lastUpdate = watch.ElapsedMilliseconds;
                }
                if (demo) await Task.Delay(45, token);
            }
        }
        if (total.HasValue && received != total.Value)
            throw new IOException("Le transfert a été interrompu. Clique sur Reprendre.");
        if (!await Files.Matches(partial, source.Bytes, source.Sha256, token))
        {
            File.Delete(partial);
            throw new IOException("Taille ou empreinte incorrecte. Vérifie la source avant de reprendre.");
        }
        File.Move(partial, path);
        progress.Report(new(stage, received, total));
    }

    private static HttpResponseMessage DemoResponse(string address, long offset)
    {
        var file = new Uri(address).AbsolutePath;
        var bytes = Fixtures.Payload(file);
        if (offset >= bytes.Length) return new(HttpStatusCode.RequestedRangeNotSatisfiable);
        var result = new HttpResponseMessage(offset > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(bytes, (int)offset, bytes.Length - (int)offset)
        };
        if (offset > 0) result.Content.Headers.ContentRange = new(offset, bytes.Length - 1, bytes.Length);
        return result;
    }

    private async Task TorrentAsync(SourceSpec source, string work, string label, IProgress<TransferProgress> progress, CancellationToken token)
    {
        if (!(Uri.TryCreate(source.Uri, UriKind.Absolute, out var uri) && uri.Scheme is "magnet" or "https"))
            throw new InvalidDataException("La source BitTorrent doit être un magnet ou un fichier .torrent via HTTPS.");
        var runner = aria2;
        if (string.IsNullOrWhiteSpace(runner))
            runner = Environment.GetEnvironmentVariable("PATH")?.Split(Path.PathSeparator)
                .Select(dir => Path.Combine(dir.Trim('"'), "aria2c.exe")).FirstOrDefault(File.Exists);
        if (!File.Exists(runner)) throw new IOException("Installe aria2c, puis sélectionne aria2c.exe dans Réglages.");

        var output = Path.Combine(work, "torrent");
        Directory.CreateDirectory(output);
        var start = new ProcessStartInfo(runner!)
        {
            WorkingDirectory = work, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in new[] { "--no-conf", "--continue=true", "--check-integrity=true", "--seed-time=0",
                     "--bt-save-metadata=true", "--bt-load-saved-metadata=true", "--auto-save-interval=1",
                     "--summary-interval=1", "--human-readable=false", "--file-allocation=none", "--truncate-console-readout=false",
                     "--download-result=default", $"--dir={output}", "--", source.Uri })
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("Impossible de démarrer aria2c.");
        var last = "";
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not { Length: > 0 } line) return;
            last = line.Trim();
            var m = Regex.Match(line, @"(?<read>\d+)B/(?<total>\d+)B.*?DL:(?<speed>\d+)B(?:/s)?");
            if (m.Success && long.TryParse(m.Groups["read"].Value, out var received) &&
                long.TryParse(m.Groups["total"].Value, out var total) && long.TryParse(m.Groups["speed"].Value, out var speed))
                progress.Report(new(label + " · BitTorrent", received, total, speed));
            else if (line.Contains("DL:")) progress.Report(new(label + " · " + line.Trim()));
        };
        process.BeginOutputReadLine();
        var errors = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync(token); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(true);
            await process.WaitForExitAsync();
            throw;
        }
        if (process.ExitCode != 0) throw new IOException($"aria2c ({process.ExitCode}) · {(await errors).Trim()} {last}");
    }
}

internal static class Fixtures
{
    public static byte[] Payload(string file) => file switch
    {
        "/demo-runtime.bin" => new byte[524288],
        "/data.zip" => Zip("data/demo.dat", new byte[6291456]),
        "/port-1.zip" => Zip("demo.txt", "Version 1 du port de démonstration."u8.ToArray()),
        "/port-2.zip" => Zip("demo.txt", "Version 2 du port de démonstration."u8.ToArray()),
        _ => throw new IOException("Paquet de démonstration inconnu.")
    };

    public static PortRelease PortVersion(int number) =>
        new($"demo-{number}", number, new($"demo://fixture/port-{number}.zip", "zip", null, null, null));

    private static byte[] Zip(string name, byte[] data)
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, true))
        {
            var entry = zip.CreateEntry(name, CompressionLevel.NoCompression);
            entry.LastWriteTime = new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero);
            using var writer = entry.Open();
            writer.Write(data);
        }
        return memory.ToArray();
    }
}
