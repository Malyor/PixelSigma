using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace PixelSigma;

internal sealed record MetricOption(ThemeMetric Metric, string Label);
internal sealed record ColorPreset(string Label, string Value);

public partial class MainWindow : Window
{
    private static readonly int[] FpsTestRates = [8, 10, 12, 15, 18, 20, 24, 27, 30];
    private static readonly TimeSpan FpsTestStageDuration = TimeSpan.FromSeconds(6);

    private static readonly MetricOption[] MetricOptions =
    [
        new(ThemeMetric.CpuTemperature, "CPU · Temperatura"),
        new(ThemeMetric.CpuUsage, "CPU · Uso"),
        new(ThemeMetric.GpuTemperature, "GPU · Temperatura"),
        new(ThemeMetric.GpuUsage, "GPU · Uso"),
        new(ThemeMetric.CpuClock, "CPU · Frecuencia"),
        new(ThemeMetric.RamUsage, "RAM · Uso"),
        new(ThemeMetric.DiskTemperature, "SSD · Temperatura"),
        new(ThemeMetric.DiskSpaceUsed, "Disco · Espacio usado"),
        new(ThemeMetric.DiskActivity, "SSD · Actividad"),
        new(ThemeMetric.ScreenFps, "Pantalla · FPS USB")
    ];

    private static readonly ColorPreset[] ColorPresets =
    [
        new("Turquesa", "#FF55D6BE"),
        new("Azul", "#FF57B9FF"),
        new("Violeta", "#FFB38BFA"),
        new("Naranja", "#FFFFA45B"),
        new("Rojo", "#FFFF657A"),
        new("Verde", "#FF83E377"),
        new("Ámbar", "#FFFFD166"),
        new("Blanco", "#FFFFFFFF")
    ];

    private readonly Sigma620Usb _usb = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly Queue<long> _screenFrameSendTimestamps = new();
    private readonly DispatcherTimer _sensorTimer;
    private readonly DispatcherTimer _rgbBorderTimer;
    private readonly DispatcherTimer _statePersistenceTimer;
    private readonly Forms.ContextMenuStrip _trayContextMenu;
    private readonly System.Drawing.Icon _trayIconImage;
    private readonly Forms.NotifyIcon _trayIcon;
    private readonly Dictionary<Guid, Border> _elementControls = [];
    private PersistentAppState _persistentState = new();
    private ThemeProject _project = ThemeProject.CreateDefault();
    private SensorSnapshot _snapshot = SensorSnapshot.Empty;
    private SensorService? _sensorService;
    private ThemeElement? _selectedElement;
    private Border? _selectedControl;
    private VideoFrameDecoder? _videoDecoder;
    private VideoAlignmentWindow? _videoAlignmentWindow;
    private CancellationTokenSource? _videoCancellation;
    private Task? _videoPlaybackTask;
    private CancellationTokenSource? _fpsTestCancellation;
    private Task? _fpsTestTask;
    private BitmapSource? _videoFrame;
    private bool _dragging;
    private bool _rebuildingCanvas;
    private bool _updatingBackgroundControls;
    private bool _suppressAutoSendChange;
    private bool _isClosing;
    private bool _updatingMetricToggles;
    private bool _isRestoringPersistentState = true;
    private bool _isUpdatingTextStyleControls;
    private bool _updatingColorIntensity;
    private bool _allowApplicationExit;
    private bool _isWindowsSessionEnding;
    private bool _statePersistenceEnabled = true;
    private double _rgbBorderPhase;
    private float? _screenFramesPerSecond;
    private long _latestScreenFrameTimestamp;
    private long _lastRgbBorderTimestamp;
    private string? _lastPersistedStateJson;
    private Exception? _persistentStateLoadError;
    private Point _dragStart;
    private double _elementStartX;
    private double _elementStartY;
    private string? _startupScreenError;
    private string? _videoEditorSourcePath;
    private string _colorIntensityBaseColor = "#FF55D6BE";
    private int _screenWidth = ThemeRenderer.Width;
    private int _screenHeight = ThemeRenderer.Height;
    private readonly bool _startMinimizedToTray = Environment.GetCommandLineArgs()
        .Any(argument => string.Equals(argument, "--start-tray", StringComparison.OrdinalIgnoreCase));

    public MainWindow()
    {
        LoadPersistentState();
        InitializeScreenBeforeUi();
        InitializeComponent();

        RestoreWindowBounds();
        RestorePersistentControls();

        _sensorTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _sensorTimer.Tick += SensorTimer_Tick;
        _rgbBorderTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(80)
        };
        _rgbBorderTimer.Tick += RgbBorderTimer_Tick;
        _statePersistenceTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        _statePersistenceTimer.Tick += StatePersistenceTimer_Tick;

