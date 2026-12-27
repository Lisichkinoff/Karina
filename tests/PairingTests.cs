using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using Karina;

class PairingTests
{
    static int count;
    static void Check(bool condition, string message) { if (!condition) throw new Exception(message); count++; Console.WriteLine("PASS " + message); }
    static CommandResult Reply(string text, int exitCode = 0) { return new CommandResult { ExitCode = exitCode, Output = text, Error = "" }; }
    static Task<CommandResult> Done(string text, int exitCode = 0) { return Task.FromResult(Reply(text, exitCode)); }

    static Task<CommandResult> ServerReply(string frame)
    {
        return AdbPairing.ReadResponse(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(frame)));
    }

    static async Task CheckManualWifi()
    {
        var failed = await ServerReply("OKAYFAIL0027Failed: Unable to start pairing client.");
        Check(failed.ExitCode != 0 && failed.Error == "Failed: Unable to start pairing client.",
            "ADB 37 nested FAIL preserves the reason hidden by the CLI protocol fault");
        var wrongCode = await ServerReply("FAIL0031Failed: Wrong password or connection was dropped.");
        Check(wrongCode.ExitCode != 0 && wrongCode.Error.Contains("Wrong password"), "An immediate ADB rejection preserves its reason");
        var ok = await ServerReply("OKAY0013Successfully paired");
        Check(ok.ExitCode == 0 && ok.Output == "Successfully paired", "A length-prefixed success is accepted");
        bool truncated = false;
        try { await ServerReply("OKAY0014Successfully paired"); } catch (EndOfStreamException) { truncated = true; }
        Check(truncated, "A partial ADB reply cannot confirm pairing");

        const string pairing = "192.168.1.20:37123", connection = "192.168.1.20:40001";
        const string records = "phone _adb-tls-pairing._tcp " + pairing + "\nphone _adb-tls-connect._tcp " + connection +
            "\nother _adb-tls-pairing._tcp 192.168.1.21:41234\n";
        var log = new List<string>();
        string discovery = records;
        int pairs = 0;
        var engine = new WirelessPairing((args, token) =>
        {
            if (args[0] == "mdns") return Done(discovery);
            if (args[0] == "pair" && args[1] == pairing && args[2] == "012345")
            { pairs++; return Done("Successfully paired [guid=phone]"); }
            if (args[0] == "devices") return Done("");
            if (args[0] == "connect" && args[1] == connection) return Done("connected to " + connection);
            if (args[0] == "-s" && args[1] == connection) return Done("device");
            throw new Exception("Unexpected Wi-Fi command or wrong destination");
        }, token => Task.FromResult(0), log.Add);
        var result = await engine.PairByCode(connection, "012345", null, CancellationToken.None);
        Check(result.Connected && result.Serial == connection && pairs == 1 && !log.Any(s => s.Contains("012345")),
            "A confirmed port mix-up uses the unique pairing port on the same host and keeps the code out of logs");
        Check((await engine.ConnectByAddress(pairing, CancellationToken.None)).Address == connection && pairs == 1,
            "Address-only connection uses the advertised connection port without pairing again");
        discovery += "another _adb-tls-pairing._tcp 192.168.1.20:37124\n";
        bool ambiguous = false;
        try { await engine.PairByCode(connection, "012345", null, CancellationToken.None); }
        catch (InvalidOperationException) { ambiguous = true; }
        Check(ambiguous && pairs == 1, "Multiple pairing ports are never guessed");
        discovery = "";
        Check((await engine.PairByCode(pairing, "012345", connection, CancellationToken.None)).Connected,
            "Explicit ports work without discovery");
        var denied = new WirelessPairing((args, token) => args[0] == "mdns" ? Done("") :
            Done(wrongCode.Error + " " + args[2], 1), token => Task.FromResult(0), log.Add);
        bool explained = false;
        try { await denied.PairByCode(pairing, "012345", null, CancellationToken.None); }
        catch (InvalidOperationException e) { explained = e.Message.Contains("Код не подошёл"); }
        Check(explained && log.Any(s => s.Contains("Wrong password")) && !log.Any(s => s.Contains("012345")),
            "A rejected code yields guidance and a redacted diagnostic even when echoed by ADB");
        var lost = new WirelessPairing((args, token) => args[0] == "connect" ?
            Done("error: protocol fault (couldn't read status message): No error", 1) : Done("device"), token => Task.FromResult(0));
        Check(await lost.Connect(connection, CancellationToken.None), "A lost connect reply is recovered through the exact transport state");
    }

    static void CheckApkDownloadQr()
    {
        const string url = "http://192.168.1.10:55001/0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef/Karina.apk";
        using (var stream = new MemoryStream())
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create((BitmapSource)QrPairingDialog.Render(url)));
            encoder.Save(stream);
            stream.Position = 0;
            using (var bitmap = new Bitmap(stream))
            {
                var decoded = new ZXing.BarcodeReader().Decode(bitmap);
                Check(decoded != null && decoded.Text == url, "APK download QR encodes an ordinary browser URL");
            }
        }
    }

    [STAThread]
    static int Main(string[] options)
    {
        if (options.Contains("wait")) { Thread.Sleep(15000); return 0; }
        try { Run().GetAwaiter().GetResult(); Console.WriteLine(count + " QR pairing checks passed."); return 0; }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    static async Task Run()
    {
        var session = new QrSession(); var another = new QrSession();
        Check(session.ServiceName != another.ServiceName && session.Password != another.Password && session.Password.Length == 32, "QR sessions have fresh cryptographic names and secrets");
        Check(session.Payload == "WIFI:T:ADB;S:" + session.ServiceName + ";P:" + session.Password + ";;", "QR payload uses the AOSP Android pairing format");
        bool decoded = true;
        for (int sample = 0; sample < 3; sample++)
        {
            var current = new QrSession();
            var image = (BitmapSource)QrPairingDialog.Render(current.Payload);
            using (var stream = new MemoryStream())
            {
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image)); encoder.Save(stream); stream.Position = 0;
                using (var bitmap = new Bitmap(stream))
                {
                    var reader = new ZXing.BarcodeReader { AutoRotate = true };
                    var result = reader.Decode(bitmap);
                    decoded &= result != null && result.Text == current.Payload;
                }
            }
        }
        Check(decoded, "Independent ZXing decoder reads the exact payload from generated QR images");
        CheckApkDownloadQr();
        await CheckManualWifi();
        var services = WirelessPairing.ParseServices("List of discovered mdns services\r\n" + session.ServiceName + " _adb-tls-pairing._tcp. 192.168.1.20:37123\nold _adb._tcp 192.168.1.20:5555\nbad _adb-tls-connect._tcp 999.1.1.1:42\nfull._adb-tls-connect._tcp. _adb-tls-connect._tcp 192.168.1.20:40000\n");
        Check(services.Count == 2 && services[0].Name == session.ServiceName && services[1].Name == "full", "mDNS parser handles suffixes and ignores invalid or legacy services");
        var calls = new List<string[]>();
        var engine = new WirelessPairing((args, token) =>
        {
            calls.Add(args);
            if (args[0] == "mdns") return Done("someone-else _adb-tls-pairing._tcp 192.168.1.30:12345\n" + session.ServiceName + " _adb-tls-pairing._tcp 192.168.1.20:37123\nother _adb-tls-connect._tcp 192.168.1.30:44000\nstale _adb-tls-connect._tcp 192.168.1.20:40000\nvalid _adb-tls-connect._tcp 192.168.1.20:40001\n");
            if (args[0] == "pair") return Done("Successfully paired to 192.168.1.20:37123");
            if (args[0] == "connect") return args[1].EndsWith(":40001") ? Done("connected to " + args[1]) : Done("cannot connect", 1);
            return Done("device\n");
        }, token => Task.FromResult(0));
        var paired = await engine.Pair(session, status => { }, CancellationToken.None);
        Check(paired.Connected && paired.Address == "192.168.1.20:40001", "QR flow pairs and verifies an actual ready TLS connection");
        Check(calls.Count(c => c[0] == "pair") == 1 && calls.First(c => c[0] == "pair")[2] == session.Password, "Only the matching QR service receives the session secret");
        Check(!calls.Any(c => c[0] == "connect" && c[1].StartsWith("192.168.1.30")), "Auto-connect does not target another phone in the same network");
        Check(calls.Any(c => c[0] == "connect" && c[1].EndsWith(":40000")) && calls.Any(c => c[0] == "connect" && c[1].EndsWith(":40001")), "Stale ports do not block trying the current connection port");
        calls.Clear();
        var manual = await engine.ConnectHost("192.168.1.20:37123", CancellationToken.None);
        Check(manual.Connected && !calls.Any(c => c[0] == "pair") && !calls.Any(c => c[0] == "connect" && c[1].StartsWith("192.168.1.30")), "Code pairing reuses only the matching phone connection service without pairing again");
        calls.Clear();
        var explicitEngine = new WirelessPairing((args, token) =>
        {
            calls.Add(args);
            if (args[0] == "pair") return Done("Successfully paired");
            if (args[0] == "connect") return Done("connected to " + args[1]);
            if (args[0] == "-s") return Done("device");
            return Done("mDNS unavailable", 1);
        }, token => Task.FromResult(0));
        var explicitPair = await explicitEngine.PairByCode("192.168.1.20:37123", "012345", "192.168.1.20:40001", CancellationToken.None);
        Check(explicitPair.Connected && explicitPair.Address == "192.168.1.20:40001" &&
              calls.Count == 3 && calls[0].SequenceEqual(new[] { "pair", "192.168.1.20:37123", "012345" }) &&
              calls[1].SequenceEqual(new[] { "connect", "192.168.1.20:40001" }) &&
              calls[2].SequenceEqual(new[] { "-s", "192.168.1.20:40001", "get-state" }),
              "Manual code pairing uses the two Android ports and verifies the connection without mDNS");
        var staleTimeout = new WirelessPairing((args, token) =>
        {
            if (args[0] == "mdns") return Done("stale _adb-tls-connect._tcp 192.168.1.20:40000\nvalid _adb-tls-connect._tcp 192.168.1.20:40001");
            if (args[0] == "connect" && args[1].EndsWith(":40000")) throw new TimeoutException();
            return Done(args[0] == "connect" ? "already connected to " + args[1] : "device");
        }, token => Task.FromResult(0));
        Check((await staleTimeout.ConnectHost("192.168.1.20:37123", CancellationToken.None)).Connected, "A timed-out stale port does not prevent the current Wi-Fi port from connecting");
        string scan = session.ServiceName + " _adb-tls-pairing._tcp 192.168.1.20:37123\n";
        const string alias = "adb-pixel8-abc._adb-tls-connect._tcp.";
        int discoveries = 0;
        var automatic = new WirelessPairing((args, token) =>
        {
            if (args[0] == "mdns")
            {
                if (++discoveries == 1) throw new TimeoutException();
                if (discoveries == 2) return Done("busy", 1);
                return Done(scan + "other _adb-tls-connect._tcp 192.168.1.20:40111\n");
            }
            if (args[0] == "pair") return Done("Successfully paired to " + args[1] + " [guid=adb-pixel8-abc]");
            if (args[0] == "devices") return Done("USB device\n192.168.1.20:40111 device\n" + alias + " device model:Pixel_8\n");
            throw new Exception("Unexpected connection attempt for an existing transport");
        }, token => Task.FromResult(0));
        var existing = await automatic.Pair(session, status => { }, CancellationToken.None);
        Check(discoveries == 3 && existing.Connected && existing.Serial == alias && existing.Address == null,
            "QR tolerates temporary discovery failures and selects the paired ADB alias even without a port");
        int pairAttempts = 0;
        var changed = new WirelessPairing((args, token) =>
        {
            if (args[0] == "mdns") return Done(scan + scan.Replace("37123", "37124") + "now _adb-tls-connect._tcp 192.168.1.20:40001");
            if (args[0] == "pair") { pairAttempts++; return args[1].EndsWith(":37124") ? Done("Successfully paired") : Done("failed", 1); }
            if (args[0] == "devices") return Done("192.168.1.20:40000 device\n192.168.1.20:40001 device\n");
            throw new Exception("Unexpected connection to a different transport");
        }, token => Task.FromResult(0));
        var changedResult = await changed.Pair(session, status => { }, CancellationToken.None);
        Check(changedResult.Connected && changedResult.Serial == "192.168.1.20:40001" && pairAttempts == 2,
            "QR refreshes a stale pairing port and reuses only the advertised ready endpoint");
        bool stoppedProbe = false;
        var racing = new WirelessPairing(async (args, token) =>
        {
            if (args[0] == "mdns") return Reply("old _adb-tls-connect._tcp 192.168.1.20:40000\nnew _adb-tls-connect._tcp 192.168.1.20:40001");
            if (args[0] == "devices") return Reply("192.168.1.20:40001 offline");
            if (args[0] == "connect" && args[1].EndsWith(":40000"))
            {
                try { await Task.Delay(Timeout.Infinite, token); }
                finally { stoppedProbe = token.IsCancellationRequested; }
            }
            return Reply(args[0] == "connect" ? "connected to " + args[1] : "device");
        }, token => Task.FromResult(0));
        var clock = Stopwatch.StartNew();
        var winner = await racing.ConnectHost("192.168.1.20:37123", CancellationToken.None, 1);
        Check(winner.Connected && winner.Address == "192.168.1.20:40001" && stoppedProbe && clock.ElapsedMilliseconds < 1500,
            "A working port wins promptly and cancels the stalled probe");
        int states = 0;
        var settling = new WirelessPairing((args, token) => Done(args[0] == "connect" ? "connected to " + args[1] : ++states == 1 ? "offline" : "device"), token => Task.FromResult(0));
        Check(await settling.Connect("192.168.1.20:40001", CancellationToken.None) && states == 2,
            "A briefly offline transport gets a second state check without another connect command");
        var offline = new WirelessPairing((args, token) => Done(args[0] == "connect" ? "connected to " + args[1] : "offline"), token => Task.FromResult(0));
        Check(!await offline.Connect("192.168.1.20:5555", CancellationToken.None), "A connect success message with an offline transport is not accepted");
        Check(WirelessPairing.WifiAddress("1: lo inet 127.0.0.1/8\n2: rmnet0 inet 10.1.1.8/24\n3: tun0 inet 10.9.1.1/24\n4: wlan0 inet 192.168.1.20/24 brd 192.168.1.255") == "192.168.1.20:5555", "USB to Wi-Fi chooses the Wi-Fi interface instead of VPN, mobile or loopback");
        bool noWifi = false;
        try { WirelessPairing.WifiAddress("2: rmnet0 inet 10.1.1.8/24"); } catch (InvalidOperationException) { noWifi = true; }
        Check(noWifi, "USB to Wi-Fi requires a Wi-Fi address");
        Check(WirelessPairing.ParseServices("ipv6 _adb-tls-connect._tcp [2001:db8::20]:40001").Single().Host == "[2001:db8::20]", "mDNS keeps IPv6 services available for pairing and connection");
        bool canceled = false; int pairCalls = 0;
        var waiting = new WirelessPairing((args, token) => { if (args[0] == "pair") pairCalls++; return Done("List of discovered mdns services\n"); }, token => Task.Delay(10, token));
        using (var source = new CancellationTokenSource(60))
        { try { await waiting.Pair(session, status => { }, source.Token); } catch (OperationCanceledException) { canceled = true; } }
        Check(canceled && pairCalls == 0, "Cancel stops discovery before any pairing attempt");
        int probes = 0, stopped = 0;
        using (var source = new CancellationTokenSource())
        {
            var cancelProbes = new WirelessPairing(async (args, token) =>
            {
                if (args[0] == "mdns") return Reply("one _adb-tls-connect._tcp 192.168.1.20:40000\ntwo _adb-tls-connect._tcp 192.168.1.20:40001");
                if (args[0] == "devices") return Reply("");
                if (++probes == 2) source.Cancel();
                try { await Task.Delay(Timeout.Infinite, token); }
                finally { Interlocked.Increment(ref stopped); }
                return Reply("");
            }, token => Task.Delay(10, token));
            canceled = false;
            try { await cancelProbes.ConnectHost("192.168.1.20:37123", source.Token); }
            catch (OperationCanceledException) { canceled = true; }
            Check(canceled && probes == 2 && stopped == 2, "Cancel stops both parallel port checks without reporting pairing success");
        }
        var pairedOnly = new WirelessPairing((args, token) => args[0] == "pair" ? Done("Successfully paired") : Done(session.ServiceName + " _adb-tls-pairing._tcp 192.168.1.20:37123"), token => Task.FromResult(0));
        Check(!(await pairedOnly.Pair(session, status => { }, CancellationToken.None)).Connected, "A missing connection service is reported as paired but not connected");
        bool failure = false;
        var denied = new WirelessPairing((args, token) => args[0] == "pair" ? Done("failed to pair") : Done(session.ServiceName + " _adb-tls-pairing._tcp 192.168.1.20:37123"), token => Task.FromResult(0));
        try { await denied.Pair(session, status => { }, CancellationToken.None); } catch (InvalidOperationException) { failure = true; }
        Check(failure, "A zero exit code alone cannot turn failed pairing into success");
        canceled = false; var elapsed = Stopwatch.StartNew();
        using (var source = new CancellationTokenSource(80))
        {
            try { await Commands.RunCancellable(typeof(PairingTests).Assembly.Location, 15000, source.Token, "wait"); }
            catch (OperationCanceledException) { canceled = true; }
        }
        Check(canceled && elapsed.ElapsedMilliseconds < 5000, "Cancel terminates the owned command promptly instead of leaving it waiting");
    }
}
