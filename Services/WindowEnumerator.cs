using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using HoloBoardOverlay.Models;
using HoloBoardOverlay.Native;

namespace HoloBoardOverlay.Services;

public static class WindowEnumerator
{
    public static List<WindowInfo> GetCapturableWindows(IntPtr excludeOverlayHandle = default)
    {
        var results = new List<WindowInfo>();
        var currentPid = (uint)Environment.ProcessId;
        var titleBuffer = new StringBuilder(512);

        Win32.EnumWindows((hwnd, _) =>
        {
            if (hwnd == excludeOverlayHandle) return true;
            if (!Win32.IsWindowVisible(hwnd)) return true;
            if (Win32.IsIconic(hwnd)) return true;

            int length = Win32.GetWindowTextLengthW(hwnd);
            if (length <= 0) return true;

            long exStyle = Win32.GetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE);
            if ((exStyle & Win32.WS_EX_TOOLWINDOW) != 0 && (exStyle & Win32.WS_EX_APPWINDOW) == 0)
            {
                return true;
            }

            if (Win32.DwmGetWindowAttribute(hwnd, Win32.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
            {
                return true;
            }

            Win32.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == currentPid) return true;

            if (!Win32.GetWindowRect(hwnd, out Win32.RECT rect)) return true;
            if (rect.Width < 100 || rect.Height < 100) return true;

            if (titleBuffer.Capacity < length + 2)
            {
                titleBuffer.EnsureCapacity(length + 2);
            }
            titleBuffer.Clear();
            Win32.GetWindowTextW(hwnd, titleBuffer, titleBuffer.Capacity);
            string title = titleBuffer.ToString().Trim();
            if (string.IsNullOrEmpty(title)) return true;

            string processName = string.Empty;
            try
            {
                using var proc = Process.GetProcessById((int)pid);
                processName = proc.ProcessName;
            }
            catch
            {
                // Access denied or process exited during enumeration.
            }

            results.Add(new WindowInfo
            {
                Handle = hwnd,
                Title = title,
                ProcessName = processName,
                Width = rect.Width,
                Height = rect.Height
            });

            return true;
        }, IntPtr.Zero);

        return results
            .OrderByDescending(w => IsLikelyBrowser(w.ProcessName))
            .ThenBy(w => w.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static WindowInfo? FindBestMatch(List<WindowInfo> windows, string savedTitle, string savedProcess)
    {
        if (windows.Count == 0 || (string.IsNullOrWhiteSpace(savedTitle) && string.IsNullOrWhiteSpace(savedProcess)))
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(savedTitle))
        {
            var exact = windows.FirstOrDefault(w =>
                string.Equals(w.Title, savedTitle, StringComparison.OrdinalIgnoreCase));
            if (exact is not null) return exact;
        }

        if (!string.IsNullOrWhiteSpace(savedProcess))
        {
            var sameProc = windows.Where(w =>
                string.Equals(w.ProcessName, savedProcess, StringComparison.OrdinalIgnoreCase)).ToList();
            if (sameProc.Count == 1) return sameProc[0];

            var ytMatch = sameProc.FirstOrDefault(w =>
                w.Title.Contains("YouTube", StringComparison.OrdinalIgnoreCase));
            if (ytMatch is not null) return ytMatch;

            if (sameProc.Count > 0) return sameProc[0];
        }

        return null;
    }

    private static bool IsLikelyBrowser(string processName)
    {
        if (string.IsNullOrEmpty(processName)) return false;
        return processName.Equals("chrome", StringComparison.OrdinalIgnoreCase)
            || processName.Equals("msedge", StringComparison.OrdinalIgnoreCase)
            || processName.Equals("firefox", StringComparison.OrdinalIgnoreCase)
            || processName.Equals("brave", StringComparison.OrdinalIgnoreCase)
            || processName.Equals("opera", StringComparison.OrdinalIgnoreCase)
            || processName.Equals("vivaldi", StringComparison.OrdinalIgnoreCase);
    }
}