        _trayContextMenu = new Forms.ContextMenuStrip();
        var showMenuItem = new Forms.ToolStripMenuItem("Mostrar PixelSigma");
        showMenuItem.Click += (_, _) => RestoreWindowFromTray();
        var exitMenuItem = new Forms.ToolStripMenuItem("Salir");
        exitMenuItem.Click += (_, _) =>
        {
            _allowApplicationExit = true;
            Close();
        };
        _trayContextMenu.Items.Add(showMenuItem);
        _trayContextMenu.Items.Add(new Forms.ToolStripSeparator());
        _trayContextMenu.Items.Add(exitMenuItem);
        _trayIconImage = LoadTrayIcon();
        _trayIcon = new Forms.NotifyIcon
        {
            Icon = _trayIconImage,
            Text = "PixelSigma",
            ContextMenuStrip = _trayContextMenu,
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => RestoreWindowFromTray();
        SystemEvents.SessionEnding += SystemEvents_SessionEnding;

        MetricSelector.ItemsSource = MetricOptions.Select(option => option.Label).ToArray();
        MetricSelector.SelectedIndex = 0;
        SelectedMetricBox.ItemsSource = MetricOptions.Select(option => option.Label).ToArray();
        SelectedMetricBox.SelectedIndex = 0;
        FontFamilyBox.ItemsSource = Fonts.SystemFontFamilies
            .Select(fontFamily => fontFamily.Source)
            .Where(source => !string.IsNullOrWhiteSpace(source))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(source => source, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        FontFamilyBox.SelectedIndex = 0;
        ColorPresetBox.ItemsSource = ColorPresets.Select(preset => preset.Label).ToArray();
        ColorPresetBox.SelectedIndex = 0;
        BuildMetricToggles();

        DeviceStatusText.Text = $"PANTALLA · {_screenWidth} × {_screenHeight}";
        ResolutionText.Text = $"{_screenWidth} × {_screenHeight}";
        ThemeCanvas.Width = _screenWidth;
        ThemeCanvas.Height = _screenHeight;
        ThemePreviewImage.Width = _screenWidth;
        ThemePreviewImage.Height = _screenHeight;
        RebuildCanvas();
        UpdateVideoEditorValues();
        _isRestoringPersistentState = false;
    }

    private void LoadPersistentState()
    {
        try
        {
            _persistentState = AppStateStore.Load();
            if (_persistentState.Project is null ||
                _persistentState.Project.Elements is null)
            {
                throw new InvalidDataException("El estado guardado no contiene una escena válida.");
            }

            _project = _persistentState.Project;
        }
        catch (Exception ex)
        {
            _persistentState = new PersistentAppState();
            _project = _persistentState.Project;
            _persistentStateLoadError = ex;
            _statePersistenceEnabled = false;
        }
    }

    private void RestoreWindowBounds()
    {
        var workArea = SystemParameters.WorkArea;
        var maximumWidth = Math.Max(MinWidth, workArea.Width);
        var maximumHeight = Math.Max(MinHeight, workArea.Height);
        Width = Math.Clamp(
            double.IsFinite(_persistentState.WindowWidth)
                ? _persistentState.WindowWidth
                : 1480,
            MinWidth,
            maximumWidth);
        Height = Math.Clamp(
            double.IsFinite(_persistentState.WindowHeight)
                ? _persistentState.WindowHeight
                : 920,
            MinHeight,
            maximumHeight);

        if (_persistentState.WindowLeft is double left &&
            _persistentState.WindowTop is double top &&
            double.IsFinite(left) &&
            double.IsFinite(top) &&
            left + Width >= workArea.Left + 64 &&
            left <= workArea.Right - 64 &&
            top + Height >= workArea.Top + 64 &&
            top <= workArea.Bottom - 64)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = left;
            Top = top;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        WindowState = _persistentState.WindowMaximized
            ? WindowState.Maximized
            : WindowState.Normal;
    }

    private void RestorePersistentControls()
    {
        _suppressAutoSendChange = true;
        AutoSendCheckBox.IsChecked = _persistentState.AutoSendEnabled;
        StartWithWindowsCheckBox.IsChecked = _persistentState.StartWithWindows;
        EditorTabControl.SelectedIndex = Math.Clamp(
            _persistentState.SelectedTabIndex,
            0,
            EditorTabControl.Items.Count - 1);
        VideoFrameRateBox.SelectedIndex =
            _persistentState.VideoFrameRate == VideoFrameDecoder.ExperimentalFramesPerSecond
                ? 1
                : 0;
        VideoRotationBox.SelectedIndex = Math.Clamp(
            _persistentState.VideoRotationIndex,
            0,
            VideoRotationBox.Items.Count - 1);
        VideoBrightnessSlider.Value = Math.Clamp(
            _persistentState.VideoBrightness,
            VideoBrightnessSlider.Minimum,
            VideoBrightnessSlider.Maximum);
        VideoContrastSlider.Value = Math.Clamp(
            _persistentState.VideoContrast,
            VideoContrastSlider.Minimum,
            VideoContrastSlider.Maximum);
        VideoSaturationSlider.Value = Math.Clamp(
            _persistentState.VideoSaturation,
            VideoSaturationSlider.Minimum,
            VideoSaturationSlider.Maximum);
        VideoEditorSourceBox.Text = _persistentState.VideoEditorSourcePath;
        _videoEditorSourcePath = string.IsNullOrWhiteSpace(_persistentState.VideoEditorSourcePath)
            ? null
            : _persistentState.VideoEditorSourcePath;
        _suppressAutoSendChange = false;
    }

    private PersistentAppState CapturePersistentState()
    {
        var bounds = WindowState == WindowState.Maximized
            ? RestoreBounds
            : new Rect(Left, Top, ActualWidth, ActualHeight);
        var width = double.IsFinite(bounds.Width) && bounds.Width > 0
            ? bounds.Width
            : Width;
        var height = double.IsFinite(bounds.Height) && bounds.Height > 0
            ? bounds.Height
            : Height;
        var frameRate = VideoFrameRateBox.SelectedItem is ComboBoxItem { Tag: "30" }
            ? VideoFrameDecoder.ExperimentalFramesPerSecond
            : VideoFrameDecoder.FramesPerSecond;

        return new PersistentAppState
        {
            Project = _project,
            AutoSendEnabled = AutoSendCheckBox.IsChecked == true,
            StartWithWindows = StartWithWindowsCheckBox.IsChecked == true,
            SelectedTabIndex = EditorTabControl.SelectedIndex,
            VideoFrameRate = frameRate,
            VideoRotationIndex = VideoRotationBox.SelectedIndex,
            VideoBrightness = VideoBrightnessSlider.Value,
            VideoContrast = VideoContrastSlider.Value,
            VideoSaturation = VideoSaturationSlider.Value,
            VideoEditorSourcePath = VideoEditorSourceBox.Text,
            WindowWidth = width,
            WindowHeight = height,
            WindowLeft = double.IsFinite(bounds.Left) ? bounds.Left : null,
            WindowTop = double.IsFinite(bounds.Top) ? bounds.Top : null,
            WindowMaximized = WindowState == WindowState.Maximized
        };
    }

    private void StatePersistenceTimer_Tick(object? sender, EventArgs e) =>
        PersistStateIfChanged();

    private void PersistStateIfChanged()
    {
        if (!_statePersistenceEnabled)
        {
            return;
        }

        try
        {
            var state = CapturePersistentState();
            var serializedState = AppStateStore.Serialize(state);
            if (string.Equals(
                    serializedState,
                    _lastPersistedStateJson,
                    StringComparison.Ordinal))
            {
                return;
            }

            AppStateStore.Save(state);
            _persistentState = state;
            _lastPersistedStateJson = serializedState;
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Error guardando cambios: {ex.Message}";
            if (_trayIcon.Visible)
            {
                _trayIcon.ShowBalloonTip(
                    3000,
                    "PixelSigma",
                    "No se pudieron guardar los cambios. Revisa el estado de la aplicación.",
                    Forms.ToolTipIcon.Error);
            }
        }
    }

    private void InitializeWindowsStartup()
    {
        try
        {
            if (WindowsStartupRegistration.IsEnabled())
            {
                _persistentState.StartWithWindows = true;
                _isRestoringPersistentState = true;
                StartWithWindowsCheckBox.IsChecked = true;
                _isRestoringPersistentState = false;
                return;
            }

            if (!_persistentState.StartWithWindows)
            {
                WindowsStartupRegistration.SetEnabled(false);
                return;
            }

            var answer = MessageBox.Show(
                this,
                "¿Quieres que PixelSigma se inicie automáticamente con Windows? " +
                "Esto agrega una entrada de inicio para tu usuario.",
                "Inicio con Windows",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (answer == MessageBoxResult.Yes)
            {
                WindowsStartupRegistration.SetEnabled(true);
                StatusText.Text = "PixelSigma se iniciará con Windows.";
            }
            else
            {
                WindowsStartupRegistration.SetEnabled(false);
                _persistentState.StartWithWindows = false;
                _isRestoringPersistentState = true;
                StartWithWindowsCheckBox.IsChecked = false;
                _isRestoringPersistentState = false;
                PersistStateIfChanged();
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = $"No se pudo configurar el inicio de Windows: {ex.Message}";
            StartWithWindowsCheckBox.IsEnabled = false;
        }
    }

    private void RestoreWindowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
    }

    private static System.Drawing.Icon LoadTrayIcon()
    {
        var resource = Application.GetResourceStream(
            new Uri("pack://application:,,,/Assets/PixelSigmaLogo.ico", UriKind.Absolute))
            ?? throw new InvalidOperationException("No se encontró el icono de PixelSigma.");
        using var stream = resource.Stream;
        using var icon = new System.Drawing.Icon(stream);
        return (System.Drawing.Icon)icon.Clone();
    }

    private void BuildMetricToggles()
    {
        _updatingMetricToggles = true;
        foreach (var option in MetricOptions)
        {
            var checkBox = new CheckBox
            {
                Content = option.Label,
                Tag = option.Metric,
                IsChecked = _project.Elements.Any(
                    element => element.Kind == ThemeElementKind.Metric &&
                               element.Metric == option.Metric),
                Foreground = (Brush)FindResource("MutedBrush"),
                Margin = new Thickness(0, 2, 0, 6),
                ToolTip = option.Metric == ThemeMetric.ScreenFps
                    ? "Tasa real de envíos USB completados; no es la frecuencia interna del panel."
                    : null
            };
            checkBox.Checked += MetricToggleCheckBox_Changed;
            checkBox.Unchecked += MetricToggleCheckBox_Changed;
            MetricTogglesPanel.Children.Add(checkBox);
        }

        _updatingMetricToggles = false;
    }

    private void MetricToggleCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_updatingMetricToggles ||
            sender is not CheckBox checkBox ||
            checkBox.Tag is not ThemeMetric metric)
        {
            return;
        }

        var matchingMetrics = _project.Elements
            .Where(element =>
                element.Kind == ThemeElementKind.Metric &&
                element.Metric == metric)
            .ToArray();
        if (checkBox.IsChecked == true)
        {
            if (matchingMetrics.Length == 0)
            {
                AddElement(CreateMetricElement(metric));
            }
        }
        else if (matchingMetrics.Length > 0)
        {
            if (_selectedElement is not null &&
                matchingMetrics.Contains(_selectedElement))
            {
                _selectedElement = null;
                _selectedControl = null;
            }

            foreach (var element in matchingMetrics)
            {
                _project.Elements.Remove(element);
            }

            RebuildCanvas();
            SendIfAutomatic();
            StatusText.Text = $"{ThemeRenderer.GetMetricLabel(metric)} oculto.";
        }

        SynchronizeMetricToggles();
    }

    private void SynchronizeMetricToggles()
    {
        _updatingMetricToggles = true;
        foreach (var checkBox in MetricTogglesPanel.Children.OfType<CheckBox>())
        {
            if (checkBox.Tag is not ThemeMetric metric)
            {
                continue;
            }

            checkBox.IsChecked = _project.Elements.Any(
                element => element.Kind == ThemeElementKind.Metric &&
                           element.Metric == metric);
        }

        _updatingMetricToggles = false;
    }

    private ThemeElement CreateMetricElement(ThemeMetric metric)
    {
        var defaultElement = ThemeProject.CreateDefault().Elements
            .FirstOrDefault(element => element.Metric == metric);
        var compact = metric is ThemeMetric.DiskActivity or ThemeMetric.ScreenFps;
        var compactX = metric == ThemeMetric.DiskActivity
            ? Math.Min(128, Math.Max(8, _screenWidth - 116))
            : 8;

        return new ThemeElement
        {
            Kind = ThemeElementKind.Metric,
            Metric = metric,
            X = defaultElement?.X ?? compactX,
            Y = defaultElement?.Y ?? (_screenHeight - 22),
            Width = compact
                ? Math.Min(108, _screenWidth - compactX)
                : Math.Min(104, _screenWidth),
            Height = compact ? 18 : 68,
            FontSize = compact ? 16 : 24,
            Color = "#FF55D6BE",
            FontFamily = "Segoe UI",
            TextBackgroundVisible = compact ? false : null,
            Compact = compact
        };
    }

    private TextBackgroundShape GetSelectedTextBackgroundShape() =>
        (TextBackgroundShape)TextBackgroundShapeBox.SelectedIndex;

