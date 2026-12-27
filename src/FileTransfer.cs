using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Karina
{
    public sealed class TransferReceipt
    {
        public string Path { get; set; }
        public long Bytes { get; set; }
        public string MediaUri { get; set; }
        public string MimeType { get; set; }
    }

    public sealed class RemoteEntry : INotifyPropertyChanged
    {
        public string Name { get; set; }
        public string Path { get; set; }
        public bool IsDirectory { get; set; }
        public long? Bytes { get; set; }
        public DateTime? Modified { get; set; }
        public string SizeLabel { get { return Bytes.HasValue ? TransferQueue.FormatBytes(Bytes.Value) : "—"; } }
        public string DateLabel { get { return Modified.HasValue ? Modified.Value.ToLocalTime().ToString("g") : "—"; } }
        System.Windows.Media.Imaging.BitmapSource preview;
        string previewHint;
        public System.Windows.Media.Imaging.BitmapSource Preview { get { return preview; } set { preview = value; Changed("Preview"); } }
        public bool IsVideo { get { return !IsDirectory && FileSearch.IsVideo(Name); } }
        internal bool CanPreview { get { return IsDirectory || IsVideo || FileTransfer.IsImage(Name); } }
        internal bool NeedsPreview { get { return Preview == null && previewHint == null && CanPreview; } }
        public string PreviewHint { get { return previewHint ?? (IsDirectory ? Localization.Text("Папка") : CanPreview ? Localization.Text("Загрузка превью…") : Localization.Text("Файл")); } set { previewHint = value; Changed("PreviewHint"); } }
        public string Icon { get { return IsDirectory ? "\uE8B7" : IsVideo ? "\uE714" : FileTransfer.IsImage(Name) ? "\uEB9F" : "\uE8A5"; } }
        public event PropertyChangedEventHandler PropertyChanged;
        void Changed(string property) { var handler = PropertyChanged; if (handler != null) handler(this, new PropertyChangedEventArgs(property)); }
        public string Label { get { return (IsDirectory ? "▣  " : "    ") + Name + (IsDirectory ? "/" : ""); } }
    }

    public sealed partial class FileTransfer
    {
        const string AndroidInboxSuffix = "/Android/media/ru.morror.monitor/KarinaInbox";
        internal const string AndroidInbox = "/sdcard" + AndroidInboxSuffix;
        static readonly Regex AlternateInbox = new Regex(@"^/storage/emulated/[0-9]+" + Regex.Escape(AndroidInboxSuffix) + "(?:/|$)", RegexOptions.CultureInvariant);
        readonly string adb;
        readonly string serial;
        readonly TransferHistory history;
        readonly string deviceName;
        readonly bool wireless;
        string folderKey;
        string preparedInbox;
        public FileTransfer(string adb, string serial) { this.adb = adb; this.serial = serial; }
        internal FileTransfer(string adb, Device device, TransferHistory history) : this(adb, device.Serial)
        {
            this.history = history;
            deviceName = device.Model;
            wireless = device.Wireless;
        }

        static bool InKarinaInbox(string path)
        {
            return path == AndroidInbox || path.StartsWith(AndroidInbox + "/", StringComparison.Ordinal) || AlternateInbox.IsMatch(path);
        }

        public static string SharedPath(string path)
        {
            if (string.IsNullOrEmpty(path) || path.Any(char.IsControl) || path.Contains("\\")) throw new ArgumentException(Localization.Text("Недопустимый путь на телефоне."));
            path = path.TrimEnd('/');
            if (path != "/sdcard" && !path.StartsWith("/sdcard/", StringComparison.Ordinal) && !AlternateInbox.IsMatch(path))
                throw new ArgumentException(Localization.Text("Доступна общая память телефона /sdcard."));
            if (path.Contains("//") || path.Split('/').Any(part => part == "." || part == "..") ||
                Regex.IsMatch(path, @"^/sdcard/Android/(data|obb)(/|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                throw new ArgumentException(Localization.Text("Недопустимый путь на телефоне."));
            return path;
        }
        public static string ShellQuote(string value)
        {
            if (value.Any(char.IsControl)) throw new ArgumentException(Localization.Text("Недопустимое имя файла."));
            return "'" + value.Replace("'", "'\\''") + "'";
        }
        public static List<RemoteEntry> ParseListing(string directory, string output)
        {
            directory = SharedPath(directory); var entries = new List<RemoteEntry>();
            foreach (string line in output.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string name = line.TrimEnd('\r'); bool folder = name.EndsWith("/", StringComparison.Ordinal);
                if (folder) name = name.Substring(0, name.Length - 1);
                if (!ValidChild(directory, name)) continue;
                entries.Add(new RemoteEntry { Name = name, Path = SharedPath(directory + "/" + name), IsDirectory = folder });
            }
            return entries.OrderByDescending(e => e.IsDirectory).ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }
        public static string SafeName(string name)
        {
            var invalid = System.IO.Path.GetInvalidFileNameChars();
            name = new string(name.Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
            if (string.IsNullOrEmpty(name)) name = "file";
            if (Regex.IsMatch(name, @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\..*)?$", RegexOptions.IgnoreCase)) name = "_" + name;
            if (name.Length <= 160 && Encoding.UTF8.GetByteCount(name) <= 220) return name;
            int dot = name.LastIndexOf('.');
            string extension = dot > 0 ? Prefix(name.Substring(dot), 40, 80) : "";
            string stem = dot > 0 ? name.Substring(0, dot) : name;
            return Prefix(stem, 160 - extension.Length, 220 - Encoding.UTF8.GetByteCount(extension)).TrimEnd(' ', '.') + extension;
        }

        static string Prefix(string text, int units, int bytes)
        {
            int length = 0;
            while (length < text.Length)
            {
                int count = char.IsSurrogatePair(text, length) ? 2 : 1;
                if (length + count > units || (bytes -= Encoding.UTF8.GetByteCount(text.Substring(length, count))) < 0) break;
                length += count;
            }
            return text.Substring(0, length);
        }

        internal static bool IsPartial(string name)
        {
            return Regex.IsMatch(name, @"(?:^\.karina-(?:share-|qr-)?|\.karina-)[0-9a-f]{32}\.part\z", RegexOptions.CultureInvariant);
        }
        public static string NewLocalPath(string folder, string name)
        {
            Directory.CreateDirectory(folder); name = SafeName(name);
            int dot = name.LastIndexOf('.');
            string stem = dot > 0 ? name.Substring(0, dot) : name;
            string extension = dot > 0 ? name.Substring(dot) : "";
            for (int index = 0; index < 10000; index++)
            {
                string target = System.IO.Path.Combine(folder, stem + (index == 0 ? "" : " (" + index + ")") + extension);
                if (!File.Exists(target) && !Directory.Exists(target)) return target;
            }
            return System.IO.Path.Combine(folder, Guid.NewGuid().ToString("N") + extension);
        }
        public static bool IsImage(string path)
        {
            return new[] { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff", ".webp", ".heic", ".heif", ".avif" }.Contains(System.IO.Path.GetExtension(path).ToLowerInvariant());
        }
        public static string ReceiveFolder()
        {
            IntPtr pointer;
            Guid downloads = new Guid("374DE290-123F-4565-9164-39C4925E467B");
            if (SHGetKnownFolderPath(ref downloads, 0, IntPtr.Zero, out pointer) == 0)
            { try { return System.IO.Path.Combine(Marshal.PtrToStringUni(pointer), "Karina"); } finally { Marshal.FreeCoTaskMem(pointer); } }
            return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Karina");
        }
        [DllImport("shell32.dll")]
        static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);

        async Task<CommandResult> Run(CancellationToken token, params string[] args)
        {
            return await Commands.RunCancellable(adb, 120000, token, new[] { "-s", serial }.Concat(args).ToArray());
        }
        public async Task<List<RemoteEntry>> List(string directory, CancellationToken token, bool requireMetadata = false)
        {
            directory = SharedPath(directory);
            var detailed = await Run(token, "shell", "find " + ShellQuote(directory + "/.") + " -mindepth 1 -maxdepth 1 -exec stat -c '%f|%s|%Y|%n' -- {} +");
            if (detailed.ExitCode == 0) return ParseDetailedListing(directory, detailed.Output);
            if (requireMetadata) throw new IOException(Localization.Text("Не удалось прочитать данные папки: ") + directory);
            var result = await Run(token, "shell", "ls -1pa -- " + ShellQuote(directory));
            if (result.ExitCode != 0) throw new IOException(Localization.Text("Не удалось открыть папку. Проверьте подключение и доступ к общей памяти телефона."));
            return ParseListing(directory, result.Output);
        }

        internal static List<RemoteEntry> ParseDetailedListing(string directory, string output, bool recursive = false, CancellationToken token = default(CancellationToken))
        {
            var entries = new List<RemoteEntry>();
            string prefix = SharedPath(directory) + "/";
            foreach (string line in output.Split('\n'))
            {
                token.ThrowIfCancellationRequested();
                var fields = line.TrimEnd('\r').Split(new[] { '|' }, 4);
                int mode;
                long bytes, epoch;
                if (fields.Length != 4 || !fields[3].StartsWith(prefix, StringComparison.Ordinal) ||
                    !int.TryParse(fields[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out mode) ||
                    !long.TryParse(fields[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out bytes) || bytes < 0 ||
                    !long.TryParse(fields[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out epoch)) continue;
                string name = fields[3].Substring(prefix.Length);
                if (name.StartsWith("./", StringComparison.Ordinal)) name = name.Substring(2);
                string path = prefix + name;
                int slash = recursive ? name.LastIndexOf('/') : -1;
                string parent = slash < 0 ? directory : prefix + name.Substring(0, slash);
                name = name.Substring(slash + 1);
                int kind = mode & 0xf000;
                if (kind != 0x4000 && kind != 0x8000 || !ValidChild(parent, name)) continue;
                DateTime? modified = null;
                try { modified = DateTimeOffset.FromUnixTimeSeconds(epoch).UtcDateTime; }
                catch (ArgumentOutOfRangeException) { }
                entries.Add(new RemoteEntry { Name = name, Path = path, IsDirectory = kind == 0x4000,
                    Bytes = kind == 0x8000 ? (long?)bytes : null, Modified = modified });
            }
            return entries.OrderByDescending(entry => entry.IsDirectory).ThenBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        static bool ValidEntryName(string name)
        {
            return name.Length != 0 && name != "." && name != ".." && !name.Any(char.IsControl) &&
                !name.Contains("/") && !name.Contains("\\") &&
                !IsPartial(name);
        }

        internal async Task<string> FolderKey(CancellationToken token)
        {
            return await VerifiedSerial(token) ?? serial;
        }

        internal async Task<string> VerifiedSerial(CancellationToken token)
        {
            if (folderKey != null) return folderKey;
            string identity = null;
            try
            {
                var result = await Commands.RunCancellable(adb, 3000, token, "-s", serial, "shell", "getprop ro.serialno");
                string candidate = result.Output.Trim();
                if (result.ExitCode == 0 && Regex.IsMatch(candidate, @"^[\w.-]{2,128}$") &&
                    !candidate.Equals("unknown", StringComparison.OrdinalIgnoreCase)) identity = candidate;
            }
            catch (TimeoutException) { }
            if (identity != null) folderKey = identity;
            return identity;
        }

        public Task<string> Pull(string remote, string destination, CancellationToken token, bool replaceExisting = false,
            Action<long, long> progress = null)
        {
            return PullWithHistory(remote, destination, token, replaceExisting, progress, null);
        }

        internal Task<string> PullWithHistory(string remote, string destination, CancellationToken token, bool replaceExisting,
            Action<long, long> progress, string operationId, long? listedBytes = null, Action beforeCommit = null, string baseDigest = null, string sourceDigest = null)
        {
            var entry = new TransferHistoryEntry { LocalPath = destination, RemotePath = remote,
                OperationId = operationId ?? Guid.NewGuid().ToString("N") };
            return Track(entry, () => PullFile(remote, destination, token, replaceExisting, progress, listedBytes, beforeCommit, baseDigest, sourceDigest), path => entry.LocalPath = path);
        }

        async Task<string> PullFile(string remote, string destination, CancellationToken token, bool replaceExisting,
            Action<long, long> progress, long? listedBytes, Action beforeCommit, string baseDigest = null, string sourceDigest = null)
        {
            token.ThrowIfCancellationRequested();
            remote = SharedPath(remote); destination = System.IO.Path.GetFullPath(destination);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(destination));
            if (!replaceExisting && File.Exists(destination)) throw new IOException(Localization.Text("Файл на ПК уже существует. Выберите другое имя."));
            string partial = Path.Combine(Path.GetDirectoryName(destination), ".karina-" + Guid.NewGuid().ToString("N") + ".part");
            try
            {
                long? expected = listedBytes ?? await RemoteSize(remote, token, 10000);
                if (!expected.HasValue) throw new IOException(Localization.Text("Не удалось определить размер файла на телефоне: ") + System.IO.Path.GetFileName(remote));
                if (progress != null) progress(0, expected.Value);
                var result = Flow != null ? await StreamCopy(false, remote, partial, expected.Value, progress, token)
                    : await CopyWithProgress(token, bytes => { if (progress != null) progress(bytes, expected.Value); },
                    ct => Task.FromResult(File.Exists(partial) ? (long?)new FileInfo(partial).Length : null), "pull", remote, partial);
                token.ThrowIfCancellationRequested();
                if (result.ExitCode != 0 || !File.Exists(partial))
                    throw new IOException(Localization.Text("Файл с телефона не скопирован полностью. Проверьте подключение и повторите передачу."));
                long actual = new FileInfo(partial).Length;
                if (actual != expected.Value && listedBytes.HasValue)
                    expected = await RemoteSize(remote, token, 10000);
                if (actual != expected)
                    throw new IOException(Localization.Text("Файл с телефона не скопирован полностью. Проверьте подключение и повторите передачу."));
                token.ThrowIfCancellationRequested();
                string digest = await Verify(remote, partial, token);
                if (sourceDigest != null && digest != sourceDigest) throw Conflict(remote);
                using (var guard = baseDigest == null ? null :
                    File.Open(destination, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                {
                    if (guard != null && await LocalDigest(destination, token) != baseDigest) throw Conflict(destination);
                    token.ThrowIfCancellationRequested();
                    if (beforeCommit != null) beforeCommit();
                    if (replaceExisting && File.Exists(destination)) File.Replace(partial, destination, null);
                    else File.Move(partial, destination);
                }
                if (progress != null) progress(actual, actual);
                return destination;
            }
            finally { if (File.Exists(partial)) File.Delete(partial); }
        }

        async Task<long?> RemoteSize(string remote, CancellationToken token, int timeout)
        {
            var size = await Commands.RunCancellable(adb, timeout, token, "-s", serial, "shell", "stat -c %s -- " + ShellQuote(remote));
            long bytes;
            return size.ExitCode == 0 && long.TryParse(size.Output.Trim(), out bytes) && bytes >= 0 ? (long?)bytes : null;
        }

        async Task<CommandResult> CopyWithProgress(CancellationToken token, Action<long> report,
            Func<CancellationToken, Task<long?>> sample, params string[] args)
        {
            using (var active = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                var copy = Commands.RunCancellable(adb, Timeout.Infinite, active.Token, new[] { "-s", serial }.Concat(args).ToArray());
                var idle = Stopwatch.StartNew();
                long observed = 0;
                Exception sampleFailure = null;
                try
                {
                    while (await Task.WhenAny(copy, Task.Delay(750, active.Token)) != copy)
                    {
                        active.Token.ThrowIfCancellationRequested();
                        long? bytes = null;
                        try { bytes = await sample(active.Token); }
                        catch (TimeoutException) { }
                        catch (FileNotFoundException) { }
                        if (copy.IsCompleted) break;
                        if (bytes.HasValue && bytes.Value > observed)
                        {
                            observed = bytes.Value;
                            idle.Restart();
                        }
                        report(observed);
                        if (idle.Elapsed >= TimeSpan.FromSeconds(45))
                            throw new TimeoutException(Localization.Text("45 секунд без прогресса. Проверьте подключение и повторите передачу."));
                    }
                }
                catch (Exception error) { sampleFailure = error; }
                if (sampleFailure == null) return await copy;
                active.Cancel();
                try { await copy; } catch (Exception) { }
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(sampleFailure).Throw();
                return null;
            }
        }

        // A view is temporary and should never appear as a saved file in transfer history.
        internal async Task<System.Windows.Media.Imaging.BitmapSource> ReadPhoto(RemoteEntry entry, CancellationToken token)
        {
            if (!IsImage(entry.Name) || entry.IsDirectory) throw new ArgumentException();
            string path = Path.Combine(Path.GetTempPath(), "Karina-photo-" + Guid.NewGuid().ToString("N"));
            try
            {
                await PullFile(entry.Path, path, token, false, null, entry.Bytes, null);
                return await Task.Run(() =>
                {
                    using (var stream = File.OpenRead(path))
                        return PhotoImages.Decode(stream, false);
                }, token);
            }
            finally { if (File.Exists(path)) File.Delete(path); }
        }

        internal async Task<byte[]> ReadGalleryPreview(RemoteEntry entry, CancellationToken token)
        {
            if (entry.IsDirectory)
            {
                // Only immediate children, in the same name order as the default gallery.
                // Avoid a stat for every file in every visible folder.
                string folder = SharedPath(entry.Path);
                var list = await Run(token, "shell", "ls -1pa -- " + ShellQuote(folder));
                if (list.ExitCode != 0) return null;
                entry = await Task.Run(() => ParseListing(folder, list.Output)
                    .FirstOrDefault(child => !child.IsDirectory && !child.Name.StartsWith(".")), token);
                if (entry == null) return null;
            }
            return await ReadPreview(entry.Path, token, listedBytes: entry.Bytes);
        }

        static readonly Lazy<string> PreviewHelper = new Lazy<string>(() =>
        {
            using (var stream = typeof(FileTransfer).Assembly.GetManifestResourceStream("VideoThumbnail.zip"))
            using (var buffer = new MemoryStream())
            {
                stream.CopyTo(buffer);
                return Convert.ToBase64String(buffer.ToArray());
            }
        });

        async Task<byte[]> ReadVideoPreview(string remote, CancellationToken token, long budget)
        {
            // Run the bundled helper without installing an APK. Each invocation owns
            // its temporary DEX archive, including when scrolling cancels a preview.
            string command = "p=$(mktemp /data/local/tmp/karina-thumb-XXXXXXXX) || exit 1; " +
                "trap 'rm -f \"$p\"' EXIT; echo " + PreviewHelper.Value +
                " | base64 -d > \"$p\" && chmod 400 \"$p\" && CLASSPATH=\"$p\" app_process / VideoThumbnail " + ShellQuote(remote);
            var result = await Commands.RunCancellable(adb, 8000, token, "-s", serial, "shell", command);
            if (result.ExitCode != 0 || result.Output.Length > 256 * 1024) return null;
            string encoded = result.Output.Trim();
            if (!encoded.StartsWith("/9j/", StringComparison.Ordinal)) return null;
            byte[] frame = Convert.FromBase64String(encoded);
            return frame.Length <= budget ? frame : null;
        }

        public async Task<byte[]> ReadPreview(string remote, CancellationToken token, long budget = 8 * 1024 * 1024, long? listedBytes = null)
        {
            remote = SharedPath(remote);
            if (FileSearch.IsVideo(remote)) return await ReadVideoPreview(remote, token, budget);
            if (!IsImage(remote)) return null;
            long? bytes = listedBytes ?? await RemoteSize(remote, token, 10000);
            if (!bytes.HasValue || bytes < 1 || bytes > Math.Min(budget, 8 * 1024 * 1024)) return null;
            string temporary = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "Karina-preview-" + Guid.NewGuid().ToString("N"));
            try
            {
                var result = await Run(token, "pull", remote, temporary);
                token.ThrowIfCancellationRequested();
                if (result.ExitCode != 0 || !File.Exists(temporary)) return null;
                // Recheck in case the file changed after stat.
                if (new FileInfo(temporary).Length > Math.Min(budget, 8 * 1024 * 1024)) return null;
                return await Task.Run(() => File.ReadAllBytes(temporary), token);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        public Task<TransferReceipt> Push(string source, CancellationToken token)
        {
            return Push(new LocalTransferItem(source, ""), "", token, null);
        }

        internal Task<TransferReceipt> Push(LocalTransferItem item, string destination, CancellationToken token, Action<long, long> progress)
        {
            var entry = new TransferHistoryEntry { LocalPath = item.FullName, Destination = destination,
                ToPhone = true, RelativeFolder = item.RelativeFolder, IsDirectory = item.IsDirectory, OperationId = item.Id };
            return Track(entry, async () =>
            {
                try { return await PushFile(item, destination, token, progress); }
                finally
                {
                    entry.UploadDigest = item.SourceDigest;
                    entry.UploadTargetFolder = item.TargetFolder;
                    entry.UploadTargetPath = item.TargetPath;
                    entry.UploadCommitAttempted = item.CommitAttempted;
                }
            }, receipt => entry.RemotePath = receipt.Path);
        }

        internal async Task Retry(TransferHistoryEntry entry, CancellationToken token)
        {
            if (entry.ToPhone)
            {
                var item = new LocalTransferItem(entry.LocalPath, entry.RelativeFolder ?? "", entry.IsDirectory, entry.OperationId);
                item.SourceDigest = entry.UploadDigest;
                if (entry.UploadCommitAttempted)
                {
                    item.TargetDevice = serial;
                    item.TargetFolder = SharedPath(entry.UploadTargetFolder);
                    item.TargetPath = SharedPath(entry.UploadTargetPath);
                    item.CommitAttempted = true;
                }
                await Push(item, entry.Destination, token, null);
            }
            else
            {
                string destination = NewLocalPath(Path.GetDirectoryName(entry.LocalPath), Path.GetFileName(entry.LocalPath));
                await PullWithHistory(entry.RemotePath, destination, token, false, null, entry.OperationId);
            }
        }

        async Task<T> Track<T>(TransferHistoryEntry entry, Func<Task<T>> copy, Action<T> completed)
        {
            if (history == null) return await copy();
            entry.DeviceId = serial;
            entry.DeviceName = deviceName;
            entry.DeviceIdentity = folderKey;
            entry.Wireless = wireless;
            try
            {
                T result = await copy();
                completed(result);
                entry.State = "completed";
                return result;
            }
            catch (OperationCanceledException) { entry.State = "canceled"; throw; }
            catch { entry.State = "failed"; throw; }
            finally { history.Add(entry); }
        }

        internal Func<string, bool> KeepBoth;

        internal static IOException Conflict(string path)
        {
            return new IOException(Localization.Text("Конфликт версий. Файл изменился: ") + path);
        }

        async Task<TransferReceipt> PushFile(LocalTransferItem item, string destination, CancellationToken token, Action<long, long> progress)
        {
            string source = item.FullName;
            string directory = string.IsNullOrEmpty(destination)
                ? (FileTransfer.IsImage(source) && item.RelativeFolder.Length == 0 && !item.IsDirectory ? "/sdcard/Pictures/Karina" : "/sdcard/Download/Karina")
                : SharedPath(destination);
            if (directory == AndroidInbox || directory.StartsWith(AndroidInbox + "/", StringComparison.Ordinal))
                directory = await PrepareAndroidInbox(token) + directory.Substring(AndroidInbox.Length);
            if (item.RelativeFolder.Length != 0) directory = SharedPath(directory + "/" + item.RelativeFolder);
            var folder = await Run(token, "shell", "mkdir -p -- " + ShellQuote(directory));
            if (folder.ExitCode != 0) throw new IOException(Localization.Text("Не удалось создать папку на телефоне: ") + directory);
            if (item.IsDirectory) return new TransferReceipt { Path = directory };
            if (!File.Exists(source)) throw new FileNotFoundException(Localization.Text("Файл на ПК не найден."));
            using (var guard = File.OpenRead(source))
                return await UploadLocked(item, destination, directory, guard.Length, token, progress);
        }

        async Task<TransferReceipt> UploadLocked(LocalTransferItem item, string destination, string directory,
            long expected, CancellationToken token, Action<long, long> progress)
        {
            string source = item.FullName;
            string name = SafeName(Path.GetFileName(source));
            string partial = directory + "/.karina-" + item.Id + ".part";
            string digest = await LocalDigest(source, token);
            bool changed = item.SourceDigest != null && digest != item.SourceDigest;
            string remote = item.TargetDevice == serial && item.TargetFolder == directory && item.CommitAttempted ? item.TargetPath : null;
            if (!changed && remote != null)
            {
                if (await RemoteSize(remote, token, 5000) != null)
                {
                    if (await RemoteDigest(remote, token) == digest)
                    {
                        item.SourceDigest = digest;
                        return await CompleteUpload(remote, expected, token);
                    }
                    changed = true;
                }
                else if ((await Run(token, "shell", "test ! -e " + ShellQuote(remote))).ExitCode != 0)
                    throw Conflict(remote);
            }
            if (changed && (item.SyncTarget != null || KeepBoth == null || !KeepBoth(source))) throw Conflict(source);
            token.ThrowIfCancellationRequested();
            item.SourceDigest = digest;
            bool automaticFile = string.IsNullOrEmpty(destination) && item.RelativeFolder.Length == 0;
            remote = item.SyncTarget != null ? SharedPath(directory + "/" + Path.GetFileName(source))
                : await FindDestination(directory, name, automaticFile, changed ? Guid.NewGuid().ToString("N") : item.Id, token);
            item.TargetDevice = serial;
            item.TargetFolder = directory;
            item.TargetPath = remote;
            item.CommitAttempted = false;
            if (progress != null) progress(0, expected);
            Exception transferError = null;
            try
            {
                var pushed = Flow != null ? await StreamCopy(true, partial, source, expected, progress, token)
                    : await CopyWithProgress(token, bytes => { if (progress != null) progress(bytes, expected); },
                    ct => RemoteSize(partial, ct, 3000), "push", source, partial);
                token.ThrowIfCancellationRequested();
                if (pushed.ExitCode != 0) throw new IOException(Localization.Text("Не удалось отправить файл. Проверьте подключение и свободное место на телефоне."));
                await Verify(partial, source, token, digest);
                token.ThrowIfCancellationRequested();
                item.CommitAttempted = true;
                string sourceArgument = ShellQuote(partial), targetArgument = ShellQuote(remote);
                // Verify and rename in one shell call. A size mismatch must leave the partial uncommitted.
                string verifySize = "test \"$(stat -c %s -- " + sourceArgument + ")\" = " + expected.ToString(CultureInfo.InvariantCulture) + " || exit 42; ";
                string verify = " && test ! -e " + sourceArgument + " && test -f " + targetArgument;
                bool replace = !string.IsNullOrEmpty(item.SyncTarget);
                if (replace)
                {
                    // Check the agreed content on the device immediately before the rename.
                    verifySize += "h=$(sha256sum < " + targetArgument + ") && test \"${h%% *}\" = " +
                        ShellQuote(item.SyncTarget) + " || exit 43; ";
                }
                string move = replace ? "mv -fT -- " : "mv -nT -- ";
                var commit = await Run(token, "shell", verifySize + move + sourceArgument + " " + targetArgument + verify);
                if (commit.ExitCode != 0 && Regex.IsMatch(commit.Combined, @"(?i)(unknown|invalid|unrecognized|bad) option[^\r\n]*\bT\b"))
                    commit = await Run(token, "shell", verifySize + "test ! -d " + targetArgument + (replace ? " && mv -f -- " : " && mv -n -- ") + sourceArgument + " " + targetArgument + verify);
                if (commit.ExitCode != 0)
                {
                    if (commit.ExitCode == 42 || commit.ExitCode == 43) item.CommitAttempted = false;
                    if (commit.ExitCode == 43) throw Conflict(remote);
                    throw new IOException(Localization.Text(commit.ExitCode == 42
                        ? "Телефон не подтвердил полный размер файла. Передача не завершена; повторите попытку."
                        : "Не удалось сохранить файл под выбранным именем. Повторите передачу."));
                }
            }
            catch (Exception error) { transferError = error; }
            if (transferError != null)
            {
                // This is the newly generated destination of this operation, never the source.
                if (!item.CommitAttempted)
                    try { await Commands.Run(adb, 3000, "-s", serial, "shell", "rm -f -- " + ShellQuote(partial)); } catch (Exception) { }
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(transferError).Throw();
            }
            await Verify(remote, source, token, digest);
            return await CompleteUpload(remote, expected, token);
        }

        Task<TransferReceipt> CompleteUpload(string path, long length, CancellationToken token)
        {
            var receipt = new TransferReceipt { Path = path, Bytes = length };
            return InKarinaInbox(path) ? Task.FromResult(receipt) : Index(receipt, token);
        }

        async Task<string> PrepareAndroidInbox(CancellationToken token)
        {
            if (preparedInbox != null) return preparedInbox;
            var current = await Run(token, "shell", "am", "get-current-user");
            int user;
            if (current.ExitCode != 0 || !int.TryParse(current.Output.Trim(), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out user))
                throw new IOException(Localization.Text("Не удалось определить активного пользователя Android."));
            string userId = user.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var result = await Run(token, "shell", "content", "call", "--user", userId, "--uri", "content://ru.morror.monitor.share", "--method", "prepare-inbox");
            string inbox = "/storage/emulated/" + userId + AndroidInboxSuffix;
            if (result.ExitCode != 0 || result.Output.Trim() != "Result: Bundle[{path=" + inbox + "}]")
                throw new IOException(Localization.Text("Входящие Karina недоступны. Установите или обновите Karina на телефоне и разблокируйте устройство."));
            preparedInbox = user == 0 ? AndroidInbox : inbox;
            return preparedInbox;
        }

        async Task<string> FindDestination(string directory, string name, bool automatic, string id, CancellationToken token)
        {
            string target = directory + "/" + name;
            if (!automatic && (await Run(token, "shell", "test ! -e " + ShellQuote(target))).ExitCode == 0) return target;
            return directory + "/" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + id.Substring(0, 8) + "-" + name;
        }

        async Task<TransferReceipt> Index(TransferReceipt receipt, CancellationToken token)
        {
            string remote = receipt.Path;
            try
            {
                var scan = await Commands.RunCancellable(adb, 10000, token, "-s", serial, "shell", "content call --uri content://media --method scan_file --arg " + ShellQuote(remote));
                if (scan.ExitCode != 0 || scan.Combined.Contains("Exception") || scan.Combined.Contains("Error"))
                {
                    string uri = "file://" + string.Join("/", remote.Split('/').Select(Uri.EscapeDataString));
                    await Commands.RunCancellable(adb, 4000, token, "-s", serial, "shell", "am broadcast -a android.intent.action.MEDIA_SCANNER_SCAN_FILE -d " + ShellQuote(uri));
                }
                var resolved = await Commands.RunCancellable(adb, 3000, token, "-s", serial, "shell", "realpath -- " + ShellQuote(remote));
                string exactPath = resolved.ExitCode == 0 && resolved.Output.Trim().StartsWith("/", StringComparison.Ordinal)
                    ? resolved.Output.Trim() : "/storage/emulated/0/" + remote.Substring("/sdcard/".Length);
                string where = "_data='" + exactPath.Replace("'", "''") + "'";
                var query = await Commands.RunCancellable(adb, 5000, token, "-s", serial, "shell", "content query --uri content://media/external/file --projection _id:mime_type --where " + ShellQuote(where));
                var match = Regex.Match(query.Output, @"\b_id=(\d+),\s*mime_type=([a-zA-Z0-9.+/-]+)");
                if (query.ExitCode == 0 && match.Success)
                {
                    receipt.MediaUri = "content://media/external/file/" + match.Groups[1].Value;
                    receipt.MimeType = match.Groups[2].Value;
                }
            }
            catch (Exception) { } // The file is already delivered; gallery indexing is best effort.
            return receipt;
        }
        public async Task OpenOnPhone(TransferReceipt receipt, CancellationToken token)
        {
            if (receipt == null || string.IsNullOrEmpty(receipt.MediaUri) || !Regex.IsMatch(receipt.MediaUri, @"^content://media/external/file/\d+$"))
                throw new IOException(Localization.Text("Откройте приложение «Файлы» на телефоне и папку Pictures/Karina или Download/Karina."));
            var result = await Run(token, "shell", "am start -a android.intent.action.VIEW -d " + ShellQuote(receipt.MediaUri) + " -t " + ShellQuote(receipt.MimeType) + " -f 1");
            if (result.ExitCode != 0 || result.Combined.Contains("Error:") || result.Combined.Contains("Exception"))
                throw new IOException(Localization.Text("Не удалось открыть файл автоматически. Откройте папку Karina в приложении «Файлы» на телефоне."));
        }
        public async Task<string> Screenshot(string folder, CancellationToken token)
        {
            Directory.CreateDirectory(folder);
            string name = "Screen-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".png";
            string partial = Path.Combine(folder, ".karina-" + Guid.NewGuid().ToString("N") + ".part");
            try
            {
                await CapturePng(partial, token);
                token.ThrowIfCancellationRequested();
                using (var file = File.OpenRead(partial))
                {
                    byte[] header = new byte[8]; int read = file.Read(header, 0, header.Length);
                    if (read != 8 || !header.SequenceEqual(new byte[] { 137,80,78,71,13,10,26,10 })) throw new IOException(Localization.Text("Телефон не вернул изображение экрана."));
                }
                string target = NewLocalPath(folder, name);
                File.Move(partial, target);
                return target;
            }
            finally { if (File.Exists(partial)) File.Delete(partial); }
        }
        async Task CapturePng(string destination, CancellationToken token)
        {
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            using (var process = new Process { StartInfo = Commands.StartInfo(adb, new[] { "-s", serial, "exec-out", "screencap", "-p" }) })
            {
                timeout.CancelAfter(20000); timeout.Token.ThrowIfCancellationRequested(); process.Start();
                using (timeout.Token.Register(() => { try { if (!process.HasExited) process.Kill(); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { } }))
                {
                    var errors = process.StandardError.ReadToEndAsync();
                    try
                    {
                        using (var file = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                        {
                            byte[] buffer = new byte[65536]; int read; long total = 0;
                            while ((read = await process.StandardOutput.BaseStream.ReadAsync(buffer, 0, buffer.Length, timeout.Token)) > 0)
                            {
                                total += read;
                                if (total > 64L * 1024 * 1024) throw new IOException(Localization.Text("Снимок слишком большой для передачи в буфер."));
                                await file.WriteAsync(buffer, 0, read, timeout.Token);
                            }
                        }
                        timeout.Token.ThrowIfCancellationRequested();
                        await Task.Run(() => process.WaitForExit()); await errors;
                        if (process.ExitCode != 0) throw new IOException(Localization.Text("Не удалось получить снимок экрана телефона."));
                    }
                    catch
                    {
                        try { if (!process.HasExited) process.Kill(); } catch (InvalidOperationException) { }
                        token.ThrowIfCancellationRequested();
                        if (timeout.IsCancellationRequested) throw new TimeoutException(Localization.Text("Телефон не ответил на запрос снимка экрана."));
                        throw;
                    }
                }
            }
        }
    }
}
