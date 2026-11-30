using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;

namespace PortCatalog;

public partial class MainWindow : Window
{
    private readonly string root = PortManager.DefaultRoot;
    private Catalog catalog;
    private readonly StateStore db;
    private readonly PortManager ports;
    private readonly DispatcherTimer updates;
    private readonly Dictionary<string, Process> playing = [];
    private Benchmark[] importedBenchmarks;
    private PortSpec? selected;
    private string page = "Catalogue";
    private int ranking = 1;
    private string vendor = "Tous";
    private string query = "";
    private string? build;
    private BuildCheck? buildCheck;
    private TransferJob? pending;
    private CancellationTokenSource? transfer;
    private bool importingBuild;
    private bool checkingUpdates;
    private bool closeAfterTransfer;

    public MainWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) =>
        {
            var dark = 1;
            DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref dark, sizeof(int));
        };
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        if (Environment.GetEnvironmentVariable("PORTCATALOG_WINDOW_CHECK") == "1")
        {
            Width = 1024;
            Height = 576;
        }
        db = new(root);
        importedBenchmarks = db.Get<Benchmark[]>("benchmarks") ?? [];
        catalog = Catalog.Load(Path.Combine(AppContext.BaseDirectory, "Catalog"));
        ports = new(db, root, db.Get<string>("library") ?? PortManager.DefaultLibrary);
        pending = db.Get<TransferJob>("pending");
        updates = new DispatcherTimer { Interval = TimeSpan.FromMinutes(30) };
        updates.Tick += async (_, _) => await ScanAsync(false);
        Closing += (_, args) =>
        {
            if (transfer is null) return;
            closeAfterTransfer = true;
            args.Cancel = true;
            TransferButton.IsEnabled = false;
            TransferStatus.Text = "Enregistrement de la reprise…";
            transfer.Cancel();
        };
        Closed += (_, _) => updates.Stop();
        foreach (var port in catalog.Ports) ports.Detect(port);
        Render();
        if (pending is not null) ShowPending("Transfert en attente · Reprendre");
        Loaded += async (_, _) =>
        {
            var previous = db.Get<string>("build");
            var automatic = previous ?? catalog.Xbox.DefaultPath;
            if (Directory.Exists(automatic)) await ImportBuildAsync(automatic!);
            else UpdateBuildBar();
            updates.Start();
            await ScanAsync(false);
        };
    }

    private Transfers MakeTransfers() => new(root, db.Get<string>("aria2"));
    private void Status(string message) => StatusText.Text = message;
    private static bool Running(Process? process) => process is { HasExited: false };
    private bool IsPlaying(PortSpec port) => playing.TryGetValue(port.Id, out var process) && Running(process);
    private Brush Color(string key) => (Brush)FindResource(key);

    private void Navigate(object sender, RoutedEventArgs e)
    {
        page = (string)((Button)sender).Tag;
        selected = null;
        Render();
    }

    private void Render()
    {
        foreach (var nav in new[] { CatalogNav, InstallsNav, SettingsNav })
        {
            var current = (string)nav.Tag == page;
            nav.Background = current ? Color("AccentSurface") : Brushes.Transparent;
            nav.Foreground = current ? Color("Accent") : Foreground;
            nav.FontWeight = current ? FontWeights.SemiBold : FontWeights.Normal;
            AutomationProperties.SetItemStatus(nav, current ? "Page active" : "");
        }

        PageBody.Children.Clear();
        if (page == "Réglages") RenderSettings();
        else RenderPorts();
        RenderDetails();
        UpdateBuildBar();
    }

    private void RenderPorts()
    {
        var catalogue = page == "Catalogue";
        PageBody.Children.Add(Text(catalogue ? "Catalogue des ports" : "Installations", 28, true, below: 2));
        var subtitle = catalogue ? "Ports et projets Xbox Series pour Windows" : "Versions et profils enregistrés sur ce PC";
        PageBody.Children.Add(Text(subtitle, 13, muted: true, below: 14));

        var list = new StackPanel();
        var count = Text("", 12, muted: true, above: 8, below: 7);
        if (catalogue)
        {
            var filters = new Grid();
            filters.ColumnDefinitions.Add(new());
            filters.ColumnDefinitions.Add(new() { Width = new GridLength(108) });
            filters.ColumnDefinitions.Add(new() { Width = new GridLength(158) });
            var box = new TextBox { Text = query, ToolTip = "Recherche par nom, auteur ou carte graphique", Margin = new(0, 0, 7, 0) };
            AutomationProperties.SetName(box, "Rechercher un port");
            var search = new Grid();
            search.Children.Add(box);
            var hint = Text("Rechercher un port…", 13, muted: true);
            hint.Margin = new(10, 0, 0, 0);
            hint.IsHitTestVisible = false;
            search.Children.Add(hint);
            filters.Children.Add(search);
            var vendors = new ComboBox
            {
                ItemsSource = new[] { "Tous", "NVIDIA", "AMD", "Intel" },
                SelectedItem = vendor, Margin = new(0, 0, 7, 0)
            };
            AutomationProperties.SetName(vendors, "Filtrer par GPU");
            Grid.SetColumn(vendors, 1);
            filters.Children.Add(vendors);
            var sort = new ComboBox
            {
                ItemsSource = new[] { "Meilleur pour mon PC", "FPS en jeu", "Qualité du rendu", "Avancement" },
                SelectedIndex = ranking
            };
            AutomationProperties.SetName(sort, "Trier les ports");
            Grid.SetColumn(sort, 2);
            filters.Children.Add(sort);
            PageBody.Children.Add(filters);
            PageBody.Children.Add(count);
            box.TextChanged += (_, _) => { query = box.Text; Populate(); };
            vendors.SelectionChanged += (_, _) => { vendor = (string?)vendors.SelectedItem ?? "Tous"; Populate(); };
            sort.SelectionChanged += (_, _) => { ranking = Math.Max(0, sort.SelectedIndex); Populate(); };
            void Populate()
            {
                var results = SortPorts().Where(p => (vendor == "Tous" || Vendors(p).Contains(vendor))
                    && (query.Length == 0 || Searchable(p).Contains(query.Trim(), StringComparison.CurrentCultureIgnoreCase))).ToArray();
                hint.Visibility = query.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                count.Text = $"{results.Length} projet(s)  ·  " + (ranking switch
                {
                    0 => "Mesures sur ton matériel",
                    2 => "Eau, textures, éclairage et personnages",
                    3 => "Dernier jalon documenté",
                    _ => "Images rendues en jeu · Scènes et réglages variables"
                });
                PopulatePortList(list, results);
            }
            Populate();
        }
        else
        {
            PopulatePortList(list, catalog.Ports.Where(p => ports.Installed(p).Length > 0).ToArray());
        }
        PageBody.Children.Add(list);
    }

    private void PopulatePortList(StackPanel panel, PortSpec[] results)
    {
        panel.Children.Clear();
        if (results.Length == 0)
        {
            panel.Children.Add(Text(page == "Catalogue" ? "Aucun projet pour ce filtre." : "Aucune installation enregistrée.", muted: true));
            return;
        }
        var header = PortColumns();
        header.Margin = new(10, 4, 10, 7);
        AddColumn(header, Text("PROJET", 10, true, muted: true), 0);
        AddColumn(header, Text("GPU", 10, true, muted: true), 1);
        AddColumn(header, Text(ranking == 2 ? "RENDU" : "FPS EN JEU", 10, true, muted: true), 2);
        panel.Children.Add(header);
        foreach (var port in results) panel.Children.Add(PortRow(port));
    }

    private static Grid PortColumns()
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new());
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(77) });
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(93) });
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(73) });
        return grid;
    }

    private static void AddColumn(Grid grid, UIElement item, int column)
    {
        Grid.SetColumn(item, column);
        grid.Children.Add(item);
    }

    private static string Searchable(PortSpec p) => $"{p.Name} {p.Author} {string.Join(" ", p.Gpus)} {string.Join(" ", Vendors(p))} {p.Milestone}";
    private static string[] Vendors(PortSpec port) => port.Vendors ?? port.Gpus.Select(Vendor).OfType<string>().Distinct().ToArray();
    private static string? Vendor(string gpu)
    {
        if (gpu.Contains("RTX", StringComparison.OrdinalIgnoreCase) || gpu.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)) return "NVIDIA";
        if (gpu.Contains("Radeon", StringComparison.OrdinalIgnoreCase) || gpu.Contains("RX ", StringComparison.OrdinalIgnoreCase) || gpu.Contains("AMD", StringComparison.OrdinalIgnoreCase)) return "AMD";
        if (gpu.Contains("Arc", StringComparison.OrdinalIgnoreCase) || gpu.Contains("Intel", StringComparison.OrdinalIgnoreCase)) return "Intel";
        return null;
    }

    private IEnumerable<PortSpec> SortPorts() => ranking switch
    {
        2 => catalog.Ports.OrderBy(p => Best(p, visuals: true)?.VisualDefects ?? int.MaxValue)
                          .ThenByDescending(p => Best(p, visuals: true)?.OnThisPc ?? false),
        1 => catalog.Ports.OrderByDescending(p => Speed(Best(p)))
                          .ThenByDescending(p => Best(p)?.Low ?? -1),
        3 => catalog.Ports.OrderByDescending(p => p.Milestone switch { "Jouabilité rapportée" => 6, "Scène 3D" => 5,
                          "Cinématiques" => 4, "Menus" => 3, "Démarrage" => 2, "Recherche" => 1, _ => 0 })
                          .ThenByDescending(p => Speed(Best(p))),
        _ => catalog.Ports.OrderByDescending(p => Best(p, samePc: true)?.Low ?? -1)
                          .ThenByDescending(p => Speed(Best(p, samePc: true)))
    };

    private static double Speed(Benchmark? b) => b?.Fps ?? (b?.FpsMax is not null && b.Low is not null ? (b.Low.Value + b.FpsMax.Value) / 2 : b?.Low) ?? -1;

    private IEnumerable<Benchmark> Measures(PortSpec port) => catalog.Benchmarks
        .Concat(importedBenchmarks).Where(b => b.Port == port.Id)
        .OrderByDescending(b => b.Date, StringComparer.Ordinal);

    private Benchmark? Best(PortSpec port, bool visuals = false, bool samePc = false)
    {
        var active = ports.Active(port)?.Version;
        return Measures(port).Where(b => (vendor == "Tous" || Vendor(b.Gpu) == vendor)
                                        && (!samePc || (b.OnThisPc && (active is null || b.Version == active))))
            .OrderByDescending(b => vendor == "Tous" && b.Version == active)
            .FirstOrDefault(b => visuals ? b.CompleteVisuals : b.InGame != false && (b.Fps is not null || b.FpsMax is not null || b.Low is not null));
    }

    private FrameworkElement PortRow(PortSpec port)
    {
        var active = ports.Active(port);
        var offer = ports.Candidate(port);
        var m = Best(port, ranking == 2, ranking == 0);
        var measurement = ranking == 2 ? (m == null ? "—" : $"{m.VisualDefects} défauts") : ShortFps(m);
        var actionName = port.Adapter == "tracked" ? "Détails" : offer != null && active != null ? "MàJ" : active != null ? "Jouer" : "Installer";
        var row = PortColumns();
        row.Margin = new(9, 3, 9, 3);
        var main = Button(actionName, async () =>
        {
            if (port.Adapter == "tracked") SelectPort(port);
            else await PrimaryActionAsync(port);
        }, primary: actionName == "Jouer");
        main.HorizontalAlignment = HorizontalAlignment.Stretch;
        main.Margin = new(6, 0, 0, 0);
        main.Padding = new(5);
        main.Content = IsPlaying(port) && offer == null ? "En cours" : actionName;
        main.IsEnabled = !IsPlaying(port) || offer != null;
        AutomationProperties.SetName(main, $"{actionName} · {port.Name}");
        AddColumn(row, main, 3);

        var info = new StackPanel();
        var name = Text(port.Name, 14, true);
        name.TextWrapping = TextWrapping.NoWrap;
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        info.Children.Add(name);
        var version = active?.Version ?? offer?.Version;
        var meta = Text(version == null ? $"{port.Author} · {port.Milestone ?? "Suivi"}"
            : $"{version} · {port.Milestone ?? "Installé"}", 11, muted: true);
        meta.TextWrapping = TextWrapping.NoWrap;
        meta.TextTrimming = TextTrimming.CharacterEllipsis;
        info.Children.Add(meta);
        var details = Button(info, () => SelectPort(port));
        details.ToolTip = port.Name;
        details.HorizontalAlignment = HorizontalAlignment.Stretch;
        details.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        details.Background = Brushes.Transparent;
        details.BorderBrush = Brushes.Transparent;
        details.Padding = new(2, 3, 6, 3);
        AutomationProperties.SetName(details, $"Fiche · {port.Name}");
        AddColumn(row, details, 0);

        var makers = Vendors(port);
        var badgeText = makers.Length == 0 ? "—" : makers.Length == 1 ? makers[0] : "Multi-GPU";
        var badge = new Border
        {
            Child = Text(badgeText, 10, true), Padding = new(5, 3, 5, 3), CornerRadius = new(4),
            Background = Color("Hover"), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
            ToolTip = makers.Length > 0 ? string.Join(" · ", makers) : "GPU non renseigné"
        };
        AddColumn(row, badge, 1);
        var fps = Text(measurement, 13, m != null, muted: m == null);
        fps.ToolTip = m == null ? "Aucune mesure comparable pour ce filtre" : $"{FpsText(m)} · {m.Origin} · {m.Gpu} · {m.Version}";
        if (m is not null && ranking != 2)
        {
            var infoFps = new StackPanel { VerticalAlignment = VerticalAlignment.Center, ToolTip = fps.ToolTip };
            infoFps.Children.Add(fps);
            var footnote = m.Origin.StartsWith("Test local", StringComparison.Ordinal)
                ? m.Low is not null && m.FpsMax == null ? $"Bas : {m.Low:0.#}" : "Essai local"
                : "Rapport externe";
            infoFps.Children.Add(Text(footnote, 10, muted: true));
            AddColumn(row, infoFps, 2);
        }
        else AddColumn(row, fps, 2);
        return new Border
        {
            Background = selected?.Id == port.Id ? Color("AccentSurface") : Color("Surface"),
            BorderBrush = Color("Line"), BorderThickness = new(1, 1, 1, 1), CornerRadius = new(6),
            Margin = new(0, 0, 0, 4), Child = row
        };
    }

    private void SelectPort(PortSpec port)
    {
        selected = port;
        Render();
        SideScroll.ScrollToTop();
        (SideBody.Children[0] as DockPanel)?.Children.OfType<Button>().First().Focus();
    }

    private static string ShortFps(Benchmark? m) => m switch
    {
        { Fps: { } fps } => $"{fps:0.#} FPS",
        { Low: { } min, FpsMax: { } max } => $"{min:0.#}–{max:0.#} FPS",
        _ => "—"
    };

    private static string FpsText(Benchmark? m)
    {
        if (m is null) return "FPS en jeu non mesurés";
        if (m.FpsMax is { } max && m.Low is { } min) return $"{min:0.#}–{max:0.#} FPS en jeu";
        if (m.Fps is { } fps) return m.Low is { } low ? $"{fps:0.#} FPS · chute à {low:0.#}" : $"{fps:0.#} FPS en jeu";
        return m.Low is { } only ? $"Chute à {only:0.#} FPS" : "FPS en jeu non mesurés";
    }

    private void RenderDetails()
    {
        SideBody.Children.Clear();
        DetailColumn.Width = new GridLength(selected == null ? 0 : 316);
        SidePanel.Visibility = selected == null ? Visibility.Collapsed : Visibility.Visible;
        if (selected is not { } port) return;
        var active = ports.Active(port);
        var choice = ports.Choice(port);
        var caption = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var close = Button("×", () => { selected = null; Render(); CatalogNav.Focus(); });
        close.Padding = new Thickness(8, 1, 8, 1);
        AutomationProperties.SetName(close, "Fermer les détails");
        DockPanel.SetDock(close, Dock.Right);
        caption.Children.Add(close);
        caption.Children.Add(Text(port.Name, 17, true));
        SideBody.Children.Add(caption);
        Add(SideBody, active is not null ? $"{port.Author} · {active.Version}"
            : $"{port.Author} · {port.Platform ?? "Xbox Series → Windows"}", muted: true);
        if (port.Milestone is not null) Add(SideBody, port.Milestone, heading: true, above: 9);
        if (port.Description is not null) Add(SideBody, port.Description, muted: true, above: 4);
        if (!string.IsNullOrWhiteSpace(port.Repository))
            SideBody.Children.Add(Button("Ouvrir le dépôt", () => OpenLink(port.Repository), above: 8));
        Add(SideBody, port.Adapter == "tracked" ? "Disponibilité" : "Versions", heading: true, above: 14);
        if (ports.Remote(port) is { } remote)
        {
            var remoteText = remote.Version ?? (remote.Commit is { Length: >= 7 } ? remote.Commit[..7] : remote.Commit);
            Add(SideBody, $"{remote.Note} {remoteText}", muted: true);
        }
        else if (port.ReleaseRepo is null && port.Adapter != "tracked")
            Add(SideBody, "Dépôt d’origine indisponible. La version locale reste accessible.", muted: true);
        if (port.Adapter == "tracked")
            Add(SideBody, "Fiche de suivi. Lancement depuis le catalogue à vérifier.", muted: true);
        else if (port.Packages.Length == 0)
            Add(SideBody, "Installation manuelle disponible. Aucun paquet en un clic vérifié.", muted: true);
        if (port.Adapter != "tracked")
            SideBody.Children.Add(Button("Importer une version…", () => ImportPort(port), above: 7));
        var available = ports.Installed(port).Where(i => PortManager.IsUsable(port, i)).ToArray();
        if (available.Length > 0)
        {
            if (active != null && ports.Candidate(port) != null && !IsPlaying(port))
                SideBody.Children.Add(Button($"Jouer avec {active.Version}", async () => await PlayAsync(port), above: 7));
            var versions = new ComboBox
            {
                ItemsSource = available.Select(i => i.Version).ToArray(), SelectedItem = active?.Version,
                Margin = new Thickness(0, 7, 0, 0)
            };
            AutomationProperties.SetName(versions, "Version active");
            versions.SelectionChanged += (_, _) =>
            {
                if (versions.SelectedItem is string v) Try(() => { ports.Activate(port, v); Render(); });
            };
            SideBody.Children.Add(versions);
            if (choice.Previous is not null && available.Any(i => i.Version == choice.Previous))
                SideBody.Children.Add(Button($"Revenir à {choice.Previous}", () => Try(() => { ports.Rollback(port); Render(); }), above: 7));
            SideBody.Children.Add(CheckBox("Épingler la version active", choice.Pinned,
                value => Try(() => { ports.SetPinned(port, value); Dispatcher.BeginInvoke(Render); })));
            SideBody.Children.Add(CheckBox("Installer automatiquement les mises à jour", choice.AutoUpdate,
                value => { ports.SetAuto(port, value); if (value) _ = ScanAsync(false); }));
            SideBody.Children.Add(Button("Copier une sauvegarde…", async () => await CopySaveAsync(port), above: 8));
        }
        Add(SideBody, "Profil du port", heading: true, above: 14);
        Add(SideBody, port.Gpus.Length == 0 ? "GPU des essais non renseigné" : $"GPU documentés · {string.Join(", ", port.Gpus)}", muted: true);
        Add(SideBody, port.Prerequisites, muted: true, above: 4);
        Add(SideBody, string.Join(" · ", port.Options), muted: true, above: 4);
        var resolution = new ComboBox
        {
            ItemsSource = new[] { "Résolution du profil", "1280x720", "1600x900", "1920x1080" },
            Margin = new Thickness(0, 7, 0, 0)
        };
        resolution.SelectedItem = ports.Output(port) ?? "Résolution du profil";
        AutomationProperties.SetName(resolution, "Résolution de sortie");
        resolution.SelectionChanged += (_, _) => Try(() =>
        {
            ports.SetOutput(port, resolution.SelectedIndex == 0 ? null : (string)resolution.SelectedItem);
            Status("Résolution enregistrée pour le prochain lancement.");
        });
        if (active is not null) SideBody.Children.Add(resolution);
        Add(SideBody, "Bugs connus", heading: true, above: 14);
        if (port.KnownIssues.Length == 0) Add(SideBody, "Aucun bilan de rendu documenté.", muted: true);
        foreach (var bug in port.KnownIssues) Add(SideBody, "• " + bug, muted: true, above: 2);
        Add(SideBody, "Mesures en jeu", heading: true, above: 14);
        var measures = Measures(port).ToArray();
        if (measures.Length == 0) Add(SideBody, "Aucune mesure enregistrée.", muted: true);
        foreach (var b in measures)
        {
            Add(SideBody, b.InGame == false ? $"{b.Fps:0.#} FPS · cinématique" : FpsText(b), heading: true, above: 9);
            Add(SideBody, $"{b.Origin} · {b.Date} · version {b.Version}\n{b.Gpu} · {b.Cpu} · {b.Ram?.ToString() ?? "RAM non indiquée"}{(b.Ram is null ? "" : " Go")}\n{b.Scene} · {b.Resolution}\n{b.Reference}", muted: true);
            if (Uri.TryCreate(b.Reference, UriKind.Absolute, out var source) && source.Scheme == Uri.UriSchemeHttps)
                SideBody.Children.Add(Button("Ouvrir le rapport", () => OpenLink(b.Reference), above: 4));
            if (b.Menu is not null) Add(SideBody, $"Menu · {b.Menu:0.#} FPS", muted: true);
            Add(SideBody, $"Eau · {b.Water ?? "Non évaluée"}\nTextures · {b.Textures ?? "Non évaluées"}\nÉclairage · {b.Lighting ?? "Non évalué"}\nPersonnages · {b.Characters ?? "Non évalués"}", muted: true);
            if (!string.IsNullOrWhiteSpace(b.Notes)) Add(SideBody, b.Notes, muted: true);
        }
    }

    private void RenderSettings()
    {
        PageBody.Children.Add(Text("Réglages", 23, true, below: 11));
        Add(PageBody, "Catalogue et mises à jour", heading: true);
        Add(PageBody, $"Catalogue {catalog.Version} · Vérification au démarrage et toutes les 30 minutes.", muted: true);
        PageBody.Children.Add(Button("Rechercher les mises à jour", async () => await ScanAsync(true), above: 7));
        PageBody.Children.Add(Button("Ouvrir le dossier du catalogue", () => OpenFolder(Path.Combine(AppContext.BaseDirectory, "Catalog")), above: 6));
        Add(PageBody, "Transferts", heading: true, above: 15);
        if (catalog.Xbox.LocalTorrent is { } torrent)
        {
            var file = TorrentPath();
            Add(PageBody, $"Torrent du build · {DiskSize(torrent.Bytes)} · {(File.Exists(file) ? Path.GetFileName(file) : "Fichier à sélectionner")}", muted: true);
            PageBody.Children.Add(Button("Sélectionner le fichier .torrent…", () =>
            {
                var dialog = new OpenFileDialog { Filter = "Fichier BitTorrent|*.torrent", CheckFileExists = true };
                if (dialog.ShowDialog(this) == true) Try(() => { db.Set("torrentPath", dialog.FileName); Render(); });
            }, above: 6));
            Add(PageBody, $"Destination · {TorrentDestination()}", muted: true, above: 8);
            PageBody.Children.Add(Button("Choisir le dossier de téléchargement…", () => Try(() => ChooseTorrentDestination()), above: 5));
            var binary = ExecutableSource();
            Add(PageBody, binary == null ? "Exécutable Xbox · Sélectionne un fichier ou configure une source HTTPS." : $"Exécutable Xbox · {binary}", muted: true, above: 8);
            PageBody.Children.Add(Button("Sélectionner l’exécutable Xbox…", () =>
            {
                var dialog = new OpenFileDialog { Filter = "Exécutable Xbox|*.exe", CheckFileExists = true };
                if (dialog.ShowDialog(this) == true) Try(() => { db.Set("torrentExecutable", dialog.FileName); Render(); });
            }, above: 5));
        }
        var aria = db.Get<string>("aria2");
        Add(PageBody, aria is null ? (File.Exists(TorrentEngine.BundledLocation) ? "Moteur BitTorrent · aria2 installé sur ce PC"
            : "Moteur BitTorrent · sélectionne aria2c.exe ou ajoute-le au PATH.") : $"Moteur BitTorrent · {aria}", muted: true, above: 8);
        PageBody.Children.Add(Button("Sélectionner aria2c.exe…", () =>
        {
            var dialog = new OpenFileDialog { Filter = "aria2c.exe|aria2c.exe", CheckFileExists = true };
            if (dialog.ShowDialog(this) == true) Try(() => { db.Set("aria2", dialog.FileName); Render(); });
        }, above: 6));
        var demo = Button("Tester un transfert de démonstration", async () => await RunTransferAsync(new("demo")), above: 6);
        demo.IsEnabled = pending is null;
        PageBody.Children.Add(demo);
        if (pending is not null && transfer is null)
            PageBody.Children.Add(Button("Abandonner le transfert en attente", () => Try(() =>
            {
                db.Set<TransferJob?>("pending", null);
                pending = null;
                TransferBar.Visibility = Visibility.Collapsed;
                Status("Transfert retiré. Les fichiers temporaires permettent une reprise ultérieure.");
                Render();
            }), above: 6));
        Add(PageBody, "Mesures", heading: true, above: 15);
        Add(PageBody, "Importe un fichier JSON de mesures locales ou de rapports externes.", muted: true);
        PageBody.Children.Add(Button("Importer des mesures…", ImportMeasures, above: 7));
        PageBody.Children.Add(Button("Voir le modèle de mesures", () =>
            Try(() => Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Catalog", "exemple-mesures.json"))
                { UseShellExecute = true })), above: 6));
        Add(PageBody, "Fichiers locaux", heading: true, above: 15);
        Add(PageBody, portsLibraryText(), muted: true);
        PageBody.Children.Add(Button("Ouvrir l’état et les journaux", () => OpenFolder(root), above: 7));
        var verification = Path.Combine(AppContext.BaseDirectory, "VERIFICATION.txt");
        if (File.Exists(verification))
            PageBody.Children.Add(Button("Voir les vérifications de cette version", () =>
                Process.Start(new ProcessStartInfo(verification) { UseShellExecute = true }), above: 6));
    }

    private string portsLibraryText() => db.Get<string>("library") ?? PortManager.DefaultLibrary;

    private void ImportMeasures()
    {
        Try(() =>
        {
            var dialog = new OpenFileDialog { Filter = "Mesures JSON|*.json", CheckFileExists = true };
            if (dialog.ShowDialog(this) != true) return;
            var incoming = JsonSerializer.Deserialize<Benchmark[]>(File.ReadAllText(dialog.FileName), Catalog.Json) ?? [];
            if (incoming.Length == 0 || incoming.Any(b => b is null || !ValidBenchmark(b)))
                throw new InvalidDataException("Vérifie le format. Indique le port, la version, la provenance, le matériel, la scène, la résolution et la date, avec au moins une mesure ou observation.");
            importedBenchmarks = importedBenchmarks.Concat(incoming).Distinct().ToArray();
            db.Set("benchmarks", importedBenchmarks);
            Status($"{incoming.Length} mesure(s) lue(s). Le catalogue a été reclassé.");
            Render();
        });
    }

    internal bool ValidBenchmark(Benchmark b) => catalog.Ports.Any(p => p.Id == b.Port)
        && new[] { b.Version, b.Reference, b.Gpu, b.Cpu, b.Scene, b.Resolution }.All(s => !string.IsNullOrWhiteSpace(s))
        && b.Origin is "Test local" or "Rapport externe"
        && DateOnly.TryParseExact(b.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
        && b.Ram is null or > 0
        && new[] { b.Fps, b.FpsMax, b.Low, b.Menu }.All(v => v is null or (> 0 and <= 10000))
        && (b.FpsMax == null || (b.Low is { } floor && floor <= b.FpsMax))
        && (b.Fps == null || b.Low == null || b.Low <= b.Fps)
        && (b.Fps is not null || b.Low is not null || new[] { b.Water, b.Textures, b.Lighting, b.Characters }.Any(s => !string.IsNullOrWhiteSpace(s)));

    private async void ChooseBuild(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Sélectionne le dossier du build Xbox", InitialDirectory = build ?? catalog.Xbox.DefaultPath ?? "" };
        if (dialog.ShowDialog(this) == true) await ImportBuildAsync(dialog.FolderName);
    }

    private async Task ImportBuildAsync(string path)
    {
        if (importingBuild) return;
        importingBuild = true;
        var priorBuild = build;
        var priorCheck = buildCheck;
        buildCheck = null;
        build = path;
        UpdateBuildBar();
        try
        {
            var check = await Transfers.CheckBuildAsync(catalog.Xbox, path);
            buildCheck = check;
            if (check.Ready) db.Set("build", path);
            else if (priorCheck?.Ready == true)
            {
                build = priorBuild;
                buildCheck = priorCheck;
            }
            Status(check.Ready ? check.Details : $"{check.Status}. {check.Details}");
        }
        catch (Exception ex)
        {
            build = priorBuild;
            buildCheck = priorCheck;
            Status($"Impossible de contrôler le dossier. Choisis un dossier accessible. {ex.Message}");
        }
        finally { importingBuild = false; UpdateBuildBar(); }
    }

    private void UpdateBuildBar()
    {
        BuildTitle.Text = importingBuild ? "Vérification du build Xbox…" : buildCheck?.Status ?? "Sélectionne le build Xbox";
        BuildPath.Text = build ?? "Aucun dossier importé";
        BuildPath.ToolTip = build;
        BrowseBuild.IsEnabled = !importingBuild && transfer == null;
        InstallExecutable.IsEnabled = !importingBuild && pending == null && transfer == null;
        InstallExecutable.Content = catalog.Xbox.Binary is not null && ExecutableSource() is null ? "Télécharger l’exécutable" : "Installer l’exécutable";
        InstallExecutable.ToolTip = "Vérifie et dépose l’exécutable Xbox dans le dossier que tu choisis.";
        DownloadBuild.IsEnabled = !importingBuild && pending == null && transfer == null;
        DownloadBuild.ToolTip = catalog.Xbox.LocalTorrent is { } torrent ? $"BitTorrent · {DiskSize(torrent.Bytes)} · Progression en direct"
            : catalog.Xbox.Data is null ? "Paquet de démonstration" : "Télécharger depuis le catalogue";
    }

    private async void StartBuildDownload(object sender, RoutedEventArgs e)
    {
        if (catalog.Xbox.LocalTorrent is not null)
        {
            try
            {
                var source = TorrentPath();
                if (!File.Exists(source)) throw new IOException("Le fichier .torrent est introuvable. Sélectionne-le dans Réglages.");
                var destination = TorrentDestination();
                if (SpaceIssue(destination) is { } issue)
                {
                    Status(issue);
                    if (MessageBox.Show(this, issue + "\n\nChoisir un autre dossier de téléchargement ?", "Espace pour le build Xbox",
                            MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK || !ChooseTorrentDestination()) return;
                    destination = TorrentDestination();
                    if (SpaceIssue(destination) is { } next) { Status(next); return; }
                }
                await RunTransferAsync(new("torrent", Target: destination));
            }
            catch (Exception ex) { Status(ex.Message); }
            return;
        }
        var demo = catalog.Xbox.Data is null;
        if (demo && MessageBox.Show(this, "Les sources Xbox ne sont pas configurées. Lancer le téléchargement du paquet de démonstration ?", "Télécharger le build",
                MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK) return;
        await RunTransferAsync(new(demo ? "demo" : "build"));
    }

    private string TorrentPath() => db.Get<string>("torrentPath") ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", catalog.Xbox.LocalTorrent?.FileName ?? "");

    private string? ExecutableSource()
    {
        if (db.Get<string>("torrentExecutable") is { } selectedFile) return selectedFile;
        var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        if (catalog.Xbox.LocalExecutable is { } configured)
        {
            var file = Files.Inside(downloads, configured);
            if (File.Exists(file)) return file;
        }
        var previous = db.Get<string>("build") ?? catalog.Xbox.DefaultPath;
        if (previous is null) return null;
        var fallback = Files.Inside(previous, catalog.Xbox.Executable);
        return File.Exists(fallback) ? fallback : null;
    }

    private async void StartExecutableInstall(object sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new OpenFolderDialog { Title = "Dossier dans lequel installer l’exécutable Xbox" };
            if (Directory.Exists(build ?? catalog.Xbox.DefaultPath)) dialog.InitialDirectory = build ?? catalog.Xbox.DefaultPath!;
            if (dialog.ShowDialog(this) == true)
                await RunTransferAsync(new("executable", Target: dialog.FolderName));
        }
        catch (Exception ex) { Status(ex.Message); }
    }

    private string TorrentDestination() => db.Get<string>("torrentDestination") ?? Path.Combine(root, "builds");

    private bool ChooseTorrentDestination()
    {
        var dialog = new OpenFolderDialog { Title = "Dossier de téléchargement du build Xbox" };
        if (Directory.Exists(TorrentDestination())) dialog.InitialDirectory = TorrentDestination();
        if (dialog.ShowDialog(this) != true) return false;
        db.Set("torrentDestination", dialog.FolderName);
        Render();
        return true;
    }

    private string? SpaceIssue(string destination)
    {
        var required = Transfers.RemainingSpace(catalog.Xbox, destination);
        return Transfers.AvailableSpace(destination) is { } free && free < required
            ? $"Espace insuffisant sur {Path.GetPathRoot(destination)} · {DiskSize(free)} libres, {DiskSize(required)} requis." : null;
    }

    private void ShowPending(string message)
    {
        TransferBar.Visibility = Visibility.Visible;
        TransferStatus.Text = message;
        TransferButton.Content = transfer == null ? "Reprendre" : "Pause";
        TransferButton.IsEnabled = true;
    }

    private async void PauseOrResume(object sender, RoutedEventArgs e)
    {
        if (transfer is not null)
        {
            transfer.Cancel();
            TransferButton.IsEnabled = false;
            return;
        }
        if (pending is not null) await RunTransferAsync(pending);
    }

    private async Task RunTransferAsync(TransferJob job)
    {
        if (transfer is not null || (pending is not null && pending != job)) return;
        var cancel = new CancellationTokenSource();
        transfer = cancel;
        pending = job;
        db.Set("pending", job);
        ShowPending("Préparation du transfert…");
        Render();
        var progress = new Progress<TransferProgress>(p =>
        {
            if (transfer != cancel) return;
            TransferStatus.Text = p.Total is > 0 and { } total
                ? $"{p.Stage} · {100d * p.Received / total:0.0} % · {Size(p.Received)} / {Size(total)} · ↓ {Size((long)p.BytesPerSecond)}/s"
                  + (p.Peers is { } peers ? $" · ↑ {Size((long)(p.UploadBytesPerSecond ?? 0))}/s · {peers} pair(s)" : "")
                : p.Stage;
            TransferMeter.IsIndeterminate = p.Total is null;
            TransferMeter.Value = p.Total is > 0 ? 100d * p.Received / p.Total.Value : 0;
        });
        try
        {
            var service = MakeTransfers();
            if (job.Kind == "torrent")
            {
                var folder = await service.TorrentBuildAsync(catalog.Xbox, TorrentPath(),
                    job.Target ?? TorrentDestination(), ExecutableSource(), progress, cancel.Token);
                await ImportBuildAsync(folder);
            }
            else if (job.Kind == "executable")
            {
                var folder = job.Target ?? throw new IOException("Choisis le dossier du jeu.");
                var backup = await service.EnsureExecutableAsync(catalog.Xbox, folder, ExecutableSource(), progress, cancel.Token);
                var check = await Transfers.CheckBuildAsync(catalog.Xbox, folder, cancel.Token);
                if (check.Ready) await ImportBuildAsync(folder);
                Status($"Exécutable vérifié et disponible dans {folder}." +
                    (check.Ready ? "" : " Sélectionne ou télécharge les données du build.") +
                    (backup is null ? "" : $" Ancien fichier conservé dans {backup}."));
            }
            else if (job.Kind is "build" or "demo")
            {
                var demo = job.Kind == "demo";
                var folder = await service.BuildAsync(demo ? catalog.Demo : catalog.Xbox, demo, progress, cancel.Token,
                    demo ? null : ExecutableSource());
                if (!demo) await ImportBuildAsync(folder);
                else Status($"Démonstration terminée. Les deux composants sont vérifiés dans {folder}");
            }
            else
            {
                var port = catalog.Ports.First(p => p.Id == job.Port);
                var release = ports.Package(port, job.Version)
                    ?? throw new IOException("Le paquet a disparu du catalogue. Rétablis son entrée ou abandonne le transfert depuis Réglages.");
                await ports.InstallAsync(port, release, service, progress, cancel.Token);
                Status($"{port.Name} {release.Version} installé. Les versions précédentes sont disponibles dans les détails.");
            }
            pending = null;
            db.Set<TransferJob?>("pending", null);
            TransferBar.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException) { TransferStatus.Text = "En pause · La progression est conservée."; }
        catch (Exception ex)
        {
            TransferStatus.Text = ex.Message;
            Status("Transfert interrompu. Vérifie l’étape indiquée, puis clique sur Reprendre.");
        }
        finally
        {
            transfer = null;
            cancel.Dispose();
            TransferMeter.IsIndeterminate = false;
            TransferButton.Content = "Reprendre";
            TransferButton.IsEnabled = true;
            Render();
            if (closeAfterTransfer) Close();
        }
    }

    private static string Size(long bytes) => bytes switch
    {
        >= 1073741824 => $"{bytes / 1073741824d:0.00} Gio",
        >= 1048576 => $"{bytes / 1048576d:0.0} Mio",
        _ => $"{bytes / 1024d:0} Kio"
    };
    private static string DiskSize(long bytes) => $"{bytes / 1000000000d:0.0} Go";

    private async Task PrimaryActionAsync(PortSpec port)
    {
        try
        {
            if (ports.Candidate(port) is { } release)
            {
                if (pending is not null) { Status("Reprends ou abandonne le transfert précédent avant d’installer."); return; }
                await RunTransferAsync(new("port", port.Id, release.Version));
                return;
            }
            if (ports.Active(port) is null)
            {
                selected = port;
                Render();
                ImportPort(port);
                return;
            }
            await PlayAsync(port);
        }
        catch (Exception ex) { Status($"{port.Name} · {ex.Message}"); }
    }

    private async Task PlayAsync(PortSpec port)
    {
        try
        {
            if (IsPlaying(port) || ports.Active(port) is not { } install) return;
            if (build == null || buildCheck?.Ready != true)
            {
                Status("Choisis un dossier Xbox complet avant de lancer le jeu.");
                BrowseBuild.Focus();
                return;
            }
            var process = ports.Launch(port, install, build, catalog.Xbox.Executable);
            playing[port.Id] = process;
            Status($"{port.Name} {install.Version} démarré. En attente de l’affichage du jeu.");
            Render();
            await process.WaitForExitAsync();
            if (playing.GetValueOrDefault(port.Id) == process)
            {
                playing.Remove(port.Id);
                Status(process.ExitCode == 0 ? $"{port.Name} fermé." :
                    $"{port.Name} s’est arrêté (code {process.ExitCode}). Ouvre les journaux dans Réglages.");
                if (IsLoaded) Render();
            }
        }
        catch (Exception ex) { Status($"{port.Name} · {ex.Message}"); }
    }

    private async Task ScanAsync(bool manual)
    {
        if (checkingUpdates) return;
        checkingUpdates = true;
        if (manual) Status("Recherche des mises à jour…");
        try
        {
            if (pending is null)
            {
                var latest = Catalog.Load(Path.Combine(AppContext.BaseDirectory, "Catalog"));
                if (latest.Version != catalog.Version)
                {
                    catalog = latest;
                    selected = catalog.Ports.FirstOrDefault(p => p.Id == selected?.Id);
                }
            }
            foreach (var port in catalog.Ports) ports.Detect(port);
            await Task.WhenAll(catalog.Ports.Select(port => ports.CheckRemoteAsync(port)));
            foreach (var port in catalog.Ports)
            {
                var choice = ports.Choice(port);
                if (choice.AutoUpdate && ports.Active(port) != null && ports.Candidate(port) is { } release && pending == null)
                    await RunTransferAsync(new("port", port.Id, release.Version));
            }
            if (manual) Status("Recherche terminée. Consulte les versions détectées dans les fiches.");
            if (IsLoaded) Render();
        }
        catch (Exception ex) { Status($"Recherche interrompue. {ex.Message}"); }
        finally { checkingUpdates = false; }
    }

    private void ImportPort(PortSpec port) => Try(() =>
    {
        var dialog = new OpenFolderDialog { Title = $"Dossier du port · {PortManager.RequiredLayout(port)}", InitialDirectory = portsLibraryText() };
        if (dialog.ShowDialog(this) != true) return;
        var input = Prompt("Importer une version", "Identifiant de version (tag ou commit)", port.LocalVersion);
        if (input is null) return;
        ports.Import(port, input.Trim(), dialog.FolderName);
        Status($"{port.Name} {input.Trim()} importé.");
        Render();
    });

    private async Task CopySaveAsync(PortSpec port)
    {
        try
        {
            var targets = catalog.Ports.Where(p => p.Id != port.Id && ports.Active(p) != null).ToArray();
            if (targets.Length == 0) { Status("Importe d’abord un port de destination."); return; }
            if (AnyPortRunning()) { Status("Ferme les ports avant de copier une sauvegarde."); return; }
            var source = ports.Saves(port);
            if (!Directory.Exists(source)) { Status("Aucune sauvegarde trouvée pour ce port."); return; }
            var dialog = new OpenFolderDialog { Title = "Sélectionne l’emplacement de sauvegarde SARC…", InitialDirectory = source };
            if (dialog.ShowDialog(this) != true) return;
            var target = new ComboBox { ItemsSource = targets.Select(p => p.Name), SelectedIndex = 0, MinHeight = 31 };
            var result = Dialog("Copier la sauvegarde", "Port de destination. Une copie de l’emplacement existant sera conservée.", target, () => target.SelectedIndex >= 0);
            if (!result) return;
            if (AnyPortRunning()) { Status("Ferme les ports avant de copier une sauvegarde."); return; }
            Status(await ports.CopySaveAsync(port, targets[target.SelectedIndex], dialog.FolderName));
        }
        catch (Exception ex) { Status(ex.Message); }
    }

    private bool AnyPortRunning()
    {
        if (playing.Values.Any(Running)) return true;
        var candidates = Process.GetProcesses();
        try { return candidates.Any(p => p.ProcessName.StartsWith("victory", StringComparison.OrdinalIgnoreCase)); }
        finally { foreach (var candidate in candidates) candidate.Dispose(); }
    }

    private string? Prompt(string title, string label, string value)
    {
        var input = new TextBox { Text = value, MinHeight = 30, Padding = new Thickness(6) };
        input.SelectAll();
        return Dialog(title, label, input, () => !string.IsNullOrWhiteSpace(input.Text)) ? input.Text : null;
    }

    private bool Dialog(string title, string label, Control input, Func<bool> canSubmit)
    {
        var dialog = new Window
        {
            Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner, Title = title,
            Width = 420, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
            Background = Color("Rail"), Foreground = Foreground
        };
        var content = new StackPanel { Margin = new Thickness(16) };
        Add(content, label);
        input.Margin = new Thickness(0, 8, 0, 8);
        AutomationProperties.SetName(input, label);
        content.Children.Add(input);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = Button("Annuler", () => dialog.DialogResult = false);
        cancel.IsCancel = true;
        var ok = Button("Valider", () => { if (canSubmit()) dialog.DialogResult = true; }, primary: true);
        ok.IsDefault = true;
        ok.Margin = new Thickness(6, 0, 0, 0);
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);
        content.Children.Add(buttons);
        dialog.Content = content;
        dialog.Loaded += (_, _) => input.Focus();
        return dialog.ShowDialog() == true;
    }

    private void OpenLink(string value) => Try(() =>
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    });

    private void OpenFolder(string folder) => Try(() => Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true }));
    private void Try(Action action)
    {
        try { action(); }
        catch (Exception ex) { Status(ex.Message); }
    }

    private TextBlock Text(string value, double size = 14, bool bold = false, bool muted = false, int above = 0, int below = 0) =>
        new() { Text = value, FontSize = size, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = muted ? Color("Muted") : Foreground, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, above, 0, below),
            VerticalAlignment = VerticalAlignment.Center };
    private void Add(Panel parent, string value, bool heading = false, bool muted = false, int above = 0) =>
        parent.Children.Add(Text(value, heading ? 14 : 13, heading, muted, above));
    private Button Button(object content, Action action, bool primary = false, int above = 0)
    {
        var button = new Button
        {
            Content = content, Style = (Style)FindResource(primary ? "Primary" : typeof(Button)),
            Margin = new Thickness(0, above, 0, 0), HorizontalAlignment = HorizontalAlignment.Left
        };
        button.Click += (_, _) => action();
        return button;
    }

    private static CheckBox CheckBox(string label, bool value, Action<bool> onChange)
    {
        var check = new CheckBox { IsChecked = value, Content = label };
        check.Checked += (_, _) => onChange(true);
        check.Unchecked += (_, _) => onChange(false);
        return check;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
}

internal record TransferJob(string Kind, string? Port = null, string? Version = null, string? Target = null);
