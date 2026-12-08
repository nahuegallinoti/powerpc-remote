using System.Runtime.InteropServices;

namespace PowerPC.Agent;

/// <summary>Volumen maestro del dispositivo de salida predeterminado (Core Audio).</summary>
public static class Audio
{
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class MMDeviceEnumeratorCom;

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
    }

    [ComImport, Guid("2A07407E-6497-4A18-9787-32F79BD0D98F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDeviceTopology
    {
        [PreserveSig] int GetConnectorCount(out uint count);
        [PreserveSig] int GetConnector(uint index, out IConnector connector);
    }

    [ComImport, Guid("9C2C4058-23F5-41DE-877A-DF3AF236A09E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IConnector
    {
        [PreserveSig] int GetType(out int type);
        [PreserveSig] int GetDataFlow(out int flow);
        [PreserveSig] int ConnectTo(IConnector other);
        [PreserveSig] int Disconnect();
        [PreserveSig] int IsConnected(out int connected);
        [PreserveSig] int GetConnectedTo(out IConnector other);
        [PreserveSig] int GetConnectorIdConnectedTo([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetDeviceIdConnectedTo([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }

    /// <summary>Control del controlador de audio (kernel streaming) al que pertenece una salida.</summary>
    [ComImport, Guid("28F54685-06FD-11D2-B27A-00A0C9223196"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IKsControl
    {
        [PreserveSig] int KsProperty(ref KsPropertyId property, int propertySize, IntPtr data, int dataSize, out int returned);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct KsPropertyId { public Guid set; public int id, flags; }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object endpoint);
        [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out int state);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PropertyKey { public Guid fmtid; public uint pid; }

    /// <summary>PROPVARIANT: solo se leen textos (VT_LPWSTR) y enteros (VT_UI4).</summary>
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    struct PropVariant
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public IntPtr pointer;
        [FieldOffset(8)] public uint number;
    }

    [DllImport("ole32.dll")] static extern int PropVariantClear(ref PropVariant value);

    /// <summary>
    /// IPolicyConfig: la interfaz (no documentada, pero estable desde Windows 7) con la que el propio
    /// panel de sonido cambia el dispositivo predeterminado. Solo se usa SetDefaultEndpoint; los métodos
    /// anteriores están para respetar el orden de la tabla.
    /// </summary>
    [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat();
        [PreserveSig] int GetDeviceFormat();
        [PreserveSig] int ResetDeviceFormat();
        [PreserveSig] int SetDeviceFormat();
        [PreserveSig] int GetProcessingPeriod();
        [PreserveSig] int SetProcessingPeriod();
        [PreserveSig] int GetShareMode();
        [PreserveSig] int SetShareMode();
        [PreserveSig] int GetPropertyValue();
        [PreserveSig] int SetPropertyValue();
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string deviceId, int role);
    }

    [ComImport, Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")]
    class PolicyConfigClient;

    // ------------------------------------------------------------------ salidas de sonido

    /// <param name="Name">"Auriculares"; <paramref name="Detail"/> es la placa: "Realtek USB Audio".</param>
    /// <param name="Kind">Para el ícono: headphones, speaker, digital o display.</param>
    public sealed record Output(string Id, string Name, string Detail, string Kind, bool Current);

    static PropertyKey FriendlyName = new() { fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), pid = 14 };
    static PropertyKey FormFactor = new() { fmtid = new Guid("1DA5D803-D492-4EDD-8C23-E0C0FFEE7F0E"), pid = 0 };

    /// <summary>Dispositivos de salida activos, como en la lista "Salida de sonido" de Windows.</summary>
    public static List<Output> Outputs()
    {
        var list = new List<Output>();
        try
        {
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            var current = enumerator.GetDefaultAudioEndpoint(0, 1, out var def) == 0 && def.GetId(out var defId) == 0 ? defId : null;
            if (enumerator.EnumAudioEndpoints(0 /* eRender */, 1 /* DEVICE_STATE_ACTIVE */, out var devices) != 0) return list;
            devices.GetCount(out var count);
            for (uint i = 0; i < count; i++)
            {
                if (devices.Item(i, out var device) != 0 || device.GetId(out var id) != 0) continue;
                string full = "", kind = "speaker";
                if (device.OpenPropertyStore(0 /* STGM_READ */, out var store) == 0)
                {
                    if (store.GetValue(ref FriendlyName, out var name) == 0)
                    {
                        if (name.vt == 31 /* VT_LPWSTR */) full = Marshal.PtrToStringUni(name.pointer) ?? "";
                        PropVariantClear(ref name);
                    }
                    if (store.GetValue(ref FormFactor, out var form) == 0)
                    {
                        if (form.vt == 19 /* VT_UI4 */)
                            kind = form.number switch { 3 or 5 => "headphones", 8 => "digital", 9 => "display", _ => "speaker" };
                        PropVariantClear(ref form);
                    }
                }
                // "Auriculares (Realtek USB Audio)" → nombre y placa por separado
                var cut = full.EndsWith(')') ? full.LastIndexOf(" (", StringComparison.Ordinal) : -1;
                var (title, detail) = cut > 0 ? (full[..cut], full[(cut + 2)..^1]) : (full, "");
                list.Add(new Output(id, title.Length > 0 ? title : "Salida de sonido", detail, kind, id == current));
            }
        }
        catch { /* sin servicio de audio */ }
        return list;
    }

    /// <summary>
    /// Elige la salida predeterminada, también para llamadas, igual que al elegirla en Windows.
    /// Solo acepta una salida activa de la lista. Devuelve un mensaje de error o null si salió bien.
    /// </summary>
    public static string? SetOutput(string id)
    {
        if (Outputs().All(o => o.Id != id)) return "Esa salida ya no está disponible";
        try
        {
            var policy = (IPolicyConfig)new PolicyConfigClient();
            for (var role = 0; role < 3; role++) // consola, multimedia y comunicaciones
                if (policy.SetDefaultEndpoint(id, role) != 0) return "Windows no aceptó cambiar la salida";
            return null;
        }
        catch { return "Windows no aceptó cambiar la salida"; }
    }

    // ------------------------------------------------------------------ audio Bluetooth (AirPods, auriculares, parlantes)

    /// <param name="Name">Nombre del dispositivo emparejado; también lo identifica.</param>
    public sealed record BtDevice(string Name, bool Connected);

    static PropertyKey InterfaceName = new() { fmtid = new Guid("026E516E-B814-414B-83CD-856D6FEF4822"), pid = 2 };
    static readonly Guid BtAudioSet = new("7FA06C40-B8F6-4C7E-8556-E8C33A12E54D"); // KSPROPSETID_BtAudio
    const int BtReconnect = 0, BtDisconnect = 1;                                    // KSPROPERTY_ONESHOT_*

    /// <summary>
    /// Entradas y salidas de audio que pertenecen a dispositivos Bluetooth emparejados, estén o no conectados.
    /// Windows las conserva como "desconectadas" cuando el dispositivo no está; cada dispositivo tiene varias
    /// (estéreo, manos libres, micrófono), así que se agrupan por nombre.
    /// </summary>
    static List<(string Name, bool Active, IMMDevice Filter)> BtEndpoints()
    {
        var found = new List<(string, bool, IMMDevice)>();
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
        if (enumerator.EnumAudioEndpoints(2 /* eAll */, 1 | 8 /* activas y desconectadas */, out var devices) != 0) return found;
        devices.GetCount(out var count);
        var topologyId = typeof(IDeviceTopology).GUID;
        for (uint i = 0; i < count; i++)
        {
            try
            {
                if (devices.Item(i, out var endpoint) != 0) continue;
                if (endpoint.Activate(ref topologyId, 23, IntPtr.Zero, out var t) != 0) continue;
                if (((IDeviceTopology)t).GetConnector(0, out var connector) != 0) continue;
                // El controlador del otro lado: los de Bluetooth cuelgan de BTHENUM (clásico) o BTHHFENUM (manos libres)
                if (connector.GetDeviceIdConnectedTo(out var filterId) != 0 || !filterId.Contains("bth", StringComparison.OrdinalIgnoreCase)) continue;
                if (enumerator.GetDevice(filterId, out var filter) != 0) continue;

                var name = "";
                if (endpoint.OpenPropertyStore(0, out var store) == 0 && store.GetValue(ref InterfaceName, out var value) == 0)
                {
                    if (value.vt == 31) name = Marshal.PtrToStringUni(value.pointer) ?? "";
                    PropVariantClear(ref value);
                }
                // Windows agrega el perfil al nombre: "AirPods Pro Stereo", "AirPods Pro Hands-Free AG Audio"
                foreach (var suffix in new[] { " Hands-Free AG Audio", " Hands-Free AG", " Hands-Free", " Stereo" })
                    if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) { name = name[..^suffix.Length]; break; }
                endpoint.GetState(out var state);
                if (name.Length > 0) found.Add((name.Trim(), state == 1, filter));
            }
            catch { /* una salida que no se puede consultar no frena a las demás */ }
        }
        return found;
    }

    /// <summary>Dispositivos de audio Bluetooth emparejados con la PC, con los conectados primero.</summary>
    public static List<BtDevice> BluetoothDevices()
    {
        try
        {
            return [.. BtEndpoints().GroupBy(e => e.Name).Select(g => new BtDevice(g.Key, g.Any(e => e.Active)))
                .OrderByDescending(d => d.Connected).ThenBy(d => d.Name)];
        }
        catch { return []; }
    }

    /// <summary>
    /// Conecta o desconecta un dispositivo de audio Bluetooth ya emparejado, como el botón "Conectar" de Windows.
    /// Se le pide al controlador de cada perfil del dispositivo, y se espera a que Windows lo vea conectado.
    /// Devuelve un mensaje de error o null si salió bien.
    /// </summary>
    public static string? ConnectBluetooth(string name, bool connect)
    {
        try
        {
            var filters = BtEndpoints().Where(e => e.Name == name).Select(e => e.Filter).ToList();
            if (filters.Count == 0) return "Ese dispositivo ya no está emparejado";
            var controlId = typeof(IKsControl).GUID;
            var asked = false;
            foreach (var filter in filters)
            {
                if (filter.Activate(ref controlId, 23, IntPtr.Zero, out var c) != 0) continue;
                var property = new KsPropertyId { set = BtAudioSet, id = connect ? BtReconnect : BtDisconnect, flags = 1 /* KSPROPERTY_TYPE_GET */ };
                asked |= ((IKsControl)c).KsProperty(ref property, Marshal.SizeOf<KsPropertyId>(), IntPtr.Zero, 0, out _) == 0;
            }
            if (!asked) return connect ? "No se pudo pedir la conexión" : "No se pudo pedir la desconexión";

            // Conectar tarda unos segundos; si el dispositivo no está cerca o está en uso por otro equipo, no llega nunca
            for (var attempt = 0; attempt < 20; attempt++)
            {
                Thread.Sleep(400);
                if (BluetoothDevices().FirstOrDefault(d => d.Name == name)?.Connected == connect) return null;
            }
            return connect ? "No se conectó: revisá que esté encendido y cerca de la PC" : "No se desconectó";
        }
        catch { return "Windows no permitió cambiar la conexión"; }
    }

    // ------------------------------------------------------------------ volumen

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int GetChannelCount(out uint count);
        [PreserveSig] int SetMasterVolumeLevel(float levelDb, ref Guid ctx);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid ctx);
        [PreserveSig] int GetMasterVolumeLevel(out float levelDb);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint channel, float levelDb, ref Guid ctx);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid ctx);
        [PreserveSig] int GetChannelVolumeLevel(uint channel, out float levelDb);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid ctx);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    public sealed record State(int Level, bool Muted);

    static T? With<T>(Func<IAudioEndpointVolume, T> f)
    {
        try
        {
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            if (enumerator.GetDefaultAudioEndpoint(0 /* eRender */, 1 /* eMultimedia */, out var device) != 0) return default;
            var iid = typeof(IAudioEndpointVolume).GUID;
            if (device.Activate(ref iid, 23 /* CLSCTX_ALL */, IntPtr.Zero, out var o) != 0) return default;
            return f((IAudioEndpointVolume)o);
        }
        catch { return default; } // sin dispositivo de audio
    }

    public static State? Get() => With(v =>
    {
        v.GetMasterVolumeLevelScalar(out var level);
        v.GetMute(out var muted);
        return new State((int)Math.Round(level * 100), muted);
    });

    public static State? Set(int? level, bool? muted) => With(v =>
    {
        var ctx = Guid.Empty;
        if (level is { } l)
        {
            v.SetMasterVolumeLevelScalar(Math.Clamp(l, 0, 100) / 100f, ref ctx);
            if (l > 0 && muted == null) v.SetMute(false, ref ctx); // subir el volumen quita el silencio
        }
        if (muted is { } m) v.SetMute(m, ref ctx);
        v.GetMasterVolumeLevelScalar(out var cur);
        v.GetMute(out var mu);
        return new State((int)Math.Round(cur * 100), mu);
    });
}

/// <summary>Portapapeles de Windows (requiere el hilo STA de la interfaz).</summary>
public static class ClipboardBridge
{
    public static Task<string> GetText() => UiThread.Run(() => Clipboard.ContainsText() ? Clipboard.GetText() : "");
    public static Task<bool> SetText(string text) => UiThread.Run(() =>
    {
        if (string.IsNullOrEmpty(text)) Clipboard.Clear(); else Clipboard.SetText(text);
        return true;
    });
}

/// <summary>Ejecuta código en el hilo de la interfaz (bandeja), que tiene bucle de mensajes y es STA.</summary>
public static class UiThread
{
    public static SynchronizationContext? Context { get; set; }

    public static void Post(Action a)
    {
        if (Context != null) Context.Post(_ => a(), null); else a();
    }

    public static Task<T> Run<T>(Func<T> f)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() =>
        {
            try { tcs.SetResult(f()); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        return tcs.Task;
    }
}
