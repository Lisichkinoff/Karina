using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Morror;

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
    static int Main()
    {
        try { Run().GetAwaiter().GetResult(); Console.WriteLine(count + " transfer checks passed."); return 0; }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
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

            File.Delete(blockAck);
            receiver.CheckOnNextPoll("TEST-PHONE");
            await receiver.Poll();
            Check(!File.Exists(item) && delivered.Count == 1 && Directory.GetFiles(receive).Length == 2,
                "A lost Android share acknowledgement is retried without saving the same file twice");
        }
        finally
        {
            receiver.Stop().GetAwaiter().GetResult();
            File.Delete(item);
            File.Delete(payload);
            File.Delete(blockAck);
        }
    }

    static async Task Run()
    {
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
        string destination = FileTransfer.NewLocalPath(targetFolder,entries[1].Name);
        await transfer.Pull(entries[1].Path,destination,CancellationToken.None);
        Check(File.ReadAllBytes(original).SequenceEqual(File.ReadAllBytes(destination)) && File.Exists(original), "Photo download preserves original bytes and leaves the phone source in place");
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
