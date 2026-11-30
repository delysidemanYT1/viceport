using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace PortCatalog;

internal sealed record GraphicsPreference(string? Upscaler = null, string? Frames = null);
internal sealed record GraphicsOption(string Value, string Label, string? Reason = null);
internal sealed record GraphicsView(string Gpu, GraphicsPreference Preference, GraphicsOption[] Upscalers,
    GraphicsOption[] FrameGeneration, bool Streamline, bool FidelityFx);

internal sealed class GraphicsProfiles(StateStore db, string root)
{
    private readonly ConsoleProfiles consoles = new(db);
    private static readonly string[] DlssFiles = ["sl.interposer.dll", "sl.dlss.dll", "nvngx_dlss.dll"];
    private static readonly string[] FrameFiles = ["sl.dlss_g.dll", "nvngx_dlssg.dll"];
    private const string FsrFile = "amd_fidelityfx_upscaler_dx12.dll";
    private const string FsrFramesFile = "amd_fidelityfx_framegeneration_dx12.dll";
    private readonly GraphicsHardware hardware = GraphicsHardware.Detect();

    private GraphicsPreference Read(PortSpec port) => db.Get<GraphicsPreference>("graphics:" + port.Id) ?? new();

    public GraphicsView Describe(PortSpec port, PortInstall install, GraphicsPreference? selection = null)
    {
        var engine = Engine(port, install);
        var preference = selection ?? Read(port);
        var streamline = Streamline(install);
        var fsr = FidelityFx(install);
        var needsPort = engine is null ? "Cette version du port ne prend pas en charge ce réglage dans VicePort." : null;
        var dlss = needsPort ?? (hardware.Rtx == 0 ? "Une NVIDIA GeForce RTX compatible est nécessaire." :
            streamline is null ? "Sélectionne le dossier Streamline contenant les DLL DLSS." : null);
        var fsrReason = engine != "vilocity" ? "FSR pour PC est configurable dans VicePort avec Vilocity." :
            !hardware.OtherGpu ? "Cette option de Vilocity nécessite un GPU AMD ou Intel détecté comme principal." :
            fsr is null ? "Sélectionne le dossier contenant le composant AMD FidelityFX." : null;
        var trustNeedsSeriesX = engine == "trust" && consoles.Selected(port, install) != "series-x";
        var dlssSelected = preference.Upscaler is { } mode && mode.StartsWith("dlss-", StringComparison.Ordinal)
            && (!trustNeedsSeriesX || mode != "dlss-dlaa");
        var fg = dlss ?? (hardware.Rtx < 40 ? "La génération DLSS nécessite une GeForce RTX 40 ou plus récente." :
            hardware.SchedulingOff ? "Active la planification GPU matérielle dans Windows, puis redémarre." :
            !Has(streamline, FrameFiles) ? "Les DLL DLSS Frame Generation sont absentes du dossier Streamline." :
            !dlssSelected ? "Sélectionne un mode DLSS ou DLAA dans Upscaling." : null);
        var mfg = fg ?? (engine == "vilocity" ? "Cette intégration Vilocity prend en charge le mode ×2." :
            hardware.Rtx < 50 ? "Le mode multi-images nécessite une GeForce RTX 50 ou plus récente." : null);
        var fsrFrames = fsrReason ?? (!Has(fsr, FsrFramesFile) ? "La DLL AMD Frame Generation est absente." :
            preference.Upscaler != "fsr" ? "Sélectionne AMD FSR dans Upscaling." : null);
        return new(hardware.Name, preference,
        [
            new("", "Profil du port"), new("native", "Upscaler du jeu", needsPort),
            new("dlss-dlaa", "NVIDIA DLAA · résolution native", dlss ?? (trustNeedsSeriesX ? "Sélectionne explicitement Series X pour utiliser le DLAA avec ce port." : null)),
            new("dlss-quality", "DLSS Qualité", dlss), new("dlss-balanced", "DLSS Équilibré", dlss),
            new("dlss-performance", "DLSS Performance", dlss),
            new("dlss-ultraperformance", "DLSS Ultra Performance", dlss ?? (engine == "foxhound" ? "Ce mode n’est pas proposé par Foxhound." : null)),
            new("fsr", "AMD FSR · upscaler PC", fsrReason)
        ],
        [
            new("", "Profil du port"), new("off", "Désactivée", needsPort), new("dlss-2", "DLSS ×2", fg),
            new("dlss-3", "DLSS ×3", mfg), new("dlss-4", "DLSS ×4", mfg), new("fsr-2", "AMD FSR ×2", fsrFrames)
        ], engine is not null && hardware.Rtx > 0, engine == "vilocity" && hardware.OtherGpu);
    }

