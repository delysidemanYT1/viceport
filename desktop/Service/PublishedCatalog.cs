using System.Net.Http.Headers;
using System.Text.Json;
using PortCatalog;

internal sealed class PublishedCatalog(StateStore db, bool online, string? fixture)
{
    private const string Address = "https://raw.githubusercontent.com/delysidemanYT1/viceport/main/src/PortCatalog/Catalog/catalog.json";
    private const string CacheKey = "published-catalog-v1";
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(12),
        MaxResponseContentBufferSize = 2 * 1024 * 1024
    };

    private volatile PublicCatalogStatus status = new(null, null);
    public PublicCatalogStatus Status => status;

    public Catalog WithCache(Catalog bundled)
    {
        var cached = db.Get<PortCatalogSnapshot>(CacheKey);
        return cached is not null && IsValid(cached) && Compare(cached.Version, bundled.Version) > 0
            ? bundled with { Version = cached.Version, Ports = cached.Ports, Benchmarks = cached.Benchmarks }
            : bundled;
    }

    public async Task RefreshAsync(CancellationToken token)
    {
        if (!online && fixture is null) return;
        try
        {
            string json;
            if (fixture is not null)
                json = await File.ReadAllTextAsync(fixture, token);
            else
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, Address);
                request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
                using var response = await Http.SendAsync(request, token);
                response.EnsureSuccessStatusCode();
                json = await response.Content.ReadAsStringAsync(token);
            }

            var incoming = JsonSerializer.Deserialize<PortCatalogSnapshot>(json, Catalog.Json);
            if (incoming is null || !IsValid(incoming)) throw new InvalidDataException("Catalogue publié invalide ou incompatible.");
            var cached = db.Get<PortCatalogSnapshot>(CacheKey);
            if (cached is null || Compare(incoming.Version, cached.Version) > 0)
                db.Set(CacheKey, incoming);
            status = new(DateTimeOffset.UtcNow, null);
        }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is HttpRequestException or TaskCanceledException or JsonException or IOException)
        {
            status = status with { Error = "Catalogue GitHub indisponible. La dernière version disponible reste affichée." };
        }
    }

    private static int Compare(string left, string right) =>
        System.Version.TryParse(left, out var a) && System.Version.TryParse(right, out var b)
            ? a.CompareTo(b) : 0;

    private static bool IsValid(PortCatalogSnapshot snapshot) =>
        snapshot.Schema == 1 && System.Version.TryParse(snapshot.Version, out _) &&
        snapshot.Ports is { Length: > 0 } && snapshot.Benchmarks is not null &&
        snapshot.Ports.All(port => port is not null && !string.IsNullOrWhiteSpace(port.Id) &&
            !string.IsNullOrWhiteSpace(port.Name) && port.Gpus is not null && port.Options is not null &&
            port.KnownIssues is not null && port.Packages is not null &&
            port.Adapter is "coldfox" or "doubleghosty" or "belobug" or "trustno1" or "flamingo" or "fxceless" or "runtime" or "tracked" or "demo") &&
        snapshot.Ports.Select(port => port.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() == snapshot.Ports.Length;

    private sealed record PortCatalogSnapshot(int Schema, string Version, PortSpec[] Ports, Benchmark[] Benchmarks);
}

internal sealed record PublicCatalogStatus(DateTimeOffset? Checked, string? Error);
