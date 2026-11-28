using System.Windows;

namespace PortCatalog;

public partial class App : Application
{
    private Mutex? instance;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args is ["--verify", var report])
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(await Verification.RunAsync(report));
            return;
        }
        if (e.Args is ["--verify-torrent", var torrentReport, var fixture, var output])
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(await Verification.RunTorrentAsync(torrentReport, fixture, output));
            return;
        }

        try
        {
            instance = new Mutex(false, @"Local\CatalogueGtaVI");
            try
            {
                if (!instance.WaitOne(0))
                {
                    instance.Dispose();
                    instance = null;
                    MessageBox.Show("Le catalogue est déjà ouvert.", "Catalogue GTA VI");
                    Shutdown();
                    return;
                }
            }
            catch (AbandonedMutexException) { }
            var window = new MainWindow();
            MainWindow = window;
            window.Show();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Impossible d’ouvrir le catalogue.\n\n{ex.Message}", "Catalogue GTA VI", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        instance?.ReleaseMutex();
        instance?.Dispose();
        base.OnExit(e);
    }
}
