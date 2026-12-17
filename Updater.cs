using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace PrismaRGB;

/// <summary>
/// Looks for a newer release on GitHub, downloads it, checks its SHA-256 and swaps the files
/// in after the app exits.
/// </summary>
public sealed class Updater
{
    public const string Repo = "gabrieloliveira001/prisma-rgb";
    const string AssetName = "PrismaRGB-update.zip";

    public static Version Current { get; } = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0);
    public static string CurrentText => $"{Current.Major}.{Current.Minor}.{Current.Build}";

    public string Status { get; private set; } = "";
    public string? ReadyVersion { get; private set; }
    string? _readyDir;
    bool _busy;

    static readonly HttpClient Http = CreateHttp();
    static HttpClient CreateHttp()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd($"PrismaRGB/{CurrentText}");
        h.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return h;
    }

    static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PrismaRGB", "update");

    /// <summary>Checks GitHub; when a newer version exists, downloads and prepares it. Returns true when one is ready.</summary>
    public async Task<bool> CheckAndDownloadAsync()
    {
        if (_busy) return ReadyVersion != null;
        if (ReadyVersion != null) return true;
        _busy = true;
        try
        {
            Status = "Verificando atualizações…";
            using var doc = JsonDocument.Parse(await Http.GetStringAsync($"https://api.github.com/repos/{Repo}/releases/latest"));
            var root = doc.RootElement;
            string tag = root.GetProperty("tag_name").GetString() ?? "";
            if (!Version.TryParse(tag.TrimStart('v', 'V'), out var latest) || latest <= Current)
            {
                Status = $"Você está na versão mais nova ({CurrentText})";
                return false;
            }

            string? zipUrl = null, shaUrl = null;
            foreach (var a in root.GetProperty("assets").EnumerateArray())
            {
                string name = a.GetProperty("name").GetString() ?? "";
                string url = a.GetProperty("browser_download_url").GetString() ?? "";
                if (name == AssetName) zipUrl = url;
                if (name == AssetName + ".sha256") shaUrl = url;
            }
            if (zipUrl == null || shaUrl == null) { Status = "A versão nova ainda não tem arquivo de atualização"; return false; }

            string ver = $"{latest.Major}.{latest.Minor}.{Math.Max(0, latest.Build)}";
            Status = $"Baixando a versão {ver}…";
            byte[] zip = await Http.GetByteArrayAsync(zipUrl);
            string expected = (await Http.GetStringAsync(shaUrl)).Trim().Split(' ', '\t')[0].ToLowerInvariant();
            string actual = Convert.ToHexString(SHA256.HashData(zip)).ToLowerInvariant();
            if (expected != actual) { Status = "O download da atualização veio corrompido; tento de novo mais tarde"; return false; }

            string dir = Path.Combine(Root, ver);
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            Directory.CreateDirectory(dir);
            using (var ms = new MemoryStream(zip))
                ZipFile.ExtractToDirectory(ms, dir);
            if (!File.Exists(Path.Combine(dir, "PrismaRGB.exe"))) { Status = "Arquivo de atualização inválido"; return false; }

            _readyDir = dir;
            ReadyVersion = ver;
            Status = $"Versão {ver} pronta para instalar";
            return true;
        }
        catch (HttpRequestException) { Status = "Sem conexão para verificar atualizações"; return false; }
        catch (Exception ex) { Status = "Não deu para verificar atualizações: " + ex.Message; return false; }
        finally { _busy = false; }
    }

    /// <summary>Starts a small script that waits for this app to close, copies the new files over and reopens it.</summary>
    public bool LaunchInstaller(bool reopenHidden)
    {
        if (_readyDir == null) return false;
        string dest = AppContext.BaseDirectory.TrimEnd('\\');
        string script = Path.Combine(Root, "aplicar.ps1");
        File.WriteAllText(script, """
            param([int]$ProcId, [string]$Src, [string]$Dest, [string]$AppArgs)
            Wait-Process -Id $ProcId -Timeout 30 -ErrorAction SilentlyContinue
            for ($i = 0; $i -lt 10; $i++) {
                try { Copy-Item -Path (Join-Path $Src '*') -Destination $Dest -Recurse -Force -ErrorAction Stop; break }
                catch { Start-Sleep -Milliseconds 700 }
            }
            $exe = Join-Path $Dest 'PrismaRGB.exe'
            if ($AppArgs) { Start-Process $exe -ArgumentList $AppArgs } else { Start-Process $exe }
            Remove-Item $Src -Recurse -Force -ErrorAction SilentlyContinue
            """);
        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        foreach (var a in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-WindowStyle", "Hidden", "-File", script,
                                  "-ProcId", Environment.ProcessId.ToString(), "-Src", _readyDir, "-Dest", dest, "-AppArgs", reopenHidden ? "--tray" : "" })
            psi.ArgumentList.Add(a);
        Process.Start(psi);
        return true;
    }
}
