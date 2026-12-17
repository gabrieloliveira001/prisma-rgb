using System.Diagnostics;
using System.Net.Sockets;
using System.Text;

namespace PrismaRGB;

/// <summary>
/// Runs OpenRGB in the background, keeps the device list, and paints every light from one shared clock
/// so all devices stay in step.
/// </summary>
public sealed class Engine : IDisposable
{
    public const int Fps = 30;

    public Settings Settings { get; }
    public List<RgbDevice> Devices { get; private set; } = [];
    public string Status { get; private set; } = "Iniciando…";
    public bool IsAdmin { get; private set; }

    /// <summary>Raised when the device list or connection status changes.</summary>
    public event Action? DevicesChanged;
    /// <summary>Raised about 15 times a second with the current colours, for the on-screen preview.</summary>
    public event Action<string>? PreviewFrame;

    readonly Thread _thread;
    volatile bool _stop;
    volatile bool _settingsDirty = true;
    volatile int _restartRequest; // 0 none, 1 normal, 2 as admin
    OpenRgbClient? _client;
    Process? _openRgb;
    readonly AudioMeter _audio = new();
    readonly ScreenSampler _screen = new();
    readonly Random _rng = new();
    float[] _stars = [];
    readonly Dictionary<int, uint[]> _buffers = new();
    readonly StringBuilder _previewSb = new(4096);
    long _connectedAt;
    int _autoRetries;
    (float r, float g, float b) _c1, _c2;

    /// <summary>Only build preview frames while the window is on screen.</summary>
    public volatile bool PreviewEnabled;

    public Engine(Settings settings)
    {
        Settings = settings;
        // Below-normal priority: games and everything else always win.
        _thread = new Thread(Run) { IsBackground = true, Name = "Prisma engine", Priority = ThreadPriority.BelowNormal };
    }

    static void AppendHex(StringBuilder sb, uint v)
    {
        const string digits = "0123456789abcdef";
        sb.Append(digits[(int)(v >> 4) & 0xF]).Append(digits[(int)v & 0xF]);
    }

    public void Start() => _thread.Start();
    public void SettingsChanged() => _settingsDirty = true;
    public void Rescan(bool asAdmin) => _restartRequest = asAdmin ? 2 : 1;

    static string OpenRgbExe => Path.Combine(AppContext.BaseDirectory, "openrgb", "OpenRGB.exe");

    void SetStatus(string s) { Status = s; DevicesChanged?.Invoke(); }

