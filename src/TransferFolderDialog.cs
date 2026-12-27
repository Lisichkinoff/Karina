using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace Karina
{
    internal sealed class TransferFolderDialog
    {
        const string Root = "/sdcard";
        readonly FileTransfer transfer;
        readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        string directory;
        bool busy, closed, loaded;
        internal UserControl Content { get; private set; }

        internal static string Automatic { get { return Localization.Text("Фото и загрузки Karina"); } }
        internal static string Inbox { get { return Localization.Text("Входящие Karina"); } }

        internal static bool ConfirmKeepBoth(Window owner, string path)
        {
            return MessageBox.Show(owner, Path.GetFileName(path) + "\n" +
                Localization.Text("Исходный файл или копия на телефоне изменились. Сохранить обе версии? Новый файл будет отправлен без замены."),
                "Karina", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes) == MessageBoxResult.Yes;
        }

        internal static string Describe(string folder)
        {
            if (string.IsNullOrEmpty(folder)) return Automatic;
            return folder == FileTransfer.AndroidInbox ? Inbox : folder;
        }

        internal static string Read(string key, string storage = null)
        {
            try
            {
                object value;
                if (StreamSettings.Load(PreferencePath(key, storage)).TryGetValue("folder", out value) && value is string)
                    return FileTransfer.SharedPath((string)value);
            }
            catch (Exception error) { if (!IsPreferenceError(error)) throw; }
            return "";
        }

        internal static void Remember(string key, string folder, string storage = null)
        {
            try
            {
                string path = PreferencePath(key, storage);
                if (string.IsNullOrEmpty(folder)) File.Delete(path);
                else StreamSettings.Save(path, new Dictionary<string, object> { { "folder", FileTransfer.SharedPath(folder) } });
            }
            catch (Exception error) { if (!IsPreferenceError(error)) throw; }
        }

        static bool IsPreferenceError(Exception error)
        {
            return error is IOException || error is ArgumentException || error is UnauthorizedAccessException ||
                error is InvalidOperationException || error is System.Security.SecurityException;
        }

        static string PreferencePath(string device, string storage)
        {
            string key;
            using (var hash = SHA256.Create()) key = BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(device))).Replace("-", "");
            return Path.Combine(storage ?? Path.Combine(Path.GetDirectoryName(StreamSettings.UserPath), "transfer-folders"), key + ".json");
        }

        internal static string Choose(Window owner, FileTransfer transfer, string initial, bool foldersOnly = false)
        {
            Window window;
            window = LocalizedXaml.Load<Window>("TransferFolderWindow.xaml");
            window.Resources.MergedDictionaries.Add(owner.Resources);
            window.Owner = owner;
            window.Icon = owner.Icon;
            WindowFrame.Bind(window, (Border)window.FindName("WindowFrame"), (Button)window.FindName("Close"));
            string result = null;
            var picker = new TransferFolderDialog(transfer, initial, chosen =>
            {
                result = chosen;
                window.DialogResult = chosen != null;
            });
            ((ContentControl)window.FindName("FolderPicker")).Content = picker.Content;
            if (foldersOnly)
            {
                picker.Get<Button>("Auto").Visibility = picker.Get<Button>("Inbox").Visibility = Visibility.Collapsed;
            }
            window.Closed += (s, e) => picker.Close();
            return window.ShowDialog() == true ? result : null;
        }

        T Get<T>(string name) where T : class { return (T)Content.FindName(name); }

        internal TransferFolderDialog(FileTransfer transfer, string initial, Action<string> choose)
        {
            this.transfer = transfer;
            Content = LocalizedXaml.Load<UserControl>("TransferFolderPage.xaml");
            directory = string.IsNullOrEmpty(initial) || initial == FileTransfer.AndroidInbox ? Root : initial;
            Content.Loaded += async (s, e) =>
            {
                if (loaded || closed) return;
                loaded = true;
                await Load(directory);
            };
            Get<Button>("Root").Click += async (s, e) => await Load(Root);
            Get<Button>("Up").Click += async (s, e) => await Load(directory.Substring(0, directory.LastIndexOf('/')));
            Get<ListBox>("Folders").MouseDoubleClick += async (s, e) =>
            {
                var folder = Get<ListBox>("Folders").SelectedItem as RemoteEntry;
                if (folder != null) await Load(folder.Path);
            };
            Get<Button>("Open").Click += async (s, e) =>
            {
                var folder = Get<ListBox>("Folders").SelectedItem as RemoteEntry;
                if (folder != null) await Load(folder.Path);
            };
            Get<ListBox>("Folders").SelectionChanged += (s, e) => Get<Button>("Open").IsEnabled = !busy && Get<ListBox>("Folders").SelectedItem != null;
            Get<Button>("Choose").Click += (s, e) => choose(directory);
            Get<Button>("Auto").Click += (s, e) => choose("");
            Get<Button>("Inbox").Click += (s, e) => choose(FileTransfer.AndroidInbox);
            Get<Button>("Cancel").Click += (s, e) => choose(null);
        }

        internal void Close()
        {
            if (closed) return;
            closed = true;
            lifetime.Cancel();
            if (!busy) lifetime.Dispose();
        }

        async Task Load(string path)
        {
            if (busy || closed) return;
            busy = true;
            var folders = Get<ListBox>("Folders");
            var status = Get<TextBlock>("Status");
            folders.IsEnabled = Get<Button>("Open").IsEnabled = Get<Button>("Up").IsEnabled =
                Get<Button>("Choose").IsEnabled = Get<Button>("Root").IsEnabled = false;
            status.Text = Localization.Text("Читаем папки телефона…");
            try
            {
                var entries = await transfer.List(path, lifetime.Token);
                if (closed) return;
                directory = path;
                Get<TextBlock>("Path").Text = path;
                folders.ItemsSource = entries.Where(item => item.IsDirectory).ToArray();
                status.Text = folders.Items.Count == 0 ? Localization.Text("В этой папке нет подпапок.") : "";
                Get<Button>("Choose").IsEnabled = true;
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { if (!closed) status.Text = error.Message; }
            finally
            {
                busy = false;
                if (closed) lifetime.Dispose();
                else
                {
                    Get<Button>("Root").IsEnabled = folders.IsEnabled = true;
                    Get<Button>("Up").IsEnabled = directory != Root;
                    Get<Button>("Open").IsEnabled = folders.SelectedItem != null;
                }
            }
        }
    }
}
