using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Karina;

class TransferTests
{
    static int count;
    static void Check(bool condition, string label) { if (!condition) throw new Exception(label); count++; Console.WriteLine("PASS " + label); }
    static bool Reject(Action action) { try { action(); return false; } catch (ArgumentException) { return true; } }
    static void MakePng(string path)
    {
        var pixels = new byte[16*12*4];
        for (int i=0; i<pixels.Length; i+=4) { pixels[i]=61; pixels[i+1]=180; pixels[i+2]=120; pixels[i+3]=255; }
        var image = BitmapSource.Create(16,12,96,96,PixelFormats.Bgra32,null,pixels,64);
        var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(image));
        using (var stream = File.Create(path)) png.Save(stream);
    }
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--wifi-budget")
        {
            var client = FolderSync.ExplorerBandwidth(args[1]);
            client.Charge(1048576, true, CancellationToken.None).GetAwaiter().GetResult();
            return client.Limit(true) == 1 && client.Limit(false) == 16 ? 0 : 1;
        }
        try { Run().GetAwaiter().GetResult(); Console.WriteLine(count + " transfer checks passed."); return 0; }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    static SslStream OpenQrClient(TcpClient client, string[] code, bool wrongPin = false)
    {
        client.ReceiveTimeout = client.SendTimeout = 4000;
        client.Connect(code[1], int.Parse(code[2]));
        var stream = new SslStream(client.GetStream(), false, (sender, certificate, chain, errors) =>
        {
            using (var hash = SHA256.Create())
                return !wrongPin && BitConverter.ToString(hash.ComputeHash(certificate.GetRawCertData())).Replace("-", "") == code[3];
        });
        try { stream.AuthenticateAsClient("Karina", null, SslProtocols.Tls12, false); return stream; }
        catch { stream.Dispose(); throw; }
    }

    static void QrHeader(Stream stream, string name, long size)
    {
        QrFileProtocol.WriteText(stream, name);
        QrFileProtocol.WriteLong(stream, size);
        stream.Flush();
    }

    static int QrAuthorize(Stream stream, string credential, int operation, string pairSecret = null)
    {
        QrFileProtocol.WriteAscii(stream, QrFileProtocol.Version + credential);
        stream.WriteByte((byte)operation);
        if (pairSecret != null) QrFileProtocol.WriteAscii(stream, pairSecret);
        stream.Flush();
        return QrFileProtocol.ReadByte(stream);
    }

    static void QrBatch(Stream stream, string id, int count)
    {
        QrFileProtocol.WriteAscii(stream, id);
        QrFileProtocol.WriteInt(stream, count);
    }

    static void QrData(Stream stream, byte[] bytes)
    {
        QrFileProtocol.WriteInt(stream, bytes.Length);
        QrFileProtocol.Write(stream, bytes);
        stream.Flush();
    }

    static void QrTransfers(string root)
    {
        string folder = Path.Combine(root, "qr-default"), chosen = Path.Combine(root, "qr-chosen");
        Directory.CreateDirectory(Path.Combine(chosen, "Album"));
        string original = Path.Combine(chosen, "Album", "Фото.bin");
        File.WriteAllText(original, "existing photo");
        var history = new TransferHistory(Path.Combine(root, "qr-history.jsonl"));
        using (var receiver = new QrFileReceiver(IPAddress.Loopback, folder, history, null, null))
        {
            string[] code = receiver.Code.Split('|');
            string secret = new string('a', 64), other = new string('b', 64), batch = Guid.NewGuid().ToString("N");
            bool pinRejected = false;
            using (var wrong = new TcpClient())
                try { using (OpenQrClient(wrong, code, true)) { } }
                catch (AuthenticationException) { pinRejected = true; }
            Check(pinRejected, "The QR transfer rejects a TLS certificate that does not match the scanned code");
            using (var wrong = new TcpClient())
            using (var stream = OpenQrClient(wrong, code))
            {
                Check(QrAuthorize(stream, other, QrFileProtocol.Pair, secret) == 0,
                    "A QR transfer with the wrong token is rejected without using the invitation");
            }
            using (var client = new TcpClient())
            using (var stream = OpenQrClient(client, code))
            {
                Check(QrAuthorize(stream, code[4], QrFileProtocol.Pair, secret) == 1, "The QR code pairs a phone over TLS without ADB");
            }
            using (var replay = new TcpClient())
            using (var stream = OpenQrClient(replay, code))
                Check(QrAuthorize(stream, code[4], QrFileProtocol.Pair, other) == 0, "A used QR invitation cannot pair another phone");
            receiver.SetDestination(chosen);
            using (var first = new TcpClient())
            using (var stream = OpenQrClient(first, code))
            {
                Check(QrAuthorize(stream, secret, QrFileProtocol.Upload) == 1, "The paired phone can send files without scanning again");
                QrBatch(stream, batch, 3);
                QrHeader(stream, "Album", QrFileProtocol.DirectoryEntry);
                if (QrFileProtocol.ReadByte(stream) != 1) throw new IOException();
            }
            using (var interrupted = new TcpClient())
            using (var stream = OpenQrClient(interrupted, code))
            {
                if (QrAuthorize(stream, secret, QrFileProtocol.Upload) != 1) throw new IOException();
                QrBatch(stream, batch, 3);
                QrHeader(stream, "Album", QrFileProtocol.DirectoryEntry);
                Check(QrFileProtocol.ReadByte(stream) == 1, "A reconnect acknowledges folders already saved in the batch");
                QrHeader(stream, "Album/Empty", QrFileProtocol.DirectoryEntry);
                Check(QrFileProtocol.ReadByte(stream) == 1, "A QR upload creates empty folders");
                QrHeader(stream, "Album/Фото.bin", -1);
                if (QrFileProtocol.ReadByte(stream) != 0 || QrFileProtocol.ReadLong(stream) != 0) throw new IOException();
                stream.WriteByte(0);
                QrData(stream, new byte[] { 1, 2, 3 });
                QrFileProtocol.WriteInt(stream, 2);
                stream.WriteByte(4);
                stream.Flush();
            }
            receiver.SetDestination(folder);
            using (var resumed = new TcpClient())
            using (var stream = OpenQrClient(resumed, code))
            using (var hash = SHA256.Create())
            {
                if (QrAuthorize(stream, secret, QrFileProtocol.Upload) != 1) throw new IOException();
                QrBatch(stream, batch, 3);
                QrHeader(stream, "Album", QrFileProtocol.DirectoryEntry);
                if (QrFileProtocol.ReadByte(stream) != 1) throw new IOException();
                QrHeader(stream, "Album/Empty", QrFileProtocol.DirectoryEntry);
                if (QrFileProtocol.ReadByte(stream) != 1) throw new IOException();
                QrHeader(stream, "Album/Фото.bin", -1);
                Check(QrFileProtocol.ReadByte(stream) == 0 && QrFileProtocol.ReadLong(stream) == 3 &&
                    QrFileProtocol.Read(stream, 32).SequenceEqual(hash.ComputeHash(new byte[] { 1, 2, 3 })),
                    "QR upload resumes at the last complete chunk with an exact checksum");
                Check(!File.Exists(Path.Combine(chosen, "Album (1)", "Фото.bin")), "Incomplete QR files are not visible at the destination");
                stream.WriteByte(1);
                QrData(stream, new byte[] { 4, 5 });
                QrFileProtocol.WriteInt(stream, 0);
                stream.Flush();
                if (QrFileProtocol.ReadByte(stream) != 1) throw new IOException();
            }
            var completed = history.Load().Single();
            Check(File.ReadAllText(original) == "existing photo" && Directory.Exists(Path.Combine(chosen, "Album (1)", "Empty")) &&
                completed.LocalPath == Path.Combine(chosen, "Album (1)", "Фото.bin") &&
                File.ReadAllBytes(completed.LocalPath).SequenceEqual(new byte[] { 1, 2, 3, 4, 5 }) && !Directory.Exists(folder),
                "A resumed upload preserves Unicode, folder structure, existing files and the original chosen destination");
            using (var repeated = new TcpClient())
            using (var stream = OpenQrClient(repeated, code))
            {
                if (QrAuthorize(stream, secret, QrFileProtocol.Upload) != 1) throw new IOException();
                QrBatch(stream, batch, 3);
                QrHeader(stream, "Album", QrFileProtocol.DirectoryEntry);
                if (QrFileProtocol.ReadByte(stream) != 1) throw new IOException();
                QrHeader(stream, "Album/Empty", QrFileProtocol.DirectoryEntry);
                if (QrFileProtocol.ReadByte(stream) != 1) throw new IOException();
                QrHeader(stream, "Album/Фото.bin", -1);
                Check(QrFileProtocol.ReadByte(stream) == 1 && history.Load().Length == 1 &&
                    Directory.GetFiles(Path.Combine(chosen, "Album (1)")).Length == 1,
                    "Retry after a lost final acknowledgement does not duplicate a saved QR file");
            }
            using (var invalid = new TcpClient())
            using (var stream = OpenQrClient(invalid, code))
            {
                if (QrAuthorize(stream, secret, QrFileProtocol.Upload) != 1) throw new IOException();
                QrBatch(stream, Guid.NewGuid().ToString("N"), 1);
                QrHeader(stream, "../escape.bin", 3);
                bool refused;
                try { refused = stream.ReadByte() == QrFileProtocol.Rejected; }
                catch (IOException) { refused = true; }
                Check(refused && !File.Exists(Path.Combine(root, "escape.bin")), "QR upload refuses paths outside the chosen folder");
            }

            string source = Path.Combine(root, "Outgoing");
            Directory.CreateDirectory(source);
            string fromPc = Path.Combine(source, "source.bin");
            File.WriteAllBytes(fromPc, new byte[] { 11, 12, 13, 14, 15 });
            int skipped;
            string depth = string.Join("/", Enumerable.Repeat("x", 31));
            Check(receiver.Queue(new List<LocalTransferItem> { new LocalTransferItem(fromPc, depth) }),
                "QR accepts exactly 32 path components");
            receiver.CancelOutgoing();
            bool tooDeep = false;
            try { receiver.Queue(new List<LocalTransferItem> { new LocalTransferItem(fromPc, depth + "/x") }); }
            catch (InvalidDataException error) { tooDeep = error.Message.Contains("source.bin"); }
            Check(tooDeep && !receiver.HasOutgoing && receiver.IsPaired, "A 33-part QR path is refused before sending and preserves pairing");
            Check(receiver.Queue(LocalTransferItem.Expand(new[] { source }, CancellationToken.None, out skipped, true)) && skipped == 0,
                "The same QR session queues files and folders from Windows");
            string outgoingId;
            using (var first = new TcpClient())
            using (var stream = OpenQrClient(first, code))
            {
                if (QrAuthorize(stream, secret, QrFileProtocol.Download) != 1 || QrFileProtocol.ReadByte(stream) != 1) throw new IOException();
                outgoingId = QrFileProtocol.ReadAscii(stream, 32);
                Check(QrFileProtocol.ReadInt(stream) == 2 && QrFileProtocol.ReadText(stream) == "Outgoing" &&
                    QrFileProtocol.ReadLong(stream) == QrFileProtocol.DirectoryEntry, "PC-to-Android download announces the root directory");
                QrFileProtocol.Ack(stream, true);
                if (QrFileProtocol.ReadText(stream) != "Outgoing/source.bin" || QrFileProtocol.ReadLong(stream) != 5) throw new IOException();
                stream.WriteByte(0);
                QrFileProtocol.WriteLong(stream, 0);
                stream.Flush();
                if (QrFileProtocol.ReadByte(stream) != 0 || QrFileProtocol.ReadInt(stream) != 5) throw new IOException();
                QrFileProtocol.Read(stream, 2);
            }
            using (var retry = new TcpClient())
            using (var stream = OpenQrClient(retry, code))
            using (var hash = SHA256.Create())
            {
                if (QrAuthorize(stream, secret, QrFileProtocol.Download) != 1 || QrFileProtocol.ReadByte(stream) != 1) throw new IOException();
                Check(QrFileProtocol.ReadAscii(stream, 32) == outgoingId && QrFileProtocol.ReadInt(stream) == 2,
                    "Interrupted PC-to-Android transfers keep their batch identity");
                QrFileProtocol.ReadText(stream);
                QrFileProtocol.ReadLong(stream);
                QrFileProtocol.Ack(stream, true);
                QrFileProtocol.ReadText(stream);
                QrFileProtocol.ReadLong(stream);
                stream.WriteByte(0);
                QrFileProtocol.WriteLong(stream, 2);
                QrFileProtocol.Write(stream, hash.ComputeHash(new byte[] { 11, 12 }));
                stream.Flush();
                Check(QrFileProtocol.ReadByte(stream) == 1 && QrFileProtocol.ReadInt(stream) == 3 &&
                    QrFileProtocol.Read(stream, 3).SequenceEqual(new byte[] { 13, 14, 15 }) && QrFileProtocol.ReadInt(stream) == 0,
                    "PC-to-Android retry sends only the suffix after the verified prefix");
                QrFileProtocol.Ack(stream, true);
            }
            using (var idle = new TcpClient())
            using (var stream = OpenQrClient(idle, code))
                Check(QrAuthorize(stream, secret, QrFileProtocol.Download) == 1 && QrFileProtocol.ReadByte(stream) == 0,
                    "A received PC batch is removed from the queue and the QR session stays open");
        }
    }

    static async Task AndroidShares(string runtime, string storage, string target)
    {
        string inbox = Path.Combine(storage, "share-inbox");
        string receive = Path.Combine(target, "android-shares");
        Directory.CreateDirectory(inbox);
        Directory.CreateDirectory(receive);
        string item = Path.Combine(inbox, "item.txt");
        string payload = Path.Combine(inbox, "payload");
        string blockAck = Path.Combine(inbox, "block-ack");
        string name = "Фото Android.jpg";
        string original = Path.Combine(receive, name);
        File.WriteAllText(original, "existing");
        byte[] bytes = { 0, 13, 10, 128, 255 };
        string id = "1730000000000-" + Guid.NewGuid().ToString("N") + "/000";
        using (var hash = SHA256.Create())
            File.WriteAllText(item, id + ":5:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(name)) + ":" + Convert.ToBase64String(hash.ComputeHash(bytes)));
        File.WriteAllBytes(payload, new byte[] { 0, 13, 10, 128, 0 });
        var delivered = new List<string>();
        var log = new List<string>();
        var receiver = new AndroidShareReceiver(Path.Combine(runtime, "adb.exe"), () => receive, delivered.AddRange, log.Add);
        try
        {
            await receiver.Poll();
            Check(File.Exists(item) && delivered.Count == 0 && log.Count == 1 && Directory.GetFiles(receive).Length == 1,
                "A corrupt Android share with the correct byte length is kept in the queue without publishing a partial file");

            File.WriteAllBytes(payload, bytes);
            File.WriteAllText(blockAck, "fixture");
            receiver.CheckOnNextPoll("TEST-PHONE");
            await receiver.Poll();
            Check(File.Exists(item) && delivered.Count == 1 && Path.GetFileName(delivered[0]) == "Фото Android (1).jpg" &&
                bytes.SequenceEqual(File.ReadAllBytes(delivered[0])) && File.ReadAllText(original) == "existing",
                "Android shares preserve binary data and Unicode filenames without overwriting existing files");

            Check(!await receiver.Drain(), "Update waits for the pending Android acknowledgement");
            await receiver.Stop();
            receiver = new AndroidShareReceiver(Path.Combine(runtime, "adb.exe"), () => receive, delivered.AddRange, log.Add);
            File.Delete(blockAck);
            await receiver.Poll();
            Check(!File.Exists(item) && delivered.Count == 1 && Directory.GetFiles(receive).Length == 2,
                "A receiver restart after lost acknowledgement does not duplicate the file");
            File.WriteAllText(blockAck, "fixture");
            using (var hash = SHA256.Create())
                File.WriteAllText(item, id + ":5:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(name)) + ":" + Convert.ToBase64String(hash.ComputeHash(bytes)));
            await receiver.Poll();
            File.Delete(delivered.Last());
            File.Delete(blockAck);
            receiver.CheckOnNextPoll("TEST-PHONE");
            await receiver.Poll();
            Check(delivered.Count == 3 && File.ReadAllBytes(delivered.Last()).SequenceEqual(bytes) && await receiver.Drain(),
                "A missing copy is downloaded again before acknowledgement");
        }
        finally
        {
            receiver.Stop().GetAwaiter().GetResult();
            File.Delete(item);
            File.Delete(payload);
            File.Delete(blockAck);
        }
    }

    static async Task Workspace(string runtime, string local, string remote, string fixture)
    {
        var token = CancellationToken.None;
        var adb = Path.Combine(runtime, "adb.exe");
        var transfer = new FileTransfer(adb, "TEST-PHONE");
        Check(Reject(() => FileTransfer.ManagedPath("/sdcard")) && Reject(() => FileTransfer.SharedPath("/sdcard/Android/data/secret"))
            && Reject(() => FileTransfer.ChildPath(remote, "../test")) && Reject(() => FileTransfer.ChildPath(remote, "a/b")),
            "File operations reject protected roots, private app data and injected paths");
        await transfer.Change("NewFolder", remote, null, token);
        File.WriteAllText(Path.Combine(fixture,"a.txt"), "a");
        await transfer.Change("RenameFile", remote + "/a.txt", remote + "/b.txt", token);
        await transfer.Change("CopyFile", remote + "/b.txt", remote + "/д'ень.pdf", token);
        await transfer.Change("NewFolder", remote + "/folder", null, token);
        await transfer.Change("MoveFile", remote + "/b.txt", remote + "/folder/b.txt", token);
        var found = (await transfer.Tree(remote, token)).Single(e => FileSearch.Matches(e, "*.PDF", 3, 1, 2, DateTime.Today.AddDays(-1), DateTime.Today));
        Check(!FileSearch.Matches(found, "", 4, 0, 100, null, null) && !FileSearch.Matches(found, "", 3, 2, 100, null, null)
            && File.Exists(Path.Combine(fixture,"folder","b.txt")), "Folder operations, recursive metadata, extension, size, date and document filters");
        await transfer.Change("DeleteFile", found.Path, null, token);
        Check(!File.Exists(Path.Combine(fixture,found.Name)), "Delete operates on the chosen shared entry");
        Directory.CreateDirectory(local);
        string state = local + "-rules", source = Path.Combine(local, "local.txt");
        string target = Path.Combine(fixture, "local.txt");
        File.WriteAllText(source, "from PC");
        var sync = new FolderSync(state);
        var pair = new FolderPair { Device = "TEST-PHONE", Phone = remote, Computer = local, Direction = 2, Changes = true, Automatic = true };
        sync.Add(pair);
        sync = new FolderSync(state);
        pair = sync.For(pair.Device).Single();
        await sync.Poll(adb, null, token);
        Check(File.Exists(target) && File.ReadAllText(target) == "from PC" && File.Exists(Path.Combine(local, "folder", "b.txt")) && sync.For("other").Length == 0,
            "Saved pairs auto-sync nested files in both directions for the right device: " + sync.Message(pair.Device));
        File.WriteAllText(source, "updated on PC");
        await sync.Poll(adb, null, token);
        Check(File.ReadAllText(target) == "from PC", "On-connect runs once per connection");
        await sync.Run(pair, transfer, token);
        Check(File.ReadAllText(target) == "updated on PC", "A PC-only change updates the checked phone revision: " + sync.Message(pair.Device));
        File.WriteAllText(target, "new phone version");
        await sync.Run(pair, transfer, token);
        Check(File.ReadAllText(source) == "new phone version", "A phone-only change updates the PC copy: " + sync.Message(pair.Device));
        File.WriteAllText(source, "PC edit");
        File.WriteAllText(target, "Android edit");
        await sync.Run(pair, transfer, token);
        Check(File.ReadAllText(source) == "PC edit" && File.ReadAllText(target) == "Android edit" && sync.Message(pair.Device).Contains("local.txt"),
            "Conflicting versions are reported without overwriting either side");
        File.Delete(source);
        await sync.Run(pair, transfer, token);
        Check(File.Exists(target) && File.ReadAllText(source) == "Android edit", "A deletion never deletes the other copy");
        // Change just the destination after the comparison and before publication.
        string agreed = await FileTransfer.LocalDigest(source, token);
        bool blocked = false;
        try
        {
            await transfer.Push(new LocalTransferItem(source, "") { SyncTarget = agreed }, remote, token,
                (sent, total) => { if (sent == 0) File.WriteAllText(target, "Android copy"); });
        }
        catch (IOException) { blocked = true; }
        Check(blocked && File.ReadAllText(target) == "Android copy", "The phone verifies the baseline again at rename time");
        blocked = false;
        try
        {
            await transfer.PullWithHistory(remote + "/local.txt", source, token, true,
                (copied, total) => { if (copied == 0) File.WriteAllText(source, "Another edit"); },
                null, null, null, agreed);
        }
        catch (IOException) { blocked = true; }
        Check(blocked && File.ReadAllText(source) == "Another edit", "A concurrent PC edit survives the download commit");
        File.WriteAllText(source, "Android edit");
        File.WriteAllText(target, "Android edit");
        string temp = Path.Combine(local, "draft.karina-" + Guid.NewGuid().ToString("N") + ".part");
        string userPart = "draft.karina-v1.part";
        File.WriteAllText(temp, "partial");
        File.WriteAllText(Path.Combine(local, userPart), "mine");
        DateTime sameTime = File.GetLastWriteTimeUtc(target);
        File.WriteAllText(target, "Android copy");
        File.SetLastWriteTimeUtc(target, sameTime);
        File.WriteAllText(source, "longer PC version");
        await sync.Run(pair, transfer, token);
        Check(File.ReadAllText(target) == "Android copy" && File.ReadAllText(source) == "longer PC version" &&
            sync.Message(pair.Device).Contains("local.txt"), "A same-size phone edit with preserved date cannot be overwritten");
        Check(File.ReadAllText(Path.Combine(fixture, userPart)) == "mine" && !File.Exists(Path.Combine(fixture, Path.GetFileName(temp))),
            "Only actual Karina temporary names are excluded from sync");
        File.Delete(temp);
        File.Delete(Path.Combine(local, userPart));
        File.Delete(Path.Combine(fixture, userPart));
        File.WriteAllText(source, "Android edit");
        await sync.Run(pair, transfer, token);
        Check(File.ReadAllText(source) == "Android copy", "An unchanged PC copy receives the verified phone edit");
        sameTime = File.GetLastWriteTimeUtc(source);
        File.WriteAllText(source, "Another edit");
        File.SetLastWriteTimeUtc(source, sameTime);
        File.WriteAllText(target, "larger phone version");
        await sync.Run(pair, transfer, token);
        Check(File.ReadAllText(source) == "Another edit" && File.ReadAllText(target) == "larger phone version" &&
            sync.Message(pair.Device).Contains("local.txt"), "A same-size PC edit with preserved date cannot be overwritten");
        File.WriteAllText(Path.Combine(state, pair.Id + ".json"), "{\"local.txt\":\"1:1|2:2\"}");
        await sync.Run(pair, transfer, token);
        Check(sync.Message(pair.Device).Contains("local.txt"), "Unverified legacy baselines cannot authorize replacements");
        File.WriteAllText(source, "Android edit");
        File.WriteAllText(Path.Combine(state, "rate.json"), "{bad");
        var recovered = new FolderSync(state);
        Check(recovered.For(pair.Device).Length == 1 && recovered.Bandwidth.Megabytes == 0, "Corrupt rate does not hide folder rules");
        recovered.Add(new FolderPair { Computer = local, Device = pair.Device, Phone = remote + "/extra" });
        File.WriteAllText(Path.Combine(state, "rate.json"), "[3,1]");
        recovered = new FolderSync(state);
        Check(recovered.For(pair.Device).Length == 2 && recovered.Bandwidth.Megabytes == 0, "Invalid rate falls back and new rules persist");
        recovered.DisableAutomatic(pair.Device);
        Check(!new FolderSync(state).For(pair.Device).Any(p => p.Automatic) && File.Exists(target), "Disabling automatic rules preserves copies across restart");
        pair.Changes = false;
        pair.Direction = 0;
        File.WriteAllText(target, "phone changed again");
        File.WriteAllText(Path.Combine(local, "stay.txt"), "PC only");
        await sync.Run(pair, transfer, token);
        Check(!File.Exists(Path.Combine(fixture, "stay.txt")) && File.ReadAllText(source) == "Android edit", "New-only and direction restrictions");
        var order = new List<string>();
        var queue = new TransferQueue(new[] { "one", "two", "three" }.Select(name => new TransferJob(name, 1,
            (ct, progress) => { order.Add(name); return Task.FromResult(0); })));
        queue.Prioritize(queue.Items.Last());
        await queue.Run(token, null, s => { });
        Check(string.Join(",", order) == "one,three,two", "Priority changes the next job only");
        sync.Bandwidth.Megabytes = 1;
        sync.SaveRate();
        var explorer = FolderSync.ExplorerBandwidth(state);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await explorer.Charge(1048576, true, token);
        Check(clock.ElapsedMilliseconds >= 950 && explorer.Limit(false) == 1, "Explorer applies the saved 1 MiB/s cap");
        sync.Bandwidth.Megabytes = 16;
        sync.SaveRate();
        sync.Bandwidth.SetStreaming(true);
        try
        {
            explorer.RefreshLimits();
            Check(explorer.Limit(true) == 4 && explorer.Limit(false) == 16, "Explorer follows the live wireless mirror cap");
            sync.Bandwidth.SetWifiCap(1);
            clock.Restart();
            var mainCharge = sync.Bandwidth.Charge(1048576, true, token);
            var childInfo = new System.Diagnostics.ProcessStartInfo(
                System.Reflection.Assembly.GetExecutingAssembly().Location, "--wifi-budget \"" + state + "\"")
                { UseShellExecute = false, CreateNoWindow = true };
            using (var child = System.Diagnostics.Process.Start(childInfo))
            {
                await mainCharge;
                bool done = await Task.Run(() => child.WaitForExit(6000));
                Check(done && child.ExitCode == 0 && clock.ElapsedMilliseconds >= 1900,
                    "Two processes share one Wi-Fi transfer budget while USB retains its manual limit");
            }
            sync.Bandwidth.Adaptive = false;
            Check(sync.Bandwidth.Limit(true) == 16, "Turning off stream priority restores the selected transfer rate");
            sync.Bandwidth.Adaptive = true;
            sync.Bandwidth.Megabytes = 1;
            sync.Bandwidth.SetWifiCap(4);
            Check(sync.Bandwidth.Limit(true) == 1, "A lower user limit always wins");
        }
        finally { sync.Bandwidth.SetStreaming(false); }
        explorer.RefreshLimits();
        Check(explorer.Limit(true) == 16, "Stopping the last wireless stream restores Explorer's saved limit");
        long second = System.Diagnostics.Stopwatch.Frequency;
        var intermittent = new WifiPriority();
        intermittent.Sample("down", second);
        intermittent.Sample("steady", 2 * second);
        intermittent.Sample("pressure", 3 * second);
        Check(intermittent.Limit(3 * second) == 4, "An isolated transmission delay after recovery leaves file traffic unchanged");
        for (int run = 0; run < 3; run++)
        {
            var controller = new WifiPriority();
            int minimum = 4;
            for (int time = 0; time < 600; time++)
            {
                int phase = time % 60;
                long now = time * second;
                string reason = phase < 8 ? (phase % 2 == 0 ? "pressure" : "down") :
                    phase < 10 ? "blocked" : phase == 14 ? "up" : "clear";
                int prior = controller.Limit(now);
                controller.Sample(reason, now);
                int cap = controller.Limit(now);
                minimum = Math.Min(minimum, cap);
                if (cap < 1 || cap > 4 || cap - prior > 1 || ((reason == "up" || reason == "down") && prior != cap))
                    throw new Exception("Invalid transition during Wi-Fi recovery");
            }
            Check(minimum == 1 && controller.Limit(600 * second) == 4, "Simulated 600-second pressure trace recovers without starving transfers");
            controller.Sample("blocked", 601 * second);
            Check(controller.Limit(615 * second) == 4, "An idle phone does not leave a stale reduced limit");
        }
        var bandwidth = new TransferBandwidth { Streaming = true };
        Check(bandwidth.Limit(true) == 4 && bandwidth.Limit(false) == 0, "Stream cap applies only to wireless copies");
        bandwidth.Megabytes = 1;
        transfer.Flow = new TransferFlow(bandwidth);
        var bytes = new byte[1048576];
        new Random(7).NextBytes(bytes);
        string binary = Path.Combine(fixture, "data.bin"), received = Path.Combine(local, "data.bin");
        File.WriteAllBytes(binary, bytes);
        var task = transfer.Pull(remote + "/data.bin", received, token);
        await Task.Delay(350);
        transfer.Flow.Paused = true;
        await Task.Delay(1100);
        Check(!task.IsCompleted && !File.Exists(received), "Paused transfer remains uncommitted");
        transfer.Flow.Paused = false;
        await task;
        Check(bytes.SequenceEqual(File.ReadAllBytes(received)) && await transfer.SameContent(remote + "/data.bin", received, token),
            "Binary transfer resumes intact and SHA-256 agrees");
        using (var cancel = new CancellationTokenSource(250))
        {
            bool canceled = false;
            try { await transfer.Pull(remote + "/data.bin", received + ".cancel", cancel.Token); }
            catch (OperationCanceledException) { canceled = true; }
            Check(canceled && !File.Exists(received + ".cancel") && !Directory.GetFiles(local, "*.part").Any(), "Cancellation removes partial data");
        }
        bandwidth.Megabytes = 0;
        var movie = new byte[] { 10, 13, 10, 26, 0, 255, 49, 10 };
        string clip = "Клип ' 01.MP4";
        File.WriteAllBytes(Path.Combine(fixture, clip), movie);
        string saved = Path.Combine(local, clip);
        await transfer.PullWithHistory(remote + "/" + clip, saved, token, false, null, null, 1);
        Check(File.ReadAllBytes(saved).SequenceEqual(movie), "Binary MP4 download preserves LF, CRLF and Ctrl-Z with stale gallery size");
        var sentClip = await transfer.Push(new LocalTransferItem(saved, ""), remote, token, null);
        Check(File.ReadAllBytes(Path.Combine(fixture, Path.GetFileName(sentClip.Path))).SequenceEqual(movie),
            "Binary MP4 upload preserves LF, CRLF and Ctrl-Z");
        long start, end;
        Check(VideoStream.ParseRange("bytes=-32", 100, out start, out end) && start == 68 && end == 99 &&
            VideoStream.ParseRange("bytes=4294967297-", 5000000000, out start, out end) && start == 4294967297 && end == 4999999999 &&
            !VideoStream.ParseRange("bytes=10-4", 100, out start, out end) &&
            !VideoStream.ParseRange("bytes=0-1,4-5", 100, out start, out end), "Video range handling supports suffixes and 64-bit seeks and rejects invalid ranges");
        File.WriteAllBytes(Path.Combine(fixture, clip), bytes);
        var video = new RemoteEntry { Name = clip, Path = remote + "/" + clip, Bytes = 1 };
        using (var stream = await transfer.OpenVideo(video, token))
        {
            Check(stream.Url.IsLoopback && !stream.Url.AbsoluteUri.Contains("sdcard"), "The player URL is local and does not expose the Android path");
            var head = WebRequest.CreateHttp(stream.Url);
            head.Proxy = null;
            head.Method = "HEAD";
            using (var response = await head.GetResponseAsync())
                Check(response.ContentLength == bytes.Length && response.Headers["Accept-Ranges"] == "bytes", "The player sees the current length and seek support");
            using (var pending = new TcpClient())
            {
                await pending.ConnectAsync(IPAddress.Loopback, stream.Url.Port);
                var part = WebRequest.CreateHttp(stream.Url);
                part.Proxy = null;
                part.AddRange(131069, 196609);
                using (var response = (HttpWebResponse)await part.GetResponseAsync())
                using (var data = new MemoryStream())
                {
                    await response.GetResponseStream().CopyToAsync(data);
                    Check(response.StatusCode == HttpStatusCode.PartialContent && response.Headers["Content-Range"] == "bytes 131069-196609/1048576" &&
                        data.ToArray().SequenceEqual(bytes.Skip(131069).Take(65541)), "Seek returns the exact unaligned video range while another connection is open");
                }
            }
            var invalid = WebRequest.CreateHttp(stream.Url);
            invalid.Proxy = null;
            invalid.AddRange(bytes.Length);
            bool rejected = false;
            try { using (await invalid.GetResponseAsync()) { } }
            catch (WebException e) { using (var response = (HttpWebResponse)e.Response) rejected = (int)response.StatusCode == 416; }
            Check(rejected, "Seeking past the video returns 416");
        }
        File.WriteAllBytes(Path.Combine(fixture, "read-error.mp4"), movie);
        bool readFailed = false;
        try { await transfer.Pull(remote + "/read-error.mp4", saved, token, true); } catch (IOException) { readFailed = true; }
        Check(readFailed && File.ReadAllBytes(saved).SequenceEqual(movie) && !Directory.GetFiles(local, "*.part").Any(),
            "A remote read error rejects even a full-length payload");
        File.WriteAllBytes(Path.Combine(fixture, "empty.bin"), new byte[0]);
        await transfer.Pull(remote + "/empty.bin", saved + ".empty", token);
        Check(new FileInfo(saved + ".empty").Length == 0, "Empty binary downloads strip the success flag");
        string corrupt = Path.Combine(fixture, "corrupt-in-transit.bin");
        try
        {
            using (var stream = File.Create(corrupt)) stream.SetLength(64L * 1024 * 1024);
            bool detected = false;
            try { await transfer.Pull(remote + "/corrupt-in-transit.bin", received, token, true); }
            catch (IOException error) { detected = error.Message.Contains("SHA-256"); }
            Check(detected && File.ReadAllBytes(received).SequenceEqual(bytes) && !Directory.GetFiles(local, "*.part").Any(),
                "A one-byte corruption at 64 MiB blocks replacement and removes temporary data");
        }
        finally { File.Delete(corrupt); }
    }

    static async Task RetryUploads(FileTransfer transfer, string historyPath, string local, string storage, string test)
    {
        string remote = "/sdcard/retry-" + test;
        string folder = Path.Combine(storage, "retry-" + test);
        var history = new TransferHistory(historyPath);
        var token = CancellationToken.None;
        foreach (int size in new[] { 0, 1024, 64 * 1024 * 1024, 64 * 1024 * 1024 + 1 })
        {
            string file = Path.Combine(local, "lost-ack-" + size);
            using (var output = File.Create(file)) output.SetLength(size);
            try { await transfer.Push(new LocalTransferItem(file, ""), remote, token, null); }
            catch (IOException) { }
            var failed = history.Load().First();
            Check(failed.State == "failed" && failed.UploadCommitAttempted && failed.UploadDigest != null,
                "Lost acknowledgement is recorded with source digest, bytes=" + size);
            await transfer.Retry(failed, token);
            Check(history.Load().First().State == "completed" && Directory.GetFiles(folder).Length == 1,
                "Retry verifies the committed file without duplicates, bytes=" + size);
            string final = Path.Combine(folder, Path.GetFileName(file));
            if (size == 1024)
            {
                File.WriteAllBytes(final, Enumerable.Repeat((byte)2, size).ToArray());
                bool conflict = false;
                try { await transfer.Retry(failed, token); } catch (IOException) { conflict = true; }
                Check(conflict && history.Load().First().State == "failed" && File.ReadAllBytes(final)[0] == 2,
                    "A different destination with the same length is never acknowledged");
                File.WriteAllBytes(final, new byte[size]);
                File.WriteAllBytes(file, Enumerable.Repeat((byte)1, size).ToArray());
                conflict = false;
                try { await transfer.Retry(failed, token); } catch (IOException) { conflict = true; }
                Check(conflict && history.Load().First().State == "failed" && File.ReadAllBytes(final)[0] == 0,
                    "Changed source cannot turn a lost acknowledgement into success");
                failed.UploadDigest = null;
                conflict = false;
                try { await transfer.Retry(failed, token); } catch (IOException) { conflict = true; }
                Check(conflict, "A legacy retry also compares bytes, not just length");
                transfer.KeepBoth = path => true;
                await transfer.Retry(failed, token);
                transfer.KeepBoth = null;
                Check(Directory.GetFiles(folder).Length == 2 && File.ReadAllBytes(final)[0] == 0,
                    "Explicit keep-both sends a fresh copy without changing the existing version");
                File.Delete(Directory.GetFiles(folder).Single(p => p != final));
            }
            File.Delete(file);
            File.Delete(final);
        }
        string before = Path.Combine(local, "lost-before-rename");
        File.WriteAllText(before, "new");
        try { await transfer.Push(new LocalTransferItem(before, ""), remote, token, null); }
        catch (IOException) { }
        var interrupted = history.Load().First();
        Check(interrupted.State == "failed" && !File.Exists(Path.Combine(folder, Path.GetFileName(before))), "Interrupted rename never publishes a partial file");
        await transfer.Retry(interrupted, token);
        Check(Directory.GetFiles(folder).Length == 1 && File.ReadAllText(Path.Combine(folder, Path.GetFileName(before))) == "new",
            "A retry before the rename completes the same operation");
    }

    static async Task Run()
    {
        string unicode = FileTransfer.SafeName(new string('a', 139) + "🌍" + new string('b', 22) + ".txt");
        Check(new UTF8Encoding(false, true).GetByteCount(unicode) <= 220 && unicode.EndsWith(".txt") && unicode.Contains("🌍"),
            "A shortened Unicode name retains complete characters and its extension");
        Check(StreamStats.FormatDuration(TimeSpan.FromSeconds(86399)) == "23:59:59" &&
            StreamStats.FormatDuration(TimeSpan.FromHours(24)) == "24:00:00" &&
            StreamStats.FormatDuration(TimeSpan.FromHours(25)) == "25:00:00", "Elapsed hours never wrap at midnight");
        string test = Guid.NewGuid().ToString("N");
        string basePath = AppDomain.CurrentDomain.BaseDirectory;
        string runtime = Path.Combine(basePath,"FakeRuntime"), storage = Path.Combine(runtime,"Storage");
        string remoteFolder = "/sdcard/DCIM/Camera/" + test;
        string sourceFolder = Path.Combine(storage,"DCIM","Camera",test), targetFolder = Path.Combine(basePath,"transfers-" + test);
        Directory.CreateDirectory(sourceFolder); Directory.CreateDirectory(targetFolder);
        string original = Path.Combine(sourceFolder,"Фото ' лето.png"); MakePng(original);
        File.Copy(original,Path.Combine(storage,"screenshot.png"),true);
        Directory.CreateDirectory(Path.Combine(sourceFolder,"Album"));
        var transfer = new FileTransfer(Path.Combine(runtime,"adb.exe"),"TEST-PHONE");
        await Workspace(runtime, Path.Combine(targetFolder, "pair"), "/sdcard/workspace-" + test, Path.Combine(storage, "workspace-" + test));
        QrTransfers(targetFolder);
        await AndroidShares(runtime, storage, targetFolder);
        Check(Reject(() => FileTransfer.SharedPath("/sdcard/../data")) && Reject(() => FileTransfer.SharedPath("/sdcardevil/file")) && Reject(() => FileTransfer.SharedPath("/sdcard/line\nfile")), "Remote paths stay in shared storage and reject traversal and control characters");
        Check(FileTransfer.ShellQuote("a'b") == "'a'\\''b'", "Android shell paths escape embedded quotes");
        var entries = await transfer.List(remoteFolder,CancellationToken.None);
        Check(entries.Count == 2 && entries[0].IsDirectory && entries[1].Name == "Фото ' лето.png", "File listing preserves Unicode and spaces and sorts directories first");
        Check(entries[0].Modified.HasValue && !entries[0].Bytes.HasValue &&
            entries[1].Bytes == new FileInfo(original).Length && entries[1].Modified.HasValue,
            "Android listing carries modification times and exact file sizes");
        var preview = await transfer.ReadPreview(entries[1].Path, CancellationToken.None);
        Check(preview != null && preview.SequenceEqual(File.ReadAllBytes(original)), "Photo preview reads the exact image without keeping a local original");
        Check(await transfer.ReadPreview(entries[1].Path, CancellationToken.None, 1) == null && await transfer.ReadPreview(remoteFolder + "/notes.txt", CancellationToken.None) == null, "Preview transfer respects its byte budget and skips non-images");
        var album = entries[0];
        Check(album.NeedsPreview && await transfer.ReadGalleryPreview(album, CancellationToken.None) == null, "Empty folders keep the folder icon");
        string albumPath = Path.Combine(sourceFolder, album.Name);
        Directory.CreateDirectory(Path.Combine(albumPath, "00"));
        File.Copy(original, Path.Combine(albumPath, "02.png"));
        Check((await transfer.ReadGalleryPreview(album, CancellationToken.None)).SequenceEqual(preview), "Folder cover skips subfolders and uses the first file");
        var jpeg = new JpegBitmapEncoder();
        using (var source = File.OpenRead(original)) jpeg.Frames.Add(BitmapFrame.Create(PhotoImages.Decode(source, true)));
        string frame = Path.Combine(storage, "preview.jpg");
        using (var output = File.Create(frame)) jpeg.Save(output);
        string videoName = "01 ' фильм.MP4";
        using (var stream = File.Create(Path.Combine(albumPath, videoName))) stream.SetLength(10 * 1024 * 1024);
        var video = (await transfer.List(album.Path, CancellationToken.None)).First(item => item.Name == videoName);
        var thumbnail = await transfer.ReadGalleryPreview(video, CancellationToken.None);
        Check(video.IsVideo && video.NeedsPreview && thumbnail.SequenceEqual(File.ReadAllBytes(frame)) &&
            (await transfer.ReadGalleryPreview(album, CancellationToken.None)).SequenceEqual(thumbnail),
            "Video and folder tiles request the first movie's JPEG even when the original exceeds 8 MiB");
        File.WriteAllBytes(Path.Combine(albumPath, "broken.mp4"), new byte[0]);
        Check(await transfer.ReadPreview(video.Path, CancellationToken.None, 1) == null &&
            await transfer.ReadPreview(album.Path + "/broken.mp4", CancellationToken.None) == null,
            "Unavailable or over-budget video previews fall back to icons");
        string destination = FileTransfer.NewLocalPath(targetFolder,entries[1].Name);
        await transfer.Pull(entries[1].Path,destination,CancellationToken.None);
        Check(File.ReadAllBytes(original).SequenceEqual(File.ReadAllBytes(destination)) && File.Exists(original), "Photo download preserves original bytes and leaves the phone source in place");
        string quickTarget = Path.Combine(targetFolder, "quick.png"), staleTarget = Path.Combine(targetFolder, "stale.png");
        string statLog = Path.Combine(sourceFolder, "track-stat");
        File.WriteAllText(statLog, "");
        await transfer.ReadPreview(entries[1].Path, CancellationToken.None, 8 * 1024 * 1024, entries[1].Bytes);
        await transfer.PullWithHistory(entries[1].Path, quickTarget, CancellationToken.None, false, null, null, entries[1].Bytes);
        Check(new FileInfo(statLog).Length == 0 && File.ReadAllBytes(quickTarget).SequenceEqual(File.ReadAllBytes(original)),
            "Gallery previews and downloads skip the ADB stat when the listing size is current");
        await transfer.PullWithHistory(entries[1].Path, staleTarget, CancellationToken.None, false, null, null, 1);
        Check(File.ReadAllLines(statLog).Length == 1 && File.ReadAllBytes(staleTarget).SequenceEqual(File.ReadAllBytes(original)),
            "A stale listing size triggers a size verification before saving a download");
        File.Delete(statLog);
        string next = FileTransfer.NewLocalPath(targetFolder,entries[1].Name);
        Check(next != destination && Path.GetFileName(next).Contains("(1)"), "Repeated clipboard copies receive a new local filename");
        bool existing = false;
        try { await transfer.Pull(entries[1].Path,destination,CancellationToken.None); } catch (IOException) { existing = true; }
        Check(existing && File.ReadAllBytes(original).SequenceEqual(File.ReadAllBytes(destination)), "A local file is not overwritten without explicit replacement");
        string historyPath = Path.Combine(targetFolder, "history.jsonl");
        var fixture = new Device { Serial = "TEST-PHONE", Model = "History fixture" };
        var tracked = new FileTransfer(Path.Combine(runtime, "adb.exe"), fixture, new TransferHistory(historyPath));
        try { await tracked.Pull(entries[1].Path, destination, CancellationToken.None); } catch (IOException) { }
        var failure = new TransferHistory(historyPath).Load().Single();
        Check(failure.CanRetry && failure.DeviceName == fixture.Model && failure.LocalPath == destination,
            "A failed download persists its source device and destination for retry");
        await tracked.Retry(failure, CancellationToken.None);
        var retried = new TransferHistory(historyPath).Load().Single();
        Check(retried.State == "completed" && retried.LocalPath != destination && File.Exists(destination) &&
            File.ReadAllBytes(retried.LocalPath).SequenceEqual(File.ReadAllBytes(original)),
            "A retry replaces the failed history entry and does not overwrite the existing download");
        string historyUpload = Path.Combine(targetFolder, "history-upload.txt");
        File.WriteAllText(historyUpload, "upload from history fixture");
        var historyReceipt = await tracked.Push(historyUpload, CancellationToken.None);
        var newest = new TransferHistory(historyPath).Load().First();
        Check(newest.ToPhone && newest.State == "completed" && newest.RemotePath == historyReceipt.Path,
            "A completed upload persists the verified Android destination");
        await RetryUploads(tracked, historyPath, targetFolder, storage, test);
        bool partialFailed = false; string failed = Path.Combine(targetFolder,"failed.png");
        File.Copy(original, Path.Combine(sourceFolder, "fail.png"));
        try { await transfer.Pull(remoteFolder + "/fail.png",failed,CancellationToken.None); } catch (IOException) { partialFailed = true; }
        Check(partialFailed && !File.Exists(failed) && !Directory.GetFiles(targetFolder,"*.part").Any(), "Failed downloads remove their own partial file");
        var receipt = await transfer.Push(destination,CancellationToken.None);
        var inboxReceipt = await transfer.Push(new LocalTransferItem(destination, ""), FileTransfer.AndroidInbox, CancellationToken.None, null);
        string inboxFile = Path.Combine(storage, "Android", "media", "ru.morror.monitor", "KarinaInbox", Path.GetFileName(inboxReceipt.Path));
        Check(inboxReceipt.Path.StartsWith("/storage/emulated/10/Android/media/ru.morror.monitor/KarinaInbox/", StringComparison.Ordinal) &&
            inboxReceipt.MediaUri == null && File.ReadAllBytes(inboxFile).SequenceEqual(File.ReadAllBytes(destination)),
            "The Karina inbox receives verified files without adding a gallery entry");
        string pushed = receipt.Path;
        string pushedLocal = Path.Combine(storage,pushed.Substring(8).Replace('/',Path.DirectorySeparatorChar));
        Check(pushed.StartsWith("/sdcard/Pictures/Karina/") && File.ReadAllBytes(pushedLocal).SequenceEqual(File.ReadAllBytes(original)), "Photo upload lands in Pictures/Karina with exact bytes");
        string pushedAgain = (await transfer.Push(destination,CancellationToken.None)).Path;
        Check(pushedAgain != pushed && File.Exists(pushedLocal), "Repeated uploads do not replace an existing phone file");
        string rejectedPhoto = Path.Combine(targetFolder,"fail-send-" + test + ".png"); File.Copy(original,rejectedPhoto);
        int before = Directory.GetFiles(Path.Combine(storage,"Pictures","Karina")).Length;
        bool uploadFailed = false;
        try { await transfer.Push(rejectedPhoto,CancellationToken.None); } catch (IOException) { uploadFailed = true; }
        Check(uploadFailed && Directory.GetFiles(Path.Combine(storage,"Pictures","Karina")).Length == before && File.Exists(pushedLocal), "Failed upload cleans only its newly created partial destination");
        string textFile = Path.Combine(targetFolder,"notes.txt"); File.WriteAllText(textFile,"test");
        Check((await transfer.Push(textFile,CancellationToken.None)).Path.StartsWith("/sdcard/Download/Karina/"), "Other file types land in Download/Karina");
        Check(receipt.Bytes == new FileInfo(original).Length && receipt.MediaUri == "content://media/external/file/42", "Verified upload reports actual size and an indexed Android media URI");
        await transfer.OpenOnPhone(receipt,CancellationToken.None);
        string shortPhoto = Path.Combine(targetFolder,"short-send-" + test + ".png"); File.Copy(original,shortPhoto);
        before = Directory.GetFiles(Path.Combine(storage,"Pictures","Karina")).Length;
        bool shortFailed = false;
        try { await transfer.Push(shortPhoto,CancellationToken.None); } catch (IOException) { shortFailed = true; }
        Check(shortFailed && Directory.GetFiles(Path.Combine(storage,"Pictures","Karina")).Length == before, "An ADB success with an incomplete remote file is rejected and cleaned up");
        string noIndex = Path.Combine(targetFolder,"no-index-" + test + ".png"); File.Copy(original,noIndex);
        var noIndexReceipt = await transfer.Push(noIndex,CancellationToken.None);
        Check(noIndexReceipt.MediaUri == null && File.Exists(Path.Combine(storage,noIndexReceipt.Path.Substring(8).Replace('/',Path.DirectorySeparatorChar))), "Unavailable gallery indexing preserves the delivered file without claiming it can be opened automatically");
        string slowSource = Path.Combine(targetFolder, "slow-transfer-" + test + ".bin");
        File.WriteAllBytes(slowSource, new byte[1024 * 1024]);
        var sentBytes = new List<long>();
        var slowUpload = await transfer.Push(new LocalTransferItem(slowSource, ""), remoteFolder, CancellationToken.None,
            (sent, total) => { if (total == 1024 * 1024) sentBytes.Add(sent); });
        var downloadedBytes = new List<long>();
        await transfer.Pull(slowUpload.Path, Path.Combine(targetFolder, "slow-result.bin"), CancellationToken.None, false,
            (received, total) => { if (total == 1024 * 1024) downloadedBytes.Add(received); });
        Check(sentBytes.Any(bytes => bytes > 0 && bytes < 1024 * 1024) && downloadedBytes.Any(bytes => bytes > 0 && bytes < 1024 * 1024),
            "Uploads and downloads report intermediate byte counts while ADB is still running");
        var sameName = await transfer.Push(new LocalTransferItem(slowSource, ""), remoteFolder, CancellationToken.None, null);
        Check(slowUpload.Path == remoteFolder + "/" + Path.GetFileName(slowSource) && sameName.Path != slowUpload.Path,
            "A selected phone folder keeps the original filename and handles collisions");
        string preferences = Path.Combine(targetFolder, "folder-preferences");
        TransferFolderDialog.Remember("fixture-one", remoteFolder, preferences);
        Check(TransferFolderDialog.Read("fixture-one", preferences) == remoteFolder && TransferFolderDialog.Read("fixture-two", preferences) == "",
            "The remembered destination is stored independently for each Android device");
        TransferFolderDialog.Remember("fixture-one", "", preferences);
        Check(TransferFolderDialog.Read("fixture-one", preferences) == "", "Selecting automatic destination clears the remembered folder");
        string screenshot = await transfer.Screenshot(targetFolder,CancellationToken.None);
        Check(File.ReadAllBytes(screenshot).SequenceEqual(File.ReadAllBytes(original)), "Screenshot capture carries raw PNG bytes without text encoding corruption");
        bool picture;
        var data = ClipboardTransfer.FileData(destination,out picture);
        Check(picture && data.GetDataPresent(DataFormats.Bitmap) && data.GetDataPresent("PNG") && data.GetDataPresent(DataFormats.FileDrop), "Image payload contains bitmap, PNG and file-paste formats without writing the system clipboard");
        var bitmap = (BitmapSource)data.GetData(DataFormats.Bitmap);
        Check(bitmap.PixelWidth == 16 && bitmap.PixelHeight == 12, "Clipboard image preserves pixel dimensions");
        var pngOnly = new DataObject();
        var pngStream = new MemoryStream(File.ReadAllBytes(original)); pngStream.Position = pngStream.Length;
        pngOnly.SetData("PNG",pngStream);
        var browserImage = ClipboardTransfer.ReadImage(pngOnly);
        Check(browserImage != null && browserImage.PixelWidth == 16 && pngStream.Position == pngStream.Length, "Browser PNG-only clipboard images decode even when the stream position is at its end");
        var mimePng = new DataObject(); mimePng.SetData("image/png",File.ReadAllBytes(original));
        Check(ClipboardTransfer.ReadImage(mimePng).PixelHeight == 12, "PNG byte-array clipboard data is accepted without CF_BITMAP");
        Check(ClipboardTransfer.ReadImage(new DataObject(DataFormats.Text,"https://example.com/photo.png")) == null, "An image URL is not mistaken for image pixels or downloaded silently");
        var fileOnly = ClipboardTransfer.FileData(textFile,out picture);
        Check(!picture && fileOnly.GetDataPresent(DataFormats.FileDrop), "Non-image files support paste into file-aware Windows applications");
        Check(FileTransfer.SafeName("CON.png") == "_CON.png" && !FileTransfer.SafeName("../a:?.png").Contains("/"), "Android filenames are made valid for Windows without path traversal");
        using (var canceled = new CancellationTokenSource())
        {
            canceled.Cancel(); bool stopped = false;
            try { await transfer.Pull(entries[1].Path,Path.Combine(targetFolder,"canceled.png"),canceled.Token); } catch (OperationCanceledException) { stopped = true; }
            Check(stopped && !File.Exists(Path.Combine(targetFolder,"canceled.png")), "Cancellation prevents a new transfer from creating a destination file");
        }
    }
}