    private void InitializeScreenBeforeUi()
    {
        try
        {
            _usb.Open();
            _screenWidth = _usb.Width;
            _screenHeight = _usb.Height;

            if (!_persistentState.AutoSendEnabled)
            {
                return;
            }

            var bitmap = ThemeRenderer.Render(
                _project,
                SensorSnapshot.Empty,
                _screenWidth,
                _screenHeight);
            var jpeg = ThemeRenderer.EncodeJpeg(bitmap);
            var rawFrame = ThemeRenderer.EncodeRawBgr24(bitmap);
            _usb.SendFrame(rawFrame, jpeg);
            RecordSuccessfulScreenFrame();
        }
        catch (Exception ex)
        {
            _startupScreenError = ex.Message;
        }
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (_persistentStateLoadError is not null)
        {
            StatusText.Text = "No se pudo restaurar el estado guardado.";
            MessageBox.Show(
                this,
                $"No se pudo cargar el estado guardado. No sobrescribiré ese archivo automáticamente.\n\n" +
                $"{_persistentStateLoadError.Message}",
                "Error al restaurar PixelSigma",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        else
        {
            InitializeWindowsStartup();
            _statePersistenceTimer.Start();
        }

        if (_startupScreenError is not null)
        {
            StatusText.Text = $"Error de pantalla: {_startupScreenError}";
        }

        try
        {
            _sensorService = new SensorService();
            await RefreshSensorsAsync();
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Error de sensores: {ex.Message}";
        }

        _sensorTimer.Start();
        if (!string.IsNullOrWhiteSpace(_project.BackgroundVideoPath))
        {
            StartVideoPlayback(_project.BackgroundVideoPath);
        }
        else if (AutoSendCheckBox.IsChecked == true)
        {
            await ApplyToScreenAsync();
        }

        if (_startMinimizedToTray)
        {
            Hide();
        }
    }

    private async void SensorTimer_Tick(object? sender, EventArgs e)
    {
        await RefreshSensorsAsync();

        if (AutoSendCheckBox.IsChecked == true && _videoDecoder is null)
        {
            await ApplyToScreenAsync();
        }
    }

    private void RgbBorderTimer_Tick(object? sender, EventArgs e)
    {
        if (!_project.RgbBorderEnabled || _isClosing)
        {
            _rgbBorderTimer.Stop();
            return;
        }

        var now = Stopwatch.GetTimestamp();
        if (_lastRgbBorderTimestamp != 0)
        {
            var elapsedSeconds = Stopwatch.GetElapsedTime(
                _lastRgbBorderTimestamp,
                now).TotalSeconds;
            _rgbBorderPhase = (_rgbBorderPhase + elapsedSeconds / 3) % 1;
        }

        _lastRgbBorderTimestamp = now;
        if (_videoDecoder is null)
        {
            RefreshThemePreview();
        }

        if (AutoSendCheckBox.IsChecked == true &&
            _videoDecoder is null &&
            _fpsTestCancellation is null &&
            _sendLock.CurrentCount > 0)
        {
            _ = ApplyToScreenAsync(updateStatus: false);
        }
    }

    private async void RefreshSensorsButton_Click(object sender, RoutedEventArgs e)
    {
        await RefreshSensorsAsync();
    }

    private async void ApplyButton_Click(object sender, RoutedEventArgs e)
    {
        await ApplyToScreenAsync();
    }

    private void RecordSuccessfulScreenFrame()
    {
        var now = Stopwatch.GetTimestamp();
        _screenFrameSendTimestamps.Enqueue(now);
        var windowTicks = (long)(Stopwatch.Frequency * 2);
        while (_screenFrameSendTimestamps.Count > 0 &&
               now - _screenFrameSendTimestamps.Peek() > windowTicks)
        {
            _screenFrameSendTimestamps.Dequeue();
        }

        _latestScreenFrameTimestamp = now;
        var elapsedSeconds = Stopwatch.GetElapsedTime(
            _screenFrameSendTimestamps.Peek(),
            now).TotalSeconds;
        _screenFramesPerSecond = _screenFrameSendTimestamps.Count < 2 ||
                                 elapsedSeconds <= 0
            ? null
            : (float)((_screenFrameSendTimestamps.Count - 1) / elapsedSeconds);
        _snapshot = _snapshot with
        {
            ScreenFps = GetCurrentScreenFramesPerSecond()
        };
    }

    private float? GetCurrentScreenFramesPerSecond()
    {
        if (_screenFrameSendTimestamps.Count < 2 ||
            _latestScreenFrameTimestamp == 0 ||
            Stopwatch.GetElapsedTime(_latestScreenFrameTimestamp).TotalSeconds > 2)
        {
            return null;
        }

        return _screenFramesPerSecond;
    }

    private async Task RefreshSensorsAsync()
    {
        if (_sensorService is null)
        {
            return;
        }

        try
        {
            _snapshot = (await Task.Run(_sensorService.Read)) with
            {
                ScreenFps = GetCurrentScreenFramesPerSecond()
            };
            CpuTempText.Text = _snapshot.CpuTemperature.HasValue
                ? Format(_snapshot.CpuTemperature, "F1", " °C")
                : "N/D";
            CpuTempText.ToolTip = _snapshot.CpuTemperatureSource;
            CpuUsageText.Text = Format(_snapshot.CpuUsage, "F0", "%");
            GpuTempText.Text = Format(_snapshot.GpuTemperature, "F1", " °C");
            GpuUsageText.Text = Format(_snapshot.GpuUsage, "F0", "%");
            RamUsageText.Text = Format(_snapshot.RamUsage, "F0", "%");
            DiskSpaceText.Text = Format(_snapshot.DiskSpaceUsed, "F0", "%");
            DiskTempText.Text = $"SSD {Format(_snapshot.DiskTemperature, "F1", " °C")}";
            DiskTitleText.Text = _snapshot.SystemDrive.ToUpperInvariant();
            SensorSourceText.Text =
                $"CPU temp: {_snapshot.CpuTemperatureSource} · reloj: {_snapshot.CpuClockSource}\n" +
                $"GPU: {_snapshot.GpuTemperatureSource} · " +
                $"SSD: {_snapshot.DiskTemperatureSource}";
            RefreshThemePreview();
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Error de sensores: {ex.Message}";
        }
    }

    private async Task ApplyToScreenAsync(bool updateStatus = true)
    {
        if (_fpsTestCancellation is not null)
        {
            if (updateStatus)
            {
                StatusText.Text = "La prueba FPS está en curso; espera a que termine o detenla.";
            }

            return;
        }

        await _sendLock.WaitAsync();

        try
        {
            if (!_usb.IsOpen)
            {
                _usb.Open();
            }

            var bitmap = ThemeRenderer.Render(
                _project,
                _snapshot,
                _usb.Width,
                _usb.Height,
                _videoFrame,
                rgbBorderPhase: _rgbBorderPhase);
            var jpeg = ThemeRenderer.EncodeJpeg(bitmap);
            var rawFrame = ThemeRenderer.EncodeRawBgr24(bitmap);
            await Task.Run(() => _usb.SendFrame(rawFrame, jpeg));
            RecordSuccessfulScreenFrame();

            if (updateStatus)
            {
                StatusText.Text =
                    $"Escena enviada · {_usb.Width} × {_usb.Height} · {DateTime.Now:T}";
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Error al enviar: {ex.Message}";
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private void AddTextButton_Click(object sender, RoutedEventArgs e)
    {
        if (!TryReadColor(ColorBox.Text, out var foregroundColor) ||
            !TryReadColor(TextBackgroundColorBox.Text, out var textBackgroundColor) ||
            FontFamilyBox.SelectedItem is not string fontFamily ||
            TextBackgroundShapeBox.SelectedIndex is < 0 or > 2)
        {
            StatusText.Text = "Revisa los colores, la fuente y la forma del fondo de texto.";
            return;
        }

        AddElement(new ThemeElement
        {
            Kind = ThemeElementKind.Text,
            Text = TextInputBox.Text,
            FontSize = FontSizeSlider.Value,
            Color = foregroundColor,
            FontFamily = fontFamily,
            IsBold = BoldCheckBox.IsChecked == true,
            IsItalic = ItalicCheckBox.IsChecked == true,
            TextBackgroundVisible = TextBackgroundVisibleCheckBox.IsChecked == true,
            TextBackgroundColor = textBackgroundColor,
            TextBackgroundShape = GetSelectedTextBackgroundShape(),
            X = 8,
            Y = 8,
            Width = Math.Min(180, _screenWidth),
            Height = 58
        });
    }

    private void AddMetricButton_Click(object sender, RoutedEventArgs e)
    {
        if (MetricSelector.SelectedIndex < 0)
        {
            StatusText.Text = "Elige primero un dato para añadir.";
            return;
        }

        var metric = MetricOptions[MetricSelector.SelectedIndex].Metric;
        AddElement(CreateMetricElement(metric));
    }

    private void AddImageButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "Imágenes|*.png;*.jpg;*.jpeg;*.bmp;*.gif"
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        AddElement(new ThemeElement
        {
            Kind = ThemeElementKind.Image,
            ImagePath = dialog.FileName,
            X = 8,
            Y = 8,
            Width = Math.Max(40, _screenWidth / 2),
            Height = Math.Max(40, _screenHeight / 3)
        });
    }

    private void BackgroundImageButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "Imágenes|*.png;*.jpg;*.jpeg;*.bmp;*.gif"
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        _videoAlignmentWindow?.Close();
        StopVideoPlayback(refreshPreview: false);
        _project.BackgroundImagePath = dialog.FileName;
        _project.BackgroundVideoPath = "";
        _project.BackgroundVisible = true;
        BackgroundVisibleCheckBox.IsChecked = true;
        ResetBackgroundBounds();
        PreviewMediaText.Text = $"FONDO · {Path.GetFileName(dialog.FileName)}";
        RefreshThemePreview();
        RebuildCanvas();
        SendIfAutomatic();
    }

    private void BackgroundVideoButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "Videos|*.mp4;*.mov;*.mkv;*.avi;*.wmv;*.webm",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos)
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        _videoEditorSourcePath = dialog.FileName;
        VideoEditorSourceBox.Text = dialog.FileName;
        SetBackgroundVideo(dialog.FileName);
    }

    private void ChooseVideoSourceButton_Click(object sender, RoutedEventArgs e)
    {
        var videosDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        var dialog = new OpenFileDialog
        {
            Filter = "Videos|*.mp4;*.mov;*.mkv;*.avi;*.wmv;*.webm",
            InitialDirectory = Directory.Exists(videosDirectory)
                ? videosDirectory
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        _videoEditorSourcePath = dialog.FileName;
        VideoEditorSourceBox.Text = dialog.FileName;
        StatusText.Text = $"Video listo para editar: {Path.GetFileName(dialog.FileName)}";
        SetBackgroundVideo(dialog.FileName);
        OpenVideoAlignmentForCurrentVideo();
    }

    private void UseSavedVideoButton_Click(object sender, RoutedEventArgs e)
    {
        var editedVideosDirectory = GetEditedVideosDirectory();
        if (!Directory.Exists(editedVideosDirectory))
        {
            StatusText.Text = "Todavía no hay videos editados en Videos\\Sigma620.";
            return;
        }

        var dialog = new OpenFileDialog
        {
            Filter = "Videos editados|*.mp4",
            InitialDirectory = editedVideosDirectory
        };

        if (dialog.ShowDialog() == true)
        {
            _videoEditorSourcePath = dialog.FileName;
            VideoEditorSourceBox.Text = dialog.FileName;
            SetBackgroundVideo(dialog.FileName);
        }
    }

    private async void ExportEditedVideoButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_videoEditorSourcePath) ||
            !File.Exists(_videoEditorSourcePath))
        {
            StatusText.Text = "Elige primero un video de origen.";
            return;
        }