    void Run()
    {
        var sw = Stopwatch.StartNew();
        long frame = 0;
        long lastStaticSend = -999999;
        while (!_stop)
        {
            long frameStart = sw.ElapsedMilliseconds;
            try
            {
                if (_restartRequest != 0) { RestartOpenRgb(_restartRequest == 2); _restartRequest = 0; }
                if (_client == null || !_client.Connected) { Connect(); _connectedAt = sw.ElapsedMilliseconds; continue; }

                _client.Poll();
                if (_client.DeviceListChanged) LoadDevices();

                // Wireless Logitech gear sometimes misses the first scan: retry a couple of times on our own.
                if (Devices.Count == 0 && _autoRetries < 2 && sw.ElapsedMilliseconds - _connectedAt > 25_000)
                {
                    _autoRetries++;
                    RestartOpenRgb(false);
                    _connectedAt = sw.ElapsedMilliseconds;
                    continue;
                }

                float t = sw.ElapsedMilliseconds / 1000f;
                string effect = Settings.Effect;
                bool animated = effect != "static" && !Settings.Paused;
                UpdateSensors(effect);

                // A still colour is re-sent every few seconds only, in case a wireless device woke up.
                bool send = animated || _settingsDirty || sw.ElapsedMilliseconds - lastStaticSend > 5000;
                bool wantPreview = PreviewEnabled && frame % 2 == 0;
                if (!send && !wantPreview)
                {
                    frame++;
                    Thread.Sleep(200); // nothing to do: stay asleep instead of spinning at 30 fps
                    continue;
                }

                _c1 = ParseHex(Settings.Color1);
                _c2 = ParseHex(Settings.Color2);
                var preview = wantPreview ? _previewSb.Clear().Append('{') : null;
                bool first = true;

                var devices = Devices;
                int n = 0;
                foreach (var d in devices) if (Enabled(d)) n++;
                int slot = 0;
                foreach (var dev in devices)
                {
                    if (!_buffers.TryGetValue(dev.Index, out var colors) || colors.Length != dev.LedCount)
                        _buffers[dev.Index] = colors = new uint[dev.LedCount];
                    if (Enabled(dev))
                    {
                        Paint(dev, colors, t, slot, Math.Max(1, n));
                        slot++;
                    }
                    else Array.Clear(colors);
                    if (send && dev.LedCount > 0) _client.UpdateLeds(dev.Index, colors);
                    if (preview != null)
                    {
                        if (!first) preview.Append(',');
                        first = false;
                        preview.Append('"').Append(dev.Index).Append("\":\"");
                        foreach (var c in colors) { AppendHex(preview, c & 0xFF); AppendHex(preview, (c >> 8) & 0xFF); AppendHex(preview, (c >> 16) & 0xFF); }
                        preview.Append('"');
                    }
                }
                if (send && !animated) lastStaticSend = sw.ElapsedMilliseconds;
                _settingsDirty = false;
                if (preview != null) PreviewFrame?.Invoke(preview.Append('}').ToString());
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or InvalidOperationException)
            {
                _client?.Dispose(); _client = null;
                SetStatus("Conexão com o OpenRGB perdida, reconectando…");
                Thread.Sleep(1000);
            }
            frame++;
            int wait = (int)(1000 / Fps - (sw.ElapsedMilliseconds - frameStart));
            if (wait > 0) Thread.Sleep(wait);
        }
    }

    bool Enabled(RgbDevice d) => !Settings.Devices.TryGetValue(d.Key, out var on) || on;

    void UpdateSensors(string effect)
    {
        if (effect == "music") _audio.Start(); else if (_audio.Running) _audio.Stop();
        if (effect == "screen") { try { _screen.Sample(); } catch { } }
    }

    // ───────────────────────── OpenRGB process & connection ─────────────────────────

    void Connect()
    {
        SetStatus("Conectando ao OpenRGB…");
        for (int attempt = 0; attempt < 2 && !_stop; attempt++)
        {
            try
            {
                _client = new OpenRgbClient();
                LoadDevices();
                return;
            }
            catch (SocketException)
            {
                if (attempt == 0) StartOpenRgb(false);
            }
        }
        if (_client == null)
        {
            SetStatus(File.Exists(OpenRgbExe) ? "Não consegui iniciar o OpenRGB" : "OpenRGB não encontrado na pasta do app");
            Thread.Sleep(3000);
        }
    }

