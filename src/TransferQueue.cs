using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;

namespace Karina
{
    internal sealed class LocalTransferItem
    {
        internal readonly string Id;
        public string FullName { get; private set; }
        public string Name { get { return IsDirectory ? RelativeFolder + "/" :
            (RelativeFolder.Length == 0 ? "" : RelativeFolder + "/") + Path.GetFileName(FullName); } }
        internal string RelativeFolder { get; private set; }
        internal bool IsDirectory { get; private set; }
        internal long? Bytes { get; private set; }
        internal string TargetDevice, TargetFolder, TargetPath;
        internal bool CommitAttempted;
        internal string SyncTarget, SourceDigest;

        internal LocalTransferItem(string path, string relativeFolder, bool isDirectory = false, string operationId = null)
        {
            Guid id;
            Id = Guid.TryParseExact(operationId, "N", out id) ? id.ToString("N") : Guid.NewGuid().ToString("N");
            FullName = Path.GetFullPath(path);
            RelativeFolder = relativeFolder;
            IsDirectory = isDirectory;
            Bytes = isDirectory ? 0 : Size(FullName);
        }

        static long? Size(string path)
        {
            try { return new FileInfo(path).Length; }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        internal static List<LocalTransferItem> Expand(IEnumerable<string> paths, CancellationToken token, out int skipped, bool preserveFolderNames = false, Action<string> skippedLink = null)
        {
            var items = new List<LocalTransferItem>();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var rootNames = preserveFolderNames ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : null;
            skipped = 0;
            foreach (string path in paths.OrderBy(path => path.Length))
                AddPath(path, "", items, visited, token, ref skipped, rootNames, skippedLink);
            return items;
        }

        static void AddPath(string path, string parent, List<LocalTransferItem> items, HashSet<string> visited,
            CancellationToken token, ref int skipped, HashSet<string> rootNames, Action<string> skippedLink)
        {
            token.ThrowIfCancellationRequested();
            string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
            if (full.Length == 0 || full.EndsWith(":", StringComparison.Ordinal)) { skipped++; return; }
            if (!visited.Add(full)) return;
            try
            {
                var attributes = File.GetAttributes(full);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    if (skippedLink != null) skippedLink(full);
                    skipped++;
                    return;
                }
                if ((attributes & FileAttributes.Directory) == 0)
                {
                    items.Add(new LocalTransferItem(full, parent));
                    return;
                }
                string original = Path.GetFileName(full);
                string name = rootNames == null ? FileTransfer.SafeName(original) : original;
                if (parent.Length == 0 && rootNames != null)
                    for (int suffix = 2; !rootNames.Add(name); suffix++) name = original + " (" + suffix + ")";
                string folder = parent.Length == 0 ? name : parent + "/" + name;
                items.Add(new LocalTransferItem(full, folder, true));
                foreach (string child in Directory.EnumerateFileSystemEntries(full))
                    AddPath(child, folder, items, visited, token, ref skipped, rootNames, skippedLink);
            }
            catch (IOException) { skipped++; }
            catch (UnauthorizedAccessException) { skipped++; }
        }
    }

    internal sealed class TransferJob : INotifyPropertyChanged
    {
        public string Name { get; private set; }
        public string State { get; private set; }
        internal long? Bytes;
        internal readonly Func<CancellationToken, Action<long, long>, Task> Copy;
        public event PropertyChangedEventHandler PropertyChanged;

        internal TransferJob(string name, long? bytes, Func<CancellationToken, Action<long, long>, Task> copy)
        {
            Name = name;
            Bytes = bytes;
            Copy = copy;
            State = Localization.Text("Ожидает");
        }

        internal void SetState(string value)
        {
            State = value;
            var changed = PropertyChanged;
            if (changed != null) changed(this, new PropertyChangedEventArgs("State"));
        }
    }

    internal sealed class TransferQueue
    {
        readonly System.Collections.ObjectModel.ObservableCollection<TransferJob> jobs;
        long completedBytes, plannedBytes;
        int unknown;
        internal TransferFlow Flow;
        internal Action<double> Progress;
        internal int Completed { get; private set; }
        internal int Count { get { return jobs.Count; } }
        internal bool HasRemaining { get { return Completed < Count; } }
        internal string CurrentName { get { return HasRemaining ? jobs[Completed].Name : ""; } }
        internal string Summary { get { return Completed + Localization.Text(" из ") + Count; } }
        internal IEnumerable<TransferJob> Items { get { return jobs; } }

