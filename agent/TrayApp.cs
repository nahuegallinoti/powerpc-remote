using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using QRCoder;

namespace PowerPC.Agent;

public sealed class TrayApp : IDisposable
{
    readonly Config _cfg;
    readonly NotifyIcon _icon;
    readonly SynchronizationContext _ui;
    PairForm? _pair;

    public TrayApp(Config cfg)
    {
        _cfg = cfg;
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        UiThread.Context = _ui;
        var menu = new ContextMenuStrip();
        menu.Items.Add("Vincular iPhone…", null, (_, _) => ShowPairing());
        menu.Items.Add("Abrir en el navegador", null, (_, _) =>
            Process.Start(new ProcessStartInfo($"http://localhost:{cfg.HttpPort}/") { UseShellExecute = true }));
        menu.Items.Add("Encender pantallas", null, (_, _) => Power.Run("monitor_on"));
        var cancelTimer = menu.Items.Add("Cancelar temporizador", null, (_, _) => SleepTimer.Stop());
        menu.Opening += (_, _) =>
        {
            var t = SleepTimer.Get();
            cancelTimer.Visible = t.Action != null;
            if (t.Action != null) cancelTimer.Text = $"Cancelar temporizador ({Math.Max(1, (t.Remaining + 59) / 60)} min)";
        };
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Desvincular todos los dispositivos", null, (_, _) =>
        {
            if (MessageBox.Show("Se generará un PIN nuevo y todos los teléfonos vinculados deberán volver a vincularse.",
                    "PowerPC", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
            _cfg.Rotate();
            _pair?.Close();
            ShowPairing();
        });
        menu.Items.Add("Salir", null, (_, _) => Application.Exit());

        _icon = new NotifyIcon
        {
            Icon = MakeIcon(),
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.DoubleClick += (_, _) => ShowPairing();
        UpdateTooltip();
        Server.ClientsChanged += () => _ui.Post(_ => UpdateTooltip(), null);
        SleepTimer.Warning += text => _ui.Post(_ =>
            _icon.ShowBalloonTip(10_000, "PowerPC", text + " Se puede cancelar desde el iPhone (Energía).", ToolTipIcon.Info), null);
    }

    void UpdateTooltip()
    {
        var n = Server.Clients;
        _icon.Text = n == 0 ? "PowerPC — esperando conexión" : $"PowerPC — {n} dispositivo(s) conectado(s)";
    }

    public void ShowPairing()
    {
        if (_pair is { IsDisposed: false }) { _pair.Activate(); return; }
        _pair = new PairForm(_cfg);
        _pair.Show();
    }

    static Icon MakeIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var bg = new SolidBrush(Color.FromArgb(255, 18, 18, 22));
            g.FillEllipse(bg, 1, 1, 30, 30);
            using var pen = new Pen(Color.FromArgb(255, 94, 234, 160), 3.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawArc(pen, 8, 8, 16, 16, -50, 280);
            g.DrawLine(pen, 16, 6.5f, 16, 15);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }
}

/// <summary>Ventana de vinculación: QR + PIN.</summary>
sealed class PairForm : Form
{
    public PairForm(Config cfg)
    {
        Text = "PowerPC — Vincular iPhone";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(18, 18, 22);
        ForeColor = Color.White;
        Font = new Font("Segoe UI", 10f);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(420, 600);
        TopMost = true;

        var nic = NetInfo.Lan().FirstOrDefault();
        var ip = nic?.Ip ?? "127.0.0.1";
        var setupUrl = $"http://{ip}:{cfg.HttpPort}/setup.html";

        using var gen = new QRCodeGenerator();
        using var data = gen.CreateQrCode(setupUrl, QRCodeGenerator.ECCLevel.M);
        var png = new PngByteQRCode(data).GetGraphic(10, [255, 255, 255], [18, 18, 22]);
        var qr = new PictureBox
        {
            Image = Image.FromStream(new MemoryStream(png)),
            SizeMode = PictureBoxSizeMode.Zoom,
            Bounds = new Rectangle(70, 20, 280, 280),
        };

        Label L(string text, int y, float size = 10f, bool bold = false, Color? color = null) => new()
        {
            Text = text, AutoSize = false, TextAlign = ContentAlignment.MiddleCenter,
            Bounds = new Rectangle(10, y, 400, (int)(size * 2.6)),
            Font = new Font("Segoe UI", size, bold ? FontStyle.Bold : FontStyle.Regular),
            ForeColor = color ?? Color.White,
        };

        var muted = Color.FromArgb(160, 160, 170);
        Controls.Add(qr);
        Controls.Add(L("Escaneá el QR con la cámara del iPhone", 308, 11f, true));
        Controls.Add(L(setupUrl, 336, 9f, color: muted));
        Controls.Add(L("PIN de vinculación", 380, 10f, color: muted));
        Controls.Add(L(cfg.Pin[..3] + " " + cfg.Pin[3..], 402, 30f, true, Color.FromArgb(94, 234, 160)));
        Controls.Add(L($"App segura:  https://{ip}:{cfg.HttpsPort}", 488, 9f, color: muted));
        Controls.Add(L(nic != null ? $"Wake-on-LAN →  MAC {nic.Mac}  ·  broadcast {nic.Broadcast}" : "", 512, 9f, color: muted));
        Controls.Add(L("El PIN sirve solo mientras esta ventana está abierta (10 min).", 552, 9f, color: muted));

        // Vinculación habilitada solo mientras se ve esta ventana; se cierra sola a los 10 minutos.
        var timeout = new System.Windows.Forms.Timer { Interval = 10 * 60 * 1000 };
        timeout.Tick += (_, _) => Close();
        Shown += (_, _) => { Server.SetPairing(true); timeout.Start(); };
        FormClosed += (_, _) => { Server.SetPairing(false); timeout.Dispose(); };
    }
}
