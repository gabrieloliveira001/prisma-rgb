using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace PrismaRGB;

/// <summary>
/// The window. Its web interface only exists while the window is open: closing it frees the
/// browser engine completely, so in the tray the app is just the small lighting loop.
/// </summary>
public sealed class MainForm : Form
{
    WebView2? _web;
    readonly NotifyIcon _tray;
    readonly Engine _engine;
    readonly Updater _updater = new();
    readonly bool _startHidden;
    bool _webReady, _exiting;
    readonly EventWaitHandle _showEvent = new(false, EventResetMode.AutoReset, NativeShow.EventName);
    readonly System.Windows.Forms.Timer _updateTimer = new() { Interval = 6 * 60 * 60 * 1000 };
    readonly System.Windows.Forms.Timer _firstCheck = new() { Interval = 20_000 };
    static CoreWebView2Environment? _env;

    public MainForm(bool startHidden)
    {
        _startHidden = startHidden;
        Text = "Prisma RGB";
        Width = 1180; Height = 800;
        MinimumSize = new Size(900, 620);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(11, 11, 18);
        using (var s = typeof(MainForm).Assembly.GetManifestResourceStream("PrismaRGB.prisma.ico"))
            Icon = s != null ? new Icon(s) : SystemIcons.Application;

        _engine = new Engine(Settings.Load());
        _engine.DevicesChanged += () => Ui(PushState);
        _engine.PreviewFrame += json => Ui(() => Post($"{{\"type\":\"frame\",\"data\":{json}}}"));

        var menu = new ContextMenuStrip();
        menu.Items.Add("Abrir Prisma RGB", null, (_, _) => ShowFromTray());
        menu.Items.Add("Pausar / retomar luzes", null, (_, _) => { _engine.Settings.Paused = !_engine.Settings.Paused; _engine.Settings.Save(); _engine.SettingsChanged(); PushState(); });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Sair", null, (_, _) => ExitApp());
        _tray = new NotifyIcon { Icon = Icon, Text = "Prisma RGB", Visible = true, ContextMenuStrip = menu };
        _tray.DoubleClick += (_, _) => ShowFromTray();

        ThreadPool.RegisterWaitForSingleObject(_showEvent, (_, _) => Ui(ShowFromTray), null, -1, false);

        _firstCheck.Tick += async (_, _) => { _firstCheck.Stop(); await CheckUpdatesAsync(auto: true); };
        _updateTimer.Tick += async (_, _) => await CheckUpdatesAsync(auto: true);
        _firstCheck.Start();
        _updateTimer.Start();
    }

