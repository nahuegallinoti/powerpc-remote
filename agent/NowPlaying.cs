using System.Security.Cryptography;
using System.Text;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace PowerPC.Agent;

/// <summary>
/// Lo que está sonando en la PC (Spotify, YouTube en el navegador, el reproductor de Windows…), tal como
/// lo muestra Windows en el control de volumen: título, artista, carátula, posición y estado.
/// Usa la misma API WinRT que el panel multimedia de Windows (GlobalSystemMediaTransportControls).
/// </summary>
public static class NowPlaying
{
    public sealed record Info(string Title, string Artist, string App, bool Playing, double? Position, double? Duration,
        bool CanSeek, string? Art);

    static GlobalSystemMediaTransportControlsSessionManager? _manager;
    static readonly SemaphoreSlim Gate = new(1, 1);

    // Última carátula leída: la app la pide por su clave, así no se vuelve a leer en cada refresco.
    static string? _artKey;
    static byte[]? _art;
    static string _artType = "image/jpeg";

    static async Task<GlobalSystemMediaTransportControlsSession?> Session()
    {
        try
        {
            _manager ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            return _manager.GetCurrentSession();
        }
        catch { return null; } // sin servicio multimedia
    }

    public static async Task<Info?> Get()
    {
        await Gate.WaitAsync();
        try
        {
            if (await Session() is not { } s) return null;
            var props = await s.TryGetMediaPropertiesAsync();
            if (props == null || string.IsNullOrWhiteSpace(props.Title)) return null;
            var playback = s.GetPlaybackInfo();
            var playing = playback?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

            // La posición la informa cada app de vez en cuando: se proyecta hasta ahora si sigue sonando.
            double? pos = null, dur = null;
            var tl = s.GetTimelineProperties();
            if (tl != null && tl.EndTime > tl.StartTime)
            {
                dur = (tl.EndTime - tl.StartTime).TotalSeconds;
                var p = tl.Position - tl.StartTime;
                if (playing && tl.LastUpdatedTime.Year > 2000)
                    p += DateTimeOffset.Now - tl.LastUpdatedTime;
                pos = Math.Clamp(p.TotalSeconds, 0, dur.Value);
            }
            var canSeek = playback?.Controls?.IsPlaybackPositionEnabled == true && dur > 0;

            string? art = null;
            if (props.Thumbnail != null)
            {
                var key = Key(s.SourceAppUserModelId + "\n" + props.Title + "\n" + props.Artist + "\n" + props.AlbumTitle);
                if (key != _artKey) await LoadArt(props.Thumbnail, key);
                if (_artKey == key && _art != null) art = key;
            }

            return new Info(props.Title.Trim(), (props.Artist ?? "").Trim(), AppName(s.SourceAppUserModelId), playing,
                pos, dur, canSeek, art);
        }
        catch { return null; }
        finally { Gate.Release(); }
    }

    static async Task LoadArt(IRandomAccessStreamReference thumb, string key)
    {
        try
        {
            using var stream = await thumb.OpenReadAsync();
            if (stream.Size is 0 or > 4_000_000) return;
            using var reader = new DataReader(stream);
            await reader.LoadAsync((uint)stream.Size);
            var bytes = new byte[stream.Size];
            reader.ReadBytes(bytes);
            _art = bytes;
            _artType = string.IsNullOrEmpty(stream.ContentType) ? "image/jpeg" : stream.ContentType;
            _artKey = key;
        }
        catch { /* sin carátula */ }
    }

    /// <summary>La carátula pedida, solo si sigue siendo la actual.</summary>
    public static (byte[] Data, string Type)? Art(string key) =>
        key == _artKey && _art is { } a ? (a, _artType) : null;

    /// <summary>Ir a un segundo del tema. Devuelve un mensaje de error o null.</summary>
    public static async Task<string?> Seek(double seconds)
    {
        if (await Session() is not { } s) return "No hay nada sonando";
        try
        {
            var tl = s.GetTimelineProperties();
            var target = tl.StartTime + TimeSpan.FromSeconds(Math.Max(0, seconds));
            return await s.TryChangePlaybackPositionAsync(target.Ticks) ? null : "Esta app no deja adelantar";
        }
        catch { return "Esta app no deja adelantar"; }
    }

    static string Key(string s) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(s)))[..16].ToLowerInvariant();

    /// <summary>Nombre legible de la app a partir de su id ("Spotify.exe", "Chrome", "Microsoft.ZuneMusic_…!Microsoft.ZuneMusic").</summary>
    static string AppName(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return "";
        var s = id;
        var bang = s.IndexOf('!');
        if (bang >= 0) s = s[(bang + 1)..];
        if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) s = s[..^4];
        var known = s.ToLowerInvariant() switch
        {
            "spotify" => "Spotify",
            "chrome" => "Chrome",
            "msedge" => "Edge",
            "firefox" => "Firefox",
            "brave" => "Brave",
            "opera" => "Opera",
            "vlc" => "VLC",
            "microsoft.zunemusic" or "microsoft.zunevideo" => "Reproductor multimedia",
            _ => null,
        };
        if (known != null) return known;
        var dot = s.LastIndexOf('.');
        if (dot >= 0 && dot < s.Length - 1) s = s[(dot + 1)..];
        return s.Length > 0 ? char.ToUpperInvariant(s[0]) + s[1..] : "";
    }
}
