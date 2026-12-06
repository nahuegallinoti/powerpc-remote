using System.Runtime.InteropServices;

namespace PowerPC.Agent;

/// <summary>
/// Apagado/encendido de pantalla.
///
/// Se usa el apagado de Windows (SC_MONITORPOWER): funciona con cualquier monitor y vuelve a prender siempre.
/// Problema conocido: Windows prende la pantalla ante el menor movimiento del mouse, y los mouse gamer
/// reportan micro-movimientos aunque nadie los toque. Por eso, mientras la pantalla está apagada desde la app,
/// un hook de bajo nivel descarta los movimientos físicos del mouse. Un clic, la rueda o cualquier tecla
/// en la PC la vuelven a prender normalmente; también el botón "Encender pantalla" del iPhone o de la bandeja.
///
/// (Se probó DDC/CI: el monitor se apagaba pero no respondía a la orden de encender.)
/// </summary>
public static class Display
{
    delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    struct MSLLHOOKSTRUCT { public int x, y; public uint mouseData, flags, time; public IntPtr extra; }
    [StructLayout(LayoutKind.Sequential)]
    struct KBDLLHOOKSTRUCT { public uint vk, scan, flags, time; public IntPtr extra; }

    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetWindowsHookEx(int id, HookProc fn, IntPtr mod, uint thread);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr h, int code, IntPtr w, IntPtr l);
    [DllImport("kernel32.dll")] static extern IntPtr GetModuleHandle(string? name);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr w, IntPtr l);

    const int WH_KEYBOARD_LL = 13, WH_MOUSE_LL = 14;
    const int WM_MOUSEMOVE = 0x0200;
    const uint LLMHF_INJECTED = 0x1, LLKHF_INJECTED = 0x10;

    // Los hooks de bajo nivel necesitan un hilo con bucle de mensajes: se instalan en el hilo de la UI (bandeja).
    public static SynchronizationContext? Ui { get; set; }

    static readonly HookProc MouseProc = OnMouse, KeyProc = OnKey; // referencias vivas (evita que el GC los libere)
    static IntPtr _mouseHook, _keyHook;
    static volatile bool _off;

    public static bool IsOff => _off;

    public static void Off()
    {
        _off = true;
        RunOnUi(InstallHooks);
        // Pequeña espera para que el toque en el iPhone no cuente como actividad y se aplique el filtro
        Task.Delay(300).ContinueWith(_ => { if (_off) PostMessage(0xFFFF, 0x0112 /* WM_SYSCOMMAND */, 0xF170 /* SC_MONITORPOWER */, 2); });
    }

    public static void On()
    {
        _off = false;
        RunOnUi(RemoveHooks);
        PostMessage(0xFFFF, 0x0112, 0xF170, -1);
        // Movimiento mínimo (inyectado): es lo que realmente despierta la pantalla
        Input.MoveRelative(1, 0);
        Input.MoveRelative(-1, 0);
    }

    static void RunOnUi(Action a)
    {
        if (Ui != null) Ui.Post(_ => a(), null); else a();
    }

    static void InstallHooks()
    {
        var mod = GetModuleHandle(null);
        if (_mouseHook == IntPtr.Zero) _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, MouseProc, mod, 0);
        if (_keyHook == IntPtr.Zero) _keyHook = SetWindowsHookEx(WH_KEYBOARD_LL, KeyProc, mod, 0);
    }

    static void RemoveHooks()
    {
        if (_mouseHook != IntPtr.Zero) { UnhookWindowsHookEx(_mouseHook); _mouseHook = IntPtr.Zero; }
        if (_keyHook != IntPtr.Zero) { UnhookWindowsHookEx(_keyHook); _keyHook = IntPtr.Zero; }
    }

    static IntPtr OnMouse(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && _off)
        {
            var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            var injected = (info.flags & LLMHF_INJECTED) != 0;
            if ((int)wParam == WM_MOUSEMOVE && !injected) return 1; // descartar vibración del sensor
            // Clic/rueda en la PC o uso del trackpad desde el iPhone: la pantalla se prende normalmente
            _off = false; RunOnUi(RemoveHooks);
        }
        return CallNextHookEx(_mouseHook, code, wParam, lParam);
    }

    static IntPtr OnKey(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && _off)
        {
            var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            if ((info.flags & LLKHF_INJECTED) == 0) { _off = false; RunOnUi(RemoveHooks); }
        }
        return CallNextHookEx(_keyHook, code, wParam, lParam);
    }
}
