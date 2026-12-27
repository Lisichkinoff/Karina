using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Karina
{
    internal sealed class QrFileDialog
    {
        readonly Window window;
        readonly TransferHistory history;
        readonly Action<List<string>> received;
        readonly DispatcherTimer timer;
        string folder = FileTransfer.ReceiveFolder();
        QrFileReceiver receiver;
        EventWaitHandle firewallStop;
        CancellationTokenSource selecting;
        int version;
        bool closed;

        internal QrFileDialog(Window owner, TransferHistory history, Action<List<string>> received)
        {
            this.history = history;
            this.received = received;
            window = LocalizedXaml.Load<Window>("QrFileWindow.xaml");
            window.Resources = owner.Resources;
            window.Owner = owner;
            window.Icon = owner.Icon;
            WindowFrame.Bind(window, Get<Border>("WindowFrame"), Get<Button>("TitleClose"));
            var networks = Get<ComboBox>("Network");
            networks.ItemsSource = ScreenNetwork.Read();
            networks.SelectedIndex = networks.Items.Count == 0 ? -1 : 0;
            networks.SelectionChanged += async (sender, args) => await Renew();
            Get<Button>("Renew").Click += async (sender, args) =>
            {
                if (networks.SelectedItem != null) await Renew();
                else
                {
                    networks.ItemsSource = ScreenNetwork.Read();
                    if (networks.Items.Count != 0) networks.SelectedIndex = 0;
                }
            };
            Get<Button>("Close").Click += (sender, args) => window.Close();
            Get<Button>("AllowNetwork").Click += async (sender, args) => await AllowNetwork();
            Get<TextBlock>("Destination").Text = folder;
            Get<Button>("ChooseFolder").Click += (sender, args) =>
            {
                using (var picker = new System.Windows.Forms.FolderBrowserDialog { SelectedPath = folder })
                {
                    if (picker.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
                    folder = picker.SelectedPath;
                    Get<TextBlock>("Destination").Text = folder;
                    if (receiver != null) receiver.SetDestination(folder);
                }
            };
            Get<Button>("CancelBatch").Click += (sender, args) =>
            {
                if (selecting != null) selecting.Cancel();
                if (receiver != null) receiver.CancelOutgoing();
                Status(Localization.Text("Передача отменена."));
                UpdateControls();
            };
            Get<Button>("SendFiles").Click += async (sender, args) =>
            {
                var picker = new Microsoft.Win32.OpenFileDialog { Multiselect = true };
                if (picker.ShowDialog(window) == true) await Queue(picker.FileNames);
            };
            Get<Button>("SendFolder").Click += async (sender, args) =>
            {
                using (var picker = new System.Windows.Forms.FolderBrowserDialog { ShowNewFolderButton = false })
                    if (picker.ShowDialog() == System.Windows.Forms.DialogResult.OK) await Queue(new[] { picker.SelectedPath });
            };
            window.DragOver += (sender, args) =>
            {
                args.Effects = CanQueue && args.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
                args.Handled = true;
            };
            window.Drop += async (sender, args) =>
            {
                args.Handled = true;
                var paths = args.Data.GetData(DataFormats.FileDrop) as string[];
                if (paths != null) await Queue(paths);
            };
            Get<Button>("OpenFolder").Click += (sender, args) =>
            {
                try { Directory.CreateDirectory(folder); using (Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true })) { } }
                catch (Exception error) { Status(error.Message); }
            };
            timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            timer.Tick += (sender, args) => UpdateControls();
            window.Loaded += async (sender, args) => await Renew();
            window.Closed += (sender, args) =>
            {
                closed = true;
                timer.Stop();
                if (selecting != null) selecting.Cancel();
                if (receiver != null) receiver.Dispose();
                StopFirewall();
            };
        }

        T Get<T>(string name) where T : class { return window.FindName(name) as T; }
        internal void Show() { window.ShowDialog(); }
        void Status(string message) { Get<TextBlock>("Status").Text = message; }
        bool CanQueue { get { return receiver != null && !receiver.HasOutgoing && selecting == null; } }

        async Task Queue(string[] paths)
        {
            if (!CanQueue) return;
            var session = receiver;
            var selection = new CancellationTokenSource();
            selecting = selection;
            UpdateControls();
            try
            {
                var items = await Task.Run(() =>
                {
                    int skipped;
                    var entries = LocalTransferItem.Expand(paths, selection.Token, out skipped, true);
                    if (skipped > 0) throw new IOException(Localization.Text("Некоторые выбранные файлы или папки недоступны."));
                    return entries;
                });
                selection.Token.ThrowIfCancellationRequested();
                if (closed || receiver != session) return;
                if (items.Count > QrFileProtocol.MaxEntries) Status(Localization.Text("Выберите до 1000 файлов и папок за раз."));
                else if (session.Queue(items)) Status(Localization.Text("Файлы готовы к отправке. Оставьте Karina открытой на телефоне."));
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { if (!closed && receiver == session) Status(error.Message); }
            finally
            {
                selecting = null;
                selection.Dispose();
                if (!closed) UpdateControls();
            }
        }

        async Task Renew()
        {
            int current = ++version;
            if (selecting != null) selecting.Cancel();
            if (receiver != null) receiver.Dispose();
            StopFirewall();
            receiver = null;
            timer.Stop();
            Get<Image>("Code").Source = null;
            Get<Button>("AllowNetwork").IsEnabled = false;
            Get<TextBlock>("Countdown").Text = "";
            var network = Get<ComboBox>("Network");
            UpdateControls();
            var selected = network.SelectedItem as ScreenNetwork;
            if (selected == null)
            {
                Status(Localization.Text("Локальная сеть не найдена. Подключите ПК к сети и нажмите «Новый QR-код»."));
                return;
            }
            Status(Localization.Text("Подготовка QR-кода…"));
            QrFileReceiver session = null;
            try
            {
                var progress = new Progress<string>(message =>
                {
                    if (closed || current != version) return;
                    Status(message);
                    UpdateControls();
                });
                var saved = new Progress<List<string>>(paths => { if (!closed && current == version) received(paths); });
                string initialFolder = folder;
                session = await Task.Run(() => new QrFileReceiver(selected.Address, initialFolder, history, progress, saved));
                if (closed || current != version) return;
                receiver = session;
                session.SetDestination(folder);
                Get<Image>("Code").Source = QrPairingDialog.Render(session.Code);
                Get<Button>("AllowNetwork").IsEnabled = true;
                Status(Localization.Text("Отсканируйте код на телефоне."));
                UpdateControls();
                timer.Start();
                await session.Completion;
                if (closed || current != version) return;
                Status(Localization.Text(session.IsPaired ? "QR-сессия завершена. Создайте новый код." : "QR-код истёк. Создайте новый код."));
            }
            catch (Exception error)
            {
                if (!closed && current == version)
                {
                    Trace.WriteLine(error);
                    Status(error.GetBaseException() is System.Security.Cryptography.CryptographicException ?
                        Localization.Text("Не удалось запустить защищённую передачу.") : error.Message);
                }
            }
            finally
            {
                if (session != null) session.Dispose();
                if (!closed && current == version)
                {
                    receiver = null;
                    timer.Stop();
                    StopFirewall();
                    Get<Button>("AllowNetwork").IsEnabled = false;
                    Get<Image>("Code").Source = null;
                    UpdateControls();
                    network.IsEnabled = Get<Button>("Renew").IsEnabled = true;
                }
            }
        }

        async Task AllowNetwork()
        {
            var session = receiver;
            if (session == null || firewallStop != null) return;
            var button = Get<Button>("AllowNetwork");
            button.IsEnabled = false;
            string id = Guid.NewGuid().ToString("N");
            try
            {
                using (var ready = MonitorApkFirewall.CreateControlEvent(MonitorApkFirewall.ReadyPrefix + id, EventWaitHandleRights.Modify))
                {
                    firewallStop = MonitorApkFirewall.CreateControlEvent(MonitorApkFirewall.StopPrefix + id, EventWaitHandleRights.Synchronize);
                    string arguments = Protocol.Arguments(new[] { "--allow-qr-files", id, session.Endpoint.Address.ToString(), session.Endpoint.Port.ToString() });
                    using (var worker = Process.Start(new ProcessStartInfo(typeof(QrFileDialog).Assembly.Location, arguments)
                    { UseShellExecute = true, Verb = "runas" }))
                    {
                        bool allowed = await Task.Run(() =>
                        {
                            for (int i = 0; i < 100 && !worker.HasExited; i++)
                                if (ready.WaitOne(100)) return true;
                            return false;
                        });
                        if (receiver != session || closed) return;
                        if (!allowed) throw new IOException(Localization.Text("Windows не добавила временное разрешение."));
                        if (!session.IsPaired) Status(Localization.Text("Доступ в локальной сети разрешён на время действия кода. Отсканируйте его снова."));
                    }
                }
            }
            catch (Exception error)
            {
                if (receiver != session || closed) return;
                StopFirewall();
                Status(error.Message);
                button.IsEnabled = true;
            }
        }

        void StopFirewall()
        {
            if (firewallStop == null) return;
            firewallStop.Set();
            firewallStop.Dispose();
            firewallStop = null;
        }

        void UpdateControls()
        {
            Get<Button>("SendFiles").IsEnabled = Get<Button>("SendFolder").IsEnabled = CanQueue;
            Get<Button>("CancelBatch").Visibility = CanQueue ? Visibility.Collapsed : Visibility.Visible;
            bool paired = receiver != null && receiver.IsPaired;
            if (paired) Get<Image>("Code").Source = null;
            Get<FrameworkElement>("PairingInstructions").Visibility = paired ? Visibility.Collapsed : Visibility.Visible;
            Get<ComboBox>("Network").IsEnabled = !paired;
            Get<Border>("PairingImage").Visibility = paired ? Visibility.Collapsed : Visibility.Visible;
            Get<FrameworkElement>("ConnectedPanel").Visibility = paired ? Visibility.Visible : Visibility.Collapsed;
            var remaining = receiver == null ? TimeSpan.Zero : receiver.ExpiresUtc - DateTime.UtcNow;
            Get<TextBlock>("Countdown").Text = paired || remaining <= TimeSpan.Zero ? "" :
                Localization.Text("Код действует ещё ") + remaining.ToString(@"m\:ss");
        }
    }
}
