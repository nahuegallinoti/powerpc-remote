using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;

namespace PowerPC.Agent;

/// <summary>Configuración persistente en %APPDATA%\PowerPC\config.json (nunca se versiona).</summary>
public sealed class Config
{
    public string Token { get; set; } = "";
    public string Pin { get; set; } = "";
    public int HttpPort { get; set; } = 7700;
    public int HttpsPort { get; set; } = 7701;
    public int JpegQuality { get; set; } = 60;
    public int SecurityVersion { get; set; }
    /// <summary>Apps propias para la pestaña Apps (ruta a un .exe o una URI). Se editan solo en la PC.</summary>
    public List<CustomApp> Apps { get; set; } = [];

    const int CurrentSecurityVersion = 2;

    /// <summary>true si hay que (re)vincular el iPhone: primera vez o migración de seguridad.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool IsNew { get; private set; }

    public static string Dir { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PowerPC");

    static string FilePath => Path.Combine(Dir, "config.json");
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static Config Load()
    {
        Directory.CreateDirectory(Dir);
        Harden();
        Config cfg;
        try { cfg = JsonSerializer.Deserialize<Config>(File.ReadAllText(FilePath)) ?? new Config(); }
        catch { cfg = new Config { IsNew = true, SecurityVersion = CurrentSecurityVersion }; }

        var dirty = false;
        if (cfg.SecurityVersion < CurrentSecurityVersion)
        {
            // v2: la clave pudo viajar sin cifrar (http) → token y PIN nuevos
            cfg.Token = NewToken();
            cfg.Pin = NewPin();
            cfg.SecurityVersion = CurrentSecurityVersion;
            cfg.IsNew = true;
            dirty = true;
        }
        if (string.IsNullOrWhiteSpace(cfg.Token)) { cfg.Token = NewToken(); dirty = true; }
        if (string.IsNullOrWhiteSpace(cfg.Pin)) { cfg.Pin = NewPin(); dirty = true; }
        if (dirty) cfg.Save();
        return cfg;
    }

    /// <summary>
    /// La carpeta guarda el token y las claves: acceso solo para este usuario y SYSTEM (sin herencia de permisos).
    /// </summary>
    static void Harden()
    {
        try
        {
            var me = WindowsIdentity.GetCurrent().User!;
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

            var dirSec = new DirectorySecurity();
            dirSec.SetAccessRuleProtection(true, false);
            dirSec.SetOwner(me);
            dirSec.AddAccessRule(new FileSystemAccessRule(me, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            dirSec.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(Dir).SetAccessControl(dirSec);

            foreach (var f in new DirectoryInfo(Dir).GetFiles())
            {
                var fs = new FileSecurity();
                fs.SetAccessRuleProtection(true, false);
                fs.SetOwner(me);
                fs.AddAccessRule(new FileSystemAccessRule(me, FileSystemRights.FullControl, AccessControlType.Allow));
                fs.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, AccessControlType.Allow));
                f.SetAccessControl(fs);
            }
        }
        catch { /* sin permisos para cambiar ACL: se sigue igual */ }
    }

    /// <summary>Relee las apps propias del archivo, para que se vean sin reiniciar PowerPC después de editarlo.</summary>
    public List<CustomApp> CurrentApps()
    {
        try
        {
            var disk = JsonSerializer.Deserialize<Config>(File.ReadAllText(FilePath));
            if (disk?.Apps != null) Apps = disk.Apps;
        }
        catch { /* archivo a medio editar o inválido: se usa lo último que se leyó bien */ }
        return Apps;
    }

    public void Save() => File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));

    /// <summary>Invalida todos los dispositivos vinculados y genera un PIN nuevo.</summary>
    public void Rotate()
    {
        Token = NewToken();
        Pin = NewPin();
        Save();
    }

    static string NewToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(24))
        .Replace('+', '-').Replace('/', '_').TrimEnd('=');

    static string NewPin() => RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
}

/// <summary>Datos de red de esta PC (IP, MAC, broadcast) para mostrar y para Wake-on-LAN.</summary>
public static class NetInfo
{
    public sealed record Nic(string Name, string Ip, string Mac, string Broadcast, bool Wired);

    public static List<Nic> Lan()
    {
        var list = new List<Nic>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            var desc = ni.Description + " " + ni.Name;
            if (desc.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase) ||
                desc.Contains("vEthernet", StringComparison.OrdinalIgnoreCase) ||
                desc.Contains("VirtualBox", StringComparison.OrdinalIgnoreCase) ||
                desc.Contains("VMware", StringComparison.OrdinalIgnoreCase) ||
                desc.Contains("WSL", StringComparison.OrdinalIgnoreCase)) continue;

            var props = ni.GetIPProperties();
            if (props.GatewayAddresses.Count == 0) continue; // solo interfaces con salida real
            foreach (var ua in props.UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var ip = ua.Address.GetAddressBytes();
                var mask = ua.IPv4Mask.GetAddressBytes();
                var bc = new byte[4];
                for (var i = 0; i < 4; i++) bc[i] = (byte)(ip[i] | ~mask[i]);
                var mac = string.Join(":", ni.GetPhysicalAddress().GetAddressBytes().Select(b => b.ToString("X2")));
                list.Add(new Nic(ni.Name, ua.Address.ToString(), mac, new System.Net.IPAddress(bc).ToString(),
                    ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet));
            }
        }
        // Cable primero: es el que sirve para Wake-on-LAN
        return list.OrderByDescending(n => n.Wired).ToList();
    }
}
