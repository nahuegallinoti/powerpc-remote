using System.Runtime.InteropServices;

namespace PowerPC.Agent;

/// <summary>
/// Apagar y encender cada monitor por separado.
///
/// Windows solo sabe apagar todas las pantallas juntas (SC_MONITORPOWER), y por DDC/CI los monitores no vuelven
/// a prender. Lo que sí funciona con cualquier monitor: dejar de mandarle señal. Se desactiva su salida de video
/// (como en Configuración → Pantalla → "Desconectar esta pantalla") y el monitor entra en reposo solo; para
/// encenderlo se vuelve a activar con la misma posición, resolución y frecuencia que tenía.
///
/// El cambio no se guarda en la base de datos de Windows: si PowerPC se cierra o la PC se reinicia,
/// las pantallas vuelven a la configuración normal.
/// </summary>
public static class Screens
{
    /// <param name="Off">Apagada, sea sola (Detached) o porque se apagaron todas con "Apagar pantallas".</param>
    /// <param name="Detached">Apagada sola desde la app (sin señal).</param>
    /// <param name="Brightness">Brillo de 0 a 100; null si está apagada o el monitor no lo informa (sin DDC/CI).</param>
    /// <param name="Contrast">Contraste de 0 a 100; null en los mismos casos que el brillo.</param>
    /// <param name="PictureLock">
    /// Modo en el que el monitor suele bloquear brillo y contraste ("HDR activo", "Modo sRGB"), o null.
    /// Es un aviso: la app deja probar igual, porque no todos los monitores los bloquean.
    /// </param>
    public sealed record Info(string Id, string Name, string Resolution, bool Primary, bool Off, bool Detached,
        int? Brightness = null, int? Contrast = null, string? PictureLock = null);

    /// <summary>Lo necesario para volver a activar una pantalla apagada desde la app.</summary>
    /// <param name="ShiftX">Cuánto se corrió el resto del escritorio al apagarla (si era la principal).</param>
    sealed record Saved(string Name, PathInfo Path, ModeInfo? Source, ModeInfo? Target, int X, int ShiftX, int ShiftY);

    static readonly Lock Gate = new();
    static readonly Dictionary<string, Saved> OffScreens = [];

    public static List<Info> List()
    {
        var allOff = Display.IsOff;
        var gdi = new Dictionary<string, string>();
        List<Info> ordered;
        lock (Gate)
        {
            var list = new List<(int X, Info Info)>();
            if (Query(QDC_ONLY_ACTIVE_PATHS) is { } cfg)
            {
                foreach (var p in cfg.Paths)
                {
                    var id = Key(p);
                    if (GdiName(p) is { Length: > 0 } device) gdi[id] = device;
                    OffScreens.Remove(id); // se volvió a activar por otro lado (Win+P, Configuración…)
                    var src = Mode(cfg.Modes, p.source.modeInfoIdx);
                    int x = 0, y = 0, w = 0, h = 0;
                    if (src is { } s) { w = (int)s.SourceWidth; h = (int)s.SourceHeight; x = s.SourceX; y = s.SourceY; }
                    list.Add((x, new Info(id, FriendlyName(p), $"{w}×{h}", x == 0 && y == 0, allOff, false,
                        PictureLock: HdrOn(p) ? LockHdr : null)));
                }
            }
            foreach (var (id, s) in OffScreens)
                list.Add((s.X, new Info(id, s.Name, s.Source is { } m ? $"{m.SourceWidth}×{m.SourceHeight}" : "", false, true, true)));

            // De izquierda a derecha, como están sobre el escritorio; los nombres repetidos se numeran.
            ordered = list.OrderBy(e => e.X).Select(e => e.Info).ToList();
            for (var i = 0; i < ordered.Count; i++)
            {
                var n = ordered[i].Name;
                if (string.IsNullOrWhiteSpace(n) || ordered.Count(o => o.Name == n) > 1)
                    ordered[i] = ordered[i] with { Name = $"Pantalla {i + 1}" + (string.IsNullOrWhiteSpace(n) ? "" : $" · {n}") };
            }
        }

        // Brillo y contraste se piden fuera del candado (hablarle al monitor tarda) y solo a las pantallas
        // encendidas: un monitor en reposo no contesta, y la consulta podría despertarlo.
        if (!allOff)
            for (var i = 0; i < ordered.Count; i++)
                if (gdi.TryGetValue(ordered[i].Id, out var device))
                    ordered[i] = ordered[i] with
                    {
                        Brightness = Brightness.Get(ordered[i].Id, device, Brightness.VcpLuminance),
                        Contrast = Brightness.Get(ordered[i].Id, device, Brightness.VcpContrast),
                        PictureLock = ordered[i].PictureLock ?? (Brightness.IsSrgb(ordered[i].Id, device) ? LockSrgb : null),
                    };
        return ordered;
    }