        var editedVideosDirectory = GetEditedVideosDirectory();
        Directory.CreateDirectory(editedVideosDirectory);
        var dialog = new SaveFileDialog
        {
            Filter = "Video MP4|*.mp4",
            DefaultExt = ".mp4",
            AddExtension = true,
            OverwritePrompt = true,
            InitialDirectory = editedVideosDirectory,
            FileName = $"{Path.GetFileNameWithoutExtension(_videoEditorSourcePath)}_editado.mp4"
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        ExportEditedVideoButton.IsEnabled = false;
        VideoFrameRateBox.IsEnabled = false;
        StatusText.Text = "Exportando video editado a la carpeta Videos\\Sigma620…";
        try
        {
            var framesPerSecond = SelectedVideoFrameRate;
            await VideoEditor.ExportAsync(
                _videoEditorSourcePath,
                dialog.FileName,
                _screenWidth,
                _screenHeight,
                VideoRotationBox.SelectedIndex switch
                {
                    1 => 90,
                    2 => 180,
                    3 => 270,
                    _ => 0
                },
                VideoBrightnessSlider.Value,
                VideoContrastSlider.Value,
                VideoSaturationSlider.Value,
                framesPerSecond);
            SetBackgroundVideo(dialog.FileName);
            StatusText.Text =
                $"Video guardado a {framesPerSecond} FPS y aplicado: {dialog.FileName}";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Error al exportar video: {ex.Message}";
        }
        finally
        {
            ExportEditedVideoButton.IsEnabled = true;
            VideoFrameRateBox.IsEnabled = true;
        }
    }

    private void VideoFrameRateBox_SelectionChanged(
        object sender,
        SelectionChangedEventArgs e)
    {
        if (!IsLoaded)
        {
            return;
        }

        var framesPerSecond = SelectedVideoFrameRate;
        var videoPath = _project.BackgroundVideoPath;
        if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
        {
            return;
        }

        var reopenAlignmentWindow = _videoAlignmentWindow is not null;
        _videoAlignmentWindow?.Close();
        PreviewMediaText.Text =
            $"VIDEO EN BUCLE · {Path.GetFileName(videoPath)} · {FormatVideoFrameRate(framesPerSecond)}";
        StartVideoPlayback(videoPath);
        if (reopenAlignmentWindow)
        {
            OpenVideoAlignmentForCurrentVideo();
        }
    }

    private int SelectedVideoFrameRate =>
        VideoFrameRateBox.SelectedItem is ComboBoxItem { Tag: "18" }
            ? VideoFrameDecoder.FramesPerSecond
            : VideoFrameRateBox.SelectedItem is ComboBoxItem { Tag: "30" }
                ? VideoFrameDecoder.ExperimentalFramesPerSecond
                : throw new InvalidOperationException("Selecciona una velocidad de video válida.");

    private static string FormatVideoFrameRate(int framesPerSecond) =>
        framesPerSecond == VideoFrameDecoder.ExperimentalFramesPerSecond
            ? "30 FPS · experimental"
            : $"{framesPerSecond} FPS";

    private async void FpsTestButton_Click(object sender, RoutedEventArgs e)
    {
        if (_fpsTestCancellation is not null)
        {
            _fpsTestCancellation.Cancel();
            FpsTestButton.IsEnabled = false;
            StatusText.Text = "Deteniendo la prueba FPS…";
            return;
        }

        var cancellation = new CancellationTokenSource();
        _fpsTestCancellation = cancellation;
        var wasAutoSendEnabled = AutoSendCheckBox.IsChecked == true;
        _suppressAutoSendChange = true;
        AutoSendCheckBox.IsChecked = false;
        _suppressAutoSendChange = false;
        FpsTestButton.Content = "Detener prueba FPS";
        StatusText.Text =
            "Prueba de pantalla: 8 → 10 → 12 → 15 → 18 → 20 → 24 → 27 → 30 FPS. Puedes detenerla en cualquier momento.";
        FpsTestResultText.Text = "Midiendo envíos USB; la escena se restaurará al finalizar.";

        var testTask = RunFpsTestAsync(cancellation.Token);
        _fpsTestTask = testTask;
        try
        {
            await testTask;
        }
        finally
        {
            if (ReferenceEquals(_fpsTestCancellation, cancellation))
            {
                _fpsTestCancellation = null;
            }

            _fpsTestTask = null;
            cancellation.Dispose();
            FpsTestButton.Content = "Probar FPS de pantalla";
            FpsTestButton.IsEnabled = true;

            _suppressAutoSendChange = true;
            AutoSendCheckBox.IsChecked = wasAutoSendEnabled;
            _suppressAutoSendChange = false;

            if (!_isClosing)
            {
                await ApplyToScreenAsync(updateStatus: false);
            }
        }
    }

