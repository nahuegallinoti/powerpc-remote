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
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object endpoint);
    }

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
