using System;
using System.Diagnostics;
using System.Threading;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HoloBoardOverlay.Models;
using HoloBoardOverlay.Native;
using HoloBoardOverlay.Services;

namespace HoloBoardOverlay.Controls;

public partial class OverlayWindow : Window
{
    private const int MaxBitmapWidth = 1600;
    private const int MaxBitmapHeight = 900;

    private readonly AppSettings _settings;
    private readonly AiSegmentationService _aiService;
    private readonly ImageFilterPipeline _filterPipeline = new();
    private readonly DispatcherTimer _forceFieldTimer;

    private readonly object _stateLock = new();
    private readonly object _bufferLock = new();

    private IntPtr _hwnd;
    private volatile IntPtr _targetHwnd;
    private CropRegion _activeCrop = new();
    private FilterParams _activeFilter;
    private ForceFieldParams _activeForceField;
    private volatile int _targetCaptureFps = 15;
    private volatile bool _isOverlayVisible = true;
    private volatile bool _isShuttingDown;

    // Pre-allocated double buffers (straight B, G, R, A_base)
    private byte[] _writeBase = Array.Empty<byte>();
    private byte[] _readyBase = Array.Empty<byte>();
    private int _bufWidth;
    private int _bufHeight;
    private long _readyVersion;

    // UI-thread WriteableBitmap & dirty-rect Force-Field tracking
    private WriteableBitmap? _bitmap;
    private int _bmpWidth;
    private int _bmpHeight;
    private long _lastRenderedVersion = -1;
    private ForceFieldParams _lastForceParams;
    private bool _lastCursorActive;
    private int _lastCursorX;
    private int _lastCursorY;
    private int _lastRadiusBmp;

    // Capture thread & telemetry
    private Thread? _captureThread;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private int _framesInWindow;
    private double _fpsWindowStart;
    private double _measuredCaptureFps;
    private volatile string _captureStatus = "No window selected";
    private bool _excludeFromCaptureOk;
    private bool _ghostMode = true;

    public IntPtr Handle => _hwnd;
    public double MeasuredCaptureFps => Volatile.Read(ref _measuredCaptureFps);
    public string CaptureStatus => _captureStatus;
    public bool ExcludeFromCaptureOk => _excludeFromCaptureOk;
    public (byte R, byte G, byte B) DetectedDominantColor => _filterPipeline.DetectedDominantColor;

    public event Action? LockRequested;
    public event Action? GeometryChanged;

    public OverlayWindow(AppSettings settings, AiSegmentationService aiService)
    {
        InitializeComponent();
        _settings = settings;
        _aiService = aiService;

        Left = settings.OverlayLeft;
        Top = settings.OverlayTop;
        Width = settings.OverlayWidth;
        Height = settings.OverlayHeight;
        _ghostMode = settings.GhostMode;
        _isOverlayVisible = settings.OverlayVisible;

        SyncSettings();

        // Decoupled 30 FPS Pen Force-Field & bitmap presenter timer
        _forceFieldTimer = new DispatcherTimer(DispatcherPriority.Render, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(33)
        };
        _forceFieldTimer.Tick += ForceFieldTimer_Tick;

        SourceInitialized += OverlayWindow_SourceInitialized;
        Loaded += OverlayWindow_Loaded;
        SizeChanged += OverlayWindow_SizeChanged;
        LocationChanged += OverlayWindow_LocationChanged;
        Closed += OverlayWindow_Closed;
    }