    void StartOpenRgb(bool admin)
    {
        if (!File.Exists(OpenRgbExe)) return;
        SetStatus(admin ? "Procurando dispositivos (modo administrador)…" : "Procurando dispositivos…");
        var psi = new ProcessStartInfo(OpenRgbExe, "--server --server-port 6742 --noautoconnect")
        {
            WorkingDirectory = Path.GetDirectoryName(OpenRgbExe)!,
            WindowStyle = ProcessWindowStyle.Hidden,
            UseShellExecute = admin,
            CreateNoWindow = true,
        };
        if (admin) psi.Verb = "runas";
        try
        {
            _openRgb = Process.Start(psi);
            IsAdmin = admin;
            if (!admin) try { _openRgb!.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
        }
        catch { return; } // the user said no to the admin prompt
        for (int i = 0; i < 40 && !_stop; i++)
        {
            Thread.Sleep(250);
            try { using var probe = new TcpClient(); probe.Connect("127.0.0.1", 6742); return; } catch { }
        }
    }

    void RestartOpenRgb(bool admin)
    {
        _client?.Dispose(); _client = null;
        StopOpenRgb();
        foreach (var p in Process.GetProcessesByName("OpenRGB"))
        {
            try { if (p.MainModule?.FileName?.Equals(OpenRgbExe, StringComparison.OrdinalIgnoreCase) == true) { p.Kill(); p.WaitForExit(3000); } }
            catch { } // an elevated copy can only be stopped by the admin prompt below replacing it
        }
        Devices = [];
        DevicesChanged?.Invoke();
        StartOpenRgb(admin);
    }

    void StopOpenRgb()
    {
        try { if (_openRgb is { HasExited: false }) { _openRgb.Kill(); _openRgb.WaitForExit(3000); } } catch { }
        _openRgb = null;
    }

    void LoadDevices()
    {
        if (_client == null) return;
        var list = _client.GetDevices();
        foreach (var d in list) if (d.LedCount > 0) _client.SetDirectMode(d.Index);
        Devices = list;
        if (list.Count > 0) _autoRetries = 0;
        _settingsDirty = true;
        SetStatus(list.Count == 0 ? "Procurando dispositivos…" : "Sincronizado");
    }

    // ───────────────────────── Effects ─────────────────────────

    void Paint(RgbDevice dev, uint[] colors, float t, int slot, int slots)
    {
        if (Settings.Paused) { Array.Clear(colors); return; }
        var c1 = _c1;
        var c2 = _c2;
        float speed = 0.1f + Settings.Speed / 100f * 2.4f;
        float bright = Settings.Brightness / 100f;
        if (_stars.Length < 4096) _stars = new float[4096];

        for (int i = 0; i < colors.Length; i++)
        {
            var p = dev.Points[i];
            // Devices sit side by side on one shared line, so a wave flows from one to the next.
            float gx = (slot + 0.1f + p.X * 0.8f) / slots;
            float gy = p.Y;
            (float r, float g, float b) col = Settings.Effect switch
            {
                "static" => c1,
                "breathing" => Breathing(c1, c2, t, speed),
                "spectrum" => Hsv(t * speed * 0.15f, 1, 1),
                "gradient" => Mix(c1, c2, 0.5f + 0.5f * MathF.Sin((gx * 2.2f - t * speed * 0.6f) * MathF.PI)),
                "starlight" => Starlight(dev.Index * 512 + i, c1, c2, speed),
                "ripple" => Ripple(gx, gy, t, speed),
                "music" => Music(gx, t, speed),
                "screen" => Screen(gx),
                _ => Hsv(gx * 1.2f - t * speed * 0.35f, 1, 1), // rainbow wave
            };
            colors[i] = Pack(col.r * bright, col.g * bright, col.b * bright);
        }
    }

    static (float, float, float) Breathing((float r, float g, float b) c1, (float r, float g, float b) c2, float t, float speed)
    {
        float phase = t * speed * 0.6f;
        float k = 0.5f - 0.5f * MathF.Cos(phase * MathF.PI * 2);
        k = k * k; // spend more time near dark, which reads as breathing
        var c = ((int)MathF.Floor(phase)) % 2 == 0 ? c1 : c2;
        return (c.r * k, c.g * k, c.b * k);
    }

    (float, float, float) Starlight(int id, (float r, float g, float b) star, (float r, float g, float b) bg, float speed)
    {
        id %= _stars.Length;
        float s = _stars[id];
        s = Math.Max(0, s - 0.02f * speed);
        if (s <= 0 && _rng.NextDouble() < 0.004 * speed) s = 1;
        _stars[id] = s;
        var dim = (bg.r * 0.12f, bg.g * 0.12f, bg.b * 0.12f);
        return Mix(dim, star, s);
    }

    static (float, float, float) Ripple(float gx, float gy, float t, float speed)
    {
        float d = MathF.Sqrt((gx - 0.5f) * (gx - 0.5f) * 4 + (gy - 0.5f) * (gy - 0.5f) * 0.3f);
        float wave = 0.5f + 0.5f * MathF.Sin((d * 6 - t * speed * 2) * MathF.PI);
        return Hsv(d * 0.5f - t * speed * 0.1f, 1, 0.15f + 0.85f * wave * wave);
    }

    (float, float, float) Music(float gx, float t, float speed)
    {
        float level = _audio.Level, bass = _audio.Bass;
        // A meter that fills from the middle out, coloured by position, with the bass pushing the hue.
        float dist = MathF.Abs(gx - 0.5f) * 2;
        float lit = dist <= level ? 1 : Math.Max(0, 1 - (dist - level) * 6);
        float hue = 0.62f - dist * 0.55f + bass * 0.15f + t * speed * 0.02f;
        float v = 0.06f + 0.94f * lit * (0.5f + 0.5f * bass);
        return Hsv(hue, 1, v);
    }

    (float, float, float) Screen(float gx)
    {
        float fx = Math.Clamp(gx, 0, 1) * (ScreenSampler.W - 1);
        int x0 = (int)fx, x1 = Math.Min(x0 + 1, ScreenSampler.W - 1);
        var a = _screen.Columns[x0]; var b = _screen.Columns[x1];
        var c = Mix(a, b, fx - x0);
        // Push saturation up a little: LEDs look washed out with raw screen colours.
        float mx = Math.Max(c.Item1, Math.Max(c.Item2, c.Item3));
        if (mx <= 0.001f) return (0, 0, 0);
        float boost = 1.35f;
        return (Math.Clamp(mx - (mx - c.Item1) * boost, 0, 1), Math.Clamp(mx - (mx - c.Item2) * boost, 0, 1), Math.Clamp(mx - (mx - c.Item3) * boost, 0, 1));
    }

    // ───────────────────────── Colour helpers ─────────────────────────

    public static (float r, float g, float b) ParseHex(string hex)
    {
        hex = hex.TrimStart('#');
        if (hex.Length != 6) return (1, 1, 1);
        int v = Convert.ToInt32(hex, 16);
        return (((v >> 16) & 0xFF) / 255f, ((v >> 8) & 0xFF) / 255f, (v & 0xFF) / 255f);
    }

    static (float, float, float) Mix((float r, float g, float b) a, (float r, float g, float b) b, float k)
        => (a.r + (b.r - a.r) * k, a.g + (b.g - a.g) * k, a.b + (b.b - a.b) * k);

    static (float, float, float) Hsv(float h, float s, float v)
    {
        h -= MathF.Floor(h);
        float i = MathF.Floor(h * 6), f = h * 6 - i;
        float p = v * (1 - s), q = v * (1 - f * s), u = v * (1 - (1 - f) * s);
        return ((int)i % 6) switch
        {
            0 => (v, u, p), 1 => (q, v, p), 2 => (p, v, u),
            3 => (p, q, v), 4 => (u, p, v), _ => (v, p, q),
        };
    }

    static uint Pack(float r, float g, float b)
    {
        uint R = (uint)Math.Clamp(r * 255 + 0.5f, 0, 255), G = (uint)Math.Clamp(g * 255 + 0.5f, 0, 255), B = (uint)Math.Clamp(b * 255 + 0.5f, 0, 255);
        return R | (G << 8) | (B << 16);
    }

    public void Dispose()
    {
        _stop = true;
        _thread.Join(2000);
        // Leave the lights dark rather than frozen on a random frame.
        try { if (_client != null) foreach (var d in Devices) if (d.LedCount > 0) _client.UpdateLeds(d.Index, new uint[d.LedCount]); } catch { }
        _client?.Dispose();
        _audio.Dispose();
        _screen.Dispose();
        StopOpenRgb();
    }
}