    const string LockHdr = "HDR activo", LockSrgb = "Modo sRGB";

    /// <summary>Cambia el brillo o el contraste de una pantalla (0–100). Devuelve un mensaje de error o null si salió bien.</summary>
    /// <param name="code">Código VCP del ajuste (ver <see cref="Brightness.Code"/>).</param>
    public static string? SetPicture(string id, byte code, int percent)
    {
        if (Display.IsOff) return "Las pantallas están apagadas";
        string? device;
        bool hdr;
        lock (Gate)
        {
            if (Query(QDC_ONLY_ACTIVE_PATHS) is not { } cfg) return "No se pudo leer la configuración de pantallas";
            var idx = Array.FindIndex(cfg.Paths, p => Key(p) == id);
            if (idx < 0) return OffScreens.ContainsKey(id) ? "Esa pantalla está apagada" : "Esa pantalla ya no está conectada";
            device = GdiName(cfg.Paths[idx]);
            hdr = HdrOn(cfg.Paths[idx]);
        }
        if (string.IsNullOrEmpty(device)) return "No se encontró el monitor de esa pantalla";
        if (Brightness.Set(id, device, code, percent) != null) return null;
        if (hdr) return "El monitor no aplicó el cambio: con HDR activo lo bloquea";
        return Brightness.IsSrgb(id, device)
            ? "El monitor no aplicó el cambio: en modo sRGB lo bloquea"
            : "El monitor no aplicó el cambio: puede estar bloqueado por su modo de imagen";
    }

    /// <summary>Apaga una pantalla. Devuelve un mensaje de error o null si salió bien.</summary>
    public static string? TurnOff(string id)
    {
        lock (Gate)
        {
            if (Query(QDC_ONLY_ACTIVE_PATHS) is not { } cfg) return "No se pudo leer la configuración de pantallas";
            var idx = Array.FindIndex(cfg.Paths, p => Key(p) == id);
            if (idx < 0) return OffScreens.ContainsKey(id) ? null : "Esa pantalla ya no está conectada";
            if (cfg.Paths.Select(Key).Distinct().Count() < 2) return "Es la única pantalla encendida";

            var path = cfg.Paths[idx];
            var src = Mode(cfg.Modes, path.source.modeInfoIdx);

            var keep = cfg.Paths.Where((_, i) => i != idx).ToList();
            var (paths, modes) = Rebuild(keep, cfg.Modes);

            // Windows exige una pantalla en (0,0) (la principal). Si se apaga la principal, el escritorio
            // se corre para que la de más a la izquierda pase a ser la principal.
            int sx = 0, sy = 0;
            if (!modes.Any(m => m.infoType == MODE_INFO_TYPE_SOURCE && m.x == 0 && m.y == 0))
            {
                var first = modes.Where(m => m.infoType == MODE_INFO_TYPE_SOURCE).OrderBy(m => m.x).ThenBy(m => m.y).FirstOrDefault();
                (sx, sy) = (-first.x, -first.y);
                Shift(modes, sx, sy);
            }
            if (Apply(paths, modes) != 0) return "Windows no aceptó apagar esa pantalla";
            var saved = new Saved(FriendlyName(path), path, src, Mode(cfg.Modes, path.target.modeInfoIdx), src?.SourceX ?? 0, sx, sy);
            OffScreens[id] = saved;
            return null;
        }
    }

