# HoloBoard Overlay

An ultra-lightweight **Windows 10/11 (64-bit)** desktop utility built with **C# (.NET 8.0) + WPF + Win32 P/Invoke + unsafe BGRA32 pixel loops**. Designed for students watching YouTube smartboard lectures while taking handwritten notes with a graphics tablet underneath (e.g., **Notastic**).

## Key Features

- **Background Window Capture (`PrintWindow` + `PW_RENDERFULLCONTENT`)** — Captures your Chrome/Edge YouTube lecture even when completely covered behind Notastic. *(Leave the browser open behind Notastic — do **not** minimize it.)*
- **Anti-Recursion Protection** — Applies `SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE)` on the overlay window itself.
- **Interactive Crop Selector** — Drag a rectangle over a live snapshot to capture strictly the smartboard region and cut out browser tabs and YouTube UI.
- **Ghost Mode (Click-Through) & Edit Mode** — Toggles `WS_EX_TRANSPARENT | WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE` dynamically so graphics tablet strokes pass straight through to Notastic without stealing focus.
- **Smart Transparency Pipeline (Per-Pixel Alpha, Zero GC Pressure)**
  - **Master Opacity** (`10%–100%`)
  - **Mode A — Auto Dominant-Color Removal:** Periodically samples a downscaled frame (`1s–15s`, default `3s`, plus Freeze & Manual Refresh) to remove black/white/blue/green/yellow board backgrounds while keeping ink opaque.
  - **Mode B — Pure Ink Mode (High-Pass Filter, Zero AI):** Fast `O(1)` separable sliding-window box blur removes uniform slide backgrounds and flat teacher clothing while keeping handwriting and math strokes crisp.
  - **Mode A + B Combined:** Eliminates both slide background and uniform regions.
  - **Mode C — Motion-Fade (Zero AI):** Compares a `160×90` grayscale frame against a rolling EMA background model (with automatic slide-change reset) to dim the moving teacher while keeping static writing opaque.
  - **Mode D — Optional Low-FPS AI Teacher Ghosting (OFF by default):** Lazy-loaded `Microsoft.ML.OnnxRuntime` CPU EP (1–2 threads, `1–5 FPS`) with a one-click downloader for the ~452 KB MediaPipe Selfie Segmentation ONNX model and local `.onnx` file loader.
- **Always-On Pen Force-Field (30 FPS)** — Uses `GetCursorPos` (works with Windows Ink & Wintab tablets) with a radial LUT and dirty-rect patching to carve a smooth feathered hole right around your stylus tip.
- **Performance Targets (Intel Core i5 3rd Gen / HD 4000 / 8 GB RAM):** Pre-allocated double buffers, decoupled **15 FPS** capture/processing (configurable `5–30 FPS`) and **30 FPS** Pen Force-Field updates, aiming for `< 8% CPU` and `< 70 MB RAM` in all non-AI modes.

> **CPU Note for AI Mode (Mode D):** Official `Microsoft.ML.OnnxRuntime` prebuilt binaries may require AVX2 on some builds. On 3rd Gen Intel Core i5 (Ivy Bridge, AVX1 only), Mode D is OFF by default and protected by a startup crash-guard lock file so the app recovers safely if native initialization fails. **Mode B (Pure Ink) + Mode C (Motion-Fade)** run completely AI-free and use minimal CPU/RAM.

## Download Standalone `.exe` (No .NET Install Required)

1. Go to the **Releases** tab of this repository and open **`latest-build`**.
   - Direct link: `https://github.com/mohan7-byte/HoloBoard-Overlay/releases/tag/latest-build`
2. Download **`HoloBoardOverlay.exe`** (also available as a workflow artifact under **Actions**).
3. Double-click `HoloBoardOverlay.exe` to run. *(Because it is unsigned, Windows SmartScreen may ask — click **More info → Run anyway**.)*

## Quick Start

1. Open your YouTube lecture in Chrome or Edge (do **not** minimize it — just place Notastic on top of it).
2. Launch **HoloBoard Overlay**.
3. Pick the browser window from **Source Window & Crop**, then click **Select Crop Area...** and drag around the smartboard.
4. Choose **Mode A** (solid-color boards) or **Mode B** (mixed slides / teacher in front of board), and optionally enable **Mode C (Motion-Fade)**.
5. Press **`Ctrl + Shift + G`** to enter **Edit Mode**, drag/resize the overlay over your Notastic canvas, and press **`Ctrl + Shift + G`** again to lock back into **Ghost Mode**.
6. Close the Settings window anytime to minimize it to the **Windows System Tray**.

## Default Global Hotkeys (Customizable in Settings)

| Hotkey | Action |
|---|---|
| `Ctrl + Shift + G` | Toggle **Ghost Mode (Click-Through)** / **Edit Mode (Move & Resize)** |
| `Ctrl + Shift + H` | **Hide / Show** Overlay |
| `Ctrl + Shift + I` | Quick Toggle **Pure Ink Mode** |
| `Ctrl + Shift + M` | Quick Toggle **Motion-Fade** |
| `Ctrl + Shift + S` | Open / Hide **Settings Window** |

All settings, crop region, overlay position/size, and hotkeys are auto-saved to:
`%LocalAppData%\HoloBoardOverlay\settings.json`

Optional AI `.onnx` models are stored in:
`%LocalAppData%\HoloBoardOverlay\models\`

## Building Locally

Requires **.NET 8.0 SDK** on Windows:

```powershell
dotnet build HoloBoardOverlay.sln -c Release
dotnet publish HoloBoardOverlay.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o ./publish
```

Every push to `main` automatically runs `.github/workflows/build-release.yml` to build, upload the artifact, and update the `latest-build` GitHub Release.
