using System.Runtime.InteropServices;

namespace PowerPC.Agent;

/// <summary>
/// Brillo, contraste y modo de color de cada monitor por DDC/CI (el mismo canal que usan los botones del monitor).
///
/// Se usan los códigos VCP directamente (0x10 luminancia, 0x12 contraste): anda en más monitores que
/// GetMonitorBrightness/GetMonitorContrast, que además exigen que el monitor declare bien sus capacidades.
/// El brillo de Windows (WMI) solo existe en pantallas integradas de notebook, no en monitores externos.
///
/// Cada orden DDC/CI tarda ~50 ms y el bus no admite dos a la vez: todo pasa por un único candado, y lo
/// leído se guarda unos segundos para que refrescar la lista de pantallas no le hable al monitor cada vez.
/// </summary>
public static class Brightness
{
    /// <summary>Ajustes de imagen que se pueden cambiar: nombre en la API → código VCP.</summary>
    public static byte? Code(string feature) => feature switch
    {
        "brightness" => VcpLuminance,
        "contrast" => VcpContrast,
        _ => null,
    };

    public const byte VcpLuminance = 0x10, VcpContrast = 0x12;
    const byte VcpColorPreset = 0x14;

    sealed record Cached(int? Value, DateTime At);

    static readonly Lock Bus = new();
    static readonly Dictionary<(string Id, byte Code), Cached> Cache = [];
    static readonly Dictionary<(string Id, byte Code), uint> Scale = []; // valor máximo de cada ajuste en cada monitor
    static readonly TimeSpan Fresh = TimeSpan.FromSeconds(15), RetryFailed = TimeSpan.FromMinutes(1);

    /// <summary>Pausa entre órdenes seguidas: el estándar DDC/CI pide esperar al menos 40–50 ms.</summary>
    const int Pause = 50;

    /// <summary>Valor de 0 a 100, o null si el monitor no responde por DDC/CI.</summary>
    /// <param name="id">Id de la pantalla (el de <see cref="Screens"/>), para la caché.</param>
    /// <param name="gdiDevice">Nombre GDI de la salida, p. ej. \\.\DISPLAY1.</param>
    public static int? Get(string id, string gdiDevice, byte code) => Fetch(id, gdiDevice, code, raw: false);

    /// <summary>
    /// true si el monitor está en el modo de color sRGB (VCP 0x14 = 1). En ese modo muchos monitores
    /// fijan brillo y contraste: aceptan la orden y no la aplican.
    /// </summary>
    public static bool IsSrgb(string id, string gdiDevice) => CurrentPreset(id, gdiDevice) == 1;

    // ------------------------------------------------------------------ modo de color (VCP 0x14)

    /// <summary>Código del modo de color activo, o null si el monitor no lo informa.</summary>
    public static int? CurrentPreset(string id, string gdiDevice) => Fetch(id, gdiDevice, VcpColorPreset, raw: true);

    static readonly Lock PresetsGate = new();
    static readonly Dictionary<string, (List<ColorPreset>? List, DateTime At)> PresetLists = [];
    static readonly HashSet<string> PresetsLoading = [];

    /// <summary>
    /// Modos de color que el monitor dice aceptar, o null si todavía no se sabe o no los declara.
    /// Salen de su "cadena de capacidades", que tarda más de un segundo en llegar: se pide una sola vez
    /// y en segundo plano, así la lista de pantallas no espera; la app los recibe en el refresco siguiente.
    /// </summary>
    public static List<ColorPreset>? Presets(string id, string gdiDevice)
    {
        lock (PresetsGate)
        {
            if (PresetLists.TryGetValue(id, out var known) && (known.List != null || DateTime.UtcNow - known.At < RetryFailed))
                return known.List;
            if (!PresetsLoading.Add(id)) return null;
        }
        Task.Run(() =>
        {
            List<ColorPreset>? list = null;
            try
            {
                lock (Bus)
                    WithMonitors(gdiDevice, h => { if (list == null && ParsePresets(Capabilities(h)) is { Count: > 0 } found) list = found; });
            }
            catch { /* sin respuesta: se reintenta más tarde */ }
            lock (PresetsGate)
            {
                PresetLists[id] = (list, DateTime.UtcNow);
                PresetsLoading.Remove(id);
            }
        });
        return null;
    }

    /// <summary>Cambia el modo de color y espera a que el monitor lo confirme. false si no lo aplicó.</summary>
    public static bool SetPreset(string id, string gdiDevice, int code)
    {
        var ok = false;
        lock (Bus)
        {
            WithMonitors(gdiDevice, h =>
            {
                var sent = SetVCPFeature(h, VcpColorPreset, (uint)code);
                if (!sent) { Thread.Sleep(Pause); sent = SetVCPFeature(h, VcpColorPreset, (uint)code); }
                // El monitor tarda uno o dos segundos en cambiar de modo, y mientras tanto informa el anterior
                for (var attempt = 0; sent && !ok && attempt < 8; attempt++)
                {
                    Thread.Sleep(400);
                    ok = Read(h, VcpColorPreset) is { } r && r.Cur == code;
                }
            });
        }
        Forget(id); // cada modo guarda su propio brillo y contraste
        return ok;
    }