    public void Set(PortSpec port, PortInstall install, string field, string? value)
    {
        var preference = Read(port);
        var view = Describe(port, install, preference);
        if (field == "upscaler")
        {
            Validate(view.Upscalers, value);
            preference = preference with { Upscaler = value };
            if (value is not null && preference.Frames is null)
                preference = preference with { Frames = "off" };
            if (value is null && preference.Frames is not ("off" or null) ||
                Describe(port, install, preference).FrameGeneration.Any(option => option.Value == preference.Frames && option.Reason is not null))
                preference = preference with { Frames = value is null ? null : "off" };
        }
        else if (field == "frames")
        {
            Validate(view.FrameGeneration, value);
            preference = preference with { Frames = value };
        }
        else throw new IOException("Réglage graphique inconnu.");
        db.Set("graphics:" + port.Id, preference);
    }

    public void SetComponent(string component, string folder)
    {
        var files = component switch
        {
            "streamline" => DlssFiles,
            "fidelityfx" => [FsrFile],
            _ => throw new IOException("Composant graphique inconnu.")
        };
        var full = Path.GetFullPath(folder);
        var found = new[] { full, Path.Combine(full, "bin", "x64") }.FirstOrDefault(path => Has(path, files));
        if (found is null) throw new IOException($"Choisis le dossier contenant {string.Join(", ", files)}.");
        db.Set("graphics-component:" + component, found);
    }

    public void Apply(PortSpec port, PortInstall install, ProcessStartInfo launch, string? consoleProfile = null)
    {
        var engine = Engine(port, install);
        var p = Read(port);
        if (engine is null || p is { Upscaler: null, Frames: null } && (engine != "trust" || consoleProfile is null)) return;
        var view = Describe(port, install, p);
        var up = Resolve(view.Upscalers, p.Upscaler, "native");
        var fg = Resolve(view.FrameGeneration, p.Frames, "off");
        var dlss = up?.StartsWith("dlss-", StringComparison.Ordinal) == true;
        if (up is not null && !dlss && fg?.StartsWith("dlss-", StringComparison.Ordinal) == true) fg = "off";
        if (up != "fsr" && fg == "fsr-2") fg = "off";
        var sl = Streamline(install);
        if (engine == "trust")
        {
            if (dlss && sl is not null) launch.Environment["VICTORY_STREAMLINE_DIR"] = sl;
            if (dlss) launch.Environment["VICTORY_ADAPTER"] = hardware.Name;
            ApplyTrustMenu(install, launch, up, fg, dlss, consoleProfile);
            return;
        }

        var prefix = engine == "vilocity" ? "VILOCITY_" : "VICTORY_";
        if (up is not null)
        {
            foreach (var key in new[] { "DLSS", "DLSS_MODE", "FSR_DLL" }) launch.Environment.Remove(prefix + key);
            if (dlss && sl is not null)
            {
                launch.Environment[prefix + "DLSS"] = "1";
                launch.Environment[prefix + "DLSS_MODE"] = up[5..];
                launch.Environment[prefix + "STREAMLINE_DIR"] = sl;
            }
            if (up == "fsr" && FidelityFx(install) is { } fsr)
                launch.Environment["VILOCITY_FSR_DLL"] = Path.Combine(fsr, FsrFile);
        }
        if (fg is not null || up == "native")
        {
            foreach (var key in new[] { "FRAMEGEN", "FRAMEGEN_FRAMES", "FSR_FRAMEGEN" }) launch.Environment.Remove(prefix + key);
            if (fg?.StartsWith("dlss-", StringComparison.Ordinal) == true)
            {
                launch.Environment[prefix + "FRAMEGEN"] = "1";
                if (fg != "dlss-2") launch.Environment[prefix + "FRAMEGEN_FRAMES"] = fg[5..];
            }
            if (fg == "fsr-2") launch.Environment["VILOCITY_FSR_FRAMEGEN"] = "1";
        }
    }

