using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using PortCatalog;

internal static class SaveSync
{
    private static readonly Regex Account = new(@"\A[0-9a-fA-F]{16}\z", RegexOptions.CultureInvariant);
    private static readonly Regex Slot = new(@"\A(?:SARC[0-9]{4}|Player)~[0-9a-fA-F]{16}\z", RegexOptions.CultureInvariant);
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static string Backups(string savesRoot)
    {
        var parent = Path.GetDirectoryName(savesRoot)!;
        var previous = Path.Combine(parent, "Copies de sauvegardes Catalogue VI");
        return Directory.Exists(previous) ? previous : Path.Combine(parent, "Copies de sauvegardes VicePort");
    }

    public static async Task<SaveSyncResult> PrepareAsync(string destination, IEnumerable<string> sources,
        Action ensureIdle, CancellationToken token = default)
    {
        ensureIdle();
        var root = Path.GetFullPath(destination);
        var candidates = new Dictionary<string, SaveVersion>(StringComparer.OrdinalIgnoreCase);
        var local = new Dictionary<string, SaveVersion>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in sources.Prepend(root).Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (var version in ReadSlots(source, token))
            {
                if (source.Equals(root, StringComparison.OrdinalIgnoreCase)) local.Add(version.Relative, version);
                if (!candidates.TryGetValue(version.Relative, out var existing) || version.Committed > existing.Committed)
                    candidates[version.Relative] = version;
            }
        }

