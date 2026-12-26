using System;
using System.Collections.Generic;
using System.Windows.Interop;
using HoloBoardOverlay.Models;
using HoloBoardOverlay.Native;

namespace HoloBoardOverlay.Services;

public enum HotkeyAction
{
    ToggleGhost = 1,
    ToggleOverlay = 2,
    TogglePureInk = 3,
    ToggleMotionFade = 4,
    ToggleSettings = 5
}

public sealed class HotkeyService : IDisposable
{
    private IntPtr _hwnd;
    private HwndSource? _source;
    private readonly Dictionary<HotkeyAction, bool> _registrationStatus = new();
    private bool _disposed;

    public event Action<HotkeyAction>? HotkeyPressed;

    public IReadOnlyDictionary<HotkeyAction, bool> RegistrationStatus => _registrationStatus;

    public void Attach(IntPtr hwnd)
    {
        Detach();
        _hwnd = hwnd;
        _source = HwndSource.FromHwnd(hwnd);
        _source?.AddHook(WndProc);
    }

    public void RegisterAll(AppSettings settings)
    {
        UnregisterAll();
        if (_hwnd == IntPtr.Zero) return;

        Register(HotkeyAction.ToggleGhost, settings.HotkeyToggleGhost);
        Register(HotkeyAction.ToggleOverlay, settings.HotkeyToggleOverlay);
        Register(HotkeyAction.TogglePureInk, settings.HotkeyTogglePureInk);
        Register(HotkeyAction.ToggleMotionFade, settings.HotkeyToggleMotionFade);
        Register(HotkeyAction.ToggleSettings, settings.HotkeyToggleSettings);
    }

    private void Register(HotkeyAction action, HotkeyBinding binding)
    {
        if (binding.VirtualKey <= 0)
        {
            _registrationStatus[action] = false;
            return;
        }

        bool ok = Win32.RegisterHotKey(_hwnd, (int)action, binding.GetModifiers(), (uint)binding.VirtualKey);
        _registrationStatus[action] = ok;
    }

    public void UnregisterAll()
    {
        if (_hwnd == IntPtr.Zero) return;
        foreach (HotkeyAction action in Enum.GetValues<HotkeyAction>())
        {
            Win32.UnregisterHotKey(_hwnd, (int)action);
        }
        _registrationStatus.Clear();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32.WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            if (Enum.IsDefined(typeof(HotkeyAction), id))
            {
                HotkeyPressed?.Invoke((HotkeyAction)id);
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    private void Detach()
    {
        UnregisterAll();
        if (_source is not null)
        {
            _source.RemoveHook(WndProc);
            _source = null;
        }
        _hwnd = IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Detach();
    }
}
