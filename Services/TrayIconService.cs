using System;
using System.IO;
using System.Windows;
using HoloBoardOverlay.Native;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace HoloBoardOverlay.Services;

public sealed class TrayIconService : IDisposable
{
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly Forms.ToolStripMenuItem _ghostItem;
    private readonly Forms.ToolStripMenuItem _overlayItem;
    private readonly Forms.ToolStripMenuItem _pureInkItem;
    private readonly Forms.ToolStripMenuItem _motionItem;
    private Drawing.Icon? _ownedIcon;
    private IntPtr _tempIconHandle;
    private bool _disposed;

    public event Action? ToggleSettingsRequested;
    public event Action? ToggleGhostRequested;
    public event Action? ToggleOverlayRequested;
    public event Action? TogglePureInkRequested;
    public event Action? ToggleMotionFadeRequested;
    public event Action? ExitRequested;

    public TrayIconService()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Show / Hide Settings", null, (_, _) => ToggleSettingsRequested?.Invoke());
        menu.Items.Add(new Forms.ToolStripSeparator());

        _ghostItem = new Forms.ToolStripMenuItem("Ghost Mode (Click-Through)", null, (_, _) => ToggleGhostRequested?.Invoke())
        {
            CheckOnClick = false
        };
        _overlayItem = new Forms.ToolStripMenuItem("Show Overlay", null, (_, _) => ToggleOverlayRequested?.Invoke())
        {
            CheckOnClick = false
        };
        _pureInkItem = new Forms.ToolStripMenuItem("Pure Ink Mode", null, (_, _) => TogglePureInkRequested?.Invoke())
        {
            CheckOnClick = false
        };
        _motionItem = new Forms.ToolStripMenuItem("Motion-Fade (Teacher Dim)", null, (_, _) => ToggleMotionFadeRequested?.Invoke())
        {
            CheckOnClick = false
        };

        menu.Items.Add(_ghostItem);
        menu.Items.Add(_overlayItem);
        menu.Items.Add(_pureInkItem);
        menu.Items.Add(_motionItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit HoloBoard Overlay", null, (_, _) => ExitRequested?.Invoke());

        _notifyIcon = new Forms.NotifyIcon
        {
            Text = "HoloBoard Overlay",
            Icon = LoadAppIcon(),
            ContextMenuStrip = menu,
            Visible = true
        };

        _notifyIcon.DoubleClick += (_, _) => ToggleSettingsRequested?.Invoke();
    }

    public void UpdateMenuState(bool ghostMode, bool overlayVisible, bool pureInkActive, bool motionActive)
    {
        _ghostItem.Checked = ghostMode;
        _overlayItem.Checked = overlayVisible;
        _pureInkItem.Checked = pureInkActive;
        _motionItem.Checked = motionActive;
        _notifyIcon.Text = $"HoloBoard Overlay ({(overlayVisible ? (ghostMode ? "Ghost" : "Edit") : "Hidden")})";
    }

    public void ShowBalloon(string title, string text)
    {
        try
        {
            _notifyIcon.ShowBalloonTip(3000, title, text, Forms.ToolTipIcon.Info);
        }
        catch
        {
            // Ignore balloon notification errors on restricted shells.
        }
    }

    private Drawing.Icon LoadAppIcon()
    {
        try
        {
            var streamInfo = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"));
            if (streamInfo?.Stream is Stream s)
            {
                using (s)
                {
                    _ownedIcon = new Drawing.Icon(s);
                    return _ownedIcon;
                }
            }
        }
        catch
        {
            // Fall through to procedural fallback icon.
        }

        using var bmp = new Drawing.Bitmap(32, 32);
        using (var g = Drawing.Graphics.FromImage(bmp))
        {
            g.Clear(Drawing.Color.Transparent);
            using var bg = new Drawing.SolidBrush(Drawing.Color.FromArgb(240, 18, 22, 32));
            using var pen = new Drawing.Pen(Drawing.Color.FromArgb(255, 0, 212, 255), 3f);
            g.FillRectangle(bg, 2, 4, 28, 24);
            g.DrawRectangle(pen, 2, 4, 28, 24);
            g.FillEllipse(Drawing.Brushes.White, 13, 13, 6, 6);
        }

        _tempIconHandle = bmp.GetHicon();
        _ownedIcon = Drawing.Icon.FromHandle(_tempIconHandle);
        return _ownedIcon;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _ownedIcon?.Dispose();
        if (_tempIconHandle != IntPtr.Zero)
        {
            Win32.DestroyIcon(_tempIconHandle);
            _tempIconHandle = IntPtr.Zero;
        }
    }
}
