using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace ThermalDeck.Rgb;

internal sealed class OpenRgbClient : IDisposable
{
    private const int DefaultPort = 6742;
    private const int MaxPacketSize = 8 * 1024 * 1024;
    private const uint MaximumProtocolVersion = 6;
    private const uint ProtocolVersionRequest = 40;
    private const uint ClientName = 50;
    private const uint ServerName = 51;
    private const uint ClientFlags = 52;
    private const uint ControllerCount = 0;
    private const uint ControllerData = 1;
    private const uint Ack = 10;
    private const uint UpdateLeds = 1050;
    private const uint UpdateZoneLeds = 1051;
    private const uint UpdateMode = 1101;
    private const uint UpdateZoneMode = 1103;

    private readonly TcpClient _tcpClient = new();
    private NetworkStream? _stream;
    private uint _protocolVersion;
    private readonly Dictionary<uint, uint> _acknowledgements = new();

    private OpenRgbClient()
    {
    }

    public static IReadOnlyList<RgbDevice> GetDevices()
    {
        using var client = Connect("127.0.0.1", DefaultPort);
        return client.ReadDevices();
    }

    public static void ApplyMode(
        RgbDevice selectedDevice,
        int? zoneIndex,
        int modeIndex,
        double speedPercent,
        double brightnessPercent,
        string color,
        RgbColorMode colorMode)
    {
        using var client = Connect("127.0.0.1", DefaultPort);
        ApplyMode(client, selectedDevice, zoneIndex, modeIndex, speedPercent, brightnessPercent, color, colorMode);
    }

    public static void ForceApplyMode(
        RgbDevice selectedDevice,
        int? zoneIndex,
        int modeIndex,
        double speedPercent,
        double brightnessPercent,
        string color,
        RgbColorMode colorMode,
        int retries = 5,
        int delayMs = 200)
    {
        Exception? lastException = null;
        for (int attempt = 0; attempt < retries; attempt++)
        {
            try
            {
                using var client = Connect("127.0.0.1", DefaultPort);
                ApplyMode(client, selectedDevice, zoneIndex, modeIndex, speedPercent, brightnessPercent, color, colorMode);
                return; // Success
            }
            catch (Exception ex)
            {
                lastException = ex;
                if (attempt < retries - 1)
                {
                    Thread.Sleep(delayMs);
                }
            }
        }
        throw lastException ?? new InvalidOperationException("Force apply failed after all retries");
    }

