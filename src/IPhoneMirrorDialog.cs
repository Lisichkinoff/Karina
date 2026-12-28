using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Threading;

namespace Karina
{
    internal sealed class IPhoneMirrorDialog
    {
        readonly Window window;
        readonly UserControl content;
        readonly bool standalone;
        readonly IIPhoneMirrorEngine engine;
        readonly DispatcherTimer timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
        Task pendingPoll = Task.FromResult(0);
        Task pendingAction = Task.FromResult(0), shutdown;
        IPhoneStreamWindow streamWindow;
        bool busy, listening, stopRequested, closeRequested, allowClose, standaloneClosing;
        string deviceName;
        string usbId;
        bool selectingSaved;
        internal Action<string, string, bool> UsbConnected;
        internal Func<string, bool> CanRecoverUsb;
        internal string ActiveUsbId { get { return streamWindow == null ? null : usbId; } }
        internal string CurrentUsbId { get { return engine.HasSession || Recovering ? usbId : null; } }
        internal string ConnectionStatus { get { return Get<TextBlock>("Status").Text; } }
        internal Action StatusChanged { get; set; }
        internal Func<DateTime> UtcNow = () => DateTime.UtcNow;
        bool airPlayInterrupted, usbNeedsTrust;
        DateTime usbDeadline, nextProbe;
        int receiverRestarts, usbRetries;
        bool Recovering { get { return usbDeadline != DateTime.MinValue; } }
        internal Func<bool> RememberWindow = () => true;
        internal string LayoutPath;
        readonly Stopwatch operationTime = new Stopwatch();
        readonly Stopwatch startup = new Stopwatch();
        readonly Stopwatch airPlayWait = new Stopwatch();
        internal Action<string> StartupLog { get; set; }
        void Mark(string stage)
        {
            if (StartupLog != null) StartupLog((WiFi ? "AirPlay" : "iPhone USB") + stage + startup.ElapsedMilliseconds);
        }

        void BeginStartup()
        {
            startup.Restart();
            airPlayWait.Reset();
            Mark(Localization.Text(" · Запрос запуска, мс: "));
        }
        readonly Stopwatch frameSampleTime = new Stopwatch();
        ulong sampledFrames;
        int? sourceFps;
        internal Action<string, string, int?> Statistics { get; set; }
        T Get<T>(string name) where T : FrameworkElement { return (T)content.FindName(name); }
        bool WiFi { get { return Get<ComboBox>("Transport").SelectedIndex == 1; } }
        void Status(string message)
        {
            var status = Get<TextBlock>("Status");
            if (status.Text == message) return;
            status.Text = message;
            status.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
            if (StatusChanged != null) StatusChanged();
        }

        void UpdateNetworkStatus()
        {
            var network = Get<TextBlock>("NetworkStatus");
            network.Visibility = WiFi && !string.IsNullOrEmpty(network.Text) ? Visibility.Visible : Visibility.Collapsed;
        }

        internal IPhoneMirrorDialog(string directory, Window owner = null) : this(new IPhoneMirrorEngine(directory), owner)
        {
            LayoutPath = Path.Combine(Path.GetDirectoryName(StreamSettings.UserPath), "iphone-window.json");
        }

        internal IPhoneMirrorDialog(IIPhoneMirrorEngine engine, Window owner = null)
        {
            this.engine = engine;
            standalone = owner == null;
            content = LocalizedXaml.Load<UserControl>("IPhonePage.xaml");
            window = owner ?? CreateStandaloneWindow();
            if (owner == null)
            {
                ((ContentControl)window.FindName("SetupHost")).Content = content;
                content.Margin = new Thickness(22, 8, 22, 16);
                window.ContentRendered += (s, e) => Get<ComboBox>("Transport").Focus();
                window.Closing += async (s, e) =>
                {
                    if (allowClose) return;
                    e.Cancel = true;
                    if (standaloneClosing) return;
                    standaloneClosing = true;
                    await Shutdown();
                    await window.Dispatcher.InvokeAsync(new Action(() => { allowClose = true; window.Close(); }));
                };
            }

            Get<ComboBox>("Transport").SelectionChanged += async (s, e) =>
            {
                TransportChanged();
                if (!WiFi && !selectingSaved) await RefreshUsb();
            };
            Get<ComboBox>("Devices").SelectionChanged += (s, e) => UpdateButtons();
            Get<Button>("Refresh").Click += async (s, e) => await RefreshUsb();
            Get<Button>("Driver").Click += async (s, e) => await ConfigureUsb();
            Get<Button>("Network").Click += async (s, e) => await ConfigureNetwork();
            Get<Button>("Start").Click += async (s, e) => await Start();
            Get<Button>("Stop").Click += async (s, e) => await Stop();
            Get<Button>("ShowStream").Click += (s, e) => Activate();
            // Show the window immediately. USB discovery is only needed when USB is selected.
            timer.Start();
            timer.Tick += (s, e) =>
            {
                if (!busy && !closeRequested && pendingPoll.IsCompleted && (listening || engine.HasSession || Recovering))
                    pendingPoll = Poll();
            };
            TransportChanged();
        }

