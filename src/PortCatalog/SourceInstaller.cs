using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace PortCatalog;

internal static class SourceInstaller
{
    public static async Task BuildAsync(string root, PortSpec port, SourceBuild build, string folder,
        IProgress<TransferProgress> progress, CancellationToken token)
    {
        if (!Uri.TryCreate(port.Repository, UriKind.Absolute, out var repository) ||
            repository.Scheme != Uri.UriSchemeHttps || repository.Host != "github.com" ||
            !Regex.IsMatch(build.Commit, @"\A[0-9a-fA-F]{40}\z"))
            throw new InvalidDataException("Le dépôt ou la révision d’installation est invalide.");
        if (build.CargoArgs.FirstOrDefault() != "build")
            throw new InvalidDataException("La commande de compilation du catalogue est invalide.");
        var git = FindTool("git.exe", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "cmd", "git.exe"));
        var cargo = FindTool("cargo.exe", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cargo", "bin", "cargo.exe"));
        Directory.CreateDirectory(folder);
        var logFolder = Path.Combine(root, "journaux");
        Directory.CreateDirectory(logFolder);
        var log = Path.Combine(logFolder, $"{Files.Segment(port.Id)}-installation-{Files.Segment(build.Version)}.log");
        using var writer = new StreamWriter(log, append: true) { AutoFlush = true };
        if (!Directory.Exists(Path.Combine(folder, ".git")))
            await RunAsync(git, ["init", "--quiet"], folder, "Initialisation", writer, progress, token);
        progress.Report(new("Récupération du code source · " + port.Name));
        await RunAsync(git, ["fetch", "--depth=1", "--no-tags", repository.AbsoluteUri, build.Commit], folder,
            "Récupération du dépôt", writer, progress, token);
        await RunAsync(git, ["checkout", "--detach", build.Commit], folder, "Sélection de la révision", writer, progress, token);
        foreach (var component in build.Files ?? [])
        {
            var destination = Files.Inside(folder, component.Path);
            if (!Regex.IsMatch(component.Sha256, @"\A[0-9a-fA-F]{64}\z"))
                throw new InvalidDataException("L’empreinte du composant de compilation est invalide.");
            if (await Files.Matches(destination, null, component.Sha256, token)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            await new Transfers(root, null).FetchFileAsync(component, destination, progress, token);
        }
        await RunAsync(cargo, build.CargoArgs, folder, "Compilation", writer, progress, token);
    }

    private static string FindTool(string name, string fallback)
    {
        if (File.Exists(fallback)) return fallback;
        var tool = Environment.GetEnvironmentVariable("PATH")?.Split(Path.PathSeparator)
            .Select(path => Path.Combine(path.Trim('"'), name)).FirstOrDefault(File.Exists);
        return tool ?? throw new IOException(name == "cargo.exe"
            ? "La compilation demande Rust/Cargo et les outils C++ de Visual Studio."
            : "La compilation demande Git pour Windows.");
    }

    private static async Task RunAsync(string tool, string[] args, string folder, string phase,
        StreamWriter log, IProgress<TransferProgress> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        progress.Report(new(phase));
        var start = new ProcessStartInfo(tool)
        {
            WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["CARGO_TERM_COLOR"] = "never";
        start.Environment.TryAdd("CARGO_BUILD_JOBS", Math.Clamp(Environment.ProcessorCount / 2, 2, 6).ToString());
        using var process = Process.Start(start) ?? throw new IOException($"Impossible de démarrer {tool}.");
        async Task ReadAsync(StreamReader reader)
        {
            while (await reader.ReadLineAsync() is { } raw)
            {
                lock (log) log.WriteLine(raw);
                var line = raw.Trim();
                if (line.Length > 0)
                    progress.Report(new($"{phase} · {line[..Math.Min(130, line.Length)]}"));
            }
        }
        var output = Task.WhenAll(ReadAsync(process.StandardOutput), ReadAsync(process.StandardError));
        try { await process.WaitForExitAsync(token); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            await output;
            throw;
        }
        await output;
        if (process.ExitCode != 0)
            throw new IOException($"{phase} interrompue (code {process.ExitCode}). Consulte le journal d’installation dans Réglages.");
    }
}