    /// <summary>
    /// Enciende una pantalla. Si estaban todas apagadas con "Apagar pantallas", se despiertan y se apagan
    /// las demás, para que quede encendida solo la que se tocó.
    /// </summary>
    public static string? TurnOn(string id)
    {
        if (!Display.IsOff) return Attach(id);
        Display.On();
        var error = Attach(id);
        string[] others;
        lock (Gate)
            others = Query(QDC_ONLY_ACTIVE_PATHS) is { } cfg ? [.. cfg.Paths.Select(Key).Distinct().Where(k => k != id)] : [];
        foreach (var other in others) error ??= TurnOff(other);
        return error;
    }

    /// <summary>Vuelve a activar una pantalla apagada sola desde la app.</summary>
    static string? Attach(string id)
    {
        lock (Gate)
        {
            if (!OffScreens.TryGetValue(id, out var saved)) return null; // ya estaba encendida
            if (Query(QDC_ONLY_ACTIVE_PATHS) is not { } cfg) return "No se pudo leer la configuración de pantallas";
            if (cfg.Paths.Any(p => Key(p) == id)) { OffScreens.Remove(id); return null; }

            var (paths, modes) = Rebuild(cfg.Paths.ToList(), cfg.Modes);
            Shift(modes, -saved.ShiftX, -saved.ShiftY); // deshace el corrimiento de cuando se apagó
            var path = saved.Path;
            path.flags |= DISPLAYCONFIG_PATH_ACTIVE;
            path.source.modeInfoIdx = Append(modes, saved.Source);
            path.target.modeInfoIdx = Append(modes, saved.Target);
            paths.Add(path);

            var r = Apply(paths, modes);
            // Plan B: si Windows no acepta la configuración guardada, se extiende el escritorio a todas las pantallas
            if (r != 0) r = SetDisplayConfig(0, null, 0, null, SDC_APPLY | SDC_TOPOLOGY_EXTEND);
            if (r != 0) return "Windows no aceptó encender esa pantalla";
            OffScreens.Remove(id);
            return null;
        }
    }

    /// <summary>Al cerrar PowerPC no deja pantallas apagadas.</summary>
    public static void RestoreAll()
    {
        string[] ids;
        lock (Gate) ids = [.. OffScreens.Keys];
        foreach (var id in ids) Attach(id);
    }

    // ------------------------------------------------------------------ armado de la configuración

    static void Shift(List<ModeInfo> modes, int dx, int dy)
    {
        if (dx == 0 && dy == 0) return;
        for (var i = 0; i < modes.Count; i++)
        {
            if (modes[i].infoType != MODE_INFO_TYPE_SOURCE) continue;
            var m = modes[i]; m.x += dx; m.y += dy; modes[i] = m;
        }
    }

    static ModeInfo? Mode(ModeInfo[] modes, uint idx) => idx < modes.Length ? modes[idx] : null;

    static uint Append(List<ModeInfo> modes, ModeInfo? m)
    {
        if (m is not { } mode) return MODE_IDX_INVALID;
        modes.Add(mode);
        return (uint)(modes.Count - 1);
    }

