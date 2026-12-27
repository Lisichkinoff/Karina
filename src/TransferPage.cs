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

namespace Karina
{
    internal sealed partial class TransferPage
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
        RemoteEntry previewing;
        CancellationTokenSource batch;
        TransferFolderDialog folderPicker;
        Func<Task> retryTransfer;
        string temporaryUpload, destinationFolder = "", destinationKey, lastReceivedFolder;
        GalleryPanel gallery;
        readonly PhotoImages thumbnails = new PhotoImages();
        PhotoViewer viewer;
        CancellationTokenSource playback;
        bool previewUpdatePending;
        List<RemoteEntry> onScreen = new List<RemoteEntry>();
        bool Details { get { return Get<ComboBox>("RemoteView").SelectedIndex == 1; } }
        string directory = "/sdcard/DCIM/Camera";
        internal UserControl Content { get; private set; }
        internal bool IsTransferring { get { return batch != null || sync.Current != null && sync.Current.Device == destinationKey; } }
        T Get<T>(string name) where T : class { return Content.FindName(name) as T; }
        RemoteEntry Selected { get { return selection.Count == 1 ? selection.First() : null; } }

        internal TransferPage(Window owner, FileTransfer transfer, string model, string receiveFolder = null, Func<IDataObject> readClipboard = null, FolderSync sync = null)
        {
            this.owner = owner;
            transfer.KeepBoth = path => TransferFolderDialog.ConfirmKeepBoth(owner, path);
            this.transfer = transfer; this.receiveFolder = receiveFolder ?? FileTransfer.ReceiveFolder();
            this.readClipboard = readClipboard ?? (() => Clipboard.GetDataObject());
            Content = LocalizedXaml.Load<UserControl>("TransferPage.xaml");
            var panel = new FrameworkElementFactory(typeof(GalleryPanel));
            panel.AddHandler(FrameworkElement.LoadedEvent, new RoutedEventHandler((s,e) => {
                gallery = (GalleryPanel)s;
                gallery.ViewportChanged = SchedulePreviews;
                SchedulePreviews();
            }));
            var galleryTemplate = new ItemsPanelTemplate(panel);
            Get<ListBox>("RemoteFiles").ItemsPanel = galleryTemplate;
            this.sync = sync ?? new FolderSync(null);
            BindWorkspace();
            Get<TextBlock>("TransferDevice").Text = model;
            Get<Button>("RemoteRefresh").Click += async (s, e) => await Load(directory);
            Get<Button>("RemoteUp").Click += async (s, e) => await Load(directory == "/sdcard" ? directory : directory.Substring(0, directory.LastIndexOf('/')));
            Get<ComboBox>("RemoteFolder").SelectionChanged += async (s, e) => {
                var box = (ComboBox)s;
                var item = box.SelectedItem as ComboBoxItem;
                if (item == null || !loaded || busy) return;
                box.SelectedIndex = -1;
                await Load((string)item.Tag);
            };
            Get<ListBox>("RemoteFiles").SelectionChanged += (s, e) =>
            {
                if (restoringSelection) return;
                selection.ExceptWith(e.RemovedItems.Cast<RemoteEntry>());
                selection.UnionWith(e.AddedItems.Cast<RemoteEntry>());
                UpdateButtons();
                UpdatePreview();
            };
            Get<Button>("ClearSelection").Click += (s, e) => { selection.Clear(); RestoreSelection(); };
            Get<Button>("CancelBatch").Click += (s, e) =>
            {
                if (batch != null) batch.Cancel();
                Get<Button>("CancelBatch").IsEnabled = false;
            };
            Get<Button>("RetryBatch").Click += async (s, e) => { if (retryTransfer != null && !busy) await retryTransfer(); };
            Get<TextBox>("RemoteSearch").TextChanged += (s, e) => {
                Get<TextBlock>("SearchHint").Visibility = ((TextBox)s).Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                Filter();
            };
            Get<ComboBox>("RemoteSort").SelectionChanged += (s, e) => Filter();
            Get<ComboBox>("RemoteView").SelectionChanged += (s, e) =>
            {
                if (!busy && retryTransfer == null) Status("");
                var list = Get<ListBox>("RemoteFiles");
                gallery = null;
                list.ItemsPanel = Details ? (ItemsPanelTemplate)Content.Resources["DetailsPanel"] : galleryTemplate;
                list.ItemTemplate = (DataTemplate)Content.Resources[Details ? "DetailsFile" : "GalleryFile"];
                list.ItemContainerStyle = (Style)Content.Resources[Details ? "FileItem" : "GalleryItem"];
                Get<Grid>("DetailsHeader").Visibility = Details ? Visibility.Visible : Visibility.Collapsed;
                Filter();
            };
            Get<ListBox>("RemoteFiles").MouseDoubleClick += async (s, e) =>
            {
                if (e.ChangedButton != System.Windows.Input.MouseButton.Left || busy || closed) return;
                var list = (ListBox)s;
                var row = ItemsControl.ContainerFromElement(list, e.OriginalSource as DependencyObject) as ListBoxItem;
                var item = (row != null ? row.DataContext : e.OriginalSource == list ? list.SelectedItem : null) as RemoteEntry;
                if (item == null) return;
                startDrag = null;
                e.Handled = true;
                if (item.IsDirectory) await Load(item.Path);
                else OpenMedia(item);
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
                e.Effects = !dragging && !busy && Get<Grid>("BrowserPane").IsVisible && folderPicker == null && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
                e.Handled = true;
            };
            Content.Drop += async (s, e) =>
            {
                e.Handled = true;
                var files = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (files == null || dragging || busy || !Get<Grid>("BrowserPane").IsVisible || folderPicker != null) return;
                await QueueUpload(files, null, Get<ListBox>("RemoteFiles").IsMouseOver ? directory : null);
            };
            Content.Loaded += async (s, e) =>
            {
                if (loaded || closed) return;
                loaded = true;
                await Load(directory);
            };
            Get<ListBox>("RemoteFiles").IsVisibleChanged += (s, e) =>
            {
                if ((bool)e.NewValue) SchedulePreviews();
                else
                {
                    if (previews != null) previews.Cancel();
                    if (playback != null) playback.Cancel();
                    if (viewer != null) viewer.Close();
                }
            };
            UpdateButtons();
            UpdatePreview();
        }

