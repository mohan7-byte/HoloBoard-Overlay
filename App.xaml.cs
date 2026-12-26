using System;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using HoloBoardOverlay.Controls;
using HoloBoardOverlay.Models;
using HoloBoardOverlay.Services;
using HoloBoardOverlay.Views;

namespace HoloBoardOverlay;

public partial class App : Application
{
    private Mutex? _singleInstanceMutex;
    private SettingsService _settingsService = null!;
    private AppSettings _settings = null!;
    private AiSegmentationService _aiService = null!;
    private OverlayWindow _overlayWindow = null!;
    private SettingsWindow _settingsWindow = null!;
    private HotkeyService _hotkeyService = null!;
    private TrayIconService _trayService = null!;
    private bool _aiCrashRecovered;
    private bool _isExiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += App_DispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;

        _singleInstanceMutex = new Mutex(true, @"Local\HoloBoardOverlay_SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            MessageBox.Show(
                "HoloBoard Overlay is already running.\nCheck the system tray or press Ctrl + Shift + S.",
                "HoloBoard Overlay",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown();
            return;
        }

        _settingsService = new SettingsService();
        _settings = _settingsService.Load();

        // Check crash-guard sentinel in case a previous ONNX init hit native STATUS_ILLEGAL_INSTRUCTION.
        if (AiSegmentationService.CheckAndClearCrashGuard())
        {
            _settings.AiTeacherEnabled = false;
            _settingsService.Save(_settings);
            _aiCrashRecovered = true;
        }

        _aiService = new AiSegmentationService();
        _overlayWindow = new OverlayWindow(_settings, _aiService);
        _settingsWindow = new SettingsWindow(_settings, _settingsService, _overlayWindow, _aiService, _aiCrashRecovered);

        // Ensure SettingsWindow has an HWND right away so global hotkeys work even while hidden in tray.
        var settingsHwnd = new WindowInteropHelper(_settingsWindow).EnsureHandle();

        _hotkeyService = new HotkeyService();
        _hotkeyService.Attach(settingsHwnd);
        _hotkeyService.RegisterAll(_settings);
        _hotkeyService.HotkeyPressed += OnHotkeyPressed;

        _trayService = new TrayIconService();
        _trayService.ToggleSettingsRequested += ToggleSettingsVisibility;
        _trayService.ToggleGhostRequested += ToggleGhostMode;
        _trayService.ToggleOverlayRequested += ToggleOverlayVisibility;
        _trayService.TogglePureInkRequested += TogglePureInkMode;
        _trayService.ToggleMotionFadeRequested += ToggleMotionFade;
        _trayService.ExitRequested += ExitApplication;

        _settingsWindow.HotkeysRebindRequested += () =>
        {
            _hotkeyService.RegisterAll(_settings);
            _settingsWindow.UpdateHotkeyStatus(_hotkeyService.RegistrationStatus);
        };
        _settingsWindow.StateChangedForTray += SyncTrayState;
        _settingsWindow.ExitRequested += ExitApplication;

        _overlayWindow.LockRequested += () => SetGhostMode(true);

        _settingsWindow.UpdateHotkeyStatus(_hotkeyService.RegistrationStatus);

        if (_settings.OverlayVisible)
        {
            _overlayWindow.Show();
        }

        if (_settings.AiTeacherEnabled)
        {
            _aiService.Configure(true, _settings.AiTeacherFps, _settings.AiModelPath);
        }

