using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PortCatalog;

internal sealed class LiveCatalogFeed
{
    public const string Page = "https://vuyp.github.io/gta6-pc-race/";
    public const int IntervalMinutes = 15;
    private const string CacheKey = "live-catalog-v1";
    private const int MaximumSize = 2 * 1024 * 1024;
    private static readonly Uri Endpoint = new(Page + "src/data.json");
    private static readonly HttpClient Http = new(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All })
    {
        Timeout = TimeSpan.FromSeconds(12)
    };
    private static readonly Regex RepoPattern = new(@"\A[A-Za-z0-9][A-Za-z0-9-]{0,38}/[A-Za-z0-9_.-]{1,100}\z", RegexOptions.CultureInvariant);
    private static readonly Regex Nvidia = new(@"\b(?:RTX|GTX|GeForce)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Radeon = new(@"\b(?:RX|Radeon)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Intel = new(@"\bArc\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private readonly StateStore db;
    private readonly SemaphoreSlim refreshGate = new(1);
    private volatile CatalogFeedCache? cache;
    private volatile string? error;
    private volatile bool updating;

    public LiveCatalogFeed(StateStore db)
    {
        this.db = db;
        cache = db.Get<CatalogFeedCache>(CacheKey);
    }

    public string Revision(string localVersion) => localVersion + ":" + (cache?.Revision ?? "local");

    public object Status()
    {
        var current = cache;
        return new
        {
            source = Page, intervalMinutes = IntervalMinutes, updating, error, published = current?.Published,
            lastSuccess = current?.LastSuccess, entries = current?.Projects.Length ?? 0
        };
    }

    public PortSpec[] Merge(PortSpec[] local)
    {
        var current = cache;
        if (current is null) return local;
        var discovered = current.Projects.ToDictionary(project => project.Repo, StringComparer.OrdinalIgnoreCase);
        var list = new List<PortSpec>(local.Length + discovered.Count);
        foreach (var port in local)
        {
            var repo = port.Repository.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase)
                ? port.Repository["https://github.com/".Length..].TrimEnd('/') : "";
            if (discovered.Remove(repo, out var project))
            {
                var vendors = (port.Vendors ?? []).Concat(project.Report.Vendors).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                list.Add(port with { Tracker = project.Report, Vendors = vendors });
            }
            else list.Add(port);
        }
        foreach (var project in discovered.Values)
        {
            var id = "suivi-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(project.Repo.ToLowerInvariant())))[..20].ToLowerInvariant();
            list.Add(new(id, project.Name, project.Repo.Split('/')[0], "https://github.com/" + project.Repo, null,
                "tracked", "", "", "", project.Report.Vendors, "Windows · configuration détaillée dans le dépôt.", [], [], [],
                Description: "Projet Windows référencé par GTA VI PC Race.",
                Milestone: project.Report.Milestone, Vendors: project.Report.Vendors, Platform: "Xbox Series → Windows",
                InstallNote: "Le flux fournit le suivi du projet. Son parcours d’installation reste à valider.",
                Tracker: project.Report));
        }
        return list.ToArray();
    }

    public async Task RefreshAsync(CancellationToken token)
    {
        if (!await refreshGate.WaitAsync(0, token)) return;
        updating = true;
        try
        {
            var previous = cache;
            using var request = new HttpRequestMessage(HttpMethod.Get, Endpoint);
            request.Headers.UserAgent.ParseAdd("CatalogueVI/0.5");
            if (EntityTagHeaderValue.TryParse(previous?.ETag, out var tag)) request.Headers.IfNoneMatch.Add(tag);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.RequestMessage?.RequestUri != Endpoint)
                throw new InvalidDataException("Adresse du flux inattendue.");
            var now = DateTimeOffset.UtcNow;
            if (response.StatusCode == HttpStatusCode.NotModified && previous is not null)
                Save(previous with { LastSuccess = now });
            else
            {
                response.EnsureSuccessStatusCode();
                var projects = await ReadAsync(response.Content, timeout.Token);
                var next = Parse(projects, response.Headers.ETag?.ToString(), now);
                if (previous is not null && next.Published < previous.Published)
                    throw new InvalidDataException("Le relevé reçu est antérieur au dernier relevé enregistré.");
                Save(next);
            }
            error = null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException or InvalidDataException)
        {
            error = "Le flux est momentanément indisponible. Le catalogue reste consultable.";
        }
        finally
        {
            updating = false;
            refreshGate.Release();
        }
    }

    private void Save(CatalogFeedCache snapshot)
    {
        db.Set(CacheKey, snapshot);
        cache = snapshot;
    }

    private static async Task<byte[]> ReadAsync(HttpContent content, CancellationToken token)
    {
        if (content.Headers.ContentLength > MaximumSize) throw new InvalidDataException("Flux trop volumineux.");
        await using var stream = await content.ReadAsStreamAsync(token);
        using var buffer = new MemoryStream();
        var chunk = ArrayPool<byte>.Shared.Rent(32768);
        try
        {
            int read;
            while ((read = await stream.ReadAsync(chunk.AsMemory(), token)) != 0)
            {
                if (buffer.Length + read > MaximumSize) throw new InvalidDataException("Flux trop volumineux.");
                buffer.Write(chunk, 0, read);
            }
            return buffer.ToArray();
        }
        finally { ArrayPool<byte>.Shared.Return(chunk); }
    }

    internal static CatalogFeedCache Parse(byte[] bytes, string? tag, DateTimeOffset now)
    {
        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement;
        if (!DateTimeOffset.TryParse(Text(root, "checked"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var published) ||
            Child(root, "projects") is not { ValueKind: JsonValueKind.Array } array)
            throw new InvalidDataException("Le flux ne contient pas de relevé de projets.");
        Dictionary<string, FeedProject> rows = new(StringComparer.OrdinalIgnoreCase);
        foreach (var row in array.EnumerateArray())
        {
            var repo = Text(row, "repo");
            var tested = Child(row, "tested");
            if (repo is null || !RepoPattern.IsMatch(repo) || repo.Split('/')[1] is "." or ".." ||
                Child(row, "nolink").ValueKind == JsonValueKind.True ||
                !Strings(tested, "os").Contains("Windows", StringComparer.OrdinalIgnoreCase) ||
                !Integer(row, "stage", out var stage) || stage is < 0 or > 7)
                continue;
            var name = Text(row, "name")?.Trim();
            if (string.IsNullOrWhiteSpace(name) || name.Length > 96 || name.Any(char.IsControl)) continue;
            var updated = DateTimeOffset.TryParse(Text(row, "changed"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var changed)
                ? changed : published;
            var vendors = Strings(tested, "gpu").Select(v => v.ToUpperInvariant() switch
            {
                "NVIDIA" => "NVIDIA", "AMD" => "AMD", "INTEL" => "Intel", _ => null
            }).OfType<string>().Distinct().ToArray();
            var speed = Child(Child(row, "lanes"), "speed");
            var speedText = Text(speed, "text") ?? "";
            double? low = null, high = null;
            string? device = null;
            if (stage >= 6 && Number(speed, "low", out var l) && Number(speed, "high", out var h) &&
                l is > 0 and <= 300 && h >= l && h <= 300 &&
                !Regex.IsMatch(speedText, @"\b(menu|cutscenes? only|target|frame[ -]?gen(?:eration)?|generated fps|interpolated)\b",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            {
                low = l;
                high = h;
                var explicitVendors = new[] { (Nvidia, "NVIDIA"), (Radeon, "AMD"), (Intel, "Intel") }
                    .Where(pair => pair.Item1.IsMatch(speedText)).Select(pair => pair.Item2).ToArray();
                device = explicitVendors.Length == 1 ? explicitVendors[0] :
                    explicitVendors.Length == 0 && vendors.Length == 1 ? vendors[0] : null;
            }
            var milestone = stage switch
            {
                0 => "Recherche", 1 => "Chargement", 2 => "Démarrage", 3 => "Périphérique graphique",
                4 => "Premières images", 5 => "Image reconnaissable", 6 => "En jeu", _ => "Jouabilité rapportée"
            };
            var project = new FeedProject(repo, name, new(stage, milestone, updated, vendors, device, low, high));
            if (!rows.TryGetValue(repo, out var former) || updated >= former.Report.Updated) rows[repo] = project;
        }
        if (rows.Count == 0) throw new InvalidDataException("Aucun projet Windows exploitable dans le relevé.");
        var normalized = rows.Values.OrderBy(project => project.Repo, StringComparer.OrdinalIgnoreCase).ToArray();
        var revision = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(normalized, Catalog.Json)))[..16];
        return new(tag, published, now, revision, normalized);
    }

    private static JsonElement Child(JsonElement parent, string key) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(key, out var value) ? value : default;
    private static string? Text(JsonElement parent, string key) =>
        Child(parent, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    private static bool Number(JsonElement parent, string key, out double n)
    {
        n = 0;
        return Child(parent, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out n);
    }
    private static bool Integer(JsonElement parent, string key, out int n)
    {
        n = 0;
        return Child(parent, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out n);
    }
    private static IEnumerable<string> Strings(JsonElement parent, string key) =>
        Child(parent, key) is { ValueKind: JsonValueKind.Array } values
            ? values.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString()!)
            : [];
}

internal record CatalogFeedCache(string? ETag, DateTimeOffset Published, DateTimeOffset LastSuccess, string Revision, FeedProject[] Projects);
internal record FeedProject(string Repo, string Name, TrackerReport Report);
