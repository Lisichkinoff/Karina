using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Karina
{
    internal sealed partial class TransferPage
    {
        readonly FolderSync sync;
        TransferQueue manualQueue;
        TransferQueue VisibleQueue { get { return batch == null && sync.Current != null && sync.Current.Device == destinationKey ? sync.Queue : manualQueue; } }
        FolderPair Pair { get { return Get<ListBox>("Pairs").SelectedItem as FolderPair; } }
        int kind;
        long minSize, maxSize = long.MaxValue;
        DateTime? from, until;
        bool deep, dragging;
        HashSet<string> recent;
        string action;
        Point? startDrag;
        string[] staged;

        void BindWorkspace()
        {
            Content.Language = System.Windows.Markup.XmlLanguage.GetLanguage(Localization.Language == Localization.Russian ? "ru-RU" : "en-US");
            var panel = Get<Grid>("SendPanel");
            var sorting = Get<ComboBox>("RemoteSort");
            Get<TextBlock>("SortName").MouseLeftButtonUp += (s,e) => { if (!busy) sorting.SelectedIndex = sorting.SelectedIndex == 0 ? 5 : 0; };
            Get<TextBlock>("SortSize").MouseLeftButtonUp += (s,e) => { if (!busy) sorting.SelectedIndex = sorting.SelectedIndex == 3 ? 4 : 3; };
            Get<TextBlock>("SortDate").MouseLeftButtonUp += (s,e) => { if (!busy) sorting.SelectedIndex = sorting.SelectedIndex == 1 ? 2 : 1; };
            Get<Button>("ShowSend").Click += (s,e) => {
                panel.Visibility = Visibility.Visible;
                Get<Button>("SendFile").Focus();
            };
            panel.MouseLeftButtonDown += (s,e) => { if (e.OriginalSource == panel) panel.Visibility = Visibility.Collapsed; };
            panel.PreviewKeyDown += (s,e) => { if (e.Key == Key.Escape) panel.Visibility = Visibility.Collapsed; };
            foreach (string command in new[] { "CloseSend", "ChooseDestination", "SendFile", "SendFolder", "SendClipboardImage", "ReceiveScreen" })
                Get<Button>(command).Click += (s,e) => panel.Visibility = Visibility.Collapsed;
            Get<Button>("DismissResult").Click += (s,e) => Status("");
            foreach (string tab in new[] { "Browser", "Queue", "Sync" })
                Get<Button>("Show" + tab).Click += (s,e) => ShowPane(tab);
            ShowPane("Browser");
            foreach (string id in new[] { "NewFolder", "RenameFile", "FilterFiles", "MoveFile", "CopyFile", "DeleteFile", "FileProperties" })
                Get<Button>(id).Click += async (s,e) => await FileAction(id);
            Get<Button>("ClearFilters").Click += (s,e) => PopulateFilters(true);
            Get<Button>("CancelAction").Click += (s,e) => HideOverlay();
            Get<Button>("ApplyAction").Click += async (s,e) => await Apply();
            Get<Grid>("Overlay").PreviewKeyDown += async (s,e) => {
                if (e.Key == Key.Escape) { e.Handled = true; HideOverlay(); }
                else if (e.Key == Key.Enter && !e.IsRepeat && e.OriginalSource == Get<TextBox>("EntryName"))
                { e.Handled = true; await Apply(); }
            };
            var list = Get<ListBox>("RemoteFiles");
            list.PreviewKeyDown += async (s,e) => {
                if (busy || closed || e.IsRepeat || Keyboard.Modifiers != ModifierKeys.None) return;
                if (e.Key == Key.Enter && Selected != null && !Selected.IsDirectory && Selected.CanPreview)
                { e.Handled = true; OpenMedia(Selected); }
                if (e.Key == Key.F2 && Selected != null) { e.Handled = true; await FileAction("RenameFile"); }
                if (e.Key == Key.Delete && selection.Count > 0) { e.Handled = true; await FileAction("DeleteFile"); }
            };
            list.PreviewMouseLeftButtonDown += (s,e) => {
                startDrag = ItemsControl.ContainerFromElement(list, e.OriginalSource as DependencyObject) != null
                    ? (Point?)e.GetPosition(list) : null;
            };
            list.PreviewMouseMove += async (s,e) => {
                if (busy || closed || dragging || !startDrag.HasValue || e.LeftButton != MouseButtonState.Pressed || selection.Count == 0) return;
                var offset = e.GetPosition(list) - startDrag.Value;
                if (Math.Abs(offset.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(offset.Y) < SystemParameters.MinimumVerticalDragDistance) return;
                startDrag = null;
                list.ReleaseMouseCapture();
                await DownloadSelection(receiveFolder, true);
            };
            Get<Button>("DragReady").PreviewMouseLeftButtonDown += (s,e) => { e.Handled = true; DragFiles(); };
            Get<Button>("Prioritize").Click += (s,e) => {
                if (VisibleQueue != null) VisibleQueue.Prioritize(Get<ListBox>("TransferQueueItems").SelectedItem as TransferJob);
            };
            Get<ListBox>("TransferQueueItems").SelectionChanged += (s,e) => UpdatePriority();
            Get<Button>("PauseBatch").Click += (s,e) => {
                if (batch != null) Pause(manualQueue, (Button)s);
            };
            var rate = Get<ComboBox>("Rate");
            rate.SelectedItem = rate.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == sync.Bandwidth.Megabytes.ToString());
            var adaptive = Get<CheckBox>("AdaptiveRate");
            adaptive.IsChecked = sync.Bandwidth.Adaptive;
            rate.SelectionChanged += (s,e) => SaveRate();
            adaptive.Click += (s,e) => SaveRate();
            Get<Button>("ChoosePhone").Click += (s,e) => {
                string phone = TransferFolderDialog.Choose(owner, transfer, directory, true);
                if (phone != null) Get<TextBlock>("SyncPhone").Text = phone;
            };
            Get<Button>("ChooseComputer").Click += (s,e) => {
                using (var picker = new System.Windows.Forms.FolderBrowserDialog())
                    if (picker.ShowDialog() == System.Windows.Forms.DialogResult.OK) Get<TextBlock>("SyncComputer").Text = picker.SelectedPath;
            };
            Get<Button>("AddPair").Click += (s,e) => {
                try
                {
                    var pair = new FolderPair { Device = destinationKey, Phone = Get<TextBlock>("SyncPhone").Text,
                        Computer = Get<TextBlock>("SyncComputer").Text, Direction = Get<ComboBox>("Direction").SelectedIndex,
                        Changes = Get<ComboBox>("SyncMode").SelectedIndex == 1, Automatic = Get<CheckBox>("OnConnect").IsChecked == true };
                    sync.Add(pair);
                    RefreshPairs();
                    Get<ListBox>("Pairs").SelectedItem = pair;
                }
                catch (Exception error) { Get<TextBlock>("SyncStatus").Text = error.Message; }
            };
            Get<Button>("RemovePair").Click += (s,e) => {
                try { sync.Remove(Pair); RefreshPairs(); }
                catch (Exception error) { Get<TextBlock>("SyncStatus").Text = error.Message; }
            };
            Get<Button>("RunSync").Click += async (s,e) => {
                if (Pair != null && !busy) await sync.Run(Pair, transfer.CreateSession(), lifetime.Token);
            };
            Get<Button>("PauseSync").Click += (s,e) => { if (sync.Queue != null) Pause(sync.Queue, (Button)s); };
            Get<Button>("CancelSync").Click += (s,e) => sync.Cancel();
            Get<ListBox>("Pairs").SelectionChanged += (s,e) => RenderSync();
            sync.Changed += RenderSync;
        }

        void ShowPane(string tab)
        {
            Get<Grid>("SendPanel").Visibility = Visibility.Collapsed;
            foreach (string name in new[] { "Browser", "Queue", "Sync" })
            {
                Get<FrameworkElement>(name + "Pane").Visibility = name == tab ? Visibility.Visible : Visibility.Collapsed;
                Get<Button>("Show" + name).IsEnabled = name != tab;
            }
            if (tab == "Sync")
            {
                if (Get<TextBlock>("SyncPhone").Text == "") Get<TextBlock>("SyncPhone").Text = directory;
                RenderSync();
            }
        }

        void SaveRate()
        {
            var selected = Get<ComboBox>("Rate").SelectedItem as ComboBoxItem;
            int rate;
            if (selected == null || !int.TryParse(selected.Tag as string, out rate) || !FolderSync.SupportedRate(rate)) return;
            sync.Bandwidth.Megabytes = rate;
            sync.Bandwidth.Adaptive = Get<CheckBox>("AdaptiveRate").IsChecked == true;
            try { sync.SaveRate(); }
            catch (Exception error) { Status(error.Message); }
        }

        static void Pause(TransferQueue queue, Button button)
        {
            queue.Flow.Paused = !queue.Flow.Paused;
            button.Content = Localization.Text(queue.Flow.Paused ? "Продолжить" : "Пауза");
        }

        void RefreshPairs()
        {
            var list = Get<ListBox>("Pairs");
            list.ItemsSource = sync.For(destinationKey);
            list.SelectedIndex = list.Items.Count - 1;
            list.Visibility = Get<WrapPanel>("PairActions").Visibility = list.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            RenderSync();
        }

        void UpdatePriority()
        {
            var queue = VisibleQueue;
            Get<Button>("Prioritize").IsEnabled = queue != null && Get<ListBox>("TransferQueueItems").SelectedIndex > queue.Completed + 1;
        }

        void RenderSync()
        {
            if (closed) return;
            bool running = sync.Current != null && sync.Current.Device == destinationKey;
            Get<Button>("RunSync").IsEnabled = !busy && sync.Current == null && Pair != null;
            Get<Button>("RemovePair").IsEnabled = Pair != null && Pair != sync.Current;
            Get<Button>("AddPair").IsEnabled = transfer.StableIdentity(destinationKey) && !running;
            Get<Button>("PauseSync").Visibility = running && sync.Queue != null ? Visibility.Visible : Visibility.Collapsed;
            Get<Button>("PauseSync").Content = Localization.Text(running && sync.Queue != null && sync.Queue.Flow.Paused ? "Продолжить" : "Пауза");
            Get<Button>("CancelSync").Visibility = Get<ProgressBar>("SyncProgress").Visibility = running ? Visibility.Visible : Visibility.Collapsed;
            Get<ProgressBar>("SyncProgress").Value = sync.Progress;
            Get<TextBlock>("SyncStatus").Text = transfer.StableIdentity(destinationKey) ? sync.Message(destinationKey) : Localization.Text("Не удалось подтвердить устройство.");
            Get<ListBox>("TransferQueueItems").ItemsSource = VisibleQueue == null ? null : VisibleQueue.Items;
            Get<StackPanel>("EmptyQueue").Visibility = VisibleQueue == null || VisibleQueue.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            Get<Button>("Prioritize").Visibility = VisibleQueue != null && VisibleQueue.HasRemaining ? Visibility.Visible : Visibility.Collapsed;
            UpdatePriority();
            Get<Button>("ShowSync").Content = Localization.Text("Синхронизация") + (running ? " •" : "");
        }

        void UpdateActions()
        {
            RenderSync();
            foreach (string name in new[] { "NewFolder", "FilterFiles", "RenameFile", "CopyFile", "MoveFile", "DeleteFile", "FileProperties" })
                Get<Button>(name).IsEnabled = !busy && (name == "NewFolder" || name == "FilterFiles" ||
                    (name == "RenameFile" || name == "FileProperties" ? Selected != null : selection.Count > 0));
        }

        async Task ReadFolder(string path, bool tree, bool added)
        {
            var files = tree ? await transfer.Tree(path, lifetime.Token, false) : await transfer.List(path, lifetime.Token);
            var indexed = added ? await transfer.RecentlyAdded(lifetime.Token) : null;
            if (closed) return;
            if (directory != path) { kind = 0; minSize = 0; maxSize = long.MaxValue; from = until = null; Get<TextBox>("RemoteSearch").Clear(); }
            deep = tree;
            recent = indexed;
            directory = path;
            Get<TextBlock>("RemotePath").Text = directory;
            var crumbs = Get<TextBlock>("Crumbs");
            crumbs.Inlines.Clear();
            string[] parts = path.Split('/');
            int first = Math.Max(1, parts.Length - 3);
            for (int i = first; i < parts.Length; i++)
            {
                if (i > first) crumbs.Inlines.Add("  ›  ");
                string label = i == 1 ? Localization.Text("Память телефона") : parts[i];
                if (first > 1 && i == first) label = "…";
                if (i == parts.Length - 1) { crumbs.Inlines.Add(label); break; }
                string parent = string.Join("/", parts.Take(i + 1));
                var link = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run(label))
                { Foreground = System.Windows.Media.Brushes.Thistle, TextDecorations = null };
                link.Click += async (s,e) => await Load(parent);
                crumbs.Inlines.Add(link);
            }
            selection.Clear();
            entries = files;
            Filter();
            UpdateFilterIcon();
        }

        void UpdateFilterIcon()
        {
            Get<Button>("FilterFiles").Tag = deep || recent != null || kind != 0 || from.HasValue || until.HasValue ||
                minSize > 0 || maxSize < long.MaxValue ? "Active" : null;
        }

        void PopulateFilters(bool reset)
        {
            Get<ComboBox>("Kind").SelectedIndex = reset ? 0 : kind;
            Get<TextBox>("MinSize").Text = reset || minSize == 0 ? "" : (minSize / 1048576m).ToString();
            Get<TextBox>("MaxSize").Text = reset || maxSize == long.MaxValue ? "" : (maxSize / 1048576m).ToString();
            Get<DatePicker>("From").SelectedDate = reset ? null : from;
            Get<DatePicker>("Until").SelectedDate = reset ? null : until;
            Get<CheckBox>("Recent").IsChecked = !reset && recent != null;
            Get<CheckBox>("Deep").IsChecked = !reset && deep;
        }

        void HideOverlay()
        {
            Get<Grid>("Overlay").Visibility = Visibility.Collapsed;
            Get<Grid>("TransferGallery").IsEnabled = true;
        }

        async Task FileAction(string id)
        {
            if (busy || closed) return;
            action = id;
            if (id == "FileProperties")
            {
                var item = Selected;
                if (item != null) MessageBox.Show(owner, item.Path + "\n\n" + (item.IsDirectory ? Localization.Text("Папка") :
                    item.SizeLabel + (item.Bytes.HasValue ? " (" + item.Bytes.Value.ToString("N0") + Localization.Text(" байт)") : "")) +
                    "\n" + Localization.Text("Изменён") + "   " + item.DateLabel, Localization.Text("Свойства"));
                return;
            }
            if (id == "DeleteFile" || id == "CopyFile" || id == "MoveFile")
            {
                var items = TopSelection();
                if (items.Count == 0) return;
                string folder = null;
                if (id == "DeleteFile")
                {
                    string question = Localization.Text("Удалить без возможности восстановления, включая содержимое папок?") +
                        "\n\n" + string.Join("\n", items.Take(8).Select(i => i.Path)) + (items.Count > 8 ? "\n…" : "") +
                        "\n\n" + Localization.Text("Выбрано: ") + items.Count;
                    if (MessageBox.Show(owner, question, "Karina", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                }
                else
                {
                    folder = TransferFolderDialog.Choose(owner, transfer, directory, true);
                    if (folder == null) return;
                }
                await Mutate(async () => {
                    foreach (var item in items)
                        await transfer.Change(id, item.Path, folder == null ? null : FileTransfer.ChildPath(folder, item.Name), lifetime.Token);
                });
                return;
            }
            bool filters = id == "FilterFiles";
            Get<Grid>("Overlay").Visibility = Visibility.Visible;
            Get<Grid>("TransferGallery").IsEnabled = false;
            Get<TextBlock>("OverlayTitle").Text = (string)Get<Button>(id).ToolTip ?? Localization.Text("Фильтры");
            Get<TextBlock>("OverlayError").Text = "";
            Get<StackPanel>("Filters").Visibility = Get<Button>("ClearFilters").Visibility = filters ? Visibility.Visible : Visibility.Collapsed;
            var input = Get<TextBox>("EntryName");
            input.Visibility = filters ? Visibility.Collapsed : Visibility.Visible;
            if (filters) { PopulateFilters(false); Get<ComboBox>("Kind").Focus(); }
            else { input.Text = id == "RenameFile" ? Selected.Name : ""; input.Focus(); input.SelectAll(); }
        }

        async Task Mutate(Func<Task> change)
        {
            await Operation(async () => {
                Exception failure = null;
                try { await change(); }
                catch (Exception error) { failure = error; }
                await ReadFolder(directory, deep, recent != null);
                if (failure != null) throw failure;
                Status(Localization.Text("Готово"));
            }, Localization.Text("Выполняем…"));
        }

        long Size(string field, long empty)
        {
            string value = Get<TextBox>(field).Text.Trim();
            if (value == "") return empty;
            decimal size;
            if (!decimal.TryParse(value.Replace(',', '.'), System.Globalization.NumberStyles.AllowDecimalPoint,
                System.Globalization.CultureInfo.InvariantCulture, out size) || size > long.MaxValue / 1048576m)
                throw new ArgumentException(Localization.Text("Проверьте диапазон."));
            return (long)(size * 1048576m);
        }

        async Task Apply()
        {
            try
            {
                if (action == "FilterFiles")
                {
                    long min = Size("MinSize", 0), max = Size("MaxSize", long.MaxValue);
                    var start = Get<DatePicker>("From").SelectedDate;
                    var end = Get<DatePicker>("Until").SelectedDate;
                    if (min > max || start > end) throw new ArgumentException(Localization.Text("Проверьте диапазон."));
                    HideOverlay();
                    await Operation(async () => {
                        await ReadFolder(directory, Get<CheckBox>("Deep").IsChecked == true, Get<CheckBox>("Recent").IsChecked == true);
                        minSize = min; maxSize = max; from = start; until = end; kind = Get<ComboBox>("Kind").SelectedIndex;
                        Filter();
                        UpdateFilterIcon();
                        Status("");
                    }, Localization.Text("Читаем папку телефона…"));
                    return;
                }
                var item = Selected;
                string parent = action == "NewFolder" ? directory : item.Path.Substring(0, item.Path.LastIndexOf('/'));
                string target = FileTransfer.ChildPath(parent, Get<TextBox>("EntryName").Text);
                HideOverlay();
                await Mutate(() => transfer.Change(action, action == "NewFolder" ? target : item.Path, target, lifetime.Token));
            }
            catch (Exception error) { Get<TextBlock>("OverlayError").Text = error.Message; }
        }

        List<RemoteEntry> TopSelection()
        {
            return selection.Where(i => !selection.Any(p => p.IsDirectory && i.Path.StartsWith(p.Path + "/", StringComparison.Ordinal))).ToList();
        }

        async Task DownloadSelection(string folder, bool drag)
        {
            var jobs = new List<TransferJob>();
            var paths = new List<string>();
            bool ready = false;
            await Operation(async () => {
                foreach (var item in TopSelection())
                {
                    var root = item;
                    string target = FileTransfer.NewLocalPath(folder, root.Name);
                    if (paths.Contains(target, StringComparer.OrdinalIgnoreCase)) throw new IOException(Localization.Text("Выберите другую папку или имя."));
                    paths.Add(target);
                    var entriesToSave = root.IsDirectory ? await transfer.Tree(root.Path, lifetime.Token) : new List<RemoteEntry> { root };
                    if (root.IsDirectory) Directory.CreateDirectory(target);
                    foreach (var child in entriesToSave)
                    {
                        string destination = target;
                        if (root.IsDirectory)
                        {
                            var parts = child.Path.Substring(root.Path.Length + 1).Split('/');
                            if (parts.Any(p => FileTransfer.SafeName(p) != p)) throw new IOException(Localization.Text("Недопустимое имя файла.") + " " + child.Path);
                            destination = Path.Combine(target, Path.Combine(parts));
                        }
                        if (child.IsDirectory) { Directory.CreateDirectory(destination); continue; }
                        jobs.Add(new TransferJob(child.Name, child.Bytes, async (token, progress) => {
                            await transfer.PullWithHistory(child.Path, destination, token, false, progress, null, child.Bytes);
                        }));
                    }
                }
                ready = true;
            }, Localization.Text("Собираем файлы и папки…"));
            if (!ready || closed) return;
            await RunQueue(new TransferQueue(jobs), Localization.Text("Сохранено"), () => {
                lastReceivedFolder = folder;
                selection.Clear();
                if (drag)
                {
                    staged = paths.ToArray();
                    Get<Button>("DragReady").Visibility = Visibility.Visible;
                    if (Mouse.LeftButton == MouseButtonState.Pressed) DragFiles();
                }
                return Task.FromResult(Localization.Text("Сохранено: ") + folder);
            });
        }

        void DragFiles()
        {
            if (dragging || staged == null) return;
            try
            {
                dragging = true;
                DragDrop.DoDragDrop(Content, new DataObject(DataFormats.FileDrop, staged), DragDropEffects.Copy);
            }
            catch (Exception error) { Status(error.Message); }
            finally { dragging = false; }
        }
    }
}
