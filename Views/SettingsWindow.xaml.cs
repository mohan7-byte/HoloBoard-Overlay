using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using HoloBoardOverlay.Controls;
using HoloBoardOverlay.Models;
using HoloBoardOverlay.Services;
using Microsoft.Win32;

namespace HoloBoardOverlay.Views;

public partial class SettingsWindow : Window
{
    private readonly AppSettings _settings;
    private readonly SettingsService _settingsService;
    private readonly OverlayWindow _overlayWindow;
    private readonly AiSegmentationService _aiService;
    private readonly DispatcherTimer _telemetryTimer;
    private readonly DispatcherTimer _saveDebounceTimer;
    private readonly Process _selfProcess = Process.GetCurrentProcess();
    private readonly SolidColorBrush _domSwatchBrush = new(Color.FromRgb(20, 24, 30));

    private TimeSpan _prevCpuTime;
    private DateTime _prevWallTime;
    private List<WindowInfo> _windows = new();
    private WindowInfo? _selectedWindow;
    private bool _loadingUi = true;
    private bool _allowClose;
    private HotkeyAction? _rebindingAction;

    public event Action? HotkeysRebindRequested;
    public event Action? StateChangedForTray;
    public event Action? ExitRequested;

    public SettingsWindow(
        AppSettings settings,
        SettingsService settingsService,
        OverlayWindow overlayWindow,
        AiSegmentationService aiService,
        bool aiCrashRecovered)
    {
        _settings = settings;
        _settingsService = settingsService;
        _overlayWindow = overlayWindow;
        _aiService = aiService;

        InitializeComponent();

        _prevCpuTime = _selfProcess.TotalProcessorTime;
        _prevWallTime = DateTime.UtcNow;
        DomColorSwatch.Background = _domSwatchBrush;

        _saveDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _saveDebounceTimer.Tick += (_, _) =>
        {
            _saveDebounceTimer.Stop();
            _settingsService.Save(_settings);
        };

        _telemetryTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
        _telemetryTimer.Tick += TelemetryTimer_Tick;

        _overlayWindow.GeometryChanged += () => ScheduleSave();
        _aiService.StatusChanged += msg =>
            Dispatcher.BeginInvoke(new Action(() => AiStatusText.Text = msg));

        LoadSettingsIntoUi();
        RefreshWindowList(selectSavedMatch: true);

        if (!_aiService.CpuSupportsAvx2)
        {
            Avx2WarningText.Visibility = Visibility.Visible;
        }

        if (aiCrashRecovered)
        {
            AiStatusText.Text =
                "AI mode crashed on previous run (likely CPU lacks AVX2) and was safely disabled. Use Motion-Fade + Pure Ink instead.";
            AiStatusText.Foreground = (Brush)FindResource("WarningBrush");
        }
        else if (!_settings.AiTeacherEnabled && _aiService.HasValidModel(_settings.AiModelPath))
        {
            AiStatusText.Text = "OFF — model ready locally";
        }

        _telemetryTimer.Start();
    }

