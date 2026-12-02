using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PortCatalog;

internal sealed class ForkDiscovery(StateStore db)
{
    private const string CacheKey = "fork-discovery-v1";
    private const int IntervalHours = 6;
    private const int MaximumEntries = 100;
    private const string GitHub = "https://github.com/";
    private const string Search = "https://api.github.com/search/repositories?sort=updated&per_page=50&q=";
    private const string Query = "\"VIctory\" \"Xbox Series\" in:description language:Rust archived:false";
    private static readonly Regex RepoName = new(@"\A[A-Za-z0-9][A-Za-z0-9-]{0,38}/[A-Za-z0-9_.-]{1,100}\z", RegexOptions.CultureInvariant);
    private static readonly Regex WindowsRuntime = new(@"\b(?:windows|win64|d3d12|direct3d\s*12)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(12),
        MaxResponseContentBufferSize = 1024 * 1024
    };

    private readonly SemaphoreSlim gate = new(1);
    private volatile ForkCache? cache = db.Get<ForkCache>(CacheKey);
    private volatile string? error;
    private volatile bool updating;
    private DateTimeOffset retryAfter;

    public string Revision => cache?.Revision ?? "local";

    public object Status() => new
    {
        intervalHours = IntervalHours, updating, error, lastSuccess = cache?.LastSuccess,
        entries = cache?.Projects.Length ?? 0
    };

    public PortSpec[] Merge(PortSpec[] ports)
    {
        var current = cache;
        if (current is null) return ports;
        var known = ports.Select(port => port.Repository.TrimEnd('/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. ports, .. current.Projects
            .Where(project => known.Add(GitHub + project.Repo))
            .Select(project =>
            {
                var name = project.Repo.Split('/');
                var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(project.Repo.ToLowerInvariant())))[..20].ToLowerInvariant();
                return new PortSpec("suivi-" + id, name[1], name[0], GitHub + project.Repo, null,
                    "tracked", "", "", "", [], "Prérequis à vérifier dans le dépôt.", [], [], [],
                    Description: project.Description, Milestone: "À vérifier", Platform: "Xbox Series → Windows",
                    InstallNote: "Dépôt repéré sur GitHub. L’installation et les performances en jeu restent à vérifier.",
                    DiscoveredAt: project.PushedAt);
            })];
    }

    public async Task RefreshAsync(CancellationToken token, bool force = false)
    {
        if (!await gate.WaitAsync(0, token)) return;
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (retryAfter > now || (!force && cache is { } current && now - current.LastSuccess < TimeSpan.FromHours(IntervalHours)))
                return;
            updating = true;
            using var request = new HttpRequestMessage(HttpMethod.Get, Search + Uri.EscapeDataString(Query));
            request.Headers.UserAgent.ParseAdd("VicePort");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await Http.SendAsync(request, token);
            if (!response.IsSuccessStatusCode)
            {
                retryAfter = response.Headers.RetryAfter?.Date ?? now.Add(
                    response.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(15));
                response.EnsureSuccessStatusCode();
            }
            using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
            var projects = Parse(document.RootElement, now);
            // A search page can be incomplete. Keep previously seen projects until they age out.
            projects = projects.Concat(cache?.Projects ?? [])
                .DistinctBy(project => project.Repo, StringComparer.OrdinalIgnoreCase)
                .Where(project => project.PushedAt >= now.AddDays(-30))
                .OrderByDescending(project => project.PushedAt)
                .ThenBy(project => project.Repo, StringComparer.OrdinalIgnoreCase)
                .Take(MaximumEntries).ToArray();
            var revision = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(projects, Catalog.Json)))[..16];
            var snapshot = new ForkCache(now, revision, projects);
            db.Set(CacheKey, snapshot);
            cache = snapshot;
            error = null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException)
        {
            error = "Recherche GitHub indisponible. Les forks déjà repérés restent visibles.";
        }
        finally
        {
            updating = false;
            gate.Release();
        }
    }

    internal static DiscoveredFork[] Parse(JsonElement root, DateTimeOffset now)
    {
        if (Field(root, "items").ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("La recherche GitHub ne contient aucun inventaire.");
        var projects = new List<DiscoveredFork>();
        foreach (var item in Field(root, "items").EnumerateArray())
        {
            var repo = StringField(item, "full_name");
            var description = StringField(item, "description")?.Trim();
            if (repo is null || !RepoName.IsMatch(repo) || repo.Split('/')[1] is "." or ".." ||
                !string.Equals(StringField(item, "html_url"), GitHub + repo, StringComparison.OrdinalIgnoreCase) ||
                Field(item, "archived").ValueKind != JsonValueKind.False ||
                Field(item, "disabled").ValueKind != JsonValueKind.False ||
                description is null || description.Length > 350 || description.Any(char.IsControl) ||
                !description.Contains("VIctory", StringComparison.OrdinalIgnoreCase) ||
                !description.Contains("Xbox Series", StringComparison.OrdinalIgnoreCase) || !WindowsRuntime.IsMatch(description) ||
                Field(item, "created_at") is not { ValueKind: JsonValueKind.String } created || !created.TryGetDateTimeOffset(out var createdAt) ||
                Field(item, "pushed_at") is not { ValueKind: JsonValueKind.String } pushed || !pushed.TryGetDateTimeOffset(out var pushedAt) ||
                pushedAt < now.AddDays(-30) || pushedAt > now.AddMinutes(10) || pushedAt <= createdAt)
                continue;
            projects.Add(new(repo, description, pushedAt));
        }
        return projects.ToArray();
    }

    private static JsonElement Field(JsonElement parent, string key) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(key, out var value) ? value : default;

    private static string? StringField(JsonElement parent, string key) =>
        Field(parent, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
}

internal record ForkCache(DateTimeOffset LastSuccess, string Revision, DiscoveredFork[] Projects);
internal record DiscoveredFork(string Repo, string Description, DateTimeOffset PushedAt);
