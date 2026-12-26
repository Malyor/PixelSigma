using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PixelSigma;

public partial class VideoAlignmentWindow : Window
{
    private readonly int _screenWidth;
    private readonly int _screenHeight;
    private readonly Action<Rect> _boundsChanged;
    private readonly VideoFrameDecoder _decoder;
    private readonly CancellationTokenSource _playbackCancellation = new();
    private Rect _bounds;
    private Point _dragStart;
    private double _dragStartX;
    private double _dragStartY;
    private bool _dragging;
    private bool _updatingControls;
    private bool _isInitialized;
    private readonly Task _playbackTask;

    public VideoAlignmentWindow(
        int screenWidth,
        int screenHeight,
        string videoPath,
        int framesPerSecond,
        Rect initialBounds,
        Action<Rect> boundsChanged)
    {
        InitializeComponent();
        _screenWidth = screenWidth;
        _screenHeight = screenHeight;
        _boundsChanged = boundsChanged;
        VideoCanvas.Width = screenWidth;
        VideoCanvas.Height = screenHeight;
        _decoder = VideoFrameDecoder.Start(
            videoPath,
            screenWidth,
            screenHeight,
            framesPerSecond);

        if (initialBounds.Width <= 0 || initialBounds.Height <= 0)
        {
            initialBounds = new Rect(0, 0, screenWidth, screenHeight);
        }

        SetBounds(initialBounds, updateScale: true, notifyMain: false);
        _isInitialized = true;
        _playbackTask = RunPlaybackAsync();
    }

    private void ApplyBoundsButton_Click(object sender, RoutedEventArgs e)
    {
        if (!TryReadNumber(PositionXBox.Text, out var x) ||
            !TryReadNumber(PositionYBox.Text, out var y) ||
            !TryReadNumber(WidthBox.Text, out var width) ||
            !TryReadNumber(HeightBox.Text, out var height) ||
            width <= 0 ||
            height <= 0)
        {
            MessageBox.Show(
                this,
                "Introduce posiciones y tamaños numéricos; el ancho y el alto deben ser mayores que cero.",
                "Encuadre no válido",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        SetBounds(new Rect(x, y, width, height), updateScale: true);
    }

    private void FitVideoButton_Click(object sender, RoutedEventArgs e)
    {
        SetBounds(new Rect(0, 0, _screenWidth, _screenHeight), updateScale: true);
    }

    private void ScaleSlider_Changed(
        object sender,
        RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isInitialized || _updatingControls || VideoImage is null)
        {
            return;
        }

        var scale = ScaleSlider.Value;
        var width = _screenWidth * scale;
        var height = _screenHeight * scale;
        SetBounds(
            new Rect(
                (_screenWidth - width) / 2,
                (_screenHeight - height) / 2,
                width,
                height),
            updateScale: false);
    }

    private void VideoImage_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragging = true;
        _dragStart = e.GetPosition(VideoCanvas);
        _dragStartX = _bounds.X;
        _dragStartY = _bounds.Y;
        VideoImage.CaptureMouse();
        e.Handled = true;
    }

    private void VideoImage_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        var position = e.GetPosition(VideoCanvas);
        SetBounds(
            new Rect(
                _dragStartX + position.X - _dragStart.X,
                _dragStartY + position.Y - _dragStart.Y,
                _bounds.Width,
                _bounds.Height),
            updateScale: false);
    }

    private void VideoImage_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        VideoImage.ReleaseMouseCapture();
        _dragging = false;
    }

    private async Task RunPlaybackAsync()
    {
        var token = _playbackCancellation.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var pixels = await _decoder.ReadFrameAsync(token);
                var frame = BitmapSource.Create(
                    _screenWidth,
                    _screenHeight,
                    96,
                    96,
                    PixelFormats.Bgr24,
                    null,
                    pixels,
                    _screenWidth * 3);
                frame.Freeze();
                VideoImage.Source = frame;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (IsLoaded)
            {
                MessageBox.Show(
                    this,
                    $"No se pudo reproducir el video: {ex.Message}",
                    "Error de video",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                Close();
            }
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _playbackCancellation.Cancel();
        _decoder.Dispose();
        _ = _playbackTask.ContinueWith(
            _ => _playbackCancellation.Dispose(),
            TaskScheduler.Default);
        base.OnClosed(e);
    }

    private void SetBounds(Rect bounds, bool updateScale, bool notifyMain = true)
    {
        var x = ClampPosition(bounds.X, bounds.Width, _screenWidth);
        var y = ClampPosition(bounds.Y, bounds.Height, _screenHeight);
        _bounds = new Rect(x, y, bounds.Width, bounds.Height);
        Canvas.SetLeft(VideoImage, _bounds.X);
        Canvas.SetTop(VideoImage, _bounds.Y);
        VideoImage.Width = _bounds.Width;
        VideoImage.Height = _bounds.Height;

        _updatingControls = true;
        PositionXBox.Text = FormatNumber(_bounds.X);
        PositionYBox.Text = FormatNumber(_bounds.Y);
        WidthBox.Text = FormatNumber(_bounds.Width);
        HeightBox.Text = FormatNumber(_bounds.Height);
        if (updateScale)
        {
            ScaleSlider.Value = Math.Clamp(
                Math.Max(_bounds.Width / _screenWidth, _bounds.Height / _screenHeight),
                ScaleSlider.Minimum,
                ScaleSlider.Maximum);
        }

        ScaleValueText.Text = $"{ScaleSlider.Value * 100:0}%";
        _updatingControls = false;
        if (notifyMain)
        {
            _boundsChanged(_bounds);
        }
    }

    private static double ClampPosition(double position, double size, double canvasSize)
    {
        var offset = canvasSize - size;
        return Math.Clamp(position, Math.Min(0, offset), Math.Max(0, offset));
    }

    private static bool TryReadNumber(string text, out double value) =>
        (double.TryParse(
             text,
             NumberStyles.Float,
             CultureInfo.CurrentCulture,
             out value) ||
         double.TryParse(
             text,
             NumberStyles.Float,
             CultureInfo.InvariantCulture,
             out value)) &&
        double.IsFinite(value);

    private static string FormatNumber(double value) =>
        value.ToString("0.##", CultureInfo.InvariantCulture);
}