    protected override void SetVisibleCore(bool value)
    {
        // Started with Windows: create the window handle but stay in the tray, with no web view at all.
        if (_startHidden && !IsHandleCreated)
        {
            CreateHandle();
            value = false;
            _engine.Start();
            TrimMemorySoon();
        }
        base.SetVisibleCore(value);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int dark = 1;
        DwmSetWindowAttribute(Handle, 20, ref dark, 4);  // dark title bar
        int mica = 2;
        DwmSetWindowAttribute(Handle, 38, ref mica, 4);  // Mica backdrop on Windows 11
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        if (!_startHidden) _engine.Start();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible) _ = CreateWebAsync();
        else DestroyWeb();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (_engine == null) return; // the constructor sets the size before the engine exists
        _engine.PreviewEnabled = _webReady && Visible && WindowState != FormWindowState.Minimized;
    }

    // ───────────────────────── Web interface lifetime ─────────────────────────

    async Task CreateWebAsync()
    {
        if (_web != null) return;
        var web = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(11, 11, 18) };
        _web = web;
        Controls.Add(web);
        try
        {
            string data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PrismaRGB", "WebView2");
            _env ??= await CoreWebView2Environment.CreateAsync(null, data,
                new CoreWebView2EnvironmentOptions("--disable-features=msSmartScreenProtection --disable-background-networking"));
            await web.EnsureCoreWebView2Async(_env);
            if (_web != web) return; // window was closed meanwhile
            var core = web.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.SetVirtualHostNameToFolderMapping("prisma.local", Path.Combine(AppContext.BaseDirectory, "ui"), CoreWebView2HostResourceAccessKind.DenyCors);
            Directory.CreateDirectory(DevicePhotos.Folder);
            core.SetVirtualHostNameToFolderMapping("photos.prisma.local", DevicePhotos.Folder, CoreWebView2HostResourceAccessKind.Allow);
            core.WebMessageReceived += OnMessage;
            core.Navigate("https://prisma.local/index.html");
        }
        catch (Exception ex)
        {
            MessageBox.Show("Não foi possível abrir a interface (WebView2): " + ex.Message, "Prisma RGB");
        }
    }

    void DestroyWeb()
    {
        _webReady = false;
        _engine.PreviewEnabled = false;
        if (_web == null) return;
        var web = _web;
        _web = null;
        Controls.Remove(web);
        web.Dispose(); // ends the browser processes, giving back their memory
        TrimMemorySoon();
    }

    /// <summary>Hands unused memory back to Windows shortly after the window goes away.</summary>
    void TrimMemorySoon()
    {
        Task.Delay(1500).ContinueWith(_ =>
        {
            GC.Collect(2, GCCollectionMode.Aggressive, true, true);
            GC.WaitForPendingFinalizers();
            SetProcessWorkingSetSize(Process.GetCurrentProcess().Handle, -1, -1);
        });
    }

    // ───────────────────────── Messages from the page ─────────────────────────

    void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        var msg = JsonNode.Parse(e.WebMessageAsJson);
        var s = _engine.Settings;
        switch ((string?)msg?["type"])
        {
            case "ready":
                _webReady = true;
                OnResize(EventArgs.Empty);
                PushState();
                break;
            case "set":
                var p = msg["settings"]!;
                if (p["effect"] is { } ef) s.Effect = (string)ef!;
                if (p["color1"] is { } a) s.Color1 = (string)a!;
                if (p["color2"] is { } b) s.Color2 = (string)b!;
                if (p["brightness"] is { } br) s.Brightness = (int)br;
                if (p["speed"] is { } sp) s.Speed = (int)sp;
                if (p["paused"] is { } pa) s.Paused = (bool)pa;
                s.Save();
                _engine.SettingsChanged();
                PushState();
                break;
            case "device":
                s.Devices[(string)msg["key"]!] = (bool)msg["on"]!;
                s.Save();
                _engine.SettingsChanged();
                PushState();
                break;
            case "rescan":
                _engine.Rescan((bool)msg["admin"]!);
                break;
            case "startup":
                try { Settings.StartWithWindows = (bool)msg["on"]!; } catch { }
                PushState();
                break;
            case "autoUpdate":
                s.AutoUpdate = (bool)msg["on"]!;
                s.Save();
                PushState();
                break;
            case "checkUpdate":
                _ = CheckUpdatesAsync(auto: false);
                break;
            case "installUpdate":
                if (_updater.ReadyVersion != null && _updater.LaunchInstaller(reopenHidden: false)) ExitApp();
                break;
            case "photos":
                _ = LoadPhotosAsync();
                break;
            case "photoNext":
                _ = ChangePhotoAsync((string)msg["key"]!);
                break;
            case "photoFile":
                PickPhoto((string)msg["key"]!);
                break;
            case "openLighting":
                Process.Start(new ProcessStartInfo("ms-settings:personalization-lighting") { UseShellExecute = true });
                break;
        }
    }

    // ───────────────────────── Photos ─────────────────────────

    async Task LoadPhotosAsync()
    {
        foreach (var dev in _engine.Devices.ToList())
        {
            int choice = _engine.Settings.PhotoChoice.GetValueOrDefault(dev.Key, 0);
            if (choice < 0 && !File.Exists(DevicePhotos.PathFor(dev.Key))) choice = 0;
            string? path = await Task.Run(() => DevicePhotos.GetAsync(dev, Math.Max(0, choice), force: false));
            SendPhoto(dev.Key, path);
        }
    }

    async Task ChangePhotoAsync(string key)
    {
        var dev = _engine.Devices.FirstOrDefault(d => d.Key == key);
        if (dev == null) return;
        int next = Math.Max(0, _engine.Settings.PhotoChoice.GetValueOrDefault(key, 0)) + 1;
        _engine.Settings.PhotoChoice[key] = next;
        _engine.Settings.Save();
        Post(JsonSerializer.Serialize(new { type = "photo", key, loading = true }));
        string? path = await Task.Run(() => DevicePhotos.GetAsync(dev, next, force: true));
        SendPhoto(key, path);
    }

    void PickPhoto(string key)
    {
        var dev = _engine.Devices.FirstOrDefault(d => d.Key == key);
        if (dev == null) return;
        using var dlg = new OpenFileDialog { Title = "Escolha uma foto para " + dev.Name, Filter = "Imagens|*.png;*.jpg;*.jpeg;*.webp;*.bmp" };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        string? path = DevicePhotos.FromFile(dev, dlg.FileName);
        if (path != null) { _engine.Settings.PhotoChoice[key] = -1; _engine.Settings.Save(); }
        SendPhoto(key, path);
    }

    void SendPhoto(string key, string? path)
    {
        string? url = path == null ? null : $"https://photos.prisma.local/{Path.GetFileName(path)}?v={File.GetLastWriteTimeUtc(path).Ticks}";
        Ui(() => Post(JsonSerializer.Serialize(new { type = "photo", key, url })));
    }

    // ───────────────────────── Updates ─────────────────────────

    async Task CheckUpdatesAsync(bool auto)
    {
        if (auto && !_engine.Settings.AutoUpdate) return;
        PushState();
        bool ready = await _updater.CheckAndDownloadAsync();
        PushState();
        // Nobody is looking at the window: install right away, the lights blink for a second at most.
        if (ready && auto && !Visible && _updater.LaunchInstaller(reopenHidden: true)) ExitApp();
    }

    // ───────────────────────── State to the page ─────────────────────────

    void PushState()
    {
        if (!_webReady) return;
        var s = _engine.Settings;
        var state = new
        {
            type = "state",
            status = _engine.Status,
            isAdmin = _engine.IsAdmin,
            startup = Settings.StartWithWindows,
            version = Updater.CurrentText,
            update = new { auto = s.AutoUpdate, status = _updater.Status, ready = _updater.ReadyVersion },
            settings = new { effect = s.Effect, color1 = s.Color1, color2 = s.Color2, brightness = s.Brightness, speed = s.Speed, paused = s.Paused },
            devices = _engine.Devices.Select(d => new
            {
                index = d.Index, key = d.Key, name = d.Name, vendor = d.Vendor, kind = d.Kind, leds = d.LedCount,
                on = !s.Devices.TryGetValue(d.Key, out var on) || on,
                matrixW = d.MatrixW, matrixH = d.MatrixH, matrix = d.Matrix,
            }),
        };
        Post(JsonSerializer.Serialize(state));
    }

    void Post(string json)
    {
        if (_webReady && _web?.CoreWebView2 != null) _web.CoreWebView2.PostWebMessageAsJson(json);
    }

    void Ui(Action a)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(a); } catch (InvalidOperationException) { }
    }

    void ShowFromTray()
    {
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_exiting && e.CloseReason == CloseReason.UserClosing)
        {
            // Closing the window keeps the lights running from the tray.
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnFormClosing(e);
    }

    void ExitApp()
    {
        _exiting = true;
        _tray.Visible = false;
        _updateTimer.Stop();
        DestroyWeb();
        _engine.Dispose();
        Close();
        Application.Exit();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _tray.Dispose(); _showEvent.Dispose(); _updateTimer.Dispose(); _firstCheck.Dispose(); }
        base.Dispose(disposing);
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    [DllImport("kernel32.dll")]
    static extern bool SetProcessWorkingSetSize(IntPtr process, nint min, nint max);
}
