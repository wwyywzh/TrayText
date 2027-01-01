using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Drawing = System.Drawing;
using DrawingImaging = System.Drawing.Imaging;
using WinForms = System.Windows.Forms;

namespace TrayText.Services;

public sealed record ScreenCaptureResult(
    bool Cancelled,
    byte[]? PngBytes,
    int PixelWidth,
    int PixelHeight,
    bool ForceOpenMainWindow)
{
    public static ScreenCaptureResult CancelResult { get; } =
        new(Cancelled: true, PngBytes: null, PixelWidth: 0, PixelHeight: 0, ForceOpenMainWindow: false);
}

/// <summary>
/// 纯数学与图像裁剪辅助（无窗口依赖，便于单元测试验证跨 DPI 坐标换算与反向拖拽）。
/// </summary>
public static class ScreenCaptureGeometry
{
    public const int DefaultMinPhysicalSide = 6;

    public static Drawing.Rectangle? ComputePhysicalCropRect(
        double startX,
        double startY,
        double endX,
        double endY,
        double surfaceWidth,
        double surfaceHeight,
        int bitmapWidth,
        int bitmapHeight,
        int minPhysicalSide = DefaultMinPhysicalSide)
    {
        if (surfaceWidth <= 0 || surfaceHeight <= 0 || bitmapWidth <= 0 || bitmapHeight <= 0)
        {
            return null;
        }

        var leftDip = Math.Clamp(Math.Min(startX, endX), 0, surfaceWidth);
        var topDip = Math.Clamp(Math.Min(startY, endY), 0, surfaceHeight);
        var rightDip = Math.Clamp(Math.Max(startX, endX), 0, surfaceWidth);
        var bottomDip = Math.Clamp(Math.Max(startY, endY), 0, surfaceHeight);

        var scaleX = bitmapWidth / surfaceWidth;
        var scaleY = bitmapHeight / surfaceHeight;

        var leftPx = Math.Clamp((int)Math.Round(leftDip * scaleX), 0, bitmapWidth);
        var topPx = Math.Clamp((int)Math.Round(topDip * scaleY), 0, bitmapHeight);
        var rightPx = Math.Clamp((int)Math.Round(rightDip * scaleX), 0, bitmapWidth);
        var bottomPx = Math.Clamp((int)Math.Round(bottomDip * scaleY), 0, bitmapHeight);

        var widthPx = rightPx - leftPx;
        var heightPx = bottomPx - topPx;
        if (widthPx < minPhysicalSide || heightPx < minPhysicalSide)
        {
            return null;
        }

        return new Drawing.Rectangle(leftPx, topPx, widthPx, heightPx);
    }

    public static byte[] EncodeCroppedPng(Drawing.Bitmap source, Drawing.Rectangle cropRect)
    {
        ArgumentNullException.ThrowIfNull(source);

        var clamped = Drawing.Rectangle.Intersect(
            cropRect,
            new Drawing.Rectangle(0, 0, source.Width, source.Height));

        if (clamped.Width <= 0 || clamped.Height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(cropRect), "Crop rectangle is empty.");
        }

        // 屏幕 DC 不提供可靠的 alpha 通道；使用不透明格式，避免截图/PNG 出现透明或黑块
        using var cropped = new Drawing.Bitmap(clamped.Width, clamped.Height, DrawingImaging.PixelFormat.Format32bppRgb);
        using (var g = Drawing.Graphics.FromImage(cropped))
        {
            g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
            g.DrawImage(
                source,
                new Drawing.Rectangle(0, 0, clamped.Width, clamped.Height),
                clamped,
                Drawing.GraphicsUnit.Pixel);
        }

        using var ms = new MemoryStream();
        cropped.Save(ms, DrawingImaging.ImageFormat.Png);
        return ms.ToArray();
    }
}

