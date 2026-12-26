using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PixelSigma.Tests;

public class ControllerTests
{
    [Theory]
    [InlineData(18)]
    [InlineData(30)]
    public void VideoFrameFilterUsesSelectedFrameRate(int framesPerSecond)
    {
        var method = typeof(VideoFrameDecoder).GetMethod(
            "BuildFrameFilter",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(method);
        var filter = Assert.IsType<string>(
            method.Invoke(null, new object[] { 240, 320, framesPerSecond }));

        Assert.StartsWith($"fps={framesPerSecond},", filter);
    }

    [Fact]
    public void VideoFrameFilterRejectsUnsupportedFrameRate()
    {
        var method = typeof(VideoFrameDecoder).GetMethod(
            "BuildFrameFilter",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(method);
        var exception = Assert.Throws<TargetInvocationException>(
            () => method.Invoke(null, new object[] { 240, 320, 24 }));

        Assert.IsType<ArgumentOutOfRangeException>(exception.InnerException);
    }

    [Fact]
    public void NativeLibUsbLoadsFromApplicationFolder()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "libusb-1.0.dll");

        Assert.True(NativeLibrary.TryLoad(
            path,
            out var handle));

        NativeLibrary.Free(handle);
    }

    [Fact]
    public void BundledFfmpegLoadsFromApplicationFolder()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");

        Assert.Equal(path, VideoFrameDecoder.FindFfmpeg());
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void UsbPacketHasExpectedStructure()
    {
        var payload = new byte[] { 10, 20, 30, 40 };
        var method = typeof(Sigma620Usb).GetMethod(
            "BuildPacket",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(method);
        var epoch = DateTime.Today.AddDays(-1.0);
        var minimum = (uint)(DateTime.UtcNow - epoch).TotalMilliseconds;
        var packet = Assert.IsType<byte[]>(
            method.Invoke(null, new object[] { (byte)102, payload }));
        var maximum = (uint)(DateTime.UtcNow - epoch).TotalMilliseconds;

        Assert.Equal(512 + payload.Length, packet.Length);
        Assert.Equal(161, packet[510]);
        Assert.Equal(26, packet[511]);
        Assert.Equal(payload, packet[512..]);
    }

    [Fact]
    public void UsbPacketUsesOriginalTimestampEpoch()
    {
        var payload = new byte[] { 10, 20, 30, 40 };
        var method = typeof(Sigma620Usb).GetMethod(
            "BuildPacket",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(method);
        var epoch = DateTime.Today.AddDays(-1.0);
        var minimum = (uint)(DateTime.UtcNow - epoch).TotalMilliseconds;
        var packet = Assert.IsType<byte[]>(
            method.Invoke(null, new object[] { (byte)102, payload }));
        var maximum = (uint)(DateTime.UtcNow - epoch).TotalMilliseconds;

        using var des = DES.Create();
        des.Mode = CipherMode.CBC;
        des.Padding = PaddingMode.PKCS7;
        des.Key = "slv3tuzx"u8.ToArray();
        des.IV = "slv3tuzx"u8.ToArray();

        using var decryptor = des.CreateDecryptor();
        var header = decryptor.TransformFinalBlock(packet, 0, 504);
        var timestamp = BitConverter.ToUInt32(header, 4);

        Assert.InRange(timestamp, minimum, maximum);
    }

    [Fact]
    public void RawFrameUsesPaddedBgr24Pixels()
    {
        var bitmap = new WriteableBitmap(
            2,
            1,
            96,
            96,
            PixelFormats.Bgr24,
            null);
        bitmap.WritePixels(
            new Int32Rect(0, 0, 2, 1),
            new byte[] { 1, 2, 3, 4, 5, 6 },
            6,
            0);

        var frame = ThemeRenderer.EncodeRawBgr24(bitmap);

        Assert.Equal(8, frame.Length);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6, 0, 0 }, frame);
    }

    [Fact]
    public void ThemeRendererUsesVideoFrameAsBackground()
    {
        var videoFrame = new WriteableBitmap(
            1,
            1,
            96,
            96,
            PixelFormats.Bgra32,
            null);
        videoFrame.WritePixels(
            new Int32Rect(0, 0, 1, 1),
            new byte[] { 0, 0, 255, 255 },
            4,
            0);

        var result = ThemeRenderer.Render(
            new ThemeProject { Background = "#FF000000" },
            SensorSnapshot.Empty,
            1,
            1,
            videoFrame);
        var pixels = new byte[4];
        result.CopyPixels(pixels, 4, 0);

        Assert.True(pixels[2] > 200);
    }

