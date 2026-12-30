using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.AccessControl;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Karina
{
    public sealed class SecondScreenDialog
    {
        readonly Window window;
        readonly UserControl content;
        readonly string adb;
        readonly Device initialDevice;
        readonly string runtime=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"runtime");
        readonly DispatcherTimer timer=new DispatcherTimer{Interval=TimeSpan.FromSeconds(1)};
        NativeMonitorServer server;
        internal StreamDiagnostics Diagnostics { get; set; }
        MonitorInput injection;
        bool identified;
        int recoveries;
        CancellationTokenSource recovery;
        internal Func<SavedPhone,CancellationToken,Task<Device>> Reconnect;
        Device activeDevice;
        MonitorSession activeSettings, interruptedSession;
        bool busy,allowClose;
        int reversePort;
        string sessionDisplay;
        bool displayActivated;
        Process driverWorker;
        EventWaitHandle driverStop;
        MonitorApkDownload apkDownload;
        Task apkTransfer = Task.FromResult(0);
        bool loadingApkNetworks, installingApk;
        int apkSelection;
        EventWaitHandle apkFirewallStop;
        string MonitorApkPath { get { return Path.Combine(runtime, "Karina.apk"); } }
        DateTime clientDeadline;
        sealed class MonitorSession
        {
            internal Device Device;
            internal MonitorOptions Options;
            internal SavedPhone Phone;
            internal System.Drawing.Size Landscape;
            internal ScreenChoice Source;
            internal int Quality, FrameRate;
            internal bool Touch, Audio, SafeRetry;
        }
        T Get<T>(string name) where T:class{return content.FindName(name) as T;}
        void Status(string text){Get<TextBlock>("MonitorStatus").Text=text;}
        public SecondScreenDialog(Window owner,string adb,Device device) : this(owner, adb, device, false) { }

        internal SecondScreenDialog(Window owner, string adb, Device device, bool embedded)
        {
            this.adb=adb;initialDevice=device;
            content = LocalizedXaml.Load<UserControl>("SecondScreenPage.xaml");
            window = embedded ? owner : CreateStandaloneWindow(owner, content);
            foreach(var gpu in MonitorCapture.Adapters())Get<ComboBox>("MonitorEncoder").Items.Add(gpu);
            foreach(string choice in new[]{"MonitorMode","MonitorOrientation","MonitorPlacement"})
                Get<ComboBox>(choice).SelectionChanged+=(s,e)=>Preview();
            Get<Canvas>("MonitorMap").SizeChanged+=(s,e)=>Preview();
            Get<TextBox>("MonitorX").TextChanged+=(s,e)=>Preview();
            Get<TextBox>("MonitorY").TextChanged+=(s,e)=>Preview();
            Get<Button>("MonitorIdentify").Click+=(s,e)=>Identify(false);
            Get<Button>("MonitorApply").Click+=async(s,e)=>await Restart(false);
            Get<CheckBox>("MonitorTouch").Click+=(s,e)=>Buttons();
            Get<Button>("MonitorStart").Click+=async(s,e)=>await Start();
            Get<Button>("MonitorResume").Click+=async(s,e)=>await StartMonitor(true);
            Get<Button>("MonitorStop").Click+=async(s,e)=>await Stop();
            var close = Get<Button>("MonitorClose");
            if (embedded) close.Visibility = Visibility.Collapsed;
            else close.Click+=(s,e)=>window.Close();
            Get<Button>("MonitorRefresh").Click+=async(s,e)=>await Refresh();
            Get<Button>("MonitorQr").Click+=async(s,e)=>await Pair();
            Get<Expander>("MonitorApk").Expanded += async (s,e) => await ShowApkNetworks();
            Get<Expander>("MonitorApk").Collapsed += (s,e) => StopApkDownload();
            Get<Button>("MonitorApkRefresh").Click += async (s,e) => await ShowApkNetworks();
            Get<Button>("MonitorApkInstall").Click += async (s,e) => await InstallMonitorApk();
            Get<Button>("MonitorApkFirewall").Click += async (s,e) => await AllowApkDownload();
            Get<ComboBox>("MonitorApkNetwork").SelectionChanged += async (s,e) =>
            {
                if (!loadingApkNetworks) await SelectApkDownload();
            };
            Get<Button>("MonitorInstallDriver").Click+=async(s,e)=>await InstallDriver();
            Get<Button>("MonitorHideDriver").Click+=async(s,e)=>await HideIdleDriver();
            if(device!=null)Get<ComboBox>("MonitorTransport").SelectedIndex=device.Wireless?1:0;
            Get<ComboBox>("MonitorTransport").SelectionChanged+=async(s,e)=>{UpdateHint();if(!busy)await Refresh();};
            timer.Tick+=async(s,e)=>await CheckSession();
            if (!embedded)
            {
                window.Loaded += async (s,e) => await Activate();
                window.Closing += async (s,e) =>
                {
                    if (allowClose) return;
                    e.Cancel = true;
                    if (await Shutdown())
                        await window.Dispatcher.InvokeAsync(new Action(() => { allowClose = true; window.Close(); }));
                };
            }
            UpdateHint();UpdateDriver();
        }

        static Window CreateStandaloneWindow(Window owner, UserControl page)
        {
            Window dialog;
            dialog = LocalizedXaml.Load<Window>("SecondScreenWindow.xaml");
            dialog.Resources = owner.Resources;
            dialog.Owner = owner;
            dialog.Icon = owner.Icon;
            var area = SystemParameters.WorkArea;
            dialog.Width = Math.Min(dialog.Width, area.Width);
            dialog.Height = Math.Min(dialog.Height, area.Height);
            dialog.MinWidth = Math.Min(dialog.MinWidth, area.Width);
            dialog.MinHeight = Math.Min(dialog.MinHeight, area.Height);
            page.Margin = new Thickness(24, 18, 24, 16);
            ((ContentControl)dialog.FindName("SetupHost")).Content = page;
            WindowFrame.Bind(dialog, (Border)dialog.FindName("WindowFrame"), (Button)dialog.FindName("ScreenTitleClose"));
            return dialog;
        }

        public void Show(){window.ShowDialog();}
        internal UserControl Content { get { return content; } }
        internal bool Active { get { return busy || installingApk || server != null || sessionDisplay != null || displayActivated || driverWorker != null; } }
        internal Task Activate() { return Refresh(); }
        internal void Deactivate()
        {
            Get<Expander>("MonitorApk").IsExpanded = false;
            StopApkDownload();
        }

        internal async Task<bool> Shutdown()
        {
            if(recovery!=null)recovery.Cancel();
            if (busy || installingApk)
            {
                Status(Localization.Text("Дождитесь завершения установки или подключения."));
                return false;
            }
            if (Active) await Stop();
            if (sessionDisplay != null || displayActivated) return false;
            Deactivate();
            await apkTransfer;
            timer.Stop();
            return true;
        }

        sealed class ApkTarget
        {
            internal Device Phone;
            internal ScreenNetwork Network;
            public string Label { get { return Phone != null ? Phone.Model + (Phone.Wireless ? Localization.Text(" · через беспроводную отладку") : Localization.Text(" · через USB")) : Localization.Text("По локальной сети · ") + Network; } }
        }

        ApkTarget SelectedApkTarget { get { return Get<ComboBox>("MonitorApkNetwork").SelectedItem as ApkTarget; } }

        async Task ShowApkNetworks()
        {
            int selection = StopApkDownload();
            var status = Get<TextBlock>("MonitorApkStatus");
            Get<Button>("MonitorApkInstall").Visibility = Visibility.Collapsed;
            status.Text = Localization.Text("Ищем подключённый Android и адреса ПК…");
            try
            {
                Device[] phones = new Device[0];
                try
                {
                    var result = await Commands.Run(adb, 5000, "devices", "-l");
                    if (result.ExitCode == 0)
                        phones = Protocol.ParseDevices(result.Output).Where(d => d.Ready &&
                            !d.Serial.StartsWith("emulator-", StringComparison.Ordinal)).OrderBy(d => d.Wireless).ToArray();
                }
                catch (Exception error) { Trace.WriteLine(error); }
                if (selection != apkSelection) return;
                var targets = phones.Select(phone => new ApkTarget { Phone = phone })
                    .Concat(ScreenNetwork.Read().Select(network => new ApkTarget { Network = network })).ToArray();
                var list = Get<ComboBox>("MonitorApkNetwork");
                loadingApkNetworks = true;
                try
                {
                    list.ItemsSource = targets;
                    list.SelectedIndex = targets.Length == 0 ? -1 : 0;
                }
                finally { loadingApkNetworks = false; }
                await SelectApkDownload();
            }
            catch (Exception error) { if (Get<Expander>("MonitorApk").IsExpanded) status.Text = error.Message; }
        }

        async Task SelectApkDownload()
        {
            int selection = StopApkDownload();
            var previous = apkTransfer;
            apkTransfer = ShowApkDownload(previous, selection, SelectedApkTarget);
            await apkTransfer;
        }

        async Task ShowApkDownload(Task previous, int selection, ApkTarget target)
        {
            await previous;
            if (selection != apkSelection) return;
            var status = Get<TextBlock>("MonitorApkStatus");
            Get<Button>("MonitorApkInstall").Visibility = target != null && target.Phone != null ? Visibility.Visible : Visibility.Collapsed;
            Get<Button>("MonitorApkFirewall").Visibility = Visibility.Collapsed;
            if (target == null)
            {
                status.Text = Localization.Text("Подключите Android с разрешённой отладкой по USB или Wi-Fi либо подключите ПК к локальной сети. Затем нажмите «Обновить».");
                return;
            }
            MonitorApkDownload download = null;
            int phonePort = 0;
            try
            {
                bool direct = target.Phone != null;
                download = new MonitorApkDownload(direct ? IPAddress.Loopback : target.Network.Address, MonitorApkPath);
                apkDownload = download;
                var url = download.Url;
                if (direct)
                {
                    status.Text = Localization.Text("Открываем передачу APK через отладку Android…");
                    phonePort = await AndroidMonitorClient.OpenDownloadTunnel(adb, target.Phone.Serial, url.Port);
                    url = download.PhoneUrl(phonePort);
                }
                if (selection == apkSelection)
                {
                    Get<Image>("MonitorApkQrImage").Source = QrPairingDialog.Render(url.AbsoluteUri);
                    Get<Border>("MonitorApkCode").Visibility = Visibility.Visible;
                    Get<Button>("MonitorApkFirewall").Visibility = direct ? Visibility.Collapsed : Visibility.Visible;
                    status.Text = direct
                        ? Localization.Text("Отсканируйте код на выбранном телефоне или установите APK кнопкой ниже. Код действует 5 минут.")
                        : Localization.Text("Код действует 5 минут. Если телефон не открывает ссылку, нажмите «Разрешить скачивание в Windows».");
                    await download.Completion;
                    if (selection == apkSelection)
                    {
                        StopApkDownload();
                        if (direct) Get<Button>("MonitorApkInstall").Visibility = Visibility.Visible;
                        status.Text = Localization.Text("Код истёк. Нажмите «Обновить», чтобы получить новый.");
                    }
                }
            }
            catch (Exception error)
            {
                if (selection == apkSelection)
                {
                    StopApkDownload();
                    Get<Button>("MonitorApkInstall").Visibility = target.Phone != null ? Visibility.Visible : Visibility.Collapsed;
                    status.Text = Localization.Text("Не удалось открыть скачивание APK. ") + error.Message;
                }
            }
            if (phonePort != 0) await AndroidMonitorClient.CloseDownloadTunnel(adb, target.Phone.Serial, phonePort);
        }

        int StopApkDownload()
        {
            if (apkFirewallStop != null) { apkFirewallStop.Set(); apkFirewallStop.Dispose(); apkFirewallStop = null; }
            var download = apkDownload;
            apkDownload = null;
            if (download != null) download.Dispose();
            Get<Image>("MonitorApkQrImage").Source = null;
            Get<Border>("MonitorApkCode").Visibility = Visibility.Collapsed;
            Get<Button>("MonitorApkInstall").Visibility = Visibility.Collapsed;
            Get<Button>("MonitorApkFirewall").Visibility = Visibility.Collapsed;
            return ++apkSelection;
        }

        async Task InstallMonitorApk()
        {
            var target = SelectedApkTarget;
            if (target == null || target.Phone == null || installingApk || busy) return;
            int selection = apkSelection;
            var button = Get<Button>("MonitorApkInstall");
            var status = Get<TextBlock>("MonitorApkStatus");
            installingApk = true;
            button.IsEnabled = false;
            Buttons();
            try
            {
                status.Text = Localization.Text("Устанавливаем Karina. Если Android спросит разрешение, подтвердите его.");
                await AndroidMonitorClient.Install(adb, target.Phone.Serial, MonitorApkPath);
                if (selection == apkSelection)
                {
                    StopApkDownload();
                    status.Text = Localization.Text("Karina установлен на ") + target.Phone.Model + ".";
                }
            }
            catch (Exception error) { if (selection == apkSelection) status.Text = error.Message; }
            finally { installingApk = false; Buttons(); }
        }

        async Task AllowApkDownload()
        {
            var download = apkDownload;
            if (download == null || apkFirewallStop != null) return;
            var button = Get<Button>("MonitorApkFirewall");
            var status = Get<TextBlock>("MonitorApkStatus");
            string id = Guid.NewGuid().ToString("N");
            button.IsEnabled = false;
            try
            {
                using (var ready = MonitorApkFirewall.CreateControlEvent(MonitorApkFirewall.ReadyPrefix + id, EventWaitHandleRights.Modify))
                {
                    apkFirewallStop = MonitorApkFirewall.CreateControlEvent(MonitorApkFirewall.StopPrefix + id, EventWaitHandleRights.Synchronize);
                    string arguments = Protocol.Arguments(new[] { "--allow-monitor-apk", id, download.Url.Host, download.Url.Port.ToString() });
                    using (var worker = Process.Start(new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, arguments)
                    { UseShellExecute = true, Verb = "runas" }))
                    {
                        bool allowed = await Task.Run(() =>
                        {
                            for (int i = 0; i < 100 && !worker.HasExited; i++)
                                if (ready.WaitOne(100)) return true;
                            return false;
                        });
                        if (apkDownload != download) return;
                        if (!allowed) throw new IOException(Localization.Text("Windows не добавила временное разрешение."));
                        status.Text = Localization.Text("Доступ в локальной сети разрешён на время действия кода. Отсканируйте его снова.");
                    }
                }
            }
            catch (Exception error)
            {
                if (apkDownload != download) return;
                if (apkFirewallStop != null) { apkFirewallStop.Set(); apkFirewallStop.Dispose(); apkFirewallStop = null; }
                status.Text = error.Message + Localization.Text(" Если Android уже подключён к Karina, выберите его в списке и нажмите «Установить».");
            }
            finally { button.IsEnabled = true; }
        }

        int Index(string name){return Get<ComboBox>(name).SelectedIndex;}
        bool Checked(string name){return Get<CheckBox>(name).IsChecked==true;}

        MonitorOptions Options()
        {
            var gpu=Get<ComboBox>("MonitorEncoder").SelectedItem as MonitorCapture.Gpu;
            var options=new MonitorOptions{
                Duplicate=Index("MonitorMode")==1,Orientation=Index("MonitorOrientation"),
                Placement=Index("MonitorPlacement"),Scale=Index("MonitorScale"),
                Requested=MonitorOptions.Rates[Index("MonitorFps")],
                Touch=Checked("MonitorTouch"),Trackpad=Index("MonitorInput")==1,
                Pen=Checked("MonitorPen") && Checked("MonitorTouch"),
                Wireless=activeDevice.Wireless,Adaptive=Checked("MonitorAdaptive"),
                Compatibility=Checked("MonitorCompatibility"),Gpu=gpu,
                Encoder=gpu==null?new[]{null,"nvenc","amf","qsv","cpu"}[Index("MonitorEncoder")]:gpu.Codec
            };
            if(!options.Duplicate && options.Placement==4 &&
                (!int.TryParse(Get<TextBox>("MonitorX").Text,out options.X) ||
                 !int.TryParse(Get<TextBox>("MonitorY").Text,out options.Y) ||
                 Math.Abs((long)options.X)>32767 || Math.Abs((long)options.Y)>32767))
                throw new IOException(Localization.Text("Укажите координаты от −32767 до 32767."));
            return options;
        }

        void Preview()
        {
            bool copy=Index("MonitorMode")==1;
            Get<StackPanel>("MonitorLayout").Visibility=Get<Border>("MonitorDriverCard").Visibility=copy?Visibility.Collapsed:Visibility.Visible;
            Get<TextBlock>("MonitorCopyHint").Visibility=copy?Visibility.Visible:Visibility.Collapsed;
            Get<StackPanel>("MonitorCoordinates").Visibility=Index("MonitorPlacement")==4?Visibility.Visible:Visibility.Collapsed;
            var map=Get<Canvas>("MonitorMap");
            if(copy || map.ActualWidth<=0)return;
            var primary=ScreenChoice.Read().FirstOrDefault(s=>s.Primary);
            if(primary==null)return;
            var size=activeSettings!=null && activeSettings.Options!=null?activeSettings.Options.Size:new System.Drawing.Size(1280,800);
            if(Index("MonitorOrientation")!=2 && (Index("MonitorOrientation")==1)!=(size.Height>size.Width))
                size=new System.Drawing.Size(size.Height,size.Width);
            int x,y;
            if(!int.TryParse(Get<TextBox>("MonitorX").Text,out x) || !int.TryParse(Get<TextBox>("MonitorY").Text,out y))return;
            var tablet=new System.Drawing.Rectangle(MonitorOptions.Position(primary.Bounds,size,Index("MonitorPlacement"),x,y),size);
            var all=System.Drawing.Rectangle.Union(primary.Bounds,tablet);
            double scale=Math.Min(map.ActualWidth/all.Width,map.Height/all.Height);
            Action<string,System.Drawing.Rectangle> draw=(name,bounds)=>{
                var panel=Get<Border>(name);
                panel.Width=Math.Max(1,bounds.Width*scale-3);panel.Height=Math.Max(1,bounds.Height*scale-3);
                Canvas.SetLeft(panel,(map.ActualWidth-all.Width*scale)/2+(bounds.Left-all.Left)*scale);
                Canvas.SetTop(panel,(map.Height-all.Height*scale)/2+(bounds.Top-all.Top)*scale);
            };
            draw("MapPrimary",primary.Bounds);draw("MapTablet",tablet);
        }

        void Identify(bool onlyTablet)
        {
            foreach(var screen in ScreenChoice.Read().Where(s=>s.DeviceName==sessionDisplay || (!onlyTablet && s.Primary)))
            {
                var badge=new Window{WindowStyle=WindowStyle.None,ResizeMode=ResizeMode.NoResize,Topmost=true,
                    ShowActivated=false,ShowInTaskbar=false,Width=164,Height=105,Background=System.Windows.Media.Brushes.MidnightBlue,
                    Content=new TextBlock{Text=screen.Primary?"1":"2",FontSize=54,Foreground=System.Windows.Media.Brushes.White,
                    HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center}};
                badge.SourceInitialized+=(s,e)=>{
                    var handle=new System.Windows.Interop.WindowInteropHelper(badge).Handle;
                    SetWindowPos(handle,new IntPtr(-1),screen.Bounds.Left+40,screen.Bounds.Top+40,0,0,0x11);
                };
                var close=new DispatcherTimer{Interval=TimeSpan.FromSeconds(3)};
                close.Tick+=(s,e)=>{close.Stop();badge.Close();};
                badge.Show();close.Start();
            }
        }
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool SetWindowPos(IntPtr window,IntPtr order,int x,int y,int width,int height,uint flags);

        void UpdateHint()
        {
            bool wifi=Get<ComboBox>("MonitorTransport").SelectedIndex==1;
            Get<TextBlock>("MonitorConnectionHint").Text=wifi?Localization.Text("Если Android уже есть в списке, выберите его и включите монитор. Для нового телефона откройте «Беспроводная отладка» в настройках Android."):Localization.Text("Подключите USB, разблокируйте телефон и разрешите отладку. Изображение, звук и касания идут по кабелю.");
            Get<Button>("MonitorQr").Visibility=wifi?Visibility.Visible:Visibility.Collapsed;
        }
        void UpdateDriver()
        {
            Get<TextBlock>("MonitorDriverStatus").Text = VirtualMonitorDriver.Installed
                ? Localization.Text("Драйвер установлен. При запуске второго экрана Windows запросит разрешение включить его.")
                : Localization.Text("Установите компонент, чтобы Windows могла создать дополнительный монитор.");
            Get<Button>("MonitorHideDriver").Visibility = VirtualMonitorDriver.Enabled && driverWorker == null && server == null
                ? Visibility.Visible : Visibility.Collapsed;
        }
        void Buttons()
        {
            bool edit=!busy&&!installingApk&&server==null&&sessionDisplay==null&&!displayActivated;
            foreach(string name in new[]{"MonitorTransport","MonitorDevices","MonitorRefresh","MonitorQr","MonitorInstallDriver","MonitorQuality","MonitorFps","MonitorTouch","MonitorAudio","MonitorStart"})Get<UIElement>(name).IsEnabled=edit;
            foreach(string name in new[]{"MonitorMode","MonitorEncoder","MonitorCompatibility","MonitorAdaptive"})Get<UIElement>(name).IsEnabled=edit;
            Get<ComboBox>("MonitorInput").IsEnabled=Get<CheckBox>("MonitorPen").IsEnabled=edit && Checked("MonitorTouch");
            Get<StackPanel>("MonitorLayout").IsEnabled=Get<ComboBox>("MonitorOrientation").IsEnabled=!busy;
            Get<Button>("MonitorApply").IsEnabled=!busy && server!=null;
            Get<Button>("MonitorStop").IsEnabled=recovery!=null || !busy&&(server!=null||sessionDisplay!=null||displayActivated);
            var resume = Get<Button>("MonitorResume");
            resume.Content = interruptedSession != null && interruptedSession.SafeRetry ?
                Localization.Text("Повторить · HD 30 FPS") : Localization.Text("Возобновить");
            resume.Visibility = interruptedSession != null && server == null ? Visibility.Visible : Visibility.Collapsed;
            resume.IsEnabled = edit;
            Get<Button>("MonitorHideDriver").IsEnabled = !busy && server == null && driverWorker == null;
            Get<Button>("MonitorApkInstall").IsEnabled = !installingApk && !busy;
        }
        async Task Refresh(string preferred=null)
        {
            if(busy||server!=null)return;busy=true;Buttons();
            try
            {
                var selected=Get<ComboBox>("MonitorDevices").SelectedItem as Device;
                var devices = await Commands.ListDevices(adb, CancellationToken.None);
                var all=devices.Where(d=>d.Ready).ToArray();bool wifi=Get<ComboBox>("MonitorTransport").SelectedIndex==1;
                Get<ComboBox>("MonitorDevices").ItemsSource=all;
                string serial=preferred??(selected==null?(initialDevice==null?null:initialDevice.Serial):selected.Serial);
                Get<ComboBox>("MonitorDevices").SelectedItem=all.FirstOrDefault(d=>d.Serial==serial&&d.Wireless==wifi)??all.FirstOrDefault(d=>d.Wireless==wifi);
                UpdateDriver();
            }
            catch(Exception e){Status(e.Message);}
            finally{busy=false;Buttons();}
        }
        async Task Pair()
        {
            if(busy||server!=null)return;PairingResult result=null;busy=true;Buttons();
            try{result=new QrPairingDialog(window,new WirelessPairing(adb)).Show();}
            catch(Exception e){Status(e.Message);}
            finally{busy=false;Buttons();}
            await Refresh(result!=null&&result.Connected?(result.Serial ?? result.Address):null);
            if (result != null && result.Connected) Status(Localization.Text("Телефон подключён. Нажмите «Включить дополнительный монитор»."));
        }
        async Task InstallDriver()
        {
            if(busy||server!=null)return;busy=true;Buttons();
            try
            {
                Status(Localization.Text("Подтвердите установку подписанного компонента в запросе Windows."));
                using(var preserve=VirtualMonitorDriver.PreservePhysicalModes())
                {
                using(var install=Process.Start(new ProcessStartInfo(Assembly.GetExecutingAssembly().Location,"--install-monitor-driver"){UseShellExecute=true,Verb="runas"}))
                {await Task.Run(()=>install.WaitForExit());if(install.ExitCode!=0)throw new IOException(Localization.Text("Установка компонента не завершена. Проверьте сообщение Windows."));}
                for(int i=0;i<30&&!VirtualMonitorDriver.Installed;i++)await Task.Delay(300);
                }
                UpdateDriver();Status(Localization.Text("Компонент установлен. Теперь можно включить дополнительный монитор."));
            }
            catch(System.ComponentModel.Win32Exception){Status(Localization.Text("Установка отменена или Windows не предоставила права администратора."));}
            catch(Exception e){Status(e.Message);}
            finally{busy=false;Buttons();}
        }
        async Task HideIdleDriver()
        {
            if (busy || server != null || driverWorker != null) return;
            busy = true; Buttons();
            try
            {
                using (var worker = Process.Start(new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, "--hide-idle-monitor")
                { UseShellExecute = true, Verb = "runas" }))
                {
                    await Task.Run(() => worker.WaitForExit());
                    if (worker.ExitCode != 0) throw new IOException(Localization.Text("Не удалось скрыть виртуальный монитор."));
                }
                displayActivated = false;
                sessionDisplay = null;
                Status(Localization.Text("Виртуальный монитор скрыт из параметров дисплея Windows."));
            }
            catch (Exception error) { Status(error.Message); }
            finally { busy = false; UpdateDriver(); Buttons(); }
        }

        async Task EnableSessionDriver()
        {
            string signal = Guid.NewGuid().ToString("N");
            using (var ready = MonitorApkFirewall.CreateControlEvent(@"Local\Karina.MonitorReady." + signal, EventWaitHandleRights.Modify))
            using (var parent = Process.GetCurrentProcess())
            {
                driverStop = MonitorApkFirewall.CreateControlEvent(@"Local\Karina.MonitorStopped." + signal, EventWaitHandleRights.Synchronize);
                string arguments = Protocol.Arguments(new[] { "--monitor-driver-session", parent.Id.ToString(),
                    parent.StartTime.ToUniversalTime().Ticks.ToString(), signal });
                driverWorker = Process.Start(new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, arguments)
                { UseShellExecute = true, Verb = "runas" });
                bool enabled = await Task.Run(() =>
                {
                    var timer = Stopwatch.StartNew();
                    while (!driverWorker.HasExited && timer.ElapsedMilliseconds < 12000)
                        if (ready.WaitOne(100)) return true;
                    return false;
                });
                if (!enabled) throw new IOException(Localization.Text("Windows не включила драйвер виртуального монитора."));
            }
        }

        async Task DisableSessionDriver()
        {
            if (driverStop == null) return;
            driverStop.Set();
            try
            {
                if (driverWorker == null) return;
                var worker = driverWorker;
                if (!await Task.Run(() => worker.WaitForExit(12000)) || worker.ExitCode != 0 && VirtualMonitorDriver.Enabled)
                    throw new IOException(Localization.Text("Драйвер виртуального монитора остался включён. Нажмите «Скрыть виртуальный монитор»."));
            }
            finally
            {
                if (driverWorker != null) driverWorker.Dispose();
                driverWorker = null;
                driverStop.Dispose();
                driverStop = null;
            }
        }
        Task Start() { return StartMonitor(false); }

        async Task StartMonitor(bool resume)
        {
            if (busy || installingApk || server != null || sessionDisplay != null || displayActivated || (resume && interruptedSession == null)) return;
            busy = true; Buttons();
            Exception failure = null;
            try
            {
                if (resume)
                {
                    var previous = interruptedSession;
                    Status(Localization.Text("Ищем ") + previous.Device.Model + "…");
                    var devices = await Commands.ListDevices(adb, CancellationToken.None);
                    var available = devices.FirstOrDefault(d => d.Ready && d.SameConnection(previous.Device));
                    if (available == null)
                    {
                        Status(Localization.Text("Подключите ") + previous.Device.Model + Localization.Text(" снова по ") + (previous.Device.Wireless ? "Wi-Fi" : "USB") + Localization.Text(" и нажмите «Возобновить»."));
                        busy = false; Buttons();
                        return;
                    }
                    Get<ComboBox>("MonitorTransport").SelectedIndex = available.Wireless ? 1 : 0;
                    var selector = Get<ComboBox>("MonitorDevices");
                    selector.ItemsSource = devices.Where(d => d.Ready).ToList();
                    selector.SelectedItem = available;
                    Get<ComboBox>("MonitorQuality").SelectedIndex = previous.SafeRetry ? 0 : previous.Quality;
                    Get<ComboBox>("MonitorFps").SelectedIndex = previous.SafeRetry ? 0 : previous.FrameRate;
                    if(previous.SafeRetry)Get<CheckBox>("MonitorCompatibility").IsChecked=true;
                    Get<CheckBox>("MonitorTouch").IsChecked = previous.Touch;
                    Get<CheckBox>("MonitorAudio").IsChecked = previous.Audio;
                }
                activeDevice=Get<ComboBox>("MonitorDevices").SelectedItem as Device;
                if(activeDevice==null)throw new IOException(Localization.Text("Подключите телефон по USB или QR-коду и выберите его в списке."));
                bool wifi=Get<ComboBox>("MonitorTransport").SelectedIndex==1;
                if(activeDevice.Wireless!=wifi)throw new IOException(Localization.Text("Выберите телефон с соответствующим подключением USB или Wi-Fi."));
                var settings = new MonitorSession
                {
                    Device = activeDevice,
                    Quality = Get<ComboBox>("MonitorQuality").SelectedIndex,
                    FrameRate = Get<ComboBox>("MonitorFps").SelectedIndex,
                    Touch = Get<CheckBox>("MonitorTouch").IsChecked == true,
                    Audio = Get<CheckBox>("MonitorAudio").IsChecked == true
                };
                string apk=MonitorApkPath,ffmpeg=Path.Combine(runtime,"ffmpeg.exe");
                if(!File.Exists(apk)||!File.Exists(ffmpeg))throw new IOException(Localization.Text("В сборке нет нативного Android-клиента или кодировщика. Распакуйте всю новую сборку Karina."));
                settings.Options=Options();
                if(!settings.Options.Duplicate && !VirtualMonitorDriver.Installed)throw new IOException(Localization.Text("Сначала нажмите «Установить компонент монитора». Браузер и ручная трансляция экрана не используются."));
                Status(Localization.Text("Определяем размер экрана телефона…"));
                var info=await DeviceCapabilities.Read(adb,activeDevice.Serial,CancellationToken.None);
                var resolution=MonitorResolution.ForDevice(info.Width,info.Height,settings.Quality);
                settings.Landscape=resolution;
                if(info.ApiLevel>0&&info.ApiLevel<26)throw new IOException(Localization.Text("Karina требует Android 8.0 или новее. На устройстве Android ")+info.AndroidVersion+".");
                Status(Localization.Text("Проверяем версию Karina на телефоне…"));
                await AndroidMonitorClient.EnsureInstalled(adb, activeDevice.Serial, apk, () =>
                    Status(Localization.Text("Устанавливаем Karina. Разблокируйте телефон и подтвердите установку, если появится запрос…")));
                if(wifi && Reconnect!=null)
                {
                    var id=await new FileTransfer(adb,activeDevice.Serial).VerifiedSerial(CancellationToken.None);
                    if(id!=null)
                    {
                        settings.Phone=new SavedPhone{Id=id};
                        settings.Phone.RememberTransport(activeDevice);
                    }
                }
                recoveries=0;
                await Configure(settings);
                await Connect(settings);
            }
            catch (Exception error) { failure = error; }
            if (failure != null)
            {
                string message = failure.Message;
                try { await Cleanup(); }
                catch (Exception cleanup) { message += "\n" + cleanup.Message; }
                Status(message);
            }
            busy = false; Buttons();
            if (server != null) await EndOnDisconnect(server);
        }
        async Task Configure(MonitorSession settings)
        {
            var options=settings.Options;
            string ffmpeg=Path.Combine(runtime,"ffmpeg.exe");
            Status(Localization.Text("Проверяем декодер Android, скорость подключения и кодировщик…"));
            ScreenChoice primary=ScreenChoice.Read().First(s=>s.Primary);
            if(options.Duplicate)
            {
                if(VirtualMonitorDriver.IsVirtualScreen(primary.DeviceName))throw new IOException(Localization.Text("Выберите физический экран основным в Windows."));
                int limit=settings.Quality==0?1280:settings.Quality==1?1920:Math.Max(settings.Landscape.Width,settings.Landscape.Height);
                var b=primary.Bounds;
                double ratio=Math.Min(1,limit/(double)Math.Max(b.Width,b.Height));
                settings.Landscape=new System.Drawing.Size((int)(b.Width*ratio)/2*2,(int)(b.Height*ratio)/2*2);
                MonitorResolution.Validate(settings.Landscape.Width,settings.Landscape.Height,30);
                int physical=VirtualMonitorDriver.Frequency(primary.DeviceName);
                options.DisplayLimit=physical>0?physical+1:60;
            }
            var candidate=settings.Landscape;
            while(!await options.Probe(adb,activeDevice.Serial,ffmpeg,candidate,settings.Audio))
            {
                int edge=Math.Max(candidate.Width,candidate.Height);
                if(settings.Quality!=2 || edge<=1280)
                    throw new IOException(options.Supported.Length==0?
                        Localization.Text("Декодер Android не поддерживает этот размер. Выберите HD или Full HD."):
                        Localization.Text("Не удалось подобрать частоту. Попробуйте HD, авто, USB или выключите звук."));
                var smaller=MonitorResolution.ForDevice(settings.Landscape.Width,settings.Landscape.Height,edge>1920?1:0);
                candidate=settings.Landscape.Width>=settings.Landscape.Height?smaller:new System.Drawing.Size(smaller.Height,smaller.Width);
            }
            if(options.Duplicate)
            {
                settings.Source=primary;
                return;
            }
            var resolution=options.Size;
            int fps=options.Rate;
            var point=options.Layout(ScreenChoice.Read().Where(s=>!VirtualMonitorDriver.IsVirtualScreen(s.DeviceName)).ToArray());
            if(driverWorker==null)
            {
                Status(Localization.Text("Подготавливаем виртуальный монитор. Подтвердите запрос Windows."));
                await EnableSessionDriver();
            }
            Status(Localization.Text("Настраиваем виртуальный монитор Windows: ")+resolution.Width+" × "+resolution.Height+"…");
            displayActivated=true;
            using(var preserve=VirtualMonitorDriver.PreservePhysicalModes())
            {
                await EnsureResolution(resolution.Width,resolution.Height,fps);
                VirtualMonitorDriver.Attach(resolution.Width,resolution.Height,fps);
                ScreenChoice screen=null;
                for(int i=0;i<30;i++){screen=VirtualMonitorDriver.Screens().FirstOrDefault();if(screen!=null)break;await Task.Delay(200);}
                if(screen==null)throw new IOException(Localization.Text("Не найден виртуальный монитор. Физические экраны передаваться не будут."));
                sessionDisplay=screen.DeviceName;
                VirtualMonitorDriver.SetMode(sessionDisplay,resolution.Width,resolution.Height,fps,point);
                for(int i=0;i<30;i++)
                {
                    await Task.Delay(100);
                    screen=VirtualMonitorDriver.Screens().FirstOrDefault(s=>s.DeviceName==sessionDisplay);
                    if(screen==null || screen.Bounds!=new System.Drawing.Rectangle(point,resolution) ||
                        Math.Abs(VirtualMonitorDriver.Frequency(sessionDisplay)-fps)>1)continue;
                    if(!DisplayTopology.SetScale(sessionDisplay,options.Scale))
                        throw new IOException(Localization.Text("Этот масштаб недоступен. Выберите текущий масштаб Windows."));
                    settings.Source=screen;
                    return;
                }
                throw new IOException(Localization.Text("Windows не подтвердила расположение, размер или частоту монитора."));
            }
        }

        async Task Connect(MonitorSession settings)
        {
            var options=settings.Options;
            string ffmpeg=Path.Combine(runtime,"ffmpeg.exe"),codec=options.Codec;
            var screen=settings.Source;
            var resolution=options.Size;
            int fps=options.Rate;
            if(!VirtualMonitorDriver.HasBounds(screen) || (!options.Duplicate && !VirtualMonitorDriver.IsVirtualScreen(screen.DeviceName)))
                throw new IOException(Localization.Text("Расположение экрана изменилось. Перезапустите монитор."));
            var capture=options.Gpu!=null || options.Compatibility?null:
                await NativeMonitorEncoder.SelectCapture(ffmpeg,codec,screen,resolution.Width,resolution.Height,fps);
            if(settings.Touch)injection=new MonitorInput(screen.Bounds,options.Trackpad,options.Pen);
            server=new NativeMonitorServer(ffmpeg,codec,screen,resolution.Width,resolution.Height,fps,settings.Audio,async frame=>
            {
                if(injection!=null)await window.Dispatcher.InvokeAsync(()=>
                {
                    if (!VirtualMonitorDriver.HasBounds(screen)) throw new IOException(Localization.Text("Расположение экрана изменилось. Перезапустите монитор."));
                    if (injection != null) injection.Apply(frame);
                });
            },async()=>{if(injection!=null)await window.Dispatcher.InvokeAsync(()=>injection.Cancel());},false,capture);
            server.Options=options;
            server.Log=(message,level)=>{
                if(Diagnostics!=null)window.Dispatcher.BeginInvoke(new Action(()=>Diagnostics.Append(message,level)));
            };
            server.Start();
            var reverse=await Commands.Run(adb,8000,"-s",activeDevice.Serial,"reverse","--no-rebind","tcp:"+server.Port,"tcp:"+server.Port);
            if(reverse.ExitCode!=0)throw new IOException(Localization.Text("Не удалось создать туннель монитора. ")+reverse.Combined);reversePort=server.Port;
            var launch=await Commands.Run(adb,10000,"-s",activeDevice.Serial,"shell","am","start","-n","ru.morror.monitor/.MonitorActivity","--ez","texture",options.Compatibility?"true":"false","--ei","orientation",options.Orientation.ToString(),"--ei","port",server.Port.ToString(),"--es","token",server.Token);
            if(launch.ExitCode!=0||launch.Combined.Contains("Error"))throw new IOException(Localization.Text("Не удалось открыть Karina на телефоне."));
            activeSettings = settings;identified=false;Preview();
            interruptedSession = null;
            if (Diagnostics != null)
            {
                Diagnostics.Start(Localization.Text("Второй экран") + " · " + activeDevice.Label,
                    resolution.Width + " × " + resolution.Height + " · H.264", fps, true, server);
                Diagnostics.Append(Localization.Text("Запуск трансляции: ") + Diagnostics.SecondScreen.Name);
            }
            clientDeadline=DateTime.UtcNow.AddSeconds(20);timer.Start();Status(server.Status);
        }

        async Task Restart(bool reconnect)
        {
            if(busy || server==null || activeSettings==null)return;
            var settings=activeSettings;
            bool streamStopped=false;
            string message=null;
            busy=true;Buttons();
            try
            {
                var next=reconnect || server.Rotate?settings.Options:Options();
                next.ForcedOrientation=server.Rotate?(next.Size.Width>next.Size.Height?1:0):-1;
                if(!reconnect && !server.Rotate && !next.Duplicate)
                {
                    next.Size=settings.Options.Size;
                    if(next.Orientation!=2 && (next.Orientation==1)!=(next.Size.Height>next.Size.Width))
                        next.Size=new System.Drawing.Size(next.Size.Height,next.Size.Width);
                    next.Layout(ScreenChoice.Read().Where(s=>!VirtualMonitorDriver.IsVirtualScreen(s.DeviceName)).ToArray());
                }
                streamStopped=true;
                await Cleanup(true);
                if(reconnect)
                {
                    Status(Localization.Text("Wi-Fi прерван. Восстанавливаем соединение…"));
                    using(var pending=new CancellationTokenSource(16000))
                    {
                        recovery=pending;Buttons();
                        Device found=null;
                        for(int i=0;i<4 && found==null;i++)
                        {
                            await Task.Delay(1000+i*500,pending.Token);
                            if(settings.Phone!=null && Reconnect!=null)
                                found=await Reconnect(settings.Phone,pending.Token);
                            else
                            {
                                var devices=await Commands.ListDevices(adb,pending.Token);
                                found=devices.FirstOrDefault(d=>d.Ready && d.SameConnection(activeDevice));
                            }
                        }
                        pending.Token.ThrowIfCancellationRequested();
                        if(found==null)throw new IOException(Localization.Text("Не удалось восстановить исходное подключение Wi-Fi."));
                        settings.Device=activeDevice=found;
                        Get<ComboBox>("MonitorDevices").ItemsSource=new[]{found};
                        Get<ComboBox>("MonitorDevices").SelectedItem=found;
                        recovery=null;Buttons();
                    }
                }
                else
                {
                    settings.Options=next;
                    await Configure(settings);
                }
                await Connect(settings);
            }
            catch(Exception error)
            {
                recovery=null;
                if(streamStopped)interruptedSession=settings;
                message=error is OperationCanceledException?Localization.Text("Не удалось восстановить исходное подключение Wi-Fi."):error.Message;
            }
            if(message!=null)
            {
                if(streamStopped)try{await Cleanup();}catch(Exception extra){message+="\n"+extra.Message;}
                Status(message);
            }
            busy=false;Buttons();
        }

        async Task EndOnDisconnect(NativeMonitorServer session)
        {
            await session.Completion;
            if (server == session) await CheckSession();
        }
        async Task CheckSession()
        {
            if(server==null||busy)return;
            bool ended=server.Completion.IsCompleted;
            if(!ended && server.Rotate){await Restart(false);return;}
            if(ended && server.TransportLost && !server.UserExit && !server.FrameTimeout && activeSettings!=null &&
                activeSettings.Options!=null && activeSettings.Options.Wireless && recoveries<2)
            {
                recoveries++;await Restart(true);return;
            }
            if(!ended&&(server.HasClient||DateTime.UtcNow<clientDeadline))
            {
                if(activeSettings!=null && activeSettings.Source!=null && !VirtualMonitorDriver.HasBounds(activeSettings.Source))
                {
                    await Stop();
                    Status(Localization.Text("Расположение экрана изменилось. Перезапустите монитор."));
                    return;
                }
                if(!identified && server.RenderedFrames>0 && sessionDisplay!=null){identified=true;Identify(true);}
                string status = server.Status;
                if (server.SustainedLowFps)
                    status += activeDevice != null && activeDevice.Wireless
                        ? Localization.Text("\nЧастота кадров снизилась. Попробуйте USB или меньшее разрешение при следующем запуске.")
                        : Localization.Text("\nЧастота кадров снизилась. Попробуйте меньшее разрешение при следующем запуске.");
                Status(status);
                return;
            }
            bool safeRetry = ended && (server.FrameTimeout || server.VideoFailed);
            string message=ended?(server.TransportLost ? Localization.Text("Устройство отключено. ") : "")+server.Status:Localization.Text("Android-клиент не подключился за 20 секунд. Разблокируйте устройство и повторите запуск.");
            if (Diagnostics != null) Diagnostics.Append(message, safeRetry || !ended ? 2 : 1);
            busy=true;Buttons();
            bool transportLost=server.TransportLost;
            bool duplicate=activeSettings!=null && activeSettings.Options!=null && activeSettings.Options.Duplicate;
            interruptedSession = server.UserExit?null:activeSettings;
            if (interruptedSession != null) interruptedSession.SafeRetry = safeRetry;
            try
            {
                await Cleanup();
                Status(message + (duplicate?"":Localization.Text(" Виртуальный монитор отключён.")) + (interruptedSession == null || safeRetry || !transportLost ? "" : Localization.Text(" Подключите телефон снова и нажмите «Возобновить».")));
            }
            catch(Exception error){Status(message+"\n"+error.Message);}
            finally{busy=false;Buttons();}
        }
        async Task EnsureResolution(int width,int height,int fps)
        {
            if(VirtualMonitorDriver.SupportsMode(width,height,fps))return;
            Status(Localization.Text("Добавляем разрешение ")+width+" × "+height+Localization.Text(" для этого устройства. Подтвердите запрос Windows; для уже добавленных размеров он больше не нужен."));
            try
            {
                using(var configure=Process.Start(new ProcessStartInfo(Assembly.GetExecutingAssembly().Location,Protocol.Arguments(new[]{"--configure-monitor-mode",width.ToString(),height.ToString(),fps.ToString()})){UseShellExecute=true,Verb="runas"}))
                {await Task.Run(()=>configure.WaitForExit());if(configure.ExitCode!=0)throw new IOException(Localization.Text("Windows не добавила разрешение устройства. Проверьте сообщение компонента монитора."));}
            }
            catch(System.ComponentModel.Win32Exception){throw new IOException(Localization.Text("Добавление разрешения отменено. Разрешите изменение компонента монитора для работы на весь экран устройства."));}
            for(int i=0;i<60;i++)
            {
                try{if(VirtualMonitorDriver.SupportsMode(width,height,fps))return;}catch(IOException){}
                await Task.Delay(200);
            }
            throw new IOException(Localization.Text("Драйвер пока не сообщил новый размер экрана. Перезагрузите ПК и повторите запуск."));
        }
        async Task Cleanup(bool keepDisplay=false)
        {
            timer.Stop();Exception failure=null;
            activeSettings = null;
            var ending=server;server=null;
            if (Diagnostics != null) Diagnostics.End(Diagnostics.SecondScreen);
            try{if(ending!=null)await ending.Stop();}catch(Exception error){failure=error;}
            try{if(injection!=null){injection.Cancel();await Task.Delay(80);injection.Dispose();}}catch(Exception error){failure=error;}finally{injection=null;}
            if(reversePort!=0&&activeDevice!=null){int port=reversePort;reversePort=0;await AndroidMonitorClient.CloseDownloadTunnel(adb,activeDevice.Serial,port);}
            if(keepDisplay && failure==null)return;
            // A failed attach can leave an active path before sessionDisplay is known.
            string display=sessionDisplay;
            try
            {
                if(display!=null||displayActivated)
                {
                    for(int attempt=0;attempt<3;attempt++)
                    {
                        if(display==null)VirtualMonitorDriver.DetachIdleScreens();
                        else VirtualMonitorDriver.Detach(display);
                        if(!VirtualMonitorDriver.Screens().Any(s=>display==null||s.DeviceName==display))break;
                        if(attempt==2)throw new IOException(Localization.Text("Windows оставила виртуальный монитор активным. Нажмите «Стоп», чтобы повторить отключение."));
                        await Task.Delay(200);
                    }
                }
                displayActivated=false;sessionDisplay=null;
            }
            catch(Exception error){sessionDisplay=display;failure=error;}
            try
            {
                await DisableSessionDriver();
                if (!VirtualMonitorDriver.Enabled)
                {
                    displayActivated = false;
                    sessionDisplay = null;
                }
            }
            catch (Exception error) { failure = error; }
            UpdateDriver();
            if(failure!=null)throw failure;
        }
        async Task Stop(){if(recovery!=null){recovery.Cancel();return;}if(busy)return;if(server!=null)interruptedSession=null;busy=true;Buttons();try{await Cleanup();Status(Localization.Text("Монитор остановлен. Туннель и сенсорное управление отключены."));}catch(Exception error){Status(error.Message);}finally{busy=false;Buttons();}}
    }
}
