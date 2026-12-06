using System.Runtime.InteropServices;

namespace PowerPC.Agent;

/// <summary>Inyección de mouse y teclado con SendInput.</summary>
public static class Input
{
    const uint INPUT_MOUSE = 0, INPUT_KEYBOARD = 1;
    const uint MOUSEEVENTF_MOVE = 0x0001, MOUSEEVENTF_LEFTDOWN = 0x0002, MOUSEEVENTF_LEFTUP = 0x0004,
        MOUSEEVENTF_RIGHTDOWN = 0x0008, MOUSEEVENTF_RIGHTUP = 0x0010, MOUSEEVENTF_MIDDLEDOWN = 0x0020,
        MOUSEEVENTF_MIDDLEUP = 0x0040, MOUSEEVENTF_WHEEL = 0x0800, MOUSEEVENTF_HWHEEL = 0x1000,
        MOUSEEVENTF_VIRTUALDESK = 0x4000, MOUSEEVENTF_ABSOLUTE = 0x8000;
    const uint KEYEVENTF_EXTENDEDKEY = 0x0001, KEYEVENTF_KEYUP = 0x0002, KEYEVENTF_UNICODE = 0x0004;

    [StructLayout(LayoutKind.Sequential)]
    struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)]
    struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Explicit)]
    struct InputUnion { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
    [StructLayout(LayoutKind.Sequential)]
    struct INPUT { public uint type; public InputUnion u; }

    [DllImport("user32.dll", SetLastError = true)]
    static extern uint SendInput(uint n, INPUT[] inputs, int size);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);

    static void Send(params INPUT[] inputs) => SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());

    static INPUT Mouse(uint flags, int dx = 0, int dy = 0, int data = 0) =>
        new() { type = INPUT_MOUSE, u = new InputUnion { mi = new MOUSEINPUT { dx = dx, dy = dy, mouseData = unchecked((uint)data), dwFlags = flags } } };

    static INPUT Key(ushort vk, bool up, ushort scan = 0, uint extra = 0) =>
        new() { type = INPUT_KEYBOARD, u = new InputUnion { ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = (up ? KEYEVENTF_KEYUP : 0) | extra } } };

    // ---------- Mouse ----------

    public static void MoveRelative(int dx, int dy) { if (dx != 0 || dy != 0) Send(Mouse(MOUSEEVENTF_MOVE, dx, dy)); }

    /// <summary>Mueve a una posición en píxeles físicos del escritorio virtual.</summary>
    public static void MoveAbsolute(int x, int y)
    {
        int vx = GetSystemMetrics(76), vy = GetSystemMetrics(77), vw = GetSystemMetrics(78), vh = GetSystemMetrics(79);
        var nx = (int)Math.Round((x - vx) * 65535.0 / Math.Max(1, vw - 1));
        var ny = (int)Math.Round((y - vy) * 65535.0 / Math.Max(1, vh - 1));
        Send(Mouse(MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, nx, ny));
    }

    public static void Button(string button, string action)
    {
        var (down, up) = button switch
        {
            "right" => (MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP),
            "middle" => (MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP),
            _ => (MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP),
        };
        switch (action)
        {
            case "down": Send(Mouse(down)); break;
            case "up": Send(Mouse(up)); break;
            case "double": Send(Mouse(down), Mouse(up), Mouse(down), Mouse(up)); break;
            default: Send(Mouse(down), Mouse(up)); break;
        }
    }

    public static void Scroll(int dx, int dy)
    {
        if (dy != 0) Send(Mouse(MOUSEEVENTF_WHEEL, data: dy));
        if (dx != 0) Send(Mouse(MOUSEEVENTF_HWHEEL, data: dx));
    }

    // ---------- Teclado ----------

    /// <summary>Escribe texto arbitrario (acentos, ñ, emojis) como eventos Unicode.</summary>
    public static void Text(string text)
    {
        var list = new List<INPUT>(text.Length * 2);
        foreach (var ch in text.Replace("\r\n", "\n"))
        {
            if (ch == '\n') { list.Add(Key(0x0D, false)); list.Add(Key(0x0D, true)); continue; }
            if (ch == '\t') { list.Add(Key(0x09, false)); list.Add(Key(0x09, true)); continue; }
            list.Add(Key(0, false, ch, KEYEVENTF_UNICODE));
            list.Add(Key(0, true, ch, KEYEVENTF_UNICODE));
        }
        if (list.Count > 0) Send([.. list]);
    }

    static readonly Dictionary<string, ushort> Vk = new(StringComparer.OrdinalIgnoreCase)
    {
        ["backspace"] = 0x08, ["tab"] = 0x09, ["enter"] = 0x0D, ["shift"] = 0x10, ["ctrl"] = 0x11, ["alt"] = 0x12,
        ["pause"] = 0x13, ["capslock"] = 0x14, ["esc"] = 0x1B, ["space"] = 0x20, ["pageup"] = 0x21, ["pagedown"] = 0x22,
        ["end"] = 0x23, ["home"] = 0x24, ["left"] = 0x25, ["up"] = 0x26, ["right"] = 0x27, ["down"] = 0x28,
        ["printscreen"] = 0x2C, ["insert"] = 0x2D, ["delete"] = 0x2E, ["win"] = 0x5B, ["menu"] = 0x5D,
        ["volumemute"] = 0xAD, ["volumedown"] = 0xAE, ["volumeup"] = 0xAF, ["nexttrack"] = 0xB0, ["prevtrack"] = 0xB1,
        ["stop"] = 0xB2, ["playpause"] = 0xB3,
    };

    static readonly HashSet<ushort> Extended = [0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x2C, 0x2D, 0x2E, 0x5B, 0x5D,
        0xAD, 0xAE, 0xAF, 0xB0, 0xB1, 0xB2, 0xB3];

    static ushort? ResolveVk(string key)
    {
        if (Vk.TryGetValue(key, out var vk)) return vk;
        if (key.Length > 1 && (key[0] == 'f' || key[0] == 'F') && int.TryParse(key[1..], out var f) && f is >= 1 and <= 24)
            return (ushort)(0x70 + f - 1);
        if (key.Length == 1)
        {
            var c = char.ToUpperInvariant(key[0]);
            if (c is >= 'A' and <= 'Z' or >= '0' and <= '9') return c;
        }
        return null;
    }

    /// <summary>Pulsa una tecla con modificadores opcionales, p. ej. key="c", mods=["ctrl"].</summary>
    public static void Press(string key, IEnumerable<string>? mods = null)
    {
        var modVks = (mods ?? []).Select(ResolveVk).Where(v => v.HasValue).Select(v => v!.Value).Distinct().ToList();
        var vk = ResolveVk(key);
        var seq = new List<INPUT>();
        foreach (var m in modVks) seq.Add(Key(m, false, extra: Extended.Contains(m) ? KEYEVENTF_EXTENDEDKEY : 0));
        if (vk is { } v)
        {
            var ext = Extended.Contains(v) ? KEYEVENTF_EXTENDEDKEY : 0;
            seq.Add(Key(v, false, extra: ext));
            seq.Add(Key(v, true, extra: ext));
        }
        else if (key.Length == 1 && modVks.Count == 0)
        {
            Text(key);
        }
        for (var i = modVks.Count - 1; i >= 0; i--)
            seq.Add(Key(modVks[i], true, extra: Extended.Contains(modVks[i]) ? KEYEVENTF_EXTENDEDKEY : 0));
        if (seq.Count > 0) Send([.. seq]);
    }
}