        var imported = 0;
        var backedUp = 0;
        var batch = $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}";
        foreach (var (slot, winner) in candidates)
        {
            token.ThrowIfCancellationRequested();
            if (local.TryGetValue(slot, out var previous))
            {
                if (previous == winner || await SameDataAsync(previous, winner, token)) continue;
            }
            var hadPrevious = await CommitAsync(root, winner, batch, ensureIdle, token);
            imported++;
            if (hadPrevious) backedUp++;
        }
        return new(imported, backedUp);
    }

    private static IEnumerable<SaveVersion> ReadSlots(string root, CancellationToken token)
    {
        if (!Directory.Exists(root) || IsLink(root)) yield break;
        foreach (var account in Folders(root).Where(dir => Account.IsMatch(Path.GetFileName(dir))))
        foreach (var config in Folders(account).Where(dir => Guid.TryParseExact(Path.GetFileName(dir), "D", out _)))
        foreach (var slot in Folders(config).Where(dir => Slot.IsMatch(Path.GetFileName(dir))))
        {
            token.ThrowIfCancellationRequested();
            var name = Path.GetFileName(slot).Split('~', 2)[0];
            var relative = Path.GetRelativePath(root, slot);
            var selected = Folders(slot).Select(dir => (Directory: dir, Number: Number(Path.GetFileName(dir))))
                .Where(entry => entry.Number is > 0 and < ulong.MaxValue)
                .OrderByDescending(entry => entry.Number)
                .Select(entry => ReadVersion(entry.Directory, relative, name)).OfType<SaveVersion>()
                .FirstOrDefault();
            if (selected is not null) yield return selected;
        }
    }

    private static IEnumerable<string> Folders(string path) =>
        Directory.EnumerateDirectories(path).Where(dir => !IsLink(dir));

    private static bool IsLink(string path) => File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);

    private static ulong Number(string value) =>
        value.Length > 1 && value[0] == 'v' && ulong.TryParse(value.AsSpan(1), NumberStyles.None,
            CultureInfo.InvariantCulture, out var n) && value == "v" + n.ToString(CultureInfo.InvariantCulture) ? n : 0;

    private static SaveVersion? ReadVersion(string folder, string relative, string container)
    {
        var manifest = new FileInfo(Path.Combine(folder, "manifest"));
        if (!manifest.Exists || manifest.Length is < 8 or > 262144 || IsLink(manifest.FullName)) return null;
        var data = File.ReadAllBytes(manifest.FullName);
        var offset = 0;
        var fields = new List<string>();
        try
        {
            while (offset < data.Length)
            {
                if (data.Length - offset < 4 || fields.Count >= 1024) return null;
                var length = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4));
                offset += 4;
                if (length > data.Length - offset) return null;
                fields.Add(Utf8.GetString(data, offset, (int)length));
                offset += (int)length;
            }
        }
        catch (DecoderFallbackException) { return null; }
        if (fields.Count < 3 || fields[0] != container ||
            fields.Skip(2).Any(string.IsNullOrEmpty) ||
            fields.Skip(2).Distinct(StringComparer.Ordinal).Count() != fields.Count - 2) return null;
        string[] files = ["manifest", .. Enumerable.Range(0, fields.Count - 2).Select(i => i.ToString(CultureInfo.InvariantCulture))];
        if (files.Skip(1).Select(file => Path.Combine(folder, file)).Any(path => !File.Exists(path) || IsLink(path))) return null;
        return new(relative, folder, Path.GetFileName(folder), manifest.LastWriteTimeUtc, files);
    }

    private static async Task<bool> SameDataAsync(SaveVersion left, SaveVersion right, CancellationToken token)
    {
        if (left.Files.Length != right.Files.Length) return false;
        for (var index = 0; index < left.Files.Length; index++)
        {
            await using var a = File.OpenRead(Path.Combine(left.Directory, left.Files[index]));
            await using var b = File.OpenRead(Path.Combine(right.Directory, right.Files[index]));
            if (a.Length != b.Length || !(await SHA256.HashDataAsync(a, token)).SequenceEqual(await SHA256.HashDataAsync(b, token)))
                return false;
        }
        return true;
    }

    private static async Task<bool> CommitAsync(string root, SaveVersion source, string batch, Action ensureIdle, CancellationToken token)
    {
        var destination = Files.Inside(root, source.Relative);
        var parent = Path.GetDirectoryName(destination)!;
        EnsurePlainPath(root, destination);
        Directory.CreateDirectory(parent);
        var stage = Files.Inside(parent, ".catalogue-sync-" + Guid.NewGuid().ToString("N"));
        var version = Path.Combine(stage, source.VersionName);
        Directory.CreateDirectory(version);
        string? backup = null;
        try
        {
            foreach (var file in source.Files)
            {
                var from = Path.Combine(source.Directory, file);
                var to = Path.Combine(version, file);
                await using (var input = File.OpenRead(from))
                await using (var output = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, true))
                    await input.CopyToAsync(output, token);
                File.SetLastWriteTimeUtc(to, File.GetLastWriteTimeUtc(from));
            }
            var staged = source with { Directory = version };
            if (!await SameDataAsync(source, staged, token))
                throw new IOException("La sauvegarde source a changé pendant la copie. Réessaie après avoir fermé le jeu.");
            ensureIdle();
            EnsurePlainPath(root, destination);
            token.ThrowIfCancellationRequested();
            if (Directory.Exists(destination))
            {
                var backupRoot = Backups(root);
                backup = Files.Inside(backupRoot, Path.Combine(batch, source.Relative));
                EnsurePlainPath(backupRoot, backup);
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                Directory.Move(destination, backup);
            }
            try { Directory.Move(stage, destination); }
            catch
            {
                if (backup is not null && !Directory.Exists(destination)) Directory.Move(backup, destination);
                throw;
            }
            return backup is not null;
        }
        finally
        {
            // Only the uniquely named, local staging directory can remain here.
            if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true);
        }
    }

    private static void EnsurePlainPath(string root, string path)
    {
        for (var current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            if ((Directory.Exists(current) || File.Exists(current)) && IsLink(current))
                throw new IOException($"La synchronisation ne peut pas écrire dans un dossier lié ({current}).");
            if (string.Equals(root, current, StringComparison.OrdinalIgnoreCase)) return;
        }
        throw new IOException("Le dossier de sauvegarde n’est pas dans le profil prévu.");
    }

    private sealed record SaveVersion(string Relative, string Directory, string VersionName, DateTime Committed, string[] Files);
}

internal record SaveSyncResult(int Imported, int BackedUp);
