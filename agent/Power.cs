using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PowerPC.Agent;

public static class Power
{
    [DllImport("user32.dll")] static extern bool LockWorkStation();
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr w, IntPtr l);

    public static bool Run(string action)
    {
        switch (action)
        {
            case "lock": LockWorkStation(); return true;
            case "monitor_off":
                PostMessage(0xFFFF, 0x0112 /* WM_SYSCOMMAND */, 0xF170 /* SC_MONITORPOWER */, 2);
                return true;
            case "sleep":
                Later(() => Application.SetSuspendState(PowerState.Suspend, false, false));
                return true;
            case "hibernate":
                Later(() => Application.SetSuspendState(PowerState.Hibernate, false, false));
                return true;
            // Apagado completo (no "inicio rápido"): es el estado desde el que Wake-on-LAN es más confiable.
            case "shutdown": Shutdown("/s /f /t 5"); return true;
            case "restart": Shutdown("/r /f /t 5"); return true;
            case "cancel": Shutdown("/a"); return true;
            default: return false;
        }
    }

    // Se demora un instante para que la respuesta llegue al teléfono antes de suspender.
    static void Later(Action a) => Task.Delay(800).ContinueWith(_ => a());

    static void Shutdown(string args) =>
        Process.Start(new ProcessStartInfo("shutdown.exe", args) { CreateNoWindow = true, UseShellExecute = false });
}
