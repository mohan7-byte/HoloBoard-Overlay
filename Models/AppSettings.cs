using System.Text.Json.Serialization;

namespace HoloBoardOverlay.Models;

public enum SmartFilterMode
{
    None = 0,
    AutoDominant = 1,
    PureInk = 2,
    DominantAndPureInk = 3
}

public sealed class HotkeyBinding
{
    public bool Control { get; set; } = true;
    public bool Shift { get; set; } = true;
    public bool Alt { get; set; } = false;
    public int VirtualKey { get; set; }

    public HotkeyBinding() { }

    public HotkeyBinding(bool control, bool shift, bool alt, int virtualKey)
    {
        Control = control;
        Shift = shift;
        Alt = alt;
        VirtualKey = virtualKey;
    }

    public uint GetModifiers()
    {
        uint mod = 0x4000; // MOD_NOREPEAT
        if (Control) mod |= 0x0002; // MOD_CONTROL
        if (Shift) mod |= 0x0004;   // MOD_SHIFT
        if (Alt) mod |= 0x0001;     // MOD_ALT
        return mod;
    }

    public string ToDisplayString()
    {
        var sb = new System.Text.StringBuilder(32);
        if (Control) sb.Append("Ctrl + ");
        if (Shift) sb.Append("Shift + ");
        if (Alt) sb.Append("Alt + ");
        sb.Append(VirtualKeyToName(VirtualKey));
        return sb.ToString();
    }

    public static string VirtualKeyToName(int vk)
    {
        if (vk >= 0x30 && vk <= 0x39) return ((char)vk).ToString();
        if (vk >= 0x41 && vk <= 0x5A) return ((char)vk).ToString();
        if (vk >= 0x70 && vk <= 0x87) return $"F{vk - 0x6F}";
        return vk switch
        {
            0x20 => "Space",
            0x09 => "Tab",
            0x1B => "Esc",
            0x25 => "Left",
            0x26 => "Up",
            0x27 => "Right",
            0x28 => "Down",
            0x2D => "Ins",
            0x2E => "Del",
            0x24 => "Home",
            0x23 => "End",
            0x21 => "PgUp",
            0x22 => "PgDn",
            0xC0 => "`",
            0xBD => "-",
            0xBB => "=",
            0xDB => "[",
            0xDD => "]",
            0xDC => "\\",
            _ => $"0x{vk:X2}"
        };
    }

    public HotkeyBinding Clone() => new(Control, Shift, Alt, VirtualKey);
}

public sealed class CropRegion
{
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }

    [JsonIgnore]
    public bool IsValid => Width > 16 && Height > 16;

    public CropRegion Clone() => new() { X = X, Y = Y, Width = Width, Height = Height };
}

public sealed class AppSettings
{
    // Target window matching
    public string TargetWindowTitle { get; set; } = string.Empty;
    public string TargetProcessName { get; set; } = string.Empty;
    public CropRegion Crop { get; set; } = new();

    // Overlay window geometry (DIPs) & state
    public double OverlayLeft { get; set; } = 120;
    public double OverlayTop { get; set; } = 80;
    public double OverlayWidth { get; set; } = 800;
    public double OverlayHeight { get; set; } = 450;
    public bool GhostMode { get; set; } = true;
    public bool OverlayVisible { get; set; } = true;

    // Performance & capture
    public int CaptureFps { get; set; } = 15; // 5..30

    // Smart transparency pipeline
    public double MasterOpacity { get; set; } = 0.85; // 0.10..1.00
    public SmartFilterMode FilterMode { get; set; } = SmartFilterMode.AutoDominant;

    // Mode A: Auto Dominant-Color Transparency
    public double DominantRefreshSeconds { get; set; } = 3.0; // 1..15
    public bool FreezeDominantColor { get; set; } = false;
    public int DominantTolerance { get; set; } = 35; // 5..150
    public int DominantFeather { get; set; } = 18;   // 1..80
    public byte FrozenDomR { get; set; } = 20;
    public byte FrozenDomG { get; set; } = 24;
    public byte FrozenDomB { get; set; } = 30;

    // Mode B: Pure Ink Mode (High-Pass)
    public int InkThreshold { get; set; } = 14;         // 2..60
    public int InkStrokeRadius { get; set; } = 10;      // 2..30
    public double InkContrastBoost { get; set; } = 4.5; // 1.0..12.0

    // Mode C: Motion-Fade (Moving Teacher Dimming)
    public bool MotionFadeEnabled { get; set; } = false;
    public int MotionSensitivity { get; set; } = 55;     // 1..100
    public double MotionFadeOpacity { get; set; } = 0.15; // 0.0..0.40
    public double MotionRecoverySeconds { get; set; } = 1.5; // 0.3..10.0

    // Mode D: Optional Tiny Low-FPS AI Teacher Ghosting
    public bool AiTeacherEnabled { get; set; } = false;
    public int AiTeacherFps { get; set; } = 3;           // 1..5
    public double AiTeacherOpacity { get; set; } = 0.12; // 0.0..0.40
    public string AiModelPath { get; set; } = string.Empty;

    // Pen Force-Field (Stylus/Cursor Repellent Zone)
    public bool ForceFieldEnabled { get; set; } = true;
    public int ForceFieldRadius { get; set; } = 180;         // 50..450
    public double ForceFieldOpacity { get; set; } = 0.0;     // 0.0..0.50
    public double ForceFieldSoftness { get; set; } = 0.55;   // 0.0..1.0

    // Global hotkeys (virtual keys: G=0x47, H=0x48, I=0x49, M=0x4D, S=0x53)
    public HotkeyBinding HotkeyToggleGhost { get; set; } = new(true, true, false, 0x47);
    public HotkeyBinding HotkeyToggleOverlay { get; set; } = new(true, true, false, 0x48);
    public HotkeyBinding HotkeyTogglePureInk { get; set; } = new(true, true, false, 0x49);
    public HotkeyBinding HotkeyToggleMotionFade { get; set; } = new(true, true, false, 0x4D);
    public HotkeyBinding HotkeyToggleSettings { get; set; } = new(true, true, false, 0x53);

    // UI hint flag
    public bool TrayBalloonShown { get; set; } = false;
}