        internal TransferQueue(IEnumerable<TransferJob> jobs)
        {
            this.jobs = new System.Collections.ObjectModel.ObservableCollection<TransferJob>(jobs);
            plannedBytes = this.jobs.Sum(job => job.Bytes.GetValueOrDefault());
            unknown = this.jobs.Count(job => !job.Bytes.HasValue);
        }

        internal void Prioritize(TransferJob job)
        {
            int index = jobs.IndexOf(job);
            if (index > Completed + 1) jobs.Move(index, Completed + 1);
        }

        internal async Task Run(CancellationToken token, ProgressBar bar, Action<string> status)
        {
            while (HasRemaining)
            {
                if (Flow != null) await Flow.Wait(token);
                token.ThrowIfCancellationRequested();
                var job = jobs[Completed];
                var time = Stopwatch.StartNew();
                job.SetState(Localization.Text("Передаётся"));
                Report(bar, status, job.Name, 0, 0);
                try
                {
                    await job.Copy(token, (bytes, total) =>
                    {
                        if (!HasRemaining || jobs[Completed] != job) return;
                        if (!job.Bytes.HasValue) unknown--;
                        plannedBytes += total - job.Bytes.GetValueOrDefault();
                        job.Bytes = total;
                        Report(bar, status, job.Name, Math.Min(bytes, total), bytes / Math.Max(0.25, time.Elapsed.TotalSeconds));
                        job.SetState(total > 0 ? (int)(100.0 * bytes / total) + "% · " + FormatBytes(bytes) + " / " + FormatBytes(total) : Localization.Text("Передаётся"));
                    });
                }
                catch (OperationCanceledException) { job.SetState(Localization.Text("Отменено")); throw; }
                catch (Exception) { job.SetState(Localization.Text("Ошибка")); throw; }
                job.SetState(Localization.Text("Готово"));
                completedBytes += job.Bytes.GetValueOrDefault();
                Completed++;
            }
            if (bar != null) { bar.IsIndeterminate = false; bar.Value = bar.Maximum; }
            if (Progress != null) Progress(1);
        }

        void Report(ProgressBar bar, Action<string> status, string name, long bytes, double speed)
        {
            long overall = completedBytes + bytes;
            long? total = unknown == 0 ? (long?)plannedBytes : null;
            bool countAvailable = total.HasValue && total.Value > 0;
            if (Progress != null) Progress(countAvailable ? (double)overall / total.Value : 0);
            if (bar != null) bar.IsIndeterminate = !countAvailable;
            if (bar != null && countAvailable)
            {
                bar.Maximum = total.Value;
                bar.Value = overall;
            }
            string text = Localization.Text("Готово ") + Summary + " · " + name + "\n" + FormatBytes(overall);
            if (countAvailable) text += " / " + FormatBytes(total.Value);
            if (speed > 0)
            {
                text += " · " + FormatBytes((long)speed) + Localization.Text("/с");
                if (countAvailable && total.Value > overall)
                {
                    double seconds = Math.Min(TimeSpan.MaxValue.TotalSeconds / 2, (total.Value - overall) / speed);
                    var eta = TimeSpan.FromSeconds(seconds);
                    text += " · ≈ " + (eta.TotalHours >= 1 ? (int)eta.TotalHours + Localization.Text(" ч ") + eta.Minutes + Localization.Text(" мин") :
                        eta.TotalMinutes >= 1 ? (int)eta.TotalMinutes + Localization.Text(" мин ") + eta.Seconds + Localization.Text(" с") : Math.Max(1, eta.Seconds) + Localization.Text(" с"));
                }
            }
            status(text);
        }

        internal static string FormatBytes(long bytes)
        {
            if (bytes < 1024) return bytes + Localization.Text(" Б");
            if (bytes < 1024L * 1024) return (bytes / 1024.0).ToString("0.#") + Localization.Text(" КБ");
            if (bytes < 1024L * 1024 * 1024) return (bytes / (1024.0 * 1024)).ToString("0.##") + Localization.Text(" МБ");
            return (bytes / (1024.0 * 1024 * 1024)).ToString("0.##") + Localization.Text(" ГБ");
        }
    }
}
