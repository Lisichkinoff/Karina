using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Shell;

namespace Karina
{
    internal sealed class IPhoneStreamWindow
    {
        const double CaptionHeight = 38;
        const double ResizeInset = 6;
        readonly Window window;
        readonly PreviewHost preview = new PreviewHost();
        readonly DockPanel caption;
        readonly Border video;
        readonly TextBlock status;
        readonly Button screenshot;
        readonly WindowChrome chrome;
        Rect restoreBounds;
        WindowState restoreState;
        bool fullscreen, finished, landscape;
        double videoRatio;
        readonly string layoutPath;
        readonly Func<bool> remember;

        internal IPhoneStreamWindow(Window setup, IPhoneMirrorEngine.CaptureStatus state, Action stop, Action capture, Action annotate, bool owned,
            string layoutPath, Func<bool> remember)
        {
            this.layoutPath = layoutPath;
            this.remember = remember;
            window = LocalizedXaml.Load<Window>("IPhoneStreamWindow.xaml");
            window.Resources.MergedDictionaries.Add(setup.Resources);
            window.Icon = setup.Icon;
            if (owned) window.Owner = setup;
            chrome = WindowChrome.GetWindowChrome(window);
            caption = (DockPanel)window.FindName("Caption");
            video = (Border)window.FindName("Video");
            status = (TextBlock)window.FindName("StreamStatus");
            video.Child = preview;
            landscape = state.Width > state.Height;
            videoRatio = state.Width / (double)state.Height;
            var work = WorkArea(new WindowInteropHelper(setup).Handle);
            FitVideo(state.Width, state.Height, work, Math.Min(660, work.Height - 80));
            RestorePlacement(setup);

            var pin = Button("Pin");
            pin.Click += (s, e) =>
            {
                window.Topmost = !window.Topmost;
                pin.Content = window.Topmost ? "\uE77A" : "\uE718";
                string label = window.Topmost ? Localization.Text("Открепить окно") : Localization.Text("Закрепить поверх окон");
                pin.ToolTip = label;
                AutomationProperties.SetName(pin, label);
            };
            Button("Fullscreen").Click += (s, e) => ToggleFullscreen();
            screenshot = Button("Screenshot");
            screenshot.Click += (s, e) => capture();
            Button("Annotate").Click += (s, e) => annotate();
            Button("Minimize").Click += (s, e) => SystemCommands.MinimizeWindow(window);
            Button("Maximize").Click += (s, e) =>
            {
                if (window.WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(window);
                else SystemCommands.MaximizeWindow(window);
            };
            Button("Close").Click += (s, e) => window.Close();
            window.Closing += (s, e) =>
            {
                if (finished) return;
                e.Cancel = true;
                stop();
            };
            window.PreviewKeyDown += (s, e) =>
            {
                if (e.Key == Key.F11 || (e.Key == Key.System && e.SystemKey == Key.F && Keyboard.Modifiers == ModifierKeys.Alt)
                    || (fullscreen && e.Key == Key.Escape))
                {
                    ToggleFullscreen();
                    e.Handled = true;
                }
            };
        }

        Button Button(string name) { return (Button)window.FindName(name); }

        internal IntPtr Show()
        {
            window.Show();
            window.UpdateLayout();
            return preview.Handle;
        }

        internal void Activate()
        {
            if (window.WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(window);
            window.Activate();
        }

        internal void Update(IPhoneMirrorEngine.CaptureStatus state, int? fps)
        {
            string rate = fps.HasValue ? fps.Value + " FPS" : "— FPS";
            string text = "iPhone · " + rate;
            if (status.Text != text) status.Text = text;
            status.ToolTip = state.Width + " × " + state.Height + " · " + rate + Localization.Text(" на входе");
            if (window.WindowState != WindowState.Normal || fullscreen || state.Width == 0 || state.Height == 0) return;
            double ratio = state.Width / (double)state.Height;
            if (Math.Abs(ratio / videoRatio - 1) < 0.025) return;
            videoRatio = ratio;
            landscape = state.Width > state.Height;
            var handle = new WindowInteropHelper(window).Handle;
            FitVideo(state.Width, state.Height, WorkArea(handle), Math.Max(video.ActualWidth, video.ActualHeight));
        }

        internal void SetScreenshotFeedback(string message)
        {
            screenshot.ToolTip = message;
            AutomationProperties.SetName(screenshot, message);
            screenshot.Content = message == ScreenshotCopied ? "\uE73E" : "\uE722";
        }

        internal static string ScreenshotCopied { get { return Localization.Text("Кадр скопирован в буфер обмена"); } }

        internal void EditScreenshot(BitmapSource screenshot) { new ScreenshotEditor(window, screenshot).Show(); }

        internal void Close()
        {
            if (finished) return;
            finished = true;
            SavePlacement();
            try { window.Close(); }
            finally { preview.Dispose(); }
        }

        void SavePlacement()
        {
            if (layoutPath == null || !remember()) return;
            try
            {
                var bounds = fullscreen ? restoreBounds : window.RestoreBounds;
                if (bounds.IsEmpty || bounds.Width < window.MinWidth || bounds.Height < window.MinHeight) return;
                var screen = System.Windows.Forms.Screen.FromHandle(new WindowInteropHelper(window).Handle);
                var work = WorkArea(new WindowInteropHelper(window).Handle);
                StreamSettings.Save(layoutPath, new Dictionary<string, object> {
                    { "Display", screen.DeviceName }, { "X", (int)(bounds.Left - work.Left) }, { "Y", (int)(bounds.Top - work.Top) },
                    { "Width", (int)bounds.Width }, { "Height", (int)bounds.Height }, { "Landscape", landscape }
                });
            }
            catch (Exception error) { Trace.WriteLine(error); }
        }

        void RestorePlacement(Window setup)
        {
            if (layoutPath == null || !remember()) return;
            try
            {
                var layout = StreamSettings.Load(layoutPath);
                if (layout.Count == 0) return;
                var handle = new WindowInteropHelper(setup).Handle;
                var screen = Array.Find(System.Windows.Forms.Screen.AllScreens, s => s.DeviceName == (string)layout["Display"])
                    ?? System.Windows.Forms.Screen.FromHandle(handle);
                var work = WorkArea(handle, screen);
                int x = (int)layout["X"], y = (int)layout["Y"];
                if ((bool)layout["Landscape"] == landscape)
                {
                    window.Width = Math.Max(window.MinWidth, Math.Min(work.Width, (int)layout["Width"]));
                    window.Height = Math.Max(window.MinHeight, Math.Min(work.Height, (int)layout["Height"]));
                }
                window.Left = Math.Max(work.Left, Math.Min(work.Right - window.Width, work.Left + x));
                window.Top = Math.Max(work.Top, Math.Min(work.Bottom - window.Height, work.Top + y));
            }
            catch (Exception error) { Trace.WriteLine(error); }
        }

        void FitVideo(uint width, uint height, Rect work, double longEdge)
        {
            double ratio = width / (double)height;
            double maxWidth = Math.Max(1, Math.Min(work.Width - 2 * ResizeInset - 24, longEdge));
            double maxHeight = Math.Max(1, Math.Min(work.Height - CaptionHeight - ResizeInset - 24, longEdge));
            double videoHeight = Math.Min(maxHeight, maxWidth / ratio);
            double centerX = double.IsNaN(window.Left) ? work.Left + work.Width / 2 : window.Left + window.ActualWidth / 2;
            double centerY = double.IsNaN(window.Top) ? work.Top + work.Height / 2 : window.Top + window.ActualHeight / 2;
            window.Width = Math.Max(window.MinWidth, Math.Round(videoHeight * ratio) + 2 * ResizeInset);
            window.Height = Math.Max(window.MinHeight, Math.Round(videoHeight) + CaptionHeight + ResizeInset);
            window.Left = Math.Max(work.Left, Math.Min(work.Right - window.Width, centerX - window.Width / 2));
            window.Top = Math.Max(work.Top, Math.Min(work.Bottom - window.Height, centerY - window.Height / 2));
        }

        void ToggleFullscreen()
        {
            var handle = new WindowInteropHelper(window).Handle;
            if (fullscreen)
            {
                fullscreen = false;
                window.ResizeMode = ResizeMode.CanResize;
                WindowChrome.SetWindowChrome(window, chrome);
                caption.Visibility = Visibility.Visible;
                video.Margin = new Thickness(ResizeInset, 0, ResizeInset, ResizeInset);
                window.Left = restoreBounds.Left;
                window.Top = restoreBounds.Top;
                window.Width = restoreBounds.Width;
                window.Height = restoreBounds.Height;
                window.WindowState = restoreState;
                return;
            }
            var bounds = System.Windows.Forms.Screen.FromHandle(handle).Bounds;
            restoreState = window.WindowState;
            restoreBounds = window.WindowState == WindowState.Normal
                ? new Rect(window.Left, window.Top, window.ActualWidth, window.ActualHeight)
                : window.RestoreBounds;
            fullscreen = true;
            window.WindowState = WindowState.Normal;
            window.ResizeMode = ResizeMode.NoResize;
            WindowChrome.SetWindowChrome(window, null);
            caption.Visibility = Visibility.Collapsed;
            video.Margin = new Thickness(0);
            SetWindowPos(handle, IntPtr.Zero, bounds.X, bounds.Y, bounds.Width, bounds.Height, 0x0004);
        }

        static Rect WorkArea(IntPtr handle, System.Windows.Forms.Screen screen = null)
        {
            var area = (screen ?? System.Windows.Forms.Screen.FromHandle(handle)).WorkingArea;
            var scale = HwndSource.FromHwnd(handle).CompositionTarget.TransformFromDevice;
            return new Rect(scale.Transform(new Point(area.Left, area.Top)), scale.Transform(new Point(area.Right, area.Bottom)));
        }

        [DllImport("user32.dll")]
        static extern bool SetWindowPos(IntPtr handle, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

        sealed class PreviewHost : HwndHost
        {
            protected override HandleRef BuildWindowCore(HandleRef parent)
            {
                IntPtr handle = CreateWindowEx(0, "STATIC", null, 0x56000000, 0, 0, 1, 1, parent.Handle,
                    IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                if (handle == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                return new HandleRef(this, handle);
            }

            protected override void DestroyWindowCore(HandleRef handle) { DestroyWindow(handle.Handle); }

            [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            static extern IntPtr CreateWindowEx(int style, string className, string text, uint windowStyle, int x, int y,
                int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr value);
            [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr handle);
        }
    }
}