    private static void ApplyMode(
        OpenRgbClient client,
        RgbDevice selectedDevice,
        int? zoneIndex,
        int modeIndex,
        double speedPercent,
        double brightnessPercent,
        string color,
        RgbColorMode colorMode)
    {
        var device = selectedDevice;
        if (client._protocolVersion < 6)
        {
            if (zoneIndex is not null)
            {
                throw new NotSupportedException("This OpenRGB server version does not support selecting individual lighting zones.");
            }

            device = client.ReadDevices().FirstOrDefault(item => item.Id == selectedDevice.Id)
                ?? throw new InvalidOperationException("The selected OpenRGB device is no longer available. Refresh the device list.");
            if (!string.Equals(device.Name, selectedDevice.Name, StringComparison.Ordinal) ||
                !string.Equals(device.Vendor, selectedDevice.Vendor, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("OpenRGB's device order changed. Refresh the device list before applying an effect.");
            }
        }

        var targetModes = zoneIndex is int selectedZoneIndex
            ? device.Zones.FirstOrDefault(zone => zone.Index == selectedZoneIndex)?.Modes
                ?? throw new InvalidOperationException("The selected lighting zone is no longer available. Refresh the device list.")
            : device.Modes;
        if (modeIndex < 0 || modeIndex >= targetModes.Count)
        {
            throw new InvalidOperationException("The selected lighting effect is no longer available. Refresh the device list.");
        }

        var selectedMode = targetModes[modeIndex];
        var mode = selectedMode.WithSettings(speedPercent, brightnessPercent, color, colorMode);
        client.SendMode(device.Id, zoneIndex, modeIndex, mode);
        if (colorMode == RgbColorMode.PerLed)
        {
            if (zoneIndex is int zone)
            {
                var zoneLedCount = device.Zones.First(item => item.Index == zone).LedCount;
                client.SendZoneLedColors(device.Id, zone, zoneLedCount, color);
            }
            else
            {
                client.SendLedColors(device.Id, device.LedCount, color);
            }
        }
    }

    private static OpenRgbClient Connect(string host, int port)
    {
        var client = new OpenRgbClient();
        try
        {
            client._tcpClient.ReceiveTimeout = 2500;
            client._tcpClient.SendTimeout = 2500;
            client._tcpClient.Connect(host, port);
            client._stream = client._tcpClient.GetStream();
            client._stream.ReadTimeout = 2500;
            client._stream.WriteTimeout = 2500;

            client.SendPacket(0, ProtocolVersionRequest, UInt32Payload(MaximumProtocolVersion));
            try
            {
                var response = client.ReadUntil(ProtocolVersionRequest);
                if (response.Payload.Length >= 4)
                {
                    client._protocolVersion = Math.Min(ReadUInt32(response.Payload, 0), 6);
                }
            }
            catch (IOException)
            {
                client._protocolVersion = 0;
            }

            client.SendPacket(0, ClientName, Encoding.UTF8.GetBytes("ThermalDeck\0"));
            if (client._protocolVersion >= 6)
            {
                client.SendPacket(0, ClientFlags, UInt32Payload(1));
            }

            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private IReadOnlyList<RgbDevice> ReadDevices()
    {
        SendPacket(0, ControllerCount, Array.Empty<byte>());
        var response = ReadUntil(ControllerCount);
        if (_protocolVersion >= 6)
        {
            WaitForAcknowledgement(ControllerCount);
        }

        if (response.Payload.Length < 4)
        {
            throw new InvalidDataException("OpenRGB returned an invalid device count.");
        }

        var count = ReadUInt32(response.Payload, 0);
        if (count > 256)
        {
            throw new InvalidDataException($"OpenRGB reported an unexpected device count: {count}.");
        }

        var ids = new uint[count];
        for (var index = 0; index < count; index++)
        {
            ids[index] = _protocolVersion >= 6 && response.Payload.Length >= 4 + (int)(count * 4)
                ? ReadUInt32(response.Payload, 4 + (int)(index * 4))
                : (uint)index;
        }

        var devices = new List<RgbDevice>((int)count);
        foreach (var id in ids)
        {
            var payload = _protocolVersion == 0 ? Array.Empty<byte>() : UInt32Payload(_protocolVersion);
            SendPacket(id, ControllerData, payload);
            var data = ReadUntil(ControllerData);
            if (_protocolVersion >= 6)
            {
                WaitForAcknowledgement(ControllerData);
            }

            devices.Add(ParseDevice(id, data.Payload, _protocolVersion));
        }

        return devices;
    }

    private void SendMode(uint deviceId, int? zoneIndex, int modeIndex, RgbMode mode)
    {
        using var body = new MemoryStream();
        using (var writer = new BinaryWriter(body, Encoding.UTF8, true))
        {
            writer.Write(0u);
            if (zoneIndex is int selectedZoneIndex)
            {
                writer.Write(selectedZoneIndex);
            }

            writer.Write(modeIndex);
            WriteMode(writer, mode, _protocolVersion);
            writer.Flush();
            var payload = body.ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(0, 4), (uint)payload.Length);
            SendPacket(deviceId, zoneIndex is null ? UpdateMode : UpdateZoneMode, payload);
        }

        if (_protocolVersion >= 6)
        {
            WaitForAcknowledgement(zoneIndex is null ? UpdateMode : UpdateZoneMode);
        }
    }

    private void SendLedColors(uint deviceId, ushort ledCount, string color)
    {
        if (ledCount == 0)
        {
            throw new InvalidDataException("OpenRGB reported no LEDs for a per-LED color effect.");
        }

        if (!RgbColorUtility.TryParseHex(color, out var selectedColor))
        {
            throw new InvalidDataException("A valid six-digit hex color is required.");
        }

        var packedColor = RgbColorUtility.ToOpenRgbColor(selectedColor);
        using var body = new MemoryStream(6 + ledCount * 4);
        using (var writer = new BinaryWriter(body, Encoding.UTF8, true))
        {
            writer.Write(0u);
            writer.Write(ledCount);
            for (var index = 0; index < ledCount; index++)
            {
                writer.Write(packedColor);
            }

            writer.Flush();
            var payload = body.ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(0, 4), (uint)payload.Length);
            SendPacket(deviceId, UpdateLeds, payload);
        }

        if (_protocolVersion >= 6)
        {
            WaitForAcknowledgement(UpdateLeds);
        }
    }

    private void SendZoneLedColors(uint deviceId, int zoneIndex, uint ledCount, string color)
    {
        if (ledCount == 0)
        {
            throw new InvalidDataException("OpenRGB reported no LEDs for the selected lighting zone.");
        }

        if (ledCount > ushort.MaxValue)
        {
            throw new InvalidDataException("OpenRGB reported too many LEDs for the selected lighting zone.");
        }

        if (!RgbColorUtility.TryParseHex(color, out var selectedColor))
        {
            throw new InvalidDataException("A valid six-digit hex color is required.");
        }

        var packedColor = RgbColorUtility.ToOpenRgbColor(selectedColor);
        using var body = new MemoryStream(10 + ((int)ledCount * 4));
        using (var writer = new BinaryWriter(body, Encoding.UTF8, true))
        {
            writer.Write(0u);
            writer.Write(zoneIndex);
            writer.Write((ushort)ledCount);
            for (var index = 0; index < ledCount; index++)
            {
                writer.Write(packedColor);
            }

            writer.Flush();
            var payload = body.ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(0, 4), (uint)payload.Length);
            SendPacket(deviceId, UpdateZoneLeds, payload);
        }

        if (_protocolVersion >= 6)
        {
            WaitForAcknowledgement(UpdateZoneLeds);
        }
    }

