using System.Diagnostics;
using System.IO;
using System.Text;

namespace PortCatalog;

internal static class Verification
{
    public static async Task<int> RunAsync(string report)
    {
        var lines = new StringBuilder();
        void Log(string line) { lines.AppendLine(line); File.WriteAllText(report, lines.ToString()); }
        void Assert(bool condition, string label)
        {
            if (!condition) throw new InvalidOperationException(label);
            Log("OK · " + label);
        }

        try
        {
            var basePath = Path.GetDirectoryName(Path.GetFullPath(report))!;
            Directory.CreateDirectory(basePath);
            Log($"Vérification du {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
            var catalog = Catalog.Load(Path.Combine(AppContext.BaseDirectory, "Catalog"));
            var root = Path.Combine(basePath, "verification-" + Guid.NewGuid().ToString("N"));
            var state = new StateStore(root);
            Assert(catalog.Xbox.DefaultPath is not null, "Chemin par défaut du build Xbox fourni par le catalogue");
            var check = await Transfers.CheckBuildAsync(catalog.Xbox, catalog.Xbox.DefaultPath!);
            Assert(check.Ready, "Import local validé. " + check.Details);
            state.Set("build", catalog.Xbox.DefaultPath);
            Assert(new StateStore(root).Get<string>("build") == catalog.Xbox.DefaultPath, "Chemin du build conservé dans SQLite après réouverture");
            var ports = new PortManager(state, root, PortManager.DefaultLibrary);
            Assert(catalog.Ports.Length >= 25 && catalog.Ports.Select(p => p.Id).Distinct().Count() == catalog.Ports.Length,
                $"{catalog.Ports.Length} fiches de catalogue avec identifiants distincts");
            foreach (var port in catalog.Ports.Where(p => p.Adapter != "tracked"))
            {
                ports.Detect(port);
                Assert(ports.Active(port)?.Version == port.LocalVersion, $"{port.Name} {port.LocalVersion} détecté et disposition vérifiée");
            }
            if (catalog.Xbox.LocalTorrent is { } attached)
            {
                var localTorrent = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", attached.FileName);
                Assert(await Files.Matches(localTorrent, null, attached.Sha256, CancellationToken.None), "Fichier .torrent local identifié par SHA-256");
                Assert(catalog.Xbox.DataFiles.Sum(file => file.Bytes) == attached.Bytes, "Inventaire et taille totale du torrent concordants");
            }

            var transfers = new Transfers(root, null);
            if (catalog.Xbox.LocalExecutable is { } configured)
            {
                var source = Files.Inside(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"), configured);
                var destinationExe = Path.Combine(root, "installation-exe");
                var installedExe = Files.Inside(destinationExe, catalog.Xbox.Executable);
                var item = catalog.Xbox.ExecutableFile;
                try
                {
                    Assert(await Files.Matches(source, item.Bytes, item.Sha256, CancellationToken.None), "Exécutable fourni reconnu par taille et SHA-256");
                    await transfers.EnsureExecutableAsync(catalog.Xbox, destinationExe, source, new InlineProgress(_ => { }), CancellationToken.None);
                    Assert(await Files.Matches(installedExe, item.Bytes, item.Sha256, CancellationToken.None), "Installation de l’exécutable seul à la racine du dossier sélectionné, SHA-256 contrôlé");
                }
                finally
                {
                    File.Delete(installedExe);
                    File.Delete(installedExe + ".catalogue-copy");
                }
            }
            using (var pause = new CancellationTokenSource())
            {
                var first = new InlineProgress(p => { if (p.Received >= 512 * 1024) pause.Cancel(); });
                try
                {
                    await transfers.BuildAsync(catalog.Demo, true, first, pause.Token);
                    throw new InvalidOperationException("Le transfert n’a pas été interrompu.");
                }
                catch (OperationCanceledException) when (pause.IsCancellationRequested) { }
            }
            var bytes = Directory.GetFiles(Path.Combine(root, "transferts"), "*.part", SearchOption.AllDirectories)
                .Select(p => new FileInfo(p).Length).Single();
            Assert(bytes > 0 && bytes < 6291456, $"Pause avec {bytes:N0} octets conservés");
            long reused = -1;
            var progress = new InlineProgress(p => { if (reused < 0 && p.Stage == "Données Xbox") reused = p.Received; });
            var destination = await new Transfers(root, null).BuildAsync(catalog.Demo, true, progress, CancellationToken.None);
            Assert(reused == bytes, "Reprise dans une nouvelle instance du service, à l’octet exact");
            Assert((await Transfers.CheckBuildAsync(catalog.Demo, destination)).Ready,
                "Archive extraite, binaire à la racine et SHA-256 des deux composants validé");

            var demoPort = catalog.Ports[0] with { Id = "demo-fixture", Adapter = "demo" };
            var firstRelease = Fixtures.PortVersion(1);
            var second = Fixtures.PortVersion(2);
            await ports.InstallAsync(demoPort, firstRelease, transfers, new InlineProgress(_ => { }), CancellationToken.None);
            var old = ports.Active(demoPort)!;
            using (var open = File.OpenRead(Path.Combine(old.Root, "demo.txt")))
                await ports.InstallAsync(demoPort, second, transfers, new InlineProgress(_ => { }), CancellationToken.None);
            Assert(ports.Active(demoPort)?.Version == second.Version && Directory.Exists(old.Root), "Installation v2 à côté de v1, fichier v1 ouvert");
            ports.Rollback(demoPort);
            var reopened = new PortManager(new StateStore(root), root, PortManager.DefaultLibrary);
            Assert(reopened.Active(demoPort)?.Version == firstRelease.Version && reopened.Choice(demoPort).Pinned
                && reopened.Candidate(demoPort with { Packages = [second] }) == null, "Retour à v1 et épinglage persistants dans SQLite");
            await ports.InstallAsync(demoPort, second, transfers, new InlineProgress(_ => { }), CancellationToken.None);
            Assert(ports.Active(demoPort)?.Version == firstRelease.Version, "Un paquet finalisé pendant l’épinglage laisse la version épinglée active");

            Assert(state.Get<string>("build") == catalog.Xbox.DefaultPath, "Le paquet de démonstration reste séparé du build importé");
            var from = demoPort with { Id = "demo-from" };
            var to = demoPort with { Id = "demo-to" };
            var save = Path.Combine(ports.Saves(from), "account", "title", "SARC0015");
            var target = Path.Combine(ports.Saves(to), "account", "title", "SARC0015");
            Directory.CreateDirectory(save);
            Directory.CreateDirectory(target);
            await File.WriteAllTextAsync(Path.Combine(save, "manifest"), "source");
            await File.WriteAllTextAsync(Path.Combine(target, "manifest"), "destination");
            await ports.CopySaveAsync(from, to, save);
            Assert(await File.ReadAllTextAsync(Path.Combine(target, "manifest")) == "source"
                && Directory.GetFiles(Path.Combine(ports.Profile(to), "Copies de sauvegardes"), "manifest", SearchOption.AllDirectories)
                .Any(p => File.ReadAllText(p) == "destination"), "Copie d’un emplacement de sauvegarde et conservation de l’ancien emplacement");
            Log("Les tests de livraison automatisés n’ouvrent aucun port réel.");
            return 0;
        }
        catch (Exception ex) { Log("ÉCHEC · " + ex); return 1; }
    }

    public static async Task<int> RunTorrentAsync(string report, string fixture, string destination)
    {
        var lines = new StringBuilder();
        void Log(string line) { lines.AppendLine(line); File.WriteAllText(report, lines.ToString()); }
        try
        {
            Log("Test BitTorrent contrôlé sur la boucle locale");
            var service = new TorrentEngine(null);
            var largest = 0L;
            var activeSpeed = false;
            var peers = 0;
            using (var pause = new CancellationTokenSource(TimeSpan.FromSeconds(45)))
            {
                try
                {
                    await service.DownloadAsync(fixture, destination, new InlineProgress(p =>
                    {
                        if (p.Stage.StartsWith("Vérification", StringComparison.Ordinal)) return;
                        largest = Math.Max(largest, p.Received);
                        activeSpeed |= p.BytesPerSecond > 0;
                        peers = Math.Max(peers, p.Peers ?? 0);
                        if (largest >= 512 * 1024 && activeSpeed) pause.Cancel();
                    }), pause.Token, fixture: true);
                    throw new IOException("Le transfert s’est terminé avant la pause.");
                }
                catch (OperationCanceledException) when (pause.IsCancellationRequested && largest >= 512 * 1024) { }
            }
            if (!activeSpeed) throw new IOException("Aucun débit positif publié par aria2.");
            if (!Directory.EnumerateFiles(destination, "*.aria2", SearchOption.AllDirectories).Any())
                throw new IOException("État de reprise aria2 absent.");
            Log($"OK · Progression et débit reçus par RPC, pause après {largest:N0} octets, {peers} pair(s) observé(s)");
            var first = 0L;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            await service.DownloadAsync(fixture, destination, new InlineProgress(p =>
            {
                if (first == 0 && p.Received > 0 && !p.Stage.Contains("Vérification")) first = p.Received;
            }), timeout.Token, fixture: true);
            var source = Path.Combine(Path.GetDirectoryName(fixture)!, "seed", "sample.bin");
            var result = Path.Combine(destination, "sample.bin");
            if (first == 0 || first < largest - 65536 ||
                !File.ReadAllBytes(source).AsSpan().SequenceEqual(File.ReadAllBytes(result)))
                throw new IOException("Reprise ou comparaison du contenu en échec.");
            Log($"OK · Reprise contrôlée à partir de l’état existant, {first:N0} octets au premier relevé, fichier final identique");
            return 0;
        }
        catch (Exception ex) { Log("ÉCHEC · " + ex); return 1; }
    }

    private sealed class InlineProgress(Action<TransferProgress> action) : IProgress<TransferProgress>
    {
        public void Report(TransferProgress value) => action(value);
    }
}