    [Fact]
    public void BackgroundVisibilityAndOpacityAffectVideoRendering()
    {
        var videoFrame = new WriteableBitmap(
            1,
            1,
            96,
            96,
            PixelFormats.Bgra32,
            null);
        videoFrame.WritePixels(
            new Int32Rect(0, 0, 1, 1),
            new byte[] { 0, 0, 255, 255 },
            4,
            0);

        var project = new ThemeProject
        {
            Background = "#FF000000",
            BackgroundVideoPath = "video.mp4",
            BackgroundOpacity = 0.5
        };
        var translucent = ThemeRenderer.Render(
            project,
            SensorSnapshot.Empty,
            1,
            1,
            videoFrame);
        var translucentPixels = new byte[4];
        translucent.CopyPixels(translucentPixels, 4, 0);

        Assert.InRange(translucentPixels[2], (byte)120, (byte)135);

        project.BackgroundVisible = false;
        var hidden = ThemeRenderer.Render(
            project,
            SensorSnapshot.Empty,
            1,
            1,
            videoFrame);
        var hiddenPixels = new byte[4];
        hidden.CopyPixels(hiddenPixels, 4, 0);

        Assert.Equal((byte)0, hiddenPixels[2]);
    }

    [Fact]
    public void ScreenFpsPlaceholderUsesMeasuredUsbFrameRate()
    {
        var snapshot = SensorSnapshot.Empty with { ScreenFps = 17.2f };

        Assert.Equal("17.2", ThemeRenderer.ResolvePlaceholders("{FPS}", snapshot));
    }

    [Fact]
    public void PlaceholdersUseCaseInsensitiveSinglePassReplacement()
    {
        var snapshot = SensorSnapshot.Empty with
        {
            CpuTemperature = 42.5f,
            GpuUsage = 77f
        };

        var text = ThemeRenderer.ResolvePlaceholders(
            "CPU={cpu_temp}; GPU={gpu_usage}; {UNKNOWN}",
            snapshot);

        Assert.Equal("CPU=42.5; GPU=77; {UNKNOWN}", text);
    }

    [Fact]
    public void TextBackgroundCanBeHiddenOrRenderedAsACircle()
    {
        var hidden = RenderTextBackground(
            visible: false,
            shape: TextBackgroundShape.Rectangle);
        var circle = RenderTextBackground(
            visible: true,
            shape: TextBackgroundShape.Circle);

        Assert.Equal((byte)0, GetRed(hidden, 58, 58));
        Assert.Equal((byte)0, GetRed(circle, 5, 5));
        Assert.True(GetRed(circle, 32, 32) > 200);
    }

    [Fact]
    public void RgbBorderIsOptionalAndMovesThroughColors()
    {
        var disabled = ThemeRenderer.Render(
            new ThemeProject { Background = "#FF000000" },
            SensorSnapshot.Empty,
            64,
            64);
        var project = new ThemeProject
        {
            Background = "#FF000000",
            RgbBorderEnabled = true
        };
        var firstPhase = ThemeRenderer.Render(
            project,
            SensorSnapshot.Empty,
            64,
            64,
            rgbBorderPhase: 0);
        var shiftedPhase = ThemeRenderer.Render(
            project,
            SensorSnapshot.Empty,
            64,
            64,
            rgbBorderPhase: 0.25);

        Assert.Equal((byte)0, GetPixel(disabled, 32, 1)[2]);
        Assert.NotEqual(GetPixel(firstPhase, 32, 1), GetPixel(shiftedPhase, 32, 1));
        Assert.True(GetPixel(firstPhase, 32, 1).Max() > 100);
        var roundedCorner = GetPixel(firstPhase, 1, 1);
        Assert.Equal((byte)0, roundedCorner[0]);
        Assert.Equal((byte)0, roundedCorner[1]);
        Assert.Equal((byte)0, roundedCorner[2]);
    }

