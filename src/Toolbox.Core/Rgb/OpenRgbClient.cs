using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;

namespace Lat3ncyToolbox.Core.Rgb;

public enum OpenRgbPacketType : uint
{
    RequestControllerCount = 0,
    RequestControllerData = 1,
    RequestProtocolVersion = 40,
    SetClientName = 50,
    DeviceListUpdated = 100,
    ResizeZone = 1000,
    UpdateLeds = 1050,
    UpdateMode = 1101
}

public sealed record OpenRgbMode(
    int Index,
    string Name,
    int Value,
    uint Flags,
    uint SpeedMin,
    uint SpeedMax,
    uint BrightnessMin,
    uint BrightnessMax,
    uint ColorsMin,
    uint ColorsMax,
    uint Speed,
    uint Brightness,
    uint Direction,
    uint ColorMode,
    List<RgbByteColor> Colors);

public sealed record OpenRgbZone(
    int Index,
    string Name,
    int ZoneType,
    uint LedsMin,
    uint LedsMax,
    uint LedsCount);

public sealed record OpenRgbDevice(
    int Id,
    int DeviceType,
    string Name,
    List<OpenRgbMode> Modes,
    int ActiveMode,
    List<OpenRgbZone> Zones,
    int LedCount);

/// <summary>
/// Pure C# binary TCP client for the OpenRGB SDK (protocol versions 0..4, default 127.0.0.1:6742).
/// Matches `tools/rgb/lib/openrgb/{network,utils,orgb}.py` byte-for-byte.
/// </summary>
public sealed class OpenRgbClient : IDisposable
{
    public const int MaxProtocolVersion = 4;
    public const int HeaderSize = 16;
    private static readonly byte[] Magic = "ORGB"u8.ToArray();

    private TcpClient? _tcp;
    private NetworkStream? _stream;
    public int ProtocolVersion { get; private set; } = MaxProtocolVersion;
    public List<OpenRgbDevice> Devices { get; } = [];
    public bool IsConnected => _tcp is { Connected: true } && _stream != null;

    public void Connect(string host = "127.0.0.1", int port = 6742, string clientName = "lat3ncy-ambient", int connectTimeoutMs = 3000)
    {
        Disconnect();
        var tcp = new TcpClient();
        try
        {
            var connectTask = tcp.ConnectAsync(host, port);
            if (!connectTask.Wait(connectTimeoutMs))
                throw new TimeoutException($"OpenRGB SDK connect timed out ({host}:{port})");
            tcp.ReceiveTimeout = 5000;
            tcp.SendTimeout = 5000;
            tcp.NoDelay = true;
            _tcp = tcp;
            _stream = tcp.GetStream();

            // Negotiate protocol version (4 down to 0).
            byte[] reqVer = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(reqVer, MaxProtocolVersion);
            SendPacket(0, OpenRgbPacketType.RequestProtocolVersion, reqVer);
            try
            {
                var (_, pType, payload) = ReadNextPacket(OpenRgbPacketType.RequestProtocolVersion);
                if (pType == OpenRgbPacketType.RequestProtocolVersion && payload.Length >= 4)
                {
                    uint serverVer = BinaryPrimitives.ReadUInt32LittleEndian(payload);
                    ProtocolVersion = (int)Math.Min(serverVer, MaxProtocolVersion);
                }
            }
            catch (IOException)
            {
                ProtocolVersion = 0;
            }

            // Set client name (UTF-8 null-terminated).
            byte[] nameBytes = Encoding.UTF8.GetBytes(clientName + "\0");
            SendPacket(0, OpenRgbPacketType.SetClientName, nameBytes);

            RefreshDevices();
        }
        catch
        {
            Disconnect();
            throw;
        }
    }

    public void RefreshDevices()
    {
        EnsureStream();
        SendPacket(0, OpenRgbPacketType.RequestControllerCount, []);
        var (_, _, countPayload) = ReadNextPacket(OpenRgbPacketType.RequestControllerCount);
        if (countPayload.Length < 4)
            throw new InvalidDataException("OpenRGB controller count payload too short");
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(countPayload);
        if (count > 256)
            throw new InvalidDataException($"Unexpected OpenRGB controller count: {count}");

        Devices.Clear();
        for (int i = 0; i < count; i++)
        {
            Devices.Add(FetchDevice(i));
        }
    }