    private void OverlayWindow_SourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        // Prevent recursive self-capture glitches when target window is behind overlay.
        _excludeFromCaptureOk = Win32.SetWindowDisplayAffinity(_hwnd, Win32.WDA_EXCLUDEFROMCAPTURE);
        ApplyGhostModeStyle(_ghostMode);
    }

    private void OverlayWindow_Loaded(object sender, RoutedEventArgs e)
    {
        RebuildBitmapBuffers();
        StartCaptureThread();
        _forceFieldTimer.Start();
    }

    private void OverlayWindow_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!IsLoaded) return;
        RebuildBitmapBuffers();
        SaveGeometryIntoSettings();
        GeometryChanged?.Invoke();
    }

    private void OverlayWindow_LocationChanged(object? sender, EventArgs e)
    {
        if (!IsLoaded) return;
        SaveGeometryIntoSettings();
        GeometryChanged?.Invoke();
    }

    private void OverlayWindow_Closed(object? sender, EventArgs e)
    {
        Shutdown();
    }

    public void Shutdown()
    {
        if (_isShuttingDown) return;
        _isShuttingDown = true;
        _forceFieldTimer.Stop();

        var t = _captureThread;
        _captureThread = null;
        if (t is not null && t.IsAlive)
        {
            t.Join(TimeSpan.FromMilliseconds(1200));
        }
    }

    public void SetTargetWindow(IntPtr targetHwnd)
    {
        _targetHwnd = targetHwnd;
        _filterPipeline.ResetMotionModel();
        _filterPipeline.RequestDominantRefresh();
        _captureStatus = targetHwnd == IntPtr.Zero ? "No window selected" : "Connecting...";
    }

    public void SyncSettings()
    {
        lock (_stateLock)
        {
            _activeCrop = _settings.Crop.Clone();
            _activeFilter = FilterParams.FromSettings(_settings);
            _activeForceField = ForceFieldParams.FromSettings(_settings);
            _targetCaptureFps = Math.Clamp(_settings.CaptureFps, 5, 30);
        }
    }

    public void RequestDominantRefresh() => _filterPipeline.RequestDominantRefresh();

    public void SetGhostMode(bool ghostMode)
    {
        _ghostMode = ghostMode;
        _settings.GhostMode = ghostMode;
        ApplyGhostModeStyle(ghostMode);
    }

    public void SetOverlayVisibility(bool visible)
    {
        _isOverlayVisible = visible;
        _settings.OverlayVisible = visible;
        if (visible)
        {
            if (!IsVisible) Show();
            Topmost = false;
            Topmost = true;
        }
        else
        {
            if (IsVisible) Hide();
        }
    }

    private void ApplyGhostModeStyle(bool ghostMode)
    {
        EditChrome.Visibility = ghostMode ? Visibility.Collapsed : Visibility.Visible;
        if (_hwnd == IntPtr.Zero) return;

        long exStyle = Win32.GetWindowLongPtr(_hwnd, Win32.GWL_EXSTYLE);
        exStyle |= Win32.WS_EX_LAYERED | Win32.WS_EX_TOOLWINDOW;

        if (ghostMode)
        {
            exStyle |= Win32.WS_EX_TRANSPARENT | Win32.WS_EX_NOACTIVATE;
        }
        else
        {
            exStyle &= ~(Win32.WS_EX_TRANSPARENT | Win32.WS_EX_NOACTIVATE);
        }

        Win32.SetWindowLongPtr(_hwnd, Win32.GWL_EXSTYLE, exStyle);
        Win32.SetWindowPos(
            _hwnd,
            IntPtr.Zero,
            0, 0, 0, 0,
            Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE | Win32.SWP_FRAMECHANGED);
    }

    private void RebuildBitmapBuffers()
    {
        double dpiX = 1.0, dpiY = 1.0;
        var src = PresentationSource.FromVisual(this);
        if (src?.CompositionTarget is not null)
        {
            var m = src.CompositionTarget.TransformToDevice;
            dpiX = m.M11;
            dpiY = m.M22;
        }

        int targetW = Math.Max(160, (int)Math.Round(ActualWidth * dpiX));
        int targetH = Math.Max(90, (int)Math.Round(ActualHeight * dpiY));

        // Cap internal processing resolution to keep i5 3rd Gen + Intel HD 4000 silky smooth.
        if (targetW > MaxBitmapWidth || targetH > MaxBitmapHeight)
        {
            double scale = Math.Min((double)MaxBitmapWidth / targetW, (double)MaxBitmapHeight / targetH);
            targetW = Math.Max(160, (int)Math.Round(targetW * scale));
            targetH = Math.Max(90, (int)Math.Round(targetH * scale));
        }

        if (_bitmap is not null && _bmpWidth == targetW && _bmpHeight == targetH)
        {
            return;
        }

        lock (_bufferLock)
        {
            int bytes = targetW * targetH * 4;
            _writeBase = new byte[bytes];
            _readyBase = new byte[bytes];
            _bufWidth = targetW;
            _bufHeight = targetH;
            _readyVersion = 0;
        }

        _bmpWidth = targetW;
        _bmpHeight = targetH;
        _bitmap = new WriteableBitmap(targetW, targetH, 96, 96, PixelFormats.Pbgra32, null);
        FrameImage.Source = _bitmap;
        _lastRenderedVersion = -1;
        _lastCursorActive = false;
    }

    private void StartCaptureThread()
    {
        if (_captureThread is not null) return;
        _captureThread = new Thread(CaptureLoop)
        {
            IsBackground = true,
            Name = "HoloBoardCaptureThread",
            Priority = ThreadPriority.BelowNormal
        };
        _captureThread.Start();
    }

    private void CaptureLoop()
    {
        using var capture = new FrameCaptureService();
        var frameSw = new Stopwatch();
        _fpsWindowStart = _clock.Elapsed.TotalSeconds;

        while (!_isShuttingDown)
        {
            int fps = Math.Clamp(_targetCaptureFps, 5, 30);
            double intervalMs = 1000.0 / fps;
            frameSw.Restart();

            if (!_isOverlayVisible)
            {
                Volatile.Write(ref _measuredCaptureFps, 0);
                Thread.Sleep(100);
                continue;
            }

            IntPtr hwnd = _targetHwnd;
            if (hwnd == IntPtr.Zero)
            {
                _captureStatus = "Select a YouTube window to start";
                Volatile.Write(ref _measuredCaptureFps, 0);
                ClearReadyBuffer();
                Thread.Sleep(120);
                continue;
            }

            var result = capture.Capture(hwnd);
            if (result != FrameCaptureService.CaptureResult.Ok)
            {
                _captureStatus = result switch
                {
                    FrameCaptureService.CaptureResult.Minimized =>
                        "Browser is minimized! Restore it behind Notastic.",
                    FrameCaptureService.CaptureResult.InvalidWindow =>
                        "Window closed — click Refresh and re-select.",
                    _ => "Capture failed — retrying..."
                };
                Volatile.Write(ref _measuredCaptureFps, 0);
                Thread.Sleep(250);
                continue;
            }

            CropRegion crop;
            FilterParams fp;
            lock (_stateLock)
            {
                crop = _activeCrop;
                fp = _activeFilter;
            }

            byte[] localWrite;
            int w, h;
            lock (_bufferLock)
            {
                w = _bufWidth;
                h = _bufHeight;
                if (w <= 0 || h <= 0 || _writeBase.Length != w * h * 4)
                {
                    Thread.Sleep(30);
                    continue;
                }
                localWrite = _writeBase;
            }

            var (aiMask, aiW, aiH) = fp.AiTeacherEnabled
                ? _aiService.GetLatestMask()
                : (null, 0, 0);

            double nowSec = _clock.Elapsed.TotalSeconds;
            _filterPipeline.ProcessFrame(
                capture.BitsPtr,
                capture.Width,
                capture.Height,
                capture.Stride,
                crop,
                w,
                h,
                localWrite,
                fp,
                nowSec,
                aiMask,
                aiW,
                aiH);

            if (fp.AiTeacherEnabled)
            {
                _aiService.SubmitFrame(localWrite, w, h);
            }

            // Double-buffer reference swap with zero allocation.
            lock (_bufferLock)
            {
                if (_bufWidth == w && _bufHeight == h && ReferenceEquals(_writeBase, localWrite))
                {
                    var prevReady = _readyBase;
                    _readyBase = localWrite;
                    _writeBase = prevReady;
                    _readyVersion++;
                }
            }

            _captureStatus = $"Capturing {capture.Width}x{capture.Height}";
            _framesInWindow++;
            double elapsedFps = nowSec - _fpsWindowStart;
            if (elapsedFps >= 0.75)
            {
                Volatile.Write(ref _measuredCaptureFps, _framesInWindow / elapsedFps);
                _framesInWindow = 0;
                _fpsWindowStart = nowSec;
            }

            int sleepMs = (int)Math.Max(1, Math.Floor(intervalMs - frameSw.Elapsed.TotalMilliseconds));
            Thread.Sleep(sleepMs);
        }
    }

    private void ClearReadyBuffer()
    {
        lock (_bufferLock)
        {
            if (_readyBase.Length > 0 && _readyVersion != 0)
            {
                Array.Clear(_readyBase, 0, _readyBase.Length);
                _readyVersion++;
            }
        }
    }

    private void ForceFieldTimer_Tick(object? sender, EventArgs e)
    {
        if (!_isOverlayVisible || _bitmap is null || _hwnd == IntPtr.Zero) return;

        ForceFieldParams ff;
        lock (_stateLock)
        {
            ff = _activeForceField;
        }

        int cx = -10000;
        int cy = -10000;
        int rBmp = 0;
        bool active = false;

        if (ff.Enabled &&
            Win32.GetCursorPos(out Win32.POINT pt) &&
            Win32.GetWindowRect(_hwnd, out Win32.RECT wr) &&
            wr.Width > 0 && wr.Height > 0)
        {
            cx = (int)((long)(pt.X - wr.Left) * _bmpWidth / wr.Width);
            cy = (int)((long)(pt.Y - wr.Top) * _bmpHeight / wr.Height);
            rBmp = Math.Max(4, (int)((long)ff.RadiusPx * _bmpWidth / wr.Width));
            active = (cx + rBmp >= 0 && cx - rBmp < _bmpWidth && cy + rBmp >= 0 && cy - rBmp < _bmpHeight);
        }

        long readyVer;
        lock (_bufferLock)
        {
            readyVer = _readyVersion;
            if (_bufWidth != _bmpWidth || _bufHeight != _bmpHeight || _readyBase.Length == 0)
            {
                return;
            }

            bool frameChanged = (readyVer != _lastRenderedVersion);
            bool ffChanged = !ff.EqualsParams(_lastForceParams);
            bool cursorChanged = (active != _lastCursorActive) ||
                (active && (cx != _lastCursorX || cy != _lastCursorY || rBmp != _lastRadiusBmp));

            if (!frameChanged && !ffChanged && !cursorChanged)
            {
                return;
            }

            _bitmap.Lock();
            try
            {
                IntPtr backPtr = _bitmap.BackBuffer;
                int backStride = _bitmap.BackBufferStride;

                if (frameChanged || ffChanged)
                {
                    _filterPipeline.ComposePatchToPbgra32(
                        _readyBase, _bmpWidth, _bmpHeight,
                        backPtr, backStride,
                        0, 0, _bmpWidth, _bmpHeight,
                        ff, cx, cy, rBmp);
                    _bitmap.AddDirtyRect(new Int32Rect(0, 0, _bmpWidth, _bmpHeight));
                }
                else
                {
                    // Only the stylus/cursor moved between video frames: patch only affected hole rects.
                    var oldRect = _lastCursorActive
                        ? ClampRect(_lastCursorX - _lastRadiusBmp - 1, _lastCursorY - _lastRadiusBmp - 1,
                                    _lastRadiusBmp * 2 + 3, _lastRadiusBmp * 2 + 3, _bmpWidth, _bmpHeight)
                        : Int32Rect.Empty;

                    var newRect = active
                        ? ClampRect(cx - rBmp - 1, cy - rBmp - 1,
                                    rBmp * 2 + 3, rBmp * 2 + 3, _bmpWidth, _bmpHeight)
                        : Int32Rect.Empty;

                    if (oldRect.HasArea && newRect.HasArea)
                    {
                        if (RectsIntersect(oldRect, newRect))
                        {
                            var u = UnionRect(oldRect, newRect);
                            _filterPipeline.ComposePatchToPbgra32(
                                _readyBase, _bmpWidth, _bmpHeight,
                                backPtr, backStride,
                                u.X, u.Y, u.Width, u.Height,
                                ff, cx, cy, rBmp);
                            _bitmap.AddDirtyRect(u);
                        }
                        else
                        {
                            _filterPipeline.ComposePatchToPbgra32(
                                _readyBase, _bmpWidth, _bmpHeight,
                                backPtr, backStride,
                                oldRect.X, oldRect.Y, oldRect.Width, oldRect.Height,
                                ff, cx, cy, rBmp);
                            _filterPipeline.ComposePatchToPbgra32(
                                _readyBase, _bmpWidth, _bmpHeight,
                                backPtr, backStride,
                                newRect.X, newRect.Y, newRect.Width, newRect.Height,
                                ff, cx, cy, rBmp);
                            _bitmap.AddDirtyRect(oldRect);
                            _bitmap.AddDirtyRect(newRect);
                        }
                    }
                    else if (oldRect.HasArea)
                    {
                        _filterPipeline.ComposePatchToPbgra32(
                            _readyBase, _bmpWidth, _bmpHeight,
                            backPtr, backStride,
                            oldRect.X, oldRect.Y, oldRect.Width, oldRect.Height,
                            ff, cx, cy, rBmp);
                        _bitmap.AddDirtyRect(oldRect);
                    }
                    else if (newRect.HasArea)
                    {
                        _filterPipeline.ComposePatchToPbgra32(
                            _readyBase, _bmpWidth, _bmpHeight,
                            backPtr, backStride,
                            newRect.X, newRect.Y, newRect.Width, newRect.Height,
                            ff, cx, cy, rBmp);
                        _bitmap.AddDirtyRect(newRect);
                    }
                }
            }
            finally
            {
                _bitmap.Unlock();
            }

            _lastRenderedVersion = readyVer;
            _lastForceParams = ff;
            _lastCursorActive = active;
            _lastCursorX = cx;
            _lastCursorY = cy;
            _lastRadiusBmp = rBmp;
        }
    }

    private static Int32Rect ClampRect(int x, int y, int w, int h, int maxW, int maxH)
    {
        int x0 = Math.Clamp(x, 0, maxW);
        int y0 = Math.Clamp(y, 0, maxH);
        int x1 = Math.Clamp(x + w, 0, maxW);
        int y1 = Math.Clamp(y + h, 0, maxH);
        return (x1 > x0 && y1 > y0) ? new Int32Rect(x0, y0, x1 - x0, y1 - y0) : Int32Rect.Empty;
    }

    private static bool RectsIntersect(Int32Rect a, Int32Rect b)
        => a.X < b.X + b.Width && a.X + a.Width > b.X && a.Y < b.Y + b.Height && a.Y + a.Height > b.Y;

    private static Int32Rect UnionRect(Int32Rect a, Int32Rect b)
    {
        int x0 = Math.Min(a.X, b.X);
        int y0 = Math.Min(a.Y, b.Y);
        int x1 = Math.Max(a.X + a.Width, b.X + b.Width);
        int y1 = Math.Max(a.Y + a.Height, b.Y + b.Height);
        return new Int32Rect(x0, y0, x1 - x0, y1 - y0);
    }

    private void SaveGeometryIntoSettings()
    {
        if (double.IsNaN(Left) || double.IsNaN(Top) || Width < 160 || Height < 90) return;
        _settings.OverlayLeft = Left;
        _settings.OverlayTop = Top;
        _settings.OverlayWidth = Width;
        _settings.OverlayHeight = Height;
    }

    private void DragBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_ghostMode && e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void LockButton_Click(object sender, RoutedEventArgs e)
    {
        LockRequested?.Invoke();
    }

    private void ResizeTop_DragDelta(object sender, DragDeltaEventArgs e)
    {
        double newH = Math.Max(MinHeight, Height - e.VerticalChange);
        double applied = Height - newH;
        Top += applied;
        Height = newH;
    }

    private void ResizeBottom_DragDelta(object sender, DragDeltaEventArgs e)
        => Height = Math.Max(MinHeight, Height + e.VerticalChange);

    private void ResizeLeft_DragDelta(object sender, DragDeltaEventArgs e)
    {
        double newW = Math.Max(MinWidth, Width - e.HorizontalChange);
        double applied = Width - newW;
        Left += applied;
        Width = newW;
    }

    private void ResizeRight_DragDelta(object sender, DragDeltaEventArgs e)
        => Width = Math.Max(MinWidth, Width + e.HorizontalChange);

    private void ResizeTopLeft_DragDelta(object sender, DragDeltaEventArgs e)
    {
        ResizeTop_DragDelta(sender, e);
        ResizeLeft_DragDelta(sender, e);
    }

    private void ResizeTopRight_DragDelta(object sender, DragDeltaEventArgs e)
    {
        ResizeTop_DragDelta(sender, e);
        ResizeRight_DragDelta(sender, e);
    }

    private void ResizeBottomLeft_DragDelta(object sender, DragDeltaEventArgs e)
    {
        ResizeBottom_DragDelta(sender, e);
        ResizeLeft_DragDelta(sender, e);
    }

    private void ResizeBottomRight_DragDelta(object sender, DragDeltaEventArgs e)
    {
        ResizeBottom_DragDelta(sender, e);
        ResizeRight_DragDelta(sender, e);
    }
}
