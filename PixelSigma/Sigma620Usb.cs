using System.IO;
using System.Diagnostics;
using System.Security.Cryptography;
using LibUsbDotNet;
using LibUsbDotNet.Main;

namespace PixelSigma;

public readonly record struct WchFrameSendTimings(
    TimeSpan Framing,
    TimeSpan Transfers,
    TimeSpan Acknowledgement,
    int TransferCount);

public sealed class Sigma620Usb : IDisposable
{
    private const ushort VendorId = 0x1CBE;
    private const ushort ProductIdSigma620 = 0x0050;
    private const ushort ProductIdV1 = 0xA062;
    private const ushort ProductIdV2 = 0xB062;
    private const ushort WchVendorId = 0x43A8;
    private const ushort WchProductId = 0x0E5E;
    private const byte ImageCommand = 102;
    private static readonly byte[] WchEncryptionKey =
        [65, 95, 217, 250, 19, 66, 88, 183];
    private static readonly DateTime PacketTimestampEpoch =
        DateTime.Today.AddDays(-1.0);

    private UsbDevice? _device;
    private UsbEndpointWriter? _writer;
    private UsbEndpointReader? _reader;
    private Sigma620Serial? _serial;
    private bool _isWchDevice;
    private int _width = 720;
    private int _height = 1280;

    public bool IsOpen =>
        (_device?.IsOpen == true && _writer is not null && _reader is not null) ||
        _serial?.IsOpen == true;

    public int Width => _width;

    public int Height => _height;

    public WchFrameSendTimings? LastWchFrameSendTimings { get; private set; }

    public void Open()
    {
        if (IsOpen)
        {
            return;
        }

        Close();

        if (TryOpenBulkDevice())
        {
            if (_isWchDevice)
            {
                SendWchCommand(56, 0);
            }

            return;
        }

        try
        {
            _serial = new Sigma620Serial();
            _serial.Open();
            _width = _serial.Width;
            _height = _serial.Height;
        }
        catch (Exception serialException)
        {
            Close();
            throw new InvalidOperationException(
                "No se encontró una pantalla Sigma 620 compatible por USB ni por puerto serie. " +
                "Comprueba la conexión y el controlador WinUSB.",
                serialException);
        }
    }

    public void SendJpeg(byte[] jpeg)
    {
        if (!IsOpen)
        {
            throw new InvalidOperationException("La pantalla USB no está abierta.");
        }

        if (_serial?.IsOpen == true)
        {
            _serial.SendJpeg(jpeg);
            return;
        }

        if (_isWchDevice)
        {
            throw new InvalidOperationException(
                "Este modelo WCH requiere un frame BGR24 sin comprimir; usa SendFrame.");
        }

        SendLegacyFrame(jpeg);
    }

    public void SendFrame(byte[] rawFrame, byte[] jpeg)
    {
        if (!IsOpen)
        {
            throw new InvalidOperationException("La pantalla USB no está abierta.");
        }

        if (_serial?.IsOpen == true)
        {
            _serial.SendJpeg(jpeg);
            return;
        }

        if (_isWchDevice)
        {
            SendWchFrame(rawFrame);
            return;
        }

        SendLegacyFrame(jpeg);
    }

    public void Dispose()
    {
        Close();
    }

    private void Close()
    {
        _serial?.Dispose();
        _serial = null;

        _writer = null;
        _reader = null;
        _isWchDevice = false;

        if (_device is not null)
        {
            if (_device.IsOpen)
            {
                _device.Close();
            }

            _device = null;
        }

        _width = 720;
        _height = 1280;
    }

    private void SendLegacyFrame(byte[] jpeg)
    {
        if (_writer is null)
        {
            throw new InvalidOperationException("El transporte USB no está disponible.");
        }

        var packet = BuildPacket(ImageCommand, jpeg);
        var error = _writer.Write(packet, 2000, out var transferred);

        if (error != ErrorCode.None)
        {
            throw new IOException($"Error USB ({error}).");
        }

        if (transferred != packet.Length)
        {
            throw new IOException(
                $"Transferencia incompleta: {transferred} de {packet.Length} bytes.");
        }

        if (_reader is null)
        {
            throw new InvalidOperationException("El lector USB no está disponible.");
        }

        var response = new byte[512];
        _reader.Read(response, 2000, out _);
        _reader.ReadFlush();
    }

