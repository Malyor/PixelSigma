using System.IO;
using System.IO.Ports;
using System.Management;

namespace PixelSigma;

public sealed class Sigma620Serial : IDisposable
{
    private const string DeviceIdV1 = "VID_1CBE&PID_0062";
    private const string DeviceIdV2 = "VID_1CBE&PID_0106";
    private SerialPort? _port;
    private int _width = 368;
    private int _height = 960;

    public bool IsOpen => _port?.IsOpen == true;

    public int Width => _width;

    public int Height => _height;

    public void Open()
    {
        if (IsOpen)
        {
            return;
        }

        Close();

        var portInfo = FindPortInfo();
        if (portInfo is null)
        {
            throw new InvalidOperationException(
                "No se encontró el puerto serie del Sigma 620 " +
                "(VID_1CBE&PID_0062 o VID_1CBE&PID_0106).");
        }

        _port = new SerialPort(
            portInfo.Value.PortName,
            115200,
            Parity.None,
            8,
            StopBits.One)
        {
            DtrEnable = true,
            RtsEnable = true,
            WriteTimeout = 5000
        };
        _port.Open();
        (_width, _height) = portInfo.Value.ScreenSize;
    }

    public void SendJpeg(byte[] jpeg)
    {
        if (!IsOpen || _port is null)
        {
            throw new InvalidOperationException("El puerto serie no está abierto.");
        }

        var header = BuildHeader(200, jpeg.Length);
        _port.Write(header, 0, header.Length);

        var chunk = new byte[250];
        var offset = 0;
        while (offset < jpeg.Length)
        {
            Array.Clear(chunk);
            var count = Math.Min(249, jpeg.Length - offset);
            Array.Copy(jpeg, offset, chunk, 0, count);
            _port.Write(chunk, 0, chunk.Length);
            offset += count;
        }
    }

    public void Dispose()
    {
        Close();
    }

    private static (string PortName, (int Width, int Height) ScreenSize)? FindPortInfo()
    {
        using var searcher = new ManagementObjectSearcher(
            "SELECT DeviceID, PNPDeviceID FROM Win32_SerialPort");
        using var devices = searcher.Get();

        foreach (var device in devices)
        {
            var pnpDeviceId = device["PNPDeviceID"] as string;
            if (pnpDeviceId is null)
            {
                continue;
            }

            var screenSize = GetScreenSize(pnpDeviceId);
            if (screenSize is null ||
                device["DeviceID"] is not string portName)
            {
                continue;
            }

            return (portName, screenSize.Value);
        }

        return null;
    }

    private static (int Width, int Height)? GetScreenSize(string pnpDeviceId)
    {
        if (pnpDeviceId.Contains(DeviceIdV1, StringComparison.OrdinalIgnoreCase))
        {
            return (368, 960);
        }

        if (pnpDeviceId.Contains(DeviceIdV2, StringComparison.OrdinalIgnoreCase))
        {
            return (800, 480);
        }

        return null;
    }

    private static byte[] BuildHeader(int command, int length)
    {
        var header = new byte[250];
        header[0] = (byte)command;
        header[1] = 0xEF;
        header[2] = 0xF9;
        header[3] = (byte)(length >> 24);
        header[4] = (byte)(length >> 16);
        header[5] = (byte)(length >> 8);
        header[6] = (byte)length;
        return header;
    }

    private void Close()
    {
        if (_port is null)
        {
            return;
        }

        if (_port.IsOpen)
        {
            _port.Close();
        }

        _port.Dispose();
        _port = null;
    }
}
