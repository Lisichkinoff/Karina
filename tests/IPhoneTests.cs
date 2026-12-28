using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Karina;

class IPhoneTests
{
    static int count, result = 1;
    static void Check(bool value, string message)
    {
        if (!value) throw new Exception(message);
        count++;
        Console.WriteLine("PASS " + message);
    }
    static async Task Until(Func<bool> predicate)
    {
        var watch = Stopwatch.StartNew();
        while (!predicate())
        {
            if (watch.ElapsedMilliseconds > 10000) throw new TimeoutException("iPhone UI test timed out");
            await Task.Delay(20);
        }
    }
    static T Get<T>(Window window, string name) where T : FrameworkElement
    {
        var element = window.FindName(name) as T;
        var host = window.FindName("SetupHost") as ContentControl;
        return element ?? (host == null ? null : (T)((FrameworkElement)host.Content).FindName(name));
    }
    static void Click(Window window, string name) { Get<Button>(window, name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); }

    [StructLayout(LayoutKind.Sequential)]
    struct ClientRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    static extern bool GetClientRect(IntPtr handle, out ClientRect rect);
    [DllImport("user32.dll")]
    static extern bool IsWindow(IntPtr handle);
    [DllImport("user32.dll")]
    static extern bool GetWindowRect(IntPtr handle, out ClientRect rect);
    [DllImport("user32.dll")]
    static extern IntPtr SendMessage(IntPtr handle, int message, IntPtr wParam, IntPtr lParam);

    static void Snapshot(Window window, string name)
    {
        window.UpdateLayout();
        var content = (FrameworkElement)window.Content;
        var bitmap = new RenderTargetBitmap((int)content.ActualWidth, (int)content.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(content);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using (var file = File.Create(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, name))) encoder.Save(file);
    }

