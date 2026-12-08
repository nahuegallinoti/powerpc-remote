using System.Runtime.InteropServices;

namespace PowerPC.Agent;

/// <summary>
/// Brillo y contraste de cada monitor por DDC/CI (el mismo canal que usan los botones del monitor).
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
    /// true si el monitor está en el preset de color sRGB (VCP 0x14 = 1). En ese modo muchos monitores
    /// fijan brillo y contraste: aceptan la orden y no la aplican.
    /// </summary>
    public static bool IsSrgb(string id, string gdiDevice) => Fetch(id, gdiDevice, VcpColorPreset, raw: true) == 1;

    /// <param name="raw">true: el valor tal cual lo da el monitor; false: pasado a porcentaje.</param>
    static int? Fetch(string id, string gdiDevice, byte code, bool raw)
    {
        lock (Bus)
        {
            if (Cache.TryGetValue((id, code), out var c) && DateTime.UtcNow - c.At < (c.Value.HasValue ? Fresh : RetryFailed))
                return c.Value;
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
}
