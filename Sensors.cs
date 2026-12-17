using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace PrismaRGB;

/// <summary>Listens to what the PC is playing (loopback) and reports loudness and bass, 0..1.</summary>
public sealed class AudioMeter : IDisposable
{
    WasapiLoopbackCapture? _cap;
    float _level, _bass, _peak = 0.05f, _bassPeak = 0.05f, _lp;
    public float Level => _level;
    public float Bass => _bass;
    public bool Running => _cap != null;

    public void Start()
    {
        if (_cap != null) return;
        try
        {
            _cap = new WasapiLoopbackCapture();
            _cap.DataAvailable += OnData;
            _cap.RecordingStopped += (_, _) => { };
            _cap.StartRecording();
        }
        catch { _cap = null; }
    }

    public void Stop()
    {
        var c = _cap; _cap = null;
        try { c?.StopRecording(); c?.Dispose(); } catch { }
        _level = _bass = 0;
    }

    void OnData(object? s, WaveInEventArgs e)
    {
        var fmt = _cap?.WaveFormat;
        if (fmt == null || fmt.Encoding != WaveFormatEncoding.IeeeFloat || e.BytesRecorded == 0) return;
        int ch = fmt.Channels;
        var samples = MemoryMarshal.Cast<byte, float>(e.Buffer.AsSpan(0, e.BytesRecorded));
        double sum = 0, bsum = 0;
        float a = 1f - MathF.Exp(-2f * MathF.PI * 150f / fmt.SampleRate); // ~150 Hz low-pass
        int n = 0;
        for (int i = 0; i + ch - 1 < samples.Length; i += ch)
        {
            float v = 0;
            for (int c = 0; c < ch; c++) v += samples[i + c];
            v /= ch;
            _lp += a * (v - _lp);
            sum += v * v; bsum += _lp * _lp; n++;
        }
        if (n == 0) return;
        float rms = (float)Math.Sqrt(sum / n), brms = (float)Math.Sqrt(bsum / n);
        _peak = Math.Max(rms, _peak * 0.995f); _bassPeak = Math.Max(brms, _bassPeak * 0.995f);
        float lv = Math.Clamp(rms / Math.Max(0.02f, _peak), 0, 1);
        float bv = Math.Clamp(brms / Math.Max(0.02f, _bassPeak), 0, 1);
        _level = lv > _level ? lv : _level * 0.85f + lv * 0.15f;
        _bass = bv > _bass ? bv : _bass * 0.8f + bv * 0.2f;
    }

    public void Dispose() => Stop();
}

/// <summary>Grabs a tiny, averaged copy of the screen so the lights can follow what is on it.</summary>
public sealed class ScreenSampler : IDisposable
{
    public const int W = 32, H = 18;
    readonly Bitmap _bmp = new(W, H, PixelFormat.Format32bppRgb);
    public readonly (float r, float g, float b)[] Columns = new (float, float, float)[W];

    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool StretchBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int sw, int sh, int rop);
    [DllImport("gdi32.dll")] static extern int SetStretchBltMode(IntPtr dc, int mode);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);

    public void Sample()
    {
        IntPtr screen = GetDC(IntPtr.Zero);
        try
        {
            using (var g = Graphics.FromImage(_bmp))
            {
                IntPtr dst = g.GetHdc();
                SetStretchBltMode(dst, 4); // HALFTONE averages the pixels
                StretchBlt(dst, 0, 0, W, H, screen, 0, 0, GetSystemMetrics(0), GetSystemMetrics(1), 0x00CC0020);
                g.ReleaseHdc(dst);
            }
        }
        finally { ReleaseDC(IntPtr.Zero, screen); }

        var data = _bmp.LockBits(new Rectangle(0, 0, W, H), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            unsafe
            {
                byte* p = (byte*)data.Scan0;
                for (int x = 0; x < W; x++)
                {
                    float r = 0, gg = 0, b = 0, wsum = 0;
                    for (int y = 0; y < H; y++)
                    {
                        byte* px = p + y * data.Stride + x * 4;
                        float pr = px[2] / 255f, pg = px[1] / 255f, pb = px[0] / 255f;
                        // Saturated pixels count more, so a dark UI with a colourful video still shows colour.
                        float mx = Math.Max(pr, Math.Max(pg, pb)), mn = Math.Min(pr, Math.Min(pg, pb));
                        float w = 0.2f + (mx - mn) * 2f;
                        r += pr * w; gg += pg * w; b += pb * w; wsum += w;
                    }
                    var (or, og, ob) = Columns[x];
                    Columns[x] = (or * 0.6f + r / wsum * 0.4f, og * 0.6f + gg / wsum * 0.4f, ob * 0.6f + b / wsum * 0.4f);
                }
            }
        }
        finally { _bmp.UnlockBits(data); }
    }

    public void Dispose() => _bmp.Dispose();
}
