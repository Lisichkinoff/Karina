using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace Karina
{
    internal sealed class FolderPair
    {
        public string Id { get; set; }
        public string Device { get; set; }
        public string Phone { get; set; }
        public string Computer { get; set; }
        public int Direction { get; set; } // 0 phone to PC, 1 PC to phone, 2 both
        public bool Changes { get; set; }
        public bool Automatic { get; set; }
        public override string ToString()
        {
            return Phone.Substring(8) + new[] { "  →  ", "  ←  ", "  ↔  " }[Direction] + Computer + "\n" +
                Localization.Text(Changes ? "Новые и изменённые" : "Только новые") + "  ·  " +
                Localization.Text(Automatic ? "При подключении" : "Вручную");
        }
    }

    internal sealed class FolderSync
    {
        readonly string state;
        readonly List<FolderPair> pairs;
        readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 67108864 };
        readonly HashSet<string> connected = new HashSet<string>();
        readonly Dictionary<string,string> messages = new Dictionary<string,string>();
        internal readonly TransferBandwidth Bandwidth = new TransferBandwidth();
        internal event Action Changed;
        internal FolderPair Current { get; private set; }
        internal TransferQueue Queue { get; private set; }
        internal double Progress { get; private set; }
        CancellationTokenSource active;
        bool polling;

        internal string StorageError { get; private set; }

        internal static bool SupportedRate(int rate)
        {
            return rate == 0 || rate == 1 || rate == 2 || rate == 4 || rate == 8 || rate == 16 || rate == 32;
        }

        internal FolderSync(string state)
        {
            this.state = state;
            try
            {
                pairs = Read<List<FolderPair>>("folders") ?? new List<FolderPair>();
                foreach (var pair in pairs)
                {
                    Guid id;
                    if (pair == null || !Guid.TryParseExact(pair.Id, "N", out id) || string.IsNullOrEmpty(pair.Device) ||
                        pair.Direction < 0 || pair.Direction > 2 || !Path.IsPathRooted(pair.Computer) ||
                        FileTransfer.ManagedPath(pair.Phone) != pair.Phone)
                        throw new InvalidDataException();
                }
            }
            catch (Exception error)
            {
                StorageError = Localization.Text("Не удалось прочитать пары. Изменения не сохранятся. ") + error.Message;
                pairs = new List<FolderPair>();
            }
            LoadRate();
        }

        internal static TransferBandwidth ExplorerBandwidth(string state)
        {
            var sync = new FolderSync(state);
            sync.Bandwidth.RefreshLimits = () =>
            {
                sync.LoadRate();
                sync.Bandwidth.Streaming = TransferBandwidth.WirelessMirrorActive();
            };
            return sync.Bandwidth;
        }

        void LoadRate()
        {
            Bandwidth.Megabytes = 0;
            Bandwidth.Adaptive = true;
            try
            {
                var limits = Read<int[]>("rate");
                if (limits != null && limits.Length == 2)
                {
                    Bandwidth.Megabytes = SupportedRate(limits[0]) ? limits[0] : 0;
                    Bandwidth.Adaptive = limits[1] != 0;
                }
            }
            catch (Exception error) { System.Diagnostics.Trace.WriteLine(error); }
        }

        internal void SaveRate()
        {
            Save("rate", new[] { Bandwidth.Megabytes, Bandwidth.Adaptive ? 1 : 0 });
        }

        string FileName(string key)
        {
            if (key != "folders" && key != "rate") key = Guid.ParseExact(key, "N").ToString("N");
            return state == null ? null : Path.Combine(state, key + ".json");
        }

        T Read<T>(string key) where T : class
        {
            string path = FileName(key);
            if (path == null) return null;
            try { return json.Deserialize<T>(File.ReadAllText(path)); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        void Save(string key, object data)
        {
            if (state == null) throw new IOException(Localization.Text("Хранилище недоступно. Изменения не сохранены."));
            if (key == "folders" && StorageError != null) throw new IOException(StorageError);
            Directory.CreateDirectory(state);
            string file = FileName(key), temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, json.Serialize(data));
                if (File.Exists(file)) File.Replace(temp, file, null);
                else File.Move(temp, file);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        internal FolderPair[] For(string device) { return pairs.Where(p => p.Device == device).ToArray(); }
        internal void Add(FolderPair pair)
        {
            if (string.IsNullOrEmpty(pair.Device) || !Directory.Exists(pair.Computer)) throw new IOException(Localization.Text("Выберите обе папки."));
            pair.Phone = FileTransfer.ManagedPath(pair.Phone);
            pair.Computer = new DirectoryInfo(pair.Computer).FullName;
            if (pair.Computer.Length > Path.GetPathRoot(pair.Computer).Length) pair.Computer = pair.Computer.TrimEnd('\\');
            if (pairs.Any(p => p.Device == pair.Device && p.Phone.Equals(pair.Phone, StringComparison.OrdinalIgnoreCase) &&
                p.Computer.Equals(pair.Computer, StringComparison.OrdinalIgnoreCase)))
                throw new IOException(Localization.Text("Эта пара папок уже есть."));
            pair.Id = Guid.NewGuid().ToString("N");
            Save("folders", pairs.Concat(new[] { pair }).ToList());
            pairs.Add(pair);
            connected.Add(pair.Device);
        }
        internal void Remove(FolderPair pair)
        {
            if (pair == Current || pair == null) return;
            Save("folders", pairs.Where(p => p != pair).ToList());
            pairs.Remove(pair);
            string path = FileName(pair.Id);
            if (File.Exists(path)) File.Delete(path);
        }

        internal void DisableAutomatic(string device)
        {
            var rules = For(device).Where(p => p.Automatic).ToArray();
            if (rules.Length == 0) return;
            foreach (var rule in rules) rule.Automatic = false;
            try { Save("folders", pairs); }
            catch { foreach (var rule in rules) rule.Automatic = true; throw; }
            if (rules.Contains(Current)) Cancel();
            if (Changed != null) Changed();
        }

        internal void Cancel() { if (active != null) active.Cancel(); }
        internal string Message(string device)
        {
            if (StorageError != null) return StorageError;
            string value;
            return device != null && messages.TryGetValue(device, out value) ? value : "";
        }
        void Report(string device, string text)
        {
            messages[device] = text;
            if (Changed != null) Changed();
        }

        internal async Task Poll(string adb, TransferHistory history, CancellationToken token)
        {
            if (polling || Current != null || !pairs.Any(p => p.Automatic)) return;
            polling = true;
            try
            {
                var phones = await Commands.ListDevices(adb, token);
                var seen = new HashSet<string>();
                foreach (var phone in phones.Where(p => p.Ready).OrderBy(p => p.Wireless))
                {
                    if (Current != null) return;
                    var transfer = new FileTransfer(adb, phone, history);
                    string device = await transfer.FolderKey(token);
                    if (!transfer.StableIdentity(device) || !seen.Add(device) || connected.Contains(device)) continue;
                    foreach (var pair in For(device).Where(p => p.Automatic))
                    {
                        if (Current != null || token.IsCancellationRequested) return;
                        if (pair.Automatic && pairs.Contains(pair)) await Run(pair, transfer, token);
                    }
                    connected.Add(device);
                }
                connected.IntersectWith(seen);
            }
            finally { polling = false; }
        }

        static string LocalStamp(string path)
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length + ":" + info.LastWriteTimeUtc.Ticks : "";
        }

        static string PhoneStamp(RemoteEntry item)
        {
            return item == null ? "" : item.Bytes.Value + ":" + new DateTimeOffset(item.Modified.Value).ToUnixTimeSeconds();
        }

        static void ValidateLocal(string root, string path)
        {
            for (string part = path; part != null; part = Path.GetDirectoryName(part))
            {
                if ((Directory.Exists(part) || File.Exists(part)) && (File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException(Localization.Text("Ссылка на другую папку: ") + part);
                if (string.Equals(part, root, StringComparison.OrdinalIgnoreCase)) return;
            }
            throw new IOException(Localization.Text("Недопустимое имя файла."));
        }

        static Dictionary<string,string> LocalFiles(string root, CancellationToken token, out int skipped, Action<string> skippedLink)
        {
            ValidateLocal(root, root);
            var files = LocalTransferItem.Expand(Directory.EnumerateFileSystemEntries(root), token, out skipped, true, skippedLink);
            return files.Where(f => !f.IsDirectory && !FileTransfer.IsPartial(Path.GetFileName(f.FullName)))
                .ToDictionary(f => f.FullName.Substring(root.TrimEnd('\\').Length + 1).Replace('\\','/'), f => LocalStamp(f.FullName), StringComparer.OrdinalIgnoreCase);
        }

        internal async Task Run(FolderPair pair, FileTransfer transfer, CancellationToken token)
        {
            if (Current != null || !pairs.Contains(pair)) return;
            Current = pair;
            active = CancellationTokenSource.CreateLinkedTokenSource(token);
            token = active.Token;
            Progress = 0;
            string device = pair.Device;
            var previous = transfer.Flow;
            transfer.Flow = new TransferFlow(Bandwidth);
            string result;
            try
            {
                Report(device, Localization.Text("Сравниваем папки…"));
                if (!transfer.StableIdentity(device) || await transfer.FolderKey(token) != device)
                    throw new IOException(Localization.Text("Не удалось подтвердить устройство."));
                var known = new Dictionary<string,string>(Read<Dictionary<string,string>>(pair.Id) ??
                    new Dictionary<string,string>(), StringComparer.OrdinalIgnoreCase);
                int skipped = 0, links = 0;
                var local = await Task.Run(() => LocalFiles(pair.Computer, token, out skipped, path => links++), token);
                var remote = await transfer.Tree(FileTransfer.ManagedPath(pair.Phone), token);
                var phone = remote.Where(e => !e.IsDirectory).ToDictionary(e => e.Path.Substring(pair.Phone.Length + 1), StringComparer.OrdinalIgnoreCase);
                var jobs = new List<TransferJob>();
                var conflicts = new List<string>();
                foreach (string key in phone.Keys.Union(local.Keys, StringComparer.OrdinalIgnoreCase))
                {
                    token.ThrowIfCancellationRequested();
                    string name = key;
                    if (name.Split('/').Any(s => FileTransfer.SafeName(s) != s))
                    { conflicts.Add(name); continue; }
                    string pc = Path.Combine(pair.Computer, name.Replace('/','\\'));
                    string android = FileTransfer.SharedPath(pair.Phone + "/" + name);
                    RemoteEntry entry;
                    phone.TryGetValue(name, out entry);
                    string l, baseline;
                    if (!local.TryGetValue(name, out l)) l = "";
                    string r = PhoneStamp(entry);
                    bool upload = r == "";
                    if (upload && pair.Direction == 0 || l == "" && pair.Direction == 1) continue;
                    string pcDigest = null, phoneDigest = null;
                    if (!upload && l != "")
                    {
                        if (!pair.Changes) continue;
                        ValidateLocal(pair.Computer, pc);
                        pcDigest = await FileTransfer.LocalDigest(pc, token);
                        phoneDigest = await transfer.RemoteDigest(android, token);
                        if (pcDigest == phoneDigest)
                        {
                            known[name] = pcDigest;
                            continue;
                        }
                        // Legacy size/time pairs cannot authorize a replacement.
                        known.TryGetValue(name, out baseline);
                        if (phoneDigest == baseline && pair.Direction != 0) upload = true;
                        else if (pcDigest == baseline && pair.Direction != 1) upload = false;
                        else { conflicts.Add(name); continue; }
                    }
                    long? size = upload ? new FileInfo(pc).Length : entry.Bytes;
                    jobs.Add(new TransferJob((upload ? "↑ " : "↓ ") + name, size, async (ct, progress) =>
                    {
                        Action checkLocal = () => {
                            ValidateLocal(pair.Computer, pc);
                            if (LocalStamp(pc) != l) throw new IOException(Localization.Text("Размер файла изменился.") + " " + name);
                        };
                        checkLocal();
                        if (upload)
                        {
                            var item = new LocalTransferItem(pc, "") { SyncTarget = phoneDigest ?? "", SourceDigest = pcDigest };
                            await transfer.Push(item, android.Substring(0, android.LastIndexOf('/')), ct, progress);
                            known[name] = item.SourceDigest;
                        }
                        else
                        {
                            if (await transfer.Revision(android, ct) != r) throw new IOException(Localization.Text("Размер файла изменился."));
                            string original = phoneDigest ?? await transfer.RemoteDigest(android, ct);
                            await transfer.PullWithHistory(android, pc, ct, l != "", progress, null, size, checkLocal, pcDigest, original);
                            known[name] = original;
                        }
                    }));
                }
                Queue = new TransferQueue(jobs) { Flow = transfer.Flow, Progress = p => Progress = p };
                try { await Queue.Run(token, null, s => Report(device, s)); }
                finally { Save(pair.Id, known); }
                result = Localization.Text("Скопировано файлов: ") + jobs.Count;
                if (links > 0) result += Localization.Text(" · Пропущено ссылок: ") + links;
                if (skipped > links) result += Localization.Text(" · Пропущено недоступных элементов: ") + (skipped - links);
                if (conflicts.Count != 0) result += Localization.Text(" · Конфликты имён или версий: ") + conflicts.Count + "\n" + string.Join(", ", conflicts.Take(5));
            }
            catch (OperationCanceledException) { result = Localization.Text("Передача отменена."); }
            catch (Exception error) { result = error.Message; }
            finally
            {
                transfer.Flow = previous;
                Queue = null;
                Current = null;
                active.Dispose();
                active = null;
            }
            Report(device, pair.Phone + " · " + result);
        }
    }
}