    [STAThread]
    static int Main()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Startup += async (sender, args) =>
        {
            try
            {
                Check(Marshal.SizeOf(typeof(IPhoneMirrorEngine.Device)) == 1184 &&
                    Marshal.SizeOf(typeof(IPhoneMirrorEngine.CaptureStatus)) == 464, "Native API 18 layouts match the x64 header");
                var engine = new FakeEngine();
                var dialog = new IPhoneMirrorDialog(engine);
                var timing = new System.Collections.Generic.List<string>();
                dialog.StartupLog = timing.Add;
                dialog.LayoutPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "iphone-" + Guid.NewGuid().ToString("N") + ".json");
                string streamName = null;
                int? journalFps = null;
                dialog.Statistics = (name, dimensions, fps) => { streamName = name; journalFps = fps; };
                var window = dialog.Window;
                Check(app.Windows.Count == 1, "Loading the theme does not leave an invisible window that keeps the process alive");
                window.Show();
                await Task.Delay(100);
                var frame = Get<Border>(window, "WindowFrame");
                Check(frame.CornerRadius.TopLeft == 26 && frame.Clip is RectangleGeometry &&
                    Get<Button>(window, "Start").ActualHeight == 44 && Get<Button>(window, "Stop").ActualHeight == 44,
                    "iPhone uses the rounded Karina frame and matched action heights");
                Snapshot(window, "iphone-airplay.png");
                Click(window, "MaximizeButton");
                await Until(() => window.WindowState == WindowState.Maximized);
                Check(frame.Clip == null && frame.CornerRadius.TopLeft == 0, "The iPhone caption button maximizes to the work area");
                Click(window, "MaximizeButton");
                await Until(() => window.WindowState == WindowState.Normal && frame.Clip != null);
                Check(engine.InitializeCalls == 0 && engine.UsbCalls == 0, "Opening iPhone does not wait for native initialization or USB");
                Check(Get<ComboBox>(window, "Transport").SelectedIndex == 1 && Get<Button>(window, "Start").IsEnabled,
                    "AirPlay is immediately selectable on first open");
                Check(Get<TextBlock>(window, "Instructions").Text.Contains("Пункт управления"), "Instructions identify the screen mirroring control");

                Click(window, "Start");
                await Until(() => Get<TextBlock>(window, "Status").Text.Contains("ожидаем iPhone"));
                Check(!Get<TextBlock>(window, "Status").Text.Contains("AirPlay готов"), "Receiver startup is not reported as verified connectivity");
                Check(engine.InitializeCalls == 1 && engine.UsbCalls == 0, "AirPlay starts without probing any USB driver");
                await Until(() => Get<Button>(window, "Network").IsEnabled);
                Check(Get<Button>(window, "Network").IsEnabled, "Network setup remains accessible while waiting for a phone");
                engine.Listening = false;
                await Until(() => engine.Listening);
                Check(engine.InitializeCalls == 1, "A stopped AirPlay receiver restarts without reinitializing USB");

                engine.WirelessDevice = true;
                await Until(() => engine.HasSession && engine.FrameChecks > 0);
                Check(window.OwnedWindows.Count == 0 && !engine.AttachStarted,
                    "Waiting for the first decoded frame keeps the connection window on screen");
                engine.VideoReady = true;
                await Until(() => engine.AttachStarted);
                Check(!engine.AttachOnUiThread, "Native renderer attachment runs off the UI thread");
                // A dispatcher continuation must run while the native renderer is held.
                Check(window.IsVisible && !engine.Attached, "Window stays responsive during slow renderer creation");
                engine.AttachGate.Set();
                await Until(() => Get<TextBlock>(window, "Status").Text.Contains("iPhone подключён"));
                var mirror = window.OwnedWindows.Cast<Window>().Single();
                mirror.UpdateLayout();
                bool visible = mirror.IsVisible;
                bool separate = Get<Grid>(window, "Preview") == null;
                var showStream = Get<Button>(window, "ShowStream");
                if (!visible || mirror.Height <= mirror.Width || mirror.ResizeMode != ResizeMode.CanResize || !separate)
                    throw new Exception("Invalid portrait stream window: " + mirror.Width + " × " + mirror.Height +
                        ", visible=" + visible + ", separate=" + separate + ", resize=" + mirror.ResizeMode);
                await Until(() => showStream.Visibility == Visibility.Visible);
                Check(true, "A portrait stream opens in a separate resizable window");
                await Until(() => !Get<TextBlock>(mirror, "StreamStatus").Text.Contains("—"));
                Check(Get<TextBlock>(mirror, "StreamStatus").Text.EndsWith("FPS"), "The title bar displays the measured input frame rate");
                Check(streamName != null && streamName.Contains("AirPlay") && journalFps.HasValue,
                    "AirPlay forwards measured input FPS to the main journal");
                var preview = engine.AttachedWindow;
                ClientRect initial, resized;
                Check(GetClientRect(preview, out initial), "iPhone attaches the preview to a valid child window");
                var mirrorHandle = new WindowInteropHelper(mirror).Handle;
                ClientRect bounds;
                Check(GetWindowRect(mirrorHandle, out bounds) &&
                    SendMessage(mirrorHandle, 0x84, IntPtr.Zero, new IntPtr(((bounds.Bottom - 2) << 16) | ((bounds.Right - 2) & 0xffff))) == new IntPtr(17),
                    "The corner is a native drag-to-resize target");
                Snapshot(mirror, "iphone-stream-window.png");
                int polls = engine.StatusCalls;
                mirror.Left += 22;
                mirror.Width += 66;
                mirror.Height -= 50;
                mirror.UpdateLayout();
                await Until(() => engine.StatusCalls > polls);
                Check(engine.HasSession && engine.AttachedWindow == preview && engine.AttachCalls == 1 &&
                    GetClientRect(preview, out resized) && resized.Right > initial.Right && resized.Bottom < initial.Bottom,
                    "Moving and resizing iPhone keeps the same live preview window");
                engine.Landscape = true;
                await Until(() => mirror.ActualWidth > mirror.ActualHeight);
                Check(engine.AttachCalls == 1, "Rotating the phone resizes the window without restarting the renderer");
                Click(mirror, "Pin");
                Check(mirror.Topmost, "Stream window can be pinned");
                Click(mirror, "Fullscreen");
                await Until(() => !Get<DockPanel>(mirror, "Caption").IsVisible);
                Click(mirror, "Fullscreen");
                await Until(() => Get<DockPanel>(mirror, "Caption").IsVisible);
                Check(mirror.ResizeMode == ResizeMode.CanResize && engine.AttachedWindow == preview,
                    "Exiting fullscreen restores resizing and retains the existing preview");
                engine.WirelessDevice = false;
                engine.Disconnected = true;
                await Until(() => !mirror.IsVisible && !engine.HasSession);
                Check(engine.Listening && !IsWindow(preview), "Disconnect closes the video window and keeps AirPlay ready for reconnect");
                Check(timing.Any(t => t.Contains("Ожидание выбора")) && timing.Any(t => t.Contains("Первый кадр получен")),
                    "AirPlay logs the wait and received frame separately: " + string.Join(" / ", timing));
                await Until(() => dialog.ConnectionStatus.Contains("снова выберите"));
                Check(engine.Listening, "AirPlay explains how to select the receiver again");
                Check(streamName == null && !journalFps.HasValue, "Disconnect clears the iPhone journal source");
                engine.Disconnected = false;
                engine.WirelessDevice = true;
                await Until(() => window.OwnedWindows.Count == 1 && engine.AttachCalls == 2);
                engine.Failed = true;
                await Until(() => Get<TextBlock>(window, "Status").Text.Contains("test decoder failure") && Get<Button>(window, "Start").IsEnabled);
                Check(!engine.HasSession && !engine.Listening && Get<Button>(window, "Start").IsEnabled,
                    "Session failure tears down resources and allows retry with a useful error");

                engine.WirelessDevice = false;
                engine.Failed = false;
                Get<ComboBox>(window, "Transport").SelectedIndex = 0;
                await Until(() => Get<Button>(window, "Start").IsEnabled);
                Check(engine.UsbCalls == 1 && !engine.MetadataRefresh, "USB selection uses lightweight discovery");
                Click(window, "Start");
                await Until(() => Get<TextBlock>(window, "Status").Text.Contains("iPhone подключён"));
                Check(!engine.LastStartWireless && !engine.LastUsbCompatibility, "USB starts with the phone's default capture resolution");
                var usbWindow = window.OwnedWindows.Cast<Window>().Single();
                usbWindow.Close();
                await Until(() => !usbWindow.IsVisible && Get<Button>(window, "Start").IsEnabled);
                Check(!engine.HasSession && window.IsVisible, "Closing the video stops USB and restores connection controls");
                await dialog.ConnectSavedUsb("different", true);
                Check(!engine.HasSession && Get<ComboBox>(window, "Devices").SelectedIndex < 0, "A saved iPhone card never starts a different USB device");
                await dialog.ConnectSavedUsb("test", true);
                await Until(() => Get<TextBlock>(window, "Status").Text.Contains("iPhone подключён"));
                Check(engine.LastUsbCompatibility, "The optional lighter USB mode reaches the capture engine");
                var previous = window.OwnedWindows.Cast<Window>().Single();
                previous.Width = 544;
                previous.Height = 306;
                previous.UpdateLayout();
                engine.UsbId = "other";
                DateTime now = DateTime.UtcNow;
                dialog.UtcNow = () => now;
                engine.Disconnected = true;
                await Until(() => !engine.HasSession && !previous.IsVisible && dialog.CurrentUsbId == "test");
                engine.Disconnected = false;
                int previousChecks = engine.UsbCalls;
                now = now.AddSeconds(3);
                await Until(() => engine.UsbCalls > previousChecks);
                Check(!engine.HasSession && Get<Button>(window, "Stop").IsEnabled, "USB recovery ignores a different iPhone and can be stopped");
                Check(dialog.ConnectionStatus.Contains("42 с"), "Recovery shows the remaining USB search time");
                engine.UsbId = "test";
                now = now.AddSeconds(37);
                await Until(() => engine.HasSession && window.OwnedWindows.Count == 1 && Get<TextBlock>(window, "Status").Text.Contains("iPhone подключён"));
                var restored = window.OwnedWindows.Cast<Window>().Single();
                Check(engine.LastUsbCompatibility && Math.Abs(restored.Width - 544) <= 1 && Math.Abs(restored.Height - 306) <= 1,
                    "USB resumes only the previous phone with its compatibility mode and saved window bounds");
                engine.Disconnected = true;
                await Until(() => !engine.HasSession && !restored.IsVisible && dialog.CurrentUsbId == "test");
                engine.Disconnected = false;
                now = now.AddSeconds(50);
                await Until(() => dialog.ConnectionStatus.Contains("не вернулся"));
                Check(!engine.HasSession && dialog.CurrentUsbId == null, "After 50 seconds a USB iPhone requires a manual restart");
                await dialog.ConnectSavedUsb("test", true);
                await Until(() => window.OwnedWindows.Count == 1 && dialog.ConnectionStatus.Contains("iPhone подключён"));
                engine.Disconnected = true;
                await Until(() => !engine.HasSession && window.OwnedWindows.Count == 0 && dialog.CurrentUsbId == "test");
                engine.Disconnected = false;
                engine.ProbeGate.Reset();
                previousChecks = engine.UsbCalls;
                now = now.AddSeconds(2);
                await Until(() => engine.UsbCalls > previousChecks);
                Click(window, "Stop");
                engine.ProbeGate.Set();
                await Until(() => !dialog.Active);
                Check(!engine.HasSession && window.OwnedWindows.Count == 0 && dialog.CurrentUsbId == null,
                    "Stop during a USB probe discards the returning iPhone");
                await dialog.ConnectSavedUsb("test", true);
                await Until(() => window.OwnedWindows.Count == 1 && dialog.ConnectionStatus.Contains("iPhone подключён"));
                bool closed = false;
                window.Closed += (s, e) => closed = true;
                Click(window, "CloseButton");
                await Until(() => closed);
                File.Delete(dialog.LayoutPath);
                Check(engine.Disposed && !engine.HasSession && engine.PreviewAliveOnStop,
                    "Closing waits for native cleanup before destroying preview");

                var slowEngine = new FakeEngine { SlowInitialize = true };
                var slowWindow = new IPhoneMirrorDialog(slowEngine).Window;
                slowWindow.Show();
                Click(slowWindow, "Start");
                await Until(() => slowEngine.InitializeCalls != 0);
                bool slowClosed = false;
                slowWindow.Closed += (s, e) => slowClosed = true;
                slowWindow.Close();
                Check(!slowClosed && !slowEngine.Disposed, "Close during startup does not race native disposal");
                slowEngine.InitializeGate.Set();
                await Until(() => slowClosed);
                Check(slowEngine.Disposed && !slowEngine.Listening, "Close requested during startup completes without a second click");
                Console.WriteLine(count + " iPhone checks passed.");
                result = 0;
            }
            catch (Exception error) { Console.Error.WriteLine(error); }
            finally { app.Shutdown(); }
        };
        app.Run();
        return result;
    }

    sealed class FakeEngine : IIPhoneMirrorEngine
    {
        readonly int uiThread = Thread.CurrentThread.ManagedThreadId;
        public int InitializeCalls, UsbCalls, AttachCalls, StatusCalls, FrameChecks;
        public IntPtr AttachedWindow;
        public volatile bool Listening, WirelessDevice, AttachStarted, Attached, Failed, Disposed, VideoReady, Landscape, Disconnected;
        public bool PreviewAliveOnStop;
        public bool AttachOnUiThread, MetadataRefresh, LastStartWireless, LastUsbCompatibility, SlowInitialize;
        public readonly ManualResetEventSlim AttachGate = new ManualResetEventSlim();
        public readonly ManualResetEventSlim ProbeGate = new ManualResetEventSlim(true);
        public readonly ManualResetEventSlim InitializeGate = new ManualResetEventSlim();
        public bool HasSession { get; private set; }
        public string UsbId = "test";
        public string DriverTool { get { return "unused.exe"; } }
        public void Initialize()
        {
            Interlocked.Increment(ref InitializeCalls);
            if (SlowInitialize && !InitializeGate.Wait(8000)) throw new TimeoutException();
        }
        public IPhoneMirrorEngine.Device[] Devices(bool wifi, bool refresh)
        {
            if (!wifi)
            {
                Interlocked.Increment(ref UsbCalls);
                if (!ProbeGate.Wait(8000)) throw new TimeoutException();
                MetadataRefresh = refresh;
            }
            return wifi && !WirelessDevice ? new IPhoneMirrorEngine.Device[0] :
                new[] { new IPhoneMirrorEngine.Device { Id = wifi ? "test" : UsbId, Name = "Test iPhone", UsbConnected = wifi ? 0 : 1 } };
        }
        public void Listen() { Listening = true; }
        public bool ReceiverReady() { if (!Listening) throw new IOException("Fixture receiver stopped"); return true; }
        public void Start(IPhoneMirrorEngine.Device device, bool wifi, bool usbCompatibility)
        {
            LastStartWireless = wifi;
            LastUsbCompatibility = usbCompatibility;
            HasSession = true;
        }
        public void Attach(IntPtr handle)
        {
            if (handle == IntPtr.Zero) throw new IOException("Missing preview HWND");
            AttachedWindow = handle;
            Interlocked.Increment(ref AttachCalls);
            AttachOnUiThread = Thread.CurrentThread.ManagedThreadId == uiThread;
            AttachStarted = true;
            if (!AttachGate.Wait(8000)) throw new TimeoutException();
            Attached = true;
        }
        public IPhoneMirrorEngine.CaptureStatus Status()
        {
            Interlocked.Increment(ref StatusCalls);
            return new IPhoneMirrorEngine.CaptureStatus { State = Failed ? 7 : Disconnected ? 6 : 4, VideoFrames = (ulong)StatusCalls * 15,
                Width = Landscape ? 2532u : 1170u, Height = Landscape ? 1170u : 2532u, Fps = 60,
                FailureKind = Disconnected ? 8 : 0, ErrorCode = Failed ? -4 : 0,
                FailureStage = Failed ? 7 : 0, Message = Failed ? "test decoder failure" : "" };
        }
        public bool HasVideoFrame() { Interlocked.Increment(ref FrameChecks); return VideoReady; }
        public BitmapSource CaptureFrame()
        {
            var image = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgr32, null, new byte[4], 4);
            image.Freeze();
            return image;
        }
        public void Stop()
        {
            if (HasSession) PreviewAliveOnStop = IsWindow(AttachedWindow);
            HasSession = false;
        }
        public void StopListening() { Listening = false; }
        public void Dispose() { Stop(); StopListening(); Disposed = true; }
    }
}