    /// <summary>Copia los caminos y solo los modos que usan, con los índices renumerados.</summary>
    static (List<PathInfo> Paths, List<ModeInfo> Modes) Rebuild(List<PathInfo> paths, ModeInfo[] modes)
    {
        var outModes = new List<ModeInfo>();
        var map = new Dictionary<uint, uint>();
        uint Remap(uint i)
        {
            if (i >= modes.Length) return MODE_IDX_INVALID;
            if (!map.TryGetValue(i, out var n)) { outModes.Add(modes[i]); n = (uint)(outModes.Count - 1); map[i] = n; }
            return n;
        }
        var outPaths = new List<PathInfo>();
        foreach (var p0 in paths)
        {
            var p = p0;
            p.source.modeInfoIdx = Remap(p.source.modeInfoIdx);
            p.target.modeInfoIdx = Remap(p.target.modeInfoIdx);
            outPaths.Add(p);
        }
        return (outPaths, outModes);
    }

    // Sin SDC_SAVE_TO_DATABASE: el cambio es temporal y Windows no lo recuerda tras reiniciar.
    static int Apply(List<PathInfo> paths, List<ModeInfo> modes) =>
        SetDisplayConfig((uint)paths.Count, [.. paths], (uint)modes.Count, [.. modes],
            SDC_APPLY | SDC_USE_SUPPLIED_DISPLAY_CONFIG | SDC_ALLOW_CHANGES);

    static string Key(PathInfo p) =>
        $"{p.target.adapterId.HighPart:x}{p.target.adapterId.LowPart:x8}-{p.target.id:x}";

    sealed record Config(PathInfo[] Paths, ModeInfo[] Modes);