    public OpenRgbDevice FetchDevice(int deviceId)
    {
        byte[] verPayload = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(verPayload, (uint)ProtocolVersion);
        SendPacket((uint)deviceId, OpenRgbPacketType.RequestControllerData, verPayload);
        var (_, _, payload) = ReadNextPacket(OpenRgbPacketType.RequestControllerData);
        return UnpackControllerData(deviceId, payload, ProtocolVersion);
    }

    public void SetMode(int deviceId, OpenRgbMode mode)
    {
        byte[] payload = PackMode(mode, ProtocolVersion);
        SendPacket((uint)deviceId, OpenRgbPacketType.UpdateMode, payload);
    }

    public void ResizeZone(int deviceId, int zoneIndex, int newSize)
    {
        byte[] payload = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(0, 4), zoneIndex);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(4, 4), newSize);
        SendPacket((uint)deviceId, OpenRgbPacketType.ResizeZone, payload);
    }

    public void UpdateLeds(int deviceId, RgbByteColor color, int ledCount)
    {
        byte[] payload = BuildUpdateLedsPayload(color, ledCount);
        SendPacket((uint)deviceId, OpenRgbPacketType.UpdateLeds, payload);
    }

    public static byte[] BuildHeader(uint deviceId, OpenRgbPacketType packetType, uint packetSize)
    {
        byte[] hdr = new byte[HeaderSize];
        Magic.CopyTo(hdr, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(4, 4), deviceId);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(8, 4), (uint)packetType);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(12, 4), packetSize);
        return hdr;
    }

    public static byte[] BuildUpdateLedsPayload(RgbByteColor color, int ledCount)
    {
        int count = Math.Clamp(ledCount, 0, ushort.MaxValue);
        int totalSize = 4 + 2 + count * 4;
        byte[] buf = new byte[totalSize];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), (uint)totalSize);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4, 2), (ushort)count);
        for (int i = 0; i < count; i++)
        {
            int o = 6 + i * 4;
            buf[o] = color.R;
            buf[o + 1] = color.G;
            buf[o + 2] = color.B;
            buf[o + 3] = 0;
        }
        return buf;
    }

    public static byte[] PackMode(OpenRgbMode mode, int protocolVersion)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        bw.Write(0u); // placeholder for total packet size
        bw.Write(mode.Index);
        WriteString(bw, mode.Name);
        bw.Write(mode.Value);
        bw.Write(mode.Flags);
        bw.Write(mode.SpeedMin);
        bw.Write(mode.SpeedMax);
        if (protocolVersion >= 3)
        {
            bw.Write(mode.BrightnessMin);
            bw.Write(mode.BrightnessMax);
        }
        bw.Write(mode.ColorsMin);
        bw.Write(mode.ColorsMax);
        bw.Write(mode.Speed);
        if (protocolVersion >= 3)
            bw.Write(mode.Brightness);
        bw.Write(mode.Direction);
        bw.Write(mode.ColorMode);
        bw.Write((ushort)mode.Colors.Count);
        foreach (var c in mode.Colors)
        {
            bw.Write(c.R);
            bw.Write(c.G);
            bw.Write(c.B);
            bw.Write((byte)0);
        }
        bw.Flush();
        byte[] data = ms.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0, 4), (uint)data.Length);
        return data;
    }

    public static OpenRgbDevice UnpackControllerData(int deviceId, ReadOnlySpan<byte> payload, int protocolVersion)
    {
        int offset = 0;
        _ = ReadU32(payload, ref offset); // data_size
        int deviceType = ReadI32(payload, ref offset);
        string name = ReadString(payload, ref offset);
        if (protocolVersion >= 1)
            _ = ReadString(payload, ref offset); // vendor
        _ = ReadString(payload, ref offset); // description
        _ = ReadString(payload, ref offset); // version
        _ = ReadString(payload, ref offset); // serial
        _ = ReadString(payload, ref offset); // location

        ushort numModes = ReadU16(payload, ref offset);
        int activeMode = ReadI32(payload, ref offset);
        var modes = new List<OpenRgbMode>(numModes);
        for (int i = 0; i < numModes; i++)
        {
            string mName = ReadString(payload, ref offset);
            int mVal = ReadI32(payload, ref offset);
            uint mFlags = ReadU32(payload, ref offset);
            uint speedMin = ReadU32(payload, ref offset);
            uint speedMax = ReadU32(payload, ref offset);
            uint brMin = protocolVersion >= 3 ? ReadU32(payload, ref offset) : 0;
            uint brMax = protocolVersion >= 3 ? ReadU32(payload, ref offset) : 0;
            uint colMin = ReadU32(payload, ref offset);
            uint colMax = ReadU32(payload, ref offset);
            uint speed = ReadU32(payload, ref offset);
            uint br = protocolVersion >= 3 ? ReadU32(payload, ref offset) : 0;
            uint dir = ReadU32(payload, ref offset);
            uint colMode = ReadU32(payload, ref offset);
            ushort numCols = ReadU16(payload, ref offset);
            var cols = new List<RgbByteColor>(numCols);
            for (int c = 0; c < numCols; c++)
            {
                byte r = payload[offset++];
                byte g = payload[offset++];
                byte b = payload[offset++];
                offset++; // padding byte
                cols.Add(new RgbByteColor(r, g, b));
            }
            modes.Add(new OpenRgbMode(i, mName, mVal, mFlags, speedMin, speedMax, brMin, brMax, colMin, colMax, speed, br, dir, colMode, cols));
        }

        ushort numZones = ReadU16(payload, ref offset);
        var zones = new List<OpenRgbZone>(numZones);
        for (int i = 0; i < numZones; i++)
        {
            string zName = ReadString(payload, ref offset);
            int zType = ReadI32(payload, ref offset);
            uint ledsMin = ReadU32(payload, ref offset);
            uint ledsMax = ReadU32(payload, ref offset);
            uint ledsCount = ReadU32(payload, ref offset);
            ushort matrixSize = ReadU16(payload, ref offset);
            if (zType == 2) // MATRIX
            {
                uint h = ReadU32(payload, ref offset);
                uint w = ReadU32(payload, ref offset);
                offset += checked((int)(h * w * 4));
            }
            else if (matrixSize > 0)
            {
                offset += matrixSize;
            }
            if (protocolVersion >= 4)
            {
                ushort numSegs = ReadU16(payload, ref offset);
                for (int s = 0; s < numSegs; s++)
                {
                    _ = ReadString(payload, ref offset); // segment name
                    offset += 12; // segment_type + start_idx + leds_count
                }
            }
            zones.Add(new OpenRgbZone(i, zName, zType, ledsMin, ledsMax, ledsCount));
        }

        ushort numLeds = ReadU16(payload, ref offset);
        for (int i = 0; i < numLeds; i++)
        {
            _ = ReadString(payload, ref offset);
            offset += 4;
        }

        ushort numColors = ReadU16(payload, ref offset);
        offset += numColors * 4;

        return new OpenRgbDevice(deviceId, deviceType, name, modes, activeMode, zones, numLeds);
    }

    private void SendPacket(uint deviceId, OpenRgbPacketType packetType, byte[] payload)
    {
        var stream = EnsureStream();
        byte[] header = BuildHeader(deviceId, packetType, (uint)payload.Length);
        stream.Write(header, 0, header.Length);
        if (payload.Length > 0)
            stream.Write(payload, 0, payload.Length);
        stream.Flush();
    }

    private (uint DeviceId, OpenRgbPacketType PacketType, byte[] Payload) ReadNextPacket(OpenRgbPacketType expected)
    {
        var stream = EnsureStream();
        byte[] hdr = new byte[HeaderSize];
        for (int attempt = 0; attempt < 8; attempt++)
        {
            ReadExact(stream, hdr);
            if (hdr[0] != (byte)'O' || hdr[1] != (byte)'R' || hdr[2] != (byte)'G' || hdr[3] != (byte)'B')
                throw new InvalidDataException("Invalid OpenRGB packet magic");
            uint devId = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(4, 4));
            var pType = (OpenRgbPacketType)BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(8, 4));
            uint pSize = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(12, 4));
            if (pSize > 4 * 1024 * 1024)
                throw new InvalidDataException($"OpenRGB packet too large: {pSize}");
            byte[] payload = pSize == 0 ? [] : new byte[pSize];
            if (pSize > 0)
                ReadExact(stream, payload);
            if (pType == expected || pType != OpenRgbPacketType.DeviceListUpdated)
                return (devId, pType, payload);
        }
        throw new InvalidDataException($"Did not receive expected OpenRGB packet {expected}");
    }

    private static void ReadExact(NetworkStream stream, byte[] buffer)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = stream.Read(buffer, read, buffer.Length - read);
            if (n <= 0)
                throw new EndOfStreamException("OpenRGB SDK closed connection mid-packet");
            read += n;
        }
    }

    private NetworkStream EnsureStream() =>
        _stream ?? throw new InvalidOperationException("OpenRGB client is not connected");

    private static ushort ReadU16(ReadOnlySpan<byte> buf, ref int offset)
    {
        ushort v = BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice(offset, 2));
        offset += 2;
        return v;
    }

    private static uint ReadU32(ReadOnlySpan<byte> buf, ref int offset)
    {
        uint v = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(offset, 4));
        offset += 4;
        return v;
    }

    private static int ReadI32(ReadOnlySpan<byte> buf, ref int offset)
    {
        int v = BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(offset, 4));
        offset += 4;
        return v;
    }

    private static string ReadString(ReadOnlySpan<byte> buf, ref int offset)
    {
        ushort len = ReadU16(buf, ref offset);
        if (len == 0) return "";
        var slice = buf.Slice(offset, len);
        offset += len;
        return Encoding.UTF8.GetString(slice).TrimEnd('\0');
    }

    private static void WriteString(BinaryWriter bw, string value)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(value);
        bw.Write((ushort)(bytes.Length + 1));
        bw.Write(bytes);
        bw.Write((byte)0);
    }

    public void Disconnect()
    {
        try { _stream?.Dispose(); } catch { }
        try { _tcp?.Dispose(); } catch { }
        _stream = null;
        _tcp = null;
    }

    public void Dispose() => Disconnect();
}

