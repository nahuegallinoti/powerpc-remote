namespace PowerPC.Agent;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        using var mutex = new Mutex(true, @"Local\PowerPC.Agent", out var first);
        if (!first) return; // ya está corriendo

        ApplicationConfiguration.Initialize();
        var cfg = Config.Load();
        var certs = new Certs();
        var server = new Server(cfg, certs);

        try { server.StartAsync().GetAwaiter().GetResult(); }
        catch (Exception ex)
        {
            MessageBox.Show($"No se pudo iniciar el servidor en los puertos {cfg.HttpPort}/{cfg.HttpsPort}.\n\n{ex.Message}",
                "PowerPC", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        using var tray = new TrayApp(cfg);
        if (cfg.IsNew || certs.CaRenewed || args.Contains("--pair")) tray.ShowPairing();
        Application.Run();
        Screens.RestoreAll(); // no dejar monitores apagados al salir
        server.StopAsync().Wait(2000);
    }
}