        static Window CreateStandaloneWindow()
        {
            Window standalone;
            standalone = LocalizedXaml.Load<Window>("IPhoneWindow.xaml");
            var theme = LocalizedXaml.Load<Window>("MainWindow.xaml");
            standalone.Resources.MergedDictionaries.Add(theme.Resources);
            theme.Close();
            using (var icon = Assembly.GetExecutingAssembly().GetManifestResourceStream("Karina.ico"))
                standalone.Icon = System.Windows.Media.Imaging.BitmapFrame.Create(icon,
                    System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
            var workArea = SystemParameters.WorkArea;
            standalone.MinWidth = Math.Min(standalone.MinWidth, workArea.Width);
            standalone.MinHeight = Math.Min(standalone.MinHeight, workArea.Height);
            standalone.Width = Math.Min(standalone.Width, workArea.Width);
            standalone.MaxHeight = workArea.Height;
            WindowFrame.Bind(standalone, (Border)standalone.FindName("WindowFrame"), (Button)standalone.FindName("MinimizeButton"),
                (Button)standalone.FindName("MaximizeButton"), (Button)standalone.FindName("CloseButton"));
            return standalone;
        }

        internal Window Window { get { return window; } }
        internal UserControl Content { get { return content; } }
        internal bool Active { get { return busy || listening || Recovering || streamWindow != null || engine.HasSession || !pendingPoll.IsCompleted; } }

        internal Task Shutdown()
        {
            if (shutdown == null) shutdown = ShutdownSession();
            return shutdown;
        }

        async Task ShutdownSession()
        {
            closeRequested = true;
            timer.Stop();
            if (busy) Status(Localization.Text("Завершаем текущую операцию…"));
            UpdateButtons();
            await pendingAction;
            await pendingPoll;
            try { await Task.Run(() => engine.Dispose()); }
            catch (Exception error) { Trace.WriteLine(error); }
            listening = false;
            CloseStream();
        }

        internal void Activate()
        {
            if (closeRequested) return;
            if (window.WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(window);
            if (streamWindow != null) streamWindow.Activate();
            else window.Activate();
        }

        void TransportChanged()
        {
            Get<FrameworkElement>("DeviceRow").Visibility = WiFi ? Visibility.Collapsed : Visibility.Visible;
            Get<Button>("Driver").Visibility = WiFi ? Visibility.Collapsed : Visibility.Visible;
            Get<Button>("Network").Visibility = WiFi ? Visibility.Visible : Visibility.Collapsed;
            UpdateNetworkStatus();
            Get<TextBlock>("Instructions").Text = WiFi
                ? Localization.Text("Подключите ПК и iPhone к одной сети. Запустите AirPlay и на iPhone выберите Пункт управления → «Повтор экрана» → Karina.")
                : Localization.Text("Подключите iPhone кабелем с передачей данных, разблокируйте его и нажмите «Доверять», если появится запрос.");
            string action = WiFi ? Localization.Text("Запустить AirPlay") : Localization.Text("Начать трансляцию");
            Get<TextBlock>("StartLabel").Text = action;
            AutomationProperties.SetName(Get<Button>("Start"), action);
            Status(WiFi ? "" : Localization.Text("Выберите подключённый iPhone."));
            UpdateButtons();
        }

        void UpdateButtons()
        {
            bool active = listening || engine.HasSession || Recovering;
            bool idle = !busy && !active && !closeRequested;
            Get<ComboBox>("Transport").IsEnabled = idle;
            Get<ComboBox>("Devices").IsEnabled = idle;
            Get<CheckBox>("UsbCompatibility").IsEnabled = idle;
            Get<Button>("Refresh").IsEnabled = idle;
            Get<Button>("Driver").IsEnabled = idle;
            Get<Button>("Network").IsEnabled = !busy && !engine.HasSession && !closeRequested;
            Get<Button>("Start").IsEnabled = idle && (WiFi || Get<ComboBox>("Devices").SelectedItem != null);
            Get<Button>("Start").Visibility = active ? Visibility.Collapsed : Visibility.Visible;
            Get<Button>("Stop").IsEnabled = !busy && active && !closeRequested;
            Get<Button>("ShowStream").Visibility = streamWindow == null ? Visibility.Collapsed : Visibility.Visible;
        }

        Task Run(Func<Task> operation)
        {
            if (busy || closeRequested) return Task.FromResult(0);
            busy = true;
            UpdateButtons();
            pendingAction = RunAction(operation);
            return pendingAction;
        }

        async Task RunAction(Func<Task> operation)
        {
            try
            {
                await pendingPoll;
                if (!closeRequested) await operation();
            }
            catch (Exception error) { Trace.WriteLine(error); Status(error.Message); }
            finally
            {
                busy = false;
                UpdateButtons();
            }
            if (!closeRequested && stopRequested) await Stop();
        }

        internal async Task ConnectSavedUsb(string id, bool compatibility)
        {
            if (closeRequested) return;
            if (Active)
            {
                if (ActiveUsbId == id) Activate();
                else Status(Localization.Text("Сначала остановите текущее подключение iPhone."));
                return;
            }
            selectingSaved = true;
            try { Get<ComboBox>("Transport").SelectedIndex = 0; }
            finally { selectingSaved = false; }
            Get<CheckBox>("UsbCompatibility").IsChecked = compatibility;
            BeginStartup();
            await RefreshUsb(id);
        }

        Task RefreshUsb(string savedId = null)
        {
            return Run(async () =>
            {
                Status(Localization.Text("Ищем iPhone по USB…"));
                // Avoid Lockdown metadata round trips on every transport switch.
                var devices = await Task.Run(() => { engine.Initialize(); return engine.Devices(false, false); });
                var list = Get<ComboBox>("Devices");
                var selected = list.SelectedItem as IPhoneMirrorEngine.Device?;
                string desired = savedId ?? (selected.HasValue ? selected.Value.Id : null);
                int index = Array.FindIndex(devices, device => device.Id == desired);
                list.ItemsSource = devices;
                if (savedId != null)
                {
                    list.SelectedIndex = index;
                    if (index < 0) Status(Localization.Text("Подключите сохранённый iPhone по USB, разблокируйте его и нажмите «Обновить»."));
                    else if (!closeRequested) await StartSession(devices[index], false);
                    return;
                }
                list.SelectedIndex = devices.Length == 0 ? -1 : Math.Max(0, index);
                Status(devices.Length == 0 ? Localization.Text("iPhone не найден. Разблокируйте телефон или настройте USB-компонент Windows.") : Localization.Text("iPhone найден. Нажмите «Начать трансляцию»."));
            });
        }

        Task ConfigureNetwork()
        {
            return Run(async () =>
            {
                if (engine.HasSession) return;
                Status(Localization.Text("Разрешаем AirPlay в частной сети. Windows запросит права администратора…"));
                await IPhoneNetwork.Configure(Path.GetDirectoryName(engine.DriverTool));
                if (closeRequested) return;
                if (listening) await StopSession();
                BeginStartup();
                await StartAirPlay();
            });
        }

        async Task ConfigureUsb()
        {
            await Run(async () =>
            {
                if (!File.Exists(engine.DriverTool)) throw new IOException(Localization.Text("В этой сборке отсутствует утилита настройки USB."));
                Status(Localization.Text("В утилите USB выберите подключённый iPhone и настройте для него драйвер захвата."));
                using (var process = Process.Start(new ProcessStartInfo(engine.DriverTool, "--language en-US")
                { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(engine.DriverTool) }))
                    await Task.Run(() => process.WaitForExit());
            });
            await RefreshUsb();
        }

        Task Start()
        {
            return Run(async () =>
            {
                BeginStartup();
                if (WiFi) await StartAirPlay();
                else
                {
                    var device = Get<ComboBox>("Devices").SelectedItem as IPhoneMirrorEngine.Device?;
                    if (device.HasValue) await StartSession(device.Value, false);
                }
            });
        }

        async Task StartAirPlay()
        {
            receiverRestarts = 0;
            airPlayInterrupted = false;
            Status(Localization.Text("Запускаем приёмник AirPlay…"));
            Get<TextBlock>("NetworkStatus").Text = await Task.Run(() => IPhoneNetwork.Describe());
            UpdateNetworkStatus();
            if (closeRequested) return;
            await Task.Run(() => { engine.Initialize(); engine.Listen(); });
            listening = true;
            operationTime.Restart();
        }

        async Task StartSession(IPhoneMirrorEngine.Device device, bool wifi)
        {
            if (wifi && airPlayWait.IsRunning)
            {
                airPlayWait.Stop();
                if (StartupLog != null) StartupLog("AirPlay" + Localization.Text(" · Ожидание выбора на iPhone, мс: ") + airPlayWait.ElapsedMilliseconds);
            }
            Status(Localization.Text("Подключаем экран iPhone…"));
            bool compatibilityMode = !wifi && Get<CheckBox>("UsbCompatibility").IsChecked == true;
            await Task.Run(() => engine.Start(device, wifi, compatibilityMode));
            Mark(Localization.Text(" · Подключение готово, мс: "));
            usbId = wifi ? null : device.Id;
            deviceName = device.Label;
            operationTime.Restart();
            timer.Interval = TimeSpan.FromMilliseconds(60);
            Status((wifi ? "AirPlay" : "USB") + Localization.Text(" · Ждём первый кадр…"));
        }

        async Task Poll()
        {
            Exception failure = null;
            try { await PollConnection(); }
            catch (Exception error) { failure = error; }
            if (failure != null)
            {
                Trace.WriteLine(failure);
                bool restart = listening && !engine.HasSession && receiverRestarts < 2;
                try { await StopSession(); }
                catch (Exception error) { Trace.WriteLine(error); }
                Status(failure.Message);
                if (restart && !busy && !closeRequested)
                {
                    try
                    {
                        receiverRestarts++;
                        Status(Localization.Text("Приёмник AirPlay не отвечает. Перезапускаем…"));
                        await Task.Delay(750 * receiverRestarts);
                        if (!busy && !closeRequested)
                        {
                            await Task.Run(() => engine.Listen());
                            listening = true;
                            operationTime.Restart();
                        }
                    }
                    catch (Exception error) { Status(error.Message); }
                }
            }
            UpdateButtons();
        }

        async Task PollConnection()
        {
            if (Recovering)
            {
                if (CanRecoverUsb != null && !CanRecoverUsb(usbId))
                {
                    usbDeadline = DateTime.MinValue;
                    Status(Localization.Text("Автопереподключение отменено."));
                    return;
                }
                if (UtcNow() >= usbDeadline)
                {
                    usbDeadline = DateTime.MinValue;
                    Get<ComboBox>("Devices").ItemsSource = null;
                    Status(Localization.Text("iPhone не вернулся. Проверьте кабель, разблокируйте телефон и нажмите «Обновить»."));
                    return;
                }
                int remaining = (int)Math.Ceiling((usbDeadline - UtcNow()).TotalSeconds);
                Status(string.Format(Localization.Text(usbNeedsTrust
                    ? "Подтвердите доверие к ПК на iPhone · ещё {0} с"
                    : "Ищем тот же iPhone по USB · ещё {0} с. Разблокируйте его или нажмите «Стоп»."), Math.Max(0, remaining)));
                if (UtcNow() < nextProbe) return;
                nextProbe = UtcNow().AddSeconds(2);
                var attached = await Task.Run(() => engine.Devices(false, false));
                if (busy || closeRequested || UtcNow() >= usbDeadline || CanRecoverUsb != null && !CanRecoverUsb(usbId))
                    return;
                int index = Array.FindIndex(attached, d => d.UsbConnected != 0 && d.Id == usbId);
                if (index < 0) return;
                try
                {
                    usbRetries++;
                    await StartSession(attached[index], false);
                    usbDeadline = DateTime.MinValue;
                }
                catch (IOException)
                {
                    if (usbRetries >= 3 || engine.HasSession) throw;
                    usbNeedsTrust = true;
                    Status(Localization.Text("Разблокируйте iPhone и подтвердите доверие к ПК. Повторяем подключение…"));
                }
                return;
            }
            if (engine.HasSession)
            {
                var state = await Task.Run(() => engine.Status());
                if (closeRequested || busy) return;
                if (state.State == 6 || state.State == 7 || state.FailureKind != 0)
                {
                    bool disconnected = state.FailureKind == 8 || (state.State == 6 && state.FailureKind == 0);
                    bool retryUsb = !WiFi && disconnected && streamWindow != null && !string.IsNullOrEmpty(usbId)
                        && (CanRecoverUsb == null || CanRecoverUsb(usbId));
                    // A receiver subprocess failure also ends the active session.
                    // Keep the receiver poll alive so it can relaunch the host.
                    await StopSession(!WiFi || !disconnected && state.FailureKind != 11);
                    if (retryUsb && !busy && !closeRequested)
                    {
                        usbRetries = 0;
                        usbNeedsTrust = false;
                        BeginStartup();
                        usbDeadline = UtcNow().AddSeconds(45);
                        nextProbe = UtcNow().AddSeconds(1);
                        Status(Localization.Text("USB отключён. Подключите тот же iPhone в течение 45 секунд или нажмите «Стоп»."));
                        return;
                    }
                    if (state.FailureKind == 3)
                    {
                        Status(Localization.Text("Драйвер захвата не готов. Разблокируйте iPhone и нажмите «Настроить USB в Windows»."));
                        return;
                    }
                    airPlayInterrupted = WiFi && listening;
                    Status(airPlayInterrupted ? Localization.Text("На iPhone снова выберите «Повтор экрана» → Karina.") :
                        disconnected ? Localization.Text("iPhone отключился.") :
                        Localization.Text("Трансляция завершилась (код ") + state.ErrorCode + Localization.Text(", этап ") + state.FailureStage + "). " + state.Message +
                        (WiFi ? "" : Localization.Text(" Проверьте «Настроить USB в Windows» и переподключите кабель.")));
                    return;
                }
                if (streamWindow == null)
                {
                    bool ready = state.State == 4 && state.Width > 0 && state.Height > 0 &&
                        await Task.Run(() => engine.HasVideoFrame());
                    if (closeRequested || busy) return;
                    if (!ready)
                    {
                        if (operationTime.Elapsed.TotalSeconds > 25)
                            throw new IOException(!WiFi && Get<CheckBox>("UsbCompatibility").IsChecked != true
                                ? Localization.Text("Нет изображения. Включите «Снизить нагрузку по USB» и повторите запуск.")
                                : Localization.Text("iPhone не передал изображение. Разблокируйте телефон и попробуйте снова."));
                        return;
                    }
                    Mark(Localization.Text(" · Первый кадр получен, мс: "));
                    timer.Interval = TimeSpan.FromMilliseconds(250);
                    streamWindow = new IPhoneStreamWindow(window, state, () => Stop(), () => Capture(false), () => Capture(true), standalone,
                        LayoutPath, RememberWindow);
                    var handle = streamWindow.Show();
                    Mark(Localization.Text(" · Окно обнаружено, мс: "));
                    await Task.Run(() => engine.Attach(handle));
                    if (closeRequested || busy) return;
                    if (!WiFi && UsbConnected != null) UsbConnected(usbId, deviceName, Get<CheckBox>("UsbCompatibility").IsChecked == true);
                }
                receiverRestarts = 0;
                Status(Localization.Text("iPhone подключён · ") + deviceName + (WiFi ? " · AirPlay" : " · USB") +
                    (state.Latency > 100 ? Localization.Text(" · Медленное декодирование. Снизьте нагрузку на ПК.") : ""));
                bool firstSample = !frameSampleTime.IsRunning;
                bool sampled = UpdateFrameRate(state.VideoFrames);
                if (Statistics != null && (firstSample || sampled))
                    Statistics(deviceName + (WiFi ? " · AirPlay" : " · USB"), state.Width + " × " + state.Height, sourceFps);
                streamWindow.Update(state, sourceFps);
                return;
            }
            bool receiverReady = await Task.Run(() => engine.ReceiverReady());
            if (closeRequested || busy) return;
            if (!receiverReady)
            {
                if (operationTime.Elapsed.TotalSeconds > 15)
                    throw new IOException(Localization.Text("AirPlay не запустился. Проверьте доступ к частной сети в брандмауэре Windows."));
                return;
            }
            if (!airPlayWait.IsRunning)
            {
                Mark(Localization.Text(" · Приёмник готов, мс: "));
                airPlayWait.Restart();
            }
            var devices = await Task.Run(() => engine.Devices(true, false));
            if (closeRequested || busy) return;
            if (devices.Length != 0) await StartSession(devices[0], true);
            else if (airPlayInterrupted && operationTime.Elapsed.TotalSeconds <= 15)
                Status(Localization.Text("На iPhone снова выберите «Повтор экрана» → Karina."));
            else Status(operationTime.Elapsed.TotalSeconds > 15
                ? Localization.Text("Если Karina не видно в «Повторе экрана», нажмите «Настроить сеть AirPlay». Проверьте, что оба устройства подключены к одному роутеру, и отключите VPN для проверки.")
                : Localization.Text("Приёмник AirPlay запущен, ожидаем iPhone. Откройте Пункт управления → «Повтор экрана» → Karina."));
        }

        bool UpdateFrameRate(ulong frames)
        {
            if (!frameSampleTime.IsRunning || frames < sampledFrames)
            {
                sampledFrames = frames;
                frameSampleTime.Restart();
            }
            double seconds = frameSampleTime.Elapsed.TotalSeconds;
            if (seconds < 1) return false;
            sourceFps = (int)Math.Round((frames - sampledFrames) / seconds);
            sampledFrames = frames;
            frameSampleTime.Restart();
            return true;
        }

        Task Capture(bool annotate)
        {
            return Run(async () =>
            {
                if (streamWindow == null) return;
                try
                {
                    var image = await Task.Run(() => engine.CaptureFrame());
                    if (annotate) streamWindow.EditScreenshot(image);
                    else
                    {
                        Clipboard.SetImage(image);
                        streamWindow.SetScreenshotFeedback(IPhoneStreamWindow.ScreenshotCopied);
                    }
                }
                catch (Exception error)
                {
                    Trace.WriteLine(error);
                    streamWindow.SetScreenshotFeedback(Localization.Text("Не удалось скопировать кадр. Повторите попытку."));
                }
            });
        }

        Task Stop()
        {
            if (busy)
            {
                stopRequested = !closeRequested;
                return Task.FromResult(0);
            }
            stopRequested = false;
            return Run(async () =>
            {
                Status(Localization.Text("Останавливаем трансляцию…"));
                try
                {
                    await StopSession();
                    Status(Localization.Text("Трансляция остановлена."));
                }
                finally { Activate(); }
            });
        }

        async Task StopSession(bool stopReceiver = true)
        {
            try
            {
                await Task.Run(() =>
                {
                    try { engine.Stop(); }
                    finally { if (stopReceiver) engine.StopListening(); }
                });
            }
            finally
            {
                usbDeadline = DateTime.MinValue;
                timer.Interval = TimeSpan.FromMilliseconds(250);
                if (stopReceiver) listening = false;
                else if (listening) BeginStartup();
                operationTime.Restart();
                CloseStream();
            }
        }

        void CloseStream()
        {
            if (streamWindow == null) return;
            streamWindow.Close();
            streamWindow = null;
            if (Statistics != null) Statistics(null, null, null);
            frameSampleTime.Reset();
            sourceFps = null;
        }
    }
}
