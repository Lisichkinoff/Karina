using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using System.Runtime.InteropServices;

namespace Karina
{
    public static class MirrorWindow
    {
        static readonly uint FullscreenMessage = RegisterWindowMessageW("Karina.Scrcpy.ToggleFullscreen");
        static readonly uint TopmostMessage = RegisterWindowMessageW("Karina.Scrcpy.SetAlwaysOnTop");
        static readonly uint PrivacyMessage = RegisterWindowMessageW("Karina.Scrcpy.SetPrivacy");
        static readonly uint ScreenOffMessage = RegisterWindowMessageW("Karina.Scrcpy.TurnScreenOff");
        static readonly uint ViewMessage = RegisterWindowMessageW("Karina.Scrcpy.View");
        static readonly uint RateMessage = RegisterWindowMessageW("Karina.Scrcpy.Rate");
        static readonly uint AudioModeMessage = RegisterWindowMessageW("Karina.Scrcpy.AudioMode");
        static readonly uint MonitorMessage = RegisterWindowMessageW("Karina.Scrcpy.Monitor");
        static readonly uint CursorMessage = RegisterWindowMessageW("Karina.Scrcpy.Cursor");
        static readonly uint KeyboardMessage = RegisterWindowMessageW("Karina.Scrcpy.SyncKeyboard");

        internal static void SyncKeyboard(IntPtr handle, bool enabled)
        {
            if (handle != IntPtr.Zero && KeyboardMessage != 0)
                PostMessageW(handle, KeyboardMessage, new IntPtr(enabled ? 1 : 0), IntPtr.Zero);
        }

        internal static void SetView(IntPtr handle, int zoom, int volume, int color, bool crop)
        {
            PostMessageW(handle, ViewMessage, new IntPtr(zoom | volume << 16),
                new IntPtr(color | (crop ? 1 << 24 : 0)));
        }

        internal static bool SetAudioMode(IntPtr handle, int mode)
        {
            return handle != IntPtr.Zero && AudioModeMessage != 0 && mode >= 0 && mode <= 3 &&
                PostMessageW(handle, AudioModeMessage, new IntPtr(mode), IntPtr.Zero);
        }

        internal static bool SetRate(IntPtr handle, int target, int minimum)
        {
            return handle != IntPtr.Zero && RateMessage != 0 &&
                PostMessageW(handle, RateMessage, new IntPtr(target), new IntPtr(minimum));
        }

        internal static void SetDisplay(IntPtr handle, Screen screen)
        {
            var area = screen == null ? Rectangle.Empty : screen.Bounds;
            PostMessageW(handle, MonitorMessage, new IntPtr(screen == null ? int.MinValue : area.Left + area.Width / 2),
                new IntPtr(area.Top + area.Height / 2));
        }

        internal static void ShowCursor(IntPtr handle, bool show)
        {
            PostMessageW(handle, CursorMessage, new IntPtr(show ? 1 : 0), IntPtr.Zero);
        }

        internal static Rectangle Bounds(IntPtr handle)
        {
            NativeRect r;
            return handle != IntPtr.Zero && !IsIconic(handle) && IsWindowVisible(handle) && GetWindowRect(handle, out r)
                ? Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom) : Rectangle.Empty;
        }

        internal static bool Fullscreen(IntPtr handle, Rectangle bounds)
        {
            return !bounds.IsEmpty && (GetWindowLongW(handle, -16) & 0x00C00000) == 0 &&
                bounds.Contains(Screen.FromHandle(handle).Bounds);
        }

        internal static Rectangle Fit(Rectangle area, int x, int y, int width, int height)
        {
            double scale = Math.Min(1, Math.Min((double)area.Width / width, (double)area.Height / height));
            int w = Math.Max(1, (int)Math.Round(width * scale)), h = Math.Max(1, (int)Math.Round(height * scale));
            return new Rectangle(area.Left + Math.Max(0, Math.Min(area.Width - w, x)),
                area.Top + Math.Max(0, Math.Min(area.Height - h, y)), w, h);
        }

        internal static void Place(IntPtr handle, Rectangle r)
        {
            SetWindowPos(handle, IntPtr.Zero, r.X, r.Y, r.Width, r.Height, 0x0004 | 0x0010 | 0x0200);
        }

        [StructLayout(LayoutKind.Sequential)]
        struct NativeRect { public int Left, Top, Right, Bottom; }
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr window, out NativeRect bounds);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] internal static extern bool IsZoomed(IntPtr window);
        [DllImport("user32.dll", ExactSpelling = true)] static extern int GetWindowLongW(IntPtr window, int index);
        [DllImport("user32.dll")] internal static extern bool ShowWindowAsync(IntPtr window, int command);

        internal static bool TurnScreenOff(IntPtr window)
        {
            return window != IntPtr.Zero && ScreenOffMessage != 0
                && PostMessageW(window, ScreenOffMessage, IntPtr.Zero, IntPtr.Zero);
        }

        internal static bool SetPrivacy(IntPtr window, bool paused)
        {
            return window != IntPtr.Zero && PrivacyMessage != 0
                && PostMessageW(window, PrivacyMessage, new IntPtr(paused ? 1 : 0), IntPtr.Zero);
        }

        internal static void Activate(Process process)
        {
            if (process.HasExited) return;
            process.Refresh();
            IntPtr handle = process.MainWindowHandle;
            if (handle == IntPtr.Zero) return;
            if (IsIconic(handle)) ShowWindow(handle, 9);
            SetForegroundWindow(handle);
        }

        internal static bool ToggleFullscreen(IntPtr window)
        {
            return window != IntPtr.Zero && FullscreenMessage != 0
                && PostMessageW(window, FullscreenMessage, IntPtr.Zero, IntPtr.Zero);
        }

        public static bool SetPinned(Process process, bool pinned)
        {
            if (process == null || process.HasExited) return false;
            process.Refresh();
            IntPtr handle = process.MainWindowHandle;
            if (handle == IntPtr.Zero) return false;
            if (!SetWindowPos(handle, new IntPtr(pinned ? -1 : -2), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x0200))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            // Keep SDL's window flag in sync so mode changes do not restore the launch state.
            if (TopmostMessage != 0 && !PostMessageW(handle, TopmostMessage, new IntPtr(pinned ? 1 : 0), IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return true;
        }

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern uint RegisterWindowMessageW(string name);
        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        static extern bool PostMessageW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr window, int command);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr window);
    }
}