    private bool TryOpenBulkDevice()
    {
        string? devicePath = null;
        _device = UsbDevice.OpenUsbDevice(registry =>
        {
            if (!IsSupportedBulkDevicePath(registry.DevicePath))
            {
                return false;
            }

            devicePath = registry.DevicePath;
            return true;
        });

        if (_device is null)
        {
            return false;
        }

        _isWchDevice = IsWchDevicePath(devicePath);
        var endpoint = _isWchDevice
            ? WriteEndpointID.Ep02
            : WriteEndpointID.Ep01;
        var readEndpoint = _isWchDevice
            ? ReadEndpointID.Ep02
            : ReadEndpointID.Ep01;
        var readBufferSize = _isWchDevice ? 32 : 512;

        _writer = _device.OpenEndpointWriter(endpoint);
        _reader = _device.OpenEndpointReader(
            readEndpoint,
            readBufferSize,
            EndpointType.Interrupt);

        (_width, _height) = _isWchDevice
            ? (240, 320)
            : GetScreenSize(VendorId, ProductIdFromPath(devicePath));
        return true;
    }

    private static bool IsSupportedBulkDevicePath(string? devicePath)
    {
        if (string.IsNullOrWhiteSpace(devicePath))
        {
            return false;
        }

        return devicePath.Contains("VID_43A8&PID_0E5E", StringComparison.OrdinalIgnoreCase) ||
            devicePath.Contains("VID_1CBE&PID_0050", StringComparison.OrdinalIgnoreCase) ||
            devicePath.Contains("VID_1CBE&PID_A062", StringComparison.OrdinalIgnoreCase) ||
            devicePath.Contains("VID_1CBE&PID_B062", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsWchDevicePath(string? devicePath) =>
        devicePath?.Contains(
            "VID_43A8&PID_0E5E",
            StringComparison.OrdinalIgnoreCase) == true;

    private static ushort ProductIdFromPath(string? devicePath)
    {
        if (string.IsNullOrWhiteSpace(devicePath))
        {
            return 0;
        }

        var marker = devicePath.IndexOf("PID_", StringComparison.OrdinalIgnoreCase);
        if (marker < 0 || devicePath.Length < marker + 8)
        {
            return 0;
        }

        return ushort.TryParse(
            devicePath.AsSpan(marker + 4, 4),
            System.Globalization.NumberStyles.HexNumber,
            System.Globalization.CultureInfo.InvariantCulture,
            out var productId)
            ? productId
            : (ushort)0;
    }

    private static bool IsSupportedBulkDevice(ushort vendorId, ushort productId)
    {
        return IsWchDevice(vendorId, productId) ||
            (vendorId == VendorId &&
             (productId == ProductIdSigma620 ||
              productId == ProductIdV1 ||
              productId == ProductIdV2));
    }

    private static bool IsWchDevice(ushort vendorId, ushort productId) =>
        vendorId == WchVendorId && productId == WchProductId;

    private static (int Width, int Height) GetScreenSize(
        ushort vendorId,
        ushort productId)
    {
        if (IsWchDevice(vendorId, productId))
        {
            return (240, 320);
        }

        return productId switch
        {
            ProductIdSigma620 => (720, 1280),
            ProductIdV1 => (368, 960),
            ProductIdV2 => (448, 1280),
            _ => (720, 1280)
        };
    }

    private void SendWchCommand(byte command, byte value)
    {
        if (_writer is null || _reader is null)
        {
            throw new InvalidOperationException("El transporte USB WCH no está disponible.");
        }

        WriteUsbPacket(BuildWchCommandPacket(command, value));
        Thread.Sleep(1);

        var response = new byte[32];
        _reader.Read(response, 100, out _);
        _reader.ReadFlush();
    }

    private void SendWchFrame(byte[] rawFrame)
    {
        if (rawFrame.Length == 0)
        {
            throw new ArgumentException("La imagen no puede estar vacía.", nameof(rawFrame));
        }

        if (_writer is null || _reader is null)
        {
            throw new InvalidOperationException("El transporte USB WCH no está disponible.");
        }

        const int transferSize = 16384;
        var framingTimer = Stopwatch.StartNew();
        var framed = BuildWchFramePackets(rawFrame);
        framingTimer.Stop();

        var transferTimer = Stopwatch.StartNew();
        var transfer = new byte[transferSize];
        var transferCount = 0;
        for (var offset = 0; offset < framed.Length; offset += transferSize)
        {
            var count = Math.Min(transferSize, framed.Length - offset);
            Array.Clear(transfer);
            Array.Copy(framed, offset, transfer, 0, count);
            WriteUsbPacket(transfer);
            transferCount++;
        }
        transferTimer.Stop();

        var acknowledgementTimer = Stopwatch.StartNew();
        Thread.Sleep(1);
        var response = new byte[32];
        _reader.Read(response, 100, out _);
        _reader.ReadFlush();

        SendWchCommand(88, 0);
        acknowledgementTimer.Stop();

        LastWchFrameSendTimings = new WchFrameSendTimings(
            framingTimer.Elapsed,
            transferTimer.Elapsed,
            acknowledgementTimer.Elapsed,
            transferCount);
    }

    private static byte[] BuildWchFramePackets(byte[] rawFrame)
    {
        const int pixelsPerPacket = 480;
        const int packetSize = 512;
        var packetCount = (rawFrame.Length + pixelsPerPacket - 1) / pixelsPerPacket;
        var framed = new byte[packetCount * packetSize];

        for (var index = 0; index < packetCount; index++)
        {
            var packetOffset = index * packetSize;
            framed[packetOffset] = 0xAA;
            framed[packetOffset + 1] = 0x55;
            framed[packetOffset + 10] = 2;
            framed[packetOffset + 11] = (byte)((index + 1) >> 8);
            framed[packetOffset + 12] = (byte)(index + 1);
            framed[packetOffset + 31] = 0xBB;

            var sourceOffset = index * pixelsPerPacket;
            var count = Math.Min(pixelsPerPacket, rawFrame.Length - sourceOffset);
            Array.Copy(
                rawFrame,
                sourceOffset,
                framed,
                packetOffset + 32,
                count);
        }

        return framed;
    }

    private static byte[] BuildWchCommandPacket(byte command, byte value)
    {
        var commandData = new byte[8];
        commandData[0] = command;
        commandData[1] = value;

        using var des = DES.Create();
        des.Mode = CipherMode.ECB;
        des.Padding = PaddingMode.PKCS7;
        des.Key = WchEncryptionKey;

        using var encryptor = des.CreateEncryptor();
        var encrypted = encryptor.TransformFinalBlock(commandData, 0, commandData.Length);
        var packet = new byte[32];
        packet[0] = 0xAA;
        packet[1] = 0x55;
        Array.Copy(encrypted, 0, packet, 2, encrypted.Length);
        packet[10] = 1;
        packet[31] = 0xBB;
        return packet;
    }

    private void WriteUsbPacket(byte[] packet)
    {
        if (_writer is null)
        {
            throw new InvalidOperationException("El escritor USB no está abierto.");
        }

        var error = _writer.Write(packet, 2000, out var transferred);

        if (error != ErrorCode.None)
        {
            throw new IOException($"Error de escritura USB ({error}).");
        }

        if (transferred != packet.Length)
        {
            throw new IOException(
                $"Transferencia USB incompleta: {transferred} de {packet.Length} bytes.");
        }
    }

    private static byte[] BuildPacket(byte command, byte[] payload)
    {
        var header = new byte[500];
        header[0] = command;
        header[2] = 26;
        header[3] = 109;

        var timestamp = BitConverter.GetBytes(
            (long)(DateTime.UtcNow - PacketTimestampEpoch).TotalMilliseconds);
        Array.Copy(timestamp, 0, header, 4, 4);

        var length = payload.Length;
        header[8] = (byte)(length >> 24);
        header[9] = (byte)(length >> 16);
        header[10] = (byte)(length >> 8);
        header[11] = (byte)length;

        var encryptedHeader = EncryptHeader(header);
        var packet = new byte[512 + payload.Length];
        Array.Copy(encryptedHeader, packet, encryptedHeader.Length);
        Array.Copy(payload, 0, packet, 512, payload.Length);
        packet[510] = 161;
        packet[511] = 26;
        return packet;
    }

    private static byte[] EncryptHeader(byte[] header)
    {
        using var des = DES.Create();
        des.Mode = CipherMode.CBC;
        des.Padding = PaddingMode.PKCS7;
        des.Key = "slv3tuzx"u8.ToArray();
        des.IV = "slv3tuzx"u8.ToArray();

        using var encryptor = des.CreateEncryptor();
        return encryptor.TransformFinalBlock(header, 0, header.Length);
    }
}
