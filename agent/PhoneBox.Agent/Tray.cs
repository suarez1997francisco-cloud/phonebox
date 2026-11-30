using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Resources;
using System.Windows.Forms;

namespace PhoneBox.Agent;

/// <summary>System tray icon: status, settings, logs, start with Windows, quit.</summary>
public sealed class Tray : IHostedService
{
    private readonly string SettingsUrl;

    private readonly IHostApplicationLifetime _life;
    private readonly AdbReverse _adb;
    private readonly ConfigStore _config;
    private readonly ConnectMode _connect;
    private static readonly ResourceManager Strings = new("PhoneBox.Agent.TrayStrings", typeof(Tray).Assembly);
    private Thread? _thread;
    private ApplicationContext? _ctx;
    private Control? _invoker;
    private NotifyIcon? _icon;

    public Tray(IHostApplicationLifetime life, AdbReverse adb, AgentEndpoint endpoint, ConfigStore config, ConnectMode connect)
    {
        _connect = connect;
        SettingsUrl = endpoint.SettingsUrl;
        _life = life;
        _adb = adb;
        _config = config;
    }

    public Task StartAsync(CancellationToken ct)
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "tray" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken ct)
    {
        try { _invoker?.BeginInvoke(() => { if (_icon != null) _icon.Visible = false; _ctx?.ExitThread(); }); } catch { }
        return Task.CompletedTask;
    }

    private CultureInfo UiCulture() => Culture(_config);

    private static CultureInfo Culture(ConfigStore config) => config.Get().Display.Language switch
    {
        "auto" => CultureInfo.CurrentUICulture,
        "zh" => CultureInfo.GetCultureInfo("zh-Hans"),
        var language => CultureInfo.GetCultureInfo(language),
    };

    /// <summary>Says why the agent stops before it starts (#710): its port is taken, by <paramref name="program"/> when known, or reserved.</summary>
    public static void ShowPortProblem(ConfigStore config, int port, string? program, bool reserved)
    {
        var culture = Culture(config);
        var text = program is not null ? string.Format(culture, Text("portTaken", culture), port, program)
            : string.Format(culture, Text(reserved ? "portReserved" : "portTakenUnknown", culture), port);
        var options = culture.TextInfo.IsRightToLeft ? MessageBoxOptions.RightAlign | MessageBoxOptions.RtlReading : 0;
        Application.EnableVisualStyles();
        MessageBox.Show(text, "PhoneBox", MessageBoxButtons.OK, MessageBoxIcon.Error, MessageBoxDefaultButton.Button1, options);
    }

    private static string Text(string key, CultureInfo culture) =>
        Strings.GetString(key, culture) ?? throw new MissingManifestResourceException(key);

    private string Tooltip(CultureInfo culture) =>
        Text(_adb.Connected ? "tooltipConnected" : "tooltipWaiting", culture);

    private void Run()
    {
        Application.EnableVisualStyles();
        // Invisible control used to marshal calls onto this UI thread (its handle is created here).
        var host = new Control();
        _ = host.Handle;
        _invoker = host;
        _ctx = new ApplicationContext();

        using var iconStream = AppPaths.Resource("phonebox.ico");
        var status = new ToolStripMenuItem { Enabled = false };
        var autostart = new ToolStripMenuItem();
        autostart.Click += (_, _) => { ToggleAutostart(UiCulture()); autostart.Checked = File.Exists(AppPaths.StartupShortcut); };

        var menu = new ContextMenuStrip();
        menu.Items.Add(new ToolStripMenuItem($"PhoneBox {AppPaths.Version}") { Enabled = false });
        menu.Items.Add(status);
        menu.Items.Add(new ToolStripSeparator());
        var settings = new ToolStripMenuItem("", null, (_, _) => OpenUrl(SettingsUrl)) { Font = new Font(menu.Font, FontStyle.Bold) };
        menu.Items.Add(settings);
        // "Modo conectar": the phone app on the same Wi-Fi finds this computer and offers "Conectar" (ConnectMode.cs)
        var connectMode = new ToolStripMenuItem("Modo conectar", null, (_, _) => StartConnectMode()) { Font = new Font(menu.Font, FontStyle.Bold) };
        menu.Items.Add(connectMode);
        // cancelled while Windows is ending the session (no adb is started then, for at most a minute): nothing to show
        var openPanel = menu.Items.Add("", null, async (_, _) => { try { await _adb.OpenPanelAsync(); } catch (OperationCanceledException) { } });
        menu.Items.Add(new ToolStripSeparator());
        var editConfig = menu.Items.Add("", null, (_, _) => Open("notepad.exe", AppPaths.ConfigPath));
        var openLog = menu.Items.Add("", null, (_, _) => Open("notepad.exe", AppPaths.LogPath));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(autostart);
        menu.Items.Add(new ToolStripSeparator());
        var quit = menu.Items.Add("", null, (_, _) => _life.StopApplication());
        menu.Opening += (_, _) =>
        {
            var culture = UiCulture();
            menu.RightToLeft = culture.TextInfo.IsRightToLeft ? RightToLeft.Yes : RightToLeft.No;
            settings.Text = Text("settings", culture);
            openPanel.Text = Text("openPanel", culture);
            editConfig.Text = Text("editConfig", culture);
            openLog.Text = Text("openLog", culture);
            autostart.Text = Text("autostart", culture);
            quit.Text = Text("quit", culture);
            status.Text = _adb.Connected
                ? string.Format(culture, Text("connected", culture), _adb.Devices)
                : Text("disconnected", culture);
            _icon!.Text = Tooltip(culture);
            autostart.Checked = File.Exists(AppPaths.StartupShortcut);
            connectMode.Text = _connect.Active ? "Modo conectar (activo)" : "Modo conectar";
        };

        _icon = new NotifyIcon
        {
            Icon = iconStream is null ? SystemIcons.Application : new Icon(iconStream, 32, 32),
            Text = Tooltip(UiCulture()),
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.DoubleClick += (_, _) => OpenUrl(SettingsUrl);
        // started by the installer (or after turning Wi-Fi on) for "Modo conectar": the pairing dialog, with the QR to
        // download the phone app and the six-digit code, opens in the browser
        if (Environment.GetCommandLineArgs().Contains(ConnectMode.StartArg))
        {
            if (_connect.Available) OpenUrl(SettingsUrl + "?conectar=1");
            // never StartConnectMode here: with Wi-Fi still off it would restart again, in a loop
            else host.BeginInvoke(() => MessageBox.Show(
                $"PhoneBox no pudo abrir el Wi-Fi (puerto {_config.Get().Lan.Port}). Abrí la configuración › Wi-Fi para ver por qué.",
                "PhoneBox", MessageBoxButtons.OK, MessageBoxIcon.Warning));
        }
        _adb.StateChanged += () =>
        {
            try { host.BeginInvoke(() => _icon.Text = Tooltip(UiCulture())); } catch { }
        };

        Application.Run(_ctx);
        _icon.Visible = false;
        _icon.Dispose();
    }

    private void StartConnectMode()
    {
        if (!_connect.Available && !_config.Get().Lan.Enabled)
        {
            // Wi-Fi off: PhoneBox turns it on by itself (a restart, a few seconds) and comes back with the code on screen
            _icon?.ShowBalloonTip(5000, "Modo conectar", "Activando el Wi-Fi de PhoneBox… En unos segundos aparece el código.", ToolTipIcon.Info);
            AppRestart.ExtraArgs = [ConnectMode.StartArg];
            AppRestart.Requested = true;
            _life.StopApplication();
            return;
        }
        if (_connect.Start() is not { } started)
        {
            MessageBox.Show($"El Wi-Fi de PhoneBox está activado, pero su puerto ({_config.Get().Lan.Port}) no se pudo abrir: otro programa lo está usando.\n\nEn la configuración › Wi-Fi elegí otro puerto y reiniciá PhoneBox.",
                "PhoneBox", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            OpenUrl(SettingsUrl);
            return;
        }
        var until = DateTimeOffset.FromUnixTimeMilliseconds(started.ExpiresAt).ToLocalTime();
        var pin = $"{started.Pin[..3]} {started.Pin[3..]}";
        _icon?.ShowBalloonTip(15000, $"Código para el celular: {pin}",
            $"Abrí PhoneBox en el celular (mismo Wi-Fi), tocá Conectar y escribí {pin}. Vale hasta las {until:HH:mm}.", ToolTipIcon.Info);
        // the PIN stays on screen until this is closed (the balloon goes away on its own)
        MessageBox.Show($"Modo conectar activo hasta las {until:HH:mm}.\n\nEn el celular: abrí PhoneBox, tocá Conectar y escribí este código:\n\n        {pin}\n\nComprobación de la PC: {PairingCodes.Check(started.Fingerprint)}",
            "PhoneBox · Modo conectar", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    private static void Open(string app, string path)
    {
        try { Process.Start(new ProcessStartInfo(app, $"\"{path}\"") { UseShellExecute = true }); } catch { }
    }

    /// <summary>Adds/removes a Startup-folder shortcut (only when the user clicks the menu item).</summary>
    private static void ToggleAutostart(CultureInfo culture)
    {
        try
        {
            if (File.Exists(AppPaths.StartupShortcut)) { File.Delete(AppPaths.StartupShortcut); return; }
            var shellType = Type.GetTypeFromProgID("WScript.Shell")!;
            dynamic shell = Activator.CreateInstance(shellType)!;
            dynamic lnk = shell.CreateShortcut(AppPaths.StartupShortcut);
            lnk.TargetPath = Environment.ProcessPath;
            lnk.WorkingDirectory = Path.GetDirectoryName(Environment.ProcessPath);
            lnk.Description = "PhoneBox agent";
            lnk.Save();
        }
        catch (Exception ex)
        {
            var options = culture.TextInfo.IsRightToLeft ? MessageBoxOptions.RightAlign | MessageBoxOptions.RtlReading : 0;
            MessageBox.Show(string.Format(culture, Text("autostartError", culture), ex.Message), "PhoneBox",
                MessageBoxButtons.OK, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button1, options);
        }
    }
}

/// <summary>Windows has the tray icon above; the macOS menu bar icon lives in Unix/Tray.cs and Unix/MacMenuBar.cs.</summary>
public static class MenuBarHost
{
    public static bool TryRun(WebApplication app, string[] args, AgentEndpoint endpoint, string configDir) => false;
}
