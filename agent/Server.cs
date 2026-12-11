using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.FileProviders;

namespace PowerPC.Agent;

public sealed class Server(Config cfg, Certs certs)
{
    WebApplication? _app;
    static int _clients;
    public static int Clients => _clients;
    public static event Action? ClientsChanged;

    /// <summary>El PIN solo sirve mientras la ventana "Vincular iPhone" está abierta en la PC.</summary>
    public static volatile bool PairingOpen;

    // Anti fuerza bruta del PIN
    static int _pinFailures;
    static DateTime _pinLockedUntil = DateTime.MinValue;
    static readonly Lock _pinGate = new();

    /// <summary>
    /// Abre o cierra la vinculación (lo hace la ventana "Vincular iPhone").
    /// Al abrirla se olvidan los errores anteriores: si no, los de días atrás se iban sumando y un
    /// solo error nuevo bloqueaba el PIN correcto por un minuto. Abrir la ventana exige estar en la PC,
    /// así que quien prueba PIN desde la red sigue limitado a 5 intentos por minuto.
    /// </summary>
    public static void SetPairing(bool open)
    {
        lock (_pinGate)
        {
            if (open) { _pinFailures = 0; _pinLockedUntil = DateTime.MinValue; }
            PairingOpen = open;
        }
    }