/// <summary>
/// 类似 PowerToys Text Extractor 的多显示器 DPI 感知屏幕框选服务：
/// 先对每块屏幕冻结截取原始像素，再在每块显示器上显示独立全屏遮罩（单屏单一 DPI，杜绝跨屏缩放错位），
/// 框选区域透明挖空高亮，松手即返回精确裁剪的 PNG 字节。
/// </summary>
public static class ScreenTextCaptureService
{
    private static readonly IntPtr HwndTopMost = new(-1);
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;

    public static async Task<ScreenCaptureResult> CaptureRegionAsync(
        string ocrDisplayLabel,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            return ScreenCaptureResult.CancelResult;
        }

        var screens = WinForms.Screen.AllScreens;
        if (screens.Length == 0)
        {
            return ScreenCaptureResult.CancelResult;
        }

        var capturedMonitors = new List<CapturedMonitor>(screens.Length);
        var overlays = new List<ScreenOverlayWindow>(screens.Length);
        var tcs = new TaskCompletionSource<ScreenCaptureResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = 0;

        void CompleteOnce(ScreenCaptureResult result)
        {
            if (Interlocked.Exchange(ref finished, 1) != 0)
            {
                return;
            }

            foreach (var win in overlays)
            {
                try
                {
                    if (win.IsLoaded)
                    {
                        win.Close();
                    }
                }
                catch
                {
                }
            }

            tcs.TrySetResult(result);
        }

        using var ctReg = cancellationToken.Register(() =>
        {
            Application.Current?.Dispatcher.BeginInvoke(() => CompleteOnce(ScreenCaptureResult.CancelResult));
        });

