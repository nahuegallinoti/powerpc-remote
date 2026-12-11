using System.Runtime.InteropServices;
using System.Text;

namespace PowerPC.Agent;

/// <summary>
/// "Cambiar de ventana" recorriendo todas las ventanas abiertas.
/// Un Alt+Tab suelto solo va y vuelve entre las dos últimas: para avanzar por todas hay que mantener Alt,
/// y desde el teléfono cada toque es una pulsación completa. Acá se hace lo mismo que Alt sostenido:
/// al primer toque se toma la lista de ventanas en orden de uso y cada toque seguido pasa a la siguiente.
/// Tras una pausa la lista se vuelve a tomar, así que un toque aislado sigue yendo a la ventana anterior.
/// </summary>
public static class WindowSwitch
{
    delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc fn, IntPtr lParam);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextLength(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int value, int size);

    const int GWL_EXSTYLE = -20, SW_RESTORE = 9, DWMWA_CLOAKED = 14;
    const uint GW_OWNER = 4, KEYEVENTF_KEYUP = 2;
    const long WS_EX_TOOLWINDOW = 0x80, WS_EX_APPWINDOW = 0x40000, WS_EX_NOACTIVATE = 0x08000000;
    const byte VK_MENU = 0x12;

    /// <summary>Tiempo sin tocar tras el cual se vuelve a empezar (equivale a soltar Alt).</summary>
    static readonly TimeSpan Hold = TimeSpan.FromSeconds(4);

    static readonly object Gate = new();
    static List<IntPtr> _round = [];
    static int _at;
    static IntPtr _last;
    static DateTime _touched;

    public sealed record Window(string Id, string Title, string Monitor, bool Active, bool Minimized);
    public sealed record Selection(string? Monitor, string? Error = null, int Status = 200);

    /// <summary>Ventanas que muestra Alt+Tab, de la más reciente a la más vieja.</summary>
    public static List<IntPtr> List()
    {
        var list = new List<IntPtr>();
        EnumWindows((h, _) => { if (Switchable(h)) list.Add(h); return true; }, IntPtr.Zero);
        return list;
    }

    public static string Title(IntPtr hwnd)
    {
        var sb = new StringBuilder(GetWindowTextLength(hwnd) + 1);
        GetWindowText(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    public static IEnumerable<Window> Snapshot()
    {
        var foreground = GetForegroundWindow();
        foreach (var handle in List())
        {
            var title = Title(handle).Trim();
            if (title.Length == 0) continue;
            yield return new Window(Id(handle), title, Monitor(handle), handle == foreground, IsIconic(handle));
        }
    }

    public static async Task<Selection> Select(string id, bool move, CancellationToken cancellationToken)
    {
        IntPtr handle;
        string monitor;
        lock (Gate)
        {
            handle = List().Find(h => Id(h) == id);
            if (handle == IntPtr.Zero || !Switchable(handle))
                return new Selection(null, "La ventana ya no está disponible.", 404);
            if (move && Screen.AllScreens.Length < 2)
                return new Selection(null, "Hay una sola pantalla activa.", 409);
            if (!Activate(handle))
                return new Selection(null, "Windows no pudo activar esa ventana.", 409);

            _round.Clear();
            monitor = Monitor(handle);
            if (!move) return new Selection(monitor);
            if (GetForegroundWindow() != handle)
                return new Selection(null, "La ventana perdió el foco. Volvé a intentar.", 409);

            Input.Press("right", ["win", "shift"]);
        }

        // Windows procesa la combinación de teclas en su propia cola. Esperamos a que cambie de pantalla.
        for (var attempt = 0; attempt < 12; attempt++)
        {
            await Task.Delay(50, cancellationToken);
            if (!IsWindow(handle) || Id(handle) != id)
                return new Selection(null, "La ventana ya no está disponible.", 404);
            var current = Monitor(handle);
            if (current != monitor) return new Selection(current);
        }
        return new Selection(null, "Windows no movió esa ventana a otra pantalla.", 409);
    }

    static string Id(IntPtr handle)
    {
        var thread = GetWindowThreadProcessId(handle, out var process);
        return $"{handle.ToInt64():x}-{process:x}-{thread:x}";
    }

    static string Monitor(IntPtr handle) => Screen.FromHandle(handle).DeviceName.TrimStart('\\', '.');

    static bool Switchable(IntPtr h)
    {
        if (!IsWindowVisible(h) || GetWindowTextLength(h) == 0) return false;
        var ex = GetWindowLongPtr(h, GWL_EXSTYLE).ToInt64();
        if ((ex & WS_EX_NOACTIVATE) != 0) return false;
        var app = (ex & WS_EX_APPWINDOW) != 0;
        if (!app && ((ex & WS_EX_TOOLWINDOW) != 0 || GetWindow(h, GW_OWNER) != IntPtr.Zero)) return false;
        // Ventanas de otros escritorios virtuales o apps de la Tienda suspendidas: existen pero no se ven
        return DwmGetWindowAttribute(h, DWMWA_CLOAKED, out var cloaked, sizeof(int)) != 0 || cloaked == 0;
    }

    /// <summary>Pasa a la ventana siguiente (o a la anterior con <paramref name="back"/>).</summary>
    public static void Next(bool back = false)
    {
        lock (Gate)
        {
            var now = DateTime.UtcNow;
            var fg = GetForegroundWindow();
            // Se sigue la misma vuelta solo si los toques vienen seguidos y nadie cambió de ventana por otro lado
            var same = _round.Count > 0 && now - _touched < Hold && fg == _last;
            if (!same)
            {
                _round = List();
                // La vuelta arranca en la ventana activa; si no está en la lista (escritorio, menú Inicio),
                // el primer toque va a la más reciente.
                _at = _round.IndexOf(fg);
                if (_at < 0) _at = back ? 0 : -1;
            }
            _touched = now;

            for (var tries = _round.Count; tries > 0; tries--)
            {
                _at = ((_at + (back ? -1 : 1)) % _round.Count + _round.Count) % _round.Count;
                var h = _round[_at];
                if (!IsWindow(h) || !Switchable(h)) continue; // se cerró mientras tanto
                if (h == fg && _round.Count > 1) continue;
                Activate(h);
                _last = h;
                return;
            }
        }
    }

    static bool Activate(IntPtr h)
    {
        if (IsIconic(h)) ShowWindow(h, SW_RESTORE);
        if (GetForegroundWindow() == h || SetForegroundWindow(h)) return true;
        // Windows solo deja traer ventanas al frente a quien recibió la última entrada: un Alt lo habilita
        keybd_event(VK_MENU, 0, 0, UIntPtr.Zero);
        keybd_event(VK_MENU, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
        return SetForegroundWindow(h);
    }
}
