using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace Karina
{
    internal sealed class TransferHistoryEntry
    {
        public DateTime TimeUtc { get; set; }
        public string DeviceId { get; set; }
        public string DeviceIdentity { get; set; }
        public string DeviceName { get; set; }
        public bool Wireless { get; set; }
        public string LocalPath { get; set; }
        public string RemotePath { get; set; }
        public string Destination { get; set; }
        public string RelativeFolder { get; set; }
        public bool ToPhone { get; set; }
        public bool IsDirectory { get; set; }
        public string State { get; set; }
        public string OperationId { get; set; }
        public string UploadTargetFolder { get; set; }
        public string UploadTargetPath { get; set; }
        public string UploadDigest { get; set; }
        public bool UploadCommitAttempted { get; set; }

        [ScriptIgnore] public string Name { get { return Path.GetFileName(LocalPath); } }
        [ScriptIgnore] public string When { get { return TimeUtc.ToLocalTime().ToString("g"); } }
        [ScriptIgnore] public string Direction { get { return Localization.Text(ToPhone ? "На телефон" : "На ПК"); } }
        [ScriptIgnore]
        public string Status
        {
            get
            {
                if (State == "failed") return Localization.Text("Ошибка");
                if (State == "canceled") return Localization.Text("Отменено");
                return Localization.Text(ToPhone ? "Отправлено" : "Сохранено");
            }
        }
        [ScriptIgnore] public string Location { get { return ToPhone ? RemotePath ?? TransferFolderDialog.Describe(Destination) : LocalPath; } }
        internal bool CanRetry
        {
            get
            {
                if (State != "failed" && State != "canceled") return false;
                if (string.IsNullOrEmpty(DeviceId) || string.IsNullOrEmpty(LocalPath) ||
                    Wireless && string.IsNullOrEmpty(DeviceIdentity)) return false;
                return ToPhone ? (IsDirectory ? Directory.Exists(LocalPath) : File.Exists(LocalPath)) : !string.IsNullOrEmpty(RemotePath);
            }
        }
    }

    internal sealed class TransferHistory
    {
        const int VisibleEntries = 500;
        const int CompactAfterBytes = 2 * 1024 * 1024;
        readonly string path;

        internal static TransferHistory ForCurrentUser()
        {
            return new TransferHistory(Path.Combine(Path.GetDirectoryName(StreamSettings.UserPath), "transfer-history.jsonl"));
        }

        internal string PendingShares { get { return Path.Combine(Path.GetDirectoryName(path), "PendingShares"); } }

        internal TransferHistory(string path) { this.path = path; }

        void Locked(Action action)
        {
            using (var mutex = new Mutex(false, @"Local\Karina.TransferHistory"))
            {
                try
                {
                    if (!mutex.WaitOne(TimeSpan.FromSeconds(2))) throw new IOException(Localization.Text("История передач занята. Попробуйте ещё раз."));
                }
                catch (AbandonedMutexException) { }
                try { action(); }
                finally { mutex.ReleaseMutex(); }
            }
        }

        internal void Add(TransferHistoryEntry entry)
        {
            entry.TimeUtc = DateTime.UtcNow;
            if (entry.OperationId == null) entry.OperationId = Guid.NewGuid().ToString("N");
            try
            {
                Locked(() =>
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    var json = new JavaScriptSerializer();
                    // A leading newline also isolates a torn last record after an interrupted write.
                    File.AppendAllText(path, "\n" + json.Serialize(entry), Encoding.UTF8);
                    if (new FileInfo(path).Length <= CompactAfterBytes) return;
                    string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        File.WriteAllLines(temporary, ReadEntries().Reverse().Select(item => json.Serialize(item)), Encoding.UTF8);
                        File.Replace(temporary, path, null);
                    }
                    finally { File.Delete(temporary); }
                });
            }
            catch (Exception error) { Trace.WriteLine(error); }
        }

        internal TransferHistoryEntry[] Load()
        {
            TransferHistoryEntry[] result = null;
            Locked(() => result = ReadEntries());
            return result;
        }

        TransferHistoryEntry[] ReadEntries()
        {
            if (!File.Exists(path)) return new TransferHistoryEntry[0];
            var json = new JavaScriptSerializer();
            var entries = new Queue<TransferHistoryEntry>();
            foreach (var line in File.ReadLines(path))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                TransferHistoryEntry entry;
                try { entry = json.Deserialize<TransferHistoryEntry>(line); }
                catch (ArgumentException) { continue; }
                catch (InvalidOperationException) { continue; }
                if (entry == null || string.IsNullOrEmpty(entry.LocalPath)) continue;
                if (entries.Count == VisibleEntries) entries.Dequeue();
                entries.Enqueue(entry);
            }
            return entries.Reverse().GroupBy(entry => entry.OperationId ?? entry.TimeUtc.Ticks.ToString()).Select(group => group.First()).ToArray();
        }
    }
}