        try
        {
            var cursorPos = WinForms.Cursor.Position;
            ScreenOverlayWindow? activeOverlay = null;

            // 先冻结截取所有显示器，避免遮罩自身进入截图，也能定格悬浮菜单/提示框
            foreach (var screen in screens)
            {
                var bounds = screen.Bounds;
                if (bounds.Width <= 0 || bounds.Height <= 0)
                {
                    continue;
                }

                var bmp = CaptureScreenBitmap(bounds);
                BitmapSource frozenSource;
                try
                {
                    frozenSource = ConvertToFrozenBitmapSource(bmp);
                }
                catch
                {
                    bmp.Dispose();
                    throw;
                }

                capturedMonitors.Add(new CapturedMonitor(bounds, bmp, frozenSource));
            }

            if (capturedMonitors.Count == 0)
            {
                return ScreenCaptureResult.CancelResult;
            }

            foreach (var monitor in capturedMonitors)
            {
                var overlay = new ScreenOverlayWindow(
                    monitor,
                    ocrDisplayLabel,
                    onCaptured: result => CompleteOnce(result),
                    onCancelled: () => CompleteOnce(ScreenCaptureResult.CancelResult));
                overlays.Add(overlay);

                if (monitor.PhysicalBounds.Contains(cursorPos))
                {
                    activeOverlay = overlay;
                }
            }

            activeOverlay ??= overlays[0];

            foreach (var overlay in overlays)
            {
                overlay.Show();
            }

            try
            {
                activeOverlay.Activate();
                activeOverlay.Focus();
            }
            catch
            {
            }

            return await tcs.Task;
        }
        finally
        {
            foreach (var win in overlays)
            {
                try
                {
                    if (win.IsLoaded)
                    {
                        win.Close();
                    }
                }
                catch
                {
                }
            }

            foreach (var monitor in capturedMonitors)
            {
                try { monitor.Bitmap.Dispose(); } catch { }
            }
        }
    }

    private static Drawing.Bitmap CaptureScreenBitmap(Drawing.Rectangle physicalBounds)
    {
        var bmp = new Drawing.Bitmap(
            physicalBounds.Width,
            physicalBounds.Height,
            DrawingImaging.PixelFormat.Format32bppRgb);
        try
        {
            using var g = Drawing.Graphics.FromImage(bmp);
            g.CopyFromScreen(
                physicalBounds.X,
                physicalBounds.Y,
                0,
                0,
                physicalBounds.Size,
                Drawing.CopyPixelOperation.SourceCopy);
            return bmp;
        }
        catch
        {
            bmp.Dispose();
            throw;
        }
    }

    private static BitmapSource ConvertToFrozenBitmapSource(Drawing.Bitmap bitmap)
    {
        var hBitmap = bitmap.GetHbitmap();
        try
        {
            var source = Imaging.CreateBitmapSourceFromHBitmap(
                hBitmap,
                IntPtr.Zero,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        finally
        {
            DeleteObject(hBitmap);
        }
    }

    private sealed record CapturedMonitor(
        Drawing.Rectangle PhysicalBounds,
        Drawing.Bitmap Bitmap,
        BitmapSource FrozenSource);

    private sealed class ScreenOverlayWindow : Window
    {
        private readonly CapturedMonitor _monitor;
        private readonly Action<ScreenCaptureResult> _onCaptured;
        private readonly Action _onCancelled;

        private readonly Grid _rootGrid;
        private readonly System.Windows.Shapes.Path _dimMaskPath;
        private readonly RectangleGeometry _fullMaskGeometry;
        private readonly RectangleGeometry _cutoutGeometry;
        private readonly Border _selectionBox;
        private readonly Border _sizeBadge;
        private readonly TextBlock _sizeBadgeText;
        private readonly Border _hudBanner;

        private bool _isDragging;
        private Point _dragStart;
        private bool _completed;
        private bool _isApplyingMonitorBounds;
        private int _dpiRealignCount;
        private const int MaxDpiRealignCount = 4;
        private DpiScale _lastAppliedDpi;

        public ScreenOverlayWindow(
            CapturedMonitor monitor,
            string ocrDisplayLabel,
            Action<ScreenCaptureResult> onCaptured,
            Action onCancelled)
        {
            _monitor = monitor;
            _onCaptured = onCaptured;
            _onCancelled = onCancelled;

            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            Topmost = true;
            AllowsTransparency = false;
            Background = Brushes.Black;
            Cursor = Cursors.Cross;
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;

            // 先使用占位尺寸；SourceInitialized 中按当前显示器 DPI 将物理像素换算为 WPF DIP，
            // 再通过 Win32 SetWindowPos 精确贴齐显示器边界，避免 PerMonitorV2 下重复缩放
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = 0;
            Top = 0;
            Width = 1;
            Height = 1;

            _rootGrid = new Grid
            {
                Background = Brushes.Black,
                ClipToBounds = true
            };

            var bgImage = new Image
            {
                Source = monitor.FrozenSource,
                Stretch = Stretch.Fill,
                IsHitTestVisible = false
            };
            RenderOptions.SetBitmapScalingMode(bgImage, BitmapScalingMode.NearestNeighbor);
            _rootGrid.Children.Add(bgImage);

            _fullMaskGeometry = new RectangleGeometry(new Rect(0, 0, monitor.PhysicalBounds.Width, monitor.PhysicalBounds.Height));
            _cutoutGeometry = new RectangleGeometry(Rect.Empty);

            _dimMaskPath = new System.Windows.Shapes.Path
            {
                Fill = new SolidColorBrush(Color.FromArgb(0x72, 0x09, 0x09, 0x0B)),
                IsHitTestVisible = false,
                Data = new CombinedGeometry(GeometryCombineMode.Exclude, _fullMaskGeometry, _cutoutGeometry)
            };
            _rootGrid.Children.Add(_dimMaskPath);

            var overlayCanvas = new Canvas
            {
                IsHitTestVisible = false
            };

            // 双层描边选框（外深内白），在纯白与纯黑网页/代码界面上都清晰锐利
            _selectionBox = new Border
            {
                BorderBrush = new SolidColorBrush(Color.FromArgb(0xB0, 0x00, 0x00, 0x00)),
                BorderThickness = new Thickness(1),
                Visibility = Visibility.Collapsed,
                Child = new Border
                {
                    BorderBrush = Brushes.White,
                    BorderThickness = new Thickness(1.5)
                }
            };
            overlayCanvas.Children.Add(_selectionBox);

            _sizeBadgeText = new TextBlock
            {
                Foreground = Brushes.White,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI")
            };
            Typography.SetNumeralAlignment(_sizeBadgeText, FontNumeralAlignment.Tabular);

            _sizeBadge = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0xE8, 0x18, 0x18, 0x1B)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0xAA, 0x3F, 0x3F, 0x46)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(7, 2.5, 7, 2.5),
                Visibility = Visibility.Collapsed,
                Child = _sizeBadgeText
            };
            overlayCanvas.Children.Add(_sizeBadge);
            _rootGrid.Children.Add(overlayCanvas);

            // 顶部极简黑白灰悬浮提示胶囊
            var hudStack = new StackPanel
            {
                Orientation = Orientation.Vertical,
                HorizontalAlignment = HorizontalAlignment.Center
            };

            var hudTopRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center
            };

            hudTopRow.Children.Add(new TextBlock
            {
                Text = L.Get("Main.ScreenOcrOverlayHint"),
                Foreground = Brushes.White,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI"),
                VerticalAlignment = VerticalAlignment.Center
            });

            if (!string.IsNullOrWhiteSpace(ocrDisplayLabel))
            {
                hudTopRow.Children.Add(new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(0xFF, 0x27, 0x27, 0x2A)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0x3F, 0x3F, 0x46)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(8, 1.5, 8, 1.5),
                    Margin = new Thickness(10, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = ocrDisplayLabel,
                        Foreground = new SolidColorBrush(Color.FromRgb(0xD4, 0xD4, 0xD8)),
                        FontSize = 11,
                        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI")
                    }
                });
            }

            hudStack.Children.Add(hudTopRow);
            hudStack.Children.Add(new TextBlock
            {
                Text = L.Get("Main.ScreenOcrOverlayShiftHint"),
                Foreground = new SolidColorBrush(Color.FromRgb(0xA1, 0xA1, 0xAA)),
                FontSize = 11,
                FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI"),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 3, 0, 0)
            });

            _hudBanner = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0xEA, 0x18, 0x18, 0x1B)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0xCC, 0x3F, 0x3F, 0x46)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(16, 8, 16, 8),
                Margin = new Thickness(0, 18, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false,
                Child = hudStack
            };
            _rootGrid.Children.Add(_hudBanner);

            Content = _rootGrid;

            SourceInitialized += OnSourceInitialized;
            DpiChanged += OnOverlayDpiChanged;
            SizeChanged += OnOverlaySizeChanged;
            PreviewKeyDown += OnOverlayPreviewKeyDown;
            MouseLeftButtonDown += OnOverlayMouseLeftButtonDown;
            MouseMove += OnOverlayMouseMove;
            MouseLeftButtonUp += OnOverlayMouseLeftButtonUp;
            MouseRightButtonDown += OnOverlayMouseRightButtonDown;
            LostMouseCapture += OnOverlayLostMouseCapture;
            Closed += OnOverlayClosed;
        }

        private void OnOverlayLostMouseCapture(object sender, MouseEventArgs e)
        {
            if (_isDragging && !_completed)
            {
                _isDragging = false;
                _hudBanner.Opacity = 1.0;
                _cutoutGeometry.Rect = Rect.Empty;
                _selectionBox.Visibility = Visibility.Collapsed;
                _sizeBadge.Visibility = Visibility.Collapsed;
            }
        }

        private void OnSourceInitialized(object? sender, EventArgs e)
        {
            ApplyMonitorBounds();
        }

        private void OnOverlayDpiChanged(object sender, DpiChangedEventArgs e)
        {
            if (_completed || _isApplyingMonitorBounds || _dpiRealignCount >= MaxDpiRealignCount)
            {
                return;
            }

            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero &&
                IsAtMonitorBounds(hwnd, _monitor.PhysicalBounds) &&
                Math.Abs(e.NewDpi.DpiScaleX - _lastAppliedDpi.DpiScaleX) < 0.001 &&
                Math.Abs(e.NewDpi.DpiScaleY - _lastAppliedDpi.DpiScaleY) < 0.001)
            {
                return;
            }

            _dpiRealignCount++;
            // DPI 变化可能由 WPF 设置 Left/Top/Width/Height 触发；延后到当前布局完成后重新对齐，避免重入
            Dispatcher.BeginInvoke(() => ApplyMonitorBounds());
        }

        private void ApplyMonitorBounds()
        {
            if (_completed || _isApplyingMonitorBounds)
            {
                return;
            }

            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            var b = _monitor.PhysicalBounds;
            var currentDpi = VisualTreeHelper.GetDpi(this);
            if (IsAtMonitorBounds(hwnd, b) &&
                Math.Abs(currentDpi.DpiScaleX - _lastAppliedDpi.DpiScaleX) < 0.001 &&
                Math.Abs(currentDpi.DpiScaleY - _lastAppliedDpi.DpiScaleY) < 0.001)
            {
                UpdateFullMaskRect();
                return;
            }

            _isApplyingMonitorBounds = true;
            try
            {
                // 先移动到目标显示器，再读取该窗口当前 DPI；随后把 WPF DIP 状态与物理边界同步
                SetWindowPos(hwnd, HwndTopMost, b.X, b.Y, b.Width, b.Height, SwpNoActivate | SwpShowWindow);
                var dpi = VisualTreeHelper.GetDpi(this);
                var scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
                var scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
                _lastAppliedDpi = dpi;
                Left = b.X / scaleX;
                Top = b.Y / scaleY;
                Width = b.Width / scaleX;
                Height = b.Height / scaleY;

                // WPF 属性设置也可能调整 HWND，最后再强制一次精确的物理像素边界
                SetWindowPos(hwnd, HwndTopMost, b.X, b.Y, b.Width, b.Height, SwpNoActivate | SwpShowWindow);
                UpdateFullMaskRect();
            }
            finally
            {
                _isApplyingMonitorBounds = false;
            }
        }

        private static bool IsAtMonitorBounds(IntPtr hwnd, Drawing.Rectangle expected)
        {
            if (!GetWindowRect(hwnd, out var rect))
            {
                return false;
            }

            return rect.Left == expected.Left &&
                   rect.Top == expected.Top &&
                   (rect.Right - rect.Left) == expected.Width &&
                   (rect.Bottom - rect.Top) == expected.Height;
        }

        private void OnOverlaySizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateFullMaskRect();
        }

        private void UpdateFullMaskRect()
        {
            var w = ActualWidth > 0 ? ActualWidth : _monitor.PhysicalBounds.Width;
            var h = ActualHeight > 0 ? ActualHeight : _monitor.PhysicalBounds.Height;
            _fullMaskGeometry.Rect = new Rect(0, 0, w, h);
        }

        private void OnOverlayPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Cancel();
            }
        }

        private void OnOverlayMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
            Cancel();
        }

        private void OnOverlayMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (_completed)
            {
                return;
            }

            try
            {
                Activate();
                Focus();
            }
            catch
            {
            }

            _isDragging = true;
            _dragStart = e.GetPosition(_rootGrid);
            _hudBanner.Opacity = 0.22;
            CaptureMouse();
            UpdateSelectionVisual(_dragStart);
            e.Handled = true;
        }

        private void OnOverlayMouseMove(object sender, MouseEventArgs e)
        {
            if (!_isDragging || _completed)
            {
                return;
            }

            var current = e.GetPosition(_rootGrid);
            UpdateSelectionVisual(current);
        }

        private void OnOverlayMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_isDragging || _completed)
            {
                return;
            }

            _isDragging = false;
            if (IsMouseCaptured)
            {
                ReleaseMouseCapture();
            }

            var end = e.GetPosition(_rootGrid);
            var surfaceW = _rootGrid.ActualWidth > 0 ? _rootGrid.ActualWidth : ActualWidth;
            var surfaceH = _rootGrid.ActualHeight > 0 ? _rootGrid.ActualHeight : ActualHeight;

            var cropRect = ScreenCaptureGeometry.ComputePhysicalCropRect(
                _dragStart.X,
                _dragStart.Y,
                end.X,
                end.Y,
                surfaceW,
                surfaceH,
                _monitor.Bitmap.Width,
                _monitor.Bitmap.Height);

            if (cropRect is null)
            {
                // 点击太小（误点）时重置选区，允许用户继续框选而不是直接退出
                _hudBanner.Opacity = 1.0;
                _cutoutGeometry.Rect = Rect.Empty;
                _selectionBox.Visibility = Visibility.Collapsed;
                _sizeBadge.Visibility = Visibility.Collapsed;
                return;
            }

            var forceOpenMainWindow = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            try
            {
                var pngBytes = ScreenCaptureGeometry.EncodeCroppedPng(_monitor.Bitmap, cropRect.Value);
                _completed = true;
                _onCaptured(new ScreenCaptureResult(
                    Cancelled: false,
                    PngBytes: pngBytes,
                    PixelWidth: cropRect.Value.Width,
                    PixelHeight: cropRect.Value.Height,
                    ForceOpenMainWindow: forceOpenMainWindow));
            }
            catch
            {
                Cancel();
            }
        }

        private void UpdateSelectionVisual(Point current)
        {
            var surfaceW = _rootGrid.ActualWidth > 0 ? _rootGrid.ActualWidth : ActualWidth;
            var surfaceH = _rootGrid.ActualHeight > 0 ? _rootGrid.ActualHeight : ActualHeight;
            if (surfaceW <= 0 || surfaceH <= 0)
            {
                return;
            }

            var x1 = Math.Clamp(_dragStart.X, 0, surfaceW);
            var y1 = Math.Clamp(_dragStart.Y, 0, surfaceH);
            var x2 = Math.Clamp(current.X, 0, surfaceW);
            var y2 = Math.Clamp(current.Y, 0, surfaceH);

            var left = Math.Min(x1, x2);
            var top = Math.Min(y1, y2);
            var width = Math.Abs(x2 - x1);
            var height = Math.Abs(y2 - y1);

            if (width < 2 || height < 2)
            {
                _cutoutGeometry.Rect = Rect.Empty;
                _selectionBox.Visibility = Visibility.Collapsed;
                _sizeBadge.Visibility = Visibility.Collapsed;
                return;
            }

            _cutoutGeometry.Rect = new Rect(left, top, width, height);

            Canvas.SetLeft(_selectionBox, Math.Max(0, left - 2));
            Canvas.SetTop(_selectionBox, Math.Max(0, top - 2));
            _selectionBox.Width = width + 4;
            _selectionBox.Height = height + 4;
            _selectionBox.Visibility = Visibility.Visible;

            var physW = (int)Math.Round(width * (_monitor.Bitmap.Width / surfaceW));
            var physH = (int)Math.Round(height * (_monitor.Bitmap.Height / surfaceH));
            _sizeBadgeText.Text = $"{physW} × {physH}";
            _sizeBadge.Visibility = Visibility.Visible;
            _sizeBadge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));

            var badgeW = _sizeBadge.DesiredSize.Width;
            var badgeH = _sizeBadge.DesiredSize.Height;
            var badgeLeft = Math.Clamp(left, 6, Math.Max(6, surfaceW - badgeW - 6));
            var badgeTop = top >= badgeH + 10
                ? top - badgeH - 8
                : Math.Min(surfaceH - badgeH - 6, top + height + 8);
            Canvas.SetLeft(_sizeBadge, badgeLeft);
            Canvas.SetTop(_sizeBadge, badgeTop);
        }

        private void Cancel()
        {
            if (_completed)
            {
                return;
            }

            _completed = true;
            if (IsMouseCaptured)
            {
                ReleaseMouseCapture();
            }

            _onCancelled();
        }

        private void OnOverlayClosed(object? sender, EventArgs e)
        {
            if (!_completed)
            {
                _completed = true;
                _onCancelled();
            }
        }
    }

    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint uFlags);

    [StructLayout(LayoutKind.Sequential)]
    private struct RectNative
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RectNative lpRect);
}
