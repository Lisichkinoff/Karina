// Test fixture only. It never connects to Android or starts an ADB server.
using System;
using System.IO;
using System.Reflection;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;

class FakeDevice
{
    static string Storage { get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Storage"); } }
    static string Local(string remote)
    {
        const string managedInbox = "/storage/emulated/10/Android/media/ru.morror.monitor/KarinaInbox";
        if (remote == managedInbox || remote.StartsWith(managedInbox + "/", StringComparison.Ordinal))
            remote = "/sdcard" + remote.Substring("/storage/emulated/10".Length);
        string root = Path.GetFullPath(Storage) + Path.DirectorySeparatorChar;
        if (remote != "/sdcard" && !remote.StartsWith("/sdcard/", StringComparison.Ordinal)) throw new ArgumentException("Not a shared test path");
        string path = Path.GetFullPath(Path.Combine(Storage, remote.Length > 7 ? remote.Substring(8).Replace('/', Path.DirectorySeparatorChar) : ""));
        if (path != root.TrimEnd(Path.DirectorySeparatorChar) && !path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Escaped fixture storage");
        return path;
    }
    static string LastShellArgument(string command)
    {
        int quote = command.IndexOf('\'');
        return command.Substring(quote + 1, command.Length - quote - 2).Replace("'\\''", "'");
    }

    static void CopySlow(string source, string destination)
    {
        using (var input = File.OpenRead(source))
        using (var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
        {
            byte[] buffer = new byte[256 * 1024];
            int bytes;
            while ((bytes = input.Read(buffer, 0, buffer.Length)) != 0)
            {
                output.Write(buffer, 0, bytes);
                output.Flush();
                Thread.Sleep(350);
            }
        }
    }

    static int ShareCommand(string[] args)
    {
        string inbox = Path.Combine(Storage, "share-inbox");
        string item = Path.Combine(inbox, "item.txt");
        if (args.Contains("get-current-user")) { Console.WriteLine("10"); return 0; }
        int user = Array.IndexOf(args, "--user");
        if (user < 0 || args[user + 1] != "10") return 1;
        if (args.Contains("prepare-inbox"))
        {
            Console.WriteLine("Result: Bundle[{path=/storage/emulated/10/Android/media/ru.morror.monitor/KarinaInbox}]");
            return 0;
        }
        if (args.Contains("next"))
        {
            Console.WriteLine("Result: Bundle[{item=" + (File.Exists(item) ? File.ReadAllText(item) : "empty") + "}]");
            return 0;
        }
        if (!File.Exists(item) || !args.Any(arg => arg.EndsWith(File.ReadAllText(item).Split(':')[0], StringComparison.Ordinal))) return 1;
        if (args.Contains("ack"))
        {
            if (File.Exists(Path.Combine(inbox, "block-ack"))) return 1;
            File.Delete(item);
            Console.WriteLine("Result: Bundle[{ack=true}]");
            return 0;
        }
        using (var output = Console.OpenStandardOutput())
        using (var input = File.OpenRead(Path.Combine(inbox, "payload"))) input.CopyTo(output);
        return 0;
    }
    [STAThread]
    static int Main(string[] args)
    {
        if (Path.GetFileNameWithoutExtension(Assembly.GetExecutingAssembly().Location) == "ffplay")
        {
            var url = new Uri(args.Last());
            if (!url.IsLoopback || !args.Contains("-i") || !args.Contains("-window_title")) return 1;
            using (var player = new System.Net.WebClient { Proxy = null })
                File.WriteAllBytes(Path.Combine(Storage, "player-received"), player.DownloadData(url));
            return 0;
        }
        if (Path.GetFileNameWithoutExtension(Assembly.GetExecutingAssembly().Location) == "adb")
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            Directory.CreateDirectory(Local("/sdcard/DCIM/Camera"));
            if (args.Contains("--show-versioncode") && args.Last() == "ru.morror.monitor")
            {
                Console.WriteLine("package:ru.morror.monitor versionCode:" + (File.Exists(Path.Combine(Storage, "share-needs-setup")) ? "24" : "25"));
                return 0;
            }
            if (args.Length == 5 && args[2] == "install" && args[3] == "-r" && Path.GetFileName(args[4]) == "Karina.apk")
            {
                File.WriteAllText(Path.Combine(Storage, "share-installed"), args[1]);
                File.Delete(Path.Combine(Storage, "share-needs-setup"));
                Console.WriteLine("Success");
                return 0;
            }
            if (args.Contains("get-current-user") || args.Any(arg => arg.StartsWith("content://ru.morror.monitor.share", StringComparison.Ordinal)))
                return ShareCommand(args);
            int pull = Array.IndexOf(args, "pull"), push = Array.IndexOf(args, "push");
            if (Array.IndexOf(args, "exec-out") >= 0)
            {
                if (args[3].StartsWith("dd if="))
                {
                    var parts = Regex.Match(args[3], @"^dd if=(.+) bs=65536 skip=(\d+) count=(\d+) 2>/dev/null$");
                    if (!parts.Success) return 1;
                    string path = Local(LastShellArgument(parts.Groups[1].Value));
                    using (var file = File.OpenRead(path))
                    {
                        file.Position = long.Parse(parts.Groups[2].Value) * 65536;
                        var output = Console.OpenStandardOutput();
                        byte[] block = new byte[65536];
                        long count = long.Parse(parts.Groups[3].Value);
                        while (count-- > 0)
                        {
                            int n = file.Read(block, 0, block.Length);
                            if (n == 0) break;
                            output.Write(block, 0, n);
                        }
                    }
                    return 0;
                }
                if (args[3].StartsWith("cat -- "))
                {
                    string command = args[3];
                    string path = Local(LastShellArgument(command.Substring(0, command.IndexOf(" 2>/dev/null", StringComparison.Ordinal))));
                    var output = Console.OpenStandardOutput();
                    if (!File.Exists(path)) { output.WriteByte((byte)'0'); return 0; }
                    using (var file = File.OpenRead(path))
                    {
                        if (Path.GetFileName(path) == "corrupt-in-transit.bin") output.WriteByte((byte)(file.ReadByte() ^ 1));
                        file.CopyTo(output);
                    }
                    output.WriteByte((byte)(path.EndsWith("read-error.mp4") ? '0' : '1'));
                    return 0;
                }
                byte[] bytes = File.ReadAllBytes(Path.Combine(Storage, "screenshot.png"));
                using (var output = Console.OpenStandardOutput()) output.Write(bytes, 0, bytes.Length);
                return 0;
            }
            if (pull >= 0)
            {
                if (args[pull+1].EndsWith("/fail.png") && !File.Exists(Path.Combine(Storage, "allow-fixture-failed-download")))
                { File.WriteAllBytes(args[pull+2],new byte[]{1,2,3}); return 1; }
                if (Path.GetFileName(args[pull+1]).StartsWith("slow-transfer-")) { CopySlow(Local(args[pull+1]), args[pull+2]); return 0; }
                File.Copy(Local(args[pull+1]), args[pull+2], false); return 0;
            }
            if (push >= 0)
            {
                if (Path.GetFileName(args[push+1]).StartsWith("fail-send-")) { File.WriteAllBytes(Local(args[push+2]),new byte[]{1,2,3}); return 1; }
                if (Path.GetFileName(args[push+1]).StartsWith("short-send-")) { File.WriteAllBytes(Local(args[push+2]),new byte[]{1}); return 0; }
                if (Path.GetFileName(args[push+1]).StartsWith("slow-transfer-")) CopySlow(args[push+1], Local(args[push+2]));
                else File.Copy(args[push+1], Local(args[push+2]), true);
                if (File.Exists(Path.Combine(Storage, "send-second-phone"))) File.WriteAllText(Path.Combine(Storage, "last-send-target"), args[1]);
                return 0;
            }
            if (args.Length > 3 && args[2] == "exec-in" && args[3].StartsWith("cat > "))
            {
                using (var file = File.Create(Local(LastShellArgument(args[3])))) Console.OpenStandardInput().CopyTo(file);
                if (File.Exists(Path.Combine(Storage, "send-second-phone"))) File.WriteAllText(Path.Combine(Storage, "last-send-target"), args[1]);
                return 0;
            }
            if (args.Length > 3 && args[2] == "shell")
            {
                string command = args[3];
                if (command == "-T") return 1; // Text-mode adb shell is unsuitable for binary files.
                if (command.Contains("app_process / VideoThumbnail "))
                {
                    string path = Local(LastShellArgument(command.Substring(command.IndexOf("app_process / VideoThumbnail ", StringComparison.Ordinal))));
                    if (!File.Exists(path) || path.EndsWith("broken.mp4")) return 1;
                    Console.WriteLine(Convert.ToBase64String(File.ReadAllBytes(Path.Combine(Storage, "preview.jpg"))));
                    return 0;
                }
                if (command.StartsWith("sha256sum < "))
                {
                    using (var sha = System.Security.Cryptography.SHA256.Create())
                    using (var file = File.OpenRead(Local(LastShellArgument(command))))
                        Console.WriteLine(BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "") + "  -");
                    return 0;
                }
                if (command.StartsWith("stat -c '%s:%Y' -- "))
                {
                    var file = new FileInfo(Local(LastShellArgument(command.Substring(command.IndexOf("-- ")))));
                    if (!file.Exists) return 1;
                    Console.WriteLine(file.Length + ":" + new DateTimeOffset(file.LastWriteTimeUtc).ToUnixTimeSeconds());
                    return 0;
                }
                if (command.StartsWith("mkdir -- "))
                {
                    string path = Local(LastShellArgument(command));
                    if (Directory.Exists(path)) return 1;
                    Directory.CreateDirectory(path);
                    return 0;
                }
                if (command.StartsWith("rm -r -- "))
                {
                    string path = Local(LastShellArgument(command));
                    if (Directory.Exists(path)) Directory.Delete(path, false);
                    else File.Delete(path);
                    return 0;
                }
                if (command == "ip -o -4 addr show") { Console.WriteLine("1: lo inet 127.0.0.1/8\n4: wlan0 inet 192.168.1.20/24 brd 192.168.1.255"); return 0; }
                if (command == "dumpsys battery; df -k /data")
                {
                    Console.WriteLine("  level: 84\n  scale: 100\n  status: 2\n  temperature: 320\n/dev/dm-3 100000000 10000000 88080384 12% /data");
                    return 0;
                }
                if (command == "getprop ro.serialno")
                {
                    bool changed = File.Exists(Path.Combine(Storage, "wifi-return"));
                    Console.WriteLine(args[1] == (changed ? "192.168.1.20:40001" : "192.168.1.20:5555") ? "TEST-PHONE" : args[1]);
                    return 0;
                }
                if (command.StartsWith("find "))
                {
                    if (File.Exists(Path.Combine(Storage, "photo-stats-unavailable"))) return 1;
                    string remote = LastShellArgument(command.Substring(0, command.IndexOf(" -mindepth ", StringComparison.Ordinal)));
                    string folder = Local(remote);
                    if (!Directory.Exists(folder)) return 1;
                    var depth = command.Contains("-maxdepth 1") ? SearchOption.TopDirectoryOnly : SearchOption.AllDirectories;
                    foreach (string path in Directory.EnumerateFileSystemEntries(folder, "*", depth))
                    {
                        bool directory = Directory.Exists(path);
                        long bytes = directory ? 0 : new FileInfo(path).Length;
                        long seconds = (long)(File.GetLastWriteTimeUtc(path) - new DateTime(1970, 1, 1)).TotalSeconds;
                        Console.WriteLine((directory ? "41ff" : "81ff") + "|" + bytes + "|" + seconds + "|" + remote + "/" + path.Substring(folder.TrimEnd('\\').Length + 1).Replace('\\','/'));
                    }
                    return 0;
                }
                if (command.StartsWith("ls -1pa -- "))
                {
                    string folder = Local(LastShellArgument(command));
                    if (!Directory.Exists(folder)) return 1;
                    foreach (var path in Directory.GetDirectories(folder)) Console.WriteLine(Path.GetFileName(path) + "/");
                    foreach (var path in Directory.GetFiles(folder)) Console.WriteLine(Path.GetFileName(path));
                    return 0;
                }
                if (command.StartsWith("mkdir -p -- ")) { Directory.CreateDirectory(Local(LastShellArgument(command))); return 0; }
                if (command.StartsWith("test ! -e "))
                {
                    if (command.Contains(" && cp -Rn -- ") || command.Contains(" && mv -nT -- "))
                    {
                        var paths = Regex.Matches(command, @"'((?:[^']|'\\'')*)'").Cast<Match>()
                            .Select(match => Local(match.Groups[1].Value.Replace("'\\''", "'"))).ToArray();
                        if (File.Exists(paths[0]) || Directory.Exists(paths[0])) return 1;
                        if (command.Contains(" && cp -Rn -- ")) File.Copy(paths[1], paths[0]);
                        else File.Move(paths[1], paths[0]);
                        return 0;
                    }
                    string path = Local(LastShellArgument(command));
                    return File.Exists(path) || Directory.Exists(path) ? 1 : 0;
                }
                if (command.StartsWith("test \"$(stat -c %s -- "))
                {
                    var sizeCheck = Regex.Match(command, "^test \"\\$\\(stat -c %s -- (?<path>'(?:[^']|'\\\\'')*')\\)\" = (?<size>[0-9]+) \\|\\| exit 42; (?<commit>.*)$");
                    if (!sizeCheck.Success) return 1;
                    string partial = Local(LastShellArgument(sizeCheck.Groups["path"].Value));
                    if (!File.Exists(partial) || new FileInfo(partial).Length != long.Parse(sizeCheck.Groups["size"].Value)) return 42;
                    command = sizeCheck.Groups["commit"].Value;
                    if (command.Contains(" || exit 43; mv -fT -- "))
                    {
                        var paths = Regex.Matches(command.Substring(command.IndexOf("mv -fT -- ")), @"'((?:[^']|'\\'')*)'").Cast<Match>()
                            .Select(match => Local(match.Groups[1].Value.Replace("'\\''", "'"))).ToArray();
                        var file = new FileInfo(paths[1]);
                        if (!file.Exists || !command.Contains("sha256sum < ")) return 43;
                        using (var hash = System.Security.Cryptography.SHA256.Create())
                        using (var input = file.OpenRead())
                            if (!command.Contains("= '" + BitConverter.ToString(hash.ComputeHash(input)).Replace("-", "").ToLowerInvariant() + "'")) return 43;
                        File.Replace(paths[0], paths[1], null);
                        return 0;
                    }
                }
                if (command.StartsWith("mv -nT -- "))
                {
                    var paths = Regex.Matches(command, @"'((?:[^']|'\\'')*)'").Cast<Match>()
                        .Select(match => Local(match.Groups[1].Value.Replace("'\\''", "'"))).ToArray();
                    if (paths.Length != 4 || File.Exists(paths[1]) || Directory.Exists(paths[1])) return 1;
                    if (Path.GetFileName(paths[1]) == "lost-before-rename" && !File.Exists(Path.Combine(Storage, "retry-before")))
                    {
                        File.WriteAllText(Path.Combine(Storage, "retry-before"), "");
                        return 1;
                    }
                    if (Path.GetFileName(paths[1]) == "lost-before-rename") File.Delete(Path.Combine(Storage, "retry-before"));
                    File.Move(paths[0], paths[1]);
                    return Path.GetFileName(paths[1]).StartsWith("lost-ack-") ? 1 : 0;
                }
                if (command.StartsWith("rm -f -- ")) { File.Delete(Local(LastShellArgument(command))); return 0; }
                if (command.StartsWith("stat -c %s -- "))
                {
                    var file = new FileInfo(Local(LastShellArgument(command)));
                    string log = Path.Combine(file.DirectoryName, "track-stat");
                    if (File.Exists(log)) File.AppendAllText(log, file.Name + "\n");
                    if (!file.Exists) return 1;
                    Console.WriteLine(file.Length);
                    return 0;
                }
                if (command.StartsWith("realpath -- ")) { Console.WriteLine(LastShellArgument(command)); return 0; }
                if (command.StartsWith("content call ")) { Console.WriteLine(command.Contains("no-index-") ? "Error: media scan unavailable" : "Result: Bundle[{}]"); return 0; }
                if (command.StartsWith("content query ")) { Console.WriteLine(command.Contains("no-index-") ? "No result found." : "Row: 0 _id=42, mime_type=image/png"); return 0; }
                if (command.StartsWith("am start ")) { Console.WriteLine("Starting: Intent"); return 0; }
                if (command.StartsWith("am broadcast ")) return 0;
            }
            if (args.Contains("tcpip")) { File.WriteAllText(Path.Combine(Storage, "wifi-enabled"), "test only"); Console.WriteLine("restarting in TCP mode port: 5555"); return 0; }
            if (args.Length > 0 && args[0] == "mdns" && File.Exists(Path.Combine(Storage, "new-service")))
            {
                Console.WriteLine("adb-TEST-PHONE-abc _adb-tls-connect._tcp. 192.168.1.20:40001");
                return 0;
            }
            if (args.Length > 0 && args[0] == "connect")
            {
                if (args[1] == "192.168.1.20:40001" && File.Exists(Path.Combine(Storage, "new-service")))
                    File.WriteAllText(Path.Combine(Storage, "wifi-return"), "connected");
                Console.WriteLine("connected to " + args[1]); return 0;
            }
            if (args.Contains("get-state")) { Console.WriteLine("device"); return 0; }
            if (args.Length > 0 && args[0] == "devices")
            {
                string usbState = File.Exists(Path.Combine(Storage, "usb-unauthorized")) ? "unauthorized" : "device";
                Console.WriteLine("List of devices attached" + (File.Exists(Path.Combine(Storage, "usb-absent")) ? "" : "\nTEST-PHONE " + usbState + " usb:1-1 model:Galaxy_S24 device:generic")
                    + (File.Exists(Path.Combine(Storage, "wifi-enabled")) ? "\n192.168.1.20:5555 device model:Galaxy_S24" : "")
                    + (File.Exists(Path.Combine(Storage, "wifi-return")) ? "\n192.168.1.20:5555 device model:Galaxy_S24\n192.168.1.20:40001 device model:Galaxy_S24" : "")
                    + (File.Exists(Path.Combine(Storage, "send-second-phone")) ? "\nSECOND-PHONE device usb:1-2 model:Second_phone" : ""));
            }
            else if (Array.IndexOf(args, "getprop") >= 0)
            {
                if (Array.IndexOf(args, "ro.build.version.sdk") >= 0) Console.WriteLine("35");
                else Console.WriteLine("[ro.product.manufacturer]: [Samsung]\n[ro.product.model]: [Galaxy S24]\n[ro.build.version.sdk]: [35]\n[ro.build.version.release]: [15]");
            }
            else if (Array.IndexOf(args, "wm") >= 0) Console.WriteLine("Physical size: 1440x3120");
            else if (Array.IndexOf(args, "dumpsys") >= 0) Console.WriteLine("mDisplayInfo=DisplayInfo{displayId 0, renderFrameRate 120.0, modes [{fps=60.0}, {fps=120.0}]}");
            return 0;
        }
        if (args.Contains("--list-encoders"))
        {
            if (File.Exists(Path.Combine(Storage, "stall-encoder-scan"))) Thread.Sleep(15000);
            if (File.Exists(Path.Combine(Storage, "fail-encoder-scan"))) { Console.Error.WriteLine("Fixture scan failure"); return 1; }
            Console.WriteLine("[server] INFO: List of video encoders:");
            if (args.Contains("--serial=SECOND-PHONE"))
            {
                Console.WriteLine("    --video-codec=h264 --video-encoder=OMX.legacy.encoder");
                return 0;
            }
            Console.WriteLine("    --video-codec=h264 --video-encoder=c2.vendor.avc.encoder (hw) [vendor]");
            Console.WriteLine("    --video-codec=h265 --video-encoder=c2.vendor.hevc.encoder (hw) [vendor]");
            Console.WriteLine("    --video-codec=h265 --video-encoder=c2.android.hevc.encoder (sw)");
            Console.WriteLine("    --video-codec=av1 --video-encoder=c2.vendor.av1.encoder (hw) [vendor]");
            Console.WriteLine("    --video-codec=vp9 --video-encoder=c2.vendor.vp9.encoder (hw) [vendor]");
            return 0;
        }
        if (args.Contains("--video-encoder=c2.vendor.hevc.encoder") && File.Exists(Path.Combine(Storage, "reject-hevc")))
        {
            Console.Error.WriteLine("ERROR: Fixture H.265 encoder refused configuration");
            return 1;
        }
        if (args.Contains("--time-limit=6"))
        {
            if (!args.Contains("--no-audio") || !args.Contains("--no-control") || args.Contains("--turn-screen-off")
                || !args.Contains("--video-bit-rate=29M") || !args.Contains("--hwdec=disabled")
                || !args.Any(a => a.Contains("karina-min:int=9000000"))) return 1;
            bool best = args.Contains("--video-codec=h265");
            for (int i=0; i<4; i++)
            {
                Console.WriteLine("[server] INFO: KARINA_RATE 29000000 18000000 60");
                Console.WriteLine("INFO: KARINA_DECODE CPU fixture 2300");
                Console.WriteLine("INFO: KARINA_PRESENT 1100");
                Console.WriteLine(best ? "INFO: 60 fps" : "INFO: 48 fps (+12 frames skipped)");
            }
            return 0;
        }
        if (args.Contains("--video-source=camera"))
        {
            if (!args.Contains("--no-audio") || !args.Contains("--no-control") || !args.Contains("--camera-facing=back")
                || !args.Contains("--serial=TEST-PHONE") || !args.Contains("--hwdec=disabled")) return 1;
            Console.WriteLine("INFO: KARINA_CAM preview");
            Thread.Sleep(15000);
            return 0;
        }
        Console.WriteLine("INFO: KARINA_REC ready");
        Console.WriteLine("INFO: KARINA_DECODE D3D11VA h264 1500");
        Console.WriteLine("INFO: KARINA_PRESENT 250");
        Console.WriteLine("[server] INFO: KARINA_RATE 6000000 4500000 58 steady");
        if (Environment.GetEnvironmentVariable("KARINA_ADAPTIVE_AUDIO") != null)
            Console.WriteLine("INFO: KARINA_AUDIO 70 1");
        Console.WriteLine("INFO: 43 fps (+2 frames skipped)");
        var application = new Application();
        var window = new Window { Title = "Karina test fixture", Width = 180, Height = 90, Left = -5000, Top = -5000, WindowStartupLocation = WindowStartupLocation.Manual };
        window.Loaded += (s, e) =>
        {
            if (!File.Exists(Path.Combine(Storage, "hold-first-frame"))) Console.WriteLine("INFO: KARINA_FIRST_FRAME");
        };
        window.SourceInitialized += (s, e) =>
        {
            uint privacy = RegisterWindowMessageW("Karina.Scrcpy.SetPrivacy");
            uint screenOff = RegisterWindowMessageW("Karina.Scrcpy.TurnScreenOff");
            uint view = RegisterWindowMessageW("Karina.Scrcpy.View");
            uint rate = RegisterWindowMessageW("Karina.Scrcpy.Rate");
            uint audioMode = RegisterWindowMessageW("Karina.Scrcpy.AudioMode");
            uint keyboard = RegisterWindowMessageW("Karina.Scrcpy.SyncKeyboard");
            var source = (System.Windows.Interop.HwndSource)System.Windows.PresentationSource.FromVisual(window);
            source.AddHook(delegate(IntPtr handle, int message, IntPtr value, IntPtr data, ref bool handled)
            {
                if (message == keyboard)
                {
                    if (value != IntPtr.Zero) Console.WriteLine("[server] INFO: KARINA_LAYOUT_OK");
                    handled = true;
                }
                if (message == view)
                {
                    Console.WriteLine("INFO: mirror-view " + (value.ToInt32() & 65535) + " " + (value.ToInt32() >> 16));
                    handled = true;
                }
                if (message == audioMode)
                {
                    Console.WriteLine("INFO: KARINA_AUDIO " + ((value.ToInt32() & 2) != 0 ? 80 : 70) + " " + value.ToInt32());
                    handled = true;
                }
                if (message == rate)
                {
                    Console.WriteLine(value.ToInt32() == 71 ? "[server] WARN: KARINA_RATE_UNSUPPORTED" :
                        "[server] INFO: KARINA_RATE_APPLIED " + (value.ToInt32() * 1000000));
                    handled = true;
                }
                if (message == privacy)
                {
                    Console.WriteLine(value != IntPtr.Zero ? "INFO: KARINA_REC paused" : "INFO: KARINA_REC resumed");
                    handled = true;
                }
                if (message == screenOff)
                {
                    Console.WriteLine("INFO: Test phone display turned off");
                    handled = true;
                }
                return IntPtr.Zero;
            });
        };
        var disconnect = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        disconnect.Tick += (s, e) =>
        {
            if (File.Exists(Path.Combine(Storage, "disconnect-mirror"))) application.Shutdown(2);
        };
        disconnect.Start();
        return application.Run(window);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, ExactSpelling = true)]
    static extern uint RegisterWindowMessageW(string name);
}
