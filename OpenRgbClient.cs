using System.Net.Sockets;
using System.Text;

namespace PrismaRGB;

/// <summary>A light that belongs to a device, with its position normalised to 0..1 inside the device.</summary>
public record LedPoint(float X, float Y);

public class RgbDevice
{
    public int Index;
    public int Type;
    public string Name = "";
    public string Vendor = "";
    public string Location = "";
    public int LedCount;
    public LedPoint[] Points = [];
    /// <summary>Keyboard-like matrix (row, col) for the UI preview; null when the device is a strip.</summary>
    public int MatrixW, MatrixH;
    public int[]? Matrix;
    public string Key => $"{Vendor}|{Name}|{Location}";

    public string Kind => Type switch
    {
        0 => "motherboard", 1 => "ram", 2 => "gpu", 3 => "cooler", 4 => "ledstrip",
        5 => "keyboard", 6 => "mouse", 7 => "mousemat", 8 => "headset", 9 => "headsetstand",
        10 => "gamepad", 11 => "light", 12 => "speaker", 13 => "virtual", 14 => "storage",
        15 => "case", 16 => "microphone", 17 => "accessory", 18 => "keypad", _ => "unknown"
    };
}

/// <summary>Minimal client for the OpenRGB SDK network protocol (version 4).</summary>
public sealed class OpenRgbClient : IDisposable
{
    const uint ProtocolWanted = 4;
    const uint PktControllerCount = 0, PktControllerData = 1, PktProtocolVersion = 40,
               PktSetClientName = 50, PktDeviceListUpdated = 100, PktUpdateLeds = 1050,
               PktSetCustomMode = 1100;

    readonly TcpClient _tcp;
    readonly NetworkStream _stream;
    readonly object _lock = new();
    uint _proto;

    /// <summary>Set when the server reports that the list of devices changed.</summary>
    public volatile bool DeviceListChanged;

    public OpenRgbClient(string host = "127.0.0.1", int port = 6742)
    {
        _tcp = new TcpClient { NoDelay = true, ReceiveTimeout = 5000, SendTimeout = 5000 };
        _tcp.Connect(host, port);
        _stream = _tcp.GetStream();
        Send(0, PktSetClientName, Encoding.ASCII.GetBytes("Prisma RGB\0"));
        Send(0, PktProtocolVersion, BitConverter.GetBytes(ProtocolWanted));
        var reply = Receive(PktProtocolVersion);
        _proto = Math.Min(ProtocolWanted, BitConverter.ToUInt32(reply));
    }

    public bool Connected => _tcp.Connected;

    public List<RgbDevice> GetDevices()
    {
        lock (_lock)
        {
            Send(0, PktControllerCount, []);
            int count = (int)BitConverter.ToUInt32(Receive(PktControllerCount));
            var list = new List<RgbDevice>();
            for (int i = 0; i < count; i++)
            {
                Send((uint)i, PktControllerData, BitConverter.GetBytes(_proto));
                var data = Receive(PktControllerData);
                var dev = ParseController(data);
                dev.Index = i;
                list.Add(dev);
            }
            DeviceListChanged = false;
            return list;
        }
    }

    public void SetDirectMode(int device)
    {
        lock (_lock) Send((uint)device, PktSetCustomMode, []);
    }

    byte[] _ledBuf = new byte[1024];

    public void UpdateLeds(int device, ReadOnlySpan<uint> colors)
    {
        int size = 4 + 2 + colors.Length * 4;
        lock (_lock)
        {
            // One reusable packet buffer: no garbage per frame.
            if (_ledBuf.Length < 16 + size) _ledBuf = new byte[16 + size];
            var p = _ledBuf.AsSpan(0, 16 + size);
            "ORGB"u8.CopyTo(p);
            BitConverter.TryWriteBytes(p[4..], (uint)device);
            BitConverter.TryWriteBytes(p[8..], PktUpdateLeds);
            BitConverter.TryWriteBytes(p[12..], (uint)size);
            BitConverter.TryWriteBytes(p[16..], (uint)size);
            BitConverter.TryWriteBytes(p[20..], (ushort)colors.Length);
            for (int i = 0; i < colors.Length; i++)
                BitConverter.TryWriteBytes(p[(22 + i * 4)..], colors[i]);
            _stream.Write(p);
        }
    }

    /// <summary>Reads anything the server pushed on its own (device list updates) without blocking.</summary>
    public void Poll()
    {
        lock (_lock)
        {
            // Readable with nothing to read means the other side closed the connection.
            if (_tcp.Client.Poll(0, System.Net.Sockets.SelectMode.SelectRead) && _tcp.Available == 0)
                throw new IOException("OpenRGB fechou a conexão");
            while (_tcp.Available >= 16)
                Receive(uint.MaxValue);
        }
    }