        _settingsWindow.Show();
        _settingsWindow.Activate();
        SyncTrayState();
    }

    private void OnHotkeyPressed(HotkeyAction action)
    {
        switch (action)
        {
            case HotkeyAction.ToggleGhost:
                ToggleGhostMode();
                break;
            case HotkeyAction.ToggleOverlay:
                ToggleOverlayVisibility();
                break;
            case HotkeyAction.TogglePureInk:
                TogglePureInkMode();
                break;
            case HotkeyAction.ToggleMotionFade:
                ToggleMotionFade();
                break;
            case HotkeyAction.ToggleSettings:
                ToggleSettingsVisibility();
                break;
        }
    }

    private void ToggleGhostMode() => SetGhostMode(!_settings.GhostMode);

    private void SetGhostMode(bool ghost)
    {
        _overlayWindow.SetGhostMode(ghost);
        _settingsWindow.RefreshQuickControls();
        _settingsService.Save(_settings);
        SyncTrayState();
    }

    private void ToggleOverlayVisibility()
    {
        _overlayWindow.SetOverlayVisibility(!_settings.OverlayVisible);
        _settingsWindow.RefreshQuickControls();
        _settingsService.Save(_settings);
        SyncTrayState();
    }

    private void TogglePureInkMode()
    {
        _settings.FilterMode = _settings.FilterMode == SmartFilterMode.PureInk
            ? SmartFilterMode.AutoDominant
            : SmartFilterMode.PureInk;
        _overlayWindow.SyncSettings();
        _settingsWindow.RefreshQuickControls();
        _settingsService.Save(_settings);
        SyncTrayState();
    }

    private void ToggleMotionFade()
    {
        _settings.MotionFadeEnabled = !_settings.MotionFadeEnabled;
        _overlayWindow.SyncSettings();
        _settingsWindow.RefreshQuickControls();
        _settingsService.Save(_settings);
        SyncTrayState();
    }

    private void ToggleSettingsVisibility()
    {
        if (_settingsWindow.IsVisible && _settingsWindow.WindowState != WindowState.Minimized)
        {
            _settingsWindow.Hide();
        }
        else
        {
            _settingsWindow.Show();
            _settingsWindow.WindowState = WindowState.Normal;
            _settingsWindow.Activate();
        }
    }

    private void SyncTrayState()
    {
        bool pureInk = _settings.FilterMode is SmartFilterMode.PureInk or SmartFilterMode.DominantAndPureInk;
        _trayService.UpdateMenuState(_settings.GhostMode, _settings.OverlayVisible, pureInk, _settings.MotionFadeEnabled);
    }

    public void NotifyTrayMinimized()
    {
        if (!_settings.TrayBalloonShown)
        {
            _settings.TrayBalloonShown = true;
            _settingsService.Save(_settings);
            _trayService.ShowBalloon(
                "HoloBoard Overlay",
                "Still running in the system tray. Press Ctrl+Shift+S to reopen Settings.");
        }
    }

    private void ExitApplication()
    {
        if (_isExiting) return;
        _isExiting = true;

        _settingsService.Save(_settings);
        _hotkeyService.Dispose();
        _trayService.Dispose();
        _overlayWindow.Shutdown();
        _aiService.Dispose();

        _settingsWindow.AllowClose();
        _settingsWindow.Close();
        _overlayWindow.Close();

        _singleInstanceMutex?.ReleaseMutex();
        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;

        Shutdown();
    }

    private void App_DispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogCrash("UI Exception", e.Exception);
        MessageBox.Show(
            $"HoloBoard Overlay encountered an error:\n\n{e.Exception.Message}\n\nDetails logged to %LocalAppData%\\HoloBoardOverlay\\crash.log",
            "HoloBoard Overlay — Error",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }

    private void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            LogCrash("Fatal Exception", ex);
        }
    }

    private static void LogCrash(string kind, Exception ex)
    {
        try
        {
            Directory.CreateDirectory(SettingsService.AppDataDirectory);
            var path = Path.Combine(SettingsService.AppDataDirectory, "crash.log");
            File.AppendAllText(path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {kind}\n{ex}\n\n");
        }
        catch { }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (!_isExiting)
        {
            _settingsService?.Save(_settings);
            _hotkeyService?.Dispose();
            _trayService?.Dispose();
            _overlayWindow?.Shutdown();
            _aiService?.Dispose();
            _singleInstanceMutex?.Dispose();
        }
        base.OnExit(e);
    }
}
