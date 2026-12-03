using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

namespace Morror
{
    internal sealed class MirrorRecording : IDisposable
    {
        internal enum State { Unavailable, Idle, Starting, Waiting, Recording, Finishing }

        readonly EventWaitHandle toggle;
        readonly Stopwatch elapsed = new Stopwatch();
        readonly string filePrefix;
        bool paused;
        bool privacyPending;
        internal State Status { get; private set; }
        internal string LastPath { get; private set; }
        internal bool IsBusy { get { return Status == State.Starting || Status == State.Waiting || Status == State.Recording || Status == State.Finishing; } }
        internal TimeSpan Elapsed { get { return elapsed.Elapsed; } }
        internal bool PrivacyActive { get { return paused || privacyPending; } }
        internal bool CanTogglePrivacy { get { return Status != State.Unavailable && !privacyPending; } }

        internal static string Folder
        {
            get
            {
                string videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
                if (string.IsNullOrEmpty(videos))
                    videos = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Videos");
                return Path.Combine(videos, "Karina");
            }
        }

        internal MirrorRecording(ProcessStartInfo process)
        {
            string id = Guid.NewGuid().ToString("N");
            string eventName = @"Local\Karina.Record." + id;
            filePrefix = Path.Combine(Folder, "Karina-" + DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture) + "-" + id.Substring(0, 8));
            toggle = new EventWaitHandle(false, EventResetMode.AutoReset, eventName);
            process.EnvironmentVariables["KARINA_RECORD_EVENT"] = eventName;
            process.EnvironmentVariables["KARINA_RECORD_PREFIX"] = filePrefix;
        }

        internal static void OpenFolder()
        {
            Directory.CreateDirectory(Folder);
            using (Process.Start(new ProcessStartInfo(Folder) { UseShellExecute = true })) { }
        }

        internal void Toggle()
        {
            if (Status == State.Unavailable || Status == State.Starting || Status == State.Finishing) return;
            bool starting = Status == State.Idle;
            if (starting && PrivacyActive) return;
            if (starting) Directory.CreateDirectory(Folder);
            toggle.Set();
            Status = starting ? State.Starting : State.Finishing;
        }

        internal void TogglePrivacy(IntPtr window)
        {
            if (!CanTogglePrivacy) return;
            if (!MirrorWindow.SetPrivacy(window, !paused))
                throw new IOException(Localization.Text("Не удалось переключить паузу трансляции."));
            privacyPending = true;
        }

        internal bool HandleOutput(string line, out string feedback)
        {
            feedback = null;
            const string info = "INFO: KARINA_REC ";
            const string error = "ERROR: KARINA_REC ";
            string response;
            if (line.StartsWith(info, StringComparison.Ordinal)) response = line.Substring(info.Length);
            else if (line.StartsWith(error, StringComparison.Ordinal)) response = line.Substring(error.Length);
            else return false;

            if (response == "ready") Status = State.Idle;
            else if (response == "paused" || response == "resumed")
            {
                paused = response == "paused";
                privacyPending = false;
                if (paused) elapsed.Stop();
                else if (Status == State.Recording) elapsed.Start();
            }
            else if (response == "waiting") Status = State.Waiting;
            else if (response == "started")
            {
                if (Status != State.Finishing) Status = State.Recording;
                elapsed.Restart();
                if (paused) elapsed.Stop();
            }
            else
            {
                elapsed.Reset();
                Status = State.Idle;
                if (response.StartsWith("saved ", StringComparison.Ordinal))
                {
                    string path = response.Substring(6);
                    if (path.StartsWith(filePrefix + "-", StringComparison.OrdinalIgnoreCase) && File.Exists(path))
                    {
                        LastPath = path;
                        feedback = Localization.Text("Запись MP4 сохранена.");
                    }
                }
                else if (response == "error") feedback = Localization.Text("Не удалось сохранить запись MP4. Подробности в журнале.");
            }
            return true;
        }

        internal string FindLastSaved()
        {
            string directory = Path.GetDirectoryName(filePrefix);
            if (!IsBusy || !Directory.Exists(directory)) return LastPath;
            string prefix = Path.GetFileName(filePrefix) + "-";
            try
            {
                return Directory.GetFiles(directory, prefix + "*.mp4")
                    .OrderByDescending(path => Path.GetFileNameWithoutExtension(path).Length)
                    .ThenByDescending(path => path, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault() ?? LastPath;
            }
            catch (IOException) { return LastPath; }
            catch (UnauthorizedAccessException) { return LastPath; }
        }

        public void Dispose() { toggle.Dispose(); }
    }
}