/// <summary>
/// Stateful OpenRGB controller matching `OpenRGBWrap` semantics:
/// device_match filtering (never falls back to all devices), Direct mode switch,
/// D_LED zone resizing, brightness scaling, delta>=3 suppression, and 2..30s backoff.
/// </summary>
public sealed class OpenRgbController : IDisposable
{
    private readonly bool _enabled;
    private readonly string _host;
    private readonly int _port;
    private readonly int _brightness;
    private readonly string _mode;
    private readonly string[] _matchNeedles;
    private readonly Dictionary<string, int> _zoneSizes;

    private OpenRgbClient? _client;
    private List<OpenRgbDevice> _matched = [];
    private RgbByteColor? _lastColor;
    private bool _lastOff;
    private double _nextConnectMonotonic;
    private int _connectFailures;

    public bool Enabled => _enabled;
    public bool IsConnected => _client is { IsConnected: true } && _matched.Count > 0;
    public IReadOnlyList<OpenRgbDevice> MatchedDevices => _matched;

    public OpenRgbController(RgbConfig cfg)
        : this(
            cfg.OpenRgbEnabled,
            cfg.OpenRgbHost,
            cfg.OpenRgbPort,
            cfg.OpenRgbBrightness,
            cfg.OpenRgbMode,
            cfg.OpenRgbDeviceMatch,
            cfg.OpenRgbZoneSizes)
    {
    }

