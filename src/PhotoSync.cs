using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Karina
{
    // One opt-in and one durable list per phone, independent of the current ADB port.
    internal sealed class PhotoSync : IDisposable
    {
        const string Camera = "/sdcard/DCIM/Camera";
        readonly string state, pictures;
        readonly HashSet<string> enabled = new HashSet<string>();
        readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        readonly TransferHistory history;
        CancellationTokenSource active;
        string current;
        bool busy;
        internal Action<string,string> Status;
        internal TransferBandwidth Bandwidth;
        internal bool Busy { get { return busy; } }
        internal bool Any { get { return enabled.Count > 0; } }

        internal PhotoSync(string state, string pictures, TransferHistory history)
        {
            this.state = state; this.pictures = pictures; this.history = history;
            if (Directory.Exists(state))
                foreach (string file in Directory.GetFiles(state, "*.sync"))
                    enabled.Add(Path.GetFileNameWithoutExtension(file));
        }

        static string Hash(string value)
        {
            using (var hash = SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-", "");
        }
        internal string Folder(string identity) { return Path.Combine(pictures, "Camera-" + Hash(identity).Substring(0, 10)); }
        internal bool Enabled(string identity) { return identity != null && enabled.Contains(Hash(identity)); }
        string Manifest(string identity) { return Path.Combine(state, Hash(identity) + ".sync"); }

        static Dictionary<string,RemoteEntry> Photos(List<RemoteEntry> list)
        {
            var photos = new Dictionary<string,RemoteEntry>();
            foreach (var item in list)
            {
                if (item.IsDirectory || item.Name.StartsWith(".") || !FileTransfer.IsImage(item.Name) || item.Bytes == 0) continue;
                string revision = item.Path + "\n" + item.Bytes + "\n" + (item.Modified.HasValue ? item.Modified.Value.Ticks.ToString() : "");
                photos[Hash(revision)] = item;
            }
            return photos;
        }

        Task<Dictionary<string,RemoteEntry>> Snapshot(FileTransfer transfer, CancellationToken token)
        {
            return Task.Run(async () => Photos(await transfer.List(Camera, token, true)), token);
        }

        internal async Task Enable(string adb, Device phone, string identity)
        {
            if (Enabled(identity) || busy) return;
            busy = true;
            try
            {
                var token = lifetime.Token;
                var transfer = new FileTransfer(adb, phone.Serial);
                if (await transfer.FolderKey(token) != identity || phone.Wireless && identity == phone.Serial)
                    throw new IOException(Localization.Text("Не удалось подтвердить устройство."));
                // Existing pictures form the baseline. Never import an entire library on opt-in.
                var initial = await Snapshot(transfer, token);
                token.ThrowIfCancellationRequested();
                Directory.CreateDirectory(state);
                string file = Manifest(identity);
                string temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllLines(temporary, initial.Keys);
                    File.Move(temporary, file);
                    enabled.Add(Hash(identity));
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            }
            finally { busy = false; }
        }

        internal void Disable(string identity)
        {
            if (!Enabled(identity)) return;
            if (identity == current && active != null) active.Cancel();
            File.Delete(Manifest(identity));
            enabled.Remove(Hash(identity));
        }

        internal async Task Poll(string adb)
        {
            if (!Any || busy || lifetime.IsCancellationRequested) return;
            busy = true;
            try
            {
                var token = lifetime.Token;
                var seen = new HashSet<string>();
                var phones = await Commands.ListDevices(adb, token);
                foreach (var phone in phones.Where(d => d.Ready).OrderBy(d => d.Wireless))
                {
                    var transfer = new FileTransfer(adb, phone, history);
                    if (Bandwidth != null) transfer.Flow = new TransferFlow(Bandwidth);
                    var id = await transfer.FolderKey(token);
                    if (phone.Wireless && id == phone.Serial || !Enabled(id) || !seen.Add(id)) continue;
                    current = id;
                    using (active = CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        try { await CopyNew(transfer, id, active.Token); }
                        catch (OperationCanceledException) { if (token.IsCancellationRequested) return; }
                        catch (Exception error) { Report(id, error.Message); }
                        finally { active = null; current = null; }
                    }
                }
            }
            finally { busy = false; }
        }

        void Report(string id, string message)
        {
            if (!lifetime.IsCancellationRequested && Status != null) Status(id, message);
        }

        async Task CopyNew(FileTransfer transfer, string id, CancellationToken token)
        {
            string file = Manifest(id);
            var known = await Task.Run(() => new HashSet<string>(File.ReadLines(file)), token);
            var recent = (await Snapshot(transfer, token)).Where(pair => !known.Contains(pair.Key)).ToList();
            if (recent.Count == 0) return;
            // Do not import a camera file while its size or timestamp is still changing.
            await Task.Delay(1500, token);
            var stable = await Snapshot(transfer, token);
            int copied = 0, failures = 0;
            string error = null;
            foreach (var pair in recent.Where(p => stable.ContainsKey(p.Key)).Take(50))
            {
                token.ThrowIfCancellationRequested();
                var item = pair.Value;
                try
                {
                    string target = FileTransfer.NewLocalPath(Folder(id), item.Name);
                    await transfer.PullWithHistory(item.Path, target, token, false, null, null, item.Bytes);
                }
                catch (IOException ex)
                {
                    error = ex.Message;
                    if (++failures >= 3) break;
                    continue;
                }
                token.ThrowIfCancellationRequested();
                File.AppendAllText(file, pair.Key + Environment.NewLine);
                copied++;
            }
            if (copied > 0) Report(id, Localization.Text("Скопировано новых фото: ") + copied);
            if (error != null) Report(id, error);
        }

        public void Dispose() { lifetime.Cancel(); lifetime.Dispose(); }
    }
}
