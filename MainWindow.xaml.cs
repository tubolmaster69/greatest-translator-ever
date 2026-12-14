using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Lingua.Desktop.Services;
using TesseractOCR.Exceptions;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Forms = System.Windows.Forms;
using Point = System.Windows.Point;

namespace Lingua.Desktop;

public partial class MainWindow : Window
{
    private const int HitTestMessage = 0x0084;
    private const int HitTransparent = -1;
    private const int HitClient = 1;
    private const int DisplayAffinityExcludeFromCapture = 0x00000011;
    private static readonly TimeSpan ScanInterval = TimeSpan.FromMilliseconds(50);

    private readonly CancellationTokenSource _shutdown = new();
    private readonly CancellationToken _shutdownToken;
    private readonly DispatcherTimer _scanTimer = new();
    private readonly ScreenCaptureService _screenCapture = new();
    private readonly ScreenOcrService _screenOcr = new();
    private readonly TranslationService _translation = new();
    private CancellationTokenSource? _activeScan;
    private HwndSource? _windowSource;
    private bool _scanInProgress;
    private bool _captureEnabled;
    private bool _ocrAvailable;
    private bool _displayExcludedFromCapture;
    private string[] _overlayTranslations = [];

    public MainWindow()
    {
        InitializeComponent();
        _shutdownToken = _shutdown.Token;
        TargetLanguageBox.SelectedValue = "es";
        SourceLanguageBox.SelectedValue = "English";
        _scanTimer.Interval = ScanInterval;
        _scanTimer.Tick += ScanTimer_Tick;
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        SetVirtualDesktopBounds();
        _windowSource = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
        _windowSource?.AddHook(WindowMessageHook);
        _displayExcludedFromCapture = SetWindowDisplayAffinity(
            new WindowInteropHelper(this).Handle,
            DisplayAffinityExcludeFromCapture);

        try
        {
            await Task.Run(() => _screenOcr.SetLanguage("English"), _shutdownToken);
            _ocrAvailable = true;
        }
        catch (OperationCanceledException) when (_shutdownToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception) when (exception is InvalidOperationException or
                                           DllNotFoundException or
                                           TesseractException or
                                           LeptonicaException)
        {
            SetStatus($"Local OCR could not start: {exception.Message}");
            CaptureButton.IsEnabled = false;
            return;
        }

        SetStatus(_displayExcludedFromCapture
            ? "Ready · click Start overlay to capture screen"
            : "Ready · overlay exclusion unavailable on this Windows version");
    }

    private void SetVirtualDesktopBounds()
    {
        var bounds = Forms.SystemInformation.VirtualScreen;
        var dpi = VisualTreeHelper.GetDpi(this);

        Left = bounds.Left / dpi.DpiScaleX;
        Top = bounds.Top / dpi.DpiScaleY;
        Width = bounds.Width / dpi.DpiScaleX;
        Height = bounds.Height / dpi.DpiScaleY;
    }