    /// <summary>Nombres del estándar MCCS para VCP 0x14. Los demás códigos son propios de cada fabricante.</summary>
    static string PresetName(int code) => code switch
    {
        0x01 => "sRGB",
        0x02 => "Nativo del monitor",
        0x03 => "4000 K (muy cálido)",
        0x04 => "5000 K (cálido)",
        0x05 => "6500 K (neutro)",
        0x06 => "7500 K (frío)",
        0x07 => "8200 K (frío)",
        0x08 => "9300 K (muy frío)",
        0x09 => "10000 K (muy frío)",
        0x0A => "11500 K (muy frío)",
        0x0B => "Usuario 1",
        0x0C => "Usuario 2",
        0x0D => "Usuario 3",
        _ => $"Modo {code:X2} (propio del monitor)",
    };

    /// <summary>
    /// Saca de la cadena de capacidades los valores que el monitor acepta para VCP 0x14.
    /// Formato: <c>…vcp(10 12 14(01 05 08 0B) 16 …)…</c>; algunos códigos traen su lista entre paréntesis.
    /// </summary>
    static List<ColorPreset> ParsePresets(string? caps)
    {
        var list = new List<ColorPreset>();
        if (caps == null) return list;
        var i = caps.IndexOf("vcp(", StringComparison.OrdinalIgnoreCase);
        if (i < 0) return list;
        for (i += 4; i < caps.Length && caps[i] != ')';)
        {
            var start = i;
            while (i < caps.Length && Uri.IsHexDigit(caps[i])) i++;
            if (i == start) { i++; continue; } // espacio u otro separador
            var code = caps[start..i];
            while (i < caps.Length && caps[i] == ' ') i++;
            if (i >= caps.Length || caps[i] != '(') continue; // código sin lista de valores

            var depth = 0;
            var from = i + 1;
            do { depth += caps[i] == '(' ? 1 : caps[i] == ')' ? -1 : 0; i++; } while (i < caps.Length && depth > 0);
            if (!code.Equals("14", StringComparison.OrdinalIgnoreCase)) continue;

            foreach (var token in caps[from..(i - 1)].Split(' ', StringSplitOptions.RemoveEmptyEntries))
                if (int.TryParse(token, System.Globalization.NumberStyles.HexNumber, null, out var value) && list.All(p => p.Code != value))
                    list.Add(new ColorPreset(value, PresetName(value)));
            break;
        }
        return list;
    }

