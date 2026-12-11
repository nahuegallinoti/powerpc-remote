namespace PowerPC.Agent;

/// <summary>
/// Temporizador para apagar o suspender la PC dentro de un rato (por ejemplo, para dormirse con una serie).
/// Vive en el agente: sigue contando aunque el iPhone se bloquee o se cierre la app.
/// Un minuto antes avisa en la PC, por si alguien la está usando.
/// </summary>
public static class SleepTimer
{
    public static readonly string[] Actions = ["sleep", "shutdown", "hibernate", "monitor_off"];

    static readonly Lock Gate = new();
    static System.Threading.Timer? _fire, _warn;
    static DateTime _endsAt;
    static string? _action;

    /// <summary>Aviso en la PC un minuto antes (lo muestra el ícono de la bandeja).</summary>
    public static event Action<string>? Warning;

    public sealed record State(string? Action, int Remaining);

    public static State Get()
    {
        lock (Gate)
        {
            if (_action == null) return new State(null, 0);
            return new State(_action, Math.Max(0, (int)Math.Ceiling((_endsAt - DateTime.UtcNow).TotalSeconds)));
        }
    }

    public static bool Start(string action, int minutes)
    {
        if (!Actions.Contains(action) || minutes is < 1 or > 24 * 60) return false;
        lock (Gate)
        {
            StopLocked();
            _action = action;
            _endsAt = DateTime.UtcNow.AddMinutes(minutes);
            _fire = new System.Threading.Timer(_ => Fire(), null, TimeSpan.FromMinutes(minutes), Timeout.InfiniteTimeSpan);
            if (minutes > 1)
                _warn = new System.Threading.Timer(_ => Warning?.Invoke(Describe(action)), null,
                    TimeSpan.FromMinutes(minutes - 1), Timeout.InfiniteTimeSpan);
        }
        return true;
    }

    public static void Stop() { lock (Gate) StopLocked(); }

    static void StopLocked()
    {
        _fire?.Dispose(); _warn?.Dispose();
        _fire = _warn = null;
        _action = null;
    }

    static void Fire()
    {
        string? action;
        lock (Gate) { action = _action; StopLocked(); }
        if (action != null) Power.Run(action);
    }

    static string Describe(string action) => action switch
    {
        "shutdown" => "La PC se va a apagar en 1 minuto.",
        "hibernate" => "La PC va a hibernar en 1 minuto.",
        "monitor_off" => "Las pantallas se van a apagar en 1 minuto.",
        _ => "La PC se va a suspender en 1 minuto.",
    };
}
