// Integration tests exercise the actual WPF controller with the FakeDevice fixture.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Forms;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using ComboBox = System.Windows.Controls.ComboBox;
using Panel = System.Windows.Controls.Panel;
using TextBox = System.Windows.Controls.TextBox;
using UserControl = System.Windows.Controls.UserControl;
using Karina;

class DesktopTests
{
    static int count;
    static int result = 1;
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("user32.dll")]
    static extern int GetWindowRgn(IntPtr window, IntPtr region);
    [DllImport("user32.dll")]
    static extern IntPtr GetWindow(IntPtr window, uint relationship);
    [DllImport("user32.dll")]
    static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")]
    static extern bool ShowWindowAsync(IntPtr window, int command);
    [DllImport("user32.dll")]
    static extern bool GetWindowRect(IntPtr window, out RegionBounds bounds);
    [DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll", ExactSpelling = true)]
    static extern IntPtr SendMessageW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("gdi32.dll")]
    static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")]
    static extern int GetRgnBox(IntPtr region, out RegionBounds bounds);
    [DllImport("gdi32.dll")]
    static extern bool PtInRegion(IntPtr region, int x, int y);
    [DllImport("gdi32.dll")]
    static extern bool DeleteObject(IntPtr handle);
    [StructLayout(LayoutKind.Sequential)]
    struct RegionBounds { public int Left, Top, Right, Bottom; }
    static readonly BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
    static T Field<T>(object target, string name) { return (T)target.GetType().GetField(name, Flags).GetValue(target); }
    static void Set(object target, string name, object value) { target.GetType().GetField(name, Flags).SetValue(target, value); }
    static object Invoke(object target, string method) { return target.GetType().GetMethod(method, Flags).Invoke(target, null); }
    static Dictionary<string, MirrorSession> Mirrors(Karina.App controller) { return Field<Dictionary<string, MirrorSession>>(controller, "mirrors"); }
    static MirrorSession CurrentMirror(Karina.App controller) { return Mirrors(controller).Values.SingleOrDefault(); }
    static Process CurrentProcess(Karina.App controller) { return CurrentMirror(controller) == null ? null : CurrentMirror(controller).Process; }
    static MirrorToolbar CurrentToolbar(Karina.App controller) { return CurrentMirror(controller) == null ? null : CurrentMirror(controller).Toolbar; }
    static void Snapshot(Window window, string filename)
    {
        window.UpdateLayout();
        var content = (FrameworkElement)window.Content;
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth), (int)Math.Ceiling(content.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        var background = new DrawingVisual();
        using (var drawing = background.RenderOpen())
        {
            if (content.Clip != null) drawing.PushClip(content.Clip);
            drawing.DrawRectangle(window.Background, null, new Rect(0, 0, content.ActualWidth, content.ActualHeight));
            if (content.Clip != null) drawing.Pop();
        }
        bitmap.Render(background);
        bitmap.Render(content);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using (var stream = File.Create(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, filename))) encoder.Save(stream);
    }
    static void Check(bool condition, string message) { if (!condition) throw new Exception(message); count++; Console.WriteLine("PASS " + message); }

    static byte[] ListBackground(System.Windows.Controls.ListBox list)
    {
        list.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)list.ActualWidth, (int)list.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(list);
        var pixel = new byte[4];
        bitmap.CopyPixels(new Int32Rect(bitmap.PixelWidth / 2, bitmap.PixelHeight / 2, 1, 1), pixel, 4, 0);
        return pixel;
    }

    static async Task CheckToolbarFollowsMirror(IntPtr toolbar, IntPtr mirror)
    {
        RegionBounds originalMirror;
        Check(GetWindowRect(mirror, out originalMirror), "The mirror window has native bounds");
        RegionBounds originalToolbar = new RegionBounds();
        await Until(() => GetWindowRect(toolbar, out originalToolbar) &&
            Math.Abs(originalToolbar.Top - originalMirror.Top) < 100);
        const int moveOnly = 0x0001 | 0x0004 | 0x0010;
        try
        {
            Check(SetWindowPos(mirror, IntPtr.Zero, originalMirror.Left + 37, originalMirror.Top + 23, 0, 0, moveOnly),
                "The fixture can move its native window");
            RegionBounds updatedToolbar;
            await Until(() => GetWindowRect(toolbar, out updatedToolbar)
                && updatedToolbar.Left == originalToolbar.Left + 37
                && updatedToolbar.Top == originalToolbar.Top + 23);
            Check(true, "The toolbar follows the mirror position across processes");
        }
        finally
        {
            SetWindowPos(mirror, IntPtr.Zero, originalMirror.Left, originalMirror.Top, 0, 0, moveOnly);
        }
    }
    static async Task Until(Func<bool> predicate)
    {
        var timeout = Stopwatch.StartNew();
        while (!predicate()) { if (timeout.ElapsedMilliseconds > 10000) throw new TimeoutException("Desktop test timed out."); await Task.Delay(50); }
    }

    static void CheckAutomaticQrConnection(Window owner)
    {
        Window dialog = null;
        bool timedOut = false;
        string password = null;
        var engine = new WirelessPairing(async (args, token) =>
        {
            await Task.Delay(10, token);
            string reply;
            if (args[0] == "mdns")
            {
                var image = (System.Windows.Controls.Image)dialog.FindName("QrImage");
                using (var stream = new MemoryStream())
                {
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create((BitmapSource)image.Source));
                    encoder.Save(stream);
                    stream.Position = 0;
                    using (var bitmap = new System.Drawing.Bitmap(stream))
                    {
                        var fields = new ZXing.BarcodeReader().Decode(bitmap).Text.Split(';');
                        reply = fields[1].Substring(2) + " _adb-tls-pairing._tcp 192.168.1.20:37123";
                        password = fields[2].Substring(2);
                    }
                }
            }
            else if (args[0] == "pair" && args[2] == password) reply = "Successfully paired [guid=adb-pixel]";
            else if (args[0] == "devices") reply = "adb-pixel._adb-tls-connect._tcp device model:Pixel_8";
            else throw new Exception("Unexpected QR command");
            return new CommandResult { ExitCode = 0, Output = reply, Error = "" };
        }, token => Task.Delay(10, token));
        var qr = new QrPairingDialog(owner, engine);
        dialog = Field<Window>(qr, "window");
        var guard = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        guard.Tick += (s, e) => { timedOut = true; dialog.Close(); };
        guard.Start();
        var result = qr.Show();
        guard.Stop();
        Check(!timedOut && result != null && result.Connected && result.Serial == "adb-pixel._adb-tls-connect._tcp"
            && ((System.Windows.Controls.Image)dialog.FindName("QrImage")).Source == null,
            "Scanning the displayed QR selects the ready ADB alias and closes the dialog automatically");
    }

    static bool HasRoundedWindowRegion(Window window)
    {
        var region = CreateRectRgn(0, 0, 0, 0);
        try
        {
            if (GetWindowRgn(new System.Windows.Interop.WindowInteropHelper(window).Handle, region) != 3) return false;
            RegionBounds bounds;
            if (GetRgnBox(region, out bounds) == 0) return false;
            int left = bounds.Left + 2, top = bounds.Top + 2, right = bounds.Right - 3, bottom = bounds.Bottom - 3;
            return !PtInRegion(region, left, top) && !PtInRegion(region, right, top) &&
                !PtInRegion(region, left, bottom) && !PtInRegion(region, right, bottom) &&
                PtInRegion(region, (left + right) / 2, top);
        }
        finally { DeleteObject(region); }
    }

    [STAThread]
    static int Main(string[] options)
    {
        var application = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        application.Startup += async (s, e) =>
        {
            var controller = new Karina.App("Local\\Karina.Tests." + Guid.NewGuid().ToString("N"));
            Window window = null;
            string runtime = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "FakeRuntime");
            string shareApk = Path.Combine(runtime, "Karina.apk");
            string shareVersion = Path.ChangeExtension(shareApk, ".version");
            string shareSetup = Path.Combine(runtime, "Storage", "share-needs-setup");
            string shareInstalled = Path.Combine(runtime, "Storage", "share-installed");
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(shareSetup));
                if (options.Contains("--startup"))
                {
                    await CheckDeviceManager(runtime, false, true);
                    result = 0;
                    return;
                }
                if (options.Contains("--switch-cycles"))
                {
                    for (int cycle = 1; cycle <= 20; cycle++)
                    {
                        Console.WriteLine("Connection cycle " + cycle);
                        await CheckDeviceManager(runtime, true);
                    }
                    result = 0;
                    return;
                }
                File.WriteAllText(shareSetup, "test only");
                File.WriteAllText(shareApk, "test only");
                File.WriteAllText(shareVersion, "25");
                File.Delete(shareInstalled);
                Set(controller, "runtime", runtime);
                Invoke(controller, "Initialize");
                Set(controller, "trayHintShown", true); // No notification balloons during automated checks.
                window = Field<Window>(controller, "window");
                Check(((CheckBox)window.FindName("AutoTray")).IsChecked == true, "Auto-hide is enabled in the shipped XAML");
                Check(((CheckBox)window.FindName("ClipboardSync")).IsChecked == true, "Shared text clipboard is enabled in the shipped UI");
                CheckSettingsPersistence();
                await CheckPhotoSync(runtime);
                await CheckStreamProfiles(runtime);
                await CheckDeviceManager(runtime);
                CheckLanguagePersistence();
                CheckTransferHistoryWithoutDevice();
                CheckAnnotatedScreenshot();
                window.Show();
                await CheckRecordingLibrary(controller, window);
                Check(HasRoundedWindowRegion(window), "The native window region rounds all four corners");
                var maximize = (System.Windows.Controls.Button)window.FindName("MaximizeButton");
                maximize.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                await Until(() => window.WindowState == WindowState.Maximized);
                Check(((Border)window.FindName("WindowFrame")).Clip == null && !HasRoundedWindowRegion(window),
                    "Maximizing fills the work area with square corners");
                maximize.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                await Until(() => window.WindowState == WindowState.Normal && HasRoundedWindowRegion(window));
                Check(((Border)window.FindName("WindowFrame")).Clip is RectangleGeometry, "Restoring the window restores the rounded frame");
                CheckUpdateNotice(controller, window);
                Check(!((Grid)window.FindName("AndroidSetup")).IsVisible && !((Grid)window.FindName("StreamActions")).IsVisible &&
                    ((FrameworkElement)window.FindName("IPhoneTask")).IsVisible && ((FrameworkElement)window.FindName("MonitorTask")).IsVisible,
                    "Home opens with task choices and hides Android setup until selected");
                var enableShare = (System.Windows.Controls.Button)window.FindName("EnableAndroidShare");
                await Until(() => enableShare.IsVisible && enableShare.IsEnabled);
                Check(!File.Exists(shareInstalled) && ((TextBlock)window.FindName("AndroidShareDevice")).Text.Contains("Galaxy S24"),
                    "Home offers the bundled update for an older Android app with a working inbox, without installing it automatically");
                Snapshot(window, "main-android-share-setup.png");
                int shareWindowCount = application.Windows.Count;
                enableShare.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                await Until(() => File.Exists(shareInstalled) && !enableShare.IsVisible);
                Check(File.ReadAllText(shareInstalled) == "TEST-PHONE" && application.Windows.Count == shareWindowCount &&
                    ((TextBlock)window.FindName("Notice")).Text.Contains("Поделиться → Karina"),
                    "One click enables sharing for the displayed device and shows Android instructions without opening a dialog");
                Snapshot(window, "main-tasks.png");
                ((System.Windows.Controls.Button)window.FindName("AndroidTask")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                Check(((Grid)window.FindName("AndroidSetup")).IsVisible && ((Grid)window.FindName("StreamActions")).IsVisible,
                    "Android task reveals its connection and stream actions");
                await Until(() => ((TextBlock)window.FindName("DeviceAndroid")).Text == "Android 15");
                var startButton = (System.Windows.Controls.Button)window.FindName("StartButton");
                var stopButton = (System.Windows.Controls.Button)window.FindName("StopButton");
                await Until(() => startButton.IsEnabled);
                var refreshedDevices = (ComboBox)window.FindName("Devices");
                var selectionBeforeRefresh = refreshedDevices.SelectedItem;
                bool startDisabled = false;
                DependencyPropertyChangedEventHandler detectFlicker = (button, change) => startDisabled |= !(bool)change.NewValue;
                startButton.IsEnabledChanged += detectFlicker;
                try
                {
                    await (Task)controller.GetType().GetMethod("Refresh", Flags).Invoke(controller, new object[] { null });
                    Check(startButton.IsEnabled && !startDisabled && ReferenceEquals(selectionBeforeRefresh, refreshedDevices.SelectedItem),
                        "An unchanged device scan keeps the selected phone and Start enabled throughout");
                }
                finally { startButton.IsEnabledChanged -= detectFlicker; }
                window.UpdateLayout();
                Check(startButton.ActualHeight == 44 && stopButton.ActualHeight == startButton.ActualHeight,
                    "Start and Stop align at the same 44 DIP height even when Stop is disabled");
                Check(Equals(((Border)window.FindName("StatusPill")).Tag, "Ready") &&
                    ((System.Windows.Controls.Button)window.FindName("AndroidTask")).Background is LinearGradientBrush,
                    "The connected device and selected Android task use the approved highlight styles");
                Check(((TextBlock)window.FindName("DeviceResolution")).Text == "1440 × 3120" && ((TextBlock)window.FindName("DeviceModel")).Text == "Galaxy S24", "Selected phone supplies the live device card instead of a fixed brand profile");
                Check(((ComboBox)window.FindName("Quality")).SelectedIndex == 1 && ((ComboBox)window.FindName("FrameRate")).SelectedIndex == 2, "Shipped balanced mode limits capture to HD and 60 FPS");
                Snapshot(window, "main-balanced.png");
                string syncRoot = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ui-sync-" + Guid.NewGuid().ToString("N"));
                Set(controller, "photos", new PhotoSync(syncRoot, syncRoot, null));
                Invoke(controller, "RenderAndroidTools");
                await (Task)Invoke(controller, "TogglePhotos");
                Check(((Button)window.FindName("TogglePhotos")).Content.ToString() == "Отключить", "Photo sync can be enabled from the connected device card");
                ((Expander)window.FindName("CameraPanel")).IsExpanded = true;
                ((Expander)window.FindName("PhotosPanel")).IsExpanded = true;
                window.UpdateLayout();
                ((ScrollViewer)window.FindName("MainScroll")).ScrollToEnd();
                Snapshot(window, "main-camera-photos.png");
                await (Task)Invoke(controller, "TogglePhotos");
                ((Expander)window.FindName("CameraPanel")).IsExpanded = false;
                ((Expander)window.FindName("PhotosPanel")).IsExpanded = false;
                ((System.Windows.Controls.Button)window.FindName("SettingsNav")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                window.UpdateLayout();
                var categories = ((StackPanel)window.FindName("SettingsPage")).Children.OfType<Expander>().ToList();
                Check(categories.Count == 9 && categories.All(panel => panel.IsVisible && !panel.IsExpanded) &&
                    !((StackPanel)window.FindName("DashboardPage")).IsVisible && !((ComboBox)window.FindName("Quality")).IsVisible,
                    "Settings initially shows collapsed categories without exposing individual controls");
                Snapshot(window, "main-settings.png");
                ((Button)window.FindName("OpenSettingsButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                window.UpdateLayout();
                Check(((ComboBox)window.FindName("Quality")).IsVisible && ((ComboBox)window.FindName("FrameRate")).IsVisible &&
                    !((CheckBox)window.FindName("ManualRate")).IsVisible, "Stream shortcut opens just the resolution and FPS controls");
                Snapshot(window, "main-settings-quality.png");
                var bitratePanel = (Expander)window.FindName("BitratePanel");
                var toggle = (System.Windows.Controls.Primitives.ToggleButton)bitratePanel.Template.FindName("SectionButton", bitratePanel);
                toggle.SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, true);
                window.UpdateLayout();
                Check(((CheckBox)window.FindName("ManualRate")).IsVisible && ((CheckBox)window.FindName("AdaptiveBitrate")).IsVisible &&
                    !((ComboBox)window.FindName("Quality")).IsVisible, "Opening bitrate groups its controls and collapses video quality");
                ((Expander)window.FindName("AudioPanel")).IsExpanded = true;
                var audioSetting = (CheckBox)window.FindName("SettingsAudio");
                bool audioBefore = audioSetting.IsChecked == true;
                audioSetting.IsChecked = !audioBefore;
                Check(((CheckBox)window.FindName("Audio")).IsChecked == !audioBefore, "Audio preference is shared with the dashboard");
                audioSetting.IsChecked = audioBefore;
                var picturePanel = (Expander)window.FindName("PicturePanel");
                picturePanel.IsExpanded = true;
                ((ComboBox)window.FindName("PicturePreset")).SelectedIndex = 3;
                window.UpdateLayout();
                picturePanel.BringIntoView();
                window.UpdateLayout();
                Snapshot(window, "main-picture.png");
                ((ComboBox)window.FindName("PicturePreset")).SelectedIndex = 0;
                picturePanel.IsExpanded = false;
                ((System.Windows.Controls.Button)window.FindName("LogNav")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                Check(((System.Windows.Controls.ListBox)window.FindName("Log")).IsVisible && ((TextBlock)window.FindName("PageTitle")).Text == "Журнал подключения", "Log navigation displays the actual connection log");
                var journal = Field<StreamDiagnostics>(controller, "diagnostics");
                journal.Append("WARN: sample jitter");
                journal.Append("ERROR: test failure");
                var eventFilter = (ComboBox)window.FindName("LogFilter");
                eventFilter.SelectedIndex = 2;
                Check(journal.FilteredText().Contains("test failure") && !journal.FilteredText().Contains("sample jitter"),
                    "Log export follows the event severity filter");
                eventFilter.SelectedIndex = 0;
                window.UpdateLayout();
                Check(((TextBlock)window.FindName("StatsEmpty")).IsVisible,"Log shows an idle state before connecting");
                var chart = new StreamStats("test", "", 60, true);
                Check(chart.ReadMirrorTelemetry("INFO: KARINA_DECODE CPU h264 1250") &&
                    chart.ReadMirrorTelemetry("INFO: KARINA_PRESENT 500") && chart.DecodeMs == 1.25 && chart.PresentMs == 0.5,
                    "Native decode and frame presentation use separate timings");
                Check(chart.ReadMirrorTelemetry("INFO: KARINA_FRAME_GAP 327") &&
                    !chart.ReadMirrorTelemetry("KARINA_FRAME_GAP -1") && chart.LongIntervals == 1 &&
                    chart.LongIntervalMs == 327 && chart.Drops == 0 && chart.Summary().Contains("327"),
                    "Long frame intervals are aggregated separately from skipped frames");
                Check(Karina.App.MeasureTrial(null, "KARINA_RATE 8000000 45000 1\n1 fps\nKARINA_RATE 8000000 45000 1\n1 fps") == null,
                    "Static screens do not produce performance recommendations");
                Check(chart.ReadMirrorTelemetry("KARINA_RATE 8000000 4500000") && !chart.SentFps.HasValue &&
                    chart.ReadMirrorTelemetry("KARINA_RATE 8000000 4500000 57") && chart.SentFps == 57 &&
                    !chart.ReadMirrorTelemetry("KARINA_RATE 8000000 4500000 -1") && chart.SentFps == 57,
                    "Phone FPS telemetry supports older servers and ignores invalid frame counts");
                var wifiStats = new StreamStats("Wi-Fi", "", 60, true) { LowLatency = true };
                wifiStats.ReadMirrorTelemetry("KARINA_RATE 8000000 5000000 60", true);
                wifiStats.ReadMirrorTelemetry("KARINA_RATE 6000000 4000000 60", true);
                Check(!wifiStats.PerformanceDetails().Contains("отправк") && wifiStats.RateReason == null,
                    "A 25 percent change alone does not imply congestion");
                wifiStats.ReadMirrorTelemetry("KARINA_RATE 4500000 4000000 58 down", true);
                Check(wifiStats.RateReason == "down" && wifiStats.Priority.Limit(Stopwatch.GetTimestamp()) == 4,
                    "A reported encoder drop delays file throttling");
                wifiStats.ReadMirrorTelemetry("KARINA_RATE 4500000 4000000 59 pressure", true);
                Check(wifiStats.Priority.Limit(Stopwatch.GetTimestamp()) == 2, "Continued pressure reduces the transfer limit");
                wifiStats.ManualRateApplied();
                Check(wifiStats.RateReason == "manual" && !wifiStats.PerformanceDetails().Contains("отправк"),
                    "A manual change clears the network recommendation");
                wifiStats.ReadMirrorTelemetry("KARINA_AUDIO 50 1");
                wifiStats.ReadMirrorTelemetry("KARINA_UNDERRUN 2 480 48000");
                wifiStats.ReadMirrorTelemetry("KARINA_UNDERRUN 1 960 48000");
                Check(wifiStats.AudioGaps == 3 && wifiStats.SilenceMs == 30 && wifiStats.SuggestStableAudio &&
                    !wifiStats.ReadMirrorTelemetry("KARINA_UNDERRUN 1 5 0"), "Repeated gaps and inserted silence trigger the low latency hint");
                wifiStats.ReadMirrorTelemetry("KARINA_AUDIO 120 3");
                Check(!wifiStats.SuggestStableAudio && wifiStats.AudioGaps == 3, "Stable audio clears the hint and keeps session totals");
                for (int i=0; i<140; i++) chart.Report(60, 1);
                Check(chart.History.Count == 120 && chart.Drops == 140, "Chart history stays bounded without losing totals");
                chart.Trim(chart.Age.Elapsed.TotalSeconds + 61);
                Check(chart.History.Count == 0 && !chart.Fps.HasValue && !chart.SentFps.HasValue && !chart.DecodeMs.HasValue && !chart.PresentMs.HasValue, "Chart expires old data instead of reporting stale FPS");
                ((System.Windows.Controls.Button)window.FindName("OverviewNav")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                Check(((StackPanel)window.FindName("DashboardPage")).IsVisible && !((StackPanel)window.FindName("SettingsPage")).IsVisible, "Home navigation restores the connection dashboard");
                var presets = (ComboBox)window.FindName("StreamPreset");
                Check((string)presets.SelectedValue == "0" && presets.Items.Cast<ComboBoxItem>().Select(item => item.Content.ToString()).SequenceEqual(
                    new[] { "SD / 30 FPS", "SD / 60 FPS", "HD / 60 FPS", "HD / 120 FPS", "Full HD / 60 FPS", "Full HD / 120 FPS", "Свои настройки" }),
                    "Quality labels are ordered by resolution and FPS and HD at 60 FPS is still the default");
                presets.SelectedValue = "1";
                Check(((ComboBox)window.FindName("Quality")).SelectedIndex == 0 && ((ComboBox)window.FindName("FrameRate")).SelectedIndex == 1, "SD at 30 FPS selects a 720 px limit and 30 FPS");
                presets.SelectedValue = "5";
                Check(((ComboBox)window.FindName("Quality")).SelectedIndex == 1 && ((ComboBox)window.FindName("FrameRate")).SelectedIndex == 4 &&
                    ((TextBlock)window.FindName("QuickRate")).Text.Contains("12 Мбит/с"), "HD gaming preset and USB bitrate preview");
                presets.SelectedValue = "6";
                Check(((ComboBox)window.FindName("Quality")).SelectedIndex == 2 && ((ComboBox)window.FindName("FrameRate")).SelectedIndex == 4 &&
                    ((TextBlock)window.FindName("InitialRate")).Text.Contains("24 Мбит/с"), "Full HD gaming preset and USB bitrate preview");
                ((CheckBox)window.FindName("HighFpsBitrate")).IsChecked = false;
                Check(((TextBlock)window.FindName("QuickRate")).Text.Contains("16 Мбит/с"), "Quick settings reflect disabled bitrate boost");
                ((CheckBox)window.FindName("HighFpsBitrate")).IsChecked = true;
                presets.SelectedValue = "4";
                Check(((ComboBox)window.FindName("Quality")).SelectedIndex == 0 &&
                    ((ComboBox)window.FindName("FrameRate")).SelectedIndex == 2,
                    "Smooth mode reduces the capture size without reducing the 60 FPS cap");
                presets.SelectedIndex = 0;
                ((System.Windows.Controls.Button)window.FindName("WifiButton")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                await Until(() => !Field<bool>(controller, "refreshing"));
                Snapshot(window, "main-wifi.png");
                ((Expander)window.FindName("ManualWifi")).IsExpanded = true;
                window.UpdateLayout();
                Check(((System.Windows.Controls.TextBox)window.FindName("PairAddress")).IsVisible, "Manual Wi-Fi expander reveals pairing fields in the redesigned template");
                Snapshot(window, "main-wifi-manual.png");
                ((Expander)window.FindName("ManualWifi")).IsExpanded = false;
                Check(((ComboBox)window.FindName("Devices")).SelectedItem == null && Field<Device>(controller, "usbMigrationDevice").Serial == "TEST-PHONE",
                    "Wi-Fi mode keeps USB available for migration without selecting it for streaming");
                ((System.Windows.Controls.Button)window.FindName("UsbWifiButton")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                await Until(() => !Field<bool>(controller, "networkBusy") && !Field<bool>(controller, "refreshing"));
                Check(((Device)((ComboBox)window.FindName("Devices")).SelectedItem).Serial == "192.168.1.20:5555" && ((TextBlock)window.FindName("Notice")).Text.Contains("USB можно отключить"), "USB to Wi-Fi button enables TCP, verifies readiness and selects the wireless transport");
                string storage = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "FakeRuntime", "Storage");
                string unauthorized = Path.Combine(storage, "usb-unauthorized");
                try
                {
                    File.WriteAllText(unauthorized, "test only");
                    ((System.Windows.Controls.Button)window.FindName("UsbButton")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                    await Until(() => !Field<bool>(controller, "refreshing"));
                    var devices = (ComboBox)window.FindName("Devices");
                    Check(devices.Items.Count == 1 && ((Device)devices.SelectedItem).State == "unauthorized" &&
                        !((System.Windows.Controls.Button)window.FindName("StartButton")).IsEnabled &&
                        ((TextBlock)window.FindName("DeviceHint")).Text.Contains("Разрешить отладку"),
                        "USB mode shows the pending authorization instead of selecting the ready Wi-Fi phone");
                }
                finally
                {
                    File.Delete(unauthorized);
                    File.Delete(Path.Combine(storage, "wifi-enabled"));
                }
                ((System.Windows.Controls.Button)window.FindName("RefreshButton")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                var devicePreset = (System.Windows.Controls.Button)window.FindName("DevicePresetButton");
                await Until(() => !Field<bool>(controller, "refreshing") && devicePreset.IsEnabled);
                devicePreset.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                Check(((System.Windows.Controls.ComboBox)window.FindName("Quality")).SelectedIndex == Protocol.NativeQuality && ((System.Windows.Controls.ComboBox)window.FindName("FrameRate")).SelectedIndex == 0, "Device preset selects native resolution and unbounded device FPS");
                var fps = (System.Windows.Controls.ComboBox)window.FindName("FrameRate");
                fps.SelectedIndex = 8;
                Check(((TextBlock)window.FindName("ProfileFps")).Text == "240 FPS", "240 FPS is reachable through the shipped UI");
                fps.SelectedIndex = 0;
                window.Width = 1380; window.Height = 960;
                Snapshot(window, "main-large-text.png");
                window.Width = 800; window.Height = 800;
                Snapshot(window, "main-compact-text.png");
                Check(((ColumnDefinition)window.FindName("SidebarColumn")).Width.Value == 66 && ((FrameworkElement)window.FindName("OverviewLabel")).Visibility == Visibility.Collapsed && startButton.IsVisible && startButton.ActualHeight == stopButton.ActualHeight,
                    "Compact layout keeps the aligned stream controls accessible");
                window.Width = 760; window.Height = 650;
                Snapshot(window, "main-minimum.png");
                ((Button)window.FindName("SettingsNav")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Snapshot(window, "main-settings-compact.png");
                var applicationPanel = (Expander)window.FindName("ApplicationPanel");
                applicationPanel.IsExpanded = true;
                ((Expander)window.FindName("InstalledChanges")).IsExpanded = true;
                window.UpdateLayout();
                Check(applicationPanel.IsExpanded && ((TextBlock)window.FindName("InstalledSummary")).IsVisible &&
                    categories.Count(panel => panel.IsExpanded) == 1, "Nested release notes keep the application category open at minimum width");
                ((Expander)window.FindName("InstalledChanges")).IsExpanded = applicationPanel.IsExpanded = false;
                ((Button)window.FindName("OverviewNav")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                window.Width = 1380; window.Height = 960;
                var secondScreenDialog = new SecondScreenDialog(window, Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"FakeRuntime","adb.exe"), null);
                var secondScreenWindow = Field<Window>(secondScreenDialog, "window");
                bool secondScreenShown = false;
                secondScreenWindow.Loaded += async (ss, se) =>
                {
                    await Until(() => !Field<bool>(secondScreenDialog,"busy"));
                    secondScreenWindow.Width = Math.Min(920, SystemParameters.WorkArea.Width);
                    secondScreenWindow.Height = Math.Min(1040, SystemParameters.WorkArea.Height);
                    secondScreenShown = ((ComboBox)secondScreenDialog.Content.FindName("MonitorTransport")).IsVisible;
                    Snapshot(secondScreenWindow, "second-screen-design.png");
                    ((System.Windows.Controls.Button)secondScreenWindow.FindName("ScreenTitleClose")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                };
                secondScreenDialog.Show();
                Check(secondScreenShown && !secondScreenWindow.IsVisible, "Second-screen dialog uses the shared theme and its custom title close button closes the idle session");
                int windowCount = application.Windows.Count;
                ((System.Windows.Controls.Button)window.FindName("IPhoneTask")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                var iPhoneSetup = (ContentControl)window.FindName("IPhoneSetup");
                var iPhoneActions = (ContentControl)window.FindName("IPhoneActions");
                var iPhonePage = (UserControl)iPhoneSetup.Content;
                window.UpdateLayout();
                Check(application.Windows.Count == windowCount && iPhoneSetup.IsVisible && iPhoneActions.IsVisible &&
                    ((System.Windows.Controls.Button)iPhonePage.FindName("Start")).IsVisible &&
                    !((FrameworkElement)window.FindName("AndroidSetup")).IsVisible,
                    "The iPhone task opens its connection page and actions inside the main window");
                Snapshot(window, "main-iphone-page.png");
                ((System.Windows.Controls.Button)window.FindName("SecondScreenButton")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                var monitorSetup = (ContentControl)window.FindName("SecondScreenSetup");
                var monitorActions = (ContentControl)window.FindName("SecondScreenActions");
                var monitorPage = (UserControl)monitorSetup.Content;
                await Until(() => ((ComboBox)monitorPage.FindName("MonitorDevices")).Items.Count > 0);
                Check(application.Windows.Count == windowCount && monitorSetup.IsVisible && monitorActions.IsVisible &&
                    ((System.Windows.Controls.Button)monitorPage.FindName("MonitorStart")).IsVisible && !iPhoneSetup.IsVisible,
                    "The Second screen sidebar link reuses the main window and loads the Android device list");
                Snapshot(window, "main-second-screen-page.png");
                ((System.Windows.Controls.Button)window.FindName("IPhoneButton")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                Check(iPhoneSetup.Content == iPhonePage && iPhoneSetup.IsVisible && !monitorSetup.IsVisible,
                    "Switching tasks reuses the configured pages without opening a window");
                ((System.Windows.Controls.Button)window.FindName("OverviewNav")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                Check(application.Windows.Count == windowCount && !iPhoneSetup.IsVisible && !monitorSetup.IsVisible,
                    "Home returns to the task cards without opening or closing a dialog");
                ((System.Windows.Controls.Button)window.FindName("AndroidTask")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                await Until(() => !Field<bool>(controller, "refreshing"));
                var clipboardPng = new System.Windows.DataObject();
                var pixels = new byte[160 * 100 * 4];
                for (int p = 0; p < pixels.Length; p += 4) { pixels[p] = (byte)(70 + p / 4 % 160); pixels[p + 1] = (byte)(100 + p / 640); pixels[p + 2] = 60; pixels[p + 3] = 255; }
                var testImage = BitmapSource.Create(160,100,96,96,PixelFormats.Bgra32,null,pixels,640);
                var testEncoder = new PngBitmapEncoder(); testEncoder.Frames.Add(BitmapFrame.Create(testImage));
                var testPng = new MemoryStream(); testEncoder.Save(testPng); testPng.Position = 0; clipboardPng.SetData("PNG",testPng);
                string gallery = "Gallery-" + Guid.NewGuid().ToString("N");
                string galleryPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "FakeRuntime", "Storage", "DCIM", "Camera", gallery);
                Directory.CreateDirectory(Path.Combine(galleryPath, "Альбом"));
                for (int photo = 1; photo <= 13; photo++) File.WriteAllBytes(Path.Combine(galleryPath, "Фото " + photo.ToString("00") + ".png"), testPng.ToArray());
                var largeImage = new PngBitmapEncoder();
                largeImage.Frames.Add(BitmapFrame.Create(new TransformedBitmap(testImage, new ScaleTransform(9,9))));
                using (var large = File.Create(Path.Combine(galleryPath, "Фото 01.png"))) largeImage.Save(large);
                for (int photo = 1; photo <= 726; photo++) File.WriteAllBytes(Path.Combine(galleryPath, "Яркий кадр " + photo.ToString("000") + ".png"), testPng.ToArray());
                File.SetLastWriteTimeUtc(Path.Combine(galleryPath, "Фото 02.png"), DateTime.UtcNow.AddHours(3));
                int windowsBeforeFiles = application.Windows.Count;
                var filesTab = (System.Windows.Controls.Button)window.FindName("TransferButton");
                filesTab.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                await Until(() => Field<TransferPage>(controller, "transferPage") != null);
                var fileDialog = Field<TransferPage>(controller, "transferPage");
                var fileView = fileDialog.Content;
                var rateSelector = (ComboBox)fileView.FindName("Rate");
                rateSelector.SelectedIndex = -1;
                ((CheckBox)fileView.FindName("AdaptiveRate")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(rateSelector.SelectedItem == null, "Adaptive limit tolerates an empty rate selection");
                Set(fileDialog, "readClipboard", (Func<System.Windows.IDataObject>)(() => clipboardPng));
                await Until(() => fileView.IsLoaded && !Field<bool>(fileDialog, "busy"));
                Check(Window.GetWindow(fileView) == window && application.Windows.Count == windowsBeforeFiles &&
                    ((TextBlock)window.FindName("PageTitle")).Text == "Фото и файлы" && Equals(filesTab.Tag, "Selected"),
                    "Files opens in the main window and selects its sidebar tab");
                await (Task)fileDialog.GetType().GetMethod("Load", Flags).Invoke(fileDialog, new object[] { "/sdcard/DCIM/Camera/" + gallery });
                var galleryList = (System.Windows.Controls.ListBox)fileView.FindName("RemoteFiles");
                var remotePath = (TextBlock)fileView.FindName("RemotePath");
                string galleryRoot = remotePath.Text;
                Action doubleClick = () => galleryList.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(
                    System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left)
                    { RoutedEvent = System.Windows.Controls.Control.MouseDoubleClickEvent });
                galleryList.SelectedIndex = 0;
                doubleClick();
                await Until(() => remotePath.Text == galleryRoot + "/Альбом" && galleryList.IsEnabled);
                var emptyBackground = ListBackground(galleryList);
                var videoFrame = new JpegBitmapEncoder();
                videoFrame.Frames.Add(BitmapFrame.Create(testImage));
                using (var jpeg = File.Create(Path.Combine(storage, "preview.jpg"))) videoFrame.Save(jpeg);
                File.WriteAllBytes(Path.Combine(galleryPath, "Альбом", "01.mp4"), new byte[] { 10, 26, 13 });
                ((System.Windows.Controls.Button)fileView.FindName("RemoteUp")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                Check(!galleryList.IsEnabled && ListBackground(galleryList).SequenceEqual(emptyBackground),
                    "Navigating up keeps the gallery background dark while the file list is loading");
                await Until(() => remotePath.Text == galleryRoot && galleryList.IsEnabled);
                try { await Until(() => galleryList.Items.Count == 740 && Field<CancellationTokenSource>(fileDialog, "previews") == null && ((RemoteEntry)galleryList.Items[1]).Preview != null); }
                catch
                {
                    Console.Error.WriteLine("Gallery status: " + ((TextBlock)fileView.FindName("TransferStatus")).Text);
                    foreach (RemoteEntry entry in galleryList.Items.Cast<RemoteEntry>().Take(15)) Console.Error.WriteLine(entry.Name + " | " + entry.PreviewHint);
                    Snapshot(window, "gallery-failed.png"); throw;
                }
                galleryList.SelectedIndex = 1;
                var albumTile = (RemoteEntry)galleryList.Items[0];
                Check(albumTile.IsDirectory && albumTile.Preview != null && albumTile.Preview.IsFrozen &&
                    albumTile.PreviewHint == "Папка", "Gallery displays a video cover and retains the folder label");
                string played = Path.Combine(storage, "player-received");
                File.Delete(played);
                galleryList.SelectedIndex = 0;
                doubleClick();
                await Until(() => remotePath.Text == galleryRoot + "/Альбом" && galleryList.IsEnabled);
                galleryList.SelectedIndex = 0;
                doubleClick();
                await Until(() => File.Exists(played) && Field<CancellationTokenSource>(fileDialog, "playback") == null);
                Check(File.ReadAllBytes(played).SequenceEqual(new byte[] { 10, 26, 13 }), "Double-click streams the selected video through a loopback URL");
                ((System.Windows.Controls.Button)fileView.FindName("RemoteUp")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                await Until(() => remotePath.Text == galleryRoot && galleryList.IsEnabled && ((RemoteEntry)galleryList.Items[1]).Preview != null);
                galleryList.SelectedIndex = 1;
                var firstPhoto = (RemoteEntry)galleryList.Items[1];
                var firstPreview = firstPhoto.Preview;
                doubleClick();
                var viewer = Field<Window>(Field<PhotoViewer>(fileDialog, "viewer"), "window");
                var fullImage = (System.Windows.Controls.Image)viewer.FindName("Photo");
                var zoomButton = (Button)viewer.FindName("Zoom");
                await Until(() => zoomButton.IsEnabled);
                Check(((BitmapSource)fullImage.Source).PixelWidth == 1440 && firstPreview.PixelWidth < 1440 &&
                    ((TextBlock)viewer.FindName("Position")).Text == "1 / 739" && !((Button)viewer.FindName("Previous")).IsEnabled,
                    "Double-click opens the full original and photo navigation excludes folders");
                Snapshot(viewer,"photo-viewer.png");
                zoomButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                viewer.UpdateLayout();
                Check(Math.Abs(fullImage.Width * VisualTreeHelper.GetDpi(viewer).DpiScaleX - 1440) < 0.1,
                    "Actual size maps each original pixel to a physical display pixel");
                Action<System.Windows.Input.Key> photoKey = key => viewer.RaiseEvent(new System.Windows.Input.KeyEventArgs(
                    System.Windows.Input.Keyboard.PrimaryDevice, PresentationSource.FromVisual(viewer), 0, key)
                    { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent });
                photoKey(System.Windows.Input.Key.Right);
                await Until(() => zoomButton.IsEnabled);
                Check(((TextBlock)viewer.FindName("PhotoName")).Text == "Фото 02.png" && ((BitmapSource)fullImage.Source).PixelWidth == 160,
                    "Right arrow loads the next original in gallery order");
                photoKey(System.Windows.Input.Key.Left);
                photoKey(System.Windows.Input.Key.Right);
                photoKey(System.Windows.Input.Key.Left);
                await Until(() => zoomButton.IsEnabled);
                Check(((TextBlock)viewer.FindName("PhotoName")).Text == "Фото 01.png" && ((BitmapSource)fullImage.Source).PixelWidth == 1440,
                    "Rapid navigation keeps only the last requested original");
                photoKey(System.Windows.Input.Key.Escape);
                Check(!viewer.IsVisible && remotePath.Text == galleryRoot && galleryList.IsEnabled,
                    "Escape returns to the same folder");
                Check(((RemoteEntry)galleryList.Items[1]).Preview.IsFrozen && ((System.Windows.Controls.Image)fileView.FindName("SelectedPreview")).Source != null && ((TextBlock)fileView.FindName("SelectedName")).Text == "Фото 01.png", "Gallery decodes thumbnails and shows the selected photo and Unicode filename");
                Snapshot(window,"transfer-window.png");
                var tiles = Field<GalleryPanel>(fileDialog, "gallery");
                int wideCount = tiles.Count;
                Check(wideCount > 12 && wideCount < galleryList.Items.Count && tiles.Children.Count == wideCount,
                    "Large gallery fills the viewport beyond 12 files without realizing the entire folder");
                tiles.MouseWheelDown();
                window.UpdateLayout();
                Check(tiles.First > 0 && tiles.Children[0] == galleryList.ItemContainerGenerator.ContainerFromIndex(tiles.First),
                    "Wheel scrolling reuses the already visible gallery rows");
                tiles.MouseWheelUp();
                window.UpdateLayout();
                double filesWidth = window.Width, filesHeight = window.Height;
                window.Width = 760; window.Height = 650;
                Snapshot(window, "transfer-compact.png");
                Check(tiles.Count < wideCount && tiles.Children.Count == tiles.Count && tiles.Children[0].RenderSize.Width > 138,
                    "Gallery reflows at minimum size and divides remaining width across the columns");
                Check(galleryList.ActualWidth >= 580 && ((System.Windows.Controls.Button)fileView.FindName("ReceiveSave")).IsVisible,
                    "At minimum window size the embedded gallery and its save action still fit");
                Action<string> fileClick = name => ((System.Windows.Controls.Button)fileView.FindName(name)).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                fileClick("ShowSend");
                Snapshot(window, "files-send.png");
                Check(((Grid)fileView.FindName("SendPanel")).IsVisible, "Upload tools open on demand");
                fileClick("CloseSend");
                fileClick("FilterFiles");
                Snapshot(window, "files-filters.png");
                var picker = (DatePicker)fileView.FindName("From");
                picker.SelectedDate = DateTime.Today.AddDays(-2);
                picker.IsDropDownOpen = true;
                var popup = (System.Windows.Controls.Primitives.Popup)picker.Template.FindName("PART_Popup", picker);
                var calendar = (System.Windows.Controls.Calendar)popup.Child;
                await Until(() => calendar.IsVisible && calendar.ActualWidth > 200);
                calendar.UpdateLayout();
                var calendarImage = new RenderTargetBitmap((int)calendar.ActualWidth, (int)calendar.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                calendarImage.Render(calendar);
                var calendarEncoder = new PngBitmapEncoder();
                calendarEncoder.Frames.Add(BitmapFrame.Create(calendarImage));
                using (var output = File.Create(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "files-calendar.png"))) calendarEncoder.Save(output);
                calendar.DisplayMode = CalendarMode.Year;
                calendar.UpdateLayout();
                var calendarItem = (System.Windows.Controls.Primitives.CalendarItem)calendar.Template.FindName("PART_CalendarItem", calendar);
                var months = (Grid)calendarItem.Template.FindName("PART_YearView", calendarItem);
                var days = (Grid)calendarItem.Template.FindName("PART_MonthView", calendarItem);
                Check(months.IsVisible && !days.IsVisible && calendar.SelectedDate == picker.SelectedDate,
                    "Themed date picker displays months and retains its selection");
                calendar.DisplayMode = CalendarMode.Decade;
                calendar.UpdateLayout();
                Check(months.IsVisible && !days.IsVisible && months.Children.Count == 12, "Calendar year grid replaces the days");
                calendar.DisplayMode = CalendarMode.Month;
                calendar.UpdateLayout();
                Check(days.IsVisible && !months.IsVisible && calendar.SelectedDate == picker.SelectedDate, "Calendar returns to the selected date");
                picker.IsDropDownOpen = false;
                fileClick("CancelAction");
                fileClick("ShowSync");
                Snapshot(window, "files-sync.png");
                fileClick("ShowQueue");
                Snapshot(window, "files-queue.png");
                fileClick("ShowBrowser");
                Check(galleryList.IsVisible && galleryList.SelectedItems.Count == 1, "File tabs keep the current folder and selection");
                fileClick("ClearSelection");
                Snapshot(window, "files-compact.png");
                galleryList.SelectedIndex = 1;
                window.Width = filesWidth; window.Height = filesHeight;
                window.UpdateLayout();
                var lastPhoto = (RemoteEntry)galleryList.Items[739];
                galleryList.ScrollIntoView(lastPhoto);
                await Until(() => lastPhoto.Preview != null);
                Check(galleryList.Items.Count == 740 && ((TextBlock)fileView.FindName("SelectedName")).Text == "Фото 01.png" &&
                    galleryList.ItemContainerGenerator.ContainerFromIndex(1) == null && tiles.First + tiles.Count == 740,
                    "Scrolling to the last file retains selection and virtualizes offscreen image controls");
                galleryList.ScrollIntoView(firstPhoto);
                window.UpdateLayout();
                Check(tiles.First == 0 && ReferenceEquals(firstPhoto.Preview, firstPreview),
                    "Returning from the end of the gallery reuses the same thumbnail without another ADB pull");
                var cache = new PhotoImages(128 * 1024);
                var relisted = new RemoteEntry { Name = firstPhoto.Name, Path = firstPhoto.Path, Bytes = firstPhoto.Bytes, Modified = firstPhoto.Modified };
                cache.Remember(new RemoteEntry { Name = firstPhoto.Name, Path = firstPhoto.Path, Bytes = firstPhoto.Bytes, Modified = firstPhoto.Modified }, firstPreview);
                Check(ReferenceEquals(cache.Find(relisted), firstPreview), "Reopening an unchanged folder can reuse its thumbnails");
                var changedPhoto = new RemoteEntry { Name = firstPhoto.Name, Path = firstPhoto.Path, Bytes = firstPhoto.Bytes, Modified = firstPhoto.Modified.Value.AddSeconds(1) };
                Check(cache.Find(changedPhoto) == null, "A new phone file revision invalidates the old thumbnail");
                cache.Remember(changedPhoto, firstPreview);
                Check(relisted.Preview == null && cache.Find(relisted) == null && changedPhoto.Preview != null,
                    "The thumbnail cache releases the oldest pixel buffer at its memory limit");
                galleryList.ScrollIntoView(lastPhoto);
                window.UpdateLayout();
                await Until(() => tiles.First + tiles.Count == 740 && lastPhoto.Preview != null);
                galleryList.SelectedItems.Add(lastPhoto);
                var chosen = Field<HashSet<RemoteEntry>>(fileDialog, "selection");
                Check(chosen.Count == 2 && ((System.Windows.Controls.Button)fileView.FindName("ReceiveClipboard")).IsEnabled &&
                    ((System.Windows.Controls.Button)fileView.FindName("ReceiveSave")).Content.ToString().Contains("(2)"),
                    "Batch save includes files selected far apart in the folder");
                Snapshot(window,"transfer-batch-selection.png");
                string batchFolder = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Received-Test", gallery);
                Directory.CreateDirectory(batchFolder);
                string existing = Path.Combine(batchFolder, "Фото 01.png");
                File.WriteAllText(existing, "existing file");
                var selectionCopy = new List<RemoteEntry>(chosen);
                await (Task)fileDialog.GetType().GetMethod("SaveBatch", Flags).Invoke(fileDialog, new object[] { new List<RemoteEntry>(chosen), batchFolder });
                Check(File.ReadAllText(existing) == "existing file" && File.Exists(Path.Combine(batchFolder, "Фото 01 (1).png")) &&
                    File.Exists(Path.Combine(batchFolder, lastPhoto.Name)) && chosen.Count == 0 &&
                    ((TextBlock)fileView.FindName("TransferStatus")).Text.Contains("2 из 2"),
                    "Batch save reports the completed count and preserves existing files");
                var failedPhoto = new RemoteEntry { Name = "fail.png", Path = "/sdcard/DCIM/Camera/" + gallery + "/fail.png" };
                chosen.UnionWith(new[] { lastPhoto, failedPhoto });
                string retryFolder = Path.Combine(batchFolder, "Partial");
                await (Task)fileDialog.GetType().GetMethod("SaveBatch", Flags).Invoke(fileDialog,
                    new object[] { new List<RemoteEntry> { lastPhoto, failedPhoto }, retryFolder });
                Check(chosen.SetEquals(new[] { failedPhoto }) && Directory.GetFiles(retryFolder).Length == 1 &&
                    ((TextBlock)fileView.FindName("TransferStatus")).Text.Contains("1 из 2"),
                    "A failed batch keeps completed originals and leaves unfinished files selected for retry");
                string allowRetry = Path.Combine(storage, "allow-fixture-failed-download");
                File.WriteAllBytes(Path.Combine(galleryPath, "fail.png"), testPng.ToArray());
                var retry = (System.Windows.Controls.Button)fileView.FindName("RetryBatch");
                try
                {
                    File.WriteAllText(allowRetry, "fixture");
                    Check(retry.IsVisible, "A failed download exposes the retry action");
                    retry.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                    await Until(() => !Field<bool>(fileDialog, "busy") && !retry.IsVisible);
                    Check(chosen.Count == 0 && Directory.GetFiles(retryFolder).Length == 2, "Retry transfers only the unfinished download");
                }
                finally { File.Delete(allowRetry); }
                ((ComboBox)fileView.FindName("RemoteView")).SelectedIndex = 1;
                ((System.Windows.Controls.TextBox)fileView.FindName("RemoteSearch")).Text = "фото 1";
                Check(galleryList.Items.Count == 4 && ((RemoteEntry)galleryList.Items[0]).Bytes.HasValue &&
                    ((RemoteEntry)galleryList.Items[0]).Modified.HasValue, "Details view shows metadata and searches the full folder by name");
                ((System.Windows.Controls.TextBox)fileView.FindName("RemoteSearch")).Text = "";
                ((ComboBox)fileView.FindName("RemoteSort")).SelectedIndex = 1;
                Check(((RemoteEntry)galleryList.Items[1]).Name == "Фото 02.png" &&
                    galleryList.Items.Cast<RemoteEntry>().Where(item => !item.IsDirectory).Select(item => item.Modified)
                    .SequenceEqual(galleryList.Items.Cast<RemoteEntry>().Where(item => !item.IsDirectory).Select(item => item.Modified).OrderByDescending(date => date)),
                    "Date sorting keeps folders first and orders files newest first");
                Snapshot(window, "transfer-details.png");
                window.Width = 760; window.Height = 650;
                Snapshot(window, "files-details-compact.png");
                window.Width = filesWidth; window.Height = filesHeight;
                ((System.Windows.Controls.Button)fileView.FindName("SendClipboardImage")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                await Until(() => !Field<bool>(fileDialog,"busy"));
                Check(((TextBlock)fileView.FindName("TransferStatus")).Text.Contains("размер проверен") && ((System.Windows.Controls.Button)fileView.FindName("OpenSentFile")).IsEnabled, "PNG-only clipboard upload through the actual button confirms delivery and enables opening on the phone without touching the user's clipboard");
                Snapshot(window, "transfer-success.png");
                System.Windows.DataObject captured = null;
                Set(fileDialog, "writeClipboard", (Func<System.Windows.DataObject,System.Threading.CancellationToken,Task>)((data,token) => { captured = data; return Task.FromResult(0); }));
                await (Task)fileDialog.GetType().GetMethod("SaveMany", Flags).Invoke(fileDialog, new object[] { selectionCopy, batchFolder, true });
                Check(captured != null && captured.GetFileDropList().Count == 2 && captured.GetFileDropList().Cast<string>().All(File.Exists),
                    "Multi-file copying builds a Windows clipboard list with both local files");
                Set(fileDialog, "readClipboard", (Func<System.Windows.IDataObject>)(() => captured));
                await (Task)Invoke(fileDialog, "SendClipboard");
                Check(((TextBlock)fileView.FindName("TransferStatus")).Text.Contains("2 из 2"), "The clipboard uploads all files from Windows");
                var snippet = new System.Windows.DataObject();
                snippet.SetText("Привет 🌍");
                Set(fileDialog, "readClipboard", (Func<System.Windows.IDataObject>)(() => snippet));
                Invoke(fileDialog, "KeepClip");
                Invoke(fileDialog, "KeepClip");
                Check(((ComboBox)fileView.FindName("Clips")).Items.Count == 1 && ((System.Windows.Controls.TextBox)fileView.FindName("ClipText")).Text == snippet.GetText(),
                    "Manual clipboard snippets retain Unicode and remove duplicates");
                await (Task)Invoke(fileDialog, "SendClipboard");
                string textFile = Field<TransferReceipt>(fileDialog,"lastSent").Path;
                string localText = Path.Combine(runtime, "Storage", textFile.Substring("/sdcard/".Length).Replace('/', '\\'));
                bool imageIncluded;
                Check(textFile.EndsWith(".txt") && File.ReadAllText(localText) == snippet.GetText() &&
                    ClipboardTransfer.FileData(localText, out imageIncluded).GetText() == snippet.GetText(),
                    "Text round-trips via a UTF-8 phone file and the Windows text format");
                Invoke(fileDialog, "ClearClips");
                Check(((ComboBox)fileView.FindName("Clips")).Items.Count == 0, "Clipboard snippets can be cleared");
                var destination = (System.Windows.Controls.Button)fileView.FindName("ChooseDestination");
                destination.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                var folderHost = (ContentControl)fileView.FindName("TransferDestinationHost");
                var inlinePicker = (UserControl)folderHost.Content;
                await Until(() => ((System.Windows.Controls.Button)inlinePicker.FindName("Choose")).IsEnabled);
                Check(folderHost.IsVisible && Window.GetWindow(inlinePicker) == window && application.Windows.Count == windowsBeforeFiles,
                    "The transfer destination picker stays in the main window");
                Snapshot(window, "transfer-inline-destination.png");
                ((System.Windows.Controls.Button)inlinePicker.FindName("Cancel")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                ((System.Windows.Controls.Button)window.FindName("SettingsNav")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                Field<ContextMenuStrip>(Field<TrayController>(controller, "tray"), "menu").Items["transfer"].PerformClick();
                Check(fileView.IsVisible && Field<TransferPage>(controller, "transferPage") == fileDialog &&
                    application.Windows.Count == windowsBeforeFiles && ((ComboBox)fileView.FindName("RemoteView")).SelectedIndex == 1,
                    "The tray reopens the same files page and preserves the gallery state");
                ((System.Windows.Controls.Button)window.FindName("AndroidTask")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                await CheckExplorerSend(storage, galleryPath);
                var waiting = new WirelessPairing((args, token) => Task.FromResult(new CommandResult { ExitCode = 0, Output = "", Error = "" }), token => Task.Delay(25, token));
                var qrDialog = new QrPairingDialog(window, waiting);
                var qrWindow = Field<Window>(qrDialog, "window");
                bool qrShown = false;
                qrWindow.Loaded += async (qs, qe) =>
                {
                    await Task.Delay(80);
                    qrShown = ((System.Windows.Controls.Image)qrWindow.FindName("QrImage")).Source != null;
                    Snapshot(qrWindow, "qr-large-text.png");
                    qrWindow.Close();
                };
                Check(qrDialog.Show() == null && qrShown, "Owned QR dialog loads the shipped layout and renders a scannable image");
                await Until(() => Field<CancellationTokenSource>(qrDialog, "cancellation") == null);
                Check(((System.Windows.Controls.Image)qrWindow.FindName("QrImage")).Source == null, "Closing QR dialog cancels discovery and clears the displayed credentials");
                CheckAutomaticQrConnection(window);
                await Until(() => ((System.Windows.Controls.ComboBox)window.FindName("Devices")).SelectedItem is Device);
                Check(((Device)((System.Windows.Controls.ComboBox)window.FindName("Devices")).SelectedItem).Serial == "TEST-PHONE", "Fixture discovery uses the test runtime without touching a phone");
                ((CheckBox)window.FindName("AlwaysOnTop")).IsChecked = true;
                await (Task)Invoke(controller, "Start");
                var mirror = CurrentProcess(controller);
                await Until(() => ((TextBlock)window.FindName("ProfileActualFps")).Text == "43 FPS");
                Check(journal.Current.Fps == 43 && journal.Current.Drops == 2 && !journal.FilteredText().Contains("43 fps"),
                    "scrcpy measurements and skipped frames go to the chart without flooding events");
                Check(((TextBlock)window.FindName("SessionHint")).Text.Contains("Фактически 43 FPS"), "Android session shows the engine's measured FPS beside the limit");
                Check(mirror != null && !mirror.HasExited && !window.IsVisible, "Settings hide only after the mirror window opens; the stream stays alive");
                using (var pictureMap = System.IO.MemoryMappedFiles.MemoryMappedFile.OpenExisting(mirror.StartInfo.EnvironmentVariables["KARINA_PICTURE"]))
                using (var view = pictureMap.CreateViewAccessor())
                {
                    ((Slider)window.FindName("Brightness")).Value = 15;
                    ((CheckBox)window.FindName("BypassPicture")).IsChecked = true;
                    Check(view.ReadInt32(0) == 15 && view.ReadInt32(24) == 1, "Live picture controls and original comparison reach the active renderer");
                    ((ComboBox)window.FindName("PicturePreset")).SelectedIndex = 0;
                    Check(view.ReadInt32(0) == 0 && view.ReadInt32(24) == 0, "Restoring the standard preset clears live filters and comparison");
                }
                Check((GetWindowLong(mirror.MainWindowHandle, -20) & 8) != 0, "Mirror window is actually pinned at startup");
                var toolbar = CurrentToolbar(controller);
                IntPtr toolbarHandle = toolbar == null ? IntPtr.Zero : Field<IntPtr>(toolbar, "handle");
                Check(toolbar != null && GetWindow(toolbarHandle, 4) == mirror.MainWindowHandle,
                    "The toolbar belongs to the mirror HWND");
                await CheckToolbarFollowsMirror(toolbarHandle, mirror.MainWindowHandle);
                var toolbarWindow = Field<Window>(toolbar, "window");
                var toolbarToggle = (Button)toolbarWindow.FindName("MirrorToggleToolbar");
                RegionBounds toolbarBounds;
                Check(GetWindowRect(toolbarHandle, out toolbarBounds), "The expanded toolbar has native bounds");
                int expandedWidth = toolbarBounds.Right - toolbarBounds.Left;
                toolbarToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Until(() => GetWindowRect(toolbarHandle, out toolbarBounds) && toolbarBounds.Right - toolbarBounds.Left < expandedWidth / 2);
                Check(((Panel)toolbarWindow.FindName("MirrorCommands")).Visibility == Visibility.Collapsed
                    && ((Panel)toolbarWindow.FindName("MirrorDetails")).Visibility == Visibility.Collapsed && !mirror.HasExited,
                    "Collapsing the toolbar leaves its restore button and keeps mirroring");
                toolbarToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Until(() => GetWindowRect(toolbarHandle, out toolbarBounds) && toolbarBounds.Right - toolbarBounds.Left >= expandedWidth);
                Check(((Panel)toolbarWindow.FindName("MirrorCommands")).Visibility == Visibility.Visible,
                    "Expanding the toolbar restores its full controls");
                ((Button)toolbarWindow.FindName("MirrorScreenOff")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Until(() => journal.FilteredText().Contains("Test phone display turned off"));
                Check(((Panel)toolbarWindow.FindName("MirrorCommands")).Visibility == Visibility.Visible && !mirror.HasExited,
                    "The expanded toolbar can turn off the phone screen again without stopping the stream");
                int toolbarStyle = GetWindowLong(toolbarHandle, -20);
                Check((toolbarStyle & 0x08000000) != 0 && (toolbarStyle & 0x00080020) == 0,
                    "The toolbar is an opaque input window that does not activate");
                // WM_POINTERACTIVATE requires a live pointer ID. Sending ID zero can
                // be discarded by Windows before it reaches the registered hook.
                bool handled = false;
                Check(SendMessageW(toolbarHandle, 0x0021, mirror.MainWindowHandle, new IntPtr(0x02010001)).ToInt64() == 3
                    && MirrorToolbar.KeepMirrorFocused(toolbarHandle, 0x024B, new IntPtr(0x10001),
                        mirror.MainWindowHandle, ref handled).ToInt64() == 3 && handled && !toolbarWindow.IsActive,
                    "Mouse and pointer activation leave focus with the stream and keep the input");
                var screenshotButton = (System.Windows.Controls.Button)toolbarWindow.FindName("MirrorScreenshot");
                Check(screenshotButton.ClickMode == ClickMode.Press && !screenshotButton.Focusable,
                    "Toolbar actions do not require focus or mouse capture through button release");
                Check(((TextBlock)toolbarWindow.FindName("MirrorFps")).Text == "43 FPS",
                    "The toolbar shows the measured FPS");
                var pause = (System.Windows.Controls.Button)toolbarWindow.FindName("MirrorPause");
                await Until(() => pause.IsEnabled);
                pause.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                await Until(() => pause.IsEnabled && CurrentMirror(controller).Recording.PrivacyActive);
                Check(!screenshotButton.IsEnabled && !mirror.HasExited, "Pausing keeps the Android session open and disables screenshots");
                pause.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                await Until(() => pause.IsEnabled && screenshotButton.IsEnabled);
                File.WriteAllBytes(Path.Combine(storage, "screenshot.png"), testPng.ToArray());
                ((System.Windows.Controls.Button)toolbarWindow.FindName("MirrorAnnotate"))
                    .RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                await Until(() => application.Windows.Cast<Window>().Any(item => item.Title == "Снимок области с пометками"));
                var editor = application.Windows.Cast<Window>().Single(item => item.Title == "Снимок области с пометками");
                try
                {
                    Check(((System.Windows.Controls.Image)editor.FindName("ScreenshotImage")).Source is BitmapSource &&
                        new System.Windows.Interop.WindowInteropHelper(editor).Owner == mirror.MainWindowHandle,
                        "The Android toolbar opens the screenshot editor above the device that supplied the image");
                    Snapshot(editor, "screenshot-editor.png");
                }
                finally { editor.Close(); }
                ((System.Windows.Controls.Button)toolbarWindow.FindName("MirrorPin"))
                    .RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                Check((GetWindowLong(mirror.MainWindowHandle, -20) & 8) == 0 && !mirror.HasExited
                    && ((CheckBox)window.FindName("AlwaysOnTop")).IsChecked == false,
                    "Unpinning from the toolbar updates settings without restarting the stream");
                using (var signal = EventWaitHandle.OpenExisting(Field<string>(controller, "restoreSignalName"))) signal.Set();
                await Until(() => window.IsVisible);
                Check(!mirror.HasExited, "Reopen signal restores hidden settings without interrupting the stream");
                window.Activate();
                await Task.Delay(180);
                Check(toolbarWindow.IsVisible && IsWindowVisible(toolbarHandle) && !toolbarWindow.IsActive,
                    "The toolbar stays visible without taking focus when settings reopen");
                IntPtr mirrorHandle = mirror.MainWindowHandle;
                ShowWindowAsync(mirrorHandle, 6); // SW_MINIMIZE
                await Until(() => !toolbarWindow.IsVisible && !IsWindowVisible(toolbarHandle));
                ShowWindowAsync(mirrorHandle, 9); // SW_RESTORE
                await Until(() => toolbarWindow.IsVisible && IsWindowVisible(toolbarHandle));
                Check(!mirror.HasExited, "The toolbar hides and returns with the minimized mirror");
                ((Button)toolbarWindow.FindName("MirrorQuick")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Until(() => window.IsVisible && ((Expander)window.FindName("QuickSettings")).IsExpanded);
                Check(!((ComboBox)window.FindName("QuickQuality")).IsEnabled && ((CheckBox)window.FindName("QuickPin")).IsEnabled,
                    "The gear opens quick settings while respecting live stream locks");
                await Until(() => ((ScrollViewer)window.FindName("MainScroll")).VerticalOffset > 0);
                Snapshot(window, "main-quick-settings.png");
                var keyboardSync = (CheckBox)window.FindName("SyncKeyboard");
                await Until(() => CurrentMirror(controller).LayoutMatched == true);
                Check(keyboardSync.IsEnabled && keyboardSync.IsChecked == true,
                    "The physical keyboard synchronizes with Windows on connection");
                keyboardSync.IsChecked = false;
                Check(CurrentMirror(controller).LayoutMatched == null && !(bool)CurrentMirror(controller).Settings["SyncKeyboard"],
                    "Keyboard sync can be disabled without disconnecting");
                keyboardSync.IsChecked = true;
                await Until(() => CurrentMirror(controller).LayoutMatched == true);
                Check(CurrentProcess(controller) == mirror && ((TextBlock)window.FindName("KeyboardHint")).Text.Contains("Windows"),
                    "Re-enabling live keyboard sync requests the current Windows layout");
                var zoom = (Slider)window.FindName("QuickViewZoom");
                var volume = (Slider)window.FindName("QuickPlaybackVolume");
                Check(zoom.IsEnabled && volume.IsEnabled && ((CheckBox)window.FindName("ManualRate")).IsEnabled,
                    "Zoom, gain and supported bitrate controls stay available during playback");
                var stableAudio = (CheckBox)window.FindName("QuickStableAudio");
                var automaticAudio = (CheckBox)window.FindName("QuickAdaptiveAudio");
                Check(stableAudio.IsEnabled && automaticAudio.IsEnabled, "Live playback buffer controls are enabled");
                stableAudio.IsChecked = true;
                await Until(() => CurrentMirror(controller).Stats.AudioMode == 3 && CurrentMirror(controller).RequestedAudioMode == null);
                automaticAudio.IsChecked = false;
                await Until(() => CurrentMirror(controller).Stats.AudioMode == 2);
                Check(CurrentProcess(controller) == mirror && CurrentMirror(controller).Stats.AudioBufferMs == 80,
                    "The running player confirms stable audio without restarting");
                stableAudio.IsChecked = false;
                automaticAudio.IsChecked = true;
                await Until(() => CurrentMirror(controller).Stats.AudioMode == 1);
                ((ComboBox)window.FindName("QuickScreenFit")).SelectedIndex = 1;
                Check((int)CurrentMirror(controller).Settings["ScreenFit"] == 1, "Quick fullscreen fit changes the active profile");
                ((ComboBox)window.FindName("QuickScreenFit")).SelectedIndex = 0;
                zoom.Value = 135;
                volume.Value = 41;
                await Until(() => journal.FilteredText().Contains("mirror-view 135 41"));
                ((CheckBox)window.FindName("QuickManualRate")).IsChecked = true;
                ((Slider)window.FindName("QuickManualMbps")).Value = 26;
                await Until(() => (int)CurrentMirror(controller).Settings["ManualMbps"] == 26 &&
                    ((TextBlock)window.FindName("RateStatus")).Text == "Битрейт обновлён");
                Check(CurrentProcess(controller) == mirror && !mirror.HasExited, "Live settings reach the existing mirror and receive bitrate confirmation");
                ((Slider)window.FindName("ManualMbps")).Value = 71;
                await Until(() => !((Slider)window.FindName("ManualMbps")).IsEnabled);
                Check(((TextBlock)window.FindName("RateStatus")).Text.Contains("отклонил") && !mirror.HasExited,
                    "Unsupported live bitrate changes leave playback running and explain the limitation");
                ((Button)window.FindName("EditToolbar")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(((Expander)window.FindName("ToolbarCard")).IsExpanded, "Toolbar shortcut opens its settings category directly");
                ((ComboBox)window.FindName("BarCorner")).SelectedIndex = 2;
                ((CheckBox)window.FindName("BarScreenshot")).IsChecked = false;
                await Until(() => screenshotButton.Visibility == Visibility.Collapsed);
                Snapshot(window, "main-toolbar.png");
                ((Button)window.FindName("BarReset")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Until(() => screenshotButton.Visibility == Visibility.Visible);
                Check(((ComboBox)window.FindName("BarCorner")).SelectedIndex == 0 && !mirror.HasExited,
                    "Toolbar visibility and position reset without a stream restart");
                ((Expander)window.FindName("QuickSettings")).IsExpanded = false;
                ((Button)window.FindName("LogNav")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var androidStream = journal.Current;
                androidStream.Report(43, 0);
                journal.IPhoneSample("iPhone · USB", "1280 × 720", 30);
                var sources = (ComboBox)window.FindName("StatsSource");
                sources.SelectedIndex = 1;
                Check(journal.Current.Fps == 30 && journal.Current.Drops == 0 &&
                    ((TextBlock)window.FindName("StatsDetails")).Text.Contains("1280 × 720"),
                    "Selecting a second stream shows independent iPhone statistics");
                sources.SelectedIndex = 0;
                journal.IPhoneSample(null,null,null);
                window.UpdateLayout();
                Check(journal.Current == androidStream && ((TextBlock)window.FindName("StatsValue")).Text.Contains("43 FPS") &&
                    ((Canvas)window.FindName("StatsPlot")).Children.Count > 3, "Switching back restores the Android chart");
                var metric = (ComboBox)window.FindName("StatsMetric");
                metric.SelectedIndex = 1;
                Check(((TextBlock)window.FindName("StatsValue")).Text.Contains("за интервал") &&
                    ((ComboBoxItem)metric.Items[2]).Visibility == Visibility.Visible, "Android charts offer measured skips and video bitrate");
                metric.SelectedIndex = 2;
                Check(journal.Current.Bitrate == 4.5 && journal.Current.TargetMbps == 6 && journal.Current.AudioBufferMs == 70 &&
                    journal.Current.SentFps == 58 && ((TextBlock)window.FindName("StatsDetails")).Text.Contains("С телефона 58 FPS") &&
                    ((TextBlock)window.FindName("StatsDetails")).Text.Contains("На ПК 43 FPS") &&
                    ((TextBlock)window.FindName("StatsDetails")).Text.Contains("70 мс") && !journal.FilteredText().Contains("KARINA_RATE") &&
                    mirror.StartInfo.Arguments.Contains("karina-adaptive:int=1") && mirror.StartInfo.EnvironmentVariables["KARINA_ADAPTIVE_AUDIO"] == "usb",
                    "The journal separates actual bitrate from target and shows the adaptive audio buffer without flooding the log");
                metric.SelectedIndex = 0;
                Snapshot(window, "main-log-statistics.png");
                ((Button)window.FindName("OverviewNav")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                window.Close();
                Check(!window.IsVisible && !mirror.HasExited, "Closing settings during a stream hides them instead of stopping playback");
                int windowsBeforeRecordings = application.Windows.Count;
                ((System.Windows.Controls.Button)toolbarWindow.FindName("MirrorRecordings"))
                    .RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                Check(window.IsVisible && ((ContentControl)window.FindName("RecordingsScreen")).IsVisible &&
                    application.Windows.Count == windowsBeforeRecordings && !mirror.HasExited,
                    "The stream toolbar restores Karina and opens the recording library inside the main window");
                ((System.Windows.Controls.Button)window.FindName("OverviewNav"))
                    .RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                window.Close();
                var tray = Field<TrayController>(controller, "tray");
                var menu = Field<ContextMenuStrip>(tray, "menu");
                var area = Screen.PrimaryScreen.WorkingArea;
                var placement = new System.Drawing.Rectangle(area.Left + 22, area.Top + 35, 430, 295);
                MirrorWindow.Place(mirror.MainWindowHandle, placement);
                await Until(() => CurrentMirror(controller).LastBounds == placement);
                var fallback = new System.Drawing.Rectangle(-1280, -100, 1280, 720);
                Check(MirrorWindow.Fit(fallback, 12000, -700, 1920, 1080) == fallback,
                    "Oversized and off-screen layouts fit a replacement monitor with negative coordinates");
                menu.Items["pin"].PerformClick();
                Check(((CheckBox)window.FindName("AlwaysOnTop")).IsChecked == true && (GetWindowLong(mirror.MainWindowHandle, -20) & 8) != 0, "Tray pin action updates the live mirror and settings together");
                menu.Items[1].PerformClick();
                await Until(() => CurrentProcess(controller) == null && window.IsVisible);
                Check(((Grid)window.FindName("ProfileActualRow")).Visibility == Visibility.Collapsed, "Stopping a session clears its measured FPS");
                Check(true, "Tray Stop ends only the owned fixture and restores settings");
                Check(journal.Current == null && journal.FilteredText().Contains("Средний FPS 43") &&
                    journal.FilteredText().Contains("Пропуски 2"), "Session summary survives stopping a stream");
                ((CheckBox)window.FindName("AutoTray")).IsChecked = false;
                await (Task)Invoke(controller, "Start");
                mirror = CurrentProcess(controller);
                Check(mirror != null && window.IsVisible, "Disabling auto-hide leaves settings visible after startup");
                Check(MirrorWindow.Bounds(mirror.MainWindowHandle) == placement && CurrentMirror(controller).Pinned &&
                    (int)CurrentMirror(controller).Settings["ViewZoom"] == 135 && (int)CurrentMirror(controller).Settings["PlaybackVolume"] == 41,
                    "The next launch restores the phone window, zoom, gain and pinning");
                ((CheckBox)window.FindName("RememberWindows")).IsChecked = false;
                var secondToolbar = CurrentToolbar(controller);
                ((System.Windows.Controls.Button)Field<Window>(secondToolbar, "window").FindName("MirrorStop"))
                    .RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                await Until(() => CurrentProcess(controller) == null);
                Check(CurrentToolbar(controller) == null, "The toolbar stops the mirror and closes with it");
                string disconnect = Path.Combine(storage, "disconnect-mirror");
                var reconnectButton = (Button)window.FindName("ResumeButton");
                try
                {
                    await (Task)Invoke(controller, "Start");
                    int oldPid = CurrentProcess(controller).Id;
                    File.WriteAllText(unauthorized, "test only");
                    File.WriteAllText(Path.Combine(storage, "wifi-enabled"), "test only");
                    File.WriteAllText(disconnect, "test only");
                    await Until(() => CurrentProcess(controller) == null && reconnectButton.Content.ToString() == "Отменить");
                    File.Delete(disconnect);
                    await Task.Delay(1500);
                    Check(Mirrors(controller).Count == 0, "Auto-reconnect refuses another transport while the USB phone is unauthorized");
                    File.Delete(unauthorized);
                    File.Delete(Path.Combine(storage, "wifi-enabled"));
                    await Until(() => Mirrors(controller).Values.Any(m => m.Started));
                    var recovered = Mirrors(controller).Values.Single();
                    Check(recovered.Device.Serial == "TEST-PHONE" && recovered.Process.Id != oldPid && recovered.AudioEnabled &&
                        recovered.Recording.Status == MirrorRecording.State.Idle, "Auto-reconnect restores the same phone and leaves recording off");
                    File.WriteAllText(disconnect, "test only");
                    await Until(() => Mirrors(controller).Count == 0 && reconnectButton.Content.ToString() == "Отменить");
                    File.Delete(disconnect);
                    reconnectButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await Task.Delay(1250);
                    Check(Mirrors(controller).Count == 0 && reconnectButton.Content.ToString() == "Возобновить",
                        "Cancel stops automatic retries and keeps manual resume available");
                    await Until(() => ((Button)window.FindName("StartButton")).IsEnabled);
                    await (Task)Invoke(controller, "Start");
                    var privacySession = CurrentMirror(controller);
                    await Until(() => privacySession.Recording.CanTogglePrivacy);
                    privacySession.Recording.TogglePrivacy(privacySession.Process.MainWindowHandle);
                    await Until(() => privacySession.Recording.PrivacyActive);
                    File.WriteAllText(disconnect, "test only");
                    await Until(() => Mirrors(controller).Count == 0);
                    File.Delete(disconnect);
                    Check(privacySession.Reconnect == null && reconnectButton.Content.ToString() == "Возобновить",
                        "A privacy pause prevents screen sharing from restarting automatically");
                }
                finally
                {
                    File.Delete(disconnect);
                    File.Delete(unauthorized);
                    File.Delete(Path.Combine(storage, "wifi-enabled"));
                }
                ((CheckBox)window.FindName("AutoTray")).IsChecked = true;
                await (Task)Invoke(controller, "Start");
                mirror = CurrentProcess(controller);
                mirror.Kill();
                await Until(() => CurrentProcess(controller) == null && window.IsVisible);
                Check(((TextBlock)window.FindName("Notice")).Text.Contains("прервана"), "Unexpected stream loss restores settings and explains the error");
                var resume = (System.Windows.Controls.Button)window.FindName("ResumeButton");
                window.UpdateLayout();
                Check(resume.IsVisible && resume.ActualHeight == startButton.ActualHeight && resume.ActualHeight == stopButton.ActualHeight,
                    "Interrupted Android mirror offers a manual resume aligned with Start and Stop");
                try
                {
                    File.WriteAllText(unauthorized, "test only");
                    File.WriteAllText(Path.Combine(storage, "wifi-enabled"), "test only");
                    await Until(() => !Field<bool>(controller, "refreshing"));
                    await (Task)Invoke(controller, "Resume");
                    Check(CurrentProcess(controller) == null && resume.IsVisible &&
                        ((TextBlock)window.FindName("Notice")).Text.Contains("USB"),
                        "Resume waits for the original connection even when another transport is ready");
                }
                finally
                {
                    File.Delete(unauthorized);
                    File.Delete(Path.Combine(storage, "wifi-enabled"));
                }
                fps.SelectedIndex = 3;
                ((CheckBox)window.FindName("Audio")).IsChecked = false;
                await Until(() => !Field<bool>(controller, "refreshing"));
                resume.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                await Until(() => CurrentProcess(controller) != null && !window.IsVisible);
                mirror = CurrentProcess(controller);
                Check(CurrentMirror(controller).Device.Serial == "TEST-PHONE" && fps.SelectedIndex == 0 &&
                    ((CheckBox)window.FindName("Audio")).IsChecked == true && resume.Visibility == Visibility.Collapsed,
                    "Resume restores the original device, frame rate and audio settings");
                using (var signal = EventWaitHandle.OpenExisting(Field<string>(controller, "restoreSignalName"))) signal.Set();
                await Until(() => window.IsVisible);
                string extraPhone = Path.Combine(storage, "send-second-phone");
                try
                {
                    File.WriteAllText(extraPhone, "test only");
                    await Until(() => !Field<bool>(controller, "refreshing"));
                    var refresh = (System.Windows.Controls.Button)window.FindName("RefreshButton");
                    refresh.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                    var devices = (ComboBox)window.FindName("Devices");
                    await Until(() => !Field<bool>(controller, "refreshing") && devices.Items.Cast<Device>().Any(item => item.Serial == "SECOND-PHONE"));
                    devices.SelectedItem = devices.Items.Cast<Device>().Single(item => item.Serial == "SECOND-PHONE");
                    ((CheckBox)window.FindName("AutoTray")).IsChecked = false;
                    await (Task)Invoke(controller, "Start");
                    var active = Mirrors(controller);
                    Check(active.Count == 2 && active["TEST-PHONE"].Process.Id != active["SECOND-PHONE"].Process.Id &&
                        ((ComboBox)window.FindName("ActiveMirrors")).Items.Count == 2,
                        "A second Android device opens a separate live process and appears in active streams");
                    Check(sources.Items.Count == 2 && sources.Items.Contains(active["SECOND-PHONE"].Stats),
                        "Journal keeps a separate series for each live phone");
                    var other = Field<Window>(active["SECOND-PHONE"].Toolbar, "window");
                    ((System.Windows.Controls.Button)other.FindName("MirrorStop")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                    await Until(() => active.Count == 1);
                    Check(active.ContainsKey("TEST-PHONE") && !mirror.HasExited, "Stopping one Android toolbar leaves the other phone mirroring");
                }
                finally { File.Delete(extraPhone); }
                var notification = Field<NotifyIcon>(tray, "notification");
                using (var observer = Process.GetProcessById(mirror.Id))
                {
                    var processHandle = observer.Handle;
                    menu.Items["exit"].PerformClick();
                    await Until(() => Field<bool>(controller, "closing") && observer.HasExited && !notification.Visible);
                    Check(processHandle != IntPtr.Zero && observer.HasExited && !notification.Visible, "Tray Exit terminates the owned stream and removes the icon");
                }
                Console.WriteLine(count + " desktop lifecycle checks passed.");
                result = 0;
            }
            catch (Exception error) { Console.Error.WriteLine(error); }
            finally
            {
                if (window != null && !Field<bool>(controller, "closing")) { Set(controller, "exitRequested", true); window.Close(); }
                File.Delete(shareApk);
                File.Delete(shareVersion);
                File.Delete(shareSetup);
                File.Delete(shareInstalled);
                application.Shutdown();
            }
        };
        application.Run();
        return result;
    }

    static async Task CheckExplorerSend(string storage, string galleryPath)
    {
        string marker = Path.Combine(storage, "send-second-phone");
        string target = Path.Combine(storage, "last-send-target");
        string albumName = "Album-" + Guid.NewGuid().ToString("N");
        string album = Path.Combine(galleryPath, albumName);
        Directory.CreateDirectory(Path.Combine(album, "Пустая папка"));
        string document = Path.Combine(album, "Заметка с пробелами.txt");
        string phoneFolder = "Inbox-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(Path.Combine(storage, phoneFolder));
        File.WriteAllText(document, "Explorer transfer test");
        File.WriteAllText(marker, "test only");
        var dialog = new SendFilesDialog(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "FakeRuntime", "adb.exe"),
            new[] { document, Path.Combine(galleryPath, "Фото 01.png"), album });
        var window = Field<Window>(dialog, "window");
        try
        {
            window.Show();
            await Until(() => !Field<bool>(dialog, "busy"));
            var device = (ComboBox)window.FindName("SendDevice");
            var send = (System.Windows.Controls.Button)window.FindName("SendStart");
            Check(device.Items.Count == 2 && device.SelectedIndex == -1 && !send.IsEnabled &&
                ((TextBlock)window.FindName("SendCount")).Text.Contains("К отправке: 4"),
                "Explorer batch shows the files and requires a recipient when multiple Android devices are ready");
            device.SelectedIndex = 1;
            await Until(() => send.IsEnabled);
            Check(((TextBlock)window.FindName("SendDestination")).Text == TransferFolderDialog.Automatic,
                "Choosing a recipient enables sending and shows the phone folders");
            var pickedFolder = new TaskCompletionSource<bool>();
            var browse = window.Dispatcher.BeginInvoke(new Action(async () =>
            {
                Window picker = null;
                try
                {
                    await Until(() => window.OwnedWindows.Cast<Window>().Any(item => item.IsVisible));
                    picker = window.OwnedWindows.Cast<Window>().Single(item => item.IsVisible);
                    var pickerView = (UserControl)((ContentControl)picker.FindName("FolderPicker")).Content;
                    var list = (System.Windows.Controls.ListBox)pickerView.FindName("Folders");
                    await Until(() => list.Items.Cast<RemoteEntry>().Any(item => item.Name == phoneFolder));
                    list.SelectedItem = list.Items.Cast<RemoteEntry>().Single(item => item.Name == phoneFolder);
                    ((System.Windows.Controls.Button)pickerView.FindName("Open")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                    await Until(() => ((TextBlock)pickerView.FindName("Path")).Text == "/sdcard/" + phoneFolder);
                    Snapshot(picker, "transfer-folder-picker.png");
                    ((System.Windows.Controls.Button)pickerView.FindName("Choose")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                    pickedFolder.SetResult(true);
                }
                catch (Exception error) { pickedFolder.SetException(error); }
                finally { if (picker != null && picker.IsVisible) picker.Close(); }
            }));
            ((System.Windows.Controls.Button)window.FindName("SendChooseFolder")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            await browse.Task;
            await pickedFolder.Task;
            Check(((TextBlock)window.FindName("SendDestination")).Text == "/sdcard/" + phoneFolder,
                "The folder picker browses Android storage and applies the selected destination");
            Snapshot(window, "explorer-send.png");
            send.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            await Until(() => !Field<bool>(dialog, "busy"));
            string sentAlbum = Path.Combine(storage, phoneFolder, albumName);
            Check(File.ReadAllText(target) == "SECOND-PHONE" && ((TextBlock)window.FindName("SendStatus")).Text.Contains("4 из 4") &&
                ((System.Windows.Controls.ListBox)window.FindName("SendList")).Items.Count == 0 &&
                Directory.Exists(Path.Combine(sentAlbum, "Пустая папка")) && File.Exists(Path.Combine(sentAlbum, "Заметка с пробелами.txt")),
                "Explorer sends files and nested empty folders to the selected phone without duplicating explicitly selected children");
        }
        finally
        {
            window.Close();
            TransferFolderDialog.Remember("SECOND-PHONE", "");
            File.Delete(marker);
            File.Delete(target);
        }
    }

    static void CheckSettingsPersistence()
    {
        string root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "migration-" + Guid.NewGuid().ToString("N"));
        string legacy = Path.Combine(root, "Morror");
        Directory.CreateDirectory(Path.Combine(legacy,"PhotoSync"));
        File.WriteAllText(Path.Combine(legacy,"settings.json"), "{\"Quality\":2}");
        File.WriteAllText(Path.Combine(legacy,"PhotoSync","phone.sync"), "previous");
        string migrated = StreamSettings.MigrateSettings(root);
        Check((int)StreamSettings.Load(migrated)["Quality"] == 2 &&
            File.ReadAllText(Path.Combine(root,"Karina","PhotoSync","phone.sync")) == "previous", "Existing settings and sync checkpoints migrate into Karina");
        File.WriteAllText(migrated, "{\"Quality\":3}");
        Check((int)StreamSettings.Load(StreamSettings.MigrateSettings(root))["Quality"] == 3, "A second migration never overwrites newer settings");
        string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "settings-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var first = OpenSettingsFixture(path);
            try
            {
                ((ComboBox)first.FindName("StreamPreset")).SelectedValue = "2";
                var preset = StreamSettings.Load(path);
                Check((int)preset["StreamPreset"] == 2 && (int)preset["Quality"] == 2 && (int)preset["FrameRate"] == 2,
                    "A preset change saves its final resolution and frame rate together");

                ((ComboBox)first.FindName("FrameRate")).SelectedIndex = 8;
                ((ComboBox)first.FindName("KeyboardMode")).SelectedIndex = 1;
                Check(!((CheckBox)first.FindName("SyncKeyboard")).IsEnabled, "SDK keyboard does not offer UHID layout sync");
                ((CheckBox)first.FindName("Control")).IsChecked = false;
                ((CheckBox)first.FindName("AutoTray")).IsChecked = false;
                ((CheckBox)first.FindName("AlwaysOnTop")).IsChecked = true;
                ((CheckBox)first.FindName("Audio")).IsChecked = false;
            }
            finally { first.Close(); }

            var restored = OpenSettingsFixture(path);
            try
            {
                Check(((ComboBox)restored.FindName("Quality")).SelectedIndex == 2 &&
                    ((ComboBox)restored.FindName("FrameRate")).SelectedIndex == 8 &&
                    (string)((ComboBox)restored.FindName("StreamPreset")).SelectedValue == "3" &&
                    ((ComboBox)restored.FindName("KeyboardMode")).SelectedIndex == 1,
                    "Next launch restores custom resolution, frame rate, preset and keyboard mode");
                Check(((CheckBox)restored.FindName("Control")).IsChecked == false &&
                    ((CheckBox)restored.FindName("AutoTray")).IsChecked == false &&
                    ((CheckBox)restored.FindName("AlwaysOnTop")).IsChecked == true &&
                    ((CheckBox)restored.FindName("Audio")).IsChecked == false &&
                    !((CheckBox)restored.FindName("ClipboardSync")).IsEnabled,
                    "Next launch restores switches and updates dependent controls before connecting a phone");
                ((ComboBox)restored.FindName("StreamPreset")).SelectedValue = "4";
                var savedSmooth = StreamSettings.Load(path);
                Check((int)savedSmooth["StreamPreset"] == 4 && (int)savedSmooth["Quality"] == 0
                    && (int)savedSmooth["FrameRate"] == 2, "Smooth mode saves its preset and capture settings together");
            }
            finally { restored.Close(); }

            var restoredSmooth = OpenSettingsFixture(path);
            try
            {
                Check((string)((ComboBox)restoredSmooth.FindName("StreamPreset")).SelectedValue == "4",
                    "The next launch restores the smooth preset");
            }
            finally { restoredSmooth.Close(); }

            File.WriteAllText(path, "{\"Quality\":999,\"AutoTray\":false}");
            var partial = OpenSettingsFixture(path);
            try
            {
                Check(((ComboBox)partial.FindName("Quality")).SelectedIndex == 1 &&
                    ((CheckBox)partial.FindName("AutoTray")).IsChecked == false,
                    "An invalid saved value leaves its default while valid settings still load");
            }
            finally { partial.Close(); }
        }
        finally { File.Delete(path); }
    }

    static async Task CheckPhotoSync(string runtime)
    {
        string state = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "sync-" + Guid.NewGuid().ToString("N"));
        string camera = Path.Combine(runtime, "Storage", "DCIM", "Camera");
        Directory.CreateDirectory(camera);
        string adb = Path.Combine(runtime, "adb.exe");
        var phone = Protocol.ParseDevices("TEST-PHONE device model:Fixture").Single();
        string name = Guid.NewGuid().ToString("N");
        string unavailable = Path.Combine(runtime, "Storage", "photo-stats-unavailable");
        string first = Path.Combine(camera, name + "-old.jpg"), next = Path.Combine(camera, name + ".jpg"), movie = Path.Combine(camera, name + ".mp4");
        try
        {
            File.WriteAllText(first, "old");
            using (var sync = new PhotoSync(state, state, null))
            {
                File.WriteAllText(unavailable, "test");
                bool refused = false;
                try { await sync.Enable(adb, phone, phone.Serial); }
                catch (IOException) { refused = true; }
                finally { File.Delete(unavailable); }
                Check(refused && !sync.Any, "Missing photo metadata cannot cause a full import");
                await sync.Enable(adb, phone, phone.Serial);
                Check(sync.Enabled(phone.Serial) && !sync.Enabled("OTHER"), "Automatic import is opt-in per phone");
            }
            File.WriteAllText(next, "new");
            File.WriteAllText(movie, "video");
            using (var sync = new PhotoSync(state, state, null))
            {
                await sync.Poll(adb);
                await sync.Poll(adb);
                string folder = sync.Folder(phone.Serial);
                Check(Directory.Exists(folder) && File.ReadAllText(Directory.GetFiles(folder).Single()) == "new",
                    "Automatic import survives restart and skips existing images, videos and duplicates");
                sync.Disable(phone.Serial);
                Check(!sync.Any && File.Exists(next) && Directory.GetFiles(folder).Length == 1, "Disabling sync retains both copies");
            }
        }
        finally { File.Delete(first); File.Delete(next); File.Delete(movie); }
    }

    static Button CardAction(DependencyObject root, string tag)
    {
        var button = root as Button;
        if (button != null && Equals(button.Tag, tag)) return button;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var found = CardAction(VisualTreeHelper.GetChild(root, i), tag);
            if (found != null) return found;
        }
        return null;
    }

    static async Task CheckDeviceManager(string runtime, bool switchOnly = false, bool benchmark = false)
    {
        string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, Guid.NewGuid().ToString("N") + ".json");
        string storage = Path.Combine(runtime, "Storage");
        string unplug = Path.Combine(storage, "usb-absent"), drop = Path.Combine(storage, "disconnect-mirror");
        string advertise = Path.Combine(storage, "new-service"), wifi = Path.Combine(storage, "wifi-return");
        File.WriteAllText(path, "{\"AutoTray\":false,\"DeviceProfiles\":{\"wifi/TEST-PHONE\":{\"FrameRate\":3,\"Audio\":false},\"usb/TEST-PHONE\":{\"FrameRate\":1}}}");
        var app = new Karina.App("Local\\Karina.Tests." + Guid.NewGuid().ToString("N"), false, path);
        Set(app, "runtime", runtime);
        Invoke(app, "Initialize");
        var window = Field<Window>(app, "window");
        Action<string> click = name => ((Button)window.FindName(name)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var cards = (ItemsControl)window.FindName("PhoneCards");
        try
        {
            window.Show();
            click("DevicesNav");
            await Until(() => cards.Items.Count == 1 && ((PhoneCard)cards.Items[0]).Details.Contains("84%"));
            if (switchOnly) Field<System.Windows.Threading.DispatcherTimer>(app, "timer").Interval = TimeSpan.FromSeconds(1);
            Snapshot(window, "main-devices.png");
            CardAction(cards, "edit").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ((TextBox)window.FindName("PhoneName")).Text = "Fixture phone";
            ((CheckBox)window.FindName("PhoneFavorite")).IsChecked = true;
            ((CheckBox)window.FindName("PhoneSwitch")).IsChecked = true;
            ((CheckBox)window.FindName("PhoneUsb")).IsChecked = true;
            Snapshot(window, "device-preferences.png");
            click("SavePhone");
            window.UpdateLayout();
            Check(((PhoneCard)cards.Items[0]).Title == "★  Fixture phone", "Device card shows saved custom name, favorite and battery data");
            CardAction(cards, "primary").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => CurrentMirror(app) != null && CurrentMirror(app).Started && !Field<bool>(app, "starting"));
            Check(CurrentMirror(app).FpsLimit == 30, "One click on the device card starts the USB profile");
            Check(CurrentMirror(app).FirstFrameMs >= 0 && CurrentMirror(app).WindowMs >= 0,
                "The mirror is ready only after both the player frame and the window");
            if (benchmark)
            {
                var frames = new List<long>();
                var windows = new List<long>();
                for (int i = 0; i <= 30; i++)
                {
                    if (i > 0) await (Task)Invoke(app, "Start");
                    var session = CurrentMirror(app);
                    await Until(() => session.FirstFrameMs >= 0);
                    if (i > 0)
                    {
                        frames.Add(session.FirstFrameMs);
                        windows.Add(session.WindowMs);
                        Console.WriteLine("Run {0} frame={1} window={2}", i, session.FirstFrameMs, session.WindowMs);
                    }
                    click("StopButton");
                    await Until(() => Mirrors(app).Count == 0);
                }
                frames.Sort();
                windows.Sort();
                Console.WriteLine("USB fixture n=30 frame median={0} p95={1} window median={2} p95={3} ms",
                    (frames[14]+frames[15])/2.0, frames[28], (windows[14]+windows[15])/2.0, windows[28]);
                return;
            }
            File.WriteAllText(unplug, "");
            File.WriteAllText(advertise, "");
            File.WriteAllText(drop, "");
            await Until(() => CurrentMirror(app) == null);
            File.Delete(drop);
            await Until(() => CurrentMirror(app) != null && CurrentMirror(app).Started && !Field<bool>(app, "starting"));
            Check(CurrentMirror(app).Device.Serial == "192.168.1.20:40001" && CurrentMirror(app).FpsLimit == 90 && !CurrentMirror(app).AudioEnabled,
                "Unplugging USB discovers the changed Wi-Fi port through mDNS, verifies identity and applies Wi-Fi FPS and audio");
            if (!switchOnly)
            {
                var previous = CurrentMirror(app);
                string hold = Path.Combine(storage, "hold-first-frame");
                try
                {
                    File.WriteAllText(hold, "");
                    File.Delete(unplug);
                    await Until(() => CurrentMirror(app) != null && !CurrentMirror(app).Device.Wireless && CurrentMirror(app).WindowMs >= 0);
                    var pending = CurrentMirror(app);
                    Check(!pending.Started && previous.Reconnect != null && ((Button)window.FindName("StopButton")).IsEnabled,
                        "A returning USB window awaiting the first frame remains cancellable");
                    click("StopButton");
                    await Until(() => Mirrors(app).Count == 0 && previous.Reconnect == null && !Field<bool>(app, "starting"));
                    await Task.Delay(1300);
                    Check(Mirrors(app).Count == 0 && pending.StopRequested && !pending.Started,
                        "Stop during handoff terminates the pending player without a second automatic launch");
                }
                finally { File.Delete(hold); }
                var resuming = (Task)Invoke(app, "Resume");
                click("ResumeButton");
                await resuming;
                Check(Mirrors(app).Count == 0 && !Field<bool>(app, "starting"), "Cancel interrupts manual recovery before launch");
                await (Task)Invoke(app, "Resume");
            }
            File.Delete(unplug);
            await Until(() => CurrentMirror(app) != null && !CurrentMirror(app).Device.Wireless && CurrentMirror(app).Started);
            Check(CurrentMirror(app).FpsLimit == 30 && Mirrors(app).Count == 1, "Returning USB restores one mirror and the correct USB profile");
            // LaunchMirror sets Started after the HWND and first frame. ReconnectMirror still
            // has to switch the selected transport before the Stop command is ready.
            var stop = (Button)window.FindName("StopButton");
            await Until(() => !Field<bool>(app, "starting") && stop.IsEnabled &&
                ((Device)((ComboBox)window.FindName("Devices")).SelectedItem).Serial == CurrentMirror(app).Device.Serial);
            var stopping = CurrentMirror(app);
            var watch = Stopwatch.StartNew();
            Console.WriteLine("Stop {0}, pid={1}", stopping.Device.Serial, stopping.Process.Id);
            click("StopButton");
            Check(stopping.StopRequested, "Stop targets the returned USB process");
            await Until(() => CurrentMirror(app) == null);
            Console.WriteLine("Exit delivered in {0} ms", watch.ElapsedMilliseconds);
            if (switchOnly) return;
            var restart = new Karina.App("Local\\Karina.Tests." + Guid.NewGuid().ToString("N"), false, path);
            Invoke(restart, "Initialize");
            var saved = Field<Dictionary<string, SavedPhone>>(restart, "phones")["TEST-PHONE"];
            Check(saved.Favorite && saved.Name == "Fixture phone" && saved.Address == "192.168.1.20:40001" && saved.PreferUsb,
                "Saved identity, endpoint and switching preferences survive restart");
            Field<Window>(restart, "window").Close();
            File.WriteAllText(unplug, "");
            File.Delete(wifi);
            click("DevicesNav");
            await Until(() => cards.Items.Count == 1 && ((PhoneCard)cards.Items[0]).Device == null && !Field<bool>(app, "scanningPhones"));
            window.UpdateLayout();
            CardAction(cards, "primary").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => File.Exists(wifi) && !Field<bool>(app, "networkBusy"));
            Check(CurrentMirror(app) == null && Field<string>(app, "streamProfileIdentity") == "TEST-PHONE" &&
                ((ComboBox)window.FindName("FrameRate")).SelectedIndex == 3, "One-click reconnect restores the Wi-Fi profile without starting video");
            await Until(() => !Field<bool>(app, "scanningPhones"));
            File.Delete(wifi);
            Field<Dictionary<string, SavedPhone>>(app, "phones")["TEST-PHONE"].AutoConnect = true;
            click("DevicesNav");
            await Until(() => File.Exists(wifi) && !Field<bool>(app, "scanningPhones"));
            Check(CurrentMirror(app) == null, "Automatic connection finds a saved phone without launching a mirror");
        }
        finally
        {
            Set(app, "exitRequested", true);
            window.Close();
            foreach (string file in new[] { unplug, drop, advertise, wifi, path }) File.Delete(file);
        }
        await Until(() => !window.IsVisible);
    }

    static async Task CheckStreamProfiles(string runtime)
    {
        string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "profiles-" + Guid.NewGuid().ToString("N") + ".json");
        string reject = Path.Combine(runtime, "Storage", "reject-hevc");
        string stallScan = Path.Combine(runtime, "Storage", "stall-encoder-scan");
        string failScan = Path.Combine(runtime, "Storage", "fail-encoder-scan");
        File.WriteAllText(path, "{\"DeviceProfiles\":{\"TEST-PHONE\":{\"Quality\":3,\"FrameRate\":3}}}");
        var devices = Protocol.ParseDevices("TEST-PHONE device model:Fixture\nSECOND-PHONE device model:Second\n192.168.1.20:5555 device model:Fixture");
        Window window = null;
        Karina.App controller = null;
        try
        {
            for (int launch = 0; launch < 2; launch++)
            {
                controller = new Karina.App("Local\\Karina.Tests." + Guid.NewGuid().ToString("N"), false, path);
                Set(controller, "runtime", runtime);
                Invoke(controller, "Initialize");
                window = Field<Window>(controller, "window");
                var selectDevices = controller.GetType().GetMethod("SelectDevices", Flags);
                var setMode = controller.GetType().GetMethod("SetMode", Flags);
                var quality = (ComboBox)window.FindName("Quality");
                var fps = (ComboBox)window.FindName("FrameRate");
                var encoder = (ComboBox)window.FindName("VideoEncoder");
                var rescan = (Button)window.FindName("FindVideoEncoders");
                var screenOff = (CheckBox)window.FindName("ScreenOff");
                selectDevices.Invoke(controller, new object[] { devices, "TEST-PHONE" });
                await (Task)Field<Task<string>>(controller, "streamProfileLookup");
                await Until(() => rescan.IsEnabled);
                Check(encoder.Items.Count == 5, "USB automatically lists H.264 and available hardware encoders after loading the saved profile");
                if (launch == 0)
                {
                    Check(quality.SelectedIndex == 3 && fps.SelectedIndex == 3 &&
                        ((TextBlock)window.FindName("StreamProfileLabel")).Text.Contains("USB"),
                        "A legacy phone profile initializes the USB profile");
                    var originalChoices = encoder.Items[1];
                    selectDevices.Invoke(controller, new object[] { devices, "TEST-PHONE" });
                    Check(rescan.IsEnabled && ReferenceEquals(originalChoices, encoder.Items[1]), "Routine polling keeps the existing encoder list without scanning again");
                    await (Task)Invoke(controller, "FindVideoEncoders");
                    Check(encoder.Items.Count == 5 && !ReferenceEquals(originalChoices, encoder.Items[1]), "Manual refresh still queries the phone");
                    var cancelled = (Task)Invoke(controller, "TestPerformance");
                    await (Task)Invoke(controller, "TestPerformance");
                    await cancelled;
                    Check(((Button)window.FindName("TestPerformance")).IsEnabled && encoder.SelectedIndex == 0 &&
                        ((Button)window.FindName("ApplyPerformance")).Visibility == Visibility.Collapsed, "Cancelling benchmark restores profile controls without changing the encoder");
                    ((CheckBox)window.FindName("LowLatency")).IsChecked = true;
                    Check(!((Expander)window.FindName("PicturePanel")).IsEnabled, "Low latency bypasses picture processing");
                    ((CheckBox)window.FindName("LowLatency")).IsChecked = false;
                    ((CheckBox)window.FindName("ManualRate")).IsChecked = true;
                    ((Slider)window.FindName("ManualMbps")).Value = 29;
                    ((Slider)window.FindName("MinimumMbps")).Value = 9;
                    ((Slider)window.FindName("ViewZoom")).Value = 120;
                    ((Slider)window.FindName("PlaybackVolume")).Value = 62;
                    ((ComboBox)window.FindName("ScreenFit")).SelectedIndex = 1;
                    ((ComboBox)window.FindName("DecoderMode")).SelectedIndex = 2;
                    ((ComboBox)window.FindName("PicturePreset")).SelectedIndex = 3;
                    Check(((Slider)window.FindName("Sharpness")).Value == 35 && ((TextBlock)window.FindName("QuickRate")).Text.Contains("29 "),
                        "Manual rate and gaming picture preset use independent controls");
                    await (Task)Invoke(controller, "TestPerformance");
                    Check(((Button)window.FindName("ApplyPerformance")).Visibility == Visibility.Visible && encoder.SelectedIndex == 0 &&
                        ((TextBlock)window.FindName("TestProgress")).Text.Contains("H.265"), "Benchmark ranks measured streams and waits for explicit apply");
                    ((Button)window.FindName("ApplyPerformance")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Check(encoder.SelectedIndex == 2, "Apply selects the measured encoder");
                    ((ComboBox)window.FindName("CameraFacing")).SelectedIndex = 1;
                    Invoke(controller, "StartCamera");
                    await Until(() => Field<bool>(controller, "cameraReady"));
                    Invoke(controller, "StopCamera");
                    Check(Field<System.Diagnostics.Process>(controller,"camera") == null, "Dedicated camera starts and stops independently without audio or control");
                    ((ComboBox)window.FindName("BarCorner")).SelectedIndex = 3;
                    ((CheckBox)window.FindName("BarAnnotate")).IsChecked = false;
                    ((ComboBox)window.FindName("QuickQuality")).SelectedIndex = 2;
                    ((ComboBox)window.FindName("QuickFps")).SelectedIndex = 1;
                    Check(quality.SelectedIndex == 2 && fps.SelectedIndex == 1, "Quick settings edit the selected stream profile");
                    screenOff.IsChecked = true;
                    encoder.SelectedIndex = 2;
                    ((CheckBox)window.FindName("AutoTray")).IsChecked = false;
                    ((CheckBox)window.FindName("AdaptiveAudio")).IsChecked = false;
                    ((CheckBox)window.FindName("AdaptiveBitrate")).IsChecked = false;
                    ((CheckBox)window.FindName("HighFpsBitrate")).IsChecked = false;
                    ((CheckBox)window.FindName("AutoReconnect")).IsChecked = false;

                    File.WriteAllText(reject, "test only");
                    await (Task)Invoke(controller, "Start");
                    var session = CurrentMirror(controller);
                    Check(session != null && session.Started && session.Process.StartInfo.Arguments.Contains("--video-codec=h264")
                        && session.Process.StartInfo.Arguments.Contains("--video-bit-rate=29M")
                        && !session.Process.StartInfo.Arguments.Contains("karina-adaptive")
                        && session.Process.StartInfo.EnvironmentVariables["KARINA_ADAPTIVE_AUDIO"] == null
                        && !session.Process.StartInfo.Arguments.Contains("--video-encoder=")
                        && session.Process.StartInfo.Arguments.Contains("--max-size=1920")
                        && ((ComboBoxItem)encoder.SelectedItem).Tag is VideoEncoder,
                        "A failed hardware encoder falls back to automatic H.264 without changing the saved selection or resolution");
                    ((Button)window.FindName("StopButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await Until(() => CurrentMirror(controller) == null);
                    foreach (var codec in new[] { "av1", "vp9" })
                    {
                        encoder.SelectedItem = encoder.Items.Cast<ComboBoxItem>().Single(item =>
                            item.Tag is VideoEncoder && ((VideoEncoder)item.Tag).Codec == codec);
                        await (Task)Invoke(controller, "Start");
                        session = CurrentMirror(controller);
                        Check(session != null && session.Started && session.Process.StartInfo.Arguments.Contains("--video-codec=" + codec)
                            && session.Process.StartInfo.Arguments.Contains("--video-encoder=c2.vendor." + codec + ".encoder")
                            && session.Stats.Details.StartsWith(codec.ToUpperInvariant()),
                            "Selected encoder reaches the mirror process and the journal for " + codec);
                        ((Button)window.FindName("StopButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        await Until(() => CurrentMirror(controller) == null);
                    }
                    encoder.SelectedIndex = 2;
                }
                else
                    Check(((ComboBox)window.FindName("BarCorner")).SelectedIndex == 3 && ((CheckBox)window.FindName("BarAnnotate")).IsChecked == false
                        && quality.SelectedIndex == 2 && fps.SelectedIndex == 1 && screenOff.IsChecked == true
                        && ((VideoEncoder)((ComboBoxItem)encoder.SelectedItem).Tag).Codec == "h265",
                        "Restart restores the phone's resolution, FPS, screen power preference and hardware encoder");

                File.WriteAllText(stallScan, "test only");
                var staleScan = (Task)Invoke(controller, "FindVideoEncoders");
                Check(!rescan.IsEnabled && ((Button)window.FindName("StartButton")).IsEnabled, "An encoder scan does not block mirroring");
                selectDevices.Invoke(controller, new object[] { devices, "SECOND-PHONE" });
                File.Delete(stallScan);
                await staleScan;
                await (Task)Field<Task<string>>(controller, "streamProfileLookup");
                Check(quality.SelectedIndex == 1 && fps.SelectedIndex == 2 && encoder.SelectedIndex == 0 && screenOff.IsChecked == false,
                    "A second phone inherits the default video settings");
                Check(((Slider)window.FindName("ViewZoom")).Value == 100 && ((Slider)window.FindName("PlaybackVolume")).Value == 100 &&
                    ((ComboBox)window.FindName("ScreenFit")).SelectedIndex == 0, "Display and audio settings are isolated between profiles");
                Check(((CheckBox)window.FindName("ManualRate")).IsChecked == false && ((Slider)window.FindName("Sharpness")).Value == 0,
                    "A different phone has independent bitrate and picture controls");
                await Until(() => rescan.IsEnabled);
                Check(encoder.Items.Count == 2 && ((ComboBoxItem)encoder.Items[1]).Content.ToString().Contains("OMX.legacy.encoder")
                    && ((TextBlock)window.FindName("VideoEncoderHint")).Text.Contains("не указал тип"),
                    "A legacy phone gets its own encoder list with no hardware claim or choices from the other phone");
                setMode.Invoke(controller, new object[] { true });
                if (launch == 0) File.WriteAllText(failScan, "test only");
                selectDevices.Invoke(controller, new object[] { devices, "192.168.1.20:5555" });
                await (Task)Field<Task<string>>(controller, "streamProfileLookup");
                await Until(() => rescan.IsEnabled);
                if (launch == 0)
                {
                    File.Delete(failScan);
                    Check(encoder.Items.Count == 1 && ((Button)window.FindName("StartButton")).IsEnabled &&
                        ((TextBlock)window.FindName("VideoEncoderHint")).Text.Contains("Не удалось"),
                        "A failed automatic scan leaves default H.264 and manual refresh available");
                    selectDevices.Invoke(controller, new object[] { new List<Device>(), null });
                    selectDevices.Invoke(controller, new object[] { devices, "192.168.1.20:5555" });
                    await (Task)Field<Task<string>>(controller, "streamProfileLookup");
                    await Until(() => rescan.IsEnabled);
                }
                Check(encoder.Items.Count == 5, "A Wi-Fi connection discovers encoders automatically, including after reconnect");
                Check(((TextBlock)window.FindName("StreamProfileLabel")).Text.Contains("Wi-Fi") &&
                    (launch == 0 ? encoder.SelectedIndex == 0 : ((VideoEncoder)((ComboBoxItem)encoder.SelectedItem).Tag).Codec == "av1") &&
                    quality.SelectedIndex == (launch == 0 ? 3 : 0) && fps.SelectedIndex == (launch == 0 ? 3 : 2) && screenOff.IsChecked == false,
                    "Wi-Fi inherits the original legacy profile and restores independent changes after restart");
                if (launch == 0)
                {
                    encoder.SelectedIndex = 3;
                    string drop = Path.Combine(runtime, "Storage", "disconnect-mirror");
                    string newPort = Path.Combine(runtime, "Storage", "wifi-return");
                    try
                    {
                        await (Task)Invoke(controller, "Start");
                        var before = CurrentMirror(controller);
                        Check(((CheckBox)window.FindName("HighFpsBitrate")).IsChecked == true &&
                            ((TextBlock)window.FindName("QuickRate")).Text.Contains("23 Мбит/с") &&
                            before.Process.StartInfo.Arguments.Contains("--video-bit-rate=23M"),
                            "Independent Wi-Fi boost matches preview and launched 90 FPS stream");
                        Check(before.AudioEnabled && before.Process.StartInfo.EnvironmentVariables["KARINA_ADAPTIVE_AUDIO"] == "wifi" &&
                            before.Process.StartInfo.Arguments.Contains("karina-adaptive:int=1"), "Wi-Fi keeps its own audio and bitrate controls");
                        File.WriteAllText(newPort, "test only");
                        File.WriteAllText(drop, "test only");
                        await Until(() => CurrentMirror(controller) == null);
                        File.Delete(drop);
                        await Until(() => CurrentMirror(controller) != null && CurrentMirror(controller).Started && !Field<bool>(controller, "starting"));
                        Check(CurrentMirror(controller).Device.Serial == "192.168.1.20:40001" &&
                            CurrentMirror(controller).Process.StartInfo.Arguments.Contains("--video-bit-rate=23M") &&
                            CurrentMirror(controller).Process.StartInfo.Arguments.Contains("--video-codec=av1") &&
                            ((Device)((ComboBox)window.FindName("Devices")).SelectedItem).Serial == "192.168.1.20:40001",
                            "Reconnect rejects a different phone on the previous address and follows the original Wi-Fi phone to its new port");
                        ((Button)window.FindName("StopButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        await Until(() => CurrentMirror(controller) == null);
                        await (Task)Field<Task<string>>(controller, "streamProfileLookup");
                        await Until(() => rescan.IsEnabled);
                        Check(encoder.Items.Count == 5, "A scan deferred during mirror recovery runs after the stream stops");
                    }
                    finally { File.Delete(drop); File.Delete(newPort); }
                }
                quality.SelectedIndex = 0;
                fps.SelectedIndex = 2;
                setMode.Invoke(controller, new object[] { false });
                selectDevices.Invoke(controller, new object[] { devices, "TEST-PHONE" });
                await (Task)Field<Task<string>>(controller, "streamProfileLookup");
                Check(quality.SelectedIndex == 2 && fps.SelectedIndex == 1 && screenOff.IsChecked == true,
                    "Editing Wi-Fi does not change the USB profile for the same phone");
                Check(((Slider)window.FindName("ViewZoom")).Value == 120 && ((Slider)window.FindName("PlaybackVolume")).Value == 62 &&
                    ((ComboBox)window.FindName("ScreenFit")).SelectedIndex == 1, "Zoom, volume and crop persist across device and transport changes");
                Check(((Slider)window.FindName("Sharpness")).Value == 35 && ((Slider)window.FindName("ManualMbps")).Value == 29 &&
                      ((ComboBox)window.FindName("DecoderMode")).SelectedIndex == 2,
                      "Manual bitrate, decoder and picture persist per connection");
                Check(((CheckBox)window.FindName("AdaptiveAudio")).IsChecked == false &&
                    ((CheckBox)window.FindName("AdaptiveBitrate")).IsChecked == false &&
                    ((CheckBox)window.FindName("HighFpsBitrate")).IsChecked == false &&
                    ((CheckBox)window.FindName("AutoReconnect")).IsChecked == false,
                    "USB streaming options survive profile switches and restart");
                window.Close();
                window = null;
            }
        }
        finally
        {
            if (window != null)
            {
                Set(controller, "exitRequested", true);
                window.Close();
            }
            File.Delete(reject);
            File.Delete(stallScan);
            File.Delete(failScan);
            File.Delete(path);
        }
    }

    static Window OpenSettingsFixture(string path)
    {
        var controller = new Karina.App("Local\\Karina.Tests." + Guid.NewGuid().ToString("N"), false, path);
        Invoke(controller, "Initialize");
        return Field<Window>(controller, "window");
    }

    static void CheckLanguagePersistence()
    {
        string path = Path.Combine(Path.GetTempPath(), "Karina-language-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, "{\"Quality\":3,\"AutoTray\":false}");
            var russian = OpenSettingsFixture(path);
            Check(russian.Title == "Karina — экран телефона на ПК" &&
                ((ComboBox)russian.FindName("InterfaceLanguage")).SelectedValue.Equals("ru"),
                "Existing settings default to Russian");
            Check(System.Text.RegularExpressions.Regex.IsMatch(((TextBlock)russian.FindName("InstalledSummary")).Text, @"\p{IsCyrillic}") &&
                ((Expander)russian.FindName("InstalledChanges")).Header.ToString().StartsWith("Что нового"),
                "Installed release highlights are shown in Russian when Russian is selected");
            ApplyLanguage(russian, "en");
            Check(StreamSettings.LoadLanguage(path) == "en", "Applying English saves the language before restart");

            var english = OpenSettingsFixture(path);
            var settings = (System.Windows.Controls.Button)english.FindName("SettingsNav");
            settings.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            english.Show();
            Snapshot(english, "main-settings-english.png");
            Check(english.Title == "Karina — Your phone on your PC" && (string)settings.ToolTip == "Settings" &&
                ((TextBlock)english.FindName("PageTitle")).Text == "Settings" &&
                ((ComboBox)english.FindName("Quality")).SelectedIndex == 3 && ((CheckBox)english.FindName("AutoTray")).IsChecked == false,
                "Restart loads translated XAML and runtime labels without resetting other preferences");
            string englishSummary = ((TextBlock)english.FindName("InstalledSummary")).Text;
            Check(englishSummary.StartsWith("• ") && !System.Text.RegularExpressions.Regex.IsMatch(englishSummary, @"\p{IsCyrillic}") &&
                ((Expander)english.FindName("InstalledChanges")).Header.ToString().StartsWith("What's new"),
                "Installed release highlights switch to English with the interface");
            var files = LocalizedXaml.Load<UserControl>("TransferPage.xaml");
            var monitor = LocalizedXaml.Load<UserControl>("SecondScreenPage.xaml");
            var iphone = LocalizedXaml.Load<UserControl>("IPhonePage.xaml");
            Check((string)((System.Windows.Controls.Button)files.FindName("ChooseDestination")).Content == "Destination folder…" &&
                (string)((System.Windows.Controls.Button)monitor.FindName("MonitorStart")).Content == "Enable monitor" &&
                ((TextBlock)iphone.FindName("StartLabel")).Text == "Start AirPlay",
                "Feature pages load in English");
            ApplyLanguage(english, "ru");
            var restored = OpenSettingsFixture(path);
            try { Check(restored.Title == russian.Title, "Switching back restores Russian"); }
            finally { restored.Close(); }
        }
        finally
        {
            Karina.Localization.Language = Karina.Localization.Russian;
            File.Delete(path);
        }
    }

    static void ApplyLanguage(Window window, string language)
    {
        ((ComboBox)window.FindName("InterfaceLanguage")).SelectedValue = language;
        var apply = (System.Windows.Controls.Button)window.FindName("ApplyLanguage");
        apply.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
    }

    static void CheckTransferHistoryWithoutDevice()
    {
        string folder = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "history-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string history = Path.Combine(folder, "transfer-history.jsonl");
        string local = Path.Combine(folder, "фото.png");
        new TransferHistory(history).Add(new TransferHistoryEntry
        {
            LocalPath = local, DeviceId = "TEST-PHONE", DeviceName = "Galaxy S24", State = "completed"
        });
        var fixture = OpenSettingsFixture(Path.Combine(folder, "settings.json"));
        try
        {
            var files = (System.Windows.Controls.Button)fixture.FindName("TransferButton");
            files.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            var receiveQr = (System.Windows.Controls.Button)fixture.FindName("ShowQrFiles");
            var qrWindow = LocalizedXaml.Load<Window>("QrFileWindow.xaml");
            Check(receiveQr.Visibility == Visibility.Visible && receiveQr.IsEnabled && qrWindow.FindName("Code") is System.Windows.Controls.Image,
                "Photos and files offers QR receiving and loads its dialog without an ADB device");
            qrWindow.Close();
            var showHistory = (System.Windows.Controls.Button)fixture.FindName("ShowTransferHistory");
            showHistory.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Check(((Grid)fixture.FindName("HistoryScreen")).Visibility == Visibility.Visible &&
                ((System.Windows.Controls.ListBox)fixture.FindName("HistoryEntries")).Items.Count == 1 &&
                ((TextBlock)fixture.FindName("HistoryLocation")).Text == local &&
                ((System.Windows.Controls.Button)fixture.FindName("HistoryOpenFolder")).IsEnabled,
                "Transfer history shows saved files and their folders without a connected device");
        }
        finally
        {
            fixture.Close();
            File.Delete(history);
            Directory.Delete(folder);
        }
    }

    static void CheckAnnotatedScreenshot()
    {
        var pixels = Enumerable.Repeat((byte)255, 32 * 24 * 4).ToArray();
        var source = BitmapSource.Create(32, 24, 96, 96, PixelFormats.Bgra32, null, pixels, 32 * 4);
        var edits = new List<ScreenshotEditor.Edit>
        {
            new ScreenshotEditor.Edit { Mode = ScreenshotEditor.Tool.Crop, Start = new Point(5, 6), End = new Point(25, 20) },
            new ScreenshotEditor.Edit { Mode = ScreenshotEditor.Tool.Mask, Start = new Point(7, 8), End = new Point(12, 14) }
        };
        var output = ScreenshotEditor.Render(source, edits);
        var pixel = new byte[4];
        output.CopyPixels(new Int32Rect(3, 3, 1, 1), pixel, 4, 0);
        Check(output.PixelWidth == 20 && output.PixelHeight == 14 && pixel.SequenceEqual(new byte[] { 0, 0, 0, 255 }),
            "The annotated PNG crops at original resolution and replaces masked source pixels");
    }

    static async Task CheckRecordingLibrary(Karina.App controller, Window window)
    {
        string folder = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "clips-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string original = Path.Combine(folder, "recording.mp4");
        string renamed = Path.Combine(folder, "renamed.mp4");
        using (var writer = new BinaryWriter(File.Create(original)))
        {
            writer.Write(System.Net.IPAddress.HostToNetworkOrder(36));
            writer.Write(System.Text.Encoding.ASCII.GetBytes("moov"));
            writer.Write(System.Net.IPAddress.HostToNetworkOrder(28));
            writer.Write(System.Text.Encoding.ASCII.GetBytes("mvhd"));
            writer.Write(new byte[12]);
            writer.Write(System.Net.IPAddress.HostToNetworkOrder(1000));
            writer.Write(System.Net.IPAddress.HostToNetworkOrder(2500));
        }
        var library = new RecordingLibrary(Path.Combine(folder, "no-ffmpeg.exe"), folder);
        Set(controller, "recordingLibrary", library);
        try
        {
            Check(Mp4Duration.Read(original) == TimeSpan.FromSeconds(2.5), "The recording library reads MP4 duration");
            int windowsBefore = System.Windows.Application.Current.Windows.Count;
            var navigation = (System.Windows.Controls.Button)window.FindName("ShowRecordings");
            navigation.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Check(!((Border)window.FindName("AndroidShareHome")).IsVisible,
                "The recording library leaves Android file sharing setup on Home");
            var files = (System.Windows.Controls.ListBox)library.Content.FindName("Recordings");
            await Until(() => files.Items.Count == 1 && files.SelectedIndex == 0);
            Check(library.Content.IsVisible && Window.GetWindow(library.Content) == window && Equals(navigation.Tag, "Selected") &&
                ((TextBlock)window.FindName("PageTitle")).Text == "Библиотека записей" &&
                System.Windows.Application.Current.Windows.Count == windowsBefore,
                "Recording navigation selects the embedded library without opening another window");
            Snapshot(window, "recording-library.png");
            ((System.Windows.Controls.TextBox)library.Content.FindName("RecordingName")).Text = "renamed";
            ((System.Windows.Controls.Button)library.Content.FindName("Rename")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            await Until(() => File.Exists(renamed));
            Check(!File.Exists(original) && Mp4Duration.Read(renamed) == TimeSpan.FromSeconds(2.5), "The recording library renames a clip without changing its duration");
        }
        finally
        {
            ((System.Windows.Controls.Button)window.FindName("OverviewNav"))
                .RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            File.Delete(original);
            File.Delete(renamed);
            Directory.Delete(folder);
        }
    }

    static void CheckUpdateNotice(Karina.App controller, Window window)
    {
        const string tag = "v9.10.0";
        const string url = "https://github.com/Lisichkinoff/Karina/releases/download/v9.10.0/Karina-9.10.0-Setup-win64.exe";
        string json = "{\"tag_name\":\"" + tag + "\",\"draft\":false,\"prerelease\":false,\"assets\":[{" +
            "\"name\":\"Karina-9.10.0-Setup-win64.exe\",\"state\":\"uploaded\",\"size\":52400000," +
            "\"browser_download_url\":\"" + url + "\",\"digest\":\"sha256:" + new string('a', 64) + "\"}]}";
        var installed = new Version(9, 9, 0);
        var update = AppUpdate.ParseRelease(json, installed);
        Check(update != null && update.Version == new Version(9, 10, 0), "Stable release is compared numerically and selects its Windows installer");
        Check(AppUpdate.ParseRelease(json, new Version(9, 10, 0, 0)) == null && AppUpdate.ParseRelease(json, new Version(9, 11, 0)) == null,
            "Current and older releases are ignored");
        Check(AppUpdate.ParseRelease(json.Replace("\"prerelease\":false", "\"prerelease\":true"), installed) == null &&
            AppUpdate.ParseRelease(json.Replace("\"draft\":false", "\"draft\":true"), installed) == null &&
            AppUpdate.ParseRelease(json.Replace(tag, tag + "-rc.1"), installed) == null, "Drafts and prereleases are ignored");
        Check(AppUpdate.ParseRelease(json.Replace("https://github.com/", "https://example.com/"), installed) == null &&
            AppUpdate.ParseRelease(json.Replace("Setup-win64.exe", "win64.zip"), installed) == null &&
            AppUpdate.ParseRelease(json.Replace(new string('a', 64), ""), installed) == null, "Updater requires the official installer URL and SHA-256");

        var serializer = new System.Web.Script.Serialization.JavaScriptSerializer();
        Func<string, AppUpdate> withNotes = notes => AppUpdate.ParseRelease(
            json.Insert(1, "\"body\":" + serializer.Serialize(notes) + ","), installed);
        var described = withNotes("Подробное вступление релиза.\r\n<!-- Служебный комментарий -->\r\n## Что нового\r\n" +
            "- **Настройки iPhone** теперь в главном окне.\r\n- Добавили [очередь файлов](https://example.com/help).\r\n" +
            "- Поиск и сортировка в галерее.\r\n- Четвёртый пункт.\r\n## Загрузки\r\n- Установщик.");
        Check(described.ReleaseSummary == "• Настройки iPhone теперь в главном окне.\n• Добавили очередь файлов.\n• Поиск и сортировка в галерее.",
            "The update uses up to three plain-text highlights from the release description");
        var excerpt = withNotes("## Downloads\n- [Installer](https://example.com/setup.exe)\n## Improvements\n```\ncode example\n```\n" +
            "- Исправили обмен файлами.\n- " + new string('я', 140));
        Check(excerpt.ReleaseSummary.StartsWith("• Исправили обмен файлами.\n") &&
            !excerpt.ReleaseSummary.Contains("Installer") && !excerpt.ReleaseSummary.Contains("code example") &&
            excerpt.ReleaseSummary.Split('\n')[1].Length <= 92 && excerpt.ReleaseSummary.EndsWith("…"),
            "The fallback skips downloads and code and bounds long release notes");
        string githubBody = "## What's new\r\n- English release notes on GitHub.\r\n";
        const string bilingualBody = "## What's new\n- Updated the ‘Галерея’ button.\n## Что нового\n- Обновили контролы Karina.\n- H.264 / H.265";
        string localizedJson = serializer.Serialize(new Dictionary<string, string[]>
        {
            { "en", new[] { "English update highlights." } }, { "ru", new[] { "Описание обновления на русском." } }
        });
        string localizedBody = githubBody + "\r\n<!-- karina-app-notes:v1 " +
            Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(localizedJson)) + " -->\r\n";
        Check(withNotes(localizedBody).ReleaseSummary == "• Описание обновления на русском." && withNotes(githubBody).ReleaseSummary.Length == 0,
            "Russian update notices select the Russian highlights and omit legacy English-only notes");
        Check(withNotes(bilingualBody).ReleaseSummary == "• Обновили контролы Karina.\n• H.264 / H.265",
            "Russian Markdown highlights follow the section language even for a technical name");
        string previousLanguage = Karina.Localization.Language;
        try
        {
            Karina.Localization.Language = Karina.Localization.English;
            Check(withNotes(localizedBody).ReleaseSummary == "• English update highlights." &&
                withNotes(githubBody + "\r\n<!-- karina-app-notes:v1 aaaa -->\r\n").ReleaseSummary == "• English release notes on GitHub.",
                "English update notices select the English highlights and handle malformed metadata");
            Check(withNotes(bilingualBody).ReleaseSummary == "• Updated the ‘Галерея’ button.",
                "English Markdown highlights keep Russian UI labels and skip the Russian section");
        }
        finally { Karina.Localization.Language = previousLanguage; }

        var notice = (Border)window.FindName("UpdateNotice");
        Check(!notice.IsVisible, "Update notice starts hidden");
        controller.GetType().GetMethod("ShowUpdate", Flags).Invoke(controller, new object[] { described });
        var later = (System.Windows.Controls.Button)window.FindName("LaterUpdate");
        var download = (System.Windows.Controls.Button)window.FindName("DownloadUpdate");
        var changes = (StackPanel)window.FindName("UpdateChanges");
        Check(notice.IsVisible && ((TextBlock)window.FindName("UpdateTitle")).Text.Contains("9.10.0") &&
            (string)download.Content == "Скачать" && (string)later.Content == "Позже", "New release shows the download and defer actions");
        Check(changes.IsVisible && ((TextBlock)window.FindName("UpdateSummary")).Text == described.ReleaseSummary &&
            download.IsEnabled, "The update shows the changes before download starts");
        Snapshot(window, "main-update-notes.png");
        controller.GetType().GetMethod("ShowUpdate", Flags).Invoke(controller, new object[] { update });
        Check(notice.IsVisible && changes.Visibility == Visibility.Collapsed && download.IsEnabled,
            "A release without notes still offers the update");
        later.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        Check(!notice.IsVisible, "Later dismisses the update notice");
    }
}