    /// <summary>Cadena de capacidades del monitor (texto ASCII), o null si no contesta.</summary>
    static string? Capabilities(IntPtr monitor)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (GetCapabilitiesStringLength(monitor, out var length) && length > 0)
            {
                var buffer = new byte[length];
                if (CapabilitiesRequestAndCapabilitiesReply(monitor, buffer, length))
                    return System.Text.Encoding.ASCII.GetString(buffer).TrimEnd('\0');
            }
            Thread.Sleep(Pause);
        }
        return null;
    }

    /// <summary>Olvida lo leído de una pantalla, p. ej. al cambiar el HDR: en el otro modo los valores son otros.</summary>
    public static void Forget(string id)
    {
        lock (Bus)
        {
            foreach (var key in Cache.Keys.Where(k => k.Id == id).ToList()) Cache.Remove(key);
            // Tras cambiar de modo el monitor tarda unos segundos en volver a contestar bien (medido: ~3,5 s):
            // mientras tanto lo leído vale solo un momento, en vez de darlo por bueno o por sin DDC/CI.
            Unsettled[id] = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        }
    }

    static readonly Dictionary<string, DateTime> Unsettled = [];
    static readonly TimeSpan RetrySoon = TimeSpan.FromSeconds(2);

    /// <param name="raw">true: el valor tal cual lo da el monitor; false: pasado a porcentaje.</param>
    static int? Fetch(string id, string gdiDevice, byte code, bool raw)
    {
        lock (Bus)
        {
            if (Cache.TryGetValue((id, code), out var c))
            {
                // Lo leído mientras el monitor cambia de modo puede fallar o traer el valor del modo anterior
                var ttl = Unsettled.TryGetValue(id, out var until) && c.At < until ? RetrySoon
                    : c.Value.HasValue ? Fresh : RetryFailed;
                if (DateTime.UtcNow - c.At < ttl) return c.Value;
            }
            int? value = null;
            WithMonitors(gdiDevice, h =>
            {
                if (value != null || Read(h, code) is not { } r) return;
                if (raw) { value = (int)r.Cur; return; }
                value = (int)Math.Round(Math.Min(r.Cur, r.Max) * 100.0 / r.Max);
                Scale[(id, code)] = r.Max;
            });
            Cache[(id, code)] = new Cached(value, DateTime.UtcNow);
            return value;
        }
    }

    /// <summary>Cambia el ajuste (0–100). Devuelve el valor aplicado, o null si el monitor no lo aceptó.</summary>
    public static int? Set(string id, string gdiDevice, byte code, int percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        lock (Bus)
        {
            var ok = false;
            WithMonitors(gdiDevice, h =>
            {
                // El máximo del monitor no cambia: se lee una sola vez, así arrastrar el control responde más rápido
                if (!Scale.TryGetValue((id, code), out var max))
                {
                    if (Read(h, code) is not { } before) return;
                    Scale[(id, code)] = max = before.Max;
                    Thread.Sleep(Pause);
                }
                var raw = (uint)Math.Round(percent * max / 100.0);
                var sent = SetVCPFeature(h, code, raw);
                if (!sent) { Thread.Sleep(Pause); sent = SetVCPFeature(h, code, raw); }
                if (!sent) return;
                // Algunos monitores dicen que sí y no hacen nada (p. ej. con HDR activo): se confirma leyendo.
                Thread.Sleep(Pause);
                if (Read(h, code) is not { } after || Math.Abs((int)after.Cur - (int)raw) <= 1) ok = true;
            });
            // Si falló, la próxima consulta vuelve a leer el valor real del monitor
            Cache[(id, code)] = new Cached(ok ? percent : null, ok ? DateTime.UtcNow : DateTime.MinValue);
            return ok ? percent : null;
        }
    }

    /// <summary>Lee un código VCP. Las lecturas DDC/CI a veces fallan sueltas: se reintenta.</summary>
    static (uint Cur, uint Max)? Read(IntPtr monitor, byte code)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (GetVCPFeatureAndVCPFeatureReply(monitor, code, IntPtr.Zero, out var cur, out var max) && max > 0)
                return (cur, max);
            Thread.Sleep(Pause);
        }
        return null;
    }

    /// <summary>Ejecuta la acción sobre cada monitor físico de esa salida (más de uno si está duplicada).</summary>
    static void WithMonitors(string gdiDevice, Action<IntPtr> action)
    {
        var hMonitor = IntPtr.Zero;
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr h, IntPtr _, ref Rect _, IntPtr _) =>
        {
            var info = new MonitorInfoEx { cbSize = (uint)Marshal.SizeOf<MonitorInfoEx>() };
            if (!GetMonitorInfo(h, ref info) || !string.Equals(info.szDevice, gdiDevice, StringComparison.OrdinalIgnoreCase)) return true;
            hMonitor = h;
            return false;
        }, IntPtr.Zero);
        if (hMonitor == IntPtr.Zero) return;

        if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hMonitor, out var n) || n == 0) return;
        var physical = new PhysicalMonitor[n];
        if (!GetPhysicalMonitorsFromHMONITOR(hMonitor, n, physical)) return;
        try { foreach (var p in physical) action(p.hPhysicalMonitor); }
        finally { DestroyPhysicalMonitors(n, physical); }
    }

    // ------------------------------------------------------------------ Win32

    delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref Rect rect, IntPtr data);

    [StructLayout(LayoutKind.Sequential)] struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MonitorInfoEx
    {
        public uint cbSize;
        public Rect rcMonitor, rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PhysicalMonitor
    {
        public IntPtr hPhysicalMonitor;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szDescription;
    }

    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc fn, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfoEx info);
    [DllImport("dxva2.dll")] static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, out uint count);
    [DllImport("dxva2.dll")] static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, uint count, [Out] PhysicalMonitor[] monitors);
    [DllImport("dxva2.dll")] static extern bool DestroyPhysicalMonitors(uint count, PhysicalMonitor[] monitors);
    [DllImport("dxva2.dll")] static extern bool GetVCPFeatureAndVCPFeatureReply(IntPtr monitor, byte code, IntPtr type, out uint current, out uint maximum);
    [DllImport("dxva2.dll")] static extern bool SetVCPFeature(IntPtr monitor, byte code, uint value);
    [DllImport("dxva2.dll")] static extern bool GetCapabilitiesStringLength(IntPtr monitor, out uint length);
    [DllImport("dxva2.dll")] static extern bool CapabilitiesRequestAndCapabilitiesReply(IntPtr monitor, [Out] byte[] buffer, uint length);
}

/// <summary>Un modo de color del monitor (sRGB, una temperatura de color, un modo de usuario…).</summary>
/// <param name="Code">Valor de VCP 0x14 que lo selecciona.</param>
public sealed record ColorPreset(int Code, string Name);
