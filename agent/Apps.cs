using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace PowerPC.Agent;

/// <summary>
/// Accesos directos para abrir programas en la PC desde el iPhone.
/// El teléfono solo puede pedir un id de esta lista (o de las apps propias de config.json),
/// nunca un comando o una ruta arbitraria.
/// </summary>
public static class Apps
{
    public sealed record App(string Id, string Name, string Icon, string? Detail);

    public static List<App> List(Config cfg)
    {
        var list = new List<App>();
        var browser = AssocString("https", AssocStr.FriendlyAppName);
        list.Add(new App("browser", "Navegador", "globe", browser));
        list.Add(new App("explorer", "Archivos", "folder", "Explorador"));
        if (AssocString("spotify", AssocStr.FriendlyAppName) != null)
            list.Add(new App("spotify", "Spotify", "music", null));
        list.Add(new App("settings", "Configuración", "gear", null));
        list.Add(new App("youtube", "YouTube", "play", browser is null ? null : "en " + browser));
        var custom = cfg.CurrentApps();
        for (var i = 0; i < custom.Count; i++)
        {
            var c = custom[i];
            if (!string.IsNullOrWhiteSpace(c.Name) && !string.IsNullOrWhiteSpace(c.Target))
                list.Add(new App("c" + i, c.Name.Trim(), "app", null));
        }
        return list;
    }

    public static bool Open(Config cfg, string id)
    {
        var custom = cfg.CurrentApps();
        var target = id switch
        {
            "browser" => AssocString("https", AssocStr.Executable) ?? "https://www.google.com",
            "explorer" => "", // ventana nueva del Explorador
            "spotify" => AssocString("spotify", AssocStr.FriendlyAppName) != null ? "spotify:" : null,
            "settings" => "ms-settings:",
            "youtube" => "https://www.youtube.com/", // se abre en el navegador predeterminado (Chrome)
            _ when id.StartsWith('c') && int.TryParse(id.AsSpan(1), out var i) && i >= 0 && i < custom.Count &&
                   !string.IsNullOrWhiteSpace(custom[i].Target)
                => custom[i].Target.Trim(),
            _ => null,
        };
        if (target == null) return false;
        ViaShell(target);
        return true;
    }

    /// <summary>Abre un enlace web (solo http/https) en el navegador predeterminado de la PC.</summary>
    public static bool OpenUrl(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)) return false;
        ViaShell(uri.AbsoluteUri);
        return true;
    }

    /// <summary>
    /// PowerPC corre como administrador (tarea programada con privilegios máximos). Si se lanzara el programa
    /// directamente, se abriría elevado. Pasándolo por explorer.exe lo abre el shell del usuario, sin elevar.
    /// </summary>
    static void ViaShell(string target)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
        {
            UseShellExecute = false,
        };
        if (target.Length > 0) psi.ArgumentList.Add(target);
        Process.Start(psi)?.Dispose();
    }

    // ------------------------------------------------------------------ asociaciones (incluye apps de la Store)

    enum AssocStr { Command = 1, Executable = 2, FriendlyAppName = 4 }
    const int AssocfIsProtocol = 0x1000;

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    static extern int AssocQueryString(int flags, AssocStr str, string assoc, string? extra, StringBuilder? outStr, ref uint outLen);

    static string? AssocString(string protocol, AssocStr what)
    {
        uint len = 0;
        if (AssocQueryString(AssocfIsProtocol, what, protocol, null, null, ref len) != 1 || len == 0) return null; // S_FALSE = hay tamaño
        var sb = new StringBuilder((int)len);
        if (AssocQueryString(AssocfIsProtocol, what, protocol, null, sb, ref len) != 0) return null;
        var s = sb.ToString().Trim();
        return s.Length == 0 ? null : s;
    }
}

/// <summary>
/// App propia agregada a mano en config.json, por ejemplo
/// <c>"Apps": [{ "Name": "Discord", "Target": "discord://" }, { "Name": "Steam", "Target": "steam://open/main" }]</c>.
/// </summary>
public sealed class CustomApp
{
    public string Name { get; set; } = "";
    public string Target { get; set; } = "";
}
