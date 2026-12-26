using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using HoloBoardOverlay.Models;
using HoloBoardOverlay.Services;

namespace HoloBoardOverlay.Views;

public partial class CropSelectorWindow : Window
{
    private readonly IntPtr _targetHwnd;
    private int _srcWidth;
    private int _srcHeight;

    private bool _isDragging;
    private Point _dragStart;
    private CropRegion _selectedCrop;

    public CropRegion SelectedCrop => _selectedCrop.Clone();

    public CropSelectorWindow(IntPtr targetHwnd, CropRegion currentCrop)
    {
        InitializeComponent();
        _targetHwnd = targetHwnd;
        _selectedCrop = currentCrop.Clone();

        Loaded += (_, _) => CaptureAndShow();
        SizeChanged += (_, _) => UpdateSelectionVisual();
        PreviewImage.SizeChanged += (_, _) => UpdateSelectionVisual();
    }

    private void CaptureAndShow()
    {
        var bmp = FrameCaptureService.CaptureSnapshot(_targetHwnd, out _srcWidth, out _srcHeight);
        if (bmp is null || _srcWidth <= 0 || _srcHeight <= 0)
        {
            InfoText.Text = "Could not capture preview — make sure the browser window is NOT minimized.";
            InfoText.Foreground = (Brush)FindResource("DangerBrush");
            return;
        }

        InfoText.Text = $"Window size: {_srcWidth} × {_srcHeight} px. Drag across the smartboard region to crop.";
        InfoText.Foreground = (Brush)FindResource("TextSecondaryBrush");
        PreviewImage.Source = bmp;

        if (_selectedCrop.IsValid)
        {
            _selectedCrop.X = Math.Clamp(_selectedCrop.X, 0, _srcWidth - 1);
            _selectedCrop.Y = Math.Clamp(_selectedCrop.Y, 0, _srcHeight - 1);
            _selectedCrop.Width = Math.Clamp(_selectedCrop.Width, 1, _srcWidth - _selectedCrop.X);
            _selectedCrop.Height = Math.Clamp(_selectedCrop.Height, 1, _srcHeight - _selectedCrop.Y);
        }

        Dispatcher.BeginInvoke(new Action(UpdateSelectionVisual), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void Stage_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (PreviewImage.ActualWidth <= 1 || PreviewImage.ActualHeight <= 1 || _srcWidth <= 0) return;

        _isDragging = true;
        _dragStart = ClampToImage(e.GetPosition(PreviewImage));
        StageGrid.CaptureMouse();
    }

    private void Stage_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDragging || PreviewImage.ActualWidth <= 1 || PreviewImage.ActualHeight <= 1) return;

        Point cur = ClampToImage(e.GetPosition(PreviewImage));
        double x = Math.Min(_dragStart.X, cur.X);
        double y = Math.Min(_dragStart.Y, cur.Y);
        double w = Math.Abs(cur.X - _dragStart.X);
        double h = Math.Abs(cur.Y - _dragStart.Y);

        if (w >= 4 && h >= 4)
        {
            _selectedCrop = new CropRegion
            {
                X = (int)Math.Round(x * _srcWidth / PreviewImage.ActualWidth),
                Y = (int)Math.Round(y * _srcHeight / PreviewImage.ActualHeight),
                Width = (int)Math.Round(w * _srcWidth / PreviewImage.ActualWidth),
                Height = (int)Math.Round(h * _srcHeight / PreviewImage.ActualHeight)
            };
            UpdateSelectionVisual();
        }
    }

    private void Stage_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging) return;
        _isDragging = false;
        StageGrid.ReleaseMouseCapture();
        UpdateSelectionVisual();
    }

    private Point ClampToImage(Point p)
    {
        return new Point(
            Math.Clamp(p.X, 0, PreviewImage.ActualWidth),
            Math.Clamp(p.Y, 0, PreviewImage.ActualHeight));
    }

    private void UpdateSelectionVisual()
    {
        double imgW = PreviewImage.ActualWidth;
        double imgH = PreviewImage.ActualHeight;
        if (imgW <= 1 || imgH <= 1 || _srcWidth <= 0 || _srcHeight <= 0)
        {
            SelectionRect.Visibility = Visibility.Collapsed;
            DimBadge.Visibility = Visibility.Collapsed;
            DimPath.Data = null;
            return;
        }

        OverlayCanvas.Width = imgW;
        OverlayCanvas.Height = imgH;

        if (!_selectedCrop.IsValid)
        {
            SelectionRect.Visibility = Visibility.Collapsed;
            DimBadge.Visibility = Visibility.Collapsed;
            DimPath.Data = null;
            CoordsText.Text = $"Crop: Full window ({_srcWidth} × {_srcHeight} px)";
            return;
        }

        double rx = _selectedCrop.X * imgW / _srcWidth;
        double ry = _selectedCrop.Y * imgH / _srcHeight;
        double rw = _selectedCrop.Width * imgW / _srcWidth;
        double rh = _selectedCrop.Height * imgH / _srcHeight;

        rx = Math.Clamp(rx, 0, imgW);
        ry = Math.Clamp(ry, 0, imgH);
        rw = Math.Clamp(rw, 1, imgW - rx);
        rh = Math.Clamp(rh, 1, imgH - ry);

        var outer = new RectangleGeometry(new Rect(0, 0, imgW, imgH));
        var inner = new RectangleGeometry(new Rect(rx, ry, rw, rh));
        DimPath.Data = new CombinedGeometry(GeometryCombineMode.Exclude, outer, inner);

        Canvas.SetLeft(SelectionRect, rx);
        Canvas.SetTop(SelectionRect, ry);
        SelectionRect.Width = rw;
        SelectionRect.Height = rh;
        SelectionRect.Visibility = Visibility.Visible;

        DimBadgeText.Text = $"{_selectedCrop.Width} × {_selectedCrop.Height}";
        double badgeY = ry >= 24 ? ry - 22 : ry + 4;
        double badgeX = Math.Clamp(rx, 2, Math.Max(2, imgW - 95));
        Canvas.SetLeft(DimBadge, badgeX);
        Canvas.SetTop(DimBadge, badgeY);
        DimBadge.Visibility = Visibility.Visible;

        CoordsText.Text = $"Crop: {_selectedCrop.Width} × {_selectedCrop.Height} px at ({_selectedCrop.X}, {_selectedCrop.Y})";
    }

    private void RefreshPreview_Click(object sender, RoutedEventArgs e) => CaptureAndShow();

    private void ResetFull_Click(object sender, RoutedEventArgs e)
    {
        _selectedCrop = new CropRegion();
        UpdateSelectionVisual();
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