    void Send(uint dev, uint id, byte[] data)
    {
        byte[] pkt = new byte[16 + data.Length];
        "ORGB"u8.CopyTo(pkt);
        BitConverter.TryWriteBytes(pkt.AsSpan(4), dev);
        BitConverter.TryWriteBytes(pkt.AsSpan(8), id);
        BitConverter.TryWriteBytes(pkt.AsSpan(12), (uint)data.Length);
        data.CopyTo(pkt, 16);
        _stream.Write(pkt);
    }

    byte[] Receive(uint wanted)
    {
        while (true)
        {
            byte[] hdr = ReadExact(16);
            uint id = BitConverter.ToUInt32(hdr, 8);
            uint size = BitConverter.ToUInt32(hdr, 12);
            byte[] body = ReadExact((int)size);
            if (id == PktDeviceListUpdated) { DeviceListChanged = true; if (wanted == uint.MaxValue) return body; continue; }
            if (wanted == uint.MaxValue || id == wanted) return body;
        }
    }

    byte[] ReadExact(int n)
    {
        byte[] b = new byte[n];
        int o = 0;
        while (o < n)
        {
            int r = _stream.Read(b, o, n - o);
            if (r <= 0) throw new IOException("OpenRGB fechou a conexão");
            o += r;
        }
        return b;
    }

    RgbDevice ParseController(byte[] b)
    {
        var r = new Reader(b);
        r.U32(); // data size
        var d = new RgbDevice { Type = r.I32(), Name = r.Str() };
        if (_proto >= 1) d.Vendor = r.Str();
        r.Str(); r.Str(); r.Str(); // description, version, serial
        d.Location = r.Str();

        int modes = r.U16();
        r.I32(); // active mode
        for (int m = 0; m < modes; m++)
        {
            r.Str(); r.I32(); r.U32(); r.U32(); r.U32();
            if (_proto >= 3) { r.U32(); r.U32(); }
            r.U32(); r.U32(); r.U32();
            if (_proto >= 3) r.U32();
            r.U32(); r.U32();
            int nc = r.U16();
            r.Skip(nc * 4);
        }

        int zones = r.U16();
        var points = new List<LedPoint>();
        int ledBase = 0;
        var zoneInfo = new List<(int count, int w, int h, uint[]? map)>();
        for (int z = 0; z < zones; z++)
        {
            r.Str(); r.I32(); r.U32(); r.U32();
            int count = (int)r.U32();
            int matrixLen = r.U16();
            uint[]? map = null; int w = 0, h = 0;
            if (matrixLen > 0)
            {
                h = (int)r.U32(); w = (int)r.U32();
                map = new uint[w * h];
                for (int i = 0; i < map.Length; i++) map[i] = r.U32();
            }
            if (_proto >= 4)
            {
                int segs = r.U16();
                for (int s = 0; s < segs; s++) { r.Str(); r.I32(); r.U32(); r.U32(); }
            }
            zoneInfo.Add((count, w, h, map));
        }

        d.LedCount = r.U16();
        var pts = new LedPoint[d.LedCount];
        for (int i = 0; i < pts.Length; i++) pts[i] = new LedPoint(i / (float)Math.Max(1, pts.Length - 1), 0.5f);

        // Matrix zones give real key positions; the biggest matrix also feeds the UI preview.
        int bestMatrix = 0;
        foreach (var z in zoneInfo)
        {
            if (z.map != null)
            {
                for (int y = 0; y < z.h; y++)
                    for (int x = 0; x < z.w; x++)
                    {
                        uint v = z.map[y * z.w + x];
                        if (v == 0xFFFFFFFF) continue;
                        int idx = ledBase + (int)v;
                        if (idx < pts.Length)
                            pts[idx] = new LedPoint(z.w > 1 ? x / (float)(z.w - 1) : 0.5f, z.h > 1 ? y / (float)(z.h - 1) : 0.5f);
                    }
                if (z.w * z.h > bestMatrix)
                {
                    bestMatrix = z.w * z.h;
                    d.MatrixW = z.w; d.MatrixH = z.h;
                    d.Matrix = z.map.Select(v => v == 0xFFFFFFFF ? -1 : (int)v + ledBase).ToArray();
                }
            }
            ledBase += z.count;
        }
        d.Points = pts;
        return d;
    }

    public void Dispose()
    {
        try { _tcp.Close(); } catch { }
    }

    ref struct Reader(byte[] b)
    {
        int _o;
        readonly byte[] _b = b;
        public uint U32() { var v = BitConverter.ToUInt32(_b, _o); _o += 4; return v; }
        public int I32() { var v = BitConverter.ToInt32(_b, _o); _o += 4; return v; }
        public ushort U16() { var v = BitConverter.ToUInt16(_b, _o); _o += 2; return v; }
        public void Skip(int n) => _o += n;
        public string Str()
        {
            int n = U16();
            var s = Encoding.UTF8.GetString(_b, _o, n).TrimEnd('\0');
            _o += n;
            return s;
        }
    }
}
