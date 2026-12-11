using System.Runtime.InteropServices;

namespace PowerPC.Agent;

/// <summary>Estado rápido de la PC: uso de CPU y memoria, espacio libre en el disco del sistema y tiempo encendida.</summary>
public static class SystemStats
{
    [StructLayout(LayoutKind.Sequential)]
    struct MEMORYSTATUSEX
    {
        public uint dwLength, dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);
    [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    public sealed record Stats(int Cpu, int Ram, double RamUsedGb, double RamTotalGb, int Disk, double DiskFreeGb, long Uptime);

    static readonly Lock Gate = new();
    static long _idle, _total;
    static int _cpu;

    /// <summary>
    /// CPU: uso promedio desde el pedido anterior (la app pregunta cada 3 s mientras está en Energía).
    /// En el primer pedido se toma una muestra corta.
    /// </summary>
    public static async Task<Stats> Get()
    {
        bool first;
        lock (Gate) first = _total == 0;
        if (first) { Cpu(); await Task.Delay(250); }
        var cpu = Cpu();

        var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        GlobalMemoryStatusEx(ref mem);
        const double Gb = 1024d * 1024 * 1024;

        int disk = 0; double free = 0;
        try
        {
            var d = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\");
            free = d.AvailableFreeSpace / Gb;
            disk = (int)Math.Round(100 - 100d * d.TotalFreeSpace / d.TotalSize);
        }
        catch { /* sin datos del disco */ }

        return new Stats(cpu, (int)mem.dwMemoryLoad, Math.Round((mem.ullTotalPhys - mem.ullAvailPhys) / Gb, 1),
            Math.Round(mem.ullTotalPhys / Gb, 1), disk, Math.Round(free, 1), Environment.TickCount64 / 1000);
    }

    static int Cpu()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user)) return 0;
        var total = kernel + user; // el tiempo de kernel incluye el ocioso
        lock (Gate)
        {
            var dt = total - _total;
            var di = idle - _idle;
            if (_total != 0 && dt > 0) _cpu = (int)Math.Round(Math.Clamp(100d * (dt - di) / dt, 0, 100));
            _total = total; _idle = idle;
            return _cpu;
        }
    }
}