        internal void Close()
        {
            if (closed) return;
            closed = true;
            if (viewer != null) viewer.Close();
            thumbnails.Clear();
            sync.Changed -= RenderSync;
            ClearClips();
            lifetime.Cancel();
            if (folderPicker != null) folderPicker.Close();
            if (batch == null) ClearTemporaryUpload();
        }
        void Status(string value)
        {
            if (closed) return;
            Get<TextBlock>("TransferStatus").Text = value;
            Get<Border>("ResultBar").Visibility = string.IsNullOrEmpty(value) ? Visibility.Collapsed : Visibility.Visible;
        }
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
            Get<Grid>("ActionBar").Visibility = selection.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            Get<Button>("DismissResult").Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
            Get<Button>("ShowSend").IsEnabled = !busy;
            UpdateActions();
            bool multiple = selection.Count > 1;
            var copy = Get<Button>("ReceiveClipboard");
            copy.IsEnabled = !busy && selection.Count == fileCount && fileCount > 0;
            var save = Get<Button>("ReceiveSave");
            save.IsEnabled = !busy && selection.Count > 0;
            save.Content = multiple ? Localization.Text("Сохранить файлы (") + selection.Count + ")…" : Localization.Text("Сохранить…");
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
                SchedulePreviews();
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
                    RefreshPairs();
                }
                await ReadFolder(path, path == directory && deep, path == directory && recent != null);
                Status(entries.Count == 0 ? Localization.Text("Папка пуста. Выберите другую папку выше.") : "");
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
            var matching = entries.Where(entry => (recent == null || recent.Contains(entry.Path)) &&
                FileSearch.Matches(entry, search, kind, minSize, maxSize, from, until))
                .OrderByDescending(entry => entry.IsDirectory);
            switch (Get<ComboBox>("RemoteSort").SelectedIndex)
            {
                case 1: matching = matching.ThenByDescending(entry => entry.Modified ?? DateTime.MinValue); break;
                case 2: matching = matching.ThenBy(entry => entry.Modified ?? DateTime.MaxValue); break;
                case 3: matching = matching.ThenByDescending(entry => entry.Bytes.GetValueOrDefault(-1)); break;
                case 4: matching = matching.ThenBy(entry => entry.Bytes.GetValueOrDefault(-1)); break;
                case 5: matching = matching.ThenByDescending(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase); break;
            }
            filtered = matching.ThenBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            selection.IntersectWith(filtered);
            if (previews != null) previews.Cancel();
            RestoreSelection(filtered);
            Get<TextBlock>("FileCount").Text = filtered.Count == 0 ? Localization.Text("Ничего не найдено") :
                Localization.Text(filtered.Count == entries.Count && !deep ? "Элементов в папке: " : "Найдено элементов: ") + filtered.Count;
            SchedulePreviews();
        }

        void UpdatePreview()
        {
            var selected = Selected;
            Get<Border>("SelectionPreview").Visibility = !Details && selected != null && selected.Preview != null ? Visibility.Visible : Visibility.Collapsed;
            Get<System.Windows.Controls.Image>("SelectedPreview").Source = selected == null ? null : selected.Preview;
            Get<TextBlock>("SelectedName").Text = selected != null ? selected.Name
                : selection.Count == 0 ? Localization.Text("Выберите фото") : Localization.Text("Выбрано: ") + selection.Count;
        }

        void RestoreSelection(List<RemoteEntry> items = null)
        {
            var list = Get<ListBox>("RemoteFiles");
            restoringSelection = true;
            try
            {
                if (items != null) list.ItemsSource = items;
                list.SelectedItems.Clear();
                foreach (var item in selection) list.SelectedItems.Add(item);
            }
            finally { restoringSelection = false; }
            UpdateButtons();
            UpdatePreview();
        }

        void OpenMedia(RemoteEntry item)
        {
            if (!item.CanPreview || item.IsDirectory) return;
            if (playback != null) playback.Cancel();
            if (viewer != null) viewer.Close();
            if (previews != null) previews.Cancel();
            if (item.IsVideo) PlayVideo(item);
            else OpenPhoto(item);
        }

        async void PlayVideo(RemoteEntry item)
        {
            using (var pending = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token))
            {
                playback = pending;
                string controls = Localization.Text("Пробел — пауза · ← → — перемотка · F — на весь экран · Esc — закрыть");
                ResultTitle(Localization.Text("Просмотр видео"), System.Windows.Media.Brushes.LightGray);
                Status(controls);
                try
                {
                    using (var stream = await transfer.OpenVideo(item, pending.Token))
                        await stream.Play(item.Name, pending.Token);
                }
                catch (OperationCanceledException) { }
                catch (Exception error)
                {
                    System.Diagnostics.Trace.WriteLine(error);
                    if (playback == pending && !pending.IsCancellationRequested && !busy)
                    {
                        ResultTitle(Localization.Text("Не получилось"), System.Windows.Media.Brushes.LightSalmon);
                        Status(Localization.Text("Не удалось воспроизвести видео. Проверьте подключение к телефону и формат файла."));
                    }
                }
                finally
                {
                    if (playback == pending)
                    {
                        playback = null;
                        if (!closed && Get<TextBlock>("TransferStatus").Text == controls) Status("");
                        SchedulePreviews();
                    }
                }
            }
        }

        void OpenPhoto(RemoteEntry item)
        {
            var reader = transfer.CreateSession();
            reader.Flow = new TransferFlow(sync.Bandwidth);
            viewer = new PhotoViewer(owner, reader, thumbnails, filtered, item, () => {
                viewer = null;
                if (!closed) UpdatePreview();
                SchedulePreviews();
            });
            viewer.Show();
        }

        void SchedulePreviews()
        {
            if (closed || previewUpdatePending) return;
            previewUpdatePending = true;
            Content.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() =>
            {
                previewUpdatePending = false;
                if (closed || busy || viewer != null || playback != null || !Get<ListBox>("RemoteFiles").IsVisible) return;
                int first = gallery == null || Details ? filtered.Count : Math.Min(gallery.First, filtered.Count);
                var visible = first == filtered.Count ? new List<RemoteEntry>() :
                    filtered.GetRange(first, Math.Min(gallery.Count, filtered.Count - first));
                if (!visible.SequenceEqual(onScreen))
                {
                    if (previews != null && !visible.Contains(previewing)) previews.Cancel();
                    onScreen = visible;
                    foreach (var item in visible.Where(i => i.CanPreview))
                        thumbnails.Find(item);
                    UpdatePreview();
                }
                if (previews != null && !previews.IsCancellationRequested) return;
                if (visible.Count == 0) return;
                previews = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                LoadPreviews(previews);
            }));
        }

        async void LoadPreviews(CancellationTokenSource source)
        {
            try
            {
                while (!source.IsCancellationRequested)
                {
                    var entry = onScreen.FirstOrDefault(item => item.NeedsPreview);
                    if (entry == null) break;
                    previewing = entry;
                    try
                    {
                        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(source.Token))
                        {
                            timeout.CancelAfter(8000);
                            byte[] bytes = await transfer.ReadGalleryPreview(entry, timeout.Token);
                            source.Token.ThrowIfCancellationRequested();
                            if (bytes == null) { entry.PreviewHint = Localization.Text(entry.IsDirectory ? "Папка" : "Без превью · доступен оригинал"); continue; }
                            var image = await Task.Run(() =>
                            {
                                using (var stream = new MemoryStream(bytes))
                                    return PhotoImages.Decode(stream, true);
                            }, source.Token);
                            source.Token.ThrowIfCancellationRequested();
                            thumbnails.Remember(entry, image);
                            if (Selected == entry) UpdatePreview();
                        }
                    }
                    catch (OperationCanceledException) { if (source.IsCancellationRequested) break; entry.PreviewHint = Localization.Text(entry.IsDirectory ? "Папка" : "Превью не загружено"); }
                    catch (Exception) { if (source.IsCancellationRequested) break; entry.PreviewHint = Localization.Text(entry.IsDirectory ? "Папка" : "Без превью · доступен оригинал"); }
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                if (previews == source) { previews = null; previewing = null; }
                source.Dispose();
            }
        }
        async Task Receive(bool clipboard)
        {
            if (busy || closed) return;
            if (!clipboard && selection.Any(x => x.IsDirectory))
            {
                using (var folder = new System.Windows.Forms.FolderBrowserDialog { Description = Localization.Text("Выберите папку для сохранения файлов с телефона.") })
                    if (folder.ShowDialog() == System.Windows.Forms.DialogResult.OK) await DownloadSelection(folder.SelectedPath, false);
                return;
            }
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
            manualQueue = queue;
            queue.Flow = transfer.Flow = new TransferFlow(sync.Bandwidth);
            var pause = Get<Button>("PauseBatch");
            pause.Content = Localization.Text("Пауза");
            pause.Visibility = Visibility.Visible;
            using (var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token))
            {
                batch = cancellation;
                RenderSync();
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
                            await queue.Run(cancellation.Token, progress, message => { Status(message); UpdatePriority(); });
                        }
                        catch (OperationCanceledException)
                        {
                            Status(Localization.Text("Передача отменена. ") + verb + " " + queue.Summary + ".");
                            ResultTitle(Localization.Text("Отменено"), System.Windows.Media.Brushes.LightGray);
                            return;
                        }
                        catch (Exception error)
                        {
                            throw new IOException(verb + " " + queue.Summary + ". «" + queue.CurrentName + "»\n" + error.Message, error);
                        }
                        if (!closed) Status(await finish());
                    }, Localization.Text("Начинаем передачу…"));
                }
                finally
                {
                    batch = null;
                    transfer.Flow = null;
                    pause.Visibility = Visibility.Collapsed;
                    RenderSync();
                    retryTransfer = !closed && queue.HasRemaining ? (Func<Task>)(() => RunQueue(queue, verb, finish)) : null;
                    if (retryTransfer == null) ClearTemporaryUpload();
                    progress.Visibility = cancel.Visibility = Visibility.Collapsed;
                    openDownloads.Visibility = Visibility.Visible;
                    if (!closed) RestoreSelection();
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

        async Task QueueUpload(string[] paths, string ownedTemporary = null, string dropFolder = null)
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
            string target = dropFolder ?? destinationFolder;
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
            if (dropFolder != null && !closed && !queue.HasRemaining)
                await Load(directory);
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
