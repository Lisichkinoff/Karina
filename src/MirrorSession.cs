using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Karina
{
    internal sealed class MirrorSession : IDisposable
    {
        internal readonly Device Device;
        internal readonly string Identity;
        internal readonly Process Process;
        internal readonly Dictionary<string, object> Settings;
        internal readonly int FpsLimit;
        internal readonly bool ExplicitEncoder;
        internal MirrorToolbar Toolbar;
        internal IntPtr Handle;
        internal System.Drawing.Rectangle LastBounds;
        internal string RateStatus;
        internal bool? LayoutMatched;
        internal int RequestedRate;
        internal DateTime RateDeadline;
        internal MirrorRecording Recording;
        internal int? ActualFps;
        internal StreamStats Stats;
        internal PictureControls Picture;
        internal bool Started, StopRequested, Pinned, EncoderStartupFailed;
        internal bool AudioEnabled;
        internal int? RequestedAudioMode;
        internal DateTime AudioDeadline;
        internal bool ReturningToUsb;
        internal Stopwatch Startup;
        internal long WindowMs = -1, FirstFrameMs = -1;
        internal readonly System.Threading.Tasks.TaskCompletionSource<bool> FirstFrame = new System.Threading.Tasks.TaskCompletionSource<bool>();
        internal Stopwatch SearchTime;
        internal bool RecordingInterrupted;
        internal int ShortRetries;
        internal System.Threading.CancellationTokenSource Reconnect;

        public string Name { get { return Device.Label + " · " + Device.Serial; } }

        internal MirrorSession(Device device, string identity, Process process, Dictionary<string, object> settings, int fpsLimit, bool explicitEncoder)
        {
            Device = device;
            Identity = identity;
            Process = process;
            Settings = settings;
            FpsLimit = fpsLimit;
            ExplicitEncoder = explicitEncoder;
            Pinned = (bool)settings["AlwaysOnTop"];
        }

        public void Dispose()
        {
            if (Toolbar != null) { Toolbar.Dispose(); Toolbar = null; }
            if (Recording != null) { Recording.Dispose(); Recording = null; }
            if (Picture != null) { Picture.Dispose(); Picture = null; }
            Process.Dispose();
        }
    }
}
