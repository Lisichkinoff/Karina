using System;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using Karina;

class CoreTests
{
    static int count;
    static void Check(bool value, string name) { if (!value) throw new Exception(name); count++; Console.WriteLine("PASS " + name); }
    static bool Reject(Action action) { try { action(); return false; } catch (ArgumentException) { return true; } }
    static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "echo") { foreach (var arg in args.Skip(1)) Console.WriteLine(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(arg))); return 0; }
        if (args.Length > 0 && args[0] == "wait") { Thread.Sleep(15000); return 0; }
        if (args.Length > 0 && args[0] == "fail") { Console.Error.WriteLine("device offline"); return 7; }
        try
        {
            var devices = Protocol.ParseDevices("* daemon started successfully\r\nList of devices attached\r\nABC123 device usb:1-2 product:foo model:Pixel_8 device:shiba\r\nDENIED unauthorized usb:1-3\r\n192.168.1.20:37123 offline\r\nadb-xyz._adb-tls-connect._tcp device model:Galaxy_S23\r\n");
            Check(devices.Count == 4, "ADB device list and daemon messages");
            Check(devices[0].Model == "Pixel 8" && devices[0].Ready && !devices[0].Wireless, "USB device model and ready state");
            Check(!devices[1].Ready && devices[1].Label.Contains("разрешите"), "Unauthorized device cannot mirror");
            Check(devices[2].Wireless && !devices[2].Ready && devices[3].Wireless, "TCP and mDNS wireless devices");
            Check(Protocol.Endpoint(" 192.168.1.20:37123 ") == "192.168.1.20:37123", "Valid wireless endpoint");
            Check(Protocol.Endpoint("[2001:db8::20]:37123") == "[2001:db8::20]:37123", "Bracketed IPv6 wireless endpoints are supported");
            Check(Reject(() => Protocol.Endpoint("192.168.1.20:0")) && Reject(() => Protocol.Endpoint("192.168.1.20:65536")), "Port boundaries");
            Check(Reject(() => Protocol.Endpoint("999.1.1.1:42")) && Reject(() => Protocol.Endpoint("192.168.1.2:42 & calc")), "Reject invalid addresses and shell input");
            Check(Protocol.PairingCode("012345") == "012345" && Reject(() => Protocol.PairingCode("12345x")), "Pairing code preserves leading zero");
            var mirror = Protocol.MirrorArguments("ABC", 1, 60, false, false);
            Check(mirror.Contains("--video-codec=h264") && !mirror.Any(arg => arg.StartsWith("--video-encoder=")),
                "Existing profiles keep automatic H.264");
            bool unclassified;
            var hardware = VideoEncoder.ParseAvailable(
                "[server] INFO: List of video encoders:\r\n" +
                "    --video-codec=h264 --video-encoder=c2.vendor.avc.encoder  (hw) [vendor]\r\n" +
                "    --video-codec=h264 --video-encoder=c2.android.avc.encoder (sw)\r\n" +
                "    --video-codec=h265 --video-encoder=c2.vendor.hevc.encoder (hw) [vendor]\r\n" +
                "    --video-codec=h265 --video-encoder=c2.vendor.hevc.encoder    (hw)\r\n" +
                "    --video-codec=h265 --video-encoder=OMX.legacy.encoder\r\n" +
                "    --video-codec=h265 --video-encoder=vendor.hybrid.encoder (hybrid)\r\n" +
                "    --video-codec=av1 --video-encoder=c2.vendor.av1.encoder (hw)\r\n" +
                "    --video-codec=av1 --video-encoder=c2.android.av1.encoder (sw)\r\n" +
                "    --video-codec=vp8 --video-encoder=c2.vendor.vp8.encoder (hw)\r\n" +
                "    --video-codec=vp9 --video-encoder=c2.vendor.vp9.encoder (hw) [vendor]\r\n" +
                "    --video-codec=vp9 --video-encoder=bad;name (hw)\r\n", out unclassified);
            Check(!unclassified && hardware.Select(e => e.CodecLabel).SequenceEqual(new[] { "H.264", "H.265", "AV1", "VP9" }),
                "Discovery keeps distinct hardware encoders compatible with MP4 and filters software, unknown and unsafe choices");
            var legacy = VideoEncoder.ParseAvailable(" --video-codec=h264 --video-encoder=OMX.legacy.encoder\r\n" +
                " --video-codec=vp9 --video-encoder=OMX.video.vp9.encoder\n", out unclassified);
            Check(unclassified && legacy.Length == 2 && legacy[1].Codec == "vp9", "Legacy Android encoders are explicitly unclassified");
            Check(VideoEncoder.ParseAvailable("--video-codec=av1 --video-encoder=c2.android.av1.encoder (sw)\n", out unclassified).Length == 0 &&
                !unclassified && !VideoEncoder.ValidCodec("vp8") && !VideoEncoder.ValidCodec(null),
                "A software-only device does not advertise hardware capabilities or enable unsupported saved formats");
            var hevc = Protocol.MirrorArguments("ABC", 2, 60, true, true, videoCodec: hardware[1].Codec, videoEncoder: hardware[1].Name);
            Check(hevc.Contains("--video-codec=h265") && hevc.Contains("--video-encoder=c2.vendor.hevc.encoder")
                && hevc.Contains("--video-bit-rate=16M") && hevc.Contains("--max-size=1920") && hevc.Contains("--max-fps=60")
                && hevc.Contains("--no-downsize-on-error"),
                "Explicit H.265 keeps the profile's bit rate, resolution and frame cap");
            Check(Protocol.MirrorArguments("ABC", 1, 60, true, true).Contains("--keyboard=uhid") && !mirror.Any(a => a.StartsWith("--keyboard=")), "Physical keyboard is the default only when control is enabled");
            Check(Protocol.MirrorArguments("ABC", 1, 60, true, true, false, true, false).Contains("--keyboard=sdk"), "Older phones can opt into the compatible keyboard");
            Check(Protocol.MirrorArguments("ABC", 0, 30, true, true, false, true, true, true).Contains("--turn-screen-off") && !Protocol.MirrorArguments("ABC", 0, 30, true, false, false, true, true, true).Contains("--turn-screen-off"), "Optional screen power saving requires enabled control");
            Check(mirror.Contains("--serial=ABC") && mirror.Contains("--max-size=1280") && mirror.Contains("--no-audio") && mirror.Contains("--no-control"), "Device, quality and disabled capabilities");
            foreach (var device in Protocol.ParseDevices("USB device\n192.168.1.20:37123 device\nadb-xyz._adb-tls-connect._tcp device\n[2001:db8::20]:37123 device"))
            {
                var audioArgs = Protocol.MirrorArguments(device.Serial, 1, 60, true, true, wireless: device.Wireless);
                Check(audioArgs.Contains("--audio-buffer=120") == device.Wireless, "Audio jitter buffer follows actual transport: " + device.Serial);
                Check(!audioArgs.Any(a => a.StartsWith("--video-buffer=")), "Audio smoothing does not delay video/control");
            }
            Check(!Protocol.MirrorArguments("192.168.1.2:5555", 1, 60, false, true, wireless: true).Any(a => a.StartsWith("--audio-buffer=")), "Disabled audio does not request a buffer");
            var smooth = Protocol.MirrorArguments("PHONE", 0, 60, true, true, wireless: true);
            Check(smooth.Contains("--max-size=720") && smooth.Contains("--max-fps=60")
                && smooth.Contains("--video-bit-rate=4M") && !smooth.Any(a => a.StartsWith("--video-buffer=")),
                "Smooth mode keeps a 60 FPS cap and lowers video load without buffering");
            Check(!Protocol.MirrorArguments("ABC", Protocol.NativeQuality, 30, true, true).Any(a => a.StartsWith("--max-size")), "Original resolution is uncapped");
            foreach (int fps in new[] { 30, 60, 90, 120, 144, 165, 180, 240 })
            {
                var stream = Protocol.MirrorArguments("PIXEL8", 1, fps, true, true);
                Check(stream.Contains("--max-fps=" + fps) && stream.Contains("--print-fps") && !stream.Contains("--no-audio"), fps + " FPS reaches the engine with live FPS reporting and audio");
            }
            Check(Reject(() => Protocol.MirrorArguments("PIXEL8", 1, 119, true, true)), "Unsupported frame rate is rejected");
            foreach (bool wireless in new[] { false, true })
            {
                var fast = Protocol.MirrorArguments("PHONE", 2, 120, true, true, wireless: wireless);
                Check(fast.Contains("--video-bit-rate=" + (wireless ? "20M" : "24M")) && fast.Contains("--max-fps=120")
                    && !fast.Any(a => a.StartsWith("--video-buffer=")), "120 FPS stream scales bandwidth without buffering video");
                Check(Protocol.MirrorArguments("PHONE", 2, 120, true, true, wireless: wireless, highFpsBitrate: false)
                    .Contains("--video-bit-rate=16M"), "High FPS boost can be disabled per connection");
                Check(Protocol.TargetMbps(2, 90, wireless, true) == (wireless ? 18 : 20)
                    && Protocol.TargetMbps(5, 240, wireless, true) == (wireless ? 40 : 48)
                    && Protocol.TargetMbps(2, 0, wireless, true) == 16, "Intermediate, capped and unlimited bitrate targets");
            }
            Check(!Protocol.MirrorArguments("PHONE", Protocol.NativeQuality, 0, true, true).Any(a => a.StartsWith("--max-fps")), "Device FPS mode does not impose a software capture limit");
            int[] edges = { 720, 1280, 1920, 2048, 2560, 3840 };
            for (int quality = 0; quality < edges.Length; quality++)
                Check(Protocol.MirrorArguments("PHONE", quality, 240, true, true).Contains("--max-size=" + edges[quality]), edges[quality] + " px resolution maps to the correct long-edge limit");
            Check(Reject(() => Protocol.MirrorArguments("PHONE", 7, 60, true, true)), "Invalid resolution selection is rejected");
            var fastUsb = Protocol.MirrorArguments("PHONE", 2, 120, true, true, manualMbps: 70, decoderMode: 1, lowLatency: true);
            Check(fastUsb.Contains("--hwdec=d3d11va") && fastUsb.Contains("--audio-buffer=25") &&
                fastUsb.Contains("--video-bit-rate=70M") && !fastUsb.Any(a => a.StartsWith("--video-buffer")), "Low latency USB honors explicit GPU and bitrate");
            Check(Protocol.MirrorArguments("PHONE", 2, 60, true, true, wireless:true, lowLatency:true).Contains("--audio-buffer=50")
                && Reject(() => Protocol.MirrorArguments("PHONE", 2, 60, false, false, manualMbps:101)), "Wi-Fi latency and custom bitrate bounds");
            Check(Protocol.MirrorArguments("PIXEL8", 1, 120, true, true, true).Contains("--always-on-top"), "Pinning is passed to the mirror engine at startup");
            Check(!Protocol.MirrorArguments("PIXEL8", 1, 120, true, true).Contains("--always-on-top"), "Pinning remains optional");
            Check(!Protocol.MirrorArguments("PHONE",1,60,true,true).Contains("--no-clipboard-autosync"), "Text clipboard synchronization is enabled by default while control is enabled");
            Check(Protocol.MirrorArguments("PHONE",1,60,true,true,false,false).Contains("--no-clipboard-autosync"), "Clipboard synchronization can be disabled explicitly");
            Check(Protocol.MirrorArguments("PHONE",1,60,true,false).Contains("--no-clipboard-autosync"), "Disabling input also disables automatic clipboard synchronization");
            Check(Protocol.FilePushNotice("INFO: photo.png successfully pushed to /sdcard/Download/").Contains("Download"), "Mirror drag-and-drop success explains the actual phone folder");
            Check(Protocol.FilePushNotice("ERROR: Failed to push photo.png to /sdcard/Download/").Contains("Не удалось"), "Mirror drag-and-drop failures produce a visible error notice");
            Check(Protocol.FilePushNotice("scrcpy-server: 1 file pushed") == null, "Engine startup upload is not reported as a transferred user photo");
            string exe = Assembly.GetExecutingAssembly().Location;
            var values = new[] { "", "a b", "конец\\", "a\"b", "a\\\"b", "x & y", "телефон" };
            var echoed = Commands.Run(exe, 5000, new[] { "echo" }.Concat(values).ToArray()).GetAwaiter().GetResult();
            // Empty argument produces an empty line; preserve it for round-trip validation.
            var lines = echoed.Output.Replace("\r", "").Split('\n');
            Check(echoed.ExitCode == 0 && values.Select((v, i) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(v)) == lines[i]).All(x => x), "Actual Windows argv round-trip including Unicode, quotes and backslashes");
            var failure = Commands.Run(exe, 5000, "fail").GetAwaiter().GetResult();
            Check(failure.ExitCode == 7 && failure.Error.Contains("device offline"), "Exit code and stderr propagation");
            bool timeout = false; var watch = Stopwatch.StartNew();
            try { Commands.Run(exe, 150, "wait").GetAwaiter().GetResult(); } catch (TimeoutException) { timeout = true; }
            Check(timeout && watch.ElapsedMilliseconds < 5000, "Unresponsive command times out");
            Console.WriteLine(count + " checks passed."); return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
    }
}