    public void AllowClose() => _allowClose = true;

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            Hide();
            if (Application.Current is App app)
            {
                app.NotifyTrayMinimized();
            }
            return;
        }

        _telemetryTimer.Stop();
        _saveDebounceTimer.Stop();
        base.OnClosing(e);
    }

    private void LoadSettingsIntoUi()
    {
        _loadingUi = true;

        CaptureFpsSlider.Value = _settings.CaptureFps;
        MasterOpacitySlider.Value = Math.Round(_settings.MasterOpacity * 100.0);

        foreach (ComboBoxItem item in FilterModeCombo.Items)
        {
            if (item.Tag is string tag && tag == _settings.FilterMode.ToString())
            {
                FilterModeCombo.SelectedItem = item;
                break;
            }
        }

        FreezeDomCheck.IsChecked = _settings.FreezeDominantColor;
        DomRefreshSlider.Value = _settings.DominantRefreshSeconds;
        DomToleranceSlider.Value = _settings.DominantTolerance;
        DomFeatherSlider.Value = _settings.DominantFeather;

        InkThresholdSlider.Value = _settings.InkThreshold;
        InkRadiusSlider.Value = _settings.InkStrokeRadius;
        InkBoostSlider.Value = _settings.InkContrastBoost;

        MotionFadeCheck.IsChecked = _settings.MotionFadeEnabled;
        MotionSensSlider.Value = _settings.MotionSensitivity;
        MotionOpacitySlider.Value = Math.Round(_settings.MotionFadeOpacity * 100.0);
        MotionRecoverySlider.Value = _settings.MotionRecoverySeconds;

        AiEnableCheck.IsChecked = _settings.AiTeacherEnabled;
        AiFpsSlider.Value = _settings.AiTeacherFps;
        AiOpacitySlider.Value = Math.Round(_settings.AiTeacherOpacity * 100.0);

        ForceFieldCheck.IsChecked = _settings.ForceFieldEnabled;
        FfRadiusSlider.Value = _settings.ForceFieldRadius;
        FfOpacitySlider.Value = Math.Round(_settings.ForceFieldOpacity * 100.0);
        FfSoftnessSlider.Value = Math.Round(_settings.ForceFieldSoftness * 100.0);

        UpdateReadouts();
        UpdateCropSummary();
        UpdateModePanelStates();
        RefreshQuickControls();
        UpdateHotkeyLabels();

        _loadingUi = false;
    }

    public void RefreshQuickControls()
    {
        bool prev = _loadingUi;
        _loadingUi = true;

        GhostToggleBtn.Content = _settings.GhostMode ? "Ghost: ON" : "Edit Mode";
        GhostToggleBtn.Style = (Style)FindResource(_settings.GhostMode ? "AccentButton" : "DarkButton");
        OverlayToggleBtn.Content = _settings.OverlayVisible ? "Hide Overlay" : "Show Overlay";
        MotionFadeCheck.IsChecked = _settings.MotionFadeEnabled;

        foreach (ComboBoxItem item in FilterModeCombo.Items)
        {
            if (item.Tag is string tag && tag == _settings.FilterMode.ToString())
            {
                FilterModeCombo.SelectedItem = item;
                break;
            }
        }
        UpdateModePanelStates();

        _loadingUi = prev;
    }

    private void UpdateModePanelStates()
    {
        bool domActive = _settings.FilterMode is SmartFilterMode.AutoDominant or SmartFilterMode.DominantAndPureInk;
        bool inkActive = _settings.FilterMode is SmartFilterMode.PureInk or SmartFilterMode.DominantAndPureInk;
        ModeAPanel.Opacity = domActive ? 1.0 : 0.45;
        ModeBPanel.Opacity = inkActive ? 1.0 : 0.45;
    }

    private void UpdateReadouts()
    {
        CaptureFpsVal.Text = $"{(int)CaptureFpsSlider.Value} FPS";
        MasterOpacityVal.Text = $"{(int)MasterOpacitySlider.Value}%";
        DomRefreshVal.Text = $"{(int)DomRefreshSlider.Value}s";
        DomToleranceVal.Text = $"{(int)DomToleranceSlider.Value}";
        DomFeatherVal.Text = $"{(int)DomFeatherSlider.Value}";
        InkThresholdVal.Text = $"{(int)InkThresholdSlider.Value}";
        InkRadiusVal.Text = $"{(int)InkRadiusSlider.Value} px";
        InkBoostVal.Text = $"{InkBoostSlider.Value:F1}x";
        MotionSensVal.Text = $"{(int)MotionSensSlider.Value}";
        MotionOpacityVal.Text = $"{(int)MotionOpacitySlider.Value}%";
        MotionRecoveryVal.Text = $"{MotionRecoverySlider.Value:F1}s";
        AiFpsVal.Text = $"{(int)AiFpsSlider.Value} FPS";
        AiOpacityVal.Text = $"{(int)AiOpacitySlider.Value}%";
        FfRadiusVal.Text = $"{(int)FfRadiusSlider.Value} px";
        FfOpacityVal.Text = $"{(int)FfOpacitySlider.Value}%";
        FfSoftnessVal.Text = $"{(int)FfSoftnessSlider.Value}%";
    }

    private void UpdateCropSummary()
    {
        CropSummaryText.Text = _settings.Crop.IsValid
            ? $"{_settings.Crop.Width}×{_settings.Crop.Height} @ ({_settings.Crop.X},{_settings.Crop.Y})"
            : "Full window";
    }

    private void RefreshWindowList(bool selectSavedMatch)
    {
        IntPtr prevHandle = _selectedWindow?.Handle ?? IntPtr.Zero;
        _windows = WindowEnumerator.GetCapturableWindows(_overlayWindow.Handle);

        _loadingUi = true;
        WindowCombo.ItemsSource = _windows;

        WindowInfo? toSelect = null;
        if (prevHandle != IntPtr.Zero)
        {
            toSelect = _windows.FirstOrDefault(w => w.Handle == prevHandle);
        }
        if (toSelect is null && selectSavedMatch)
        {
            toSelect = WindowEnumerator.FindBestMatch(_windows, _settings.TargetWindowTitle, _settings.TargetProcessName);
        }

        if (toSelect is not null)
        {
            WindowCombo.SelectedItem = toSelect;
            _selectedWindow = toSelect;
            _overlayWindow.SetTargetWindow(toSelect.Handle);
        }
        else
        {
            WindowCombo.SelectedItem = null;
            _selectedWindow = null;
            _overlayWindow.SetTargetWindow(IntPtr.Zero);
        }

        _loadingUi = false;
    }

    private void WindowCombo_DropDownOpened(object? sender, EventArgs e)
    {
        RefreshWindowList(selectSavedMatch: false);
    }

    private void RefreshWindows_Click(object sender, RoutedEventArgs e)
    {
        RefreshWindowList(selectSavedMatch: _selectedWindow is null);
    }

    private void WindowCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingUi || !IsInitialized) return;
        if (WindowCombo.SelectedItem is WindowInfo info)
        {
            _selectedWindow = info;
            _settings.TargetWindowTitle = info.Title;
            _settings.TargetProcessName = info.ProcessName;
            _overlayWindow.SetTargetWindow(info.Handle);
            ScheduleSave();
        }
    }

    private void SelectCrop_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedWindow is null)
        {
            MessageBox.Show(this, "Select a target YouTube/browser window first.", "HoloBoard Overlay",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var selector = new CropSelectorWindow(_selectedWindow.Handle, _settings.Crop)
        {
            Owner = this
        };

        if (selector.ShowDialog() == true)
        {
            _settings.Crop = selector.SelectedCrop;
            UpdateCropSummary();
            _overlayWindow.SyncSettings();
            _overlayWindow.RequestDominantRefresh();
            ScheduleSave();
        }
    }

    private void ResetCrop_Click(object sender, RoutedEventArgs e)
    {
        _settings.Crop = new CropRegion();
        UpdateCropSummary();
        _overlayWindow.SyncSettings();
        _overlayWindow.RequestDominantRefresh();
        ScheduleSave();
    }

    private void GhostToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        _overlayWindow.SetGhostMode(!_settings.GhostMode);
        RefreshQuickControls();
        StateChangedForTray?.Invoke();
        ScheduleSave();
    }

    private void OverlayToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        _overlayWindow.SetOverlayVisibility(!_settings.OverlayVisible);
        RefreshQuickControls();
        StateChangedForTray?.Invoke();
        ScheduleSave();
    }

    private void FilterModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingUi || !IsInitialized) return;
        if (FilterModeCombo.SelectedItem is ComboBoxItem item &&
            item.Tag is string tag &&
            Enum.TryParse<SmartFilterMode>(tag, out var mode))
        {
            _settings.FilterMode = mode;
            UpdateModePanelStates();
            _overlayWindow.SyncSettings();
            _overlayWindow.RequestDominantRefresh();
            StateChangedForTray?.Invoke();
            ScheduleSave();
        }
    }

    private void SettingSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loadingUi || !IsInitialized) return;

        _settings.CaptureFps = (int)Math.Round(CaptureFpsSlider.Value);
        _settings.MasterOpacity = MasterOpacitySlider.Value / 100.0;
        _settings.DominantRefreshSeconds = DomRefreshSlider.Value;
        _settings.DominantTolerance = (int)Math.Round(DomToleranceSlider.Value);
        _settings.DominantFeather = (int)Math.Round(DomFeatherSlider.Value);
        _settings.InkThreshold = (int)Math.Round(InkThresholdSlider.Value);
        _settings.InkStrokeRadius = (int)Math.Round(InkRadiusSlider.Value);
        _settings.InkContrastBoost = Math.Round(InkBoostSlider.Value, 1);
        _settings.MotionSensitivity = (int)Math.Round(MotionSensSlider.Value);
        _settings.MotionFadeOpacity = MotionOpacitySlider.Value / 100.0;
        _settings.MotionRecoverySeconds = Math.Round(MotionRecoverySlider.Value, 1);
        _settings.AiTeacherFps = (int)Math.Round(AiFpsSlider.Value);
        _settings.AiTeacherOpacity = AiOpacitySlider.Value / 100.0;
        _settings.ForceFieldRadius = (int)Math.Round(FfRadiusSlider.Value);
        _settings.ForceFieldOpacity = FfOpacitySlider.Value / 100.0;
        _settings.ForceFieldSoftness = FfSoftnessSlider.Value / 100.0;

        UpdateReadouts();
        _overlayWindow.SyncSettings();
        if (_settings.AiTeacherEnabled)
        {
            _aiService.Configure(true, _settings.AiTeacherFps, _settings.AiModelPath);
        }
        ScheduleSave();
    }

    private void FreezeDomCheck_Click(object sender, RoutedEventArgs e)
    {
        bool freeze = FreezeDomCheck.IsChecked == true;
        _settings.FreezeDominantColor = freeze;
        if (freeze)
        {
            var (r, g, b) = _overlayWindow.DetectedDominantColor;
            _settings.FrozenDomR = r;
            _settings.FrozenDomG = g;
            _settings.FrozenDomB = b;
        }
        _overlayWindow.SyncSettings();
        ScheduleSave();
    }

    private void RefreshDominant_Click(object sender, RoutedEventArgs e)
    {
        _overlayWindow.RequestDominantRefresh();
        if (_settings.FreezeDominantColor)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                var (r, g, b) = _overlayWindow.DetectedDominantColor;
                _settings.FrozenDomR = r;
                _settings.FrozenDomG = g;
                _settings.FrozenDomB = b;
                _overlayWindow.SyncSettings();
                ScheduleSave();
            }), DispatcherPriority.Background);
        }
    }

    private void MotionFadeCheck_Click(object sender, RoutedEventArgs e)
    {
        _settings.MotionFadeEnabled = MotionFadeCheck.IsChecked == true;
        _overlayWindow.SyncSettings();
        StateChangedForTray?.Invoke();
        ScheduleSave();
    }

    private void ForceFieldCheck_Click(object sender, RoutedEventArgs e)
    {
        _settings.ForceFieldEnabled = ForceFieldCheck.IsChecked == true;
        _overlayWindow.SyncSettings();
        ScheduleSave();
    }

    private void AiEnableCheck_Click(object sender, RoutedEventArgs e)
    {
        bool enable = AiEnableCheck.IsChecked == true;
        if (enable && !_aiService.HasValidModel(_settings.AiModelPath))
        {
            AiEnableCheck.IsChecked = false;
            _settings.AiTeacherEnabled = false;
            AiStatusText.Text = "Model not found yet — click 'Download Model' or 'Load Local .onnx'.";
            return;
        }

        _settings.AiTeacherEnabled = enable;
        _overlayWindow.SyncSettings();
        _aiService.Configure(enable, _settings.AiTeacherFps, _settings.AiModelPath);
        ScheduleSave();
    }

    private async void DownloadModel_Click(object sender, RoutedEventArgs e)
    {
        DownloadModelBtn.IsEnabled = false;
        ModelDownloadProgress.Value = 0;
        ModelDownloadProgress.Visibility = Visibility.Visible;
        AiStatusText.Foreground = (Brush)FindResource("TextSecondaryBrush");

        var progress = new Progress<double>(p => ModelDownloadProgress.Value = p);
        var (success, pathOrError) = await _aiService.DownloadDefaultModelAsync(progress);

        ModelDownloadProgress.Visibility = Visibility.Collapsed;
        DownloadModelBtn.IsEnabled = true;

        if (success)
        {
            _settings.AiModelPath = pathOrError;
            ScheduleSave();
            if (_settings.AiTeacherEnabled)
            {
                _aiService.Configure(true, _settings.AiTeacherFps, _settings.AiModelPath);
            }
        }
        else
        {
            AiStatusText.Foreground = (Brush)FindResource("DangerBrush");
            AiStatusText.Text = $"Download failed: {pathOrError}";
        }
    }

    private void LoadLocalModel_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select Selfie Segmentation ONNX Model",
            Filter = "ONNX Model (*.onnx)|*.onnx|All Files (*.*)|*.*",
            InitialDirectory = System.IO.Directory.Exists(SettingsService.ModelsDirectory)
                ? SettingsService.ModelsDirectory
                : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        };

        if (dlg.ShowDialog(this) == true)
        {
            _settings.AiModelPath = dlg.FileName;
            AiStatusText.Foreground = (Brush)FindResource("TextSecondaryBrush");
            AiStatusText.Text = $"Loaded path: {System.IO.Path.GetFileName(dlg.FileName)}";
            ScheduleSave();
            if (_settings.AiTeacherEnabled)
            {
                _aiService.Configure(true, _settings.AiTeacherFps, _settings.AiModelPath);
            }
        }
    }

    // --- Hotkeys ---
    private void UpdateHotkeyLabels()
    {
        HkGhostBtn.Content = _settings.HotkeyToggleGhost.ToDisplayString();
        HkOverlayBtn.Content = _settings.HotkeyToggleOverlay.ToDisplayString();
        HkInkBtn.Content = _settings.HotkeyTogglePureInk.ToDisplayString();
        HkMotionBtn.Content = _settings.HotkeyToggleMotionFade.ToDisplayString();
        HkSettingsBtn.Content = _settings.HotkeyToggleSettings.ToDisplayString();
    }

    public void UpdateHotkeyStatus(IReadOnlyDictionary<HotkeyAction, bool> status)
    {
        SetDot(HkGhostDot, status.GetValueOrDefault(HotkeyAction.ToggleGhost));
        SetDot(HkOverlayDot, status.GetValueOrDefault(HotkeyAction.ToggleOverlay));
        SetDot(HkInkDot, status.GetValueOrDefault(HotkeyAction.TogglePureInk));
        SetDot(HkMotionDot, status.GetValueOrDefault(HotkeyAction.ToggleMotionFade));
        SetDot(HkSettingsDot, status.GetValueOrDefault(HotkeyAction.ToggleSettings));
    }

    private void SetDot(Ellipse dot, bool ok)
    {
        dot.Fill = (Brush)FindResource(ok ? "SuccessBrush" : "WarningBrush");
        dot.ToolTip = ok ? "Registered globally" : "Failed — hotkey already in use by another app";
    }

    private void HotkeyBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag && Enum.TryParse<HotkeyAction>(tag, out var action))
        {
            UpdateHotkeyLabels();
            _rebindingAction = action;
            btn.Content = "Press keys...";
            btn.Focus();
        }
    }

    private void HotkeyBtn_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_rebindingAction is null) return;
        e.Handled = true;

        Key key = (e.Key == Key.System) ? e.SystemKey : e.Key;
        if (key == Key.Escape)
        {
            _rebindingAction = null;
            UpdateHotkeyLabels();
            return;
        }

        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or
            Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin)
        {
            return;
        }

        ModifierKeys mods = Keyboard.Modifiers;
        bool ctrl = (mods & ModifierKeys.Control) != 0;
        bool shift = (mods & ModifierKeys.Shift) != 0;
        bool alt = (mods & ModifierKeys.Alt) != 0;
        if (!ctrl && !shift && !alt)
        {
            return; // Require at least one modifier so typing never collides.
        }

        int vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk <= 0) return;

        var binding = new HotkeyBinding(ctrl, shift, alt, vk);
        switch (_rebindingAction.Value)
        {
            case HotkeyAction.ToggleGhost: _settings.HotkeyToggleGhost = binding; break;
            case HotkeyAction.ToggleOverlay: _settings.HotkeyToggleOverlay = binding; break;
            case HotkeyAction.TogglePureInk: _settings.HotkeyTogglePureInk = binding; break;
            case HotkeyAction.ToggleMotionFade: _settings.HotkeyToggleMotionFade = binding; break;
            case HotkeyAction.ToggleSettings: _settings.HotkeyToggleSettings = binding; break;
        }

        _rebindingAction = null;
        UpdateHotkeyLabels();
        HotkeysRebindRequested?.Invoke();
        ScheduleSave();
    }

    private void ResetHotkeys_Click(object sender, RoutedEventArgs e)
    {
        _rebindingAction = null;
        _settings.HotkeyToggleGhost = new HotkeyBinding(true, true, false, 0x47);
        _settings.HotkeyToggleOverlay = new HotkeyBinding(true, true, false, 0x48);
        _settings.HotkeyTogglePureInk = new HotkeyBinding(true, true, false, 0x49);
        _settings.HotkeyToggleMotionFade = new HotkeyBinding(true, true, false, 0x4D);
        _settings.HotkeyToggleSettings = new HotkeyBinding(true, true, false, 0x53);
        UpdateHotkeyLabels();
        HotkeysRebindRequested?.Invoke();
        ScheduleSave();
    }

    private void TelemetryTimer_Tick(object? sender, EventArgs e)
    {
        _selfProcess.Refresh();
        var now = DateTime.UtcNow;
        var cpu = _selfProcess.TotalProcessorTime;
        double wallMs = (now - _prevWallTime).TotalMilliseconds;
        double cpuPct = 0;
        if (wallMs > 10)
        {
            cpuPct = ((cpu - _prevCpuTime).TotalMilliseconds / (wallMs * Environment.ProcessorCount)) * 100.0;
            cpuPct = Math.Clamp(cpuPct, 0.0, 100.0);
        }
        _prevCpuTime = cpu;
        _prevWallTime = now;

        double ramMb = _selfProcess.WorkingSet64 / (1024.0 * 1024.0);
        double fps = _overlayWindow.MeasuredCaptureFps;
        TelemetryText.Text = $"CPU: {cpuPct:F1}%  •  RAM: {ramMb:F0} MB  •  Cap: {fps:F1} FPS  •  FF: 30 FPS";
        CaptureStatusText.Text = _overlayWindow.CaptureStatus;

        var (dr, dg, db) = _overlayWindow.DetectedDominantColor;
        _domSwatchBrush.Color = Color.FromRgb(dr, dg, db);
        DomColorHex.Text = $"#{dr:X2}{dg:X2}{db:X2}";
    }

    private void ScheduleSave()
    {
        _saveDebounceTimer.Stop();
        _saveDebounceTimer.Start();
    }

    private void HideToTray_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        if (Application.Current is App app)
        {
            app.NotifyTrayMinimized();
        }
    }

    private void Exit_Click(object sender, RoutedEventArgs e)
    {
        ExitRequested?.Invoke();
    }
}
