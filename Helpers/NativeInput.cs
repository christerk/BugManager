using System.Runtime.InteropServices;

namespace BugManager.Helpers;

/// <summary>
/// The few things a drag needs from Win32 that WinUI doesn't offer: whether a key is down right now,
/// and a nudge of the pointer that makes the drag ask its targets again.
/// </summary>
internal static partial class NativeInput
{
    private const int LeftButton = 0x01; // VK_LBUTTON

    private const int Control = 0x11; // VK_CONTROL

    /// <summary>Whether Ctrl is down at this moment, whatever the last input event said.</summary>
    public static bool IsCtrlDown => IsDown(Control);

    /// <summary>Whether the left mouse button is down at this moment.</summary>
    public static bool IsLeftButtonDown => IsDown(LeftButton);

    /// <summary>One pixel across and back, which reaches a drag as a pointer move without shifting the pointer.</summary>
    public static void NudgePointer()
    {
        if (GetCursorPos(out var point))
        {
            SetCursorPos(point.X + 1, point.Y);
            SetCursorPos(point.X, point.Y);
        }
    }

    private static bool IsDown(int virtualKey) => (GetAsyncKeyState(virtualKey) & 0x8000) != 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorPoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out CursorPoint point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCursorPos(int x, int y);
}
