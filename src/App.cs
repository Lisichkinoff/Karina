using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Karina
{
    public sealed partial class App
    {
        Window window;
        StreamDiagnostics diagnostics;
        string runtime = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "runtime");
        bool wifi, refreshing, replacingDevices, networkBusy, starting, closing, exitRequested, hiddenToTray, trayHintShown, applyingPreset;
        readonly Dictionary<string, MirrorSession> mirrors = new Dictionary<string, MirrorSession>(StringComparer.Ordinal);
        RecordingLibrary recordingLibrary;
        IPhoneMirrorDialog iPhone;
        SecondScreenDialog secondScreen;
        TransferPage transferPage;
        Device transferDevice;
        SetupTask setupTask;
        bool closingFeatures, featuresClosed;
        enum SetupTask { None, Android, IPhone, SecondScreen }
        readonly List<MirrorSession> interruptedMirrors = new List<MirrorSession>();
        CancellationTokenSource manualResume;
        string preferredUsbSerial;
        Device usbMigrationDevice;
        static readonly Regex ScrcpyFps = new Regex(@"^(?:INFO:\s*)?([0-9]+) fps(?: \(\+([0-9]+) frames? skipped\))?$", RegexOptions.CultureInvariant);
        DispatcherTimer timer;
        TrayController tray;
        AndroidShareReceiver androidShares;
        bool enablingAndroidShare;
        EventWaitHandle restoreEvent;
        RegisteredWaitHandle restoreWait;
        WindowState lastWindowState = WindowState.Normal;
        readonly string restoreSignalName;
        readonly Dictionary<string, DeviceCapabilities> capabilities = new Dictionary<string, DeviceCapabilities>();
        readonly HashSet<string> pendingProfiles = new HashSet<string>();
        Device streamProfileDevice;
        Task<string> streamProfileLookup;
        string streamProfileIdentity;
        int streamProfileGeneration;
        Dictionary<string, object> defaultStreamSettings, deviceStreamProfiles;
        VideoEncoder[] videoEncoders = new VideoEncoder[0];
        CancellationTokenSource encoderScan;
        bool encoderScanPending;
        readonly CancellationTokenSource profileLifetime = new CancellationTokenSource();
        readonly CancellationTokenSource updateLifetime = new CancellationTokenSource();
        readonly bool checkForUpdates;
        readonly string settingsPath;
        readonly TransferHistory transferHistory;
        readonly FolderSync folders;
        bool retryingHistory;
        const string LanguageSettingsArgument = "--language-settings";
        bool restartForLanguage;
        string preferredLanguage;
        static readonly string[] SelectionSettings = { "Quality", "FrameRate", "KeyboardMode", "DecoderMode" };
        const int CustomPreset = 3;
        static readonly int[] PresetQuality = { 1, 0, 2, -1, 0, 1, 2 };
        static readonly int[] PresetFrameRate = { 2, 1, 2, -1, 2, 4, 4 };
        static readonly string[] ProfileToggles = { "ScreenOff", "Control", "ClipboardSync", "Audio", "AdaptiveBitrate", "HighFpsBitrate", "AdaptiveAudio", "StableAudio", "AutoReconnect", "ManualRate", "LowLatency", "AlwaysOnTop", "SyncKeyboard" };
        static readonly string[] GlobalToggles = { "AutoTray", "RememberWindows", "FullscreenHide" };
        AppUpdate availableUpdate;
        public App() : this("Local\\Karina.ShowSettings", true, StreamSettings.UserPath) { }
        internal App(string restoreSignalName, bool checkForUpdates = false, string settingsPath = null)
        {
            this.restoreSignalName = restoreSignalName;
            this.checkForUpdates = checkForUpdates;
            this.settingsPath = settingsPath;
            folders = new FolderSync(settingsPath == null ? null : Path.Combine(Path.GetDirectoryName(settingsPath), "FolderSync"));
            if (settingsPath != null)
                transferHistory = new TransferHistory(Path.Combine(Path.GetDirectoryName(settingsPath), "transfer-history.jsonl"));
        }
        T Get<T>(string name) where T : class { return window.FindName(name) as T; }
        string Adb { get { return Path.Combine(runtime, "adb.exe"); } }
        bool Running { get { return mirrors.Count != 0; } }
        MirrorSession SelectedMirror
        {
            get
            {
                var device = Get<ComboBox>("Devices").SelectedItem as Device;
                MirrorSession session;
                return device != null && mirrors.TryGetValue(device.Serial, out session) ? session : null;
            }
        }
        MirrorSession InterruptedMirror
        {
            get
            {
                var device = Get<ComboBox>("Devices").SelectedItem as Device;
                return interruptedMirrors.LastOrDefault(session => session.Device.SameConnection(device))
                    ?? interruptedMirrors.LastOrDefault();
            }
        }
        bool FeatureActive
        {
            get { return androidShares != null && androidShares.IsReceiving || camera != null || retryingHistory || folders.Current != null || photos != null && photos.Busy || iPhone != null && iPhone.Active || secondScreen != null && secondScreen.Active || transferPage != null && transferPage.IsTransferring; }
        }

        [STAThread]
        public static void Main()
        {
            string[] args = Environment.GetCommandLineArgs().Skip(1).ToArray();
            Localization.Language = StreamSettings.LoadLanguage(StreamSettings.UserPath);
            if (args.Length > 0 && args[0] == AppUpdate.ApplyArgument)
            {
                AppUpdate.Apply(args);
                return;
            }
            if (args.Length == 4 && (args[0] == "--allow-monitor-apk" || args[0] == "--allow-qr-files"))
            {
                try
                {
                    bool fileTransfer = args[0] == "--allow-qr-files";
                    Guid id;
                    System.Net.IPAddress address;
                    int port;
                    if (!Guid.TryParseExact(args[1], "N", out id) || !System.Net.IPAddress.TryParse(args[2], out address) ||
                        !int.TryParse(args[3], out port))
                        throw new ArgumentException(Localization.Text(fileTransfer ? "Недопустимый адрес для приёма файлов." : "Недопустимые параметры скачивания APK."));
                    MonitorApkFirewall.Allow(id.ToString("N"), address, port, fileTransfer);
                }
                catch (Exception error) { Trace.WriteLine(error); Environment.ExitCode = 1; }
                return;
            }
            if (args.Length == 4 && args[0] == "--monitor-driver-session")
            {
                try
                {
                    int parent;
                    long started;
                    Guid signal;
                    if (!int.TryParse(args[1], out parent) || !long.TryParse(args[2], out started) || !Guid.TryParseExact(args[3], "N", out signal))
                        throw new ArgumentException(Localization.Text("Недопустимые параметры сеанса монитора."));
                    VirtualMonitorDriver.RunSessionWorker(parent, started, signal.ToString("N"));
                }
                catch (Exception error) { Trace.WriteLine(error); Environment.ExitCode = 1; }
                return;
            }
            if (args.SequenceEqual(new[] { "--hide-idle-monitor" }))
            {
                try { VirtualMonitorDriver.SetEnabled(false); }
                catch (Exception error) { MessageBox.Show(error.Message, "Karina"); Environment.ExitCode = 1; }
                return;
            }
            if(args.Length>0 && args[0]=="--configure-monitor-mode")
            {
                try
                {
                    int width,height,fps;
                    if(args.Length!=4||!int.TryParse(args[1],out width)||!int.TryParse(args[2],out height)||!int.TryParse(args[3],out fps))throw new ArgumentException(Localization.Text("Недопустимые параметры разрешения."));
                    VirtualMonitorDriver.ConfigureMode(width,height,fps);
                }
                catch(Exception error){MessageBox.Show(Localization.Text("Не удалось добавить разрешение монитора.\n")+error.Message,"Karina");Environment.ExitCode=1;}
                return;
            }
            if (args.SequenceEqual(new[] { "--install-monitor-driver" }))
            {
                try { VirtualMonitorDriver.InstallBundled(); }
                catch (Exception error) { MessageBox.Show(Localization.Text("Не удалось установить компонент монитора.\n") + error.Message, "Karina"); Environment.ExitCode = 1; }
                return;
            }
            if (AppUpdate.IsInstalling())
            {
                MessageBox.Show(Localization.Text("Karina обновляется и откроется снова после установки."), Localization.Text("Обновление Karina"));
                return;
            }
            if (args.Length > 0 && args[0] == SendFilesDialog.LaunchArgument)
            {
                SendFilesDialog.Run(args.Skip(1));
                return;
            }
            bool restartForLanguage = false;
            using (var mutex = new Mutex(false, "Local\\Karina.Desktop"))
            {
                if (!mutex.WaitOne(0))
                {
                    try { using (var signal = EventWaitHandle.OpenExisting("Local\\Karina.ShowSettings")) signal.Set(); }
                    catch (WaitHandleCannotBeOpenedException) { MessageBox.Show(Localization.Text("Karina уже запущен. Откройте его через значок рядом с часами или на панели задач."), "Karina"); }
                    return;
                }
                try
                {
                    if (AppUpdate.IsInstalling()) return;
                    var application = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
                    application.DispatcherUnhandledException += (s, e) => { MessageBox.Show(e.Exception.Message, "Karina"); e.Handled = true; };
                    var app = new App("Local\\Karina.ShowSettings", !args.Contains(AppUpdate.SkipCheckArgument), StreamSettings.UserPath);
                    application.SessionEnding += (s, e) => { app.exitRequested = true; };
                    app.Initialize();
                    if (args.Contains(LanguageSettingsArgument)) { app.ShowPage("Settings"); app.Reveal("ApplicationPanel"); }
                    try { VirtualMonitorDriver.DetachIdleScreens(); }
                    catch (Exception error)
                    {
                        app.Notice(Localization.Text("Не удалось отключить оставшийся виртуальный монитор. Подробности в журнале."));
                        app.AddLog(error.Message);
                    }
                    try
                    {
                        application.Run(app.window);
                        restartForLanguage = app.restartForLanguage;
                    }
                    finally
                    {
                        try { VirtualMonitorDriver.DetachIdleScreens(); }
                        catch (Exception error) { Trace.WriteLine(error); }
                    }
                }
                catch (Exception e) { MessageBox.Show(Localization.Text("Не удалось открыть Karina.\n") + e.Message, "Karina"); }
                finally { mutex.ReleaseMutex(); }
            }
            if (restartForLanguage)
            {
                try
                {
                    using (Process.Start(Assembly.GetExecutingAssembly().Location, LanguageSettingsArgument)) { }
                }
                catch (Exception error)
                {
                    Localization.Language = StreamSettings.LoadLanguage(StreamSettings.UserPath);
                    MessageBox.Show(Localization.Text("Не удалось снова открыть Karina.\n\n") + error.Message, "Karina");
                }
            }
        }

        void Initialize()
        {
            if (settingsPath != null) Localization.Language = StreamSettings.LoadLanguage(settingsPath);
            preferredLanguage = Localization.Normalize(Localization.Language);
            window = LocalizedXaml.Load<Window>("MainWindow.xaml");
            diagnostics = new StreamDiagnostics(window);
            string releaseSummary = AppUpdate.InstalledReleaseSummary();
            if (releaseSummary.Length != 0)
            {
                var installedChanges = Get<Expander>("InstalledChanges");
                installedChanges.Header = Localization.Text("Что нового") + " · " + AppVersion.Number;
                Get<TextBlock>("InstalledSummary").Text = releaseSummary;
                installedChanges.Visibility = Visibility.Visible;
            }
            var area = SystemParameters.WorkArea;
            window.MinWidth = Math.Min(window.MinWidth, area.Width);
            window.MinHeight = Math.Min(window.MinHeight, area.Height);
            window.Width = Math.Min(window.Width, area.Width);
            window.Height = Math.Min(window.Height, area.Height);
            window.SizeChanged += (s, e) =>
            {
                UpdateLayout();
            };
            WindowFrame.Bind(window, Get<Border>("WindowFrame"), Get<Button>("MinimizeButton"), Get<Button>("MaximizeButton"), Get<Button>("CloseButton"));
            Get<Button>("OverviewNav").Click += (s, e) =>
            {
                if (setupTask == SetupTask.IPhone || setupTask == SetupTask.SecondScreen) SelectSetup(SetupTask.None);
                else ShowPage("Dashboard");
            };
            Get<Button>("AndroidTask").Click += async (s, e) => { SelectSetup(SetupTask.Android); await Refresh(); };
            Get<Button>("IPhoneTask").Click += (s, e) => OpenIPhone();
            Get<Button>("MonitorTask").Click += async (s, e) => await OpenSecondScreen();
            Get<Button>("SettingsNav").Click += (s, e) => ShowPage("Settings");
            Get<Button>("OpenSettingsButton").Click += (s, e) => { ShowPage("Settings"); Reveal("VideoPanel"); };
            var sections = Get<StackPanel>("SettingsPage").Children.OfType<Expander>().ToArray();
            foreach (var section in sections)
                section.Expanded += (s, e) =>
                {
                    if (e.OriginalSource != section) return;
                    foreach (var other in sections) if (other != section) other.IsExpanded = false;
                    window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
                    {
                        if (!section.IsExpanded || !section.IsVisible) return;
                        double height = Math.Min(section.ActualHeight, Get<ScrollViewer>("MainScroll").ViewportHeight);
                        section.BringIntoView(new Rect(0, 0, section.ActualWidth, height));
                    }));
                };
            Get<Button>("LogNav").Click += (s, e) => ShowPage("Log");
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Karina.ico"))
            {
                var decoder = new System.Windows.Media.Imaging.IconBitmapDecoder(stream, System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
                window.Icon = decoder.Frames.OrderByDescending(frame => frame.PixelWidth).First();
                Get<Image>("BrandIcon").Source = window.Icon;
            }
            Get<Button>("DownloadUpdate").Click += async (s, e) => await DownloadUpdateAsync();
            Get<Button>("LaterUpdate").Click += (s, e) => Get<Border>("UpdateNotice").Visibility = Visibility.Collapsed;
            Get<TextBlock>("SidebarVersion").Text = "Karina " + AppVersion.Number;
            LoadStreamSettings();
            InitializeQuality();
            InitializeAndroidTools();
            var language = Get<ComboBox>("InterfaceLanguage");
            language.SelectedValue = Localization.Normalize(Localization.Language);
            language.SelectionChanged += (s, e) =>
            {
                Get<Button>("ApplyLanguage").IsEnabled = settingsPath != null &&
                    !Equals(language.SelectedValue, Localization.Normalize(Localization.Language));
                Get<TextBlock>("LanguageStatus").Visibility = Visibility.Collapsed;
            };
            Get<Button>("ApplyLanguage").Click += (s, e) => ApplyLanguage();
            Get<CheckBox>("HighFpsBitrate").Checked += (s, e) => UpdateFrameRateSummary();
            Get<CheckBox>("HighFpsBitrate").Unchecked += (s, e) => UpdateFrameRateSummary();
            Get<ComboBox>("Quality").SelectionChanged += (s, e) => VideoSettingChanged();
            Get<ComboBox>("FrameRate").SelectionChanged += (s, e) => VideoSettingChanged();
            Get<ComboBox>("VideoEncoder").SelectionChanged += (s, e) => SaveStreamSettings();
            Get<Button>("FindVideoEncoders").Click += async (s, e) => await FindVideoEncoders();
            Get<ComboBox>("StreamPreset").SelectionChanged += (s, e) =>
            {
                if (applyingPreset) return;
                int preset = SelectedPreset();
                if (HasFixedPreset(preset))
                {
                    applyingPreset = true;
                    Get<ComboBox>("Quality").SelectedIndex = PresetQuality[preset];
                    Get<ComboBox>("FrameRate").SelectedIndex = PresetFrameRate[preset];
                    applyingPreset = false;
                }
                SaveStreamSettings();
            };
            Get<Button>("UsbWifiButton").Click += async (s, e) => await UsbToWifi();
            Get<Button>("KeyboardSettings").Click += async (s, e) =>
            {
                var session = SelectedMirror;
                if (session == null) return;
                try
                {
                    var result = await Commands.Run(Adb, 8000, "-s", session.Device.Serial, "shell", "am", "start", "-a", "android.settings.HARD_KEYBOARD_SETTINGS");
                    Notice(result.ExitCode == 0 && !result.Combined.Contains("Error") ? Localization.Text("Выберите клавиатуру scrcpy и добавьте языки, которые используете в Windows.") : Localization.Text("Откройте на телефоне: Настройки → Язык и ввод → Физическая клавиатура."));
                }
                catch (Exception error) { Notice(error.Message); }
            };
            Get<Button>("DevicePresetButton").Click += (s, e) =>
            {
                applyingPreset = true;
                Get<ComboBox>("Quality").SelectedIndex = Protocol.NativeQuality;
                Get<ComboBox>("FrameRate").SelectedIndex = 0;
                SelectPreset(CustomPreset);
                var selected = Get<ComboBox>("Devices").SelectedItem as Device;
                DeviceCapabilities info;
                if (selected != null && capabilities.TryGetValue(selected.Serial, out info) && info.ApiLevel > 0) Get<CheckBox>("Audio").IsChecked = info.ApiLevel >= 30;
                applyingPreset = false;
                SaveStreamSettings();
                UpdateFrameRateSummary();
                Notice(Localization.Text("Исходное качество без ограничения FPS: нагрузка и нагрев могут вырасти."));
            };
            UpdateFrameRateSummary();
            Get<Button>("UsbButton").Click += async (s, e) => { SetMode(false); await Refresh(); };
            Get<Button>("WifiButton").Click += async (s, e) => { SetMode(true); await Refresh(); };
            Get<Button>("RefreshButton").Click += async (s, e) => { capabilities.Clear(); await Refresh(); };
            Get<Button>("PairButton").Click += async (s, e) => await Network(true);
            Get<Button>("ConnectButton").Click += async (s, e) => await Network(false);
            Get<Button>("QrButton").Click += async (s, e) => await ConnectWithQr();
            Get<Button>("StartButton").Click += async (s, e) => await Start();
            Get<Button>("ResumeButton").Click += async (s, e) =>
            {
                var previous = InterruptedMirror;
                if (manualResume != null) manualResume.Cancel();
                else if (previous != null && previous.Reconnect != null) previous.Reconnect.Cancel();
                else await Resume();
            };
            Get<Button>("StopButton").Click += (s, e) =>
            {
                var active = SelectedMirror;
                if (manualResume != null) manualResume.Cancel();
                else if (active != null) StopMirror(active);
                else if (InterruptedMirror != null && InterruptedMirror.Reconnect != null) InterruptedMirror.Reconnect.Cancel();
            };
            Get<Button>("ShowRecordings").Click += (s, e) => ShowRecordings();
            Get<Button>("ShowActiveMirror").Click += (s, e) =>
            {
                var session = Get<ComboBox>("ActiveMirrors").SelectedItem as MirrorSession;
                if (session != null) MirrorWindow.Activate(session.Process);
            };
            Get<Button>("OpenRecordings").Click += (s, e) =>
            {
                try { MirrorRecording.OpenFolder(); }
                catch (Exception error) { Notice(error.Message); AddLog(error.Message); }
            };
            Get<Button>("TransferButton").Click += async (s, e) => await OpenTransfer();
            Get<Button>("ShowQrFiles").Click += (s, e) => new QrFileDialog(window, transferHistory, AndroidFilesReceived).Show();
            Get<Button>("ShowTransferHistory").Click += (s, e) => { ShowPage("History"); LoadTransferHistory(); };
            Get<Button>("HistoryBack").Click += async (s, e) => await OpenTransfer();
            Get<Button>("HistoryRefresh").Click += (s, e) => LoadTransferHistory();
            Get<ListBox>("HistoryEntries").SelectionChanged += (s, e) => UpdateHistoryActions();
            Get<Button>("HistoryOpenFolder").Click += (s, e) => OpenHistoryFolder();
            Get<Button>("HistoryRetry").Click += async (s, e) => await RetryHistoryTransfer();
            Get<Button>("FilesConnect").Click += async (s, e) => { SelectSetup(SetupTask.Android); await Refresh(); };
            Get<Button>("EnableAndroidShare").Click += async (s, e) => await EnableAndroidSharing();
            Get<ComboBox>("AndroidShareDevices").SelectionChanged += (s, e) => UpdateAndroidShareButton();
            Get<Button>("SecondScreenButton").Click += async (s, e) => await OpenSecondScreen();
            Get<Button>("IPhoneButton").Click += (s, e) => OpenIPhone();
            Get<CheckBox>("Control").Checked += (s, e) => UpdateButtons();
            Get<CheckBox>("Control").Unchecked += (s, e) => UpdateButtons();
            Get<CheckBox>("AlwaysOnTop").Checked += (s, e) => ApplyPin();
            Get<CheckBox>("AlwaysOnTop").Unchecked += (s, e) => ApplyPin();
            Get<ComboBox>("Devices").SelectionChanged += async (s, e) =>
            {
                if (replacingDevices) return;
                UpdateDeviceSelection();
                UpdateButtons();
                await UpdateDeviceProfile();
            };
            window.StateChanged += (s, e) =>
            {
                if (closing) return;
                if (window.WindowState == WindowState.Minimized && tray != null) HideToTray();
                else if (window.WindowState != WindowState.Minimized) lastWindowState = window.WindowState;
            };
            window.Closing += async (s, e) =>
            {
                FlushQuality();
                if (testCancellation != null) testCancellation.Cancel();
                StopCamera();
                if (!exitRequested && (Running || FeatureActive) && tray != null) { e.Cancel = true; HideToTray(); return; }
                if (exitRequested && !closingFeatures && androidShares != null && androidShares.IsReceiving &&
                    MessageBox.Show(window, Localization.Text("Прервать приём с Android и выйти? Неполный файл не будет сохранён."),
                        "Karina", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                {
                    e.Cancel = true;
                    exitRequested = false;
                    return;
                }
                if (!featuresClosed && (iPhone != null || secondScreen != null || androidShares != null))
                {
                    e.Cancel = true;
                    if (closingFeatures) return;
                    closingFeatures = true;
                    try
                    {
                        if (secondScreen != null && !await secondScreen.Shutdown())
                        {
                            restartForLanguage = false;
                            exitRequested = false;
                            RestoreFromTray();
                            SelectSetup(SetupTask.SecondScreen);
                            return;
                        }
                        if (iPhone != null) await iPhone.Shutdown();
                        if (androidShares != null)
                        {
                            timer.Stop();
                            var receiver = androidShares;
                            androidShares = null;
                            await receiver.Stop();
                        }
                        featuresClosed = true;
                        await window.Dispatcher.InvokeAsync(new Action(window.Close));
                    }
                    catch (Exception error) { restartForLanguage = false; Notice(error.Message); AddLog(error.Message); }
                    finally { closingFeatures = false; }
                    return;
                }
                watchMirrors.Stop();
                foreach (var m in mirrors.Values.ToArray()) InspectWindow(m);
                FlushLayouts();
                closing = true; updateLifetime.Cancel(); profileLifetime.Cancel(); if (timer != null) timer.Stop();
                qualitySave.Stop();
                if (photos != null) photos.Dispose();
                if (recordingLibrary != null) recordingLibrary.Dispose();
                StopAllMirrors();
                if (transferPage != null) transferPage.Close();
            };
            window.Closed += (s, e) =>
            {
                if (restoreWait != null) restoreWait.Unregister(null);
                if (restoreEvent != null) restoreEvent.Dispose();
                if (tray != null) tray.Dispose();
            };
            InitializeTray();
            ApplyPin();
            UpdateButtons();
            Get<ComboBox>("KeyboardMode").SelectionChanged += (s, e) => { SaveStreamSettings(); if (!applyingPreset) UpdateButtons(); };
            Get<CheckBox>("SyncKeyboard").Checked += (s, e) => RenderKeyboardHint();
            Get<CheckBox>("SyncKeyboard").Unchecked += (s, e) => RenderKeyboardHint();
            Get<CheckBox>("Audio").Checked += (s, e) => UpdateButtons();
            Get<CheckBox>("Audio").Unchecked += (s, e) => UpdateButtons();
            Get<CheckBox>("AutoReconnect").Unchecked += (s, e) =>
            {
                if (applyingPreset) return;
                foreach (var old in interruptedMirrors.Where(item => item.Identity == streamProfileIdentity &&
                    item.Device.Wireless == wifi && item.Reconnect != null).ToArray()) old.Reconnect.Cancel();
            };
            foreach (string name in ProfileToggles)
            {
                Get<CheckBox>(name).Checked += (s, e) => SaveStreamSettings();
                Get<CheckBox>(name).Unchecked += (s, e) => SaveStreamSettings();
            }
            foreach (string name in GlobalToggles)
            {
                Get<CheckBox>(name).Checked += (s, e) => SaveGlobalSettings();
                Get<CheckBox>(name).Unchecked += (s, e) => SaveGlobalSettings();
            }
            if (checkForUpdates) window.Loaded += async (s, e) => await CheckForUpdatesAsync();
            window.Loaded += async (s, e) =>
            {
                if (!File.Exists(Adb) || !File.Exists(Path.Combine(runtime, "scrcpy.exe")) || !File.Exists(Path.Combine(runtime, "scrcpy-server")))
                { Notice(Localization.Text("Не найдены компоненты трансляции. Распакуйте всю папку Karina из архива рядом с Karina.exe.")); return; }
                await Refresh();
                if (closing) return;
                timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
                string apk = Path.Combine(runtime, "Karina.apk");
                if (File.Exists(apk))
                    androidShares = new AndroidShareReceiver(Adb, FileTransfer.ReceiveFolder, AndroidFilesReceived, AddLog,
                        RenderAndroidShareSetup, AndroidMonitorClient.BundledVersion(apk), transferHistory);
                timer.Tick += async (ts, te) =>
                {
                    if (!closing && folders.Bandwidth.Streaming) UpdateWifiPriority();
                    if (!hiddenToTray || NeedsConnectionPoll) await Refresh();
                    if (!closing) await PollFolderSync();
                    if (androidShares != null) await androidShares.Poll();
                    if (!closing && ++photoTick % 3 == 0) await PollPhotos();
                };
                timer.Start();
                await PollFolderSync();
                if (androidShares != null) await androidShares.Poll();
            };
        }

        async Task PollFolderSync()
        {
            try { await folders.Poll(Adb, transferHistory, profileLifetime.Token); }
            catch (Exception error) { if (!closing) AddLog(error.Message); }
        }

        int SelectedPreset()
        {
            int preset;
            return int.TryParse(Get<ComboBox>("StreamPreset").SelectedValue as string, out preset)
                ? preset : CustomPreset;
        }

        void SelectPreset(int preset)
        {
            Get<ComboBox>("StreamPreset").SelectedValue = preset.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        static bool HasFixedPreset(int preset)
        {
            return preset >= 0 && preset < PresetQuality.Length && preset != CustomPreset;
        }

        void VideoSettingChanged()
        {
            UpdateFrameRateSummary();
            if (applyingPreset) return;
            if (SelectedPreset() != CustomPreset) SelectPreset(CustomPreset);
            else SaveStreamSettings();
        }

        void LoadStreamSettings()
        {
            var values = new Dictionary<string, object>();
            try { if (settingsPath != null) values = StreamSettings.Load(settingsPath); }
            catch (Exception error) { AddLog(Localization.Text("Чтение настроек: ") + error.Message); }
            object profiles;
            deviceStreamProfiles = values.TryGetValue(StreamSettings.DeviceProfilesKey, out profiles)
                ? profiles as Dictionary<string, object> : null;
            if (deviceStreamProfiles == null) deviceStreamProfiles = new Dictionary<string, object>();
            InitializePhones(values);
            foreach (string name in GlobalToggles)
            {
                object value;
                if (values.TryGetValue(name, out value) && value is bool) Get<CheckBox>(name).IsChecked = (bool)value;
            }
            RestoreToolbar(values);
            InitializeWindows(values);
            ApplyStreamSettings(values);
            defaultStreamSettings = CaptureStreamSettings();
            RenderStreamProfileLabel();
        }

        void ApplyStreamSettings(Dictionary<string, object> values)
        {
            applyingPreset = true;
            try
            {
                foreach (string name in SelectionSettings.Concat(new[] { "ScreenFit", "ScreenBars" }))
                {
                    var control = Get<ComboBox>(name);
                    object value;
                    if (values.TryGetValue(name, out value) && value is int && (int)value >= 0 && (int)value < control.Items.Count)
                        control.SelectedIndex = (int)value;
                }
                foreach (string name in ProfileToggles)
                {
                    object value;
                    if (values.TryGetValue(name, out value) && value is bool) Get<CheckBox>(name).IsChecked = (bool)value;
                }
                object savedPreset;
                if (values.TryGetValue("StreamPreset", out savedPreset) && savedPreset is int
                    && ((int)savedPreset == CustomPreset || HasFixedPreset((int)savedPreset)))
                    SelectPreset((int)savedPreset);
                int preset = SelectedPreset();
                if (HasFixedPreset(preset) && (Get<ComboBox>("Quality").SelectedIndex != PresetQuality[preset] ||
                    Get<ComboBox>("FrameRate").SelectedIndex != PresetFrameRate[preset]))
                    SelectPreset(CustomPreset);
                RenderVideoEncoderChoices(VideoEncoder.FromSettings(values));
                RestoreQuality(values);
                foreach (string key in ViewSliders)
                {
                    var slider = Get<Slider>(key);
                    object raw;
                    if (values.TryGetValue(key, out raw) && raw is int && (int)raw >= slider.Minimum && (int)raw <= slider.Maximum)
                        slider.Value = (int)raw;
                }
            }
            finally { applyingPreset = false; }
        }

        Dictionary<string, object> CaptureStreamSettings()
        {
            var values = new Dictionary<string, object>();
            foreach (string name in SelectionSettings.Concat(new[] { "ScreenFit", "ScreenBars" })) values[name] = Get<ComboBox>(name).SelectedIndex;
            values["StreamPreset"] = SelectedPreset();
            foreach (string name in ProfileToggles) values[name] = Get<CheckBox>(name).IsChecked == true;
            foreach (string name in QualitySliders.Concat(ViewSliders)) values[name] = (int)Get<Slider>(name).Value;
            var encoder = SelectedVideoEncoder();
            if (encoder != null)
            {
                values["VideoCodec"] = encoder.Codec;
                values["VideoEncoder"] = encoder.Name;
            }
            return values;
        }

        void SaveStreamSettings()
        {
            if (applyingPreset || closing || streamProfileDevice != null && streamProfileIdentity == null) return;
            var settings = CaptureStreamSettings();
            ApplyLiveSettings(settings);
            if (streamProfileDevice == null) defaultStreamSettings = settings;
            else if (HasPersistentStreamProfile && !forgotten.Contains(streamProfileIdentity))
                deviceStreamProfiles[StreamSettings.ProfileKey(streamProfileIdentity, streamProfileDevice.Wireless)] = settings;
            else return;
            SaveGlobalSettings();
        }

        void SaveGlobalSettings()
        {
            if (settingsPath != null && !closing) TrySaveStreamSettings(preferredLanguage);
        }

        bool TrySaveStreamSettings(string language)
        {
            var status = Get<TextBlock>("SettingsSaveStatus");
            try
            {
                var values = new Dictionary<string, object>(defaultStreamSettings);
                values[Localization.SettingsKey] = language;
                values[StreamSettings.DeviceProfilesKey] = deviceStreamProfiles;
                values["SavedPhones"] = phones.Values.ToArray();
                values["WindowLayouts"] = layouts;
                values["FullscreenMonitor"] = fullscreenDisplay ?? "";
                foreach (string name in GlobalToggles) values[name] = Get<CheckBox>(name).IsChecked == true;
                values["BarCorner"] = ToolbarCorner;
                values["BarHidden"] = HiddenCommands;
                values["BarCollapsed"] = Get<CheckBox>("BarCollapsed").IsChecked == true;
                StreamSettings.Save(settingsPath, values);
                status.Visibility = Visibility.Collapsed;
                return true;
            }
            catch (Exception error)
            {
                status.Visibility = Visibility.Visible;
                AddLog(Localization.Text("Сохранение настроек: ") + error.Message);
                return false;
            }
        }

        bool HasPersistentStreamProfile
        {
            get { return streamProfileIdentity != null && (!streamProfileDevice.Wireless || streamProfileIdentity != streamProfileDevice.Serial); }
        }

        void RenderStreamProfileLabel()
        {
            UpdateFrameRateSummary();
            string label = streamProfileDevice == null ? Localization.Text("Профиль по умолчанию")
                : streamProfileIdentity == null ? Localization.Text("Загрузка профиля телефона…")
                : string.Format(Localization.Text("Профиль телефона · {0}"), streamProfileDevice.Label);
            if (streamProfileIdentity != null && !HasPersistentStreamProfile)
                label += Localization.Text(" · Только для текущего подключения");
            Get<TextBlock>("StreamProfileLabel").Text = label;
        }

        void SelectStreamProfile(Device device)
        {
            if (device != null && !device.Ready) device = null;
            if (device == null ? streamProfileDevice == null : device.SameConnection(streamProfileDevice)) return;
            encoderScanPending = false;
            if (encoderScan != null) encoderScan.Cancel();
            if (testCancellation != null) testCancellation.Cancel();
            ClearTest();
            FlushQuality();
            streamProfileDevice = device;
            streamProfileIdentity = null;
            int generation = ++streamProfileGeneration;
            videoEncoders = new VideoEncoder[0];
            ApplyStreamSettings(defaultStreamSettings);
            RenderStreamProfileLabel();
            Get<TextBlock>("VideoEncoderHint").Text = "";
            streamProfileLookup = device == null ? null : LoadDeviceStreamProfile(device, generation);
        }

        async Task<string> LoadDeviceStreamProfile(Device device, int generation)
        {
            string identity;
            try { identity = await new FileTransfer(Adb, device.Serial).FolderKey(profileLifetime.Token); }
            catch (OperationCanceledException) { return null; }
            catch (Exception error) { AddLog(error.Message); identity = device.Serial; }
            if (closing || generation != streamProfileGeneration) return null;
            streamProfileIdentity = identity;
            var settings = new Dictionary<string, object>(defaultStreamSettings);
            var saved = HasPersistentStreamProfile ? StreamSettings.Profile(deviceStreamProfiles, identity, device.Wireless) : null;
            if (saved != null)
                foreach (var value in saved) settings[value.Key] = value.Value;
            ApplyStreamSettings(settings);
            RenderStreamProfileLabel();
            encoderScanPending = true;
            UpdateButtons();
            return identity;
        }

        VideoEncoder SelectedVideoEncoder()
        {
            var item = Get<ComboBox>("VideoEncoder").SelectedItem as ComboBoxItem;
            return item == null ? null : item.Tag as VideoEncoder;
        }

        void RenderVideoEncoderChoices(VideoEncoder selected)
        {
            var box = Get<ComboBox>("VideoEncoder");
            var automatic = new ComboBoxItem { Content = Localization.Text("Автоматически (H.264)") };
            box.Items.Clear();
            box.Items.Add(automatic);
            ComboBoxItem choice = automatic;
            foreach (var encoder in videoEncoders)
            {
                var item = new ComboBoxItem { Content = encoder.Label, Tag = encoder };
                box.Items.Add(item);
                if (encoder.Matches(selected)) choice = item;
            }
            if (selected != null && choice == automatic)
            {
                choice = new ComboBoxItem { Content = selected.Label, Tag = selected };
                box.Items.Add(choice);
            }
            box.SelectedItem = choice;
        }

        // A live stream takes priority over scrcpy --list-encoders. Retry a
        // deferred scan when the selected phone is idle, never on every poll.
        async void UpdateEncoderDiscovery()
        {
            if (starting && encoderScan != null && !encoderScan.IsCancellationRequested)
            {
                encoderScanPending = true;
                encoderScan.Cancel();
            }
            if (encoderScanPending && CanFindVideoEncoders) await FindVideoEncoders();
        }

        async Task FindVideoEncoders()
        {
            if (!CanFindVideoEncoders) return;
            var device = streamProfileDevice;
            int generation = streamProfileGeneration;
            encoderScanPending = false;
            encoderScan = CancellationTokenSource.CreateLinkedTokenSource(profileLifetime.Token);
            UpdateButtons();
            var hint = Get<TextBlock>("VideoEncoderHint");
            hint.Text = Localization.Text("Получаем список кодировщиков…");
            try
            {
                var list = await ReadEncoders(device, encoderScan.Token);
                encoderScan.Token.ThrowIfCancellationRequested();
                if (closing || generation != streamProfileGeneration) return;
                var selected = SelectedVideoEncoder();
                bool unclassified;
                videoEncoders = VideoEncoder.ParseAvailable(list, out unclassified);
                applyingPreset = true;
                try { RenderVideoEncoderChoices(selected); }
                finally { applyingPreset = false; }
                hint.Text = selected != null && !videoEncoders.Any(encoder => encoder.Matches(selected))
                    ? Localization.Text("Сохранённый кодировщик отсутствует в списке. Можно выбрать автоматический H.264.")
                    : videoEncoders.Length == 0 ? Localization.Text("Подходящие кодировщики не найдены. Используйте автоматический H.264.")
                    : unclassified ? Localization.Text("Android не указал тип кодировщиков. В списке могут быть программные варианты.")
                    : Localization.Text("Выберите кодировщик для следующего запуска трансляции.");
            }
            catch (OperationCanceledException)
            {
                if (!closing && generation == streamProfileGeneration) hint.Text = "";
            }
            catch (Exception error)
            {
                if (closing || generation != streamProfileGeneration) return;
                AddLog(error.Message);
                hint.Text = Localization.Text("Не удалось получить список кодировщиков. Проверьте подключение и повторите попытку.");
            }
            finally
            {
                encoderScan.Dispose();
                encoderScan = null;
                UpdateButtons();
            }
        }

        void ApplyLanguage()
        {
            if (closing || closingFeatures || settingsPath == null) return;
            string language = Localization.Normalize(Get<ComboBox>("InterfaceLanguage").SelectedValue as string);
            if (language == Localization.Normalize(Localization.Language)) return;
            if (Running || FeatureActive || starting || networkBusy || enablingAndroidShare ||
                window.OwnedWindows.Cast<Window>().Any(owned => owned.IsVisible) ||
                !Get<Button>("DownloadUpdate").IsEnabled || AppUpdate.IsInstalling())
            {
                var status = Get<TextBlock>("LanguageStatus");
                status.Text = Localization.Text("Завершите текущую операцию, чтобы перезапустить Karina.");
                status.Visibility = Visibility.Visible;
                return;
            }

            if (!TrySaveStreamSettings(language)) return;
            preferredLanguage = language;
            restartForLanguage = true;
            exitRequested = true;
            window.Close();
        }

        async Task CheckForUpdatesAsync()
        {
            try
            {
                await Task.Run(() => AppUpdate.CleanOldDownloads());
                var update = await AppUpdate.CheckAsync(updateLifetime.Token);
                if (!closing && update != null) ShowUpdate(update);
            }
            catch (Exception error)
            {
                AddLog(Localization.Text("Проверка обновлений Karina: ") + error.Message);
            }
        }

        void ShowUpdate(AppUpdate update)
        {
            availableUpdate = update;
            Get<TextBlock>("UpdateTitle").Text = Localization.Text("Доступна новая версия Karina ") + update.Version;
            Get<TextBlock>("UpdateSummary").Text = update.ReleaseSummary;
            Get<StackPanel>("UpdateChanges").Visibility = update.ReleaseSummary.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            Get<TextBlock>("UpdateStatus").Text = Localization.Text("После установки Karina перезапустится.");
            Get<Border>("UpdateNotice").Visibility = Visibility.Visible;
        }

        async Task DownloadUpdateAsync()
        {
            var download = Get<Button>("DownloadUpdate");
            if (availableUpdate == null || !download.IsEnabled) return;
            var later = Get<Button>("LaterUpdate");
            var status = Get<TextBlock>("UpdateStatus");
            download.IsEnabled = later.IsEnabled = false;
            status.Text = Localization.Text("Подключение к GitHub…");
            string folder = null;
            try
            {
                var progress = new Progress<int>(percent =>
                {
                    status.Text = percent == 100 ? Localization.Text("Проверка установщика…") : Localization.Text("Скачивание… ") + percent + "%";
                });
                folder = await availableUpdate.DownloadAsync(progress, updateLifetime.Token);
                status.Text = Localization.Text("Установщик проверен.");
                if (androidShares != null)
                {
                    status.Text = Localization.Text("Обновление начнётся после завершения текущей операции.");
                    if (!await androidShares.Drain())
                    {
                        status.Text = Localization.Text("Телефон не подтвердил получение файла. Повторите обновление после подключения.");
                        return;
                    }
                }
                if (Running || window.OwnedWindows.Cast<Window>().Any(owned => owned.IsVisible) || FeatureActive || starting || networkBusy)
                    status.Text = Localization.Text("Обновление начнётся после завершения текущей операции.");
                while (!closing && (Running || window.OwnedWindows.Cast<Window>().Any(owned => owned.IsVisible) || FeatureActive || starting || networkBusy))
                    await Task.Delay(300, updateLifetime.Token);
                if (closing) return;
                status.Text = Localization.Text("Установка обновления. Karina откроется снова.");
                window.IsEnabled = false;
                try
                {
                    await availableUpdate.StartInstallerAsync(folder, updateLifetime.Token);
                    folder = null;
                    if (closing) return;
                    exitRequested = true;
                    window.Close();
                }
                finally
                {
                    if (!closing) window.IsEnabled = true;
                }
            }
            catch (Exception error)
            {
                if (!closing)
                {
                    status.Text = Localization.Text("Не удалось скачать или запустить обновление. Повторите попытку.");
                    AddLog(Localization.Text("Обновление Karina: ") + error.Message);
                }
            }
            finally
            {
                if (!closing && !exitRequested && androidShares != null) androidShares.Resume();
                AppUpdate.DeleteStaging(folder);
                if (!closing) download.IsEnabled = later.IsEnabled = true;
            }
        }

        void OpenIPhone()
        {
            if (closing || closingFeatures) return;
            try
            {
                if (iPhone == null)
                {
                    string directory = Path.Combine(runtime, "iphone");
                    iPhone = new IPhoneMirrorDialog(directory, window);
                    iPhone.RememberWindow = () => RememberWindows;
                    iPhone.LayoutPath = settingsPath == null ? null : Path.Combine(Path.GetDirectoryName(settingsPath), "iphone-window.json");
                    iPhone.UsbConnected = RememberIPhone;
                    iPhone.CanRecoverUsb = id => !phones.ContainsKey("iphone/" + id) || phones["iphone/" + id].AutoConnect;
                    iPhone.Statistics = diagnostics.IPhoneSample;
                    iPhone.StartupLog = AddLog;
                    iPhone.StatusChanged = RenderPhones;
                    EmbedSetup(iPhone.Content, "IPhone");
                }
                SelectSetup(SetupTask.IPhone);
            }
            catch (Exception error) { Notice(error.Message); AddLog(error.Message); }
        }

        void UpdateLayout()
        {
            bool compact = window.ActualWidth <= 800;
            Get<ColumnDefinition>("SidebarColumn").Width = new GridLength(compact ? 66 : 166);
            foreach (string name in new[] { "BrandLabel", "OverviewLabel", "DevicesLabel", "TransferLabel", "RecordingsLabel", "SecondScreenLabel", "IPhoneLabel", "SettingsLabel", "LogLabel", "SidebarVersion" })
                Get<FrameworkElement>(name).Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            bool singleColumn = window.ActualWidth < 900;
            Get<StackPanel>("ProfilePanel").Visibility = singleColumn ? Visibility.Collapsed : Visibility.Visible;
            Get<ColumnDefinition>("ProfileColumn").Width = singleColumn ? new GridLength(0) : new GridLength(0.43, GridUnitType.Star);
            Get<ColumnDefinition>("ProfileGap").Width = new GridLength(singleColumn ? 0 : 12);
        }

        void ShowPage(string page)
        {
            if (page != "Dashboard" && setupTask == SetupTask.SecondScreen && secondScreen != null) secondScreen.Deactivate();
            bool files = page == "Files";
            bool history = page == "History";
            bool recordings = page == "Recordings";
            bool fullPage = files || history || recordings;
            Get<Border>("AndroidShareHome").Visibility = page == "Dashboard" && (setupTask == SetupTask.None || setupTask == SetupTask.Android)
                ? Visibility.Visible : Visibility.Collapsed;
            Get<Grid>("HistoryScreen").Visibility = history ? Visibility.Visible : Visibility.Collapsed;
            Get<Button>("ShowTransferHistory").Visibility = files ? Visibility.Visible : Visibility.Collapsed;
            Get<Button>("ShowQrFiles").Visibility = files ? Visibility.Visible : Visibility.Collapsed;
            Get<Grid>("FilesScreen").Visibility = files ? Visibility.Visible : Visibility.Collapsed;
            Get<ContentControl>("RecordingsScreen").Visibility = recordings ? Visibility.Visible : Visibility.Collapsed;
            Get<ScrollViewer>("MainScroll").Visibility = fullPage ? Visibility.Collapsed : Visibility.Visible;
            foreach (string name in new[] { "Dashboard", "Devices", "Settings", "Log" })
                Get<StackPanel>(name + "Page").Visibility = name == page ? Visibility.Visible : Visibility.Collapsed;
            Get<TextBlock>("PageTitle").Text = recordings ? Localization.Text("Библиотека записей") : history ? Localization.Text("История передач") : files ? Localization.Text("Фото и файлы") : page == "Settings" ? Localization.Text("Настройки") : page == "Log" ? Localization.Text("Журнал подключения") : Localization.Text("Что хотите сделать?");
            if (page == "Devices") Get<TextBlock>("PageTitle").Text = Localization.Text("Мои устройства");
            Get<Grid>("StreamActions").Visibility = page != "Devices" && setupTask == SetupTask.Android ? Visibility.Visible : Visibility.Collapsed;
            Get<Border>("StatusPill").Visibility = fullPage || page == "Devices" || page == "Dashboard" && (setupTask == SetupTask.IPhone || setupTask == SetupTask.SecondScreen)
                ? Visibility.Collapsed : Visibility.Visible;
            Get<ContentControl>("IPhoneActions").Visibility = page == "Dashboard" && setupTask == SetupTask.IPhone ? Visibility.Visible : Visibility.Collapsed;
            Get<ContentControl>("SecondScreenActions").Visibility = page == "Dashboard" && setupTask == SetupTask.SecondScreen ? Visibility.Visible : Visibility.Collapsed;
            string selectedNav = recordings ? "ShowRecordings" : files || history ? "TransferButton" : page != "Dashboard" ? page + "Nav" :
                setupTask == SetupTask.IPhone ? "IPhoneButton" :
                setupTask == SetupTask.SecondScreen ? "SecondScreenButton" : "OverviewNav";
            foreach (string name in new[] { "OverviewNav", "DevicesNav", "SettingsNav", "LogNav", "IPhoneButton", "SecondScreenButton", "TransferButton", "ShowRecordings" })
                Get<Button>(name).Tag = name == selectedNav ? "Selected" : null;
            Get<ScrollViewer>("MainScroll").ScrollToTop();
        }

        void SelectSetup(SetupTask task)
        {
            if (setupTask == SetupTask.SecondScreen && task != setupTask && secondScreen != null) secondScreen.Deactivate();
            if (setupTask != task) Get<TextBlock>("Notice").Visibility = Visibility.Collapsed;
            setupTask = task;
            Get<Grid>("AndroidSetup").Visibility = Get<Grid>("StreamActions").Visibility =
                task == SetupTask.Android ? Visibility.Visible : Visibility.Collapsed;
            Get<ContentControl>("IPhoneSetup").Visibility = task == SetupTask.IPhone ? Visibility.Visible : Visibility.Collapsed;
            Get<ContentControl>("SecondScreenSetup").Visibility = task == SetupTask.SecondScreen ? Visibility.Visible : Visibility.Collapsed;
            Get<Button>("AndroidTask").Tag = task == SetupTask.Android ? "Selected" : null;
            Get<Button>("IPhoneTask").Tag = task == SetupTask.IPhone ? "Selected" : null;
            Get<Button>("MonitorTask").Tag = task == SetupTask.SecondScreen ? "Selected" : null;
            ShowPage("Dashboard");
        }

        async Task OpenSecondScreen()
        {
            if (closing || closingFeatures) return;
            if (secondScreen == null)
            {
                secondScreen = new SecondScreenDialog(window, Adb, Get<ComboBox>("Devices").SelectedItem as Device, true);
                secondScreen.Diagnostics = diagnostics;
                secondScreen.Reconnect = async (phone,token) => await FindPhone(phone,
                    await Commands.ListDevices(Adb,token),false,true,false,token);
                EmbedSetup(secondScreen.Content, "SecondScreen");
            }
            SelectSetup(SetupTask.SecondScreen);
            await secondScreen.Activate();
        }

        void EmbedSetup(UserControl page, string name)
        {
            var actions = (Border)page.FindName("SessionActions");
            ((Grid)page.Content).Children.Remove(actions);
            actions.Background = null;
            actions.BorderThickness = actions.Padding = new Thickness(0);
            Get<ContentControl>(name + "Setup").Content = page;
            Get<ContentControl>(name + "Actions").Content = actions;
        }

        void InitializeTray()
        {
            try
            {
                tray = new TrayController(RestoreFromTray, () => { StopAllMirrors(); RestoreFromTray(); }, () => { exitRequested = true; window.Close(); },
                    pinned => { if (mirrors.Count == 1) PinMirror(mirrors.Values.First(), pinned); }, async () => { RestoreFromTray(); await OpenTransfer(); });
                tray.SetTransferAvailable(true);
            }
            catch (Exception e)
            {
                Get<CheckBox>("AutoTray").IsEnabled = false;
                Notice(Localization.Text("Не удалось создать значок трея. Окно настроек останется доступным на панели задач."));
                AddLog(e.Message);
            }
            restoreEvent = new EventWaitHandle(false, EventResetMode.AutoReset, restoreSignalName);
            restoreWait = ThreadPool.RegisterWaitForSingleObject(restoreEvent, (s, timedOut) =>
            {
                if (!closing && !window.Dispatcher.HasShutdownStarted)
                    window.Dispatcher.BeginInvoke(new Action(RestoreFromTray));
            }, null, Timeout.Infinite, false);
        }

        void HideToTray()
        {
            if (closing || tray == null) return;
            tray.SetRunning(mirrors.Count, camera != null);
            hiddenToTray = true;
            window.Hide();
            if (!trayHintShown) { trayHintShown = true; tray.ExplainHidden(); }
        }

        void RestoreFromTray()
        {
            if (closing) return;
            hiddenToTray = false;
            window.Show();
            if (window.WindowState == WindowState.Minimized) window.WindowState = lastWindowState;
            window.Activate();
        }

        void ApplyPin()
        {
            if (closing || applyingPreset) return;
            bool pinned = Get<CheckBox>("AlwaysOnTop").IsChecked == true;
            ApplyPin(SelectedMirror, pinned);
        }

        void PinMirror(MirrorSession session, bool pinned)
        {
            if (session == SelectedMirror && streamProfileIdentity == session.Identity)
            {
                var pin = Get<CheckBox>("AlwaysOnTop");
                if (pin.IsChecked != pinned) { pin.IsChecked = pinned; return; }
            }
            ApplyPin(session, pinned);
            if (LayoutKey(session) == null) return;
            var saved = StreamSettings.Profile(deviceStreamProfiles, session.Identity, session.Device.Wireless);
            var profile = new Dictionary<string, object>(saved ?? session.Settings);
            profile["AlwaysOnTop"] = session.Pinned;
            deviceStreamProfiles[StreamSettings.ProfileKey(session.Identity, session.Device.Wireless)] = profile;
            SaveGlobalSettings();
        }

        void ApplyPin(MirrorSession session, bool pinned)
        {
            try
            {
                if (session != null)
                {
                    if (!MirrorWindow.SetPinned(session.Process, pinned)) return;
                    session.Pinned = pinned;
                    session.Settings["AlwaysOnTop"] = pinned;
                    if (session.Toolbar != null) session.Toolbar.SetPinned(pinned);
                }
                if (tray != null && (session == SelectedMirror || mirrors.Count <= 1)) tray.SetPinned(pinned);
            }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception e) { Notice(Localization.Text("Не удалось изменить закрепление окна. Повторите переключение.")); AddLog(e.Message); }
        }

        async Task OpenTransfer()
        {
            if (closing || closingFeatures) return;
            ShowPage("Files");
            UpdateFilesPage();
            await Refresh();
        }

        void LoadTransferHistory()
        {
            if (retryingHistory) return;
            var list = Get<ListBox>("HistoryEntries");
            try
            {
                var entries = transferHistory == null ? new TransferHistoryEntry[0] : transferHistory.Load();
                list.ItemsSource = entries;
                list.SelectedIndex = entries.Length == 0 ? -1 : 0;
                Get<TextBlock>("HistoryStatus").Text = entries.Length == 0 ? Localization.Text("История пока пуста.") : "";
            }
            catch (Exception error)
            {
                Get<TextBlock>("HistoryStatus").Text = Localization.Text("Не удалось прочитать историю передач.");
                AddLog(error.Message);
            }
        }

        TransferHistoryEntry SelectedHistoryEntry { get { return Get<ListBox>("HistoryEntries").SelectedItem as TransferHistoryEntry; } }

        void UpdateHistoryActions()
        {
            var entry = SelectedHistoryEntry;
            Get<TextBlock>("HistoryLocation").Text = entry == null ? "" : entry.Location;
            Get<Button>("HistoryOpenFolder").IsEnabled = entry != null && !entry.ToPhone && entry.State == "completed";
            Get<Button>("HistoryRetry").IsEnabled = !retryingHistory && entry != null && entry.CanRetry;
        }

        void OpenHistoryFolder()
        {
            var entry = SelectedHistoryEntry;
            if (entry == null || entry.ToPhone || entry.State != "completed") return;
            try
            {
                string folder = Path.GetDirectoryName(entry.LocalPath);
                if (!Directory.Exists(folder)) throw new IOException(Localization.Text("Папка больше недоступна."));
                using (Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true })) { }
            }
            catch (Exception error) { Get<TextBlock>("HistoryStatus").Text = error.Message; }
        }

        async Task RetryHistoryTransfer()
        {
            var entry = SelectedHistoryEntry;
            if (closing || retryingHistory || entry == null || !entry.CanRetry) return;
            retryingHistory = true;
            UpdateHistoryActions();
            var status = Get<TextBlock>("HistoryStatus");
            status.Text = Localization.Text("Повторяем передачу…");
            string message;
            try
            {
                var token = profileLifetime.Token;
                var devices = await Commands.ListDevices(Adb, token);
                FileTransfer transfer = null;
                foreach (var device in devices.Where(item => item.Ready && item.Model == entry.DeviceName)
                    .OrderByDescending(item => item.Serial == entry.DeviceId))
                {
                    if (entry.DeviceIdentity == null && device.Serial != entry.DeviceId) continue;
                    var candidate = new FileTransfer(Adb, device, transferHistory);
                    if (entry.DeviceIdentity != null && await candidate.FolderKey(token) != entry.DeviceIdentity) continue;
                    transfer = candidate;
                    break;
                }
                if (transfer == null)
                    throw new IOException(Localization.Text("Подключите исходное устройство, чтобы повторить передачу."));
                transfer.Flow = new TransferFlow(folders.Bandwidth);
                transfer.KeepBoth = path => TransferFolderDialog.ConfirmKeepBoth(window, path);
                await transfer.Retry(entry, token);
                message = Localization.Text("Передача завершена.");
            }
            catch (OperationCanceledException) { message = Localization.Text("Передача отменена."); }
            catch (Exception error) { message = error.Message; }
            finally { retryingHistory = false; }
            if (closing) return;
            LoadTransferHistory();
            UpdateHistoryActions();
            status.Text = message;
        }

        void UpdateFilesPage()
        {
            if (closing || refreshing || Get<Grid>("FilesScreen").Visibility != Visibility.Visible) return;
            var device = Get<ComboBox>("Devices").SelectedItem as Device;
            var host = Get<ContentControl>("FilesHost");
            bool ready = device != null && device.Ready;
            bool transferring = transferPage != null && transferPage.IsTransferring;
            if (ready && !transferring && (transferPage == null || !device.SameConnection(transferDevice)))
            {
                if (transferPage != null) transferPage.Close();
                transferDevice = device;
                transferPage = new TransferPage(window, new FileTransfer(Adb, device, transferHistory), device.Label, sync: folders);
                ((Button)transferPage.Content.FindName("PhotoSettings")).Click += (s,e) => { SelectSetup(SetupTask.Android); Reveal("PhotosPanel"); };
                host.Content = transferPage.Content;
            }
            bool showFiles = ready || transferring;
            host.Visibility = showFiles ? Visibility.Visible : Visibility.Collapsed;
            Get<Border>("FilesEmpty").Visibility = showFiles ? Visibility.Collapsed : Visibility.Visible;
        }

        void RenderAndroidShareSetup(List<Device> devices)
        {
            if (closing || enablingAndroidShare) return;
            var selector = Get<ComboBox>("AndroidShareDevices");
            var previous = selector.ItemsSource as List<Device>;
            if (previous != null && previous.Select(device => device.Serial).SequenceEqual(devices.Select(device => device.Serial))) return;
            var selected = selector.SelectedItem as Device;
            selector.ItemsSource = devices;
            selector.SelectedItem = devices.Count == 1 ? devices[0] : devices.FirstOrDefault(device => device.SameConnection(selected));
            selector.Visibility = devices.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            Get<TextBlock>("AndroidShareDevice").Text = devices.Count == 1 ? devices[0].Label : Localization.Text("Выберите устройство.");
            Get<TextBlock>("AndroidShareStatus").Visibility = Visibility.Collapsed;
            Get<Border>("AndroidShareSetup").Visibility = devices.Count != 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateAndroidShareButton();
        }

        void UpdateAndroidShareButton()
        {
            Get<Button>("EnableAndroidShare").IsEnabled = !enablingAndroidShare && Get<ComboBox>("AndroidShareDevices").SelectedItem is Device;
        }

        async Task EnableAndroidSharing()
        {
            var receiver = androidShares;
            var selector = Get<ComboBox>("AndroidShareDevices");
            var device = selector.SelectedItem as Device;
            if (closing || enablingAndroidShare || receiver == null || device == null) return;
            var status = Get<TextBlock>("AndroidShareStatus");
            status.Text = Localization.Text("Проверяем компонент на Android…");
            status.Visibility = Visibility.Visible;
            enablingAndroidShare = true;
            selector.IsEnabled = false;
            UpdateAndroidShareButton();
            try
            {
                await AndroidMonitorClient.EnsureInstalled(Adb, device.Serial, Path.Combine(runtime, "Karina.apk"), () =>
                    status.Text = Localization.Text("Устанавливаем Karina. Если Android запросит подтверждение, примите его на телефоне."));
            }
            catch (Exception error)
            {
                status.Text = error.Message;
                AddLog(Localization.Text("Настройка отправки с Android: ") + error.Message);
                return;
            }
            finally
            {
                enablingAndroidShare = false;
                selector.IsEnabled = true;
                UpdateAndroidShareButton();
            }
            if (closing || androidShares != receiver) return;
            receiver.SetupCompleted(device.Serial);
            var remaining = ((List<Device>)selector.ItemsSource).Where(other => !other.SameConnection(device)).ToList();
            RenderAndroidShareSetup(remaining);
            Notice(Localization.Text("Готово. На «") + device.Model + Localization.Text("» выберите файл и нажмите «Поделиться → Karina»."));
        }

        void AndroidFilesReceived(List<string> paths)
        {
            if (Get<Grid>("HistoryScreen").Visibility == Visibility.Visible) LoadTransferHistory();
            string folder = Path.GetDirectoryName(paths[0]);
            string message = paths.Count == 1 ? Localization.Text("Сохранено: ") + Path.GetFileName(paths[0]) : Localization.Text("Сохранено файлов: ") + paths.Count;
            AddLog(Localization.Text("Получено из Android. ") + message + " · " + folder);
            if (tray == null) { Notice(message + " · " + folder); return; }
            tray.ReceivedFilesNotice(message + Localization.Text("\nНажмите, чтобы открыть папку."), () =>
            {
                try { Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true }); }
                catch (Exception error) { RestoreFromTray(); Notice(error.Message); }
            });
        }

        void SetMode(bool wireless)
        {
            bool changed = wifi != wireless;
            wifi = wireless;
            UpdateFrameRateSummary();
            if (changed) Get<ComboBox>("Devices").ItemsSource = null;
            Get<StackPanel>("WifiPanel").Visibility = wifi ? Visibility.Visible : Visibility.Collapsed;
            Get<Button>("UsbButton").Tag = wifi ? null : "Selected";
            Get<Button>("WifiButton").Tag = wifi ? "Selected" : null;
            Get<TextBlock>("ConnectionHint").Text = wifi
                ? Localization.Text("Подключите телефон и ПК к одной сети. На Android 11+ включите беспроводную отладку и выберите QR-код или код сопряжения.")
                : Localization.Text("Включите USB-отладку и подключите телефон кабелем с передачей данных.");
            UpdateDeviceSelection();
            UpdateButtons();
        }

        void UpdateDeviceSelection()
        {
            var selector = Get<ComboBox>("Devices");
            var device = selector.SelectedItem as Device;
            SelectStreamProfile(device);
            bool ready = device != null && device.Ready;
            if (transferPage != null && (!ready || !device.SameConnection(transferDevice))) transferPage.ClearClips();
            if (device != null && !device.Wireless) preferredUsbSerial = device.Serial;
            Get<TextBlock>("ConnectionHint").Visibility = device == null ? Visibility.Visible : Visibility.Collapsed;
            Get<TextBlock>("DeviceHint").Visibility = ready ? Visibility.Collapsed : Visibility.Visible;
            Get<TextBlock>("DeviceHint").Text = device == null
                ? (wifi ? Localization.Text("Выберите способ подключения по Wi-Fi.") : Localization.Text("Ожидаем телефон по USB."))
                : device.State == "unauthorized" ? Localization.Text("Разблокируйте телефон и подтвердите «Разрешить отладку».")
                : !device.Ready ? Localization.Text("Устройство недоступно. Переподключите его и проверьте разрешение отладки.")
                : Localization.Text("Готов к трансляции");
            selector.ToolTip = device == null ? null : device.Serial;
            if (!Running && !starting) Badge(ready ? Localization.Text("●  Устройство готово") : Localization.Text("●  Ожидание"), ready);
            RenderStreamFps();
        }

        int SelectedFrameRate()
        {
            var item = Get<ComboBox>("FrameRate").SelectedItem as ComboBoxItem;
            if (item == null) throw new InvalidOperationException(Localization.Text("Выберите частоту кадров."));
            return Convert.ToInt32(item.Tag, System.Globalization.CultureInfo.InvariantCulture);
        }

        void UpdateFrameRateSummary()
        {
            int fps = SelectedFrameRate();
            int quality = Get<ComboBox>("Quality").SelectedIndex;
            if (quality < 0) return;
            bool boost = Get<CheckBox>("HighFpsBitrate").IsChecked == true;
            bool wireless = streamProfileDevice != null ? streamProfileDevice.Wireless : wifi;
            int rate = Get<CheckBox>("ManualRate").IsChecked == true ? (int)Get<Slider>("ManualMbps").Value :
                Protocol.TargetMbps(quality, fps, wireless, boost);
            RenderQuality(rate);
            string hint = Localization.Text("Стартовый битрейт · ") + rate + Localization.Text(" Мбит/с");
            Get<TextBlock>("InitialRate").Text = Get<TextBlock>("QuickRate").Text = hint;
            Get<TextBlock>("ProfileFps").Text = fps == 0 ? Localization.Text("Без лимита") : fps + " FPS";
            System.Windows.Automation.AutomationProperties.SetHelpText(Get<Expander>("VideoPanel"),
                ((ComboBoxItem)Get<ComboBox>("Quality").SelectedItem).Content + " / " + Get<TextBlock>("ProfileFps").Text);
            System.Windows.Automation.AutomationProperties.SetHelpText(Get<Expander>("BitratePanel"), rate + Localization.Text(" Мбит/с"));
            Get<TextBlock>("FpsHint").Text = fps == 0 ? Localization.Text("Реальная частота зависит от контента и захвата телефона.") : Localization.Text("До ") + fps + Localization.Text(" FPS, если экран и захват телефона поддерживают эту частоту.");
        }

        void RenderStreamFps()
        {
            var session = SelectedMirror;
            Get<Grid>("ProfileActualRow").Visibility = session != null ? Visibility.Visible : Visibility.Collapsed;
            string measured = session != null && session.ActualFps.HasValue ? session.ActualFps.Value + " FPS" : "—";
            Get<TextBlock>("ProfileActualFps").Text = measured;
            if (session != null && !session.Started)
            {
                Get<TextBlock>("SessionHint").Text = session.Device.Model + Localization.Text(" · Ждём первый кадр…");
                return;
            }
            if (session == null)
            {
                if (Running) Get<TextBlock>("SessionHint").Text = Localization.Text("Выберите другой телефон, чтобы запустить ещё одну трансляцию.");
                return;
            }
            var limit = session.FpsLimit == 0 ? Localization.Text("Без лимита") : session.FpsLimit + " FPS";
            Get<TextBlock>("SessionHint").Text = session.Device.Model + " · " + (session.FpsLimit == 0 ? limit : Localization.Text("Лимит ") + limit)
                + Localization.Text(" · Фактически ") + measured + Localization.Text(" · Alt+F — полный экран · Alt+K — языки клавиатуры");
        }

        void RenderDeviceProfile(Device device, DeviceCapabilities info)
        {
            bool ready = device != null && device.Ready;
            Get<TextBlock>("DeviceModel").Text = ready ? (info != null && !string.IsNullOrEmpty(info.Model) ? info.Model : device.Model) : Localization.Text("Телефон не выбран");
            Get<TextBlock>("DeviceDetails").Text = ready ? (info != null && !string.IsNullOrEmpty(info.Manufacturer) ? info.Manufacturer + " · " : "") + (device.Wireless ? "Wi-Fi" : "USB") : Localization.Text("Подключите совместимое Android-устройство");
            Get<TextBlock>("DeviceResolution").Text = ready && info != null ? info.ResolutionLabel : "—";
            Get<TextBlock>("DeviceRefresh").Text = ready && info != null ? info.RefreshLabel : "—";
            Get<TextBlock>("DeviceAndroid").Text = ready && info != null && !string.IsNullOrEmpty(info.AndroidVersion) ? "Android " + info.AndroidVersion : "—";
        }

        async Task UpdateDeviceProfile()
        {
            if (closing) return;
            var device = Get<ComboBox>("Devices").SelectedItem as Device;
            if (device == null || !device.Ready) { if (!refreshing) RenderDeviceProfile(null, null); return; }
            DeviceCapabilities cached;
            if (capabilities.TryGetValue(device.Serial, out cached)) { RenderDeviceProfile(device, cached); return; }
            RenderDeviceProfile(device, null);
            if (!pendingProfiles.Add(device.Serial)) return;
            try
            {
                var info = await DeviceCapabilities.Read(Adb, device.Serial, profileLifetime.Token);
                if (closing) return;
                capabilities[device.Serial] = info;
                var current = Get<ComboBox>("Devices").SelectedItem as Device;
                if (current != null && current.Serial == device.Serial && current.Ready) RenderDeviceProfile(current, info);
            }
            catch (OperationCanceledException) { }
            finally { pendingProfiles.Remove(device.Serial); }
        }

        async Task Refresh(string preferredSerial = null)
        {
            if (refreshing || networkBusy || starting || closing || Running && hiddenToTray && !NeedsConnectionPoll || !File.Exists(Adb)) return;
            refreshing = true;
            Get<Button>("RefreshButton").IsEnabled = false;
            try
            {
                var all = await Commands.ListDevices(Adb, profileLifetime.Token);
                if (closing || networkBusy || starting) return;
                SelectDevices(all, preferredSerial);
                BeginPhoneScan(all);
            }
            catch (OperationCanceledException) { }
            catch (Exception e)
            {
                usbMigrationDevice = null;
                Get<ComboBox>("Devices").ItemsSource = null;
                Get<TextBlock>("DeviceHint").Text = Localization.Text("Не удалось получить список устройств. Нажмите «Обновить».");
                AddLog(e.Message);
            }
            finally { refreshing = false; Get<Button>("RefreshButton").IsEnabled = true; UpdateButtons(); }
            await UpdateDeviceProfile();
        }

        void SelectDevices(List<Device> all, string preferredSerial)
        {
            var selector = Get<ComboBox>("Devices");
            var previous = selector.SelectedItem as Device;
            var preferredUsb = all.FirstOrDefault(d => !d.Wireless && d.Serial == preferredUsbSerial);
            var usbReady = all.Where(d => !d.Wireless && d.Ready).ToList();
            usbMigrationDevice = preferredUsb != null
                ? (preferredUsb.Ready ? preferredUsb : null)
                : (usbReady.Count == 1 ? usbReady[0] : null);
            var devices = all.Where(d => d.Wireless == wifi).ToList();
            var serial = preferredSerial ?? (previous != null ? previous.Serial : wifi ? null : preferredUsbSerial);
            var displayed = selector.ItemsSource as List<Device>;
            if (displayed != null && displayed.Count == devices.Count &&
                displayed.Zip(devices, (old, next) => old.SameConnection(next) && old.Model == next.Model && old.State == next.State).All(same => same))
                devices = displayed;
            replacingDevices = true;
            try
            {
                if (devices != displayed) selector.ItemsSource = devices;
                selector.SelectedItem = devices.FirstOrDefault(d => d.Serial == serial)
                    ?? devices.FirstOrDefault(d => d.Ready) ?? devices.FirstOrDefault();
            }
            finally { replacingDevices = false; }
            UpdateDeviceSelection();
        }

        async Task Network(bool pairing)
        {
            if (networkBusy || starting || closing) return;
            string connectedSerial = null;
            try
            {
                string address = Get<TextBox>(pairing ? "PairAddress" : "ConnectAddress").Text;
                if (string.IsNullOrWhiteSpace(address)) throw new ArgumentException(pairing ? Localization.Text("На телефоне откройте «Беспроводная отладка → Подключить устройство с помощью кода сопряжения». Введите IP:порт из открывшегося окна.") : Localization.Text("Введите IP:порт с главной страницы «Беспроводная отладка» на телефоне. Код для этого шага не нужен."));
                string endpoint = Protocol.Endpoint(address);
                if (pairing && string.IsNullOrWhiteSpace(Get<PasswordBox>("PairCode").Password)) throw new ArgumentException(Localization.Text("Шестизначный код появится на телефоне: «Беспроводная отладка → Подключить устройство с помощью кода сопряжения». Оставьте это окно открытым и введите код в Karina."));
                string code = pairing ? Protocol.PairingCode(Get<PasswordBox>("PairCode").Password) : null;
                networkBusy = true; UpdateButtons(); Notice(pairing ? Localization.Text("Ожидаем сопряжение с телефоном…") : Localization.Text("Подключаемся к телефону по Wi-Fi…"));
                var wireless = new WirelessPairing(Adb, AddLog, 20000);
                var connection = pairing
                    ? await wireless.PairByCode(endpoint, code, Get<TextBox>("ConnectAddress").Text, profileLifetime.Token, Notice)
                    : await wireless.ConnectByAddress(endpoint, profileLifetime.Token);
                if (closing) return;
                string message;
                if (connection.Connected)
                {
                    connectedSerial = connection.Serial ?? connection.Address;
                    Get<TextBox>("ConnectAddress").Text = connection.Address ?? "";
                    message = Localization.Text("Телефон подключён. Можно начать трансляцию.");
                }
                else
                {
                    Get<Expander>("ManualWifi").IsExpanded = true;
                    message = Localization.Text("Сопряжение сохранено. Введите IP:порт с главной страницы беспроводной отладки — порт отличается от окна с кодом.");
                }
                Notice(message);
                AddLog(message);
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { Notice(e.Message); AddLog(e.Message); }
            finally { Get<PasswordBox>("PairCode").Clear(); networkBusy = false; UpdateButtons(); }
            await Refresh(connectedSerial);
        }

        async Task ConnectWithQr()
        {
            if (networkBusy || starting || closing) return;
            string connectedSerial = null;
            networkBusy = true; UpdateButtons();
            try
            {
                var dialog = new QrPairingDialog(window, new WirelessPairing(Adb, AddLog));
                var paired = dialog.Show();
                if (closing || paired == null) return;
                if (paired.Connected)
                {
                    connectedSerial = paired.Serial ?? paired.Address;
                    Get<TextBox>("ConnectAddress").Text = paired.Address ?? "";
                    Notice(Localization.Text("Телефон подключён. Можно начать трансляцию."));
                    AddLog(Localization.Text("Сопряжение и подключение по QR-коду выполнены."));
                }
                else
                {
                    Get<Expander>("ManualWifi").IsExpanded = true;
                    Notice(Localization.Text("Сопряжение по QR-коду выполнено. Введите IP:порт с главной страницы беспроводной отладки в поле подключения. Повторный код не нужен."));
                }
            }
            catch (Exception e) { Notice(Localization.Text("Не удалось открыть подключение по QR-коду. Используйте ручное сопряжение.")); AddLog(e.GetType().Name); }
            finally { networkBusy = false; UpdateButtons(); }
            await Refresh(connectedSerial);
        }

        async Task UsbToWifi()
        {
            if (networkBusy || Running || starting || closing) return;
            var device = usbMigrationDevice;
            if (device == null) { Notice(Localization.Text("На вкладке USB выберите нужный телефон, разрешите отладку и вернитесь на вкладку Wi-Fi.")); return; }
            string connectedSerial = null;
            networkBusy = true; UpdateButtons();
            try
            {
                Notice(Localization.Text("Определяем Wi-Fi-адрес телефона…"));
                var address = await Commands.Run(Adb, 8000, "-s", device.Serial, "shell", "ip -o -4 addr show");
                if (address.ExitCode != 0) throw new InvalidOperationException(Localization.Text("Не удалось прочитать адрес Wi-Fi. Используйте QR-код или код сопряжения."));
                string endpoint = WirelessPairing.WifiAddress(address.Output);
                var enabled = await Commands.Run(Adb, 10000, "-s", device.Serial, "tcpip", "5555");
                if (enabled.ExitCode != 0) throw new InvalidOperationException(Localization.Text("Телефон не разрешил ADB по Wi-Fi. Используйте беспроводную отладку в настройках Android."));
                bool connected = false;
                for (int i = 0; i < 5 && !connected; i++)
                {
                    await Task.Delay(1000, profileLifetime.Token);
                    try { connected = await new WirelessPairing(Adb).Connect(endpoint, profileLifetime.Token); }
                    catch (TimeoutException) { }
                }
                if (!connected) throw new InvalidOperationException(Localization.Text("Телефон включил порт 5555, но не отвечает. Проверьте общую сеть и изоляцию Wi-Fi. USB пока оставьте подключённым."));
                connectedSerial = endpoint;
                Get<TextBox>("ConnectAddress").Text = endpoint;
                Get<ComboBox>("Devices").SelectedItem = null;
                SetMode(true);
                Notice(Localization.Text("Wi-Fi подключён. USB можно отключить. ADB на порту 5555 включён до перезагрузки телефона; используйте доверенную сеть."));
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { Notice(error.Message); }
            finally { networkBusy = false; UpdateButtons(); }
            await Refresh(connectedSerial);
        }

        Task Start() { return StartMirror(false); }
        Task Resume() { return StartMirror(true); }

        void ShowRecordings()
        {
            if (closing) return;
            if (recordingLibrary == null)
                recordingLibrary = new RecordingLibrary(Path.Combine(runtime, "ffmpeg.exe"), MirrorRecording.Folder);
            Get<ContentControl>("RecordingsScreen").Content = recordingLibrary.Content;
            ShowPage("Recordings");
            if (!window.IsVisible || window.WindowState == WindowState.Minimized) RestoreFromTray();
            else window.Activate();
        }

        void AttachMirrorToolbar(IntPtr handle, MirrorSession session)
        {
            try
            {
                session.Toolbar = new MirrorToolbar(window, handle, pinned => PinMirror(session, pinned),
                    () => StopMirror(session), token => CaptureMirrorScreen(session.Device, token),
                    token => EditMirrorScreenshot(session, token), ShowRecordings, AddLog, session.Recording, (bool)session.Settings["Control"],
                    () => OpenQuickSettings(session));
                session.Toolbar.Configure(ToolbarCorner, HiddenCommands, Get<CheckBox>("BarCollapsed").IsChecked == true);
                ApplyPin(session, session.Pinned);
                session.Toolbar.SetFps(session.ActualFps);
            }
            catch (Exception error)
            {
                AddLog(Localization.Text("Не удалось открыть панель трансляции. ") + error.Message);
                if (session.Toolbar != null) { session.Toolbar.Dispose(); session.Toolbar = null; }
            }
        }

        async Task<string> EditMirrorScreenshot(MirrorSession session, CancellationToken token)
        {
            var transfer = new FileTransfer(Adb, session.Device.Serial);
            string path = await transfer.Screenshot(Path.GetTempPath(), token);
            try
            {
                token.ThrowIfCancellationRequested();
                if (session.Recording != null && session.Recording.PrivacyActive) return "";
                using (var file = File.OpenRead(path))
                {
                    var image = System.Windows.Media.Imaging.BitmapDecoder.Create(file,
                        System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat,
                        System.Windows.Media.Imaging.BitmapCacheOption.OnLoad).Frames[0];
                    new ScreenshotEditor(window, image, session.Process.MainWindowHandle).Show();
                }
                return "";
            }
            finally { try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        }

        async Task<string> CaptureMirrorScreen(Device device, CancellationToken token)
        {
            var transfer = new FileTransfer(Adb, device.Serial);
            string path = await transfer.Screenshot(FileTransfer.ReceiveFolder(), token);
            try
            {
                await ClipboardTransfer.CopyFile(path, token);
                return Localization.Text("Снимок сохранён и скопирован в буфер.");
            }
            catch (IOException error)
            {
                AddLog(error.Message);
                return Localization.Text("Снимок сохранён. Буфер Windows занят.");
            }
        }

        async Task StartMirror(bool resume, Stopwatch startup = null)
        {
            if (closing || starting || networkBusy || testCancellation != null) return;
            var interrupted = resume ? InterruptedMirror : null;
            var device = resume ? (interrupted == null ? null : interrupted.Device) : Get<ComboBox>("Devices").SelectedItem as Device;
            if (device == null || !device.Ready || mirrors.ContainsKey(device.Serial) || !resume && device.Wireless != wifi) return;
            startup = startup ?? Stopwatch.StartNew();
            AddLog(device.Model + Localization.Text(" · Запрошена трансляция"));
            SelectSetup(SetupTask.Android);
            if (resume) manualResume = CancellationTokenSource.CreateLinkedTokenSource(profileLifetime.Token);
            var token = resume ? manualResume.Token : profileLifetime.Token;
            starting = true; UpdateButtons(); Badge(Localization.Text("●  Запуск…"));
            try
            {
                if (resume)
                {
                    var devices = await Commands.ListDevices(Adb, token);
                    if (closing) return;
                    var available = await FindReturningPhone(interrupted, devices, token);
                    token.ThrowIfCancellationRequested();
                    if (available == null)
                    {
                        Badge(Localization.Text("●  Ожидание"));
                        Notice(Localization.Text("Подключите ") + device.Model + Localization.Text(" снова по ") + (device.Wireless ? "Wi-Fi" : "USB") + Localization.Text(" и нажмите «Возобновить»."));
                        return;
                    }
                    device = available;
                    SetMode(device.Wireless);
                    SelectDevices(devices, device.Serial);
                    Get<TextBlock>("Notice").Visibility = Visibility.Collapsed;
                }
                var lookup = streamProfileLookup;
                string identity = lookup == null ? null : await lookup;
                token.ThrowIfCancellationRequested();
                if (closing || identity == null || !device.SameConnection(streamProfileDevice)) return;
                if (mirrors.Values.Any(current => current.Identity == identity))
                {
                    Notice(Localization.Text("Этот телефон уже транслируется через другое подключение."));
                    return;
                }
                foreach (var old in interruptedMirrors.Where(item => item.Identity == identity && item.Reconnect != null).ToArray())
                    old.Reconnect.Cancel();
                if (resume)
                {
                    if (identity != interrupted.Identity)
                    {
                        Notice(Localization.Text("Подключён другой телефон. Выберите его и нажмите «Начать трансляцию»."));
                        return;
                    }
                    if (device.Wireless == interrupted.Device.Wireless)
                    {
                        ApplyStreamSettings(interrupted.Settings);
                        SaveStreamSettings();
                    }
                }
                bool audio = Get<CheckBox>("Audio").IsChecked == true;
                if (audio)
                {
                    int level = await AudioApiLevel(device, identity, 8000, token);
                    if (level <= 0) throw new Exception(Localization.Text("Не удалось определить версию Android. Проверьте разрешение отладки и повторите подключение."));
                    if (level < 30) { audio = false; Notice(Localization.Text("На этом телефоне Android ниже 11: будет передаваться экран без звука.")); }
                    else if (level == 30) Notice(Localization.Text("Android 11: оставьте телефон разблокированным при запуске, чтобы включилась передача звука."));
                }
                if (closing) return;
                int fps = SelectedFrameRate();
                var settings = CaptureStreamSettings();
                Get<CheckBox>("BypassPicture").IsChecked = false;
                Get<TextBlock>("PictureHint").Text = "";
                var encoder = VideoEncoder.FromSettings(settings);
                if (await LaunchMirror(device, identity, settings, fps, audio, encoder, startup, 0, token) && !closing)
                {
                    string message = Localization.Text("Не удалось запустить выбранный видеорежим. Повторяем с H.264 и автоматическим декодированием.");
                    AddLog(message);
                    Notice(message);
                    Get<TextBlock>("VideoEncoderHint").Text = message;
                    await LaunchMirror(device, identity, FallbackVideo(settings), fps, audio, null, startup, 0, token);
                }
                if (resume && !closing && mirrors.ContainsKey(device.Serial) && mirrors[device.Serial].Started)
                    ReportRecovery(interrupted, mirrors[device.Serial]);
            }
            catch (OperationCanceledException)
            {
                if (!closing && resume) { Notice(Localization.Text("Подключение отменено.")); UpdateStreamBadge(); }
            }
            catch (Exception e)
            {
                AddLog(e.Message); Notice(e.Message);
                if (!Running) Badge(Localization.Text("●  Ошибка запуска"));
            }
            finally
            {
                if (resume) { manualResume.Dispose(); manualResume = null; }
                starting = false;
                if (Running) UpdateStreamBadge();
                UpdateButtons();
            }
        }

        async Task<int> AudioApiLevel(Device device, string identity, int timeout, CancellationToken token)
        {
            DeviceCapabilities cached;
            if (capabilities.TryGetValue(device.Serial, out cached) && cached.ApiLevel > 0 &&
                connected.Any(pair => pair.Value == identity && pair.Key.SameConnection(device))) return cached.ApiLevel;
            var sdk = await Commands.RunCancellable(Adb, timeout, token, "-s", device.Serial, "shell", "getprop", "ro.build.version.sdk");
            int level;
            return sdk.ExitCode == 0 && int.TryParse(sdk.Output.Trim(), out level) ? level : 0;
        }

        async Task<bool> LaunchMirror(Device device, string identity, Dictionary<string, object> settings, int fps, bool audio, VideoEncoder encoder,
            Stopwatch startup, int retries, CancellationToken reconnectToken)
        {
            MirrorSession session = null;
            bool launched = false;
            try
            {
                reconnectToken.ThrowIfCancellationRequested();
                if (closing || exitRequested || closingFeatures || mirrors.ContainsKey(device.Serial) ||
                    mirrors.Values.Any(m => m.Identity == identity)) return false;
                var args = VideoArguments(device, settings, fps, audio, encoder, false);
                for (int i = 0; i < args.Length; i++)
                    if (args[i].StartsWith("--window-title=", StringComparison.Ordinal))
                        args[i] = "--window-title=Karina — " + device.Model + " · " + device.Serial;
                var process = new Process { StartInfo = Commands.StartInfo(Path.Combine(runtime, "scrcpy.exe"), args), EnableRaisingEvents = true };
                session = new MirrorSession(device, identity, process, settings, fps, encoder != null);
                session.Startup = startup;
                AddLog(device.Model + (device.Wireless ? " · Wi-Fi" : " · USB") + Localization.Text(" · Подключение готово, мс: ") + startup.ElapsedMilliseconds);
                session.Picture = ConfigureVideo(process.StartInfo, settings);
                session.AudioEnabled = audio;
                session.ShortRetries = retries;
                if (audio && (bool)settings["AdaptiveAudio"])
                    process.StartInfo.EnvironmentVariables["KARINA_ADAPTIVE_AUDIO"] = device.Wireless ? "wifi" : "usb";
                else process.StartInfo.EnvironmentVariables.Remove("KARINA_ADAPTIVE_AUDIO");
                if (audio && device.Wireless) process.StartInfo.EnvironmentVariables["KARINA_WIFI_AUDIO"] = "1";
                else process.StartInfo.EnvironmentVariables.Remove("KARINA_WIFI_AUDIO");
                if (audio && (bool)settings["StableAudio"]) process.StartInfo.EnvironmentVariables["KARINA_STABLE_AUDIO"] = "1";
                else process.StartInfo.EnvironmentVariables.Remove("KARINA_STABLE_AUDIO");
                process.StartInfo.EnvironmentVariables["ADB"] = Adb;
                process.StartInfo.EnvironmentVariables["SCRCPY_ICON_DIR"] = runtime;
                if (Running)
                {
                    var area = SystemParameters.WorkArea;
                    int offset = 45 + mirrors.Count % 6 * 35;
                    process.StartInfo.Arguments += string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        " --window-x={0} --window-y={1}", (int)area.Left + offset, (int)area.Top + offset);
                }
                try
                {
                    session.Recording = new MirrorRecording(process.StartInfo);
                }
                catch (Exception error) { AddLog(error.Message); }
                var owned = session;
                process.OutputDataReceived += (s, e) => OnOutput(owned, e);
                process.ErrorDataReceived += (s, e) => OnOutput(owned, e);
                process.Exited += (s, e) =>
                {
                    if (!closing && !window.Dispatcher.HasShutdownStarted)
                        window.Dispatcher.BeginInvoke(new Action(() => Ended(owned)));
                };
                AddLog(Localization.Text("Запуск трансляции: ") + device.Label + (fps == 0 ? Localization.Text(", FPS устройства без ограничения Karina.") : Localization.Text(", до ") + fps + " FPS."));
                process.Start();
                launched = true;
                mirrors.Add(device.Serial, session);
                folders.Bandwidth.SetStreaming(mirrors.Values.Any(m => m.Device.Wireless));
                int quality = (int)settings["Quality"];
                int edge = Protocol.MaxEdge(quality);
                session.Stats = diagnostics.Start(session.Name,
                    (encoder == null ? "H.264" : encoder.CodecLabel) +
                    (edge == 0 ? Localization.Text(" · Родное разрешение") : Localization.Text(" · До ") + edge + " px"), fps, true);
                session.Stats.TargetMbps = VideoTarget(settings, fps, device.Wireless);
                session.Stats.LowLatency = (bool)settings["LowLatency"];
                session.Stats.PlayerId = process.Id;
                UpdateActiveMirrors(session);
                process.BeginOutputReadLine(); process.BeginErrorReadLine();
                UpdateButtons();
                Get<TextBlock>("SessionHint").Text = device.Model + Localization.Text(" · Ждём первый кадр…");
                while (session.Stats.Age.Elapsed.TotalSeconds < 15)
                {
                    reconnectToken.ThrowIfCancellationRequested();
                    if (closing || !Owns(session) || session.StopRequested) return session.EncoderStartupFailed;
                    if (process.HasExited)
                    {
                        Ended(session);
                        return session.EncoderStartupFailed;
                    }
                    if (session.Handle == IntPtr.Zero)
                    {
                        process.Refresh();
                        IntPtr handle = process.MainWindowHandle;
                        if (handle != IntPtr.Zero)
                        {
                            session.WindowMs = startup.ElapsedMilliseconds;
                            AddLog(device.Model + Localization.Text(" · Окно обнаружено, мс: ") + session.WindowMs);
                            session.Handle = handle;
                        }
                    }
                    if (session.Handle != IntPtr.Zero && session.FirstFrameMs >= 0)
                    {
                        IntPtr handle = session.Handle;
                        AttachLiveWindow(session, handle);
                        AttachMirrorToolbar(handle, session);
                        session.Started = true;
                        interruptedMirrors.RemoveAll(item => item.Identity == session.Identity);
                        UpdateStreamBadge();
                        RenderStreamFps();
                        if (Get<CheckBox>("AutoTray").IsChecked == true) HideToTray();
                        return false;
                    }
                    if (session.FirstFrameMs >= 0) await Task.Delay(40, reconnectToken);
                    else await Task.WhenAny(session.FirstFrame.Task, Task.Delay(150, reconnectToken));
                }
                if (session.FirstFrameMs < 0)
                    throw new TimeoutException(Localization.Text("Нет первого кадра. Разблокируйте телефон и повторите запуск с H.264."));
                throw new TimeoutException(Localization.Text("Окно трансляции не появилось. Проверьте телефон и журнал подключения."));
            }
            catch
            {
                if (session != null && Owns(session) && !session.StopRequested) StopMirror(session, false, false);
                else if (session != null && !launched) session.Dispose();
                throw;
            }
        }

        bool Owns(MirrorSession session)
        {
            MirrorSession owned;
            return mirrors.TryGetValue(session.Device.Serial, out owned) && owned == session;
        }

        void UpdateWifiPriority()
        {
            var bandwidth = folders.Bandwidth;
            long now = Stopwatch.GetTimestamp();
            int cap = 4;
            foreach (var m in mirrors.Values)
                if (m.Device.Wireless && m.Stats != null) cap = Math.Min(cap, m.Stats.Priority.Limit(now));
            bandwidth.SetWifiCap(cap);
            foreach (var m in mirrors.Values)
                if (m.Device.Wireless && m.Stats != null) m.Stats.FileLimit = bandwidth.Adaptive ? (int?)bandwidth.Limit(true) : null;
        }

        void OnOutput(MirrorSession session, DataReceivedEventArgs e)
        {
            if (string.IsNullOrEmpty(e.Data) || closing) return;
            long receivedMs = session.Startup.ElapsedMilliseconds;
            window.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (closing || !Owns(session)) return;
                if (e.Data.EndsWith("KARINA_FIRST_FRAME", StringComparison.Ordinal))
                {
                    if (session.FirstFrameMs < 0)
                    {
                        session.FirstFrameMs = receivedMs;
                        AddLog(session.Device.Model + Localization.Text(" · Первый вывод кадра, мс: ") + receivedMs);
                        session.FirstFrame.TrySetResult(true);
                    }
                    return;
                }
                if (e.Data.EndsWith("KARINA_LAYOUT_OK", StringComparison.Ordinal) ||
                    e.Data.EndsWith("KARINA_LAYOUT_UNAVAILABLE", StringComparison.Ordinal))
                {
                    if (!(bool)session.Settings["SyncKeyboard"]) return;
                    bool matched = e.Data.EndsWith("KARINA_LAYOUT_OK", StringComparison.Ordinal);
                    if (!matched && session.LayoutMatched != false)
                        AddLog(session.Device.Model + " · " + Localization.Text("Не удалось подобрать раскладку. Откройте настройки клавиатуры scrcpy на телефоне через Alt+K или переключите язык вручную через Ctrl+Пробел."));
                    session.LayoutMatched = matched;
                    if (SelectedMirror == session) RenderKeyboardHint();
                    return;
                }
                if (e.Data.Contains("KARINA_RATE_APPLIED "))
                {
                    int applied;
                    if (int.TryParse(e.Data.Trim().Split(' ').Last(), out applied) &&
                        session.RequestedRate > 0 && applied == session.RequestedRate * 1000000)
                    {
                        session.Stats.ManualRateApplied();
                        RateFeedback(session, Localization.Text("Битрейт обновлён"));
                    }
                    return;
                }
                if (e.Data.Contains("KARINA_RATE_QUEUE_FULL"))
                {
                    RateFeedback(session, Localization.Text("Нет подтверждения от телефона. Настройки применятся при следующем запуске."));
                    return;
                }
                if (session.Stats.ReadMirrorTelemetry(e.Data, session.Device.Wireless))
                {
                    if (session.Device.Wireless && e.Data.Contains("KARINA_RATE ")) UpdateWifiPriority();
                    if (e.Data.Contains("KARINA_AUDIO ") || e.Data.Contains("KARINA_UNDERRUN "))
                    {
                        if (session.Stats.AudioMode == session.RequestedAudioMode) session.RequestedAudioMode = null;
                        if (SelectedMirror == session) RenderAudioStatus(session);
                    }
                    if (session.Stats.FilterUnavailable && SelectedMirror == session)
                        Get<TextBlock>("PictureHint").Text = Localization.Text("Фильтры недоступны на этом устройстве. Показан оригинал.");
                    return;
                }
                if (session.Stats.FixedRateOnly && e.Data.Contains("KARINA_RATE_UNSUPPORTED"))
                {
                    RateFeedback(session, null);
                    AddLog(session.Device.Model + Localization.Text(" · Кодировщик отклонил смену битрейта"));
                    UpdateButtons();
                    return;
                }
                var fps = ScrcpyFps.Match(e.Data.Trim());
                if (!fps.Success) AddLog(mirrors.Count > 1 ? session.Device.Model + " · " + e.Data : e.Data);
                string recordingFeedback;
                string previousRecording = session.Recording == null ? null : session.Recording.LastPath;
                if (session.Recording != null && session.Recording.HandleOutput(e.Data.Trim(), out recordingFeedback))
                {
                    if (session.Toolbar != null) session.Toolbar.SetRecordingState(recordingFeedback);
                    if (recordingLibrary != null && previousRecording != session.Recording.LastPath) recordingLibrary.Reload();
                    return;
                }
                int measured;
                if (fps.Success && int.TryParse(fps.Groups[1].Value, out measured))
                {
                    int skipped;
                    int.TryParse(fps.Groups[2].Value, out skipped);
                    session.Stats.Report(measured, skipped);
                    session.ActualFps = measured;
                    if (session.Toolbar != null) session.Toolbar.SetFps(session.ActualFps);
                    RenderStreamFps();
                }
                else if (e.Data.Trim() == "INFO: FPS counter stopped")
                {
                    session.Stats.Report(null, null);
                    session.ActualFps = null;
                    if (session.Toolbar != null) session.Toolbar.SetFps(null);
                    RenderStreamFps();
                }
                if (e.Data.IndexOf("uhid", StringComparison.OrdinalIgnoreCase) >= 0 && e.Data.IndexOf("ERROR", StringComparison.OrdinalIgnoreCase) >= 0)
                    Notice(Localization.Text("Телефон не поддерживает UHID. Остановите трансляцию и выберите Настройки → Управление → Совместимость. Для русского текста используйте вставку из буфера."));
                string pushed = Protocol.FilePushNotice(e.Data);
                if (pushed != null)
                {
                    TrackMirrorPush(session.Device, e.Data);
                    Notice(pushed);
                    if (!window.IsVisible && tray != null) tray.FileTransferNotice(pushed, e.Data.Contains("Failed to push "));
                }
                if (e.Data.IndexOf("audio", StringComparison.OrdinalIgnoreCase) >= 0 && (e.Data.IndexOf("ERROR", StringComparison.OrdinalIgnoreCase) >= 0 || e.Data.IndexOf("disabled", StringComparison.OrdinalIgnoreCase) >= 0))
                    Notice(Localization.Text("Передача звука недоступна. Проверьте версию Android и сообщения в журнале; экран может продолжать работать."));
            }));
        }

        void TrackMirrorPush(Device device, string line)
        {
            if (transferHistory == null) return;
            bool failed = line.StartsWith("ERROR: Failed to push ", StringComparison.Ordinal);
            string separator = failed ? " to " : " successfully pushed to ";
            string prefix = failed ? "ERROR: Failed to push " : "INFO: ";
            int split = line.LastIndexOf(separator, StringComparison.Ordinal);
            if (!line.StartsWith(prefix, StringComparison.Ordinal) || split <= prefix.Length) return;
            string source = line.Substring(prefix.Length, split - prefix.Length);
            string destination = line.Substring(split + separator.Length).TrimEnd('/');
            if (!Path.IsPathRooted(source) || !destination.StartsWith("/sdcard/", StringComparison.Ordinal)) return;
            transferHistory.Add(new TransferHistoryEntry
            {
                OperationId = Guid.NewGuid().ToString("N"),
                DeviceId = device.Serial,
                DeviceName = device.Model,
                Wireless = device.Wireless,
                LocalPath = source,
                RemotePath = failed ? null : destination,
                Destination = destination,
                ToPhone = true,
                State = failed ? "failed" : "completed"
            });
        }

        void UpdateStreamBadge()
        {
            if (mirrors.Count > 1) Badge("●  " + string.Format(Localization.Text("Трансляции: {0}"), mirrors.Count), true);
            else Badge(Running ? Localization.Text("●  Трансляция") : Localization.Text("●  Ожидание"), Running);
        }

        void UpdateActiveMirrors(MirrorSession preferred = null)
        {
            var list = Get<ComboBox>("ActiveMirrors");
            preferred = preferred ?? list.SelectedItem as MirrorSession;
            list.ItemsSource = mirrors.Values.ToArray();
            list.SelectedItem = preferred;
            if (list.SelectedIndex < 0 && Running) list.SelectedIndex = 0;
            Get<FrameworkElement>("ActiveMirrorsRow").Visibility = Running ? Visibility.Visible : Visibility.Collapsed;
        }

        static string ProfileSummary(MirrorSession session)
        {
            int edge = Protocol.MaxEdge((int)session.Settings["Quality"]);
            return (session.Device.Wireless ? "Wi-Fi" : "USB") +
                (edge == 0 ? Localization.Text(" · Родное разрешение") : Localization.Text(" · До ") + edge + " px") +
                (session.FpsLimit == 0 ? "" : " · " + session.FpsLimit + " FPS") +
                (session.AudioEnabled ? Localization.Text(" · Со звуком") : Localization.Text(" · Без звука"));
        }

        static string SearchStatus(MirrorSession previous)
        {
            int left = Math.Max(0, 60 - (int)previous.SearchTime.Elapsed.TotalSeconds);
            return string.Format(Localization.Text(previous.ReturningToUsb ?
                "Возвращаемся на USB · ещё {0} с" : "Ищем телефон ещё {0} с"), left);
        }

        void ReportRecovery(MirrorSession previous, MirrorSession current)
        {
            string message = current.Device.Model + Localization.Text(" · Трансляция восстановлена.") + " " + ProfileSummary(current);
            if (previous.RecordingInterrupted) message += Localization.Text(" Запись остановлена. Запустите её снова вручную.");
            else if (previous.Device.Wireless != current.Device.Wireless) message += Localization.Text(" · Запись MP4 выключена");
            AddLog(message);
            Notice(message);
        }

        async void ReconnectMirror(MirrorSession previous)
        {
            var startup = Stopwatch.StartNew();
            using (var deadline = new CancellationTokenSource(60000))
            using (var retry = CancellationTokenSource.CreateLinkedTokenSource(profileLifetime.Token, deadline.Token))
            {
                previous.Reconnect = retry;
                previous.SearchTime = startup;
                var countdown = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                countdown.Tick += (s, e) =>
                {
                    if (closing || retry.IsCancellationRequested) return;
                    RenderPhones();
                    if (InterruptedMirror == previous && SelectedMirror == null && !starting)
                        Get<TextBlock>("SessionHint").Text = previous.Device.Model + " · " + SearchStatus(previous);
                };
                countdown.Start();
                string waiting = previous.Device.Model + (previous.ReturningToUsb ? Localization.Text(" · Возвращаемся на USB…")
                    : Localization.Text(" · Связь прервана. Ищем телефон для переподключения…"));
                Notice(waiting); AddLog(waiting); UpdateButtons();
                try
                {
                    int launches = 0;
                    for (int attempt = 0; attempt < 10 && launches < 3; attempt++)
                    {
                        await Task.Delay(previous.ReturningToUsb && attempt == 0 ? 150 : Math.Min(8000, 1000 << Math.Min(attempt, 3)), retry.Token);
                        if (closing || closingFeatures || exitRequested || !interruptedMirrors.Contains(previous)) return;
                        if (starting || networkBusy || testCancellation != null) continue;
                        Device device;
                        List<Device> available;
                        try
                        {
                            available = await Commands.ListDevices(Adb, retry.Token);
                            device = await FindReturningPhone(previous, available, retry.Token);
                        }
                        catch (TimeoutException) { continue; }
                        catch (IOException) { continue; }
                        catch (InvalidOperationException) { continue; }
                        retry.Token.ThrowIfCancellationRequested();
                        if (closing || closingFeatures || exitRequested || !interruptedMirrors.Contains(previous)
                            || mirrors.Values.Any(m => m.Identity == previous.Identity)) return;
                        if (device == null || starting || networkBusy || testCancellation != null || mirrors.ContainsKey(device.Serial)) continue;
                        starting = true;
                        launches++;
                        try
                        {
                            UpdateButtons();
                            bool switched = previous.Device.Wireless != device.Wireless;
                            var settings = switched ? TransportSettings(previous.Identity, device.Wireless) : new Dictionary<string, object>(previous.Settings);
                            if (!switched) settings["AlwaysOnTop"] = previous.Pinned;
                            var encoder = switched || previous.ExplicitEncoder ? VideoEncoder.FromSettings(settings) : null;
                            int chain = !switched && previous.Stats.Age.Elapsed.TotalSeconds < 30 ? previous.ShortRetries + 1 : 1;
                            int fps = switched ? Convert.ToInt32(((ComboBoxItem)Get<ComboBox>("FrameRate").Items[(int)settings["FrameRate"]]).Tag) : previous.FpsLimit;
                            bool audio = previous.AudioEnabled;
                            if (switched)
                            {
                                audio = (bool)settings["Audio"];
                                if (audio)
                                {
                                    audio = await AudioApiLevel(device, previous.Identity, 3500, retry.Token) >= 30;
                                }
                            }
                            bool fallback = await LaunchMirror(device, previous.Identity, settings, fps, audio, encoder, startup, chain, retry.Token);
                            retry.Token.ThrowIfCancellationRequested();
                            if (fallback && !closing && !exitRequested)
                                await LaunchMirror(device, previous.Identity, FallbackVideo(settings), fps, audio, null, startup, chain, retry.Token);
                            retry.Token.ThrowIfCancellationRequested();
                            MirrorSession restored;
                            if (!interruptedMirrors.Contains(previous) && mirrors.TryGetValue(device.Serial, out restored) &&
                                restored.Identity == previous.Identity && restored.Started && !restored.StopRequested)
                            {
                                ReportRecovery(previous, restored);
                                var selected = Get<ComboBox>("Devices").SelectedItem as Device;
                                if (selected == null || previous.Device.SameConnection(selected) || streamProfileIdentity == previous.Identity)
                                {
                                    SetMode(device.Wireless);
                                    SelectDevices(available, device.Serial);
                                }
                                if (RememberPhone(device, previous.Identity)) SaveGlobalSettings();
                                BeginPhoneScan(available);
                                return;
                            }
                        }
                        catch (TimeoutException) { }
                        finally { starting = false; if (!closing) UpdateButtons(); }
                    }
                }
                catch (OperationCanceledException)
                {
                    if (!deadline.IsCancellationRequested)
                    {
                        if (!closing && interruptedMirrors.Contains(previous)) Notice(Localization.Text("Автопереподключение отменено."));
                        return;
                    }
                }
                catch (Exception error) { if (!closing) AddLog(error.Message); }
                finally
                {
                    countdown.Stop();
                    previous.Reconnect = null;
                    if (!closing && SelectedMirror == null && !starting) Get<TextBlock>("SessionHint").Text = "";
                    if (!closing) UpdateButtons();
                }
                if (!closing && interruptedMirrors.Contains(previous))
                {
                    string failed = previous.Device.Model + Localization.Text(" · Связь не восстановлена. Нажмите «Возобновить» для повторной попытки.");
                    SavedPhone phone;
                    if (phones.TryGetValue(previous.Identity, out phone) && !string.IsNullOrEmpty(phone.Problem))
                        failed = phone.Title + " · " + phone.Problem;
                    Notice(failed); AddLog(failed);
                }
            }
        }

        void Ended(MirrorSession session)
        {
            if (!Owns(session)) return;
            int exitCode = session.Process.ExitCode;
            session.EncoderStartupFailed = (session.ExplicitEncoder || (int)session.Settings["DecoderMode"] == 1) && !session.Started && !session.StopRequested && exitCode != 0;
            var capture = session.Recording;
            session.RecordingInterrupted = capture != null && capture.IsBusy;
            // scrcpy returns 2 specifically for a disconnected device. Never
            // restart after normal close, manual stop, crash or a privacy pause.
            bool handoff = session.ReturningToUsb && !closing && !exitRequested && !closingFeatures && (capture == null || !capture.PrivacyActive);
            bool retry = handoff || exitCode == 2 && session.Started && !session.StopRequested && !closing && !exitRequested &&
                (capture == null || !capture.PrivacyActive) && (bool)session.Settings["AutoReconnect"] &&
                (!session.Device.Wireless || session.Identity != session.Device.Serial) &&
                (session.ShortRetries < 3 || session.Stats.Age.Elapsed.TotalSeconds >= 30);
            string recording = capture == null ? null : capture.FindLastSaved();
            bool unfinished = capture != null && capture.IsBusy && recording == capture.LastPath;
            mirrors.Remove(session.Device.Serial);
            folders.Bandwidth.SetStreaming(mirrors.Values.Any(m => m.Device.Wireless));
            if (folders.Bandwidth.Streaming) UpdateWifiPriority();
            if (mirrors.Count == 0) watchMirrors.Stop();
            FlushLayouts();
            diagnostics.End(session.Stats);
            session.Dispose();
            if (closing) return;
            if (recording != null && recordingLibrary != null) recordingLibrary.Reload();
            UpdateActiveMirrors();
            RenderStreamFps();
            UpdateStreamBadge();
            if (!Running) Get<TextBlock>("SessionHint").Text = Localization.Text("Трансляция завершена. Можно снова подключить телефон.");
            if (handoff || !session.StopRequested && exitCode != 0)
            {
                if (session.Started)
                {
                    interruptedMirrors.RemoveAll(item => item.Identity == session.Identity);
                    interruptedMirrors.Add(session);
                }
                if (!handoff && !session.EncoderStartupFailed)
                    Notice(!session.Started
                        ? Localization.Text("Не удалось начать показ. Проверьте доступ на телефоне и повторите запуск с H.264.")
                        : Localization.Text("Трансляция прервана. Подключите телефон снова и нажмите «Возобновить»."));
            }
            else if (unfinished) Notice(Localization.Text("Трансляция завершилась до сохранения записи MP4."));
            else if (recording != null) Notice(Localization.Text("Запись MP4 сохранена.") + " " + recording);
            AddLog(Localization.Text("Трансляция завершена, код ") + exitCode + "."); UpdateButtons();
            if (hiddenToTray && !Running) RestoreFromTray();
            if (retry) ReconnectMirror(session);
        }

        void StopMirror(MirrorSession session, bool returnToUsb = false, bool cancelSearch = true)
        {
            if (session == null) return;
            session.ReturningToUsb = returnToUsb;
            session.StopRequested = true;
            if (!returnToUsb && cancelSearch)
                foreach (var old in interruptedMirrors.Where(m => m.Identity == session.Identity && m.Reconnect != null).ToArray())
                    old.Reconnect.Cancel();
            if (!closing) InspectWindow(session);
            var process = session.Process;
            try { if (!process.HasExited && !process.CloseMainWindow()) process.Kill(); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception e) { if (!closing) AddLog(e.Message); }
        }

        void StopAllMirrors()
        {
            if (manualResume != null) manualResume.Cancel();
            StopCamera();
            foreach (var previous in interruptedMirrors.ToArray())
                if (previous.Reconnect != null) previous.Reconnect.Cancel();
            var all = mirrors.Values.ToArray();
            foreach (var session in all) StopMirror(session);
            if (!closing) return;
            foreach (var session in all)
            {
                int timeout = session.Recording != null && session.Recording.IsBusy ? 6000 : 1200;
                try { if (!session.Process.WaitForExit(timeout)) session.Process.Kill(); }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception error) { Trace.WriteLine(error); }
                session.Dispose();
            }
            mirrors.Clear();
            folders.Bandwidth.SetStreaming(false);
        }

        bool CanFindVideoEncoders
        {
            get
            {
                return !closing && !starting && !networkBusy && encoderScan == null && testCancellation == null && streamProfileIdentity != null &&
                    !mirrors.Values.Any(session => session.Identity == streamProfileIdentity);
            }
        }

        void UpdateButtons()
        {
            if (closing) return;
            Get<ItemsControl>("PhoneCards").IsEnabled = (!starting || interruptedMirrors.Any(m => m.Reconnect != null))
                && !networkBusy && testCancellation == null;
            RenderPhones();
            var device = Get<ComboBox>("Devices").SelectedItem as Device;
            bool idle = SelectedMirror == null && !starting;
            bool profileReady = streamProfileDevice == null || streamProfileIdentity != null;
            bool canEditProfile = idle && !networkBusy && profileReady && testCancellation == null;
            RenderAndroidTools();
            UpdateFilesPage();
            Get<CheckBox>("ClipboardSync").IsEnabled = canEditProfile && Get<CheckBox>("Control").IsChecked == true;
            Get<Button>("StartButton").IsEnabled = idle && !networkBusy && testCancellation == null && device != null && device.Ready && device.Wireless == wifi;
            var resume = Get<Button>("ResumeButton");
            resume.Visibility = InterruptedMirror != null ? Visibility.Visible : Visibility.Collapsed;
            bool retrying = manualResume != null || InterruptedMirror != null && InterruptedMirror.Reconnect != null;
            resume.Content = retrying ? Localization.Text("Отменить") : Localization.Text("Возобновить");
            resume.IsEnabled = retrying || idle && !networkBusy && testCancellation == null;
            Get<Button>("StopButton").IsEnabled = SelectedMirror != null || retrying;
            foreach (string name in new[] { "PairButton", "ConnectButton", "QrButton", "Devices", "UsbButton", "WifiButton" }) Get<Control>(name).IsEnabled = !starting && !networkBusy;
            Get<Button>("UsbWifiButton").IsEnabled = !Running && !starting && !networkBusy;
            foreach (string name in SelectionSettings.Concat(new[] { "StreamPreset", "Audio", "Control" })) Get<Control>(name).IsEnabled = canEditProfile;
            Get<CheckBox>("AlwaysOnTop").IsEnabled = profileReady && !starting;
            Get<ComboBox>("KeyboardMode").IsEnabled = canEditProfile && Get<CheckBox>("Control").IsChecked == true;
            Get<CheckBox>("SyncKeyboard").IsEnabled = (canEditProfile || SelectedMirror != null && !starting && profileReady)
                && Get<CheckBox>("Control").IsChecked == true && Get<ComboBox>("KeyboardMode").SelectedIndex == 0;
            RenderKeyboardHint();
            Get<CheckBox>("ScreenOff").IsEnabled = canEditProfile && Get<CheckBox>("Control").IsChecked == true;
            Get<ComboBox>("VideoEncoder").IsEnabled = canEditProfile && encoderScan == null && streamProfileDevice != null;
            Get<Button>("FindVideoEncoders").IsEnabled = CanFindVideoEncoders;
            UpdateQualityButtons(canEditProfile);
            Get<Button>("KeyboardSettings").IsEnabled = SelectedMirror != null && (bool)SelectedMirror.Settings["Control"] && (int)SelectedMirror.Settings["KeyboardMode"] == 0;
            Get<Button>("DevicePresetButton").IsEnabled = canEditProfile && device != null && device.Ready;
            UpdateEncoderDiscovery();
        }
        void Notice(string value) { if (!closing) { Get<TextBlock>("Notice").Text = value; Get<TextBlock>("Notice").Visibility = Visibility.Visible; } }
        void Badge(string value, bool ready = false)
        {
            if (closing) return;
            Get<TextBlock>("StatusBadge").Text = value;
            Get<Border>("StatusPill").Tag = ready ? "Ready" : null;
        }
        void AddLog(string line)
        {
            if (!closing) diagnostics.Append(line);
        }
    }
}

