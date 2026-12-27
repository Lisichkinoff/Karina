using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Karina
{
    internal sealed class MirrorToolbar : IDisposable
    {
        const int MouseActivate = 0x0021;
        const int PointerActivate = 0x024B;
        const int DoNotActivate = 3;
        const int ExtendedStyle = -20;
        const int NoActivate = 0x08000000;
        const uint EventMinimizeStart = 0x0016;
        const uint EventMinimizeEnd = 0x0017;
        const uint EventWindowDestroy = 0x8001;
        const uint EventWindowLocationChange = 0x800B;
        const uint WinEventOutOfContext = 0;
        const int WindowObject = 0;
        const int ChildSelf = 0;
        const uint KeepSizeOrderAndFocus = 0x0001 | 0x0004 | 0x0010;
        const int CompactWidth = 273;
        internal static readonly string[] Commands = { "Pin", "Fullscreen", "ScreenOff", "Screenshot", "Annotate", "Record", "Pause", "Fps" };
        int corner, hidden;
        const int CollapsedWidth = 35;
        readonly Window window;
        readonly Border surface;
        readonly IntPtr mirror;
        readonly IntPtr handle;
        readonly DispatcherTimer feedbackTimer;
        readonly DispatcherTimer recordingTimer;
        readonly MirrorRecording recording;
        readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        readonly Func<CancellationToken, Task<string>> capture;
        readonly Func<CancellationToken, Task<string>> annotate;
        readonly Action<string> logError;
        IntPtr mirrorEvents, minimizeEvents;
        GCHandle eventCallback;
        DispatcherOperation pendingPlacement;
        CancellationTokenSource captureRequest;
        string feedback;
        bool pinned, capturing, disposed, collapsed;
        bool hiddenForFullscreen, cursorHidden, autoHiding;
        System.Drawing.Point lastPointer;
        DateTime lastMotion, lastReveal;

        internal void UpdateFullscreen(bool enabled, System.Drawing.Rectangle bounds)
        {
            if (!enabled && !autoHiding) return;
            var now = DateTime.UtcNow;
            var pointer = System.Windows.Forms.Cursor.Position;
            if (!autoHiding || pointer != lastPointer) lastMotion = now;
            if (!autoHiding || window.IsMouseOver || feedback != null ||
                bounds.Contains(pointer) && (corner < 2 ? pointer.Y - bounds.Top : bounds.Bottom - pointer.Y) <= 12)
                lastReveal = now;
            autoHiding = enabled;
            lastPointer = pointer;
            bool hide = enabled && (now - lastReveal).TotalSeconds >= 2.5;
            if (hiddenForFullscreen != hide)
            {
                hiddenForFullscreen = hide;
                QueuePlacement();
            }
            bool idle = enabled && bounds.Contains(pointer) && !window.IsMouseOver && (now - lastMotion).TotalSeconds >= 2.5;
            if (cursorHidden != idle)
            {
                MirrorWindow.ShowCursor(mirror, !idle);
                cursorHidden = idle;
            }
        }

        Button Button(string name) { return (Button)window.FindName(name); }
        TextBlock Text(string name) { return (TextBlock)window.FindName(name); }

        internal MirrorToolbar(Window settings, IntPtr mirror, Action<bool> pin, Action stop,
            Func<CancellationToken, Task<string>> capture, Func<CancellationToken, Task<string>> annotate,
            Action openRecordings, Action<string> logError, MirrorRecording recording, bool controlEnabled, Action quickSettings)
        {
            this.mirror = mirror;
            this.capture = capture;
            this.annotate = annotate;
            this.logError = logError;
            this.recording = recording;
            uint processId;
            uint threadId = GetWindowThreadProcessId(mirror, out processId);
            if (threadId == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            window = LocalizedXaml.Load<Window>("MirrorToolbar.xaml");
            window.Resources.MergedDictionaries.Add(settings.Resources);
            surface = (Border)window.FindName("ToolbarSurface");
            var interop = new WindowInteropHelper(window) { Owner = mirror };
            handle = interop.EnsureHandle();
            SetWindowLongW(handle, ExtendedStyle, GetWindowLongW(handle, ExtendedStyle) | NoActivate);
            HwndSource.FromHwnd(handle).AddHook(KeepMirrorFocused);
            HwndSource.FromHwnd(handle).AddHook(HandlePointerPress);
            Button("MirrorToggleToolbar").Click += (sender, args) => SetCollapsed(!collapsed);
            SetCollapsed(false);
            Button("MirrorPin").Click += (sender, args) => pin(!pinned);
            Button("MirrorFullscreen").Click += (sender, args) =>
            {
                if (!MirrorWindow.ToggleFullscreen(mirror)) ShowFeedback(Localization.Text("Не удалось переключить полный экран."));
            };
            Button("MirrorScreenOff").IsEnabled = controlEnabled;
            Button("MirrorScreenOff").Click += (sender, args) =>
            {
                if (!controlEnabled) return;
                if (!MirrorWindow.TurnScreenOff(mirror)) ShowFeedback(Localization.Text("Не удалось погасить экран телефона."));
            };
            Button("MirrorScreenshot").Click += async (sender, args) => await TakeScreenshot(this.capture);
            Button("MirrorAnnotate").Click += async (sender, args) => await TakeScreenshot(this.annotate);
            Button("MirrorRecord").Click += (sender, args) => { if (recording != null) RunRecordingAction(recording.Toggle); };
            Button("MirrorRecordings").Click += (sender, args) => RunRecordingAction(openRecordings);
            Button("MirrorPause").Click += (sender, args) =>
            {
                if (recording == null) return;
                RunRecordingAction(() =>
                {
                    if (captureRequest != null) captureRequest.Cancel();
                    recording.TogglePrivacy(mirror);
                });
            };
            Button("MirrorStop").Click += (sender, args) => stop();
            Button("MirrorQuick").Click += (sender, args) => quickSettings();
            window.SizeChanged += (sender, args) => { if (!disposed && corner >= 2) QueuePlacement(); };
            recordingTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
            recordingTimer.Tick += (sender, args) => RenderRecordingTime();
            SetRecordingState(null);
            feedbackTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(5) };
            feedbackTimer.Tick += (sender, args) =>
            {
                feedbackTimer.Stop();
                if (capturing) return;
                feedback = null;
                RenderFeedback();
            };
            WinEventCallback callback = OnWindowEvent;
            eventCallback = GCHandle.Alloc(callback);
            mirrorEvents = SetWinEventHook(EventWindowDestroy, EventWindowLocationChange,
                IntPtr.Zero, callback, processId, threadId, WinEventOutOfContext);
            minimizeEvents = SetWinEventHook(EventMinimizeStart, EventMinimizeEnd,
                IntPtr.Zero, callback, processId, threadId, WinEventOutOfContext);
            if (mirrorEvents == IntPtr.Zero || minimizeEvents == IntPtr.Zero)
            {
                Dispose();
                throw new InvalidOperationException(Localization.Text("Не удалось подписаться на события окна трансляции."));
            }
            QueuePlacement();
        }

        internal void SetPinned(bool value)
        {
            pinned = value;
            var button = Button("MirrorPin");
            string label = pinned ? Localization.Text("Открепить окно") : Localization.Text("Закрепить поверх остальных окон");
            button.Content = pinned ? "\uE77A" : "\uE718";
            button.ToolTip = label;
            AutomationProperties.SetName(button, label);
        }

        internal void Configure(int placement, int hiddenMask, bool? startCollapsed)
        {
            corner = placement;
            hidden = hiddenMask;
            if (startCollapsed.HasValue) SetCollapsed(startCollapsed.Value);
            QueuePlacement();
        }

        void SetCollapsed(bool value)
        {
            collapsed = value;
            var visibility = value ? Visibility.Collapsed : Visibility.Visible;
            ((Panel)window.FindName("MirrorCommands")).Visibility = visibility;
            ((Panel)window.FindName("MirrorDetails")).Visibility = visibility;
            var button = Button("MirrorToggleToolbar");
            string label = Localization.Text(value ? "Раскрыть панель трансляции" : "Свернуть панель трансляции");
            button.Content = value ? "\uE70D" : "\uE70E";
            button.ToolTip = label;
            AutomationProperties.SetName(button, label);
            surface.Width = value ? CollapsedWidth : CompactWidth;
            QueuePlacement();
        }

        internal void SetFps(int? framesPerSecond)
        {
            Text("MirrorFps").Text = framesPerSecond.HasValue ? framesPerSecond.Value + " FPS" : "— FPS";
        }

        void RunRecordingAction(Action action)
        {
            try { action(); }
            catch (Exception error) { logError(error.Message); ShowFeedback(error.Message); }
            SetRecordingState(null);
        }

        internal void SetRecordingState(string feedback)
        {
            if (recording == null || disposed) return;
            var status = recording.Status;
            var button = Button("MirrorRecord");
            bool active = status == MirrorRecording.State.Waiting || status == MirrorRecording.State.Recording;
            button.IsEnabled = status == MirrorRecording.State.Idle && !recording.PrivacyActive || active;
            button.Content = active ? "\uE71A" : "\uE7C8";
            string label = active ? Localization.Text("Остановить запись MP4") : Localization.Text("Начать запись MP4");
            button.ToolTip = label;
            AutomationProperties.SetName(button, label);
            var pause = Button("MirrorPause");
            pause.IsEnabled = recording.CanTogglePrivacy;
            pause.Content = recording.PrivacyActive ? "\uE768" : "\uE769";
            string pauseLabel = Localization.Text(recording.PrivacyActive ? "Продолжить показ и запись" : "Приостановить показ и запись");
            pause.ToolTip = pauseLabel;
            AutomationProperties.SetName(pause, pauseLabel);
            UpdateCaptureButtons();
            bool hasRecording = recording.LastPath != null;
            Button("MirrorRecordings").Visibility = hasRecording ? Visibility.Visible : Visibility.Collapsed;
            ((DockPanel)window.FindName("RecordingRow")).Visibility = recording.IsBusy || recording.PrivacyActive || hasRecording ? Visibility.Visible : Visibility.Collapsed;
            recordingTimer.IsEnabled = status == MirrorRecording.State.Recording && !recording.PrivacyActive;
            RenderRecordingTime();
            if (feedback != null) ShowFeedback(feedback);
            QueuePlacement();
        }

        void RenderRecordingTime()
        {
            string label = "";
            switch (recording.Status)
            {
                case MirrorRecording.State.Starting:
                case MirrorRecording.State.Waiting:
                    label = Localization.Text("Подготовка записи…");
                    break;
                case MirrorRecording.State.Recording:
                    label = "● " + StreamStats.FormatDuration(recording.Elapsed);
                    break;
                case MirrorRecording.State.Finishing:
                    label = Localization.Text("Сохраняем…");
                    break;
            }
            if (recording.PrivacyActive)
                label = Localization.Text("Пауза показа") + (label.Length == 0 ? "" : " · " + label);
            var status = Text("MirrorRecordStatus");
            if (status.Text != label) status.Text = label;
        }

        void UpdateCaptureButtons()
        {
            bool enabled = !capturing && (recording == null || !recording.PrivacyActive);
            Button("MirrorScreenshot").IsEnabled = Button("MirrorAnnotate").IsEnabled = enabled;
        }

        async Task TakeScreenshot(Func<CancellationToken, Task<string>> screenshot)
        {
            if (capturing || disposed || recording != null && recording.PrivacyActive) return;
            capturing = true;
            UpdateCaptureButtons();
            ShowFeedback(Localization.Text("Получаем снимок…"));
            captureRequest = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            try
            {
                string result = await screenshot(captureRequest.Token);
                if (!disposed && !captureRequest.IsCancellationRequested) ShowFeedback(result);
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                if (!disposed)
                {
                    logError(error.Message);
                    ShowFeedback(Localization.Text("Не удалось получить снимок. Подробности в журнале."));
                }
            }
            finally
            {
                capturing = false;
                captureRequest.Dispose();
                captureRequest = null;
                if (disposed) lifetime.Dispose();
                else { UpdateCaptureButtons(); if (recording != null && recording.PrivacyActive) ShowFeedback(null); }
            }
        }

        void ShowFeedback(string message)
        {
            feedback = message;
            feedbackTimer.Stop();
            feedbackTimer.Start();
            RenderFeedback();
        }

        void RenderFeedback()
        {
            var text = Text("MirrorFeedback");
            if (text.Text != feedback) text.Text = feedback;
            text.Visibility = string.IsNullOrEmpty(feedback) ? Visibility.Collapsed : Visibility.Visible;
        }

        void OnWindowEvent(IntPtr hook, uint windowEvent, IntPtr source, int objectId, int childId,
            uint threadId, uint eventTime)
        {
            if (disposed || source != mirror) return;
            if (hook == minimizeEvents || (objectId == WindowObject && childId == ChildSelf))
                QueuePlacement();
        }

        void QueuePlacement()
        {
            if (pendingPlacement != null) return;
            pendingPlacement = window.Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
            {
                pendingPlacement = null;
                if (!disposed) PlaceOnMirror();
            }));
        }

        void PlaceOnMirror()
        {
            var origin = new NativePoint();
            NativeRect client;
            if (hiddenForFullscreen || !IsWindowVisible(mirror) || IsIconic(mirror)
                || !GetClientRect(mirror, out client) || !ClientToScreen(mirror, ref origin))
            {
                if (window.IsVisible) window.Hide();
                return;
            }
            // The owned window follows the mirror in the z-order, including
            // pin/unpin. Losing keyboard focus does not hide a visible mirror.
            double scale = GetDpiForWindow(handle) / 96.0;
            if (scale == 0) scale = 1;
            const int margin = 8;
            int width = CompactWidth;
            for (int i = 0; i < Commands.Length - 1; i++)
            {
                string key = Commands[i];
                bool required = recording != null && (key == "Record" && recording.IsBusy || key == "Pause" && recording.PrivacyActive);
                bool visible = (hidden & (1 << i)) == 0 || required;
                Button("Mirror" + key).Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
                if (!visible) width -= 25;
            }
            bool fps = (hidden & (1 << (Commands.Length - 1))) == 0 && client.Right >= (width + 46 + 2 * margin) * scale;
            Text("MirrorFps").Visibility = fps ? Visibility.Visible : Visibility.Collapsed;
            if (fps) width += 46;
            if (collapsed) width = CollapsedWidth;
            else if (recording != null && (recording.IsBusy || recording.LastPath != null || recording.PrivacyActive)) width = Math.Max(width, 248);
            surface.Width = width;
            int padding = (int)Math.Ceiling(margin * scale);
            int x = origin.X + ((corner & 1) != 0 ? padding : Math.Max(0, client.Right - (int)Math.Ceiling((width + margin) * scale)));
            int y = origin.Y + (corner < 2 ? padding : Math.Max(0, client.Bottom - (int)Math.Ceiling((window.ActualHeight + margin) * scale)));
            if (!window.IsVisible)
            {
                SetWindowPos(handle, IntPtr.Zero, x, y, 0, 0, KeepSizeOrderAndFocus);
                window.Show();
            }
            SetWindowPos(handle, IntPtr.Zero, x, y, 0, 0, KeepSizeOrderAndFocus);
        }

        internal static IntPtr KeepMirrorFocused(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (message != MouseActivate && message != PointerActivate) return IntPtr.Zero;
            handled = true;
            return new IntPtr(DoNotActivate);
        }

        [DllImport("user32.dll")]
        static extern IntPtr GetMessageExtraInfo();

        IntPtr HandlePointerPress(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            // Windows promotes both pen and touch to mouse messages. WPF sometimes
            // drops those presses on a nonactivating window. Consume only the
            // promoted press, leaving ordinary mouse and accessibility input alone.
            if (disposed || (message != 0x0201 && message != 0x0203) ||
                (unchecked((uint)GetMessageExtraInfo().ToInt64()) & 0xffffff00u) != 0xff515700u)
                return IntPtr.Zero;
            int position = unchecked((int)lParam.ToInt64());
            var pixels = new Point((short)position, (short)(position >> 16));
            var point = HwndSource.FromHwnd(hwnd).CompositionTarget.TransformFromDevice.Transform(pixels);
            var hit = window.InputHitTest(point) as DependencyObject;
            while (hit is System.Windows.Media.Visual && !(hit is Button))
                hit = System.Windows.Media.VisualTreeHelper.GetParent(hit);
            var button = hit as Button;
            if (button == null || !button.IsEnabled || button.ClickMode != ClickMode.Press) return IntPtr.Zero;
            handled = true;
            if (button.IsPressed) return IntPtr.Zero;
            window.Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                if (!disposed && button.IsVisible && button.IsEnabled)
                    button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            }));
            return IntPtr.Zero;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            if (cursorHidden && IsWindowVisible(mirror)) MirrorWindow.ShowCursor(mirror, true);
            if (pendingPlacement != null) pendingPlacement.Abort();
            if (mirrorEvents != IntPtr.Zero) UnhookWinEvent(mirrorEvents);
            if (minimizeEvents != IntPtr.Zero) UnhookWinEvent(minimizeEvents);
            if (eventCallback.IsAllocated) eventCallback.Free();
            feedbackTimer.Stop();
            recordingTimer.Stop();
            lifetime.Cancel();
            if (!capturing) lifetime.Dispose();
            window.Close();
        }

        [StructLayout(LayoutKind.Sequential)]
        struct NativePoint { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)]
        struct NativeRect { public int Left, Top, Right, Bottom; }
        delegate void WinEventCallback(IntPtr hook, uint windowEvent, IntPtr hwnd, int objectId, int childId,
            uint threadId, uint eventTime);
        [DllImport("user32.dll", SetLastError = true)]
        static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
        [DllImport("user32.dll")]
        static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr module, WinEventCallback callback,
            uint processId, uint threadId, uint flags);
        [DllImport("user32.dll")]
        static extern bool UnhookWinEvent(IntPtr hook);
        [DllImport("user32.dll")]
        static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")]
        static extern bool IsIconic(IntPtr hwnd);
        [DllImport("user32.dll")]
        static extern bool GetClientRect(IntPtr hwnd, out NativeRect rect);
        [DllImport("user32.dll")]
        static extern bool ClientToScreen(IntPtr hwnd, ref NativePoint point);
        [DllImport("user32.dll")]
        static extern uint GetDpiForWindow(IntPtr hwnd);
        [DllImport("user32.dll", ExactSpelling = true)]
        static extern int GetWindowLongW(IntPtr hwnd, int index);
        [DllImport("user32.dll", ExactSpelling = true)]
        static extern int SetWindowLongW(IntPtr hwnd, int index, int value);
        [DllImport("user32.dll")]
        static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
    }
}