    public OpenRgbController(
        bool enabled,
        string host = "127.0.0.1",
        int port = 6742,
        int brightness = 100,
        string mode = "Direct",
        string[]? deviceMatch = null,
        Dictionary<string, int>? zoneSizes = null)
    {
        _enabled = enabled;
        _host = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host;
        _port = port;
        _brightness = Math.Clamp(brightness, 0, 100);
        _mode = string.IsNullOrWhiteSpace(mode) ? "Direct" : mode;
        _matchNeedles = (deviceMatch ?? ["gigabyte", "b550", "ds3h"])
            .Select(s => s.Trim().ToLowerInvariant())
            .Where(s => s.Length > 0)
            .ToArray();
        _zoneSizes = zoneSizes ?? new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    }

    private static double MonotonicSeconds() => Environment.TickCount64 / 1000.0;

    private bool TryConnect(bool force)
    {
        if (!_enabled) return false;
        if (IsConnected) return true;
        double now = MonotonicSeconds();
        if (!force && now < _nextConnectMonotonic) return false;

        try
        {
            var cli = new OpenRgbClient();
            cli.Connect(_host, _port, "lat3ncy-ambient", connectTimeoutMs: 3000);
            var matched = cli.Devices
                .Where(d => _matchNeedles.Any(n => d.Name.Contains(n, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (matched.Count == 0)
            {
                cli.Dispose();
                ScheduleRetry();
                return false;
            }

            _client = cli;
            _matched = new List<OpenRgbDevice>(matched.Count);
            foreach (var dev in matched)
                _matched.Add(PrepareDevice(cli, dev));

            _connectFailures = 0;
            _nextConnectMonotonic = 0.0;
            _lastColor = null;
            _lastOff = false;
            return true;
        }
        catch
        {
            CloseClient();
            ScheduleRetry();
            return false;
        }
    }

    private OpenRgbDevice PrepareDevice(OpenRgbClient cli, OpenRgbDevice dev)
    {
        var current = dev;
        var mode = current.Modes.FirstOrDefault(m => m.Name.Equals(_mode, StringComparison.OrdinalIgnoreCase));
        if (mode != null)
        {
            try { cli.SetMode(current.Id, mode); } catch { }
        }

        bool resized = false;
        foreach (var zone in current.Zones)
        {
            if (!_zoneSizes.TryGetValue(zone.Name.Trim().ToLowerInvariant(), out int want)) continue;
            if (want <= 0 || zone.LedsCount == want) continue;
            try
            {
                cli.ResizeZone(current.Id, zone.Index, want);
                resized = true;
            }
            catch { }
        }

        if (resized)
        {
            try { current = cli.FetchDevice(current.Id); } catch { }
        }
        return current;
    }

    public bool Push(RgbByteColor color)
    {
        if (!_enabled) return false;
        if (!TryConnect(force: false)) return false;
        if (!_lastOff && _lastColor.HasValue && RgbAmbientMath.ColorDelta(color, _lastColor) < 3.0)
            return false;

        var scaled = RgbAmbientMath.ScaleBrightness(color, _brightness);
        bool ok = false;
        foreach (var dev in _matched)
        {
            if (dev.LedCount <= 0) continue;
            try
            {
                _client!.UpdateLeds(dev.Id, scaled, dev.LedCount);
                ok = true;
            }
            catch { }
        }

        if (ok)
        {
            _lastColor = color;
            _lastOff = false;
        }
        else
        {
            CloseClient();
            ScheduleRetry();
        }
        return ok;
    }

    public bool Off(bool force = false)
    {
        if (!_enabled) return false;
        if (!TryConnect(force)) return false;
        if (!force && _lastOff) return false;

        var black = new RgbByteColor(0, 0, 0);
        bool ok = false;
        foreach (var dev in _matched)
        {
            if (dev.LedCount <= 0) continue;
            try
            {
                _client!.UpdateLeds(dev.Id, black, dev.LedCount);
                ok = true;
            }
            catch { }
        }

        if (ok)
        {
            _lastColor = black;
            _lastOff = true;
        }
        else
        {
            CloseClient();
            ScheduleRetry();
        }
        return ok;
    }

    private void ScheduleRetry()
    {
        _connectFailures++;
        double delay = Math.Min(30.0, 2.0 * Math.Pow(2.0, Math.Min(_connectFailures - 1, 4)));
        _nextConnectMonotonic = MonotonicSeconds() + delay;
    }

    private void CloseClient()
    {
        try { _client?.Dispose(); } catch { }
        _client = null;
        _matched.Clear();
    }

    public void Dispose() => CloseClient();
}