    public async Task StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.ListenAnyIP(cfg.HttpPort);
            k.ListenAnyIP(cfg.HttpsPort, o => o.UseHttps(h => h.ServerCertificateSelector = (_, _) => certs.Current));
        });
        var app = builder.Build();
        _app = app;

        var files = new ManifestEmbeddedFileProvider(typeof(Server).Assembly, "wwwroot");
        var types = new FileExtensionContentTypeProvider();
        types.Mappings[".webmanifest"] = "application/manifest+json";

        // El puerto http (sin cifrar) solo sirve para configurar: página de ayuda, certificado y ping.
        // Todo lo demás (app, API, control) va solo por https. Desde esta misma PC (localhost) se permite todo.
        app.Use(async (ctx, next) =>
        {
            if (ctx.Connection.LocalPort == cfg.HttpPort && !IsLoopback(ctx.Connection.RemoteIpAddress))
            {
                var path = ctx.Request.Path.Value ?? "/";
                if (!HttpAllowed(path))
                {
                    if (ctx.WebSockets.IsWebSocketRequest || path.StartsWith("/api/", StringComparison.Ordinal) ||
                        !HttpMethods.IsGet(ctx.Request.Method))
                    {
                        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                        return;
                    }
                    ctx.Response.Redirect($"https://{ctx.Request.Host.Host}:{cfg.HttpsPort}{path}{ctx.Request.QueryString}");
                    return;
                }
            }
            await next();
        });

        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(15) });
        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = files,
            ContentTypeProvider = types,
            OnPrepareResponse = c => c.Context.Response.Headers.CacheControl = "no-cache",
        });

        app.MapGet("/ca.cer", () => Results.File(certs.CaDer, "application/x-x509-ca-cert", "PowerPC-CA.cer"));

        app.MapGet("/api/ping", (HttpContext ctx) =>
        {
            // CORS solo para que setup.html (http) pueda comprobar si el certificado HTTPS ya es confiable.
            ctx.Response.Headers.AccessControlAllowOrigin = "*";
            return Results.Json(new { ok = true, name = Environment.MachineName, httpsPort = cfg.HttpsPort, httpPort = cfg.HttpPort });
        });

        app.MapPost("/api/pair", async (HttpContext ctx) =>
        {
            var pin = "";
            try
            {
                var body = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
                if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("pin", out var p))
                    pin = p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : p.GetRawText();
            }
            catch (JsonException) { /* cuerpo vacío o cortado: se trata como PIN incompleto */ }
            if (!PairingOpen)
                return Results.Json(new { error = "En la PC abrí PowerPC → \"Vincular iPhone…\" y volvé a intentar." }, statusCode: 403);

            // Se comparan solo los dígitos (la PC lo muestra como "123 456"). Un PIN incompleto no es un
            // intento de adivinarlo: se rechaza sin gastar ninguno de los 5 permitidos.
            pin = string.Concat(pin.Where(char.IsAsciiDigit));
            if (pin.Length != cfg.Pin.Length)
                return Results.Json(new { error = "El PIN tiene 6 dígitos." }, statusCode: 400);
            lock (_pinGate)
            {
                if (DateTime.UtcNow < _pinLockedUntil)
                    return Results.Json(new { error = "Demasiados intentos. Esperá un minuto." }, statusCode: 429);
                if (CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(pin), Encoding.UTF8.GetBytes(cfg.Pin)))
                {
                    _pinFailures = 0;
                    return Results.Json(new { token = cfg.Token, name = Environment.MachineName });
                }
                if (++_pinFailures >= 5) { _pinFailures = 0; _pinLockedUntil = DateTime.UtcNow.AddMinutes(1); }
                return Results.Json(new { error = "PIN incorrecto" }, statusCode: 401);
            }
        });

        app.MapGet("/api/info", (HttpContext ctx) =>
        {
            if (!Authorized(ctx)) return Results.Unauthorized();
            return Results.Json(new
            {
                name = Environment.MachineName,
                version = typeof(Server).Assembly.GetName().Version?.ToString(3),
                nics = NetInfo.Lan(),
                monitors = ScreenCapture.Monitors(),
                screenOff = Display.IsOff,
                volume = Audio.Get(),
                outputs = Audio.Outputs(),
                apps = Apps.List(cfg),
                screens = Screens.List(),
            });
        });

        app.MapPost("/api/power/{action}", (HttpContext ctx, string action) =>
        {
            if (!Authorized(ctx)) return Results.Unauthorized();
            if (!Power.Run(action)) return Results.NotFound();
            bool? screenOff = action switch { "monitor_off" => true, "monitor_on" => false, _ => null };
            var screens = screenOff.HasValue ? Screens.List() : null; // así la app actualiza también cada pantalla
            return Results.Json(new { ok = true, screenOff, screens });
        });

        app.MapPost("/api/screens/{id}/{action}", (HttpContext ctx, string id, string action) =>
        {
            if (!Authorized(ctx)) return Results.Unauthorized();
            var error = action switch
            {
                "off" => Screens.TurnOff(id),
                "on" => Screens.TurnOn(id),
                "hdr_on" => Screens.SetHdr(id, true),
                "hdr_off" => Screens.SetHdr(id, false),
                _ => "Acción desconocida",
            };
            return error == null
                ? Results.Json(new { ok = true, screenOff = Display.IsOff, screens = Screens.List() })
                : Results.Json(new { error, screenOff = Display.IsOff, screens = Screens.List() }, statusCode: 409);
        });

        // Brillo o contraste de una pantalla (0–100). Responde solo el valor: la app lo llama muchas veces
        // mientras se arrastra el control. Con "colormode", el valor es el código del modo de color.
        app.MapPost("/api/screens/{id}/{feature}/{value:int}", (HttpContext ctx, string id, string feature, int value) =>
        {
            if (!Authorized(ctx)) return Results.Unauthorized();
            if (feature == "colormode")
            {
                // Cambiar de modo cambia también brillo, contraste y bloqueos: se devuelve todo el estado
                var modeError = Screens.SetColorMode(id, value);
                return modeError == null
                    ? Results.Json(new { ok = true, screenOff = Display.IsOff, screens = Screens.List() })
                    : Results.Json(new { error = modeError, screenOff = Display.IsOff, screens = Screens.List() }, statusCode: 409);
            }
            if (Brightness.Code(feature) is not { } code) return Results.NotFound();
            if (value is < 0 or > 100) return Results.BadRequest();
            var error = Screens.SetPicture(id, code, value);
            return error == null
                ? Results.Json(new { ok = true, value })
                : Results.Json(new { error }, statusCode: 409);
        });

        // Estado liviano de las pantallas, para refrescar la pestaña Control mientras está abierta
        app.MapGet("/api/screens", (HttpContext ctx) =>
            Authorized(ctx) ? Results.Json(new { screenOff = Display.IsOff, screens = Screens.List() }) : Results.Unauthorized());

        app.MapPost("/api/apps/{id}", (HttpContext ctx, string id) =>
        {
            if (!Authorized(ctx)) return Results.Unauthorized();
            return Apps.Open(cfg, id) ? Results.Json(new { ok = true }) : Results.NotFound();
        });

        app.MapGet("/api/windows", (HttpContext ctx) =>
        {
            if (!Authorized(ctx)) return Results.Unauthorized();
            ctx.Response.Headers.CacheControl = "no-store";
            return Results.Json(new { windows = WindowSwitch.Snapshot().ToArray(), monitors = ScreenCapture.Monitors() });
        });

        app.MapPost("/api/windows/{id}/{action}", async (HttpContext ctx, string id, string action) =>
        {
            if (!Authorized(ctx)) return Results.Unauthorized();
            if (action is not ("focus" or "move")) return Results.NotFound();
            var result = await WindowSwitch.Select(id, action == "move", ctx.RequestAborted);
            return result.Error is null
                ? Results.Json(new { result.Monitor, monitors = ScreenCapture.Monitors() })
                : Results.Json(new { error = result.Error }, statusCode: result.Status);
        });

        app.MapGet("/api/volume", (HttpContext ctx) =>
            Authorized(ctx) ? Results.Json(Audio.Get()) : Results.Unauthorized());

        // Estado de la pestaña Multimedia: lo que suena, volumen, salidas de sonido y Bluetooth
        app.MapGet("/api/media", async (HttpContext ctx) =>
            Authorized(ctx)
                ? Results.Json(new
                {
                    now = await NowPlaying.Get(), volume = Audio.Get(), outputs = Audio.Outputs(),
                    bluetooth = await Bluetooth.Get(), btDevices = Audio.BluetoothDevices(),
                })
                : Results.Unauthorized());

        // Carátula de lo que suena. Va en un <img>, que no manda encabezados: el token viaja en ?t=
        app.MapGet("/api/media/art/{key}", (HttpContext ctx, string key) =>
        {
            if (!Authorized(ctx)) return Results.Unauthorized();
            if (NowPlaying.Art(key) is not { } art) return Results.NotFound();
            ctx.Response.Headers.CacheControl = "private, max-age=86400"; // la clave cambia con el tema
            return Results.File(art.Data, art.Type);
        });

        app.MapPost("/api/media/seek", async (HttpContext ctx) =>
        {
            if (!Authorized(ctx)) return Results.Unauthorized();
            double seconds = -1;
            try
            {
                var body = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
                seconds = D(body, "s");
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException) { /* se rechaza abajo */ }
            if (seconds < 0) return Results.BadRequest();
            var error = await NowPlaying.Seek(seconds);
            return error == null ? Results.Json(new { ok = true }) : Results.Json(new { error }, statusCode: 409);
        });

        // Compatibilidad con versiones anteriores de la app.
        app.MapGet("/api/system", async (HttpContext ctx) =>
            Authorized(ctx) ? Results.Json(new { stats = await SystemStats.Get(), timer = SleepTimer.Get() }) : Results.Unauthorized());

        app.MapGet("/api/timer", (HttpContext ctx) =>
            Authorized(ctx) ? Results.Json(new { timer = SleepTimer.Get() }) : Results.Unauthorized());

        app.MapPost("/api/timer", async (HttpContext ctx) =>
        {
            if (!Authorized(ctx)) return Results.Unauthorized();
            string action = ""; var minutes = 0;
            try
            {
                var body = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
                action = S(body, "action");
                minutes = I(body, "minutes");
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException) { /* se rechaza abajo */ }
            return SleepTimer.Start(action, minutes) ? Results.Json(new { ok = true, timer = SleepTimer.Get() }) : Results.BadRequest();
        });

        app.MapDelete("/api/timer", (HttpContext ctx) =>
        {
            if (!Authorized(ctx)) return Results.Unauthorized();
            SleepTimer.Stop();
            return Results.Json(new { ok = true, timer = SleepTimer.Get() });
        });

        // Abrir en la PC un enlace copiado en el iPhone (solo http/https)
        app.MapPost("/api/open", async (HttpContext ctx) =>
        {
            if (!Authorized(ctx)) return Results.Unauthorized();
            var url = "";
            try
            {
                var body = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
                url = S(body, "url");
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException) { /* se rechaza abajo */ }
            return url.Length <= 8192 && Apps.OpenUrl(url)
                ? Results.Json(new { ok = true })
                : Results.Json(new { error = "No es un enlace web" }, statusCode: 400);
        });

        // Captura a resolución completa, para guardarla en el iPhone
        app.MapGet("/api/screenshot", (HttpContext ctx) =>
        {
            if (!Authorized(ctx)) return Results.Unauthorized();
            var mons = ScreenCapture.Monitors();
            var mon = int.TryParse(ctx.Request.Query["mon"], out var i) ? mons.ElementAtOrDefault(i) ?? mons[0] : mons[0];
            try
            {
                using var cap = new ScreenCapture();
                var jpg = cap.Grab(mon, mon.W, 92, cursor: false);
                return Results.File(jpg, "image/jpeg", $"PC {DateTime.Now:yyyy-MM-dd HH.mm.ss}.jpg");
            }
            catch { return Results.Json(new { error = "No se pudo capturar la pantalla (¿está bloqueada?)" }, statusCode: 409); }
        });

        // Conectar o desconectar un dispositivo de audio Bluetooth emparejado (AirPods, parlante…)
        app.MapPost("/api/bluetooth/device", async (HttpContext ctx) =>
        {
            if (!Authorized(ctx)) return Results.Unauthorized();
            string name = ""; var connect = true;
            try
            {
                var body = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
                name = S(body, "name");
                connect = !body.TryGetProperty("connect", out var c) || c.ValueKind != JsonValueKind.False;
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException) { /* se rechaza abajo */ }
            // Conectar tarda varios segundos: fuera del hilo del pedido
            var error = await Task.Run(() => Audio.ConnectBluetooth(name, connect));
            var state = new { volume = Audio.Get(), outputs = Audio.Outputs(), bluetooth = await Bluetooth.Get(), btDevices = Audio.BluetoothDevices() };
            return error == null
                ? Results.Json(new { ok = true, state.volume, state.outputs, state.bluetooth, state.btDevices })
                : Results.Json(new { error, state.volume, state.outputs, state.bluetooth, state.btDevices }, statusCode: 409);
        });

        // El id de una salida trae llaves y puntos: va en el cuerpo, no en la ruta
        app.MapPost("/api/audio/output", async (HttpContext ctx) =>
        {
            if (!Authorized(ctx)) return Results.Unauthorized();
            var id = "";
            try
            {
                var body = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
                id = S(body, "id");
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException) { /* se rechaza abajo */ }
            var error = Audio.SetOutput(id);
            return error == null
                ? Results.Json(new { ok = true, volume = Audio.Get(), outputs = Audio.Outputs() })
                : Results.Json(new { error, volume = Audio.Get(), outputs = Audio.Outputs() }, statusCode: 409);
        });

        app.MapPost("/api/bluetooth/{state}", async (HttpContext ctx, string state) =>
        {
            if (!Authorized(ctx)) return Results.Unauthorized();
            if (state is not ("on" or "off")) return Results.NotFound();
            var error = await Bluetooth.Set(state == "on");
            return error == null
                ? Results.Json(new { ok = true, bluetooth = await Bluetooth.Get() })
                : Results.Json(new { error, bluetooth = await Bluetooth.Get() }, statusCode: 409);
        });

        app.MapGet("/api/clipboard", async (HttpContext ctx) =>
            Authorized(ctx) ? Results.Json(new { text = await ClipboardBridge.GetText() }) : Results.Unauthorized());

        app.MapPost("/api/clipboard", async (HttpContext ctx) =>
        {
            if (!Authorized(ctx)) return Results.Unauthorized();
            var body = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
            var text = body.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
            if (text.Length > 1_000_000) return Results.BadRequest();
            await ClipboardBridge.SetText(text);
            return Results.Json(new { ok = true });
        });

        app.Map("/ws", async ctx =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest || !Authorized(ctx)) { ctx.Response.StatusCode = 401; return; }
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            Track(+1);
            try { await ControlLoop(ws, ctx.RequestAborted); }
            catch (Exception) { /* desconexión */ }
            finally { Track(-1); }
        });

        app.Map("/stream", async ctx =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest || !Authorized(ctx)) { ctx.Response.StatusCode = 401; return; }
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            try { await StreamLoop(ws, ctx.RequestAborted); }
            catch (Exception) { /* desconexión */ }
        });

        await app.StartAsync();
    }

    public Task StopAsync() => _app?.StopAsync() ?? Task.CompletedTask;

    static bool IsLoopback(System.Net.IPAddress? ip) =>
        ip != null && System.Net.IPAddress.IsLoopback(ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip);

    static bool HttpAllowed(string path) =>
        path is "/setup.html" or "/ca.cer" or "/api/ping" or "/app.css" || path.StartsWith("/icons/", StringComparison.Ordinal);

    static void Track(int d) { Interlocked.Add(ref _clients, d); ClientsChanged?.Invoke(); }

    bool Authorized(HttpContext ctx)
    {
        string? t = ctx.Request.Query["t"];
        if (string.IsNullOrEmpty(t))
        {
            var h = ctx.Request.Headers.Authorization.ToString();
            if (h.StartsWith("Bearer ", StringComparison.Ordinal)) t = h[7..];
        }
        return !string.IsNullOrEmpty(t) &&
               CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(t), Encoding.UTF8.GetBytes(cfg.Token));
    }

    static async Task<string?> ReceiveText(WebSocket ws, byte[] buf, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        while (true)
        {
            var r = await ws.ReceiveAsync(buf, ct);
            if (r.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(buf, 0, r.Count);
            if (r.EndOfMessage) return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }
    }

    // ------------------------------------------------------------------ control (mouse/teclado)

    static async Task ControlLoop(WebSocket ws, CancellationToken ct)
    {
        var buf = new byte[16 * 1024];
        while (ws.State == WebSocketState.Open)
        {
            var text = await ReceiveText(ws, buf, ct);
            if (text == null) break;
            try { Handle(JsonDocument.Parse(text).RootElement); }
            catch (Exception) { /* mensaje inválido: se ignora */ }
        }
    }

    static int I(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.TryGetDouble(out var d) ? (int)Math.Round(d) : 0;
    static double D(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.TryGetDouble(out var d) ? d : 0;
    static string S(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    static void Handle(JsonElement m)
    {
        switch (S(m, "t"))
        {
            case "m": Input.MoveRelative(I(m, "dx"), I(m, "dy")); break;
            case "a":
            {
                var mons = ScreenCapture.Monitors();
                var mon = mons.ElementAtOrDefault(I(m, "mon")) ?? mons[0];
                Input.MoveAbsolute(mon.X + (int)(Math.Clamp(D(m, "x"), 0, 1) * (mon.W - 1)),
                    mon.Y + (int)(Math.Clamp(D(m, "y"), 0, 1) * (mon.H - 1)));
                break;
            }
            case "b": Input.Button(S(m, "b"), S(m, "a")); break;
            case "s": Input.Scroll(I(m, "dx"), I(m, "dy")); break;
            case "x": Input.Text(S(m, "s")); break;
            case "win": WindowSwitch.Next(S(m, "d") == "back"); break;
            case "vol": Audio.Set(I(m, "v"), null); break;
            case "mute": Audio.Set(null, m.TryGetProperty("m", out var mu) && mu.ValueKind == JsonValueKind.True); break;
            case "k":
                var mods = m.TryGetProperty("m", out var arr) && arr.ValueKind == JsonValueKind.Array
                    ? arr.EnumerateArray().Select(x => x.GetString() ?? "").ToList()
                    : [];
                Input.Press(S(m, "k"), mods);
                break;
        }
    }

    // ------------------------------------------------------------------ pantalla

    async Task StreamLoop(WebSocket ws, CancellationToken ct)
    {
        int mon = 0, width = 1280, quality = cfg.JpegQuality;
        var credits = 0;
        var settingsChanged = true;
        var gate = new SemaphoreSlim(0);
        var stateLock = new Lock();

        // Receptor: el cliente manda "n" (listo para otro frame) o JSON con ajustes.
        var receiver = Task.Run(async () =>
        {
            var buf = new byte[4096];
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var text = await ReceiveText(ws, buf, ct);
                if (text == null) break;
                lock (stateLock)
                {
                    if (text == "n") credits = Math.Min(credits + 1, 3);
                    else
                    {
                        try
                        {
                            var j = JsonDocument.Parse(text).RootElement;
                            if (j.TryGetProperty("mon", out _)) mon = I(j, "mon");
                            if (j.TryGetProperty("w", out _)) width = Math.Clamp(I(j, "w"), 320, 3840);
                            if (j.TryGetProperty("q", out _)) quality = Math.Clamp(I(j, "q"), 20, 95);
                            settingsChanged = true;
                            credits = Math.Max(credits, 1);
                        }
                        catch { }
                    }
                }
                gate.Release();
            }
            gate.Release();
        }, ct);

        using var cap = new ScreenCapture();
        byte[]? lastHash = null;
        var lastSent = DateTime.MinValue;

        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested && !receiver.IsCompleted)
        {
            int m, w, q; bool changed;
            lock (stateLock)
            {
                if (credits <= 0) { m = w = q = 0; changed = false; }
                else { m = mon; w = width; q = quality; changed = settingsChanged; settingsChanged = false; }
            }
            if (w == 0) { await gate.WaitAsync(1000, ct); continue; }

            var mons = ScreenCapture.Monitors();
            var monitor = mons.ElementAtOrDefault(m) ?? mons[0];
            if (changed)
            {
                var meta = JsonSerializer.SerializeToUtf8Bytes(
                    new { t = "meta", mon = monitor.Index, w = monitor.W, h = monitor.H, monitors = mons }, JsonSerializerOptions.Web);
                await ws.SendAsync(meta, WebSocketMessageType.Text, true, ct);
                lastHash = null;
            }

            byte[] jpg;
            try { jpg = cap.Grab(monitor, w, q); }
            catch { await Task.Delay(500, ct); continue; } // p. ej. escritorio seguro / bloqueo

            // Pantalla quieta: no reenviar el mismo frame (salvo un "latido" cada 2 s).
            var hash = SHA1.HashData(jpg);
            if (lastHash != null && hash.AsSpan().SequenceEqual(lastHash) && DateTime.UtcNow - lastSent < TimeSpan.FromSeconds(2))
            {
                await Task.Delay(50, ct);
                continue;
            }
            lastHash = hash;
            lock (stateLock) credits--;
            await ws.SendAsync(jpg, WebSocketMessageType.Binary, true, ct);
            lastSent = DateTime.UtcNow;
        }
    }
}