    private static void ApplyTrustMenu(PortInstall install, ProcessStartInfo launch, string? up, string? fg, bool dlss, string? consoleProfile)
    {
        launch.Environment.TryGetValue("VICTORY_HOME", out var home);
        if (string.IsNullOrWhiteSpace(home)) launch.Environment["VICTORY_HOME"] = home = install.Profile;
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["VICTORY_MENU_DLSS"] = dlss ? up![5..] : "off",
            ["VICTORY_MENU_S_RES"] = up switch
            {
                "dlss-balanced" => "626", "dlss-performance" => "540", "dlss-ultraperformance" => "360", _ => "720"
            }
        };
        if (up is null) values.Clear();
        if (consoleProfile is not null) values["VICTORY_MENU_CONSOLE"] = consoleProfile;
        if (fg is not null || up == "native")
        {
            values["VICTORY_MENU_FRAMEGEN"] = fg?.StartsWith("dlss-", StringComparison.Ordinal) == true ? fg[5..] : "0";
            values["VICTORY_MENU_FG_TYPE"] = "dlss";
        }
        Directory.CreateDirectory(home);
        var path = Path.Combine(home, "victory-settings.txt");
        var lines = File.Exists(path) ? File.ReadAllLines(path) : [];
        var desired = lines.Where(line => !values.ContainsKey(line.Split('=', 2)[0].Trim()))
            .Concat(values.Select(pair => $"{pair.Key}={pair.Value}")).ToArray();
        if (lines.SequenceEqual(desired)) return;
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllLines(temp, desired); File.Move(temp, path, overwrite: true); }
        finally { File.Delete(temp); }
    }

    private static string? Engine(PortSpec port, PortInstall install)
    {
        if (install.Runtime is not { } runtime || !Version.TryParse(install.Version.TrimStart('v'), out var version)) return null;
        return port.Id switch
        {
            "foxhound" when version >= new Version(0, 8, 1) && runtime.Args.FirstOrDefault() == "run" => "foxhound",
            "victory-nvidia" when ConsoleProfiles.UsesTrustMenu(port, install) => "trust",
            "vilocity" when version >= new Version(0, 2, 0) && runtime.Path == "vilocity-native.exe" => "vilocity",
            _ => null
        };
    }

    private string? Streamline(PortInstall install) => new[]
    {
        db.Get<string>("graphics-component:streamline"),
        install.Runtime?.Environment?.GetValueOrDefault("VICTORY_STREAMLINE_DIR"),
        Path.Combine(install.Profile, "nvidia-sdk", "Streamline", "bin", "x64"),
        Path.Combine(install.Root, "nvidia-sdk", "Streamline", "bin", "x64"),
        Path.Combine(root, "tools", "streamline"),
        Path.Combine(Local, "vilocity", "streamline"),
        Path.Combine(Local, "VIctory-NVIDIA-Ports", "Trustno1-Foxhound", "nvidia-sdk", "Streamline", "bin", "x64")
    }.FirstOrDefault(path => Has(path, DlssFiles));

    private string? FidelityFx(PortInstall install) => new[]
    {
        db.Get<string>("graphics-component:fidelityfx"), Path.Combine(install.Root, "fidelityfx"),
        Path.Combine(install.Profile, "fidelityfx"), Path.Combine(Local, "vilocity", "fidelityfx")
    }.FirstOrDefault(path => Has(path, FsrFile));

    private static string Local => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    private static bool Has(string? folder, params string[] files) =>
        !string.IsNullOrWhiteSpace(folder) && files.All(file => File.Exists(Path.Combine(folder, file)));

    private static string? Resolve(GraphicsOption[] options, string? value, string fallback) =>
        value is null || options.Any(option => option.Value == value && option.Reason is null) ? value : fallback;

    private static void Validate(GraphicsOption[] options, string? value)
    {
        var option = options.FirstOrDefault(option => option.Value == (value ?? ""));
        if (option is null || option.Reason is not null) throw new IOException(option?.Reason ?? "Option graphique inconnue.");
    }
}

internal sealed record GraphicsHardware(string Name, int Rtx, bool OtherGpu, bool SchedulingOff)
{
    internal static GraphicsHardware Detect()
    {
        using var display = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\VIDEO");
        const string prefix = @"\Registry\Machine\";
        var names = new List<string>();
        foreach (var key in display?.GetValueNames().Where(name => name.StartsWith(@"\Device\Video", StringComparison.OrdinalIgnoreCase)) ?? [])
        {
            if (display?.GetValue(key) is not string path || !path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                !path.EndsWith(@"\0000", StringComparison.Ordinal)) continue;
            using var adapter = Registry.LocalMachine.OpenSubKey(path[prefix.Length..]);
            if (adapter?.GetValue("DriverDesc") is string name) names.Add(name);
        }
        var nameFound = names.FirstOrDefault(name => Regex.IsMatch(name, @"\bGeForce RTX\b", RegexOptions.IgnoreCase)) ??
            names.FirstOrDefault(name => Regex.IsMatch(name, @"\b(Radeon|Intel|GeForce|NVIDIA)\b", RegexOptions.IgnoreCase));
        using var drivers = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\GraphicsDrivers");
        var scheduling = drivers?.GetValue("HwSchMode");
        return FromName(nameFound, scheduling is 1 || scheduling is not 2 && !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000));
    }

    internal static GraphicsHardware FromName(string? name, bool schedulingOff)
    {
        var match = Regex.Match(name ?? "", @"\bGeForce RTX\s+([2-9])\d{3}\b", RegexOptions.IgnoreCase);
        var rtx = match.Success ? (match.Groups[1].Value[0] - '0') * 10 : 0;
        return new(name ?? "GPU non identifié", rtx, Regex.IsMatch(name ?? "", @"\b(Radeon|Intel)\b", RegexOptions.IgnoreCase), schedulingOff);
    }
}
