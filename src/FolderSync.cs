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

        internal FolderSync(string state)
        {
            this.state = state;
            pairs = Read<List<FolderPair>>("folders") ?? new List<FolderPair>();
            var limits = Read<int[]>("rate");
            if (limits != null && limits.Length == 2)
            {
                Bandwidth.Megabytes = Math.Max(0, Math.Min(1000, limits[0]));
                Bandwidth.Adaptive = limits[1] == 1;
            }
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
            return File.Exists(path) ? json.Deserialize<T>(File.ReadAllText(path)) : null;
        }

        void Save(string key, object data)
        {
            if (state == null) return;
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

        internal void Cancel() { if (active != null) active.Cancel(); }
        internal string Message(string device)
        {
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
                        if (pairs.Contains(pair)) await Run(pair, transfer, token);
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

        static Dictionary<string,string> LocalFiles(string root, CancellationToken token)
        {
            int skipped;
            var files = LocalTransferItem.Expand(Directory.EnumerateFileSystemEntries(root), token, out skipped, true);
            return files.Where(f => !f.IsDirectory && !(f.FullName.EndsWith(".part", StringComparison.OrdinalIgnoreCase) && f.Name.Contains(".karina-")))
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
                var known = Read<Dictionary<string,string>>(pair.Id) ?? new Dictionary<string,string>();
                var local = await Task.Run(() => LocalFiles(pair.Computer, token), token);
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
                    if (!upload && l != "")
                    {
                        if (!pair.Changes) continue;
                        bool tracked = known.TryGetValue(name, out baseline);
                        if (tracked && baseline == l + "|" + r) continue;
                        bool pcChanged = !tracked || !baseline.StartsWith(l + "|", StringComparison.Ordinal);
                        bool phoneChanged = !tracked || !baseline.EndsWith("|" + r, StringComparison.Ordinal);
                        upload = pcChanged;
                        if (pcChanged && phoneChanged || upload && pair.Direction == 0 || !upload && pair.Direction == 1)
                        {
                            if (entry.Bytes == new FileInfo(pc).Length && await transfer.SameContent(android, pc, token))
                                known[name] = l + "|" + r;
                            else conflicts.Add(name);
                            continue;
                        }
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
                            var item = new LocalTransferItem(pc, "") { SyncTarget = r };
                            await transfer.Push(item, android.Substring(0, android.LastIndexOf('/')), ct, progress);
                            known[name] = l + "|" + await transfer.Revision(android, ct);
                        }
                        else
                        {
                            if (await transfer.Revision(android, ct) != r) throw new IOException(Localization.Text("Размер файла изменился."));
                            await transfer.PullWithHistory(android, pc, ct, l != "", progress, null, size, checkLocal);
                            known[name] = LocalStamp(pc) + "|" + r;
                        }
                    }));
                }
                Queue = new TransferQueue(jobs) { Flow = transfer.Flow, Progress = p => Progress = p };
                try { await Queue.Run(token, null, s => Report(device, s)); }
                finally { Save(pair.Id, known); }
                result = Localization.Text("Скопировано файлов: ") + jobs.Count;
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