    static Config? Query(uint flags)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (GetDisplayConfigBufferSizes(flags, out var np, out var nm) != 0) return null;
            var paths = new PathInfo[np];
            var modes = new ModeInfo[nm];
            var r = QueryDisplayConfig(flags, ref np, paths, ref nm, modes, IntPtr.Zero);
            if (r == ERROR_INSUFFICIENT_BUFFER) continue; // cambió la configuración entre las dos llamadas
            if (r != 0) return null;
            return new Config(paths[..(int)np], modes[..(int)nm]);
        }
        return null;
    }

    static string FriendlyName(PathInfo p)
    {
        var req = new TargetDeviceName
        {
            header = new DeviceInfoHeader
            {
                type = DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME,
                size = (uint)Marshal.SizeOf<TargetDeviceName>(),
                adapterId = p.target.adapterId,
                id = p.target.id,
            },
        };
        if (DisplayConfigGetDeviceInfo(ref req) != 0) return "";
        // Pantalla integrada de una notebook: Windows no le da nombre
        return string.IsNullOrWhiteSpace(req.monitorFriendlyDeviceName) && req.outputTechnology == OUTPUT_INTERNAL
            ? "Integrada" : req.monitorFriendlyDeviceName.Trim();
    }

    /// <summary>Nombre GDI de la salida (\\.\DISPLAY1…): es lo que une esta pantalla con su monitor físico para el brillo.</summary>
    static string? GdiName(PathInfo p)
    {
        var req = new SourceDeviceName
        {
            header = new DeviceInfoHeader
            {
                type = DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME,
                size = (uint)Marshal.SizeOf<SourceDeviceName>(),
                adapterId = p.source.adapterId,
                id = p.source.id,
            },
        };
        return DisplayConfigGetDeviceInfo(ref req) == 0 ? req.viewGdiDeviceName : null;
    }

    /// <summary>true si Windows tiene HDR ("color avanzado") activo en esa pantalla.</summary>
    static bool HdrOn(PathInfo p)
    {
        var req = new AdvancedColorInfo
        {
            header = new DeviceInfoHeader
            {
                type = DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO,
                size = (uint)Marshal.SizeOf<AdvancedColorInfo>(),
                adapterId = p.target.adapterId,
                id = p.target.id,
            },
        };
        return DisplayConfigGetDeviceInfo(ref req) == 0 && (req.value & ADVANCED_COLOR_ENABLED) != 0;
    }

    // ------------------------------------------------------------------ Win32 (CCD API)

    const uint DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO = 9, ADVANCED_COLOR_ENABLED = 0x2;
    const uint QDC_ONLY_ACTIVE_PATHS = 0x2;
    const uint SDC_TOPOLOGY_EXTEND = 0x4, SDC_USE_SUPPLIED_DISPLAY_CONFIG = 0x20,
        SDC_APPLY = 0x80, SDC_ALLOW_CHANGES = 0x400;
    const uint DISPLAYCONFIG_PATH_ACTIVE = 0x1, MODE_IDX_INVALID = 0xFFFFFFFF;
    const uint DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME = 1, DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME = 2;
    const uint OUTPUT_INTERNAL = 0x80000000;
    const uint MODE_INFO_TYPE_SOURCE = 1;
    const int ERROR_INSUFFICIENT_BUFFER = 122;

    [StructLayout(LayoutKind.Sequential)] struct Luid { public uint LowPart; public int HighPart; }
    [StructLayout(LayoutKind.Sequential)] struct Rational { public uint Numerator, Denominator; }

    [StructLayout(LayoutKind.Sequential)]
    struct PathSourceInfo { public Luid adapterId; public uint id, modeInfoIdx, statusFlags; }

    [StructLayout(LayoutKind.Sequential)]
    struct PathTargetInfo
    {
        public Luid adapterId;
        public uint id, modeInfoIdx, outputTechnology, rotation, scaling;
        public Rational refreshRate;
        public uint scanLineOrdering;
        public int targetAvailable;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PathInfo { public PathSourceInfo source; public PathTargetInfo target; public uint flags; }

    /// <summary>DISPLAYCONFIG_MODE_INFO (64 bytes). La unión se guarda tal cual; solo se leen los datos del modo de origen.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 64)]
    struct ModeInfo
    {
        [FieldOffset(0)] public uint infoType;
        [FieldOffset(4)] public uint id;
        [FieldOffset(8)] public Luid adapterId;
        // DISPLAYCONFIG_SOURCE_MODE: width, height, pixelFormat, position (x, y)
        [FieldOffset(16)] public uint width;
        [FieldOffset(20)] public uint height;
        [FieldOffset(28)] public int x;
        [FieldOffset(32)] public int y;
        [FieldOffset(56)] readonly ulong _pad; // fuerza el tamaño y la alineación de la unión

        public readonly uint SourceWidth => infoType == MODE_INFO_TYPE_SOURCE ? width : 0;
        public readonly uint SourceHeight => infoType == MODE_INFO_TYPE_SOURCE ? height : 0;
        public readonly int SourceX => infoType == MODE_INFO_TYPE_SOURCE ? x : 0;
        public readonly int SourceY => infoType == MODE_INFO_TYPE_SOURCE ? y : 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct DeviceInfoHeader { public uint type, size; public Luid adapterId; public uint id; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct TargetDeviceName
    {
        public DeviceInfoHeader header;
        public uint flags, outputTechnology;
        public ushort edidManufactureId, edidProductCodeId;
        public uint connectorInstance;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string monitorFriendlyDeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string monitorDevicePath;
    }

    [DllImport("user32.dll")] static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPaths, out uint numModes);
    [DllImport("user32.dll")]
    static extern int QueryDisplayConfig(uint flags, ref uint numPaths, [Out] PathInfo[] paths, ref uint numModes,
        [Out] ModeInfo[] modes, IntPtr topologyId);
    [DllImport("user32.dll")]
    static extern int SetDisplayConfig(uint numPaths, PathInfo[]? paths, uint numModes, ModeInfo[]? modes, uint flags);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SourceDeviceName
    {
        public DeviceInfoHeader header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string viewGdiDeviceName;
    }

    [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref TargetDeviceName req);
    [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref SourceDeviceName req);

    /// <summary>DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO: en <c>value</c>, bit 0 = HDR soportado, bit 1 = HDR activo.</summary>
    [StructLayout(LayoutKind.Sequential)]
    struct AdvancedColorInfo { public DeviceInfoHeader header; public uint value, colorEncoding, bitsPerColorChannel; }

    [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref AdvancedColorInfo req);
}