    private async void ScanTimer_Tick(object? sender, EventArgs e)
    {
        if (!_captureEnabled || !_ocrAvailable || _scanInProgress)
        {
            return;
        }

        _scanInProgress = true;
        using var scanCancellation = CancellationTokenSource.CreateLinkedTokenSource(_shutdownToken);
        _activeScan = scanCancellation;
        try
        {
            var frame = await Task.Run(_screenCapture.CaptureVirtualDesktop, scanCancellation.Token);
            scanCancellation.Token.ThrowIfCancellationRequested();
            var recognizedRegions = await Task.Run(
                () => _screenOcr.Recognize(frame),
                scanCancellation.Token);
            scanCancellation.Token.ThrowIfCancellationRequested();
            var regions = RemoveOverlayContent(frame, recognizedRegions);
            var visibleRegions = regions.ToArray();
            var results = new List<TranslatedRegion>(visibleRegions.Length);
            RenderTranslations(frame, results);
            var pendingTranslations = visibleRegions
                .Select(region => TranslateRegionAsync(region, scanCancellation.Token))
                .ToHashSet();
            while (pendingTranslations.Count > 0)
            {
                var completedTranslation = await Task.WhenAny(pendingTranslations);
                pendingTranslations.Remove(completedTranslation);
                results.Add(await completedTranslation);
                scanCancellation.Token.ThrowIfCancellationRequested();
                RenderTranslations(frame, results);
                SetStatus($"Translating screen text · {results.Count}/{visibleRegions.Length}");
            }

            var failures = results.Where(result => result.Error is not null).ToArray();
            if (failures.Length > 0)
            {
                SetStatus($"Translation unavailable: {failures[0].Error}");
            }
            else if (results.Count == 0)
            {
                SetStatus("Watching screen · no text detected");
            }
            else
            {
                SetStatus($"Translated {results.Count(result => result.Translation is not null)} text regions");
            }
        }
        catch (OperationCanceledException) when (scanCancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is InvalidOperationException or
                                           System.Runtime.InteropServices.ExternalException or
                                           System.IO.IOException or
                                           DllNotFoundException or
                                           BadImageFormatException or
                                           TesseractException or
                                           LeptonicaException)
        {
            SetStatus($"Screen capture or OCR failed: {exception.Message}");
        }
        finally
        {
            if (ReferenceEquals(_activeScan, scanCancellation))
            {
                _activeScan = null;
            }

            _scanInProgress = false;
        }
    }

    private async Task<TranslatedRegion> TranslateRegionAsync(
        TextRegion region,
        CancellationToken cancellationToken)
    {
        try
        {
            var targetLanguage = TargetLanguageBox.SelectedValue as string ?? "es";
            var sourceLanguage = SourceLanguageBox.SelectedValue as string ?? "English";
            var translatedText = await _translation.TranslateAsync(
                region.Text,
                sourceLanguage,
                targetLanguage,
                cancellationToken);
            return new TranslatedRegion(region, translatedText, null);
        }
        catch (TranslationException exception)
        {
            return new TranslatedRegion(region, null, exception.Message);
        }
    }

    private void RenderTranslations(ScreenFrame frame, IReadOnlyList<TranslatedRegion> translations)
    {
        OverlayCanvas.Children.Clear();
        _overlayTranslations = translations
            .Where(item => !string.IsNullOrWhiteSpace(item.Translation))
            .Select(item => item.Translation!)
            .ToArray();
        if (OverlayCanvas.ActualWidth <= 0 || OverlayCanvas.ActualHeight <= 0)
        {
            return;
        }

        var scaleX = OverlayCanvas.ActualWidth / frame.ImageWidth;
        var scaleY = OverlayCanvas.ActualHeight / frame.ImageHeight;
        foreach (var item in translations)
        {
            if (string.IsNullOrWhiteSpace(item.Translation))
            {
                continue;
            }

            var left = Math.Clamp(item.Region.Bounds.X * scaleX, 0, OverlayCanvas.ActualWidth);
            var top = Math.Clamp(item.Region.Bounds.Y * scaleY, 0, OverlayCanvas.ActualHeight);
            var width = Math.Min(
                item.Region.Bounds.Width * scaleX,
                OverlayCanvas.ActualWidth - left);
            var height = Math.Min(
                item.Region.Bounds.Height * scaleY,
                OverlayCanvas.ActualHeight - top);
            if (width <= 0 || height <= 0)
            {
                continue;
            }

            var label = new Border
            {
                Width = width,
                Height = height,
                ClipToBounds = true,
                Background = new SolidColorBrush(Color.FromArgb(224, 18, 30, 27)),
                Child = new Viewbox
                {
                    Stretch = Stretch.Uniform,
                    StretchDirection = StretchDirection.DownOnly,
                    Child = new TextBlock
                    {
                        Text = item.Translation,
                        Width = width,
                        Foreground = Brushes.White,
                        FontSize = 14,
                        FontWeight = FontWeights.Medium,
                        TextWrapping = TextWrapping.Wrap
                    }
                }
            };

            Canvas.SetLeft(label, left);
            Canvas.SetTop(label, top);
            OverlayCanvas.Children.Add(label);
        }
    }

