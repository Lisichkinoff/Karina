using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace Karina
{
    internal sealed class SendFilesDialog
    {
        internal const string LaunchArgument = "--send-files";
        readonly string adb;
        readonly TransferHistory history;
        List<LocalTransferItem> pending = new List<LocalTransferItem>();
        int skipped;
        readonly Window window;
        readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        CancellationTokenSource sending;
        bool busy, closeAfterSend, attempted;

        sealed class Recipient
        {
            internal Device Device;
            internal FileTransfer Transfer;
            internal string FolderKey, Folder = "";
            public string Label { get { return Device.Label + (Device.Model == Device.Serial ? "" : "  ·  " + Device.Serial); } }
        }

        internal SendFilesDialog(string adb, IEnumerable<string> paths, TransferHistory history = null)
        {
            this.adb = adb;
            this.history = history;
            var requested = paths.ToArray();
            var assembly = Assembly.GetExecutingAssembly();
            window = LocalizedXaml.Load<Window>("SendFilesWindow.xaml");
            var theme = LocalizedXaml.Load<Window>("MainWindow.xaml");
            window.Resources.MergedDictionaries.Add(theme.Resources);
            theme.Close();
            using (var resource = assembly.GetManifestResourceStream("Karina.ico"))
                window.Icon = new IconBitmapDecoder(resource, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad)
                    .Frames.OrderByDescending(frame => frame.PixelWidth).First();
            var area = SystemParameters.WorkArea;
            window.MinWidth = Math.Min(window.MinWidth, area.Width);
            window.MinHeight = Math.Min(window.MinHeight, area.Height);
            window.Width = Math.Min(window.Width, area.Width);
            window.Height = Math.Min(window.Height, area.Height);
            WindowFrame.Bind(window, Get<Border>("WindowFrame"), Get<Button>("SendMinimize"),
                Get<Button>("SendMaximize"), Get<Button>("SendTitleClose"));
            window.Loaded += async (s, e) => await Initialize(requested);
            Get<Button>("SendRefresh").Click += async (s, e) => await Refresh();
            Get<Button>("SendStart").Click += async (s, e) => await Send();
            Get<Button>("SendClose").Click += (s, e) => window.Close();
            Get<Button>("SendCancel").Click += (s, e) => CancelSend();
            Get<Button>("SendChooseFolder").Click += (s, e) => ChooseDestination();
            Get<ComboBox>("SendDevice").SelectionChanged += async (s, e) =>
            {
                UpdateButtons();
                if (!busy && pending.Count != 0) await LoadDestination();
            };
            window.Closing += (s, e) =>
            {
                if (sending == null) return;
                e.Cancel = true;
                closeAfterSend = true;
                CancelSend();
            };
            window.Closed += (s, e) => lifetime.Cancel();
            UpdatePending();
            UpdateButtons();
        }

        internal static void Run(IEnumerable<string> paths)
        {
            using (var guard = new Mutex(false, @"Local\Karina.SendFiles"))
            {
                try
                {
                    if (AppUpdate.IsInstalling())
                    {
                        MessageBox.Show(Localization.Text("Karina обновляется. Повторите отправку после установки."), "Karina");
                        return;
                    }
                    var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    var dialog = new SendFilesDialog(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "runtime", "adb.exe"),
                        paths, TransferHistory.ForCurrentUser());
                    application.MainWindow = dialog.window;
                    dialog.window.Closed += (s, e) => application.Shutdown();
                    application.Run(dialog.window);
                }
                catch (Exception error)
                {
                    MessageBox.Show(Localization.Text("Не удалось открыть отправку файлов.\n") + error.Message, "Karina");
                    Environment.ExitCode = 1;
                }
            }
        }

        T Get<T>(string name) where T : class { return (T)window.FindName(name); }
        void Status(string message) { Get<TextBlock>("SendStatus").Text = message; }

        async Task Initialize(string[] paths)
        {
            busy = true;
            UpdateButtons();
            Status(Localization.Text("Собираем файлы и папки…"));
            try
            {
                int ignored = 0;
                pending = await Task.Run(() => LocalTransferItem.Expand(paths, lifetime.Token, out ignored));
                skipped = ignored;
                UpdatePending();
            }
            catch (OperationCanceledException) { return; }
            catch (Exception error) { Status(error.Message); return; }
            finally { busy = false; UpdateButtons(); }
            await Refresh();
        }

        void UpdatePending()
        {
            Get<ListBox>("SendList").ItemsSource = pending.ToArray();
            Get<TextBlock>("SendCount").Text = Localization.Text("К отправке: ") + pending.Count + (skipped == 0 ? "" : Localization.Text(" · Пропущено недоступных элементов: ") + skipped);
        }

        void UpdateButtons()
        {
            var selector = Get<ComboBox>("SendDevice");
            selector.IsEnabled = !busy && pending.Count != 0;
            Get<Button>("SendRefresh").IsEnabled = !busy && pending.Count != 0;
            var recipient = selector.SelectedItem as Recipient;
            bool ready = !busy && pending.Count != 0 && recipient != null && recipient.FolderKey != null;
            Get<Button>("SendStart").IsEnabled = Get<Button>("SendChooseFolder").IsEnabled = ready;
            Get<Button>("SendStart").Content = attempted && pending.Count != 0 ? Localization.Text("Повторить оставшиеся") : Localization.Text("Отправить");
        }

        void ShowRecipientHint()
        {
            var selector = Get<ComboBox>("SendDevice");
            Status(selector.Items.Count == 0
                ? Localization.Text("Подключите Android к Karina и разрешите отладку. Затем нажмите «Обновить».")
                : selector.SelectedItem == null ? Localization.Text("Выберите телефон, на который нужно отправить файлы.")
                : Localization.Text("Выберите папку назначения и нажмите «Отправить»."));
        }

        async Task LoadDestination()
        {
            var selector = Get<ComboBox>("SendDevice");
            var recipient = selector.SelectedItem as Recipient;
            var label = Get<TextBlock>("SendDestination");
            label.Text = recipient == null ? Localization.Text("Папка на телефоне") : Localization.Text("Читаем настройки папки…");
            try
            {
                if (recipient != null && recipient.FolderKey == null)
                {
                    recipient.FolderKey = await recipient.Transfer.FolderKey(lifetime.Token);
                    recipient.Folder = TransferFolderDialog.Read(recipient.FolderKey);
                }
                if (lifetime.IsCancellationRequested || selector.SelectedItem != recipient) return;
                if (recipient != null) label.Text = TransferFolderDialog.Describe(recipient.Folder);
                if (!attempted) ShowRecipientHint();
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { Status(error.Message); }
            finally { UpdateButtons(); }
        }

        void ChooseDestination()
        {
            var recipient = Get<ComboBox>("SendDevice").SelectedItem as Recipient;
            if (busy || recipient == null || recipient.FolderKey == null) return;
            string chosen = TransferFolderDialog.Choose(window, recipient.Transfer, recipient.Folder);
            if (chosen == null) return;
            recipient.Folder = chosen;
            TransferFolderDialog.Remember(recipient.FolderKey, chosen);
            Get<TextBlock>("SendDestination").Text = TransferFolderDialog.Describe(chosen);
        }

        async Task Refresh()
        {
            if (busy) return;
            if (pending.Count == 0) { Status(Localization.Text("Выберите доступные файлы или папки в Проводнике.")); return; }
            busy = true; UpdateButtons(); Status(Localization.Text("Ищем Android-устройства…"));
            var selector = Get<ComboBox>("SendDevice");
            var previous = selector.SelectedItem as Recipient;
            try
            {
                var devices = await Commands.ListDevices(adb, lifetime.Token);
                var recipients = devices.Where(device => device.Ready).Select(device => previous != null && device.SameConnection(previous.Device)
                    ? previous : new Recipient { Device = device, Transfer = new FileTransfer(adb, device, history) }).ToList();
                selector.ItemsSource = recipients;
                selector.SelectedItem = recipients.FirstOrDefault(item => previous != null && item.Device.SameConnection(previous.Device))
                    ?? (recipients.Count == 1 ? recipients[0] : null);
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                selector.ItemsSource = null;
                Status(error.Message);
            }
            finally { busy = false; UpdateButtons(); }
            if (!lifetime.IsCancellationRequested) await LoadDestination();
        }

        async Task Send()
        {
            var recipient = Get<ComboBox>("SendDevice").SelectedItem as Recipient;
            if (busy || recipient == null || recipient.FolderKey == null || pending.Count == 0) return;
            var progress = Get<ProgressBar>("SendProgress");
            var cancel = Get<Button>("SendCancel");
            var close = Get<Button>("SendClose");
            var queue = new TransferQueue(pending.Select(item => new TransferJob(item.Name, item.Bytes, async (token, report) =>
            {
                await recipient.Transfer.Push(item, recipient.Folder, token, report);
                pending.Remove(item);
                UpdatePending();
            })));
            using (var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token))
            {
                sending = cancellation;
                busy = true; UpdateButtons();
                progress.IsIndeterminate = true;
                progress.Value = 0;
                progress.Visibility = cancel.Visibility = Visibility.Visible;
                cancel.IsEnabled = true;
                close.Visibility = Visibility.Collapsed;
                Status(Localization.Text("Проверяем подключение к ") + recipient.Device.Model + "…");
                try
                {
                    var devices = await Commands.ListDevices(adb, cancellation.Token);
                    if (!devices.Any(device => device.Ready && device.SameConnection(recipient.Device)))
                        throw new IOException(Localization.Text("Получатель недоступен. Переподключите его и нажмите «Обновить»."));
                    string state = Path.Combine(Path.GetDirectoryName(StreamSettings.UserPath), "FolderSync");
                    recipient.Transfer.Flow = queue.Flow = new TransferFlow(FolderSync.ExplorerBandwidth(state));
                    recipient.Transfer.KeepBoth = path => TransferFolderDialog.ConfirmKeepBoth(window, path);
                    await queue.Run(cancellation.Token, progress, Status);
                    Status(Localization.Text("Отправлено ") + queue.Summary + Localization.Text(" на ") + recipient.Device.Model + ". " +
                        TransferFolderDialog.Describe(recipient.Folder));
                }
                catch (OperationCanceledException)
                {
                    Status(Localization.Text("Отправка отменена. Отправлено ") + queue.Summary + ".");
                }
                catch (Exception error)
                {
                    Status(Localization.Text("Отправлено ") + queue.Summary + ". «" + queue.CurrentName + "»\n" + error.Message);
                }
                finally
                {
                    sending = null;
                    attempted = pending.Count != 0;
                    busy = false;
                    cancel.Visibility = progress.Visibility = Visibility.Collapsed;
                    close.Visibility = Visibility.Visible;
                    UpdateButtons();
                    if (closeAfterSend) window.Close();
                }
            }
        }

        void CancelSend()
        {
            if (sending == null) return;
            Get<Button>("SendCancel").IsEnabled = false;
            sending.Cancel();
        }
    }
}
