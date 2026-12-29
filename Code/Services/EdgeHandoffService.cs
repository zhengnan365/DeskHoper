using System.Runtime.InteropServices;
using MonitorSwitch.Models;
using MonitorSwitch.Native;

namespace MonitorSwitch.Services;

// Use the same Win32 coordinate space for the cursor and the desktop bounds.
// The extreme left/right edges exclude seams between this PC's own monitors.
internal sealed class EdgeHandoffService
{
    internal const int DwellMs = 250;
    private const int Inset = 12;
    private long? _enteredAt;
    private bool _armed;

    internal void Reset()
    {
        _armed = false;
        _enteredAt = null;
    }

    internal ushort? Sample(InputEdge edge, DisplayBounds desktop, int x, int y, bool held, long nowMs)
    {
        if (edge == InputEdge.Off || held || desktop.Width <= 2 * Inset || desktop.Height < 2)
        {
            Reset();
            return null;
        }
        var distance = edge == InputEdge.Left ? x - desktop.Left : desktop.Left + desktop.Width - 1 - x;
        if (distance >= Inset) _armed = true;
        if (!_armed || distance is < 0 or >= 4)
        {
            _enteredAt = null;
            return null;
        }
        _enteredAt ??= nowMs;
        if (nowMs - _enteredAt < DwellMs) return null;
        Reset();
        return (ushort)Math.Round(Math.Clamp((y - desktop.Top) / (desktop.Height - 1d), 0, 1) * ushort.MaxValue);
    }

    internal ushort? Poll(InputEdge edge)
    {
        if (!UserInput.GetCursorPos(out var cursor))
        {
            Reset();
            return null;
        }
        return Sample(edge, DesktopBounds(), cursor.x, cursor.y, IsBusy(), Environment.TickCount64);
    }

    internal static bool IsBusy() => Down(1) || Down(2) || Down(4) || Down(5) || Down(6)
        || Down(0x10) || Down(0x11) || Down(0x12) || Down(0x5B) || Down(0x5C);

    private static bool Down(int key) => (UserInput.GetAsyncKeyState(key) & 0x8000) != 0;

    private static DisplayBounds DesktopBounds() =>
        new(GetSystemMetrics(76), GetSystemMetrics(77), GetSystemMetrics(78), GetSystemMetrics(79));

    internal static (int X, int Y) EntryPoint(InputEdge edge, DisplayBounds bounds, ushort position)
    {
        var x = edge == InputEdge.Left ? bounds.Left + Inset : bounds.Left + bounds.Width - 1 - Inset;
        var y = bounds.Top + (int)Math.Round(position * (bounds.Height - 1d) / ushort.MaxValue);
        return (x, y);
    }

    internal static bool Place(InputEdge edge, ushort position)
    {
        var bounds = DesktopBounds();
        if (edge == InputEdge.Off || bounds.Width <= 2 * Inset || bounds.Height < 2) return false;
        var (x, y) = EntryPoint(edge, bounds, position);
        // A multi-row arrangement can have a gap in the virtual desktop.
        // Clamp to the closest real monitor on the requested outer edge.
        int? nearest = null;
        User32.EnumDisplayMonitors(0, 0, (monitor, _, _, _) =>
        {
            var info = new User32.MonitorInfoEx { cbSize = (uint)Marshal.SizeOf<User32.MonitorInfoEx>() };
            if (!User32.GetMonitorInfo(monitor, ref info)) return true;
            var rect = info.rcMonitor;
            if (x < rect.Left || x >= rect.Right || rect.Top >= rect.Bottom) return true;
            var candidate = Math.Clamp(y, rect.Top, rect.Bottom - 1);
            if (nearest is null || Math.Abs(y - candidate) < Math.Abs(y - nearest.Value)) nearest = candidate;
            return true;
        }, 0);
        return nearest.HasValue && SetCursorPos(x, nearest.Value);
    }

    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
}
