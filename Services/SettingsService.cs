using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using HoloBoardOverlay.Models;

namespace HoloBoardOverlay.Services;

public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string AppDataDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "HoloBoardOverlay");

    public static string ModelsDirectory { get; } = Path.Combine(AppDataDirectory, "models");

    public static string SettingsFilePath { get; } = Path.Combine(AppDataDirectory, "settings.json");

    public static string AiInitLockPath { get; } = Path.Combine(AppDataDirectory, "ai_init.lock");

    public AppSettings Load()
    {
        try
        {
            Directory.CreateDirectory(AppDataDirectory);
            if (!File.Exists(SettingsFilePath))
            {
                return new AppSettings();
            }

            var json = File.ReadAllText(SettingsFilePath);
            var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            if (loaded is null)
            {
                return new AppSettings();
            }

            Sanitize(loaded);
            return loaded;
        }
        catch
        {
            return new AppSettings();
        }
    }

    public void Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(AppDataDirectory);
            var tmpPath = SettingsFilePath + ".tmp";
            var json = JsonSerializer.Serialize(settings, JsonOptions);
            File.WriteAllText(tmpPath, json);
            File.Move(tmpPath, SettingsFilePath, overwrite: true);
        }
        catch
        {
            // Ignore transient IO failures during auto-save so UI/overlay never interrupts the user.
        }
    }

    private static void Sanitize(AppSettings s)
    {
        s.Crop ??= new CropRegion();
        s.CaptureFps = Math.Clamp(s.CaptureFps, 5, 30);
        s.MasterOpacity = Math.Clamp(s.MasterOpacity, 0.10, 1.0);
        s.DominantRefreshSeconds = Math.Clamp(s.DominantRefreshSeconds, 1.0, 15.0);
        s.DominantTolerance = Math.Clamp(s.DominantTolerance, 5, 150);
        s.DominantFeather = Math.Clamp(s.DominantFeather, 1, 80);
        s.InkThreshold = Math.Clamp(s.InkThreshold, 2, 60);
        s.InkStrokeRadius = Math.Clamp(s.InkStrokeRadius, 2, 30);
        s.InkContrastBoost = Math.Clamp(s.InkContrastBoost, 1.0, 12.0);
        s.MotionSensitivity = Math.Clamp(s.MotionSensitivity, 1, 100);
        s.MotionFadeOpacity = Math.Clamp(s.MotionFadeOpacity, 0.0, 0.40);
        s.MotionRecoverySeconds = Math.Clamp(s.MotionRecoverySeconds, 0.3, 10.0);
        s.AiTeacherFps = Math.Clamp(s.AiTeacherFps, 1, 5);
        s.AiTeacherOpacity = Math.Clamp(s.AiTeacherOpacity, 0.0, 0.40);
        s.ForceFieldRadius = Math.Clamp(s.ForceFieldRadius, 50, 450);
        s.ForceFieldOpacity = Math.Clamp(s.ForceFieldOpacity, 0.0, 0.50);
        s.ForceFieldSoftness = Math.Clamp(s.ForceFieldSoftness, 0.0, 1.0);
        s.OverlayWidth = Math.Clamp(s.OverlayWidth, 160, 3840);
        s.OverlayHeight = Math.Clamp(s.OverlayHeight, 90, 2160);
        s.HotkeyToggleGhost ??= new HotkeyBinding(true, true, false, 0x47);
        s.HotkeyToggleOverlay ??= new HotkeyBinding(true, true, false, 0x48);
        s.HotkeyTogglePureInk ??= new HotkeyBinding(true, true, false, 0x49);
        s.HotkeyToggleMotionFade ??= new HotkeyBinding(true, true, false, 0x4D);
        s.HotkeyToggleSettings ??= new HotkeyBinding(true, true, false, 0x53);
    }
}