    [Fact]
    public void AppStatePersistsSceneAndEditorPreferences()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            $"{Guid.NewGuid():N}.sigma620-state.json");
        var original = new PersistentAppState
        {
            Project = new ThemeProject
            {
                Rotate180 = true,
                RgbBorderEnabled = true,
                Elements =
                [
                    new ThemeElement
                    {
                        Kind = ThemeElementKind.Text,
                        Text = "Persistido",
                        X = 42,
                        Y = 24,
                        FontSize = 36
                    }
                ]
            },
            AutoSendEnabled = false,
            StartWithWindows = true,
            SelectedTabIndex = 1,
            VideoFrameRate = 30,
            VideoRotationIndex = 2,
            VideoBrightness = 0.2,
            VideoContrast = 1.2,
            VideoSaturation = 0.8,
            VideoEditorSourcePath = "C:\\Videos\\origen.mp4",
            WindowWidth = 1320,
            WindowHeight = 840,
            WindowLeft = 120,
            WindowTop = 80,
            WindowMaximized = true
        };

        try
        {
            AppStateStore.Save(path, original);
            var restored = AppStateStore.Load(path);

            Assert.False(restored.AutoSendEnabled);
            Assert.True(restored.StartWithWindows);
            Assert.Equal(1, restored.SelectedTabIndex);
            Assert.Equal(30, restored.VideoFrameRate);
            Assert.Equal(2, restored.VideoRotationIndex);
            Assert.Equal(0.2, restored.VideoBrightness);
            Assert.Equal(1.2, restored.VideoContrast);
            Assert.Equal(0.8, restored.VideoSaturation);
            Assert.Equal(original.VideoEditorSourcePath, restored.VideoEditorSourcePath);
            Assert.True(restored.WindowMaximized);
            Assert.True(restored.Project.Rotate180);
            Assert.True(restored.Project.RgbBorderEnabled);
            Assert.Equal("Persistido", Assert.Single(restored.Project.Elements).Text);
            Assert.Equal(42, restored.Project.Elements[0].X);
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }

            var temporaryPath = path + ".tmp";
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    [Fact]
    public void LargeTextWithVisibleBackgroundIsStillRendered()
    {
        var bitmap = ThemeRenderer.Render(
            new ThemeProject
            {
                Background = "#FF000000",
                Elements =
                [
                    new ThemeElement
                    {
                        Kind = ThemeElementKind.Text,
                        Text = "W",
                        X = 4,
                        Y = 4,
                        Width = 72,
                        Height = 20,
                        FontSize = 48,
                        Color = "#FFFFFFFF",
                        TextBackgroundVisible = true,
                        TextBackgroundColor = "#FFFF0000"
                    }
                ]
            },
            SensorSnapshot.Empty,
            80,
            40);
        var pixels = new byte[80 * 40 * 4];
        bitmap.CopyPixels(pixels, 80 * 4, 0);

        Assert.Contains(Enumerable.Range(0, pixels.Length / 4), index =>
            pixels[index * 4] > 220 &&
            pixels[index * 4 + 1] > 220 &&
            pixels[index * 4 + 2] > 220);
    }

    private static BitmapSource RenderTextBackground(
        bool visible,
        TextBackgroundShape shape) =>
        ThemeRenderer.Render(
            new ThemeProject
            {
                Background = "#FF000000",
                Elements =
                [
                    new ThemeElement
                    {
                        Kind = ThemeElementKind.Text,
                        Text = "A",
                        X = 4,
                        Y = 4,
                        Width = 56,
                        Height = 56,
                        FontSize = 14,
                        Color = "#FFFFFFFF",
                        TextBackgroundVisible = visible,
                        TextBackgroundColor = "#FFFF0000",
                        TextBackgroundShape = shape
                    }
                ]
            },
            SensorSnapshot.Empty,
            64,
            64);

    private static byte[] GetPixel(BitmapSource bitmap, int x, int y)
    {
        var pixels = new byte[64 * 64 * 4];
        bitmap.CopyPixels(pixels, 64 * 4, 0);
        var offset = ((y * 64) + x) * 4;
        return [pixels[offset], pixels[offset + 1], pixels[offset + 2], pixels[offset + 3]];
    }

    private static byte GetRed(BitmapSource bitmap, int x, int y)
    {
        var pixels = new byte[64 * 64 * 4];
        bitmap.CopyPixels(pixels, 64 * 4, 0);
        return pixels[(y * 64 + x) * 4 + 2];
    }

    [Fact]
    public void VideoEditorFilterAppliesRotationColorAndScreenFit()
    {
        var videoEditor = typeof(ThemeRenderer).Assembly.GetType(
            "PixelSigma.VideoEditor");
        var method = videoEditor?.GetMethod(
            "BuildFilter",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(method);
        var filter = Assert.IsType<string>(method.Invoke(
            null,
            new object[] { 240, 320, 180, 0.1, 1.2, 0.8 }));

        Assert.Equal(
            "hflip,vflip,eq=brightness=0.1:contrast=1.2:saturation=0.8," +
            "scale=240:320:force_original_aspect_ratio=decrease," +
            "pad=240:320:(ow-iw)/2:(oh-ih)/2,setsar=1",
            filter);
    }

    [Fact]
    public void ThemeRendererCanKeepEditorPreviewNormalWhileRotatingOutput()
    {
        var videoFrame = new WriteableBitmap(
            2,
            1,
            96,
            96,
            PixelFormats.Bgra32,
            null);
        videoFrame.WritePixels(
            new Int32Rect(0, 0, 2, 1),
            new byte[] { 0, 0, 255, 255, 255, 0, 0, 255 },
            8,
            0);

        var project = new ThemeProject { Background = "#FF000000", Rotate180 = true };
        var output = ThemeRenderer.Render(
            project,
            SensorSnapshot.Empty,
            2,
            1,
            videoFrame);
        var outputPixels = new byte[8];
        output.CopyPixels(outputPixels, 8, 0);

        Assert.True(outputPixels[0] > 200);
        Assert.True(outputPixels[2] < 50);
        Assert.True(outputPixels[4] < 50);
        Assert.True(outputPixels[6] > 200);

        var preview = ThemeRenderer.Render(
            project,
            SensorSnapshot.Empty,
            2,
            1,
            videoFrame,
            applyOrientation: false);
        var previewPixels = new byte[8];
        preview.CopyPixels(previewPixels, 8, 0);

        Assert.True(previewPixels[0] < 50);
        Assert.True(previewPixels[2] > 200);
        Assert.True(previewPixels[4] > 200);
        Assert.True(previewPixels[6] < 50);
    }

    [Fact]
    public void BackgroundRectUsesConfiguredPositionAndSize()
    {
        var project = new ThemeProject
        {
            BackgroundVideoPath = "video.mp4",
            BackgroundX = 20,
            BackgroundY = 30,
            BackgroundWidth = 100,
            BackgroundHeight = 200
        };

        var rect = ThemeRenderer.ResolveBackgroundRect(project, 240, 320);

        Assert.Equal(20, rect.X);
        Assert.Equal(30, rect.Y);
        Assert.Equal(100, rect.Width);
        Assert.Equal(200, rect.Height);
    }

    [Fact]
    public void BackgroundRectAllowsOverscanForVideoFraming()
    {
        var project = new ThemeProject
        {
            BackgroundVideoPath = "video.mp4",
            BackgroundX = -30,
            BackgroundY = -40,
            BackgroundWidth = 300,
            BackgroundHeight = 400
        };

        var rect = ThemeRenderer.ResolveBackgroundRect(project, 240, 320);

        Assert.Equal(-30, rect.X);
        Assert.Equal(-40, rect.Y);
        Assert.Equal(300, rect.Width);
        Assert.Equal(400, rect.Height);
    }

    [Fact]
    public void StoragePlaceholdersUseLiveSnapshotValues()
    {
        var snapshot = new SensorSnapshot(
            null,
            null,
            null,
            null,
            null,
            null,
            42.5f,
            79f,
            12f,
            "Sin sensor",
            "Windows",
            "Sin sensor",
            "NVMe",
            "C:");

        var text = ThemeRenderer.ResolvePlaceholders(
            "{DISK_TEMP}° {SSD_USAGE}% {DISK_ACTIVITY}%",
            snapshot);

        Assert.Equal("42.5° 79% 12%", text);
        Assert.Equal("--", ThemeRenderer.ResolvePlaceholders("{CPU_TEMP}", snapshot));
    }

    [Fact]
    public void CpuTemperatureFallsBackToAnyValidSensor()
    {
        var method = typeof(SensorService).GetMethod(
            "SelectCpuTemperature",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(method);
        var result = ((float? Value, string? Name))method.Invoke(
            null,
            new object[] {
                new[]
                {
                    ("CPU (Tctl/Tdie)", (float?)0f),
                    ("CPU CCD1 (Tdie)", (float?)41.5f)
                }
            })!;

        Assert.Equal(41.5f, result.Value);
        Assert.Equal("CPU CCD1 (Tdie)", result.Name);
    }

    [Fact]
    public void DragPositionStaysValidWhenElementIsLargerThanCanvas()
    {
        var method = typeof(MainWindow).GetMethod(
            "ClampAxisPosition",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(method);
        var left = Assert.IsType<double>(
            method.Invoke(null, new object[] { -300d, 400d, 240d }));
        var right = Assert.IsType<double>(
            method.Invoke(null, new object[] { 100d, 400d, 240d }));

        Assert.Equal(-160d, left);
        Assert.Equal(0d, right);
    }

    [Fact]
    public void SerialHeaderHasExpectedStructure()
    {
        var method = typeof(Sigma620Serial).GetMethod(
            "BuildHeader",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(method);
        var header = Assert.IsType<byte[]>(
            method.Invoke(null, new object[] { 200, 0x01020304 }));

        Assert.Equal(250, header.Length);
        Assert.Equal(200, header[0]);
        Assert.Equal(0xEF, header[1]);
        Assert.Equal(0xF9, header[2]);
        Assert.Equal(1, header[3]);
        Assert.Equal(2, header[4]);
        Assert.Equal(3, header[5]);
        Assert.Equal(4, header[6]);
    }

    [Fact]
    public void Sigma620BulkPidIsSupported()
    {
        var method = typeof(Sigma620Usb).GetMethod(
            "IsSupportedBulkDevice",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(method);
        Assert.True((bool)method.Invoke(null, new object[] { (ushort)0x1CBE, (ushort)0x0050 })!);
        Assert.True((bool)method.Invoke(null, new object[] { (ushort)0x43A8, (ushort)0x0E5E })!);
    }

    [Fact]
    public void WchSigmaModelUsesOriginalPortraitResolution()
    {
        var method = typeof(Sigma620Usb).GetMethod(
            "GetScreenSize",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(method);
        var size = Assert.IsType<(int Width, int Height)>(
            method.Invoke(null, new object[] { (ushort)0x43A8, (ushort)0x0E5E }));

        Assert.Equal((240, 320), size);
    }

    [Fact]
    public void WchFramePacketsUseOriginal480BytePayloadBlocks()
    {
        var method = typeof(Sigma620Usb).GetMethod(
            "BuildWchFramePackets",
            BindingFlags.NonPublic | BindingFlags.Static);
        var rawFrame = Enumerable.Range(0, 481).Select(i => (byte)i).ToArray();

        Assert.NotNull(method);
        var packets = Assert.IsType<byte[]>(
            method.Invoke(null, new object[] { rawFrame }));

        Assert.Equal(1024, packets.Length);
        Assert.Equal(new byte[] { 0xAA, 0x55 }, packets[..2]);
        Assert.Equal(2, packets[10]);
        Assert.Equal(1, packets[12]);
        Assert.Equal(0xBB, packets[31]);
        Assert.Equal(rawFrame[..480], packets[32..512]);
        Assert.Equal(new byte[] { 0xAA, 0x55 }, packets[512..514]);
        Assert.Equal(2, packets[522]);
        Assert.Equal(2, packets[524]);
        Assert.Equal(rawFrame[480], packets[544]);
        Assert.Equal(0xBB, packets[543]);
    }

    [Fact]
    public void WchControlPacketUsesOriginalCommandEnvelope()
    {
        var method = typeof(Sigma620Usb).GetMethod(
            "BuildWchCommandPacket",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(method);
        var packet = Assert.IsType<byte[]>(
            method.Invoke(null, new object[] { (byte)56, (byte)0 }));

        Assert.Equal(32, packet.Length);
        Assert.Equal(new byte[] { 0xAA, 0x55 }, packet[..2]);
        Assert.Equal(1, packet[10]);
        Assert.Equal(0xBB, packet[31]);
    }

    [Fact]
    public void SerialModelSizesAreResolvedFromPnpId()
    {
        var method = typeof(Sigma620Serial).GetMethod(
            "GetScreenSize",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(method);

        var v1 = Assert.IsType<(int Width, int Height)>(
            method.Invoke(null, new object[] { "USB\\VID_1CBE&PID_0062\\..." }));
        var v2 = Assert.IsType<(int Width, int Height)>(
            method.Invoke(null, new object[] { "USB\\VID_1CBE&PID_0106\\..." }));

        Assert.Equal((368, 960), v1);
        Assert.Equal((800, 480), v2);
    }

    [Fact]
    public void CpuTemperatureFallsBackWhenPackageReadingIsZero()
    {
        var method = typeof(SensorService).GetMethod(
            "SelectCpuTemperature",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(method);
        var temperatures = new (string Name, float? Value)[]
        {
            ("CPU Package", 0),
            ("Core (Tctl/Tdie)", 42.5f)
        };
        var selected = Assert.IsType<(float? Value, string? Name)>(
            method.Invoke(null, new object[] { temperatures }));

        Assert.Equal(42.5f, selected.Value);
        Assert.Equal("Core (Tctl/Tdie)", selected.Name);
    }

    [Fact]
    public void CpuTemperatureIgnoresZeroReadingsWhenNoFallbackExists()
    {
        var method = typeof(SensorService).GetMethod(
            "SelectCpuTemperature",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(method);
        var temperatures = new (string Name, float? Value)[]
        {
            ("CPU Package", 0)
        };
        var selected = Assert.IsType<(float? Value, string? Name)>(
            method.Invoke(null, new object[] { temperatures }));

        Assert.Null(selected.Value);
        Assert.Equal("CPU Package (0.0 °C; lectura inválida)", selected.Name);
    }

    [Fact]
    public void HwInfoSharedMemoryPrefersValidCpuTctlTdieTemperature()
    {
        const int headerSize = 48;
        const int sensorElementSize = 392;
        const int readingElementSize = 460;
        const int sensorOffset = headerSize;
        const int readingOffset = sensorOffset + sensorElementSize;
        const int readingCount = 4;
        var data = new byte[readingOffset + readingElementSize * readingCount];

        WriteUInt32(data, 0, 0x53695748);
        WriteUInt32(data, 4, 2);
        WriteUInt32(data, 8, 1);
        WriteUInt32(data, 20, sensorOffset);
        WriteUInt32(data, 24, sensorElementSize);
        WriteUInt32(data, 28, 1);
        WriteUInt32(data, 32, readingOffset);
        WriteUInt32(data, 36, readingElementSize);
        WriteUInt32(data, 40, readingCount);
        WriteString(data, sensorOffset + 8, "CPU [#0]: AMD Ryzen 5 5500: Enhanced");

        WriteHwInfoReading(data, readingOffset, readingElementSize, 0, "CPU Package", 55.0);
        WriteHwInfoReading(data, readingOffset, readingElementSize, 1, "CPU (Tctl/Tdie)", 0.0);
        WriteHwInfoReading(data, readingOffset, readingElementSize, 2, "CPU (Tctl/Tdie)", 52.5);
        WriteHwInfoReading(data, readingOffset, readingElementSize, 3, "CPU SOC", 34.5);

        var readerType = typeof(SensorService).Assembly.GetType(
            "PixelSigma.HwInfoSharedMemoryReader");
        var method = readerType?.GetMethod(
            "ParseCpuTemperature",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(method);
        var selected = Assert.IsType<(float? Value, string? Name)>(
            method.Invoke(null, new object[] { data }));

        Assert.Equal(52.5f, selected.Value);
        Assert.Equal("CPU (Tctl/Tdie)", selected.Name);
    }

    [Fact]
    public void AmdRyzenMasterCpuParametersMatchesSdkLayout()
    {
        var readerType = typeof(SensorService).Assembly.GetType(
            "PixelSigma.AmdRyzenMasterTemperatureReader");
        var parametersType = readerType?.GetNestedType(
            "CpuParameters",
            BindingFlags.NonPublic);
        var frequencyDataType = readerType?.GetNestedType(
            "EffectiveFreqData",
            BindingFlags.NonPublic);

        Assert.NotNull(parametersType);
        Assert.NotNull(frequencyDataType);
        Assert.Equal(40, Marshal.SizeOf(frequencyDataType));
        Assert.Equal(192, Marshal.SizeOf(parametersType));
        Assert.Equal(new IntPtr(72), Marshal.OffsetOf(parametersType, "Temperature"));
    }

    [Fact]
    public void AmdRyzenMasterReaderRejectsInvalidTemperatures()
    {
        var readerType = typeof(SensorService).Assembly.GetType(
            "PixelSigma.AmdRyzenMasterTemperatureReader");
        var method = readerType?.GetMethod(
            "NormalizeTemperature",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(method);
        Assert.Null(method.Invoke(null, new object[] { 0d }));
        Assert.Null(method.Invoke(null, new object[] { double.NaN }));
        Assert.Equal(54.5f, method.Invoke(null, new object[] { 54.5d }));
    }

    [Fact]
    public void WindowsCpuClockFallbackAveragesValidEffectiveFrequencies()
    {
        var method = typeof(SensorService).GetMethod(
            "AverageEffectiveCpuClock",
            BindingFlags.NonPublic | BindingFlags.Static);
        var readings = new (float? Frequency, float? Performance)[]
        {
            (3600, 100),
            (3600, 110),
            (null, 95),
            (0, 100)
        };

        Assert.NotNull(method);
        var clock = Assert.IsType<float>(
            method.Invoke(null, new object[] { readings }));

        Assert.Equal(3780f, clock);
    }

    private static void WriteHwInfoReading(
        byte[] data,
        int sectionOffset,
        int elementSize,
        int index,
        string label,
        double value)
    {
        var offset = sectionOffset + elementSize * index;
        WriteUInt32(data, offset, 1);
        WriteUInt32(data, offset + 4, 0);
        WriteString(data, offset + 12, label);
        BinaryPrimitives.WriteInt64LittleEndian(
            data.AsSpan(offset + 284, sizeof(long)),
            BitConverter.DoubleToInt64Bits(value));
    }

    private static void WriteUInt32(byte[] data, int offset, int value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset, sizeof(uint)), (uint)value);

    private static void WriteString(byte[] data, int offset, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        bytes.CopyTo(data.AsSpan(offset));
    }

    [Fact]
    public void ThemeProjectRoundTripsThroughJson()
    {
        var path = Path.GetTempFileName();
        var project = new ThemeProject
        {
            Name = "Prueba",
            Background = "#FF000000",
            BackgroundImagePath = "fondo.png",
            BackgroundVideoPath = "fondo.mp4",
            Rotate180 = true,
            Elements =
            [
               new ThemeElement
               {
                   Kind = ThemeElementKind.Text,
                   Text = "CPU {CPU_TEMP}",
                   X = 10,
                   Y = 20,
                   FontSize = 64,
                   Color = "#FFFFFFFF"
               },
                new ThemeElement
                {
                    Kind = ThemeElementKind.Metric,
                    Metric = ThemeMetric.DiskTemperature,
                    Label = "NVMe",
                    X = 10,
                    Y = 20,
                    Width = 120,
                    Height = 72,
                    FontSize = 64,
                    Color = "#FFFFFFFF"
                }
            ]
        };

        try
        {
            ThemeProjectStore.Save(path, project);
            var loaded = ThemeProjectStore.Load(path);

            Assert.Equal(project.Name, loaded.Name);
            Assert.Equal(project.Background, loaded.Background);
            Assert.Equal(project.BackgroundImagePath, loaded.BackgroundImagePath);
            Assert.Equal(project.BackgroundVideoPath, loaded.BackgroundVideoPath);
            Assert.Equal(project.Rotate180, loaded.Rotate180);
            Assert.Equal(2, loaded.Elements.Count);
            Assert.Equal(project.Elements[0].Text, loaded.Elements[0].Text);
            Assert.Equal(project.Elements[1].Metric, loaded.Elements[1].Metric);
            Assert.Equal(project.Elements[1].Label, loaded.Elements[1].Label);
            Assert.Equal(project.Elements[1].FontSize, loaded.Elements[1].FontSize);
            Assert.Equal(project.Elements[1].Width, loaded.Elements[1].Width);
        }
        finally
        {
            File.Delete(path);
        }
    }
}