    private async Task RunFpsTestAsync(CancellationToken cancellationToken)
    {
        var results = new List<string>();
        var highestSustainedTarget = 0;
        try
        {
            await _sendLock.WaitAsync(cancellationToken);
            try
            {
                if (!_usb.IsOpen)
                {
                    await Task.Run(() => _usb.Open(), cancellationToken);
                }
            }
            finally
            {
                _sendLock.Release();
            }

            var frameNumber = 0;
            foreach (var targetFps in FpsTestRates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var stageTimer = Stopwatch.StartNew();
                var sentFrames = 0;
                var totalSendTime = TimeSpan.Zero;
                var totalFramingTime = TimeSpan.Zero;
                var totalTransferTime = TimeSpan.Zero;
                var totalAcknowledgementTime = TimeSpan.Zero;
                var totalTransferCount = 0;
                var frameInterval = TimeSpan.FromSeconds(1d / targetFps);

                while (stageTimer.Elapsed < FpsTestStageDuration)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var frameTimer = Stopwatch.StartNew();
                    var bitmap = RenderFpsTestFrame(targetFps, frameNumber++);
                    var rawFrame = ThemeRenderer.EncodeRawBgr24(bitmap);
                    var jpeg = ThemeRenderer.EncodeJpeg(bitmap);

                    await _sendLock.WaitAsync(cancellationToken);
                    try
                    {
                        var sendTime = await Task.Run(
                            () =>
                            {
                                var sendTimer = Stopwatch.StartNew();
                                _usb.SendFrame(rawFrame, jpeg);
                                return sendTimer.Elapsed;
                            },
                            cancellationToken);
                        totalSendTime += sendTime;
                        RecordSuccessfulScreenFrame();
                        if (_usb.LastWchFrameSendTimings is { } timings)
                        {
                            totalFramingTime += timings.Framing;
                            totalTransferTime += timings.Transfers;
                            totalAcknowledgementTime += timings.Acknowledgement;
                            totalTransferCount += timings.TransferCount;
                        }

                        sentFrames++;
                    }
                    finally
                    {
                        _sendLock.Release();
                    }

                    var remaining = frameInterval - frameTimer.Elapsed;
                    if (remaining > TimeSpan.Zero)
                    {
                        await Task.Delay(remaining, cancellationToken);
                    }
                }

                var actualFps = sentFrames / stageTimer.Elapsed.TotalSeconds;
                var averageSendMilliseconds = sentFrames == 0
                    ? 0
                    : totalSendTime.TotalMilliseconds / sentFrames;
                var averageFramingMilliseconds = sentFrames == 0
                    ? 0
                    : totalFramingTime.TotalMilliseconds / sentFrames;
                var averageTransferMilliseconds = sentFrames == 0
                    ? 0
                    : totalTransferTime.TotalMilliseconds / sentFrames;
                var averageAcknowledgementMilliseconds = sentFrames == 0
                    ? 0
                    : totalAcknowledgementTime.TotalMilliseconds / sentFrames;
                var averageTransferCount = sentFrames == 0
                    ? 0
                    : (double)totalTransferCount / sentFrames;
                results.Add($"{targetFps}→{actualFps:0.0}");
                var transferDetails = totalTransferCount == 0
                    ? string.Empty
                    : $" (paquetes {averageFramingMilliseconds:0.0} ms · " +
                      $"escritura {averageTransferMilliseconds:0.0} ms · " +
                      $"respuesta {averageAcknowledgementMilliseconds:0.0} ms · " +
                      $"{averageTransferCount:0} transferencias/cuadro)";
                StatusText.Text =
                    $"Prueba FPS · objetivo {targetFps}: {actualFps:0.0} FPS enviados; " +
                    $"USB {averageSendMilliseconds:0.0} ms/cuadro{transferDetails}.";
                FpsTestResultText.Text =
                    $"Parcial · {string.Join(" · ", results)} FPS enviados. " +
                    $"USB promedio {averageSendMilliseconds:0.0} ms/cuadro{transferDetails}.";

                if (actualFps >= targetFps * 0.8)
                {
                    highestSustainedTarget = targetFps;
                }
            }

            var summary =
                $"Prueba hasta 30 FPS terminada. Envíos: {string.Join(" · ", results)}. " +
                $"Máximo objetivo sostenido: {highestSustainedTarget} FPS.";
            StatusText.Text = summary;
            FpsTestResultText.Text = summary;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            var summary = $"Prueba FPS detenida: {string.Join(" · ", results)}.";
            StatusText.Text = summary;
            FpsTestResultText.Text = summary;
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Prueba FPS detenida por error: {ex.Message}";
            FpsTestResultText.Text = $"Error en la prueba: {ex.Message}";
        }
    }

    private BitmapSource RenderFpsTestFrame(int targetFps, int frameNumber)
    {
        var project = new ThemeProject
        {
            Background = "#FF101419",
            Rotate180 = Rotate180CheckBox.IsChecked == true,
            Elements =
            [
                new ThemeElement
                {
                    Kind = ThemeElementKind.Text,
                    Text = "PRUEBA USB",
                    X = 12,
                    Y = 28,
                    FontSize = 26,
                    Color = "#FFFFFFFF"
                },
                new ThemeElement
                {
                    Kind = ThemeElementKind.Text,
                    Text = $"{targetFps} FPS",
                    X = 12,
                    Y = 88,
                    FontSize = 48,
                    Color = "#FF55D6BE"
                },
                new ThemeElement
                {
                    Kind = ThemeElementKind.Text,
                    Text = $"CUADRO\n{frameNumber:0000}",
                    X = 12,
                    Y = 160,
                    FontSize = 32,
                    Color = "#FFFFFFFF"
                }
            ]
        };

        return ThemeRenderer.Render(
            project,
            SensorSnapshot.Empty,
            _usb.Width,
            _usb.Height);
    }

    private static string GetEditedVideosDirectory() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            "Sigma620");

    private void SetBackgroundVideo(string path)
    {
        StopVideoPlayback(refreshPreview: false);
        _project.BackgroundVideoPath = path;
        _project.BackgroundImagePath = "";
        _project.BackgroundVisible = true;
        BackgroundVisibleCheckBox.IsChecked = true;
        ResetBackgroundBounds();
        PreviewMediaText.Text =
            $"VIDEO EN BUCLE · {Path.GetFileName(path)} · {FormatVideoFrameRate(SelectedVideoFrameRate)}";
        RebuildCanvas();
        StartVideoPlayback(path);
    }

    private void OpenVideoAlignmentButton_Click(object sender, RoutedEventArgs e)
    {
        OpenVideoAlignmentForCurrentVideo();
    }

    private void OpenVideoAlignmentForCurrentVideo()
    {
        var videoPath = !string.IsNullOrWhiteSpace(_videoEditorSourcePath) &&
                        File.Exists(_videoEditorSourcePath)
            ? _videoEditorSourcePath
            : _project.BackgroundVideoPath;
        if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
        {
            StatusText.Text = "Elige un video para abrir la vista de encuadre.";
            return;
        }

        if (_videoAlignmentWindow is not null)
        {
            _videoAlignmentWindow.Activate();
            return;
        }

        if (!string.Equals(
                _project.BackgroundVideoPath,
                videoPath,
                StringComparison.OrdinalIgnoreCase))
        {
            SetBackgroundVideo(videoPath);
        }

        var initialBounds = ThemeRenderer.ResolveBackgroundRect(
            _project,
            _screenWidth,
            _screenHeight);
        try
        {
            var window = new VideoAlignmentWindow(
                _screenWidth,
                _screenHeight,
                videoPath,
                SelectedVideoFrameRate,
                initialBounds,
                ApplyVideoAlignmentBounds)
            {
                Owner = this
            };
            _videoAlignmentWindow = window;
            window.Closed += (_, _) => _videoAlignmentWindow = null;
            window.Show();
        }
        catch (Exception ex)
        {
            StatusText.Text =
                $"No se pudo abrir el video para encuadrarlo: {ex.GetType().Name}: {ex.Message}";
        }
    }

    private void ApplyVideoAlignmentBounds(Rect bounds)
    {
        _project.BackgroundX = bounds.X;
        _project.BackgroundY = bounds.Y;
        _project.BackgroundWidth = bounds.Width;
        _project.BackgroundHeight = bounds.Height;

        if (_selectedElement?.Kind == ThemeElementKind.BackgroundVideo)
        {
            _selectedElement.X = bounds.X;
            _selectedElement.Y = bounds.Y;
            _selectedElement.Width = bounds.Width;
            _selectedElement.Height = bounds.Height;
            PositionXBox.Text = FormatNumber(bounds.X);
            PositionYBox.Text = FormatNumber(bounds.Y);
            WidthBox.Text = FormatNumber(bounds.Width);
            HeightBox.Text = FormatNumber(bounds.Height);
            UpdateElementControl(_selectedElement);
        }

        RefreshThemePreview();
        SendIfAutomatic();
    }

    private void ClearBackgroundButton_Click(object sender, RoutedEventArgs e)
    {
        _videoAlignmentWindow?.Close();
        StopVideoPlayback(refreshPreview: false);
        _project.BackgroundImagePath = "";
        _project.BackgroundVideoPath = "";
        ResetBackgroundBounds();
        PreviewMediaText.Text = "Fondo de color · arrastra las capas para ubicarlas";
        RefreshThemePreview();
        RebuildCanvas();
        SendIfAutomatic();
    }

    private void BackgroundAppearance_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _updatingBackgroundControls)
        {
            return;
        }

        _project.BackgroundVisible = BackgroundVisibleCheckBox.IsChecked == true;
        RefreshThemePreview();
        SendIfAutomatic();
    }

    private void RgbBorderCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _updatingBackgroundControls)
        {
            return;
        }

        _project.RgbBorderEnabled = RgbBorderCheckBox.IsChecked == true;
        _rgbBorderPhase = 0;
        _lastRgbBorderTimestamp = 0;
        UpdateRgbBorderTimer();
        RefreshThemePreview();
        SendIfAutomatic();
    }

    private void UpdateRgbBorderTimer()
    {
        if (_project.RgbBorderEnabled && !_isClosing)
        {
            _rgbBorderTimer.Start();
        }
        else
        {
            _rgbBorderTimer.Stop();
            _lastRgbBorderTimestamp = 0;
        }
    }

    private void BackgroundOpacitySlider_Changed(
        object sender,
        RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || _updatingBackgroundControls)
        {
            return;
        }

        _project.BackgroundOpacity = BackgroundOpacitySlider.Value / 100d;
        BackgroundOpacityText.Text = $"{BackgroundOpacitySlider.Value:0}%";
        RefreshThemePreview();
        SendIfAutomatic();
    }

    private void VideoEditorSlider_Changed(
        object sender,
        RoutedPropertyChangedEventArgs<double> e)
    {
        if (IsLoaded)
        {
            UpdateVideoEditorValues();
        }
    }

    private void UpdateVideoEditorValues()
    {
        VideoBrightnessValueText.Text = VideoBrightnessSlider.Value.ToString(
            "0.00",
            CultureInfo.InvariantCulture);
        VideoContrastValueText.Text = VideoContrastSlider.Value.ToString(
            "0.00",
            CultureInfo.InvariantCulture);
        VideoSaturationValueText.Text = VideoSaturationSlider.Value.ToString(
            "0.00",
            CultureInfo.InvariantCulture);
    }

    private void ColorPresetBox_SelectionChanged(
        object sender,
        SelectionChangedEventArgs e)
    {
        if (ColorPresetBox.SelectedIndex >= 0)
        {
            ColorBox.Text = ColorPresets[ColorPresetBox.SelectedIndex].Value;
        }
    }

    private void ColorBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_updatingColorIntensity ||
            ColorIntensitySlider is null ||
            !TryReadColor(ColorBox.Text, out var color))
        {
            return;
        }

        _colorIntensityBaseColor = color;
        ColorIntensitySlider.Value = 50;
    }

    private void ColorIntensitySlider_ValueChanged(
        object sender,
        RoutedPropertyChangedEventArgs<double> e)
    {
        if (ColorIntensityText is not null)
        {
            ColorIntensityText.Text = $"{e.NewValue:0}%";
        }

        if (_updatingColorIntensity ||
            ColorBox is null ||
            !TryReadColor(_colorIntensityBaseColor, out var color))
        {
            return;
        }

        _updatingColorIntensity = true;
        ColorBox.Text = AdjustColorIntensity(color, e.NewValue);
        _updatingColorIntensity = false;
    }

    private void TextBackgroundVisibleCheckBox_Changed(
        object sender,
        RoutedEventArgs e)
    {
        if (_isUpdatingTextStyleControls || !IsLoaded)
        {
            return;
        }

        var visible = TextBackgroundVisibleCheckBox.IsChecked == true;
        foreach (var element in _project.Elements.Where(
                     candidate => candidate.Kind is
                         ThemeElementKind.Text or ThemeElementKind.Metric))
        {
            element.TextBackgroundVisible = visible;
        }

        RefreshThemePreview();
        SendIfAutomatic();
        StatusText.Text = visible
            ? "Fondo activado para todos los textos y datos."
            : "Fondo eliminado de todos los textos y datos.";
    }

    private void ApplyColorPresetButton_Click(object sender, RoutedEventArgs e)
    {
        if (!TryReadColor(ColorBox.Text, out var color))
        {
            StatusText.Text = "Usa un color hexadecimal como #FF55D6BE.";
            return;
        }

        var textElements = _project.Elements.Where(
            element => element.Kind is ThemeElementKind.Text or ThemeElementKind.Metric);
        foreach (var element in textElements)
        {
            element.Color = color;
        }

        RefreshThemePreview();
        SendIfAutomatic();
        StatusText.Text = "Color aplicado a todos los textos y datos.";
    }

    private void UpdateSelectedButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedElement is null)
        {
            ApplyGlobalTextStyle();
            return;
        }

        if (!TryReadNumber(PositionXBox, out var x) ||
            !TryReadNumber(PositionYBox, out var y) ||
            !TryReadNumber(WidthBox, out var width) ||
            !TryReadNumber(HeightBox, out var height) ||
            width <= 0 ||
            height <= 0)
        {
            StatusText.Text = "Revisa la posición y el tamaño de la capa.";
            return;
        }

        if (_selectedElement.Kind is ThemeElementKind.BackgroundVideo or ThemeElementKind.BackgroundImage)
        {
            _project.BackgroundX = x;
            _project.BackgroundY = y;
            _project.BackgroundWidth = width;
            _project.BackgroundHeight = height;
            _selectedElement.X = x;
            _selectedElement.Y = y;
            _selectedElement.Width = width;
            _selectedElement.Height = height;
            UpdateElementControl(_selectedElement);
            RefreshThemePreview();
            SendIfAutomatic();
            StatusText.Text = "Fondo actualizado.";
            return;
        }

        if (!TryReadColor(ColorBox.Text, out var color))
        {
            StatusText.Text = "Usa un color hexadecimal como #FF55D6BE.";
            return;
        }

        var isTextOrMetric =
            _selectedElement.Kind is ThemeElementKind.Text or ThemeElementKind.Metric;
        var textBackgroundColor = "";
        var fontFamily = "";
        if (isTextOrMetric)
        {
            if (!TryReadColor(TextBackgroundColorBox.Text, out var parsedBackgroundColor))
            {
                StatusText.Text = "Usa un color de fondo hexadecimal como #E4141D28.";
                return;
            }

            if (FontFamilyBox.SelectedItem is not string selectedFontFamily ||
                TextBackgroundShapeBox.SelectedIndex is < 0 or > 2)
            {
                StatusText.Text = "Selecciona una fuente y una forma de fondo válidas.";
                return;
            }

            textBackgroundColor = parsedBackgroundColor;
            fontFamily = selectedFontFamily;
        }

        _selectedElement.X = x;
        _selectedElement.Y = y;
        _selectedElement.Width = width;
        _selectedElement.Height = height;
        _selectedElement.Color = color;
        _selectedElement.FontSize = FontSizeSlider.Value;

        if (_selectedElement.Kind == ThemeElementKind.Text)
        {
            _selectedElement.Text = TextInputBox.Text;
        }
        else if (_selectedElement.Kind == ThemeElementKind.Metric)
        {
            _selectedElement.Label = TextInputBox.Text;
            if (SelectedMetricBox.SelectedIndex >= 0)
            {
                _selectedElement.Metric = MetricOptions[SelectedMetricBox.SelectedIndex].Metric;
            }
        }

        if (isTextOrMetric)
        {
            _selectedElement.FontFamily = fontFamily;
            _selectedElement.IsBold = BoldCheckBox.IsChecked == true;
            _selectedElement.IsItalic = ItalicCheckBox.IsChecked == true;
            _selectedElement.TextBackgroundVisible =
                TextBackgroundVisibleCheckBox.IsChecked == true;
            _selectedElement.TextBackgroundColor = textBackgroundColor;
            _selectedElement.TextBackgroundShape =
                (TextBackgroundShape)TextBackgroundShapeBox.SelectedIndex;

            foreach (var element in _project.Elements.Where(
                         candidate => candidate.Kind is
                             ThemeElementKind.Text or ThemeElementKind.Metric))
            {
                element.FontSize = FontSizeSlider.Value;
                element.Color = color;
                element.FontFamily = fontFamily;
                element.IsBold = BoldCheckBox.IsChecked == true;
                element.IsItalic = ItalicCheckBox.IsChecked == true;
                element.TextBackgroundVisible =
                    TextBackgroundVisibleCheckBox.IsChecked == true;
                element.TextBackgroundColor = textBackgroundColor;
                element.TextBackgroundShape =
                    (TextBackgroundShape)TextBackgroundShapeBox.SelectedIndex;
            }
        }

        UpdateElementControl(_selectedElement);
        RefreshLayerNames();
        SynchronizeMetricToggles();
        RefreshThemePreview();
        SendIfAutomatic();
        StatusText.Text = isTextOrMetric
            ? "Capa y estilo aplicados a todos los textos y datos."
            : "Capa actualizada.";
    }

    private void ApplyGlobalTextStyle()
    {
        if (!TryReadColor(ColorBox.Text, out var color))
        {
            StatusText.Text = "Usa un color hexadecimal como #FF55D6BE.";
            return;
        }

        if (!TryReadColor(TextBackgroundColorBox.Text, out var backgroundColor))
        {
            StatusText.Text = "Usa un color de fondo hexadecimal como #E4141D28.";
            return;
        }

        if (FontFamilyBox.SelectedItem is not string fontFamily ||
            TextBackgroundShapeBox.SelectedIndex is < 0 or > 2)
        {
            StatusText.Text = "Selecciona una fuente y una forma de fondo válidas.";
            return;
        }

        var backgroundVisible = TextBackgroundVisibleCheckBox.IsChecked == true;
        var shape = (TextBackgroundShape)TextBackgroundShapeBox.SelectedIndex;
        foreach (var element in _project.Elements.Where(
                     candidate => candidate.Kind is
                         ThemeElementKind.Text or ThemeElementKind.Metric))
        {
            element.FontSize = FontSizeSlider.Value;
            element.Color = color;
            element.FontFamily = fontFamily;
            element.IsBold = BoldCheckBox.IsChecked == true;
            element.IsItalic = ItalicCheckBox.IsChecked == true;
            element.TextBackgroundVisible = backgroundVisible;
            element.TextBackgroundColor = backgroundColor;
            element.TextBackgroundShape = shape;
        }

        RefreshThemePreview();
        SendIfAutomatic();
        StatusText.Text = "Estilo aplicado a todos los textos y datos.";
    }

    private void DeleteSelectedButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedElement is null)
        {
            StatusText.Text = "Selecciona una capa para eliminarla.";
            return;
        }

        if (_selectedElement.Kind == ThemeElementKind.BackgroundVideo)
        {
            _videoAlignmentWindow?.Close();
            StopVideoPlayback(refreshPreview: false);
            _project.BackgroundVideoPath = "";
            ResetBackgroundBounds();
            RebuildCanvas();
            SendIfAutomatic();
            StatusText.Text = "Video de fondo eliminado.";
            return;
        }

        if (_selectedElement.Kind == ThemeElementKind.BackgroundImage)
        {
            _project.BackgroundImagePath = "";
            ResetBackgroundBounds();
            RebuildCanvas();
            SendIfAutomatic();
            StatusText.Text = "Imagen de fondo eliminada.";
            return;
        }

        _project.Elements.Remove(_selectedElement);
        _selectedElement = null;
        _selectedControl = null;
        RebuildCanvas();
        StatusText.Text = "Capa eliminada.";
        SendIfAutomatic();
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Filter = "Escena PixelSigma|*.sigma620.json",
            FileName = "mi-escena.sigma620.json"
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            ThemeProjectStore.Save(dialog.FileName, _project);
            StatusText.Text = "Escena guardada.";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Error al guardar: {ex.Message}";
        }
    }

    private void LoadButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "Escenas PixelSigma|*.sigma620.json"
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            var loadedProject = ThemeProjectStore.Load(dialog.FileName);
            StopVideoPlayback(refreshPreview: false);
            _project = loadedProject;
            _updatingBackgroundControls = true;
            Rotate180CheckBox.IsChecked = _project.Rotate180;
            BackgroundVisibleCheckBox.IsChecked = _project.BackgroundVisible;
            RgbBorderCheckBox.IsChecked = _project.RgbBorderEnabled;
            BackgroundOpacitySlider.Value = Math.Clamp(_project.BackgroundOpacity, 0, 1) * 100;
            BackgroundOpacityText.Text = $"{BackgroundOpacitySlider.Value:0}%";
            _updatingBackgroundControls = false;
            VideoEditorSourceBox.Text = _project.BackgroundVideoPath;
            _videoEditorSourcePath = string.IsNullOrWhiteSpace(_project.BackgroundVideoPath)
                ? null
                : _project.BackgroundVideoPath;
            RebuildCanvas();
            if (!string.IsNullOrWhiteSpace(_project.BackgroundVideoPath))
            {
                StartVideoPlayback(_project.BackgroundVideoPath);
            }

            StatusText.Text = "Escena cargada.";
            SendIfAutomatic();
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Error al abrir la escena: {ex.Message}";
        }
    }

    private void AutoSendCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (!_suppressAutoSendChange &&
            IsLoaded &&
            AutoSendCheckBox.IsChecked == true &&
            _videoDecoder is null)
        {
            _ = ApplyToScreenAsync();
        }
    }

    private void StartWithWindowsCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _isRestoringPersistentState)
        {
            return;
        }

        var enabled = StartWithWindowsCheckBox.IsChecked == true;
        try
        {
            WindowsStartupRegistration.SetEnabled(enabled);
            _persistentState.StartWithWindows = enabled;
            PersistStateIfChanged();
            StatusText.Text = enabled
                ? "PixelSigma se iniciará con Windows."
                : "El inicio automático de Windows está desactivado.";
        }
        catch (Exception ex)
        {
            _isRestoringPersistentState = true;
            StartWithWindowsCheckBox.IsChecked = _persistentState.StartWithWindows;
            _isRestoringPersistentState = false;
            StatusText.Text = $"No se pudo cambiar el inicio de Windows: {ex.Message}";
        }
    }

    private void SystemEvents_SessionEnding(object? sender, SessionEndingEventArgs e)
    {
        _isWindowsSessionEnding = true;
    }

    private void Rotate180CheckBox_Changed(object sender, RoutedEventArgs e)
    {
        var rotate180 = Rotate180CheckBox.IsChecked == true;
        if (_project.Rotate180 == rotate180)
        {
            return;
        }

        _project.Rotate180 = rotate180;
        RefreshThemePreview();
        SendIfAutomatic();
    }

    private void LayersListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_rebuildingCanvas || LayersListBox.SelectedItem is not ThemeElement element)
        {
            return;
        }

        SelectElement(element);
    }

    private void RebuildCanvas()
    {
        _rebuildingCanvas = true;
        _updatingBackgroundControls = true;
        _selectedElement = null;
        _selectedControl = null;
        _elementControls.Clear();
        ThemeCanvas.Children.Clear();
        ThemeCanvas.Width = _screenWidth;
        ThemeCanvas.Height = _screenHeight;
        ThemePreviewImage.Width = _screenWidth;
        ThemePreviewImage.Height = _screenHeight;
        ThemeCanvas.Background =
            new SolidColorBrush((Color)ColorConverter.ConvertFromString(_project.Background));
        Rotate180CheckBox.IsChecked = _project.Rotate180;
        BackgroundVisibleCheckBox.IsChecked = _project.BackgroundVisible;
        RgbBorderCheckBox.IsChecked = _project.RgbBorderEnabled;
        BackgroundOpacitySlider.Value = Math.Clamp(_project.BackgroundOpacity, 0, 1) * 100;
        BackgroundOpacityText.Text = $"{BackgroundOpacitySlider.Value:0}%";
        var hasBackgroundMedia =
            !string.IsNullOrWhiteSpace(_project.BackgroundVideoPath) ||
            !string.IsNullOrWhiteSpace(_project.BackgroundImagePath);
        BackgroundVisibleCheckBox.IsEnabled = hasBackgroundMedia;
        BackgroundOpacitySlider.IsEnabled = hasBackgroundMedia;
        ThemeCanvas.Children.Add(ThemePreviewImage);

        var background = CreateBackgroundSelectionElement();
        if (background is not null)
        {
            var backgroundControl = CreateElementControl(background);
            _elementControls[background.Id] = backgroundControl;
            ThemeCanvas.Children.Add(backgroundControl);
            UpdateElementControl(background);
        }

        foreach (var element in _project.Elements)
        {
            var control = CreateElementControl(element);
            _elementControls[element.Id] = control;
            ThemeCanvas.Children.Add(control);
            UpdateElementControl(element);
        }

        LayersListBox.ItemsSource = null;
        LayersListBox.ItemsSource = background is null
            ? _project.Elements
            : new object[] { background }.Concat(_project.Elements).ToArray();
        LayersListBox.SelectedItem = null;
        SynchronizeMetricToggles();
        _updatingBackgroundControls = false;
        UpdateRgbBorderTimer();
        _rebuildingCanvas = false;
        RefreshThemePreview();
    }

    private Border CreateElementControl(ThemeElement element)
    {
        var control = new Border
        {
            Tag = element,
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(1),
            Cursor = Cursors.SizeAll
        };
        control.MouseLeftButtonDown += Element_MouseLeftButtonDown;
        control.MouseMove += Element_MouseMove;
        control.MouseLeftButtonUp += Element_MouseLeftButtonUp;
        Canvas.SetZIndex(control, 1);
        return control;
    }

    private void AddElement(ThemeElement element)
    {
        _project.Elements.Add(element);
        _rebuildingCanvas = true;
        var control = CreateElementControl(element);
        _elementControls[element.Id] = control;
        ThemeCanvas.Children.Add(control);
        RefreshLayersList();
        _rebuildingCanvas = false;
        SelectElement(element);
        UpdateElementControl(element);
        SynchronizeMetricToggles();
        RefreshThemePreview();
        SendIfAutomatic();
    }

    private void UpdateElementControl(ThemeElement element)
    {
        if (!_elementControls.TryGetValue(element.Id, out var control))
        {
            return;
        }

        control.Width = Math.Max(1, element.Width);
        control.Height = Math.Max(1, element.Height);
        Canvas.SetLeft(control, element.X);
        Canvas.SetTop(control, element.Y);
    }

    private ThemeElement? CreateBackgroundSelectionElement()
    {
        ThemeElementKind? kind = null;
        if (!string.IsNullOrWhiteSpace(_project.BackgroundVideoPath))
        {
            kind = ThemeElementKind.BackgroundVideo;
        }
        else if (!string.IsNullOrWhiteSpace(_project.BackgroundImagePath))
        {
            kind = ThemeElementKind.BackgroundImage;
        }

        if (kind is null)
        {
            return null;
        }

        return new ThemeElement
        {
            Id = Guid.Empty,
            Kind = kind.Value,
            X = _project.BackgroundWidth <= 0 ? 0 : _project.BackgroundX,
            Y = _project.BackgroundHeight <= 0 ? 0 : _project.BackgroundY,
            Width = _project.BackgroundWidth <= 0 ? _screenWidth : _project.BackgroundWidth,
            Height = _project.BackgroundHeight <= 0 ? _screenHeight : _project.BackgroundHeight
        };
    }

    private void ResetBackgroundBounds()
    {
        _project.BackgroundX = 0;
        _project.BackgroundY = 0;
        _project.BackgroundWidth = 0;
        _project.BackgroundHeight = 0;
    }

    private void SelectElement(ThemeElement element)
    {
        _selectedElement = element;
        _selectedControl = _elementControls.GetValueOrDefault(element.Id);
        LayersListBox.SelectedItem = element;

        foreach (var (id, control) in _elementControls)
        {
            control.BorderBrush = id == element.Id
                ? (Brush)FindResource("AccentBrush")
                : Brushes.Transparent;
            control.BorderThickness = id == element.Id
                ? new Thickness(1)
                : new Thickness(0);
        }

        if (element.Kind is ThemeElementKind.BackgroundVideo or ThemeElementKind.BackgroundImage)
        {
            TextInputBox.Text = element.Kind == ThemeElementKind.BackgroundVideo
                ? Path.GetFileName(_project.BackgroundVideoPath)
                : Path.GetFileName(_project.BackgroundImagePath);
            TextInputBox.IsEnabled = false;
            SelectedMetricBox.IsEnabled = false;
            FontSizeSlider.IsEnabled = false;
            ColorBox.IsEnabled = false;
            ColorPresetBox.IsEnabled = false;
            ApplyColorPresetButton.IsEnabled = false;
            SetTextStyleControlsEnabled(false);
            PositionXBox.Text = FormatNumber(element.X);
            PositionYBox.Text = FormatNumber(element.Y);
            WidthBox.Text = FormatNumber(element.Width);
            HeightBox.Text = FormatNumber(element.Height);
            return;
        }

        TextInputBox.Text = element.Kind switch
        {
            ThemeElementKind.Text => element.Text,
            ThemeElementKind.Metric => string.IsNullOrWhiteSpace(element.Label)
                ? ThemeRenderer.GetMetricLabel(element.Metric)
                : element.Label,
            _ => Path.GetFileName(element.ImagePath)
        };
        SelectedMetricBox.SelectedIndex = Array.FindIndex(
            MetricOptions,
            option => option.Metric == element.Metric);
        ColorBox.Text = element.Color;
        ColorPresetBox.SelectedIndex = Array.FindIndex(
            ColorPresets,
            preset => string.Equals(
                preset.Value,
                element.Color,
                StringComparison.OrdinalIgnoreCase));
        FontSizeSlider.Value = Math.Clamp(element.FontSize, FontSizeSlider.Minimum, FontSizeSlider.Maximum);
        FontFamilyBox.SelectedItem = element.FontFamily;
        BoldCheckBox.IsChecked = element.IsBold ?? element.Kind == ThemeElementKind.Metric;
        ItalicCheckBox.IsChecked = element.IsItalic == true;
        _isUpdatingTextStyleControls = true;
        TextBackgroundVisibleCheckBox.IsChecked =
            element.TextBackgroundVisible ?? element.Kind == ThemeElementKind.Metric;
        _isUpdatingTextStyleControls = false;
        TextBackgroundColorBox.Text = element.TextBackgroundColor;
        TextBackgroundShapeBox.SelectedIndex = Enum.IsDefined(
            typeof(TextBackgroundShape),
            element.TextBackgroundShape)
                ? (int)element.TextBackgroundShape
                : (int)TextBackgroundShape.Rounded;
        PositionXBox.Text = FormatNumber(element.X);
        PositionYBox.Text = FormatNumber(element.Y);
        WidthBox.Text = FormatNumber(element.Width);
        HeightBox.Text = FormatNumber(element.Height);
        TextInputBox.IsEnabled = element.Kind != ThemeElementKind.Image;
        SelectedMetricBox.IsEnabled = element.Kind == ThemeElementKind.Metric;
        var canStyleText = element.Kind is ThemeElementKind.Text or ThemeElementKind.Metric;
        FontSizeSlider.IsEnabled = canStyleText;
        ColorBox.IsEnabled = element.Kind != ThemeElementKind.Image;
        ColorPresetBox.IsEnabled = element.Kind is ThemeElementKind.Text or ThemeElementKind.Metric;
        ApplyColorPresetButton.IsEnabled =
            element.Kind is ThemeElementKind.Text or ThemeElementKind.Metric;
        SetTextStyleControlsEnabled(canStyleText);
    }

    private void SetTextStyleControlsEnabled(bool isEnabled)
    {
        FontFamilyBox.IsEnabled = isEnabled;
        BoldCheckBox.IsEnabled = isEnabled;
        ItalicCheckBox.IsEnabled = isEnabled;
        TextBackgroundVisibleCheckBox.IsEnabled = isEnabled;
        TextBackgroundColorBox.IsEnabled = isEnabled;
        TextBackgroundShapeBox.IsEnabled = isEnabled;
    }

    private void RefreshLayerNames()
    {
        var selected = LayersListBox.SelectedItem;
        RefreshLayersList();
        LayersListBox.SelectedItem = selected;
    }

    private void RefreshLayersList()
    {
        var background = CreateBackgroundSelectionElement();
        LayersListBox.ItemsSource = null;
        LayersListBox.ItemsSource = background is null
            ? _project.Elements
            : new object[] { background }.Concat(_project.Elements).ToArray();
    }

    private void RefreshThemePreview()
    {
        ThemePreviewImage.Source = ThemeRenderer.Render(
            _project,
            _snapshot,
            _screenWidth,
            _screenHeight,
            _videoFrame,
            applyOrientation: false,
            rgbBorderPhase: _rgbBorderPhase);
    }

    private void StartVideoPlayback(string path)
    {
        StopVideoPlayback(refreshPreview: false);

        try
        {
            var framesPerSecond = SelectedVideoFrameRate;
            var decoder = VideoFrameDecoder.Start(
                path,
                _screenWidth,
                _screenHeight,
                framesPerSecond);
            var cancellation = new CancellationTokenSource();
            _videoDecoder = decoder;
            _videoCancellation = cancellation;
            _videoPlaybackTask = RunVideoPlaybackAsync(decoder, cancellation);
            StatusText.Text =
                $"Reproduciendo video a {FormatVideoFrameRate(framesPerSecond)}.";
        }
        catch (Exception ex)
        {
            PreviewMediaText.Text = $"No se pudo abrir el video · {Path.GetFileName(path)}";
            StatusText.Text = $"Error de video: {ex.Message}";
            RefreshThemePreview();
        }
    }

    private async Task RunVideoPlaybackAsync(
        VideoFrameDecoder decoder,
        CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;

        try
        {
            while (!token.IsCancellationRequested)
            {
                var pixels = await decoder.ReadFrameAsync(token);
                var frame = BitmapSource.Create(
                    decoder.Width,
                    decoder.Height,
                    96,
                    96,
                    PixelFormats.Bgr24,
                    null,
                    pixels,
                    decoder.Width * 3);
                frame.Freeze();
                _videoFrame = frame;
                RefreshThemePreview();

                if (AutoSendCheckBox.IsChecked == true)
                {
                    await ApplyToScreenAsync(updateStatus: false);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                StatusText.Text = $"Error de reproducción: {ex.Message}";
            }
        }
        finally
        {
            if (ReferenceEquals(_videoDecoder, decoder))
            {
                _videoDecoder = null;
                _videoCancellation = null;
                _videoFrame = null;
                decoder.Dispose();
                RefreshThemePreview();
            }

            cancellation.Dispose();
        }
    }

    private void StopVideoPlayback(bool refreshPreview = true)
    {
        var decoder = _videoDecoder;
        var cancellation = _videoCancellation;
        _videoDecoder = null;
        _videoCancellation = null;
        _videoFrame = null;

        cancellation?.Cancel();
        decoder?.Dispose();

        if (refreshPreview)
        {
            RefreshThemePreview();
        }
    }

    private void SendIfAutomatic()
    {
        if (AutoSendCheckBox.IsChecked == true && _videoDecoder is null)
        {
            _ = ApplyToScreenAsync();
        }
    }

    private void Element_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border control || control.Tag is not ThemeElement element)
        {
            return;
        }

        SelectElement(element);
        _dragging = true;
        _dragStart = e.GetPosition(ThemeCanvas);
        _elementStartX = Canvas.GetLeft(control);
        _elementStartY = Canvas.GetTop(control);
        control.CaptureMouse();
        e.Handled = true;
    }

    private void Element_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging ||
            sender is not Border control ||
            control.Tag is not ThemeElement element)
        {
            return;
        }

        var position = e.GetPosition(ThemeCanvas);
        element.X = ClampAxisPosition(
            _elementStartX + position.X - _dragStart.X,
            control.RenderSize.Width,
            _screenWidth);
        element.Y = ClampAxisPosition(
            _elementStartY + position.Y - _dragStart.Y,
            control.RenderSize.Height,
            _screenHeight);

        Canvas.SetLeft(control, element.X);
        Canvas.SetTop(control, element.Y);
        PositionXBox.Text = FormatNumber(element.X);
        PositionYBox.Text = FormatNumber(element.Y);
        if (element.Kind is ThemeElementKind.BackgroundVideo or ThemeElementKind.BackgroundImage)
        {
            _project.BackgroundX = element.X;
            _project.BackgroundY = element.Y;
        }
        RefreshThemePreview();
    }

    private static double ClampAxisPosition(
        double position,
        double elementSize,
        double canvasSize)
    {
        var offset = canvasSize - elementSize;
        return Math.Clamp(position, Math.Min(0, offset), Math.Max(0, offset));
    }

    private void Element_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is Border control)
        {
            control.ReleaseMouseCapture();
        }

        _dragging = false;
        if (_selectedElement?.Kind is ThemeElementKind.BackgroundVideo or ThemeElementKind.BackgroundImage)
        {
            SendIfAutomatic();
        }
    }

    private void ThemeCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.Source == ThemeCanvas)
        {
            _selectedElement = null;
            _selectedControl = null;
            LayersListBox.SelectedItem = null;
        }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        PersistStateIfChanged();
        if (!_allowApplicationExit && !_isWindowsSessionEnding)
        {
            e.Cancel = true;
            _videoAlignmentWindow?.Close();
            Hide();
            _trayIcon.Visible = true;
            _trayIcon.ShowBalloonTip(
                1800,
                "PixelSigma",
                "La aplicación sigue ejecutándose en el área de notificación.",
                Forms.ToolTipIcon.Info);
            return;
        }

        _statePersistenceTimer.Stop();
        _trayIcon.Visible = false;
    }

    private async void Window_Closed(object? sender, EventArgs e)
    {
        _isClosing = true;
        _sensorTimer.Stop();
        _rgbBorderTimer.Stop();
        _statePersistenceTimer.Stop();
        SystemEvents.SessionEnding -= SystemEvents_SessionEnding;
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        _trayIconImage.Dispose();
        _trayContextMenu.Dispose();
        var fpsTestTask = _fpsTestTask;
        _fpsTestCancellation?.Cancel();
        _videoAlignmentWindow?.Close();
        var videoTask = _videoPlaybackTask;
        StopVideoPlayback(refreshPreview: false);
        if (fpsTestTask is not null)
        {
            await fpsTestTask;
        }

        if (videoTask is not null)
        {
            await videoTask;
        }

        _sensorService?.Dispose();
        _usb.Dispose();
        _sendLock.Dispose();
    }

    private static bool TryReadNumber(TextBox textBox, out double value) =>
        double.TryParse(
            textBox.Text,
            NumberStyles.Float,
            CultureInfo.CurrentCulture,
            out value) && double.IsFinite(value);

    private static bool TryReadColor(string text, out string color)
    {
        try
        {
            if (ColorConverter.ConvertFromString(text) is Color parsed)
            {
                color = parsed.ToString();
                return true;
            }
        }
        catch (FormatException)
        {
        }

        color = "";
        return false;
    }

    private static string AdjustColorIntensity(string text, double intensity)
    {
        var color = (Color)ColorConverter.ConvertFromString(text);
        var normalizedIntensity = Math.Clamp(intensity, 0, 100);
        var target = normalizedIntensity < 50 ? 255d : 0d;
        var blend = normalizedIntensity < 50
            ? (50 - normalizedIntensity) / 50
            : (normalizedIntensity - 50) / 50;

        return Color.FromArgb(
            color.A,
            BlendChannel(color.R, target, blend),
            BlendChannel(color.G, target, blend),
            BlendChannel(color.B, target, blend)).ToString();
    }

    private static byte BlendChannel(byte channel, double target, double blend) =>
        (byte)Math.Round(channel * (1 - blend) + target * blend);

    private static string Format(float? value, string format, string suffix) =>
        value.HasValue
            ? value.Value.ToString(format, CultureInfo.InvariantCulture) + suffix
            : "--";

    private static string FormatNumber(double value) =>
        value.ToString("0.##", CultureInfo.InvariantCulture);
}