    private IReadOnlyList<TextRegion> RemoveOverlayContent(
        ScreenFrame frame,
        IReadOnlyList<TextRegion> regions)
    {
        if (OverlayCanvas.ActualWidth <= 0 || OverlayCanvas.ActualHeight <= 0)
        {
            return regions;
        }

        var scaleX = OverlayCanvas.ActualWidth / frame.ImageWidth;
        var scaleY = OverlayCanvas.ActualHeight / frame.ImageHeight;
        var toolbarBounds = ControlBar.TransformToAncestor(this).TransformBounds(
            new Rect(new Point(), ControlBar.RenderSize));
        var toolbarPixels = new TextBounds(
            toolbarBounds.X / scaleX,
            toolbarBounds.Y / scaleY,
            toolbarBounds.Width / scaleX,
            toolbarBounds.Height / scaleY);

        return regions.Where(region =>
            !Intersects(region.Bounds, toolbarPixels) &&
            !_overlayTranslations.Any(translation =>
                translation.Contains(region.Text, StringComparison.OrdinalIgnoreCase))).ToArray();
    }

    private static bool Intersects(TextBounds first, TextBounds second) =>
        first.X < second.X + second.Width &&
        first.X + first.Width > second.X &&
        first.Y < second.Y + second.Height &&
        first.Y + first.Height > second.Y;

    private void CaptureButton_Click(object sender, RoutedEventArgs e)
    {
        _captureEnabled = !_captureEnabled;
        CaptureButton.Content = _captureEnabled ? "Pause overlay" : "Start overlay";
        OverlayCanvas.Children.Clear();
        _overlayTranslations = [];
        if (_captureEnabled)
        {
            _scanTimer.Start();
            ScanTimer_Tick(this, EventArgs.Empty);
        }
        else
        {
            _scanTimer.Stop();
            _activeScan?.Cancel();
        }

        SetStatus(_captureEnabled ? "Screen capture started" : "Screen capture paused");
    }

    private void TargetLanguageBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_captureEnabled && IsLoaded)
        {
            _activeScan?.Cancel();
            _translation.ClearCache();
            SetStatus("Target language changed · translating screen");
        }
    }

    private async void SourceLanguageBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ocrAvailable || !IsLoaded)
        {
            return;
        }

        _scanTimer.Stop();
        _activeScan?.Cancel();
        SourceLanguageBox.IsEnabled = false;
        SetStatus("Loading local OCR language…");
        try
        {
            var language = SourceLanguageBox.SelectedValue as string ?? "English";
            await Task.Run(() => _screenOcr.SetLanguage(language), _shutdownToken);
            OverlayCanvas.Children.Clear();
            SetStatus($"Reading {SourceLanguageBox.Text} · local OCR");
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is InvalidOperationException or
                                           DllNotFoundException or
                                           TesseractException or
                                           LeptonicaException)
        {
            SetStatus($"Could not load local OCR language: {exception.Message}");
        }
        finally
        {
            SourceLanguageBox.IsEnabled = true;
            if (_captureEnabled && !_shutdown.IsCancellationRequested)
            {
                _scanTimer.Start();
            }
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_Closed(object? sender, EventArgs e)
    {
        _shutdown.Cancel();
        _activeScan?.Cancel();
        _scanTimer.Stop();
        _screenOcr.Dispose();
        _windowSource?.RemoveHook(WindowMessageHook);
        _windowSource = null;
        _shutdown.Dispose();
    }

    private void SetStatus(string message) => StatusText.Text = message;

    private IntPtr WindowMessageHook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != HitTestMessage || !IsLoaded)
        {
            return IntPtr.Zero;
        }

        var packed = lParam.ToInt64();
        var screenX = unchecked((short)(packed & 0xffff));
        var screenY = unchecked((short)((packed >> 16) & 0xffff));
        var windowPoint = PointFromScreen(new Point(screenX, screenY));
        var toolbarBounds = ControlBar.TransformToAncestor(this).TransformBounds(
            new Rect(new Point(), ControlBar.RenderSize));
        handled = true;
        return new IntPtr(toolbarBounds.Contains(windowPoint) ? HitClient : HitTransparent);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool SetWindowDisplayAffinity(IntPtr windowHandle, int affinity);

    private sealed record TranslatedRegion(TextRegion Region, string? Translation, string? Error);
}