    private void WaitForAcknowledgement(uint packetId)
    {
        while (!_acknowledgements.ContainsKey(packetId))
        {
            var packet = ReadPacket();
            if (packet.PacketId == Ack && packet.Payload.Length >= 8)
            {
                _acknowledgements[ReadUInt32(packet.Payload, 0)] = ReadUInt32(packet.Payload, 4);
            }
        }

        var status = _acknowledgements[packetId];
        _acknowledgements.Remove(packetId);
        if (status != 0)
        {
            throw new InvalidOperationException($"OpenRGB rejected request {packetId} (status {status}).");
        }
    }

    private RgbPacket ReadUntil(uint packetId)
    {
        while (true)
        {
            var packet = ReadPacket();
            if (packet.PacketId == packetId)
            {
                return packet;
            }

            if (packet.PacketId == Ack && packet.Payload.Length >= 8)
            {
                _acknowledgements[ReadUInt32(packet.Payload, 0)] = ReadUInt32(packet.Payload, 4);
            }
        }
    }

    private void SendPacket(uint deviceId, uint packetId, byte[] payload)
    {
        var stream = _stream ?? throw new InvalidOperationException("OpenRGB connection is not initialized.");
        Span<byte> header = stackalloc byte[16];
        "ORGB"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..8], deviceId);
        BinaryPrimitives.WriteUInt32LittleEndian(header[8..12], packetId);
        BinaryPrimitives.WriteUInt32LittleEndian(header[12..16], (uint)payload.Length);
        stream.Write(header);
        if (payload.Length > 0)
        {
            stream.Write(payload);
        }
    }

    private RgbPacket ReadPacket()
    {
        var stream = _stream ?? throw new InvalidOperationException("OpenRGB connection is not initialized.");
        var header = new byte[16];
        stream.ReadExactly(header);
        if (Encoding.ASCII.GetString(header, 0, 4) != "ORGB")
        {
            throw new InvalidDataException("OpenRGB sent an invalid packet header.");
        }

        var deviceId = ReadUInt32(header, 4);
        var packetId = ReadUInt32(header, 8);
        var payloadLength = ReadUInt32(header, 12);
        if (payloadLength > MaxPacketSize)
        {
            throw new InvalidDataException($"OpenRGB packet exceeded the {MaxPacketSize} byte safety limit.");
        }

        var payload = new byte[payloadLength];
        if (payload.Length > 0)
        {
            stream.ReadExactly(payload);
        }

        return new RgbPacket(deviceId, packetId, payload);
    }

    private static RgbDevice ParseDevice(uint id, byte[] payload, uint protocolVersion)
    {
        var reader = new PacketReader(payload);
        if (reader.ReadUInt32() > payload.Length)
        {
            throw new InvalidDataException("OpenRGB device data length is invalid.");
        }

        _ = reader.ReadInt32();
        var name = reader.ReadString();
        var vendor = protocolVersion >= 1 ? reader.ReadString() : "";
        _ = reader.ReadString();
        _ = reader.ReadString();
        _ = reader.ReadString();
        _ = reader.ReadString();
        var modeCount = reader.ReadUInt16();
        var activeMode = reader.ReadInt32();
        if (modeCount > 1024)
        {
            throw new InvalidDataException("OpenRGB reported an unreasonable number of lighting modes.");
        }

        var deviceModes = new List<RgbMode>(modeCount);
        for (var index = 0; index < modeCount; index++)
        {
            deviceModes.Add(ReadMode(reader, protocolVersion));
        }

        var zoneCount = reader.ReadUInt16();
        if (zoneCount > 1024)
        {
            throw new InvalidDataException("OpenRGB reported an unreasonable number of lighting zones.");
        }

        var zones = new List<RgbZone>(zoneCount);
        var firstLedIndex = 0;
        for (var zoneIndex = 0; zoneIndex < zoneCount; zoneIndex++)
        {
            var zoneName = reader.ReadString();
            var zoneType = reader.ReadInt32();
            _ = reader.ReadUInt32();
            _ = reader.ReadUInt32();
            var zoneLedCount = reader.ReadUInt32();
            reader.Skip(reader.ReadUInt16());

            var segments = new List<RgbSegment>();
            if (protocolVersion >= 4)
            {
                var segmentCount = reader.ReadUInt16();
                if (segmentCount > 1024)
                {
                    throw new InvalidDataException("OpenRGB reported an unreasonable number of lighting segments.");
                }

                for (var segmentIndex = 0; segmentIndex < segmentCount; segmentIndex++)
                {
                    var segmentName = reader.ReadString();
                    var segmentType = reader.ReadInt32();
                    var segmentStart = reader.ReadUInt32();
                    var segmentLedCount = reader.ReadUInt32();
                    if (protocolVersion >= 6)
                    {
                        reader.Skip(reader.ReadUInt16());
                        _ = reader.ReadUInt32();
                    }

                    segments.Add(new RgbSegment(segmentName, segmentType, segmentStart, segmentLedCount));
                }
            }

            if (protocolVersion >= 5)
            {
                _ = reader.ReadUInt32();
            }

            var zoneActiveMode = -1;
            var zoneModes = new List<RgbMode>();
            var zoneDisplayName = zoneName;
            if (protocolVersion >= 6)
            {
                zoneActiveMode = reader.ReadInt32();
                var zoneModeCount = reader.ReadUInt16();
                if (zoneModeCount > 1024)
                {
                    throw new InvalidDataException("OpenRGB reported an unreasonable number of zone effects.");
                }

                for (var modeIndex = 0; modeIndex < zoneModeCount; modeIndex++)
                {
                    zoneModes.Add(ReadMode(reader, protocolVersion));
                }

                zoneDisplayName = reader.ReadString();
            }

            zones.Add(new RgbZone(zoneIndex, zoneName, zoneDisplayName, zoneType, firstLedIndex, zoneLedCount, zoneActiveMode, zoneModes, segments));
            firstLedIndex = checked(firstLedIndex + (int)zoneLedCount);
        }

        var ledCount = reader.ReadUInt16();
        var ledNames = new List<string>(ledCount);
        for (var ledIndex = 0; ledIndex < ledCount; ledIndex++)
        {
            ledNames.Add(reader.ReadString());
            if (protocolVersion < 6)
            {
                _ = reader.ReadUInt32();
            }
        }

        var colorCount = reader.ReadUInt16();
        var colors = new uint[colorCount];
        for (var colorIndex = 0; colorIndex < colorCount; colorIndex++)
        {
            colors[colorIndex] = reader.ReadUInt32();
        }

        var ledDisplayNames = new List<string>();
        if (protocolVersion >= 5)
        {
            var displayNameCount = reader.ReadUInt16();
            if (displayNameCount > 4096)
            {
                throw new InvalidDataException("OpenRGB reported an unreasonable number of LED display names.");
            }

            for (var ledIndex = 0; ledIndex < displayNameCount; ledIndex++)
            {
                ledDisplayNames.Add(reader.ReadString());
            }

            _ = reader.ReadUInt32();
        }

        var displayName = protocolVersion >= 6 ? reader.ReadString() : name;
        if (protocolVersion >= 6)
        {
            _ = reader.ReadString();
        }

        var leds = new List<RgbLed>(ledCount);
        for (var ledIndex = 0; ledIndex < ledNames.Count; ledIndex++)
        {
            var ledDisplayName = ledIndex < ledDisplayNames.Count ? ledDisplayNames[ledIndex] : ledNames[ledIndex];
            var ledColor = ledIndex < colors.Length ? colors[ledIndex] : 0;
            leds.Add(new RgbLed(ledNames[ledIndex], ledDisplayName, ledColor));
        }

        return new RgbDevice(id, name, vendor, displayName, deviceModes, activeMode, ledCount, zones, leds, colors, protocolVersion);
    }

    private static RgbMode ReadMode(PacketReader reader, uint protocolVersion)
    {
        var name = reader.ReadString();
        var value = protocolVersion < 6 ? reader.ReadInt32() : 0;
        var flags = reader.ReadUInt32();
        var speedMin = reader.ReadUInt32();
        var speedMax = reader.ReadUInt32();
        var brightnessMin = protocolVersion >= 3 ? reader.ReadUInt32() : 0;
        var brightnessMax = protocolVersion >= 3 ? reader.ReadUInt32() : 0;
        var colorsMin = reader.ReadUInt32();
        var colorsMax = reader.ReadUInt32();
        var speed = reader.ReadUInt32();
        var brightness = protocolVersion >= 3 ? reader.ReadUInt32() : 0;
        var direction = reader.ReadUInt32();
        var colorMode = reader.ReadUInt32();
        var colorCount = reader.ReadUInt16();
        if (colorCount > 1024)
        {
            throw new InvalidDataException("OpenRGB returned an unreasonable number of colors.");
        }

        var colors = reader.ReadBytes(colorCount * 4);
        return new RgbMode(name, value, flags, speedMin, speedMax, brightnessMin, brightnessMax, colorsMin, colorsMax, speed, brightness, direction, colorMode, colors);
    }

    private static void WriteMode(BinaryWriter writer, RgbMode mode, uint protocolVersion)
    {
        WriteString(writer, mode.Name);
        if (protocolVersion < 6)
        {
            writer.Write(mode.Value);
        }

        writer.Write(mode.Flags);
        writer.Write(mode.SpeedMin);
        writer.Write(mode.SpeedMax);
        if (protocolVersion >= 3)
        {
            writer.Write(mode.BrightnessMin);
            writer.Write(mode.BrightnessMax);
        }

        writer.Write(mode.ColorsMin);
        writer.Write(mode.ColorsMax);
        writer.Write(mode.Speed);
        if (protocolVersion >= 3)
        {
            writer.Write(mode.Brightness);
        }

        writer.Write(mode.Direction);
        writer.Write(mode.ColorMode);
        writer.Write((ushort)(mode.Colors.Length / 4));
        writer.Write(mode.Colors);
    }

    private static void WriteString(BinaryWriter writer, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value + "\0");
        writer.Write((ushort)bytes.Length);
        writer.Write(bytes);
    }

    private static byte[] UInt32Payload(uint value)
    {
        var payload = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(payload, value);
        return payload;
    }

    private static uint ReadUInt32(byte[] data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4));

    public void Dispose()
    {
        _stream?.Dispose();
        _tcpClient.Dispose();
    }

    private static RgbMode ParseModeForTest(byte[] modeData, uint protocolVersion)
    {
        return ReadMode(new PacketReader(modeData), protocolVersion);
    }

    internal static void RunProtocolSelfTest()
    {
        var mode = new RgbMode("Static", 7, RgbMode.HasSpeed | RgbMode.HasBrightness | RgbMode.HasModeSpecificColor, 0, 100, 0, 100, 1, 2, 55, 80, 0, 2, new byte[] { 3, 2, 1, 0 });
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
        {
            WriteMode(writer, mode, 6);
        }

        var decoded = ParseModeForTest(stream.ToArray(), 6);
        if (decoded.Name != mode.Name || decoded.Speed != mode.Speed || decoded.Colors.Length != 4)
        {
            throw new InvalidOperationException("OpenRGB protocol round-trip self-test failed.");
        }

        using var legacyStream = new MemoryStream();
        using (var writer = new BinaryWriter(legacyStream, Encoding.UTF8, true))
        {
            WriteMode(writer, mode, 5);
        }

        var legacyDecoded = ParseModeForTest(legacyStream.ToArray(), 5);
        if (legacyDecoded.Value != mode.Value || legacyDecoded.Brightness != mode.Brightness || legacyDecoded.Colors.Length != 4)
        {
            throw new InvalidOperationException("OpenRGB legacy protocol round-trip self-test failed.");
        }

        var updated = decoded.WithSettings(25, 60, "#A1B2C3", RgbColorMode.ModeSpecific);
        if (updated.Speed != 25 || updated.Brightness != 60 || updated.ColorMode != 2 || ReadUInt32(updated.Colors, 0) != 0xC3B2A1)
        {
            throw new InvalidOperationException("OpenRGB settings serialization self-test failed.");
        }

        RunSdkIntegrationSelfTest();
    }

    private static void RunSdkIntegrationSelfTest()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serverTask = Task.Run(() => ServeTestServer(listener));

        using (var client = Connect("127.0.0.1", port))
        {
            var devices = client.ReadDevices();
            if (devices.Count != 1 ||
                devices[0].Name != "ASRock GPU" ||
                devices[0].Vendor != "ASRock" ||
                devices[0].DisplayName != "ASRock GPU" ||
                devices[0].Zones.Count != 3 ||
                devices[0].Zones[0].Name != "GPU Fan" ||
                devices[0].Zones[0].LedCount != 1 ||
                devices[0].Leds.Count != 3 ||
                devices[0].Leds[0].DisplayName != "GPU Fan")
            {
                throw new InvalidOperationException("OpenRGB SDK device and component enumeration self-test failed.");
            }

            ApplyMode(client, devices[0], 0, 0, 25, 60, "#A1B2C3", RgbColorMode.PerLed);
            ApplyMode(client, devices[0], null, 0, 50, 100, "#1155AA", RgbColorMode.PerLed);
        }

        var appliedModes = serverTask.GetAwaiter().GetResult();
        if (appliedModes.ZoneMode.Name != "Static" ||
            appliedModes.ZoneMode.Speed != 0 ||
            appliedModes.ZoneMode.Brightness != 60 ||
            appliedModes.ZoneMode.ColorMode != 1 ||
            appliedModes.DeviceMode.Name != "Direct" ||
            appliedModes.DeviceMode.ColorMode != 1)
        {
            throw new InvalidOperationException("OpenRGB SDK request/response integration self-test failed.");
        }
    }

    private static (RgbMode ZoneMode, RgbMode DeviceMode) ServeTestServer(TcpListener listener)
    {
        using var socket = listener.AcceptTcpClient();
        socket.ReceiveTimeout = 5000;
        socket.SendTimeout = 5000;
        using var stream = socket.GetStream();

        var protocolRequest = ReadTestPacket(stream);
        if (protocolRequest.PacketId != ProtocolVersionRequest ||
            protocolRequest.Payload.Length != 4 ||
            ReadUInt32(protocolRequest.Payload, 0) != MaximumProtocolVersion)
        {
            throw new InvalidOperationException("OpenRGB client did not negotiate its maximum protocol version.");
        }

        SendTestPacket(stream, 0, ProtocolVersionRequest, UInt32Payload(6));
        var clientName = ReadTestPacket(stream);
        var clientFlags = ReadTestPacket(stream);
        if (clientName.PacketId != ClientName ||
            clientFlags.PacketId != ClientFlags ||
            ReadUInt32(clientFlags.Payload, 0) != 1)
        {
            throw new InvalidOperationException("OpenRGB client handshake was incomplete.");
        }

        SendTestPacket(stream, 0, ServerName, Encoding.UTF8.GetBytes("Test OpenRGB\0"));
        SendTestPacket(stream, 0, Ack, AckPayload(ClientName));
        SendTestPacket(stream, 0, Ack, AckPayload(ClientFlags));
        if (ReadTestPacket(stream).PacketId != ControllerCount)
        {
            throw new InvalidOperationException("OpenRGB client did not request the controller list.");
        }

        var countPayload = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(countPayload.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(countPayload.AsSpan(4, 4), 12);
        SendTestPacket(stream, 0, ControllerCount, countPayload);
        SendTestPacket(stream, 0, Ack, AckPayload(ControllerCount));

        var dataRequest = ReadTestPacket(stream);
        if (dataRequest.PacketId != ControllerData || dataRequest.DeviceId != 12 || ReadUInt32(dataRequest.Payload, 0) != 6)
        {
            throw new InvalidOperationException("OpenRGB client requested the wrong controller data.");
        }

        SendTestPacket(stream, 12, ControllerData, CreateTestDeviceData());
        SendTestPacket(stream, 12, Ack, AckPayload(ControllerData));

        var modeRequest = ReadTestPacket(stream);
        if (modeRequest.PacketId != UpdateZoneMode || modeRequest.DeviceId != 12)
        {
            throw new InvalidOperationException("OpenRGB client sent the wrong lighting command.");
        }

        var payloadReader = new PacketReader(modeRequest.Payload);
        var declaredLength = payloadReader.ReadUInt32();
        var zoneIndex = payloadReader.ReadInt32();
        var modeIndex = payloadReader.ReadInt32();
        var mode = ReadMode(payloadReader, 6);
        if (declaredLength != modeRequest.Payload.Length || zoneIndex != 0 || modeIndex != 0)
        {
            throw new InvalidOperationException("OpenRGB client sent an invalid lighting payload.");
        }

        SendTestPacket(stream, 12, Ack, AckPayload(UpdateZoneMode));

        var zoneLedRequest = ReadTestPacket(stream);
        if (zoneLedRequest.PacketId != UpdateZoneLeds || zoneLedRequest.DeviceId != 12)
        {
            throw new InvalidOperationException("OpenRGB client did not update the selected zone's LEDs.");
        }

        var zoneLedReader = new PacketReader(zoneLedRequest.Payload);
        var zoneLedPayloadSize = zoneLedReader.ReadUInt32();
        var zoneLedIndex = zoneLedReader.ReadInt32();
        var zoneLedCount = zoneLedReader.ReadUInt16();
        if (zoneLedPayloadSize != zoneLedRequest.Payload.Length || zoneLedIndex != 0 || zoneLedCount != 1)
        {
            throw new InvalidOperationException("OpenRGB zone RGBColor data targeted the wrong component.");
        }

        for (var index = 0; index < zoneLedCount; index++)
        {
            if (zoneLedReader.ReadUInt32() != 0xC3B2A1)
            {
                throw new InvalidOperationException("OpenRGB zone RGBColor channel order was incorrect.");
            }
        }

        SendTestPacket(stream, 12, Ack, AckPayload(UpdateZoneLeds));

        var deviceModeRequest = ReadTestPacket(stream);
        if (deviceModeRequest.PacketId != UpdateMode || deviceModeRequest.DeviceId != 12)
        {
            throw new InvalidOperationException("OpenRGB client did not send the device-wide effect.");
        }

        var deviceModeReader = new PacketReader(deviceModeRequest.Payload);
        var devicePayloadSize = deviceModeReader.ReadUInt32();
        var deviceModeIndex = deviceModeReader.ReadInt32();
        var deviceMode = ReadMode(deviceModeReader, 6);
        if (devicePayloadSize != deviceModeRequest.Payload.Length || deviceModeIndex != 0)
        {
            throw new InvalidOperationException("OpenRGB device-wide effect payload was invalid.");
        }

        SendTestPacket(stream, 12, Ack, AckPayload(UpdateMode));

        var deviceLedRequest = ReadTestPacket(stream);
        if (deviceLedRequest.PacketId != UpdateLeds)
        {
            throw new InvalidOperationException("OpenRGB client did not update device-wide colors.");
        }

        var deviceLedReader = new PacketReader(deviceLedRequest.Payload);
        var deviceLedSize = deviceLedReader.ReadUInt32();
        var deviceLedCount = deviceLedReader.ReadUInt16();
        if (deviceLedSize != deviceLedRequest.Payload.Length || deviceLedCount != 3)
        {
            throw new InvalidOperationException("OpenRGB device-wide RGBColor packing was invalid.");
        }

        for (var index = 0; index < deviceLedCount; index++)
        {
            if (deviceLedReader.ReadUInt32() != 0xAA5511)
            {
                throw new InvalidOperationException("OpenRGB device-wide color was not applied to each LED.");
            }
        }

        SendTestPacket(stream, 12, Ack, AckPayload(UpdateLeds));
        return (mode, deviceMode);
    }

    private static byte[] CreateTestDeviceData()
    {
        using var description = new MemoryStream();
        using (var writer = new BinaryWriter(description, Encoding.UTF8, true))
        {
            writer.Write(0u);
            writer.Write(0);
            WriteString(writer, "ASRock GPU");
            WriteString(writer, "ASRock");
            WriteString(writer, "");
            WriteString(writer, "");
            WriteString(writer, "");
            WriteString(writer, "");
            writer.Write((ushort)1);
            writer.Write(0);
            WriteMode(writer, new RgbMode("Direct", 0, RgbMode.HasPerLedColor, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, Array.Empty<byte>()), 6);
            var zoneNames = new[] { "GPU Fan", "Top Side", "ARGB Header" };
            writer.Write((ushort)zoneNames.Length);
            foreach (var zoneName in zoneNames)
            {
                WriteString(writer, zoneName);
                writer.Write(0);
                writer.Write(1u);
                writer.Write(1u);
                writer.Write(1u);
                writer.Write((ushort)0);
                writer.Write((ushort)0);
                writer.Write(0u);
                writer.Write(0);
                writer.Write((ushort)1);
                WriteMode(writer, new RgbMode("Static", 1, RgbMode.HasPerLedColor | RgbMode.HasBrightness | (1u << 8), 0, 0, 0, 100, 0, 0, 0, 80, 0, 1, Array.Empty<byte>()), 6);
                WriteString(writer, zoneName);
            }

            writer.Write((ushort)zoneNames.Length);
            for (var index = 0; index < zoneNames.Length; index++)
            {
                WriteString(writer, $"LED {index + 1}");
            }

            writer.Write((ushort)zoneNames.Length);
            for (var index = 0; index < zoneNames.Length; index++)
            {
                writer.Write(0u);
            }

            writer.Write((ushort)zoneNames.Length);
            foreach (var zoneName in zoneNames)
            {
                WriteString(writer, zoneName);
            }

            writer.Write(0u);
            WriteString(writer, "ASRock GPU");
            WriteString(writer, "");

            writer.Flush();
            var data = description.ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0, 4), (uint)data.Length);
            return data;
        }
    }

    private static byte[] AckPayload(uint packetId)
    {
        var payload = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(0, 4), packetId);
        return payload;
    }

    private static RgbPacket ReadTestPacket(NetworkStream stream)
    {
        var header = new byte[16];
        stream.ReadExactly(header);
        if (Encoding.ASCII.GetString(header, 0, 4) != "ORGB")
        {
            throw new InvalidDataException("Test server received an invalid packet header.");
        }

        var length = ReadUInt32(header, 12);
        if (length > MaxPacketSize)
        {
            throw new InvalidDataException("Test server received an oversized packet.");
        }

        var payload = new byte[length];
        if (payload.Length > 0)
        {
            stream.ReadExactly(payload);
        }

        return new RgbPacket(ReadUInt32(header, 4), ReadUInt32(header, 8), payload);
    }

    private static void SendTestPacket(NetworkStream stream, uint deviceId, uint packetId, byte[] payload)
    {
        Span<byte> header = stackalloc byte[16];
        "ORGB"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..8], deviceId);
        BinaryPrimitives.WriteUInt32LittleEndian(header[8..12], packetId);
        BinaryPrimitives.WriteUInt32LittleEndian(header[12..16], (uint)payload.Length);
        stream.Write(header);
        stream.Write(payload);
    }

}

