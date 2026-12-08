using Windows.Devices.Radios;

namespace PowerPC.Agent;

/// <summary>
/// Encender y apagar el Bluetooth de la PC, igual que el interruptor de Configuración o del panel rápido.
/// Windows solo lo expone por WinRT (Windows.Devices.Radios); por eso el proyecto apunta a una versión
/// concreta de Windows 10 en adelante.
/// </summary>
public static class Bluetooth
{
    static async Task<Radio?> Find()
    {
        try
        {
            // En una app de escritorio el permiso se concede solo; hay que pedirlo igual antes de cambiar el estado.
            if (await Radio.RequestAccessAsync() != RadioAccessStatus.Allowed) return null;
            return (await Radio.GetRadiosAsync()).FirstOrDefault(r => r.Kind == RadioKind.Bluetooth);
        }
        catch { return null; } // sin servicio de radios
    }

    /// <summary>true/false según esté encendido; null si la PC no tiene Bluetooth (o Windows no deja manejarlo).</summary>
    public static async Task<bool?> Get() =>
        await Find() is { } radio && radio.State is RadioState.On or RadioState.Off ? radio.State == RadioState.On : null;

    /// <summary>Devuelve un mensaje de error o null si salió bien.</summary>
    public static async Task<string?> Set(bool on)
    {
        if (await Find() is not { } radio) return "Esta PC no tiene Bluetooth";
        try
        {
            var result = await radio.SetStateAsync(on ? RadioState.On : RadioState.Off);
            return result == RadioAccessStatus.Allowed ? null : "Windows no permitió cambiar el Bluetooth";
        }
        catch { return "Windows no permitió cambiar el Bluetooth"; }
    }
}
