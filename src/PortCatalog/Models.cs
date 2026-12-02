using System.IO;
using System.Text.Json;

namespace PortCatalog;

internal record Catalog(int Schema, string Version, BuildSpec Xbox, BuildSpec Demo, PortSpec[] Ports, Benchmark[] Benchmarks)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    public static Catalog Load(string directory, string? localRoot = null)
    {
        var catalog = JsonSerializer.Deserialize<Catalog>(File.ReadAllText(Path.Combine(directory, "catalog.json")), Json)
                      ?? throw new InvalidDataException("Le catalogue est vide.");
        if (catalog.Schema != 1) throw new InvalidDataException("Ce catalogue nécessite une version plus récente de l’application.");
        var overridePath = Path.Combine(localRoot ?? PortManager.DefaultRoot, "catalog.local.json");
        if (!File.Exists(overridePath)) return catalog;
        LocalBuildSources local;
        try
        {
            local = JsonSerializer.Deserialize<LocalBuildSources>(File.ReadAllText(overridePath), Json)
                    ?? throw new JsonException("Configuration vide.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Corrige ou déplace le fichier {overridePath}. {ex.Message}", ex);
        }
        var xbox = catalog.Xbox;
        return catalog with { Xbox = xbox with
        {
            DefaultPath = local.DefaultPath ?? xbox.DefaultPath,
            Data = local.Data ?? xbox.Data,
            Binary = local.Binary ?? xbox.Binary,
            LocalTorrent = local.LocalTorrent ?? xbox.LocalTorrent,
            LocalExecutable = local.LocalExecutable ?? xbox.LocalExecutable
        } };
    }
}

internal record LocalBuildSources(string? DefaultPath, SourceSpec? Data, SourceSpec? Binary,
                                  LocalTorrentSpec? LocalTorrent, string? LocalExecutable);
internal record BuildSpec(string Id, string? DefaultPath, string Executable, Inventory[] DataFiles, Inventory ExecutableFile,
                          SourceSpec? Data, SourceSpec? Binary, LocalTorrentSpec? LocalTorrent = null,
                          string? LocalExecutable = null);
internal record LocalTorrentSpec(string FileName, string RootName, long Bytes, string Sha256);
internal record Inventory(string Path, long Bytes, string? Sha256);
internal record SourceSpec(string Uri, string Format, long? Bytes, string? Sha256, string? Entry);
internal record PortSpec(string Id, string Name, string Author, string Repository, string? ReleaseRepo, string Adapter,
                         string LocalVersion, string LocalFolder, string LibraryMarker, string[] Gpus, string Prerequisites,
                         string[] Options, string[] KnownIssues, PortRelease[] Packages, string? Description = null,
                         string? Milestone = null, string[]? Vendors = null, string? Platform = null,
                         SourceBuild? SourceBuild = null, string? InstallNote = null, TrackerReport? Tracker = null,
                         string? FollowPackageAsset = null, DateTimeOffset? DiscoveredAt = null);
internal record TrackerReport(int Stage, string Milestone, DateTimeOffset Updated, string[] Vendors, string? SpeedVendor,
                              double? Low, double? High);
internal record RuntimeSpec(string Path, string[] Args, string? WorkingDirectory = null,
                            Dictionary<string, string>? Environment = null, string[]? RequiredFiles = null);
internal record SourceBuild(string Version, int Revision, string Commit, string[] CargoArgs, RuntimeSpec Runtime,
                            PreparedFile[]? Files = null);
internal record PreparedFile(string Path, string Uri, string Sha256);
internal record PortRelease(string Version, int Revision, SourceSpec Package, RuntimeSpec? Runtime = null);
internal record PortInstall(string Port, string Version, string Root, string Profile, bool Managed, int Revision,
                            RuntimeSpec? Runtime = null);
internal record PortChoice(string? Active = null, string? Previous = null, bool Pinned = false, bool AutoUpdate = false);
internal record RemoteVersion(string? Version, string? Commit, string Note, PortRelease? Package = null, DateTimeOffset? Checked = null);
internal record Benchmark(string Port, string Version, string Origin, string Reference, string Gpu, string Cpu, int? Ram,
                          string Scene, string Resolution, string Date, double? Fps, double? Low, double? Menu,
                          string? Water, string? Textures, string? Lighting, string? Characters, string? Notes, double? FpsMax = null,
                          bool? InGame = null)
{
    public bool OnThisPc => Gpu.Contains("5070 Ti", StringComparison.OrdinalIgnoreCase)
                            && Cpu.Contains("7800X3D", StringComparison.OrdinalIgnoreCase) && Ram == 32;
    public bool CompleteVisuals => new[] { Water, Textures, Lighting, Characters }.All(s => s is "Correct" or "Défaut" or "Défaut majeur");
    public int VisualDefects => new[] { Water, Textures, Lighting, Characters }.Sum(s => s switch { "Défaut majeur" => 2, "Défaut" => 1, _ => 0 });
}
internal record BuildCheck(bool DataReady, bool ExecutableReady, string Details)
{
    public bool Ready => DataReady && ExecutableReady;
    public string Status => Ready ? "Build Xbox vérifié" : DataReady ? "Données complètes · exécutable manquant ou invalide"
        : ExecutableReady ? "Exécutable vérifié · données incomplètes" : "Données incomplètes · exécutable manquant ou invalide";
}
internal record TransferProgress(string Stage, long Received = 0, long? Total = null, double BytesPerSecond = 0,
                                  double? UploadBytesPerSecond = null, int? Peers = null);