internal sealed record RgbPacket(uint DeviceId, uint PacketId, byte[] Payload);

internal sealed record RgbDevice(
    uint Id,
    string Name,
    string Vendor,
    string DeviceDisplayName,
    IReadOnlyList<RgbMode> Modes,
    int ActiveMode,
    ushort LedCount,
    IReadOnlyList<RgbZone> Zones,
    IReadOnlyList<RgbLed> Leds,
    IReadOnlyList<uint> Colors,
    uint ProtocolVersion)
{
    public string DisplayName => !string.IsNullOrWhiteSpace(DeviceDisplayName)
        ? DeviceDisplayName
        : string.IsNullOrWhiteSpace(Vendor) ? Name : $"{Name} - {Vendor}";
}

internal sealed record RgbZone(
    int Index,
    string Name,
    string DisplayName,
    int Type,
    int FirstLedIndex,
    uint LedCount,
    int ActiveMode,
    IReadOnlyList<RgbMode> Modes,
    IReadOnlyList<RgbSegment> Segments);

internal sealed record RgbSegment(string Name, int Type, uint StartIndex, uint LedCount);

internal sealed record RgbLed(string Name, string DisplayName, uint Color);

internal enum RgbColorMode : uint
{
    None = 0,
    PerLed = 1,
    ModeSpecific = 2,
    Random = 3
}

