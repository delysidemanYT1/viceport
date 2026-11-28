using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PortCatalog;

internal sealed class TorrentEngine(string? configured)
{
    private static readonly HttpClient RpcHttp = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(2) };
    public static string BundledLocation => Path.Combine(PortManager.DefaultRoot, "tools", "aria2c.exe");

    public async Task DownloadAsync(string source, string target, IProgress<TransferProgress> progress, CancellationToken token,
                                    bool fixture = false)
    {
        var runner = Resolve();
        Directory.CreateDirectory(target);
        var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        var endpoint = new Uri($"http://127.0.0.1:{port}/jsonrpc");
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        string? gid = null;
        var start = new ProcessStartInfo(runner)
        {
            WorkingDirectory = target, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true, RedirectStandardOutput = true
        };
        foreach (var arg in new[]
        {
            "--no-conf", "--continue=true", "--check-integrity=true", "--seed-time=0",
            "--auto-save-interval=1", "--file-allocation=none", "--summary-interval=0", "--allow-overwrite=false",
            "--auto-file-renaming=false", "--enable-rpc=true", "--rpc-listen-all=false", $"--rpc-listen-port={port}",
            $"--rpc-secret={secret}", "--rpc-save-upload-metadata=false", $"--stop-with-process={Environment.ProcessId}",
            "--bt-save-metadata=true", "--bt-load-saved-metadata=true", $"--dir={target}"
        })
            start.ArgumentList.Add(arg);
        if (fixture)
        {
            foreach (var arg in new[] { "--enable-dht=false", "--enable-dht6=false", "--enable-peer-exchange=false",
                                        "--max-overall-download-limit=1M" })
                start.ArgumentList.Add(arg);
        }
        using var process = Process.Start(start) ?? throw new IOException("Impossible de démarrer le moteur BitTorrent.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        var launch = Stopwatch.StartNew();
        var lastReply = TimeSpan.Zero;
        progress.Report(new("Démarrage du moteur BitTorrent"));
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (process.HasExited)
                    throw new IOException($"Moteur BitTorrent arrêté ({process.ExitCode}). {LastError(await stderr, await stdout)}");
                try
                {
                    if (await CallAsync(endpoint, secret, "getVersion", token) is not null) break;
                }
                catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or JsonException)
                {
                    if (launch.Elapsed > TimeSpan.FromSeconds(12))
                        throw new IOException("Impossible de joindre le moteur BitTorrent.", ex);
                }
                await Task.Delay(200, token);
            }
            var contents = Convert.ToBase64String(await File.ReadAllBytesAsync(source, token));
            var started = await CallAsync(endpoint, secret, "addTorrent", token, contents, Array.Empty<string>());
            gid = started?.GetString() ?? throw new IOException("Le moteur n’a pas accepté le fichier .torrent.");
            lastReply = launch.Elapsed;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (process.HasExited)
                    throw new IOException($"Moteur BitTorrent arrêté ({process.ExitCode}). {LastError(await stderr, await stdout)}");
                JsonElement? status = null;
                try
                {
                    status = await CallAsync(endpoint, secret, "tellStatus", token, gid, new[]
                    {
                        "status", "totalLength", "completedLength", "downloadSpeed", "uploadSpeed",
                        "connections", "numSeeders", "errorCode", "errorMessage", "verifiedLength", "verifyIntegrityPending"
                    });
                    lastReply = launch.Elapsed;
                }
                catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or JsonException)
                {
                    if (launch.Elapsed - lastReply > TimeSpan.FromSeconds(12))
                        throw new IOException("Le moteur BitTorrent ne répond plus. Vérifie le moteur puis reprends.", ex);
                }
                if (status is JsonElement result)
                {
                    var state = Field(result, "status");
                    var total = Number(result, "totalLength");
                    var down = Number(result, "downloadSpeed");
                    var received = Number(result, "completedLength");
                    var verified = Field(result, "verifiedLength");
                    var checking = verified is not null || Field(result, "verifyIntegrityPending") == "true";
                    var stage = checking ? "Vérification des pièces" : down == 0 ? "BitTorrent · Recherche de sources" : "BitTorrent · Réception";
                    progress.Report(new(stage, checking && verified is not null ? Number(result, "verifiedLength") : received,
                        total > 0 ? total : null, down, Number(result, "uploadSpeed"), (int)Number(result, "connections")));
                    if (state == "complete") return;
                    if (state is "error" or "removed")
                        throw new IOException($"BitTorrent · {Field(result, "errorMessage") ?? "transfert interrompu"} (code {Field(result, "errorCode") ?? "inconnu"}).");
                }
                await Task.Delay(450, token);
            }
        }
        finally
        {
            if (!process.HasExited)
            {
                using var stopping = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                try
                {
                    if (token.IsCancellationRequested && gid is not null)
                        await CallAsync(endpoint, secret, "forcePause", stopping.Token, gid);
                    await CallAsync(endpoint, secret, "shutdown", stopping.Token);
                }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException) { }
                try { await process.WaitForExitAsync(stopping.Token); }
                catch (OperationCanceledException)
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync();
                }
            }
        }
    }

    private string Resolve()
    {
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return configured;
        if (File.Exists(BundledLocation)) return BundledLocation;
        var installed = Environment.GetEnvironmentVariable("PATH")?.Split(Path.PathSeparator)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => Path.Combine(p.Trim('"'), "aria2c.exe")).FirstOrDefault(File.Exists);
        return installed ?? throw new IOException("Le moteur aria2c est introuvable. Sélectionne aria2c.exe dans Réglages.");
    }

    private static async Task<JsonElement?> CallAsync(Uri uri, string secret, string method, CancellationToken token, params object[] parameters)
    {
        object[] values = [$"token:{secret}", .. parameters];
        var json = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = "catalogue", method = "aria2." + method, @params = values });
        using var body = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await RpcHttp.PostAsync(uri, body, token);
        using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token), cancellationToken: token);
        if (document.RootElement.TryGetProperty("error", out var error))
            throw new IOException($"BitTorrent · {Field(error, "message") ?? "requête refusée"}");
        response.EnsureSuccessStatusCode();
        return document.RootElement.TryGetProperty("result", out var result) ? result.Clone() : null;
    }

    private static string? Field(JsonElement json, string key) =>
        json.TryGetProperty(key, out var element) && element.ValueKind == JsonValueKind.String ? element.GetString() : null;

    private static long Number(JsonElement result, string name) =>
        long.TryParse(Field(result, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : 0;

    private static string LastError(string stderr, string stdout)
    {
        var line = (stderr + "\n" + stdout).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .LastOrDefault(s => s.Contains("error", StringComparison.OrdinalIgnoreCase));
        return line ?? "Vérifie le fichier torrent et le dossier de destination.";
    }
}
