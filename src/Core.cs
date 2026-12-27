using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Karina
{
    public sealed class Device
    {
        public string Serial { get; set; }
        internal string TransportId;
        public string State { get; set; }
        public string Model { get; set; }
        public bool Wireless { get; set; }
        public bool Ready { get { return State == "device"; } }
        public string Label { get { return Model + "  ·  " + (Wireless ? "Wi-Fi" : "USB") + (Ready ? "" : "  ·  " + (State == "unauthorized" ? Localization.Text("разрешите доступ") : State == "offline" ? Localization.Text("не в сети") : State)); } }
        internal bool SameConnection(Device other) { return other != null && Serial == other.Serial && Wireless == other.Wireless && TransportId == other.TransportId; }
    }

    internal sealed class VideoEncoder
    {
        // Only offer formats supported by both the mirror and its MP4 recorder.
        static readonly Dictionary<string, string> CodecLabels = new Dictionary<string, string>
        {
            { "h264", "H.264" }, { "h265", "H.265" }, { "av1", "AV1" }, { "vp9", "VP9" }
        };
        static readonly Regex ListedEncoder = new Regex(
            @"^[ \t]*--video-codec=([a-z0-9]+)[ \t]+--video-encoder=([A-Za-z0-9._-]{1,128})[ \t]*(?:\((hw|sw|hybrid)\)(?=\s|$)|(?=\r?$))",
            RegexOptions.Multiline | RegexOptions.CultureInvariant);
        static readonly Regex EncoderName = new Regex(@"\A[A-Za-z0-9._-]{1,128}\z", RegexOptions.CultureInvariant);

        internal readonly string Codec, Name;
        internal string CodecLabel { get { return CodecLabels[Codec]; } }
        internal string Label { get { return CodecLabel + " · " + Name; } }

        VideoEncoder(string codec, string name) { Codec = codec; Name = name; }

        internal static bool ValidCodec(string codec) { return codec != null && CodecLabels.ContainsKey(codec); }
        internal static bool ValidName(string name) { return name != null && EncoderName.IsMatch(name); }

        internal static VideoEncoder FromSettings(Dictionary<string, object> values)
        {
            object codec, name;
            return values.TryGetValue("VideoCodec", out codec) && ValidCodec(codec as string) &&
                values.TryGetValue("VideoEncoder", out name) && ValidName(name as string)
                ? new VideoEncoder((string)codec, (string)name) : null;
        }

        internal bool Matches(VideoEncoder other) { return other != null && Codec == other.Codec && Name == other.Name; }

        internal static VideoEncoder[] ParseAvailable(string output, out bool unclassified)
        {
            var matches = ListedEncoder.Matches(output).Cast<Match>().ToArray();
            // Before Android 10 scrcpy cannot report hardware acceleration.
            unclassified = matches.Length > 0 && !matches.Any(m => m.Groups[3].Success);
            string kind = unclassified ? "" : "hw";
            return matches.Where(m => m.Groups[3].Value == kind && ValidCodec(m.Groups[1].Value))
                .Select(match => new { Codec = match.Groups[1].Value, Name = match.Groups[2].Value })
                .Distinct()
                .Select(encoder => new VideoEncoder(encoder.Codec, encoder.Name))
                .ToArray();
        }
    }

    public static class Protocol
    {
        public const int NativeQuality = 6;
        static readonly int[] MaxEdges = { 720, 1280, 1920, 2048, 2560, 3840, 0 };
        static readonly int[] BaseMbps = { 4, 8, 16, 20, 24, 40, 32 };
        internal static int TargetMbps(int quality, int fps, bool wireless, bool boost)
        {
            int baseline = BaseMbps[quality];
            if (!boost || fps <= 60) return baseline;
            // Share the extra bits across frames. Cap the increase at 120 FPS
            // and leave more headroom on wireless links.
            int divisor = wireless ? 240 : 120;
            int extra = (baseline * (Math.Min(fps, 120) - 60) + divisor / 2) / divisor;
            return Math.Min(wireless ? 40 : 48, baseline + extra);
        }
        internal static int MaxEdge(int quality) { return MaxEdges[quality]; }
        public static List<Device> ParseDevices(string output)
        {
            var result = new List<Device>();
            foreach (string line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = Regex.Split(line.Trim(), @"\s+");
                if (parts.Length < 2 || line.StartsWith("List ") || line.StartsWith("*")) continue;
                if (parts[1] != "device" && parts[1] != "offline" && parts[1] != "unauthorized" && parts[1] != "no") continue;
                var model = parts.FirstOrDefault(p => p.StartsWith("model:"));
                result.Add(new Device { Serial = parts[0], State = parts[1], TransportId = parts.FirstOrDefault(p => p.StartsWith("transport_id:")),
                    Model = model == null ? parts[0] : model.Substring(6).Replace('_', ' '), Wireless = parts[0].Contains(":") || parts[0].Contains("._adb") });
            }
            return result;
        }

        public static string Endpoint(string value)
        {
            value = value.Trim();
            var match = Regex.Match(value, @"^(\d{1,3}(?:\.\d{1,3}){3}|\[[0-9a-fA-F:.%]+\]):(\d{1,5})$");
            IPAddress ip; int port;
            if (!match.Success || !IPAddress.TryParse(match.Groups[1].Value.Trim('[', ']'), out ip) || !int.TryParse(match.Groups[2].Value, out port) || port < 1 || port > 65535)
                throw new ArgumentException(Localization.Text("Введите IP:порт телефона, например 192.168.1.20:37123 или [2001:db8::1]:37123."));
            return (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? "[" + ip + "]" : ip.ToString()) + ":" + port;
        }

        public static string PairingCode(string value)
        {
            if (!Regex.IsMatch(value, @"^\d{6}$", RegexOptions.ECMAScript)) throw new ArgumentException(Localization.Text("Введите шестизначный код с экрана телефона."));
            return value;
        }

        // Windows CommandLineToArgvW quoting: never route device input through a shell.
        public static string Quote(string value)
        {
            var result = new StringBuilder("\""); int slashes = 0;
            foreach (char c in value)
            {
                if (c == '\\') { slashes++; continue; }
                if (c == '"') result.Append('\\', slashes * 2 + 1);
                else result.Append('\\', slashes);
                result.Append(c); slashes = 0;
            }
            return result.Append('\\', slashes * 2).Append('"').ToString();
        }

        public static string Arguments(IEnumerable<string> args) { return string.Join(" ", args.Select(Quote)); }

        public static string FilePushNotice(string line)
        {
            if (line != null && line.Contains(" successfully pushed to /sdcard/Download/"))
                return Localization.Text("Перетащенный файл сохранён на телефоне в папке Download (Загрузки). Откройте «Файлы» на телефоне и выберите его. Это отправка файла, а не вставка в сообщение.");
            if (line != null && line.Contains("Failed to push "))
                return Localization.Text("Не удалось отправить перетащенный файл. Откройте «Фото и буфер обмена» в меню Karina и повторите передачу: там будет показана причина ошибки.");
            return null;
        }

        public static string[] MirrorArguments(string serial, int quality, int fps, bool audio, bool control, bool alwaysOnTop = false, bool clipboardSync = true, bool physicalKeyboard = true, bool screenOff = false, bool wireless = false, string videoCodec = "h264", string videoEncoder = null, bool highFpsBitrate = true, int manualMbps = 0, int decoderMode = 0, bool lowLatency = false)
        {
            if (quality < 0 || quality >= MaxEdges.Length || !new[] { 0, 30, 60, 90, 120, 144, 165, 180, 240 }.Contains(fps)) throw new ArgumentException(Localization.Text("Некорректные параметры трансляции."));
            if (!VideoEncoder.ValidCodec(videoCodec) || videoEncoder != null && !VideoEncoder.ValidName(videoEncoder))
                throw new ArgumentException(Localization.Text("Некорректные параметры трансляции."));
            if (manualMbps < 0 || manualMbps > 100 || decoderMode < 0 || decoderMode > 2)
                throw new ArgumentException(Localization.Text("Некорректные параметры трансляции."));
            int rate = manualMbps == 0 ? TargetMbps(quality, fps, wireless, highFpsBitrate) : manualMbps;
            var result = new List<string> { "--serial=" + serial, "--window-title=Karina — Android", "--print-fps", "--video-codec=" + videoCodec, "--video-bit-rate=" + rate + "M" };
            if (decoderMode != 0) result.Add(decoderMode == 1 ? "--hwdec=d3d11va" : "--hwdec=disabled");
            if (videoEncoder != null)
            {
                result.Add("--video-encoder=" + videoEncoder);
                result.Add("--no-downsize-on-error");
            }
            if (fps != 0) result.Add("--max-fps=" + fps);
            if (MaxEdges[quality] != 0) result.Add("--max-size=" + MaxEdges[quality]);
            if (!audio) result.Add("--no-audio");
            else if (lowLatency)
            {
                result.Add(wireless ? "--audio-buffer=50" : "--audio-buffer=25");
                result.Add("--audio-output-buffer=3");
            }
            else if (wireless) result.Add("--audio-buffer=120");
            if (!control) result.Add("--no-control");
            else result.Add(physicalKeyboard ? "--keyboard=uhid" : "--keyboard=sdk");
            if (screenOff && control) result.Add("--turn-screen-off");
            if (alwaysOnTop) result.Add("--always-on-top");
            if (!clipboardSync || !control) result.Add("--no-clipboard-autosync");
            return result.ToArray();
        }
    }

    public sealed class CommandResult
    {
        public int ExitCode;
        public string Output;
        public string Error;
        public string Combined { get { return (Output + "\n" + Error).Trim(); } }
    }

    public static class Commands
    {
        internal static async Task<List<Device>> ListDevices(string adb, CancellationToken cancellation)
        {
            var result = await RunCancellable(adb, 10000, cancellation, "devices", "-l");
            if (result.ExitCode != 0) throw new IOException(Localization.Text("Не удалось получить список устройств.\n") + result.Combined);
            return Protocol.ParseDevices(result.Output);
        }

        public static ProcessStartInfo StartInfo(string exe, IEnumerable<string> args)
        {
            return new ProcessStartInfo(exe, Protocol.Arguments(args)) { WorkingDirectory = Path.GetDirectoryName(exe), UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        }

        public static async Task<CommandResult> Run(string exe, int timeout, params string[] args)
        {
            return await RunCancellable(exe, timeout, CancellationToken.None, args);
        }

        public static Task<CommandResult> RunCancellable(string exe, int timeout, CancellationToken cancellation, params string[] args)
        {
            return RunCancellable(StartInfo(exe, args), timeout, cancellation);
        }

        internal static async Task<CommandResult> RunCancellable(ProcessStartInfo startInfo, int timeout, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            using (var process = new Process { StartInfo = startInfo })
            {
                process.Start();
                using (cancellation.Register(() => { try { if (!process.HasExited) process.Kill(); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { } }))
                {
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                bool exited = await Task.Run(() => process.WaitForExit(timeout));
                cancellation.ThrowIfCancellationRequested();
                if (!exited)
                {
                    try { process.Kill(); } catch (InvalidOperationException) { }
                    throw new TimeoutException(Localization.Text("Телефон не ответил вовремя. Проверьте подключение и повторите попытку."));
                }
                return new CommandResult { ExitCode = process.ExitCode, Output = await stdout, Error = await stderr };
                }
            }
        }
    }
}