internal sealed record RgbMode(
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
    byte[] Colors)
{
    public const uint HasSpeed = 1u << 0;
    public const uint HasBrightness = 1u << 4;
    public const uint HasPerLedColor = 1u << 5;
    public const uint HasModeSpecificColor = 1u << 6;
    public const uint HasRandomColor = 1u << 7;

    public RgbMode WithSettings(double speedPercent, double brightnessPercent, string color, RgbColorMode colorMode)
    {
        var supportsPerLed = (Flags & HasPerLedColor) != 0;
        var supportsModeSpecific = (Flags & HasModeSpecificColor) != 0;
        var supportsRandom = (Flags & HasRandomColor) != 0;
        if ((colorMode == RgbColorMode.PerLed && !supportsPerLed) ||
            (colorMode == RgbColorMode.ModeSpecific && !supportsModeSpecific) ||
            (colorMode == RgbColorMode.Random && !supportsRandom))
        {
            throw new InvalidOperationException("The selected effect does not support this color selection mode.");
        }

        var packedColor = 0u;
        if (colorMode == RgbColorMode.ModeSpecific)
        {
            if (!RgbColorUtility.TryParseHex(color, out var selectedColor))
            {
                throw new InvalidDataException("A valid six-digit hex color is required.");
            }

            packedColor = RgbColorUtility.ToOpenRgbColor(selectedColor);
        }

        var adjustedColors = Colors;
        if (colorMode == RgbColorMode.ModeSpecific)
        {
            var colorCount = Colors.Length / 4;
            if (ColorsMin <= 1024 && colorCount < ColorsMin)
            {
                colorCount = (int)ColorsMin;
            }

            if (ColorsMax > 0 && ColorsMax <= 1024 && colorCount > ColorsMax)
            {
                colorCount = (int)ColorsMax;
            }

            adjustedColors = new byte[colorCount * 4];
            for (var index = 0; index + 3 < adjustedColors.Length; index += 4)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(adjustedColors.AsSpan(index, 4), packedColor);
            }
        }

        return this with
        {
            Speed = (Flags & HasSpeed) != 0 ? Scale(SpeedMin, SpeedMax, speedPercent, Speed) : Speed,
            Brightness = (Flags & HasBrightness) != 0 ? Scale(BrightnessMin, BrightnessMax, brightnessPercent, Brightness) : Brightness,
            ColorMode = colorMode == RgbColorMode.None ? ColorMode : (uint)colorMode,
            Colors = adjustedColors
        };
    }

    private static uint Scale(uint minimum, uint maximum, double percent, uint original)
    {
        if (maximum <= minimum)
        {
            return original;
        }

        var normalized = Math.Clamp(percent, 0, 100) / 100d;
        return (uint)Math.Round(minimum + ((maximum - minimum) * normalized));
    }
}

internal sealed class PacketReader
{
    private readonly BinaryReader _reader;

    public PacketReader(byte[] bytes)
    {
        _reader = new BinaryReader(new MemoryStream(bytes), Encoding.UTF8);
    }

    public uint ReadUInt32() => _reader.ReadUInt32();
    public int ReadInt32() => _reader.ReadInt32();
    public ushort ReadUInt16() => _reader.ReadUInt16();
    public byte[] ReadBytes(int count)
    {
        var bytes = _reader.ReadBytes(count);
        if (bytes.Length != count)
        {
            throw new EndOfStreamException("OpenRGB device data ended unexpectedly.");
        }

        return bytes;
    }

    public void Skip(int count)
    {
        if (count < 0 || _reader.BaseStream.Position + count > _reader.BaseStream.Length)
        {
            throw new EndOfStreamException("OpenRGB device data ended unexpectedly.");
        }

        _reader.BaseStream.Position += count;
    }

    public string ReadString()
    {
        var length = ReadUInt16();
        if (length > 4096)
        {
            throw new InvalidDataException("OpenRGB returned an invalid string length.");
        }

        return Encoding.UTF8.GetString(ReadBytes(length)).TrimEnd('\0');
    }
}
