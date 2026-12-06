using System.Runtime.InteropServices;

namespace PowerPC.Agent;

/// <summary>
/// Apagado/encendido de monitores. Primero por DDC/CI (le ordena al monitor que entre en reposo por el cable de video):
/// queda apagado de verdad y no se despierta solo por vibraciones del mouse. Si el monitor no soporta DDC/CI,
/// se usa el apagado de Windows (SC_MONITORPOWER), que cualquier movimiento de mouse revierte.
/// </summary>
public static class Display
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PHYSICAL_MONITOR { public IntPtr h; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string desc; }
    delegate bool EnumProc(IntPtr hMon, IntPtr hdc, IntPtr rect, IntPtr data);

    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, EnumProc cb, IntPtr data);
    [DllImport("dxva2.dll")] static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr h, out uint n);
    [DllImport("dxva2.dll")] static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr h, uint n, [Out] PHYSICAL_MONITOR[] arr);
    [DllImport("dxva2.dll")] static extern bool GetVCPFeatureAndVCPFeatureReply(IntPtr h, byte code, IntPtr type, out uint cur, out uint max);
    [DllImport("dxva2.dll")] static extern bool SetVCPFeature(IntPtr h, byte code, uint value);
    [DllImport("dxva2.dll")] static extern bool DestroyPhysicalMonitors(uint n, PHYSICAL_MONITOR[] arr);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr w, IntPtr l);

    const byte VCP_POWER = 0xD6;
    const uint POWER_ON = 1, POWER_OFF = 4; // 4 = DPMS off (se puede volver a encender por DDC)

    static readonly Lock Gate = new();
    static bool _softOff; // apagado por Windows (sin DDC)

    static void ForEachMonitor(Action<IntPtr> act)
    {
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (h, _, _, _) =>
        {
            if (!GetNumberOfPhysicalMonitorsFromHMONITOR(h, out var n) || n == 0) return true;
            var arr = new PHYSICAL_MONITOR[n];
            if (!GetPhysicalMonitorsFromHMONITOR(h, n, arr)) return true;
            try { foreach (var m in arr) act(m.h); }
            finally { DestroyPhysicalMonitors(n, arr); }
            return true;
        }, IntPtr.Zero);
    }

    /// <summary>true si algún monitor está apagado (según DDC/CI o el último apagado por Windows).</summary>
    public static bool IsOff
    {
        get
        {
            lock (Gate)
            {
                var off = false;
                ForEachMonitor(h =>
                {
                    if (GetVCPFeatureAndVCPFeatureReply(h, VCP_POWER, IntPtr.Zero, out var cur, out _) && cur != POWER_ON) off = true;
                });
                return off || _softOff;
            }
        }
    }

    public static void Off()
    {
        lock (Gate)
        {
            var any = false;
            ForEachMonitor(h => { if (SetVCPFeature(h, VCP_POWER, POWER_OFF)) any = true; });
            if (!any)
            {
                _softOff = true;
                PostMessage(0xFFFF, 0x0112 /* WM_SYSCOMMAND */, 0xF170 /* SC_MONITORPOWER */, 2);
            }
        }
    }

    public static void On()
    {
        lock (Gate)
        {
            _softOff = false;
            ForEachMonitor(h => SetVCPFeature(h, VCP_POWER, POWER_ON));
            PostMessage(0xFFFF, 0x0112, 0xF170, -1);
            // Un movimiento mínimo despierta la pantalla si se había apagado por Windows
            Input.MoveRelative(1, 0);
            Input.MoveRelative(-1, 0);
        }
    }
}
