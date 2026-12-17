using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PrismaRGB;

/// <summary>
/// Finds a product photo for each device on the web (DuckDuckGo image search), removes a plain
/// background and keeps the result on disk, so it is only downloaded once.
/// </summary>
public static partial class DevicePhotos
{
    public static string Folder { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PrismaRGB", "photos");

    static readonly HttpClient Http = CreateHttp();
    static readonly SemaphoreSlim Gate = new(1, 1);

    static HttpClient CreateHttp()
    {
        var h = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(20) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36");
        h.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-US,en;q=0.8");
        return h;
    }

    public static string FileName(string deviceKey) =>
        Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(deviceKey)))[..16].ToLowerInvariant() + ".png";

    public static string PathFor(string deviceKey) => Path.Combine(Folder, FileName(deviceKey));

    /// <summary>Returns the cached photo, or searches the web and stores result number <paramref name="choice"/>.</summary>
    public static async Task<string?> GetAsync(RgbDevice dev, int choice, bool force)
    {
        string path = PathFor(dev.Key);
        if (!force && File.Exists(path)) return path;
        string miss = path + ".miss";
        if (!force && File.Exists(miss) && File.GetLastWriteTimeUtc(miss) > DateTime.UtcNow.AddDays(-3)) return null;

        await Gate.WaitAsync();
        try
        {
            Directory.CreateDirectory(Folder);
            var urls = await SearchAsync(dev);
            // Try the chosen result first, then the ones after it, until one downloads and decodes.
            for (int i = 0; i < urls.Count; i++)
            {
                var (image, thumb) = urls[(choice + i) % urls.Count];
                foreach (var u in new[] { image, thumb })
                {
                    if (string.IsNullOrEmpty(u)) continue;
                    try
                    {
                        var bytes = await Http.GetByteArrayAsync(u);
                        if (bytes.Length > 12_000_000) continue;
                        using var ms = new MemoryStream(bytes);
                        using var src = new Bitmap(ms);
                        using var cut = Cutout(src);
                        cut.Save(path, ImageFormat.Png);
                        File.Delete(miss);
                        return path;
                    }
                    catch { }
                }
            }
            File.WriteAllText(miss, "");
            return null;
        }
        catch
        {
            return File.Exists(path) ? path : null;
        }
        finally { Gate.Release(); }
    }

    /// <summary>Uses a picture the user picked instead of the web result.</summary>
    public static string? FromFile(RgbDevice dev, string file)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            using var src = new Bitmap(file);
            using var cut = Cutout(src);
            string path = PathFor(dev.Key);
            cut.Save(path, ImageFormat.Png);
            return path;
        }
        catch { return null; }
    }

    /// <summary>Online list of official product photos, kept in the app's repository so it grows without app updates.</summary>
    const string CatalogUrl = "https://raw.githubusercontent.com/" + Updater.Repo + "/feat/mundo/catalog/photos.json";
    static string CatalogCache => Path.Combine(Folder, "catalog.json");

    static async Task<List<(string image, string thumb)>> SearchAsync(RgbDevice dev)
    {
        var list = new List<(string, string)>();
        foreach (var u in await FromCatalogAsync(dev)) list.Add((u, ""));
        try { list.AddRange(await FromCommonsAsync(dev)); } catch { }
        return list;
    }

    static async Task<List<string>> FromCatalogAsync(RgbDevice dev)
    {
        string json;
        try
        {
            if (File.Exists(CatalogCache) && File.GetLastWriteTimeUtc(CatalogCache) > DateTime.UtcNow.AddDays(-1))
                json = await File.ReadAllTextAsync(CatalogCache);
            else
            {
                json = await Http.GetStringAsync(CatalogUrl);
                await File.WriteAllTextAsync(CatalogCache, json);
            }
        }
        catch
        {
            if (!File.Exists(CatalogCache)) return [];
            json = await File.ReadAllTextAsync(CatalogCache);
        }

        string full = dev.Vendor + " " + dev.Name;
        using var doc = JsonDocument.Parse(json);
        foreach (var entry in doc.RootElement.GetProperty("devices").EnumerateArray())
        {
            // An entry matches when every word group in "match" appears in the device name.
            bool ok = entry.GetProperty("match").EnumerateArray()
                .All(m => (m.GetString() ?? "").Split('|').Any(alt => full.Contains(alt, StringComparison.OrdinalIgnoreCase)));
            if (ok) return entry.GetProperty("images").EnumerateArray().Select(i => i.GetString() ?? "").Where(s => s.Length > 0).ToList();
        }
        return [];
    }

    static async Task<List<(string, string)>> FromCommonsAsync(RgbDevice dev)
    {
        // Free-licensed pictures from Wikimedia Commons, searched by vendor + model.
        string model = string.Join(' ', dev.Name.Split(' ').Take(3));
        string q = Uri.EscapeDataString($"{dev.Vendor} {model}");
        using var doc = JsonDocument.Parse(await Http.GetStringAsync(
            $"https://commons.wikimedia.org/w/api.php?action=query&format=json&generator=search&gsrnamespace=6&gsrlimit=8&gsrsearch={q}&prop=imageinfo&iiprop=url&iiurlwidth=600"));
        var list = new List<(string, string)>();
        if (!doc.RootElement.TryGetProperty("query", out var query)) return list;
        foreach (var p in query.GetProperty("pages").EnumerateObject())
        {
            var info = p.Value.GetProperty("imageinfo")[0];
            string thumb = info.TryGetProperty("thumburl", out var t) ? t.GetString() ?? "" : "";
            if (thumb.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || thumb.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) list.Add((thumb, ""));
        }
        return list;
    }

    /// <summary>
    /// Shrinks the picture, and when its border is a plain light background (typical product shot),
    /// makes that background transparent with soft edges and crops to the product.
    /// </summary>
    static Bitmap Cutout(Bitmap src)
    {
        const int Max = 520;
        float k = Math.Min(1f, Max / (float)Math.Max(src.Width, src.Height));
        int w = Math.Max(1, (int)(src.Width * k)), h = Math.Max(1, (int)(src.Height * k));
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.Clear(Color.Transparent);
            g.DrawImage(src, 0, 0, w, h);
        }

        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
        int[] px = new int[w * h];
        System.Runtime.InteropServices.Marshal.Copy(data.Scan0, px, 0, px.Length);

        // Background colour = average of the border, only if the border is uniform and light.
        long sr = 0, sg = 0, sb = 0; int cnt = 0;
        IEnumerable<int> Border()
        {
            for (int x = 0; x < w; x++) { yield return x; yield return (h - 1) * w + x; }
            for (int y = 0; y < h; y++) { yield return y * w; yield return y * w + w - 1; }
        }
        // Already transparent around the product (official PNGs): just crop to it.
        int clear = Border().Count(i => ((px[i] >> 24) & 255) < 20);
        if (clear > Border().Count() * 0.85)
        {
            int x0 = w, y0 = h, x1 = 0, y1 = 0;
            for (int i = 0; i < px.Length; i++)
                if (((px[i] >> 24) & 255) > 30) { int x = i % w, y = i / w; x0 = Math.Min(x0, x); x1 = Math.Max(x1, x); y0 = Math.Min(y0, y); y1 = Math.Max(y1, y); }
            bmp.UnlockBits(data);
            if (x1 <= x0 + 10 || y1 <= y0 + 10) return bmp;
            var c2 = bmp.Clone(new Rectangle(x0, y0, x1 - x0 + 1, y1 - y0 + 1), PixelFormat.Format32bppArgb);
            bmp.Dispose();
            return c2;
        }

        foreach (int i in Border()) { int c = px[i]; sr += (c >> 16) & 255; sg += (c >> 8) & 255; sb += c & 255; cnt++; }
        int br = (int)(sr / cnt), bg = (int)(sg / cnt), bb = (int)(sb / cnt);
        int uniform = Border().Count(i => Dist(px[i], br, bg, bb) < 40);
        bool plain = uniform > cnt * 0.85 && (br + bg + bb) / 3 > 170;

        if (plain)
        {
            // Flood fill from the border through pixels close to the background colour.
            var alpha = new byte[w * h];
            Array.Fill(alpha, (byte)255);
            var stack = new Stack<int>();
            foreach (int i in Border()) if (Dist(px[i], br, bg, bb) < 48) { alpha[i] = 0; stack.Push(i); }
            while (stack.Count > 0)
            {
                int i = stack.Pop(); int x = i % w, y = i / w;
                void Try(int j) { if (alpha[j] != 0 && Dist(px[j], br, bg, bb) < 48) { alpha[j] = 0; stack.Push(j); } }
                if (x > 0) Try(i - 1); if (x < w - 1) Try(i + 1); if (y > 0) Try(i - w); if (y < h - 1) Try(i + w);
            }
            // Soft edge: pixels touching the background fade according to how close they are to it.
            for (int y = 1; y < h - 1; y++)
                for (int x = 1; x < w - 1; x++)
                {
                    int i = y * w + x;
                    if (alpha[i] == 0) continue;
                    if (alpha[i - 1] == 0 || alpha[i + 1] == 0 || alpha[i - w] == 0 || alpha[i + w] == 0)
                    {
                        float d = Dist(px[i], br, bg, bb);
                        alpha[i] = (byte)Math.Clamp((d - 20) * 3, 40, 255);
                    }
                }
            int minX = w, minY = h, maxX = 0, maxY = 0;
            for (int i = 0; i < px.Length; i++)
            {
                px[i] = (px[i] & 0x00FFFFFF) | (alpha[i] << 24);
                if (alpha[i] > 30) { int x = i % w, y = i / w; minX = Math.Min(minX, x); maxX = Math.Max(maxX, x); minY = Math.Min(minY, y); maxY = Math.Max(maxY, y); }
            }
            System.Runtime.InteropServices.Marshal.Copy(px, 0, data.Scan0, px.Length);
            bmp.UnlockBits(data);
            if (maxX > minX + 10 && maxY > minY + 10)
            {
                var crop = bmp.Clone(new Rectangle(minX, minY, maxX - minX + 1, maxY - minY + 1), PixelFormat.Format32bppArgb);
                bmp.Dispose();
                return crop;
            }
            return bmp;
        }
        bmp.UnlockBits(data);
        return bmp;
    }

    static float Dist(int c, int r, int g, int b)
    {
        int dr = ((c >> 16) & 255) - r, dg = ((c >> 8) & 255) - g, db = (c & 255) - b;
        return MathF.Sqrt(dr * dr + dg * dg + db * db);
    }
}
