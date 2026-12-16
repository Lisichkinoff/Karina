using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace Morror
{
    internal sealed class TransferPage
    {
        readonly Window owner;
        readonly FileTransfer transfer;
        readonly string receiveFolder;
        readonly Func<IDataObject> readClipboard;
        readonly List<string> clips = new List<string>();
        readonly Func<DataObject,CancellationToken,Task> writeClipboard = ClipboardData.Write;
        readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        bool busy, closed, loaded, restoringSelection;
        TransferReceipt lastSent;
        List<RemoteEntry> entries = new List<RemoteEntry>();
        List<RemoteEntry> filtered = new List<RemoteEntry>();
        readonly HashSet<RemoteEntry> selection = new HashSet<RemoteEntry>();
        CancellationTokenSource previews;
        CancellationTokenSource batch;
        TransferFolderDialog folderPicker;
        Func<Task> retryTransfer;
        string temporaryUpload, destinationFolder = "", destinationKey, lastReceivedFolder;
        int page;
        const int PageSize = 12;
        bool Details { get { return Get<ComboBox>("RemoteView").SelectedIndex == 1; } }
        int ItemsPerPage { get { return Details ? 30 : PageSize; } }
        string directory = "/sdcard/DCIM/Camera";
        internal UserControl Content { get; private set; }
        internal bool IsTransferring { get { return batch != null; } }
        T Get<T>(string name) where T : class { return Content.FindName(name) as T; }
        RemoteEntry Selected { get { return selection.Count == 1 ? selection.First() : null; } }

        internal TransferPage(Window owner, FileTransfer transfer, string model, string receiveFolder = null, Func<IDataObject> readClipboard = null)
        {
            this.owner = owner;
            this.transfer = transfer; this.receiveFolder = receiveFolder ?? FileTransfer.ReceiveFolder();
            this.readClipboard = readClipboard ?? (() => Clipboard.GetDataObject());
            Content = LocalizedXaml.Load<UserControl>("TransferPage.xaml");
            Get<TextBlock>("TransferDevice").Text = model;
            Get<Button>("RemoteRefresh").Click += async (s, e) => await Load(directory);
            Get<Button>("RemoteUp").Click += async (s, e) => await Load(directory == "/sdcard" ? directory : directory.Substring(0, directory.LastIndexOf('/')));
            Get<ComboBox>("RemoteFolder").SelectionChanged += async (s, e) => { if (loaded && !busy) await Load((string)((ComboBoxItem)Get<ComboBox>("RemoteFolder").SelectedItem).Tag); };
            Get<ListBox>("RemoteFiles").SelectionChanged += (s, e) =>
            {
                if (restoringSelection) return;
                selection.ExceptWith(e.RemovedItems.Cast<RemoteEntry>());
                selection.UnionWith(e.AddedItems.Cast<RemoteEntry>());
                UpdateButtons();
                UpdatePreview();
            };
            Get<Button>("ClearSelection").Click += (s, e) => { selection.Clear(); RestorePageSelection(); };
            Get<Button>("CancelBatch").Click += (s, e) =>
            {
                if (batch != null) batch.Cancel();
                Get<Button>("CancelBatch").IsEnabled = false;
            };
            Get<Button>("RetryBatch").Click += async (s, e) => { if (retryTransfer != null && !busy) await retryTransfer(); };
            Get<TextBox>("RemoteSearch").TextChanged += (s, e) => Filter();
            Get<ComboBox>("RemoteSort").SelectionChanged += (s, e) => Filter();
            Get<ComboBox>("RemoteView").SelectionChanged += (s, e) =>
            {
                var list = Get<ListBox>("RemoteFiles");
                list.ItemsPanel = (ItemsPanelTemplate)Content.Resources[Details ? "DetailsPanel" : "GalleryPanel"];
                list.ItemTemplate = (DataTemplate)Content.Resources[Details ? "DetailsFile" : "GalleryFile"];
                list.ItemContainerStyle = (Style)Content.Resources[Details ? "FileItem" : "GalleryItem"];
                Get<Grid>("DetailsHeader").Visibility = Details ? Visibility.Visible : Visibility.Collapsed;
                Filter();
            };
            Get<Button>("PreviousPage").Click += (s, e) => { if (page > 0) { page--; ShowPage(); } };
            Get<Button>("NextPage").Click += (s, e) => { if ((page + 1) * ItemsPerPage < filtered.Count) { page++; ShowPage(); } };
            Get<ListBox>("RemoteFiles").MouseDoubleClick += async (s, e) =>
            {
                var item = Get<ListBox>("RemoteFiles").SelectedItem as RemoteEntry;
                if (item != null && item.IsDirectory) await Load(item.Path);
            };
            Get<Button>("ReceiveClipboard").Click += async (s, e) => await Receive(true);
            Get<Button>("ReceiveSave").Click += async (s, e) => await Receive(false);
            Get<Button>("ReceiveScreen").Click += async (s, e) => await Operation(async () =>
            {
                string file = await transfer.Screenshot(this.receiveFolder, lifetime.Token);
                if (closed) return;
                await ClipboardTransfer.CopyFile(file); Status(Localization.Text("Снимок экрана скопирован. Нажмите Ctrl+V на ПК. Файл: ") + file);
            }, Localization.Text("Получаем снимок экрана телефона…"));
            Get<Button>("SendFile").Click += async (s, e) => await SendFile();
            Get<Button>("SendFolder").Click += async (s, e) => await SendFolder();
            Get<Button>("ChooseDestination").Click += (s, e) => ChooseDestination();
            Get<Button>("SendClipboardImage").Click += async (s, e) => await SendClipboard();
            Get<Button>("KeepClip").Click += (s,e) => KeepClip();
            Get<Button>("ClearClips").Click += (s,e) => ClearClips();
            Get<ComboBox>("Clips").SelectionChanged += (s,e) =>
            {
                int index = Get<ComboBox>("Clips").SelectedIndex;
                if (index >= 0 && index < clips.Count) Get<TextBox>("ClipText").Text = clips[index];
            };
            Get<Button>("CopyClip").Click += async (s,e) => await Operation(async () =>
            {
                string text = Get<TextBox>("ClipText").Text;
                if (text.Length == 0) throw new IOException(Localization.Text("Введите текст фрагмента."));
                var data = new DataObject();
                data.SetText(text);
                await writeClipboard(data, lifetime.Token);
                Status(Localization.Text("Текст скопирован."));
            }, "");
            Get<ListBox>("RemoteFiles").PreviewKeyDown += async (s,e) =>
            {
                if (busy || closed || System.Windows.Input.Keyboard.Modifiers != System.Windows.Input.ModifierKeys.Control) return;
                if (e.Key == System.Windows.Input.Key.C) { e.Handled = true; await Receive(true); }
                if (e.Key == System.Windows.Input.Key.V && !e.IsRepeat) { e.Handled = true; await SendClipboard(); }
            };
            Get<Button>("OpenSentFile").Click += async (s, e) => await Operation(async () => { await transfer.OpenOnPhone(lastSent, lifetime.Token); Status(Localization.Text("Файл открыт на телефоне. Если предложен выбор приложения, выберите просмотр фотографий.")); }, Localization.Text("Открываем файл на телефоне…"));
            Get<Button>("OpenReceivedFolder").Click += (s, e) =>
            {
                string path = lastReceivedFolder ?? this.receiveFolder;
                Directory.CreateDirectory(path);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
            };
            Content.PreviewDragOver += (s, e) =>
            {
                e.Effects = !busy && folderPicker == null && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
                e.Handled = true;
            };
            Content.Drop += async (s, e) =>
            {
                e.Handled = true;
                var files = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (files == null || busy || folderPicker != null) return;
                await QueueUpload(files);
            };
            Content.Loaded += async (s, e) =>
            {
                if (loaded || closed) return;
                loaded = true;
                await Load(directory);
            };
            Content.IsVisibleChanged += (s, e) =>
            {
                if (Content.IsVisible) StartPreviews();
                else if (previews != null) previews.Cancel();
            };
            UpdateButtons();
            UpdatePreview();
        }

        internal void Close()
        {
            if (closed) return;
            closed = true;
            ClearClips();
            lifetime.Cancel();
            if (folderPicker != null) folderPicker.Close();
            if (batch == null) ClearTemporaryUpload();
        }
        void Status(string value) { if (!closed) Get<TextBlock>("TransferStatus").Text = value; }
        void ResultTitle(string value, System.Windows.Media.Brush color)
        {
            if (closed) return;
            Get<TextBlock>("TransferResultTitle").Text = value;
            Get<TextBlock>("TransferResultTitle").Foreground = color;
        }
        void UpdateButtons()
        {
            if (closed) return;
            int fileCount = selection.Count(item => !item.IsDirectory);
            bool multiple = fileCount > 1;
            var copy = Get<Button>("ReceiveClipboard");
            copy.IsEnabled = !busy && selection.Count == fileCount && fileCount > 0;
            var save = Get<Button>("ReceiveSave");
            save.IsEnabled = !busy && fileCount > 0;
            save.Content = multiple ? Localization.Text("Сохранить файлы (") + fileCount + ")…" : Localization.Text("Сохранить…");
            Get<Button>("ClearSelection").Visibility = selection.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            Get<Button>("ClearSelection").IsEnabled = !busy;
            foreach (string name in new[] { "RemoteFolder", "RemoteFiles", "RemoteRefresh", "RemoteSearch", "RemoteSort", "RemoteView",
                "SendFile", "SendFolder", "SendClipboardImage", "KeepClip", "CopyClip", "ReceiveScreen", "RetryBatch" }) Get<Control>(name).IsEnabled = !busy;
            Get<Button>("ChooseDestination").IsEnabled = !busy && destinationKey != null;
            Get<Button>("RemoteUp").IsEnabled = !busy && directory != "/sdcard";
            var openSent = Get<Button>("OpenSentFile");
            bool canOpen = lastSent != null && !string.IsNullOrEmpty(lastSent.MediaUri);
            openSent.Visibility = canOpen ? Visibility.Visible : Visibility.Collapsed;
            openSent.IsEnabled = !busy && canOpen;
            Get<Button>("PreviousPage").IsEnabled = !busy && page > 0;
            Get<Button>("NextPage").IsEnabled = !busy && (page + 1) * ItemsPerPage < filtered.Count;
            Get<Button>("RetryBatch").Visibility = retryTransfer == null ? Visibility.Collapsed : Visibility.Visible;
        }
        async Task Operation(Func<Task> action, string message)
        {
            if (busy || closed) return;
            if (previews != null) previews.Cancel();
            busy = true; UpdateButtons(); Status(message);
            ResultTitle(Localization.Text("Выполняем…"), System.Windows.Media.Brushes.LightGray);
            try { await action(); }
            catch (OperationCanceledException) { Status(Localization.Text("Передача отменена.")); ResultTitle(Localization.Text("Отменено"), System.Windows.Media.Brushes.LightGray); }
            catch (Exception error) { Status(error.Message); ResultTitle(Localization.Text("Не получилось"), System.Windows.Media.Brushes.LightSalmon); }
            finally
            {
                if (!closed && Get<TextBlock>("TransferResultTitle").Text == Localization.Text("Выполняем…")) ResultTitle(Localization.Text("Готово"), System.Windows.Media.Brushes.LightGreen);
                busy = false; UpdateButtons();
                StartPreviews();
            }
        }
        async Task Load(string path)
        {
            if (busy || closed) return;
            if (previews != null) previews.Cancel();
            await Operation(async () =>
            {
                if (destinationKey == null)
                {
                    destinationKey = await transfer.FolderKey(lifetime.Token);
                    destinationFolder = TransferFolderDialog.Read(destinationKey);
                    UpdateDestinationLabel();
                }
                var files = await transfer.List(path, lifetime.Token);
                if (closed) return;
                directory = path; Get<TextBlock>("RemotePath").Text = directory;
                selection.Clear();
                entries = files; Filter();
                Status(entries.Count == 0 ? Localization.Text("Папка пуста. Выберите другую папку выше.") : Localization.Text("Выберите файлы через Ctrl или Shift. Выбор сохраняется между страницами."));
            }, Localization.Text("Читаем папку телефона…"));
        }

        void ChooseDestination()
        {
            if (busy || closed || folderPicker != null || destinationKey == null) return;
            var host = Get<ContentControl>("TransferDestinationHost");
            var gallery = Get<Grid>("TransferGallery");
            folderPicker = new TransferFolderDialog(transfer, destinationFolder.Length == 0 ? directory : destinationFolder, chosen =>
            {
                folderPicker.Close();
                folderPicker = null;
                host.Content = null;
                host.Visibility = Visibility.Collapsed;
                gallery.Visibility = Visibility.Visible;
                if (chosen != null)
                {
                    destinationFolder = chosen;
                    TransferFolderDialog.Remember(destinationKey, chosen);
                    UpdateDestinationLabel();
                }
                Get<Button>("ChooseDestination").Focus();
            });
            gallery.Visibility = Visibility.Collapsed;
            host.Content = folderPicker.Content;
            host.Visibility = Visibility.Visible;
        }

        void UpdateDestinationLabel()
        {
            Get<TextBlock>("TransferDestination").Text = TransferFolderDialog.Describe(destinationFolder);
        }

        void Filter()
        {
            if (!loaded || closed) return;
            string search = Get<TextBox>("RemoteSearch").Text.Trim();
            var matching = entries.Where(entry => entry.Name.IndexOf(search, StringComparison.CurrentCultureIgnoreCase) >= 0)
                .OrderByDescending(entry => entry.IsDirectory);
            switch (Get<ComboBox>("RemoteSort").SelectedIndex)
            {
                case 1: matching = matching.ThenByDescending(entry => entry.Modified ?? DateTime.MinValue); break;
                case 2: matching = matching.ThenBy(entry => entry.Modified ?? DateTime.MaxValue); break;
                case 3: matching = matching.ThenByDescending(entry => entry.Bytes.GetValueOrDefault(-1)); break;
            }
            filtered = matching.ThenBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            page = 0;
            ShowPage();
        }

        void UpdatePreview()
        {
            var selected = Selected;
            Get<Border>("SelectionPreview").Visibility = !Details && selected != null && selected.Preview != null ? Visibility.Visible : Visibility.Collapsed;
            Get<System.Windows.Controls.Image>("SelectedPreview").Source = selected == null ? null : selected.Preview;
            Get<TextBlock>("SelectedName").Text = selected != null ? selected.Name
                : selection.Count == 0 ? Localization.Text("Выберите фото") : Localization.Text("Выбрано файлов: ") + selection.Count(item => !item.IsDirectory);
        }

        void RestorePageSelection(List<RemoteEntry> visible = null)
        {
            var list = Get<ListBox>("RemoteFiles");
            restoringSelection = true;
            try
            {
                if (visible != null) list.ItemsSource = visible;
                list.SelectedItems.Clear();
                foreach (var item in list.Items.Cast<RemoteEntry>().Where(selection.Contains))
                    list.SelectedItems.Add(item);
            }
            finally { restoringSelection = false; }
            UpdateButtons();
            UpdatePreview();
        }

        void ShowPage()
        {
            if (previews != null) previews.Cancel();
            var visible = filtered.Skip(page * ItemsPerPage).Take(ItemsPerPage).ToList();
            // Bound decoded memory as well as network traffic; other pages reload on demand.
            foreach (var entry in entries.Except(visible)) { entry.Preview = null; entry.PreviewHint = null; }
            RestorePageSelection(visible);
            Get<TextBlock>("PageLabel").Text = filtered.Count == 0 ? Localization.Text("Ничего не найдено") :
                (page + 1) + " / " + ((filtered.Count + ItemsPerPage - 1) / ItemsPerPage) + Localization.Text(" · Показано ") + filtered.Count + Localization.Text(" из ") + entries.Count;
            StartPreviews();
        }

        void StartPreviews()
        {
            if (closed || busy || Details || !Content.IsVisible || previews != null && !previews.IsCancellationRequested) return;
            var pending = Get<ListBox>("RemoteFiles").Items.Cast<RemoteEntry>().Where(item => !item.IsDirectory &&
                item.Preview == null && FileTransfer.IsImage(item.Name) &&
                item.PreviewHint == Localization.Text("Загрузка превью…")).ToList();
            if (pending.Count == 0) return;
            previews = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            LoadPreviews(pending, previews);
        }

        async void LoadPreviews(List<RemoteEntry> visible, CancellationTokenSource source)
        {
            long budget = 24 * 1024 * 1024;
            try
            {
                foreach (var entry in visible)
                {
                    source.Token.ThrowIfCancellationRequested();
                    if (entry.Preview != null) continue;
                    try
                    {
                        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(source.Token))
                        {
                            timeout.CancelAfter(8000);
                            byte[] bytes = await transfer.ReadPreview(entry.Path, timeout.Token, budget, entry.Bytes);
                            if (bytes == null) { entry.PreviewHint = Localization.Text("Без превью · доступен оригинал"); continue; }
                            budget -= bytes.Length;
                            var image = await Task.Run(() =>
                            {
                                using (var stream = new MemoryStream(bytes))
                                {
                                    var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnDemand).Frames[0];
                                    bool landscape = frame.PixelWidth >= frame.PixelHeight;
                                    stream.Position = 0;
                                    var bitmap = new BitmapImage(); bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad;
                                    if (landscape) bitmap.DecodePixelWidth = Math.Min(320, frame.PixelWidth);
                                    else bitmap.DecodePixelHeight = Math.Min(320, frame.PixelHeight);
                                    bitmap.StreamSource = stream; bitmap.EndInit(); bitmap.Freeze(); return bitmap;
                                }
                            }, source.Token);
                            source.Token.ThrowIfCancellationRequested();
                            entry.Preview = image; entry.PreviewHint = "";
                            if (Selected == entry) UpdatePreview();
                        }
                    }
                    catch (OperationCanceledException) { if (source.IsCancellationRequested) break; entry.PreviewHint = Localization.Text("Превью не загружено"); }
                    catch (Exception) { entry.PreviewHint = Localization.Text("Без превью · доступен оригинал"); }
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                if (previews == source) previews = null; source.Dispose();
            }
        }
        async Task Receive(bool clipboard)
        {
            if (busy || closed) return;
            var files = entries.Where(entry => selection.Contains(entry) && !entry.IsDirectory).ToList();
            if (files.Count == 0 || clipboard && selection.Count != files.Count) return;
            if (files.Count > 1)
            {
                if (clipboard) { await SaveMany(files, receiveFolder, true); return; }
                using (var folder = new System.Windows.Forms.FolderBrowserDialog { Description = Localization.Text("Выберите папку для сохранения файлов с телефона.") })
                {
                    if (folder.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                        await SaveBatch(files, folder.SelectedPath);
                }
                return;
            }
            var item = files[0];
            string destination; bool replace = false;
            if (clipboard) destination = FileTransfer.NewLocalPath(receiveFolder, item.Name);
            else
            {
                var save = new SaveFileDialog { FileName = FileTransfer.SafeName(item.Name), Filter = Localization.Text("Все файлы|*.*"), OverwritePrompt = true };
                if (save.ShowDialog(owner) != true) return;
                destination = save.FileName; replace = File.Exists(destination);
            }
            string operationId = Guid.NewGuid().ToString("N");
            var queue = new TransferQueue(new[] { new TransferJob(item.Name, item.Bytes, async (token, report) =>
            {
                await transfer.PullWithHistory(item.Path, destination, token, replace, report, operationId, item.Bytes);
                lastReceivedFolder = Path.GetDirectoryName(destination);
            }) });
            ClearTemporaryUpload();
            await RunQueue(queue, Localization.Text("Сохранено"), async () =>
            {
                if (!clipboard) return Localization.Text("Файл сохранён: ") + destination;
                bool picture;
                var data = ClipboardTransfer.FileData(destination, out picture);
                await writeClipboard(data, lifetime.Token);
                return (picture ? Localization.Text("Изображение и файл скопированы.") : Localization.Text("Файл скопирован.")) +
                    Localization.Text(" Нажмите Ctrl+V на ПК. Копия: ") + destination;
            });
        }

        Task SaveBatch(List<RemoteEntry> files, string folder)
        {
            return SaveMany(files, folder, false);
        }

        Task SaveMany(List<RemoteEntry> files, string folder, bool clipboard)
        {
            if (busy || closed) return Task.FromResult(0);
            var destinations = new System.Collections.Specialized.StringCollection();
            var queue = new TransferQueue(files.Select(item =>
            {
                string operationId = Guid.NewGuid().ToString("N");
                return new TransferJob(item.Name, item.Bytes, async (token, report) =>
                {
                    string destination = FileTransfer.NewLocalPath(folder, item.Name);
                    await transfer.PullWithHistory(item.Path, destination, token, false, report, operationId, item.Bytes);
                    destinations.Add(destination);
                    lastReceivedFolder = folder;
                    selection.Remove(item);
                });
            }));
            ClearTemporaryUpload();
            return RunQueue(queue, Localization.Text("Сохранено"), async () =>
            {
                if (!clipboard) return Localization.Text("Сохранено ") + queue.Summary + Localization.Text(" в ") + folder;
                var data = new DataObject();
                data.SetFileDropList(destinations);
                data.SetData("Preferred DropEffect", new MemoryStream(new byte[] { 1,0,0,0 }));
                await writeClipboard(data, lifetime.Token);
                return Localization.Text("Файлы скопированы. Нажмите Ctrl+V на ПК. Копии: ") + folder;
            });
        }

        async Task RunQueue(TransferQueue queue, string verb, Func<Task<string>> finish)
        {
            if (busy || closed) return;
            var progress = Get<ProgressBar>("BatchProgress");
            var cancel = Get<Button>("CancelBatch");
            var openDownloads = Get<Button>("OpenReceivedFolder");
            retryTransfer = null;
            var queueView = Get<Expander>("TransferQueue");
            queueView.Visibility = Visibility.Visible;
            Get<ListBox>("TransferQueueItems").ItemsSource = queue.Items;
            using (var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token))
            {
                batch = cancellation;
                progress.IsIndeterminate = true;
                progress.Value = 0;
                progress.Visibility = Visibility.Visible;
                cancel.IsEnabled = true;
                cancel.Visibility = Visibility.Visible;
                openDownloads.Visibility = Visibility.Collapsed;
                try
                {
                    await Operation(async () =>
                    {
                        try
                        {
                            await queue.Run(cancellation.Token, progress, Status);
                        }
                        catch (OperationCanceledException)
                        {
                            queueView.IsExpanded = true;
                            Status(Localization.Text("Передача отменена. ") + verb + " " + queue.Summary + ".");
                            ResultTitle(Localization.Text("Отменено"), System.Windows.Media.Brushes.LightGray);
                            return;
                        }
                        catch (Exception error)
                        {
                            queueView.IsExpanded = true;
                            throw new IOException(verb + " " + queue.Summary + ". «" + queue.CurrentName + "»\n" + error.Message, error);
                        }
                        if (!closed) Status(await finish());
                    }, Localization.Text("Начинаем передачу…"));
                }
                finally
                {
                    batch = null;
                    retryTransfer = !closed && queue.HasRemaining ? (Func<Task>)(() => RunQueue(queue, verb, finish)) : null;
                    if (retryTransfer == null) ClearTemporaryUpload();
                    progress.Visibility = cancel.Visibility = Visibility.Collapsed;
                    openDownloads.Visibility = Visibility.Visible;
                    if (!closed) RestorePageSelection();
                }
            }
        }
        async Task SendFile()
        {
            if (busy || closed) return;
            var open = new OpenFileDialog { Title = Localization.Text("Выберите файлы для телефона"), Filter = Localization.Text("Все файлы|*.*|Фото|*.png;*.jpg;*.jpeg;*.webp;*.gif;*.bmp;*.heic;*.avif"), CheckFileExists = true, Multiselect = true };
            if (open.ShowDialog(owner) != true) return;
            await QueueUpload(open.FileNames);
        }

        async Task SendFolder()
        {
            if (busy || closed) return;
            using (var folder = new System.Windows.Forms.FolderBrowserDialog { Description = Localization.Text("Выберите папку на ПК для отправки."), ShowNewFolderButton = false })
            {
                if (folder.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                    await QueueUpload(new[] { folder.SelectedPath });
            }
        }

        async Task QueueUpload(string[] paths, string ownedTemporary = null)
        {
            List<LocalTransferItem> items = null;
            int skipped = 0;
            await Operation(async () =>
            {
                items = await Task.Run(() => LocalTransferItem.Expand(paths, lifetime.Token, out skipped));
                if (items.Count == 0) throw new IOException(Localization.Text("Нет доступных файлов или папок для отправки."));
            }, Localization.Text("Собираем файлы и папки…"));
            if (closed || items == null || items.Count == 0)
            {
                DeleteTemporary(ownedTemporary);
                return;
            }
            ClearTemporaryUpload();
            temporaryUpload = ownedTemporary;
            string target = destinationFolder;
            lastSent = null;
            var queue = new TransferQueue(items.Select(item => new TransferJob(item.Name, item.Bytes, async (token, report) =>
            {
                var receipt = await transfer.Push(item, target, token, report);
                if (!item.IsDirectory) lastSent = receipt;
            })));
            await RunQueue(queue, Localization.Text("Отправлено"), () =>
            {
                string summary = Localization.Text("Отправлено ") + queue.Summary + ".";
                if (lastSent != null)
                {
                    summary += Localization.Text("\nФайл сохранён на телефоне, размер проверен (") + lastSent.Bytes.ToString("N0") + Localization.Text(" байт).\n") + lastSent.Path;
                    if (!string.IsNullOrEmpty(lastSent.MediaUri)) summary += Localization.Text("\nНажмите «Открыть на телефоне».");
                }
                else summary += Localization.Text("\nПапка создана на телефоне.");
                if (skipped != 0) summary += Localization.Text("\nПропущено недоступных элементов: ") + skipped + ".";
                return Task.FromResult(summary);
            });
        }

        void ClearTemporaryUpload()
        {
            DeleteTemporary(temporaryUpload);
            temporaryUpload = null;
        }

        static void DeleteTemporary(string path)
        {
            if (path == null) return;
            try { File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        internal void ClearClips()
        {
            clips.Clear();
            Get<ComboBox>("Clips").Items.Clear();
            Get<TextBox>("ClipText").Clear();
        }

        void KeepClip()
        {
            try
            {
                var data = readClipboard();
                string text = data == null ? null : data.GetData(DataFormats.UnicodeText) as string;
                if (string.IsNullOrEmpty(text) || text.Length > 65536)
                    throw new IOException(Localization.Text("Нужен текст до 65 536 символов."));
                clips.Remove(text);
                clips.Insert(0, text);
                if (clips.Count > 10) clips.RemoveAt(10);
                var picker = Get<ComboBox>("Clips");
                picker.Items.Clear();
                foreach (string clip in clips)
                    picker.Items.Add((clip.Length <= 40 ? clip : clip.Substring(0, 40) + "…").Replace('\r',' ').Replace('\n',' '));
                picker.SelectedIndex = 0;
                Status(Localization.Text("Фрагмент добавлен."));
            }
            catch (Exception error) { Status(error.Message); }
        }

        async Task SendClipboard()
        {
            if (busy || closed) return;
            string temporary = null;
            string[] sources = null;
            await Operation(() =>
            {
                var data = readClipboard();
                var files = data != null && data.GetDataPresent(DataFormats.FileDrop) ? data.GetData(DataFormats.FileDrop) as string[] : null;
                if (files != null && files.Length > 0) { sources = files; return Task.FromResult(0); }
                var image = ClipboardTransfer.ReadImage(data);
                string path = Path.Combine(Path.GetTempPath(), "Karina-" + Guid.NewGuid().ToString("N"));
                if (image == null)
                {
                    string text = data == null ? null : data.GetData(DataFormats.UnicodeText) as string;
                    if (string.IsNullOrEmpty(text)) throw new IOException(Localization.Text("В буфере нет файлов, изображения или текста."));
                    temporary = path + ".txt";
                    using (var file = new StreamWriter(new FileStream(temporary, FileMode.CreateNew), new System.Text.UTF8Encoding(false))) file.Write(text);
                }
                else
                {
                    if ((long)image.PixelWidth * image.PixelHeight > 32L * 1024 * 1024) throw new IOException(Localization.Text("Картинка слишком большая для буфера. Сохраните и отправьте её как файл."));
                    temporary = path + ".png";
                    var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image));
                    using (var file = new FileStream(temporary, FileMode.CreateNew)) encoder.Save(file);
                }
                sources = new[] { temporary };
                return Task.FromResult(0);
            }, Localization.Text("Читаем буфер Windows…"));
            if (sources != null && !closed) await QueueUpload(sources, temporary);
            else DeleteTemporary(temporary);
        }
    }
}
