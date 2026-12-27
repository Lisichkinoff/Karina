using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

namespace Karina
{
    internal sealed class QrFileReceiver : IDisposable
    {
        static readonly TimeSpan InvitationLifetime = TimeSpan.FromMinutes(5);
        static readonly TimeSpan SessionIdleLimit = TimeSpan.FromMinutes(30);
        readonly object gate = new object();
        readonly string token = SecondScreenProtocol.Token();
        readonly TcpListener listener;
        readonly X509Certificate2 certificate;
        readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        readonly TransferHistory history;
        readonly IProgress<string> status;
        readonly IProgress<List<string>> received;
        readonly List<string> receivedFiles = new List<string>();
        string destination, secret;
        QrIncomingBatch incoming;
        List<LocalTransferItem> outgoing;
        string outgoingId;
        TcpClient sending;
        int disposed;

        internal string Code { get; private set; }
        internal IPEndPoint Endpoint { get; private set; }
        internal DateTime ExpiresUtc { get; private set; }
        internal Task Completion { get; private set; }
        internal bool IsPaired { get { lock (gate) return secret != null; } }
        internal bool HasOutgoing { get { lock (gate) return outgoing != null; } }

        internal QrFileReceiver(IPAddress address, string folder, TransferHistory history, IProgress<string> status, IProgress<List<string>> received)
        {
            destination = folder;
            this.history = history;
            this.status = status;
            this.received = received;
            certificate = CreateCertificate();
            listener = new TcpListener(address, 0);
            try { listener.Start(4); }
            catch { listener.Stop(); certificate.Dispose(); lifetime.Dispose(); throw; }
            Endpoint = (IPEndPoint)listener.LocalEndpoint;
            using (var hash = SHA256.Create())
            {
                string fingerprint = BitConverter.ToString(hash.ComputeHash(certificate.RawData)).Replace("-", "");
                Code = QrFileProtocol.Version + "|" + Endpoint.Address + "|" + Endpoint.Port + "|" + fingerprint + "|" + token;
            }
            ExpiresUtc = DateTime.UtcNow.Add(InvitationLifetime);
            lifetime.CancelAfter(InvitationLifetime);
            Completion = Task.Run(() => Serve());
        }

        internal void SetDestination(string folder) { lock (gate) destination = folder; }

        internal bool Queue(List<LocalTransferItem> items)
        {
            if (items.Count < 1 || items.Count > QrFileProtocol.MaxEntries) return false;
            foreach (var item in items)
                QrFileProtocol.ValidatePath(item.IsDirectory ? item.RelativeFolder : item.Name);
            lock (gate)
            {
                if (outgoing != null || disposed != 0) return false;
                outgoing = new List<LocalTransferItem>(items);
                outgoingId = Guid.NewGuid().ToString("N");
                return true;
            }
        }

        internal void CancelOutgoing()
        {
            TcpClient client;
            lock (gate)
            {
                outgoing = null;
                outgoingId = null;
                client = sending;
                sending = null;
            }
            if (client != null) client.Close();
        }

        static X509Certificate2 CreateCertificate()
        {
            using (var key = new RSACng(2048))
            {
                var request = new CertificateRequest("CN=Karina file transfer", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                DateTimeOffset now = DateTimeOffset.UtcNow;
                using (var signed = request.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(1)))
                {
                    // Schannel needs a key container for inbound TLS on .NET Framework.
                    string password = SecondScreenProtocol.Token();
                    byte[] pfx = signed.Export(X509ContentType.Pfx, password);
                    try { return new X509Certificate2(pfx, password, X509KeyStorageFlags.UserKeySet); }
                    finally { Array.Clear(pfx, 0, pfx.Length); }
                }
            }
        }

        void Serve()
        {
            using (lifetime.Token.Register(listener.Stop))
            {
                while (!lifetime.IsCancellationRequested)
                {
                    TcpClient client;
                    try { client = listener.AcceptTcpClient(); }
                    catch (SocketException) { if (lifetime.IsCancellationRequested) break; throw; }
                    catch (InvalidOperationException) { if (lifetime.IsCancellationRequested) break; throw; }
                    using (client)
                    using (lifetime.Token.Register(client.Close))
                    using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token))
                    using (var stopHandshake = deadline.Token.Register(client.Close))
                    {
                        deadline.CancelAfter(TimeSpan.FromSeconds(10));
                        bool authenticated = false;
                        try
                        {
                            client.ReceiveTimeout = client.SendTimeout = 45000;
                            client.NoDelay = true;
                            using (var stream = new SslStream(client.GetStream()))
                            {
                                stream.AuthenticateAsServer(certificate, false, SslProtocols.Tls12, false);
                                string version = QrFileProtocol.ReadAscii(stream, QrFileProtocol.Version.Length);
                                string credential = QrFileProtocol.ReadAscii(stream, 64);
                                int operation = QrFileProtocol.ReadByte(stream);
                                if (version != QrFileProtocol.Version) { QrFileProtocol.Ack(stream, false); continue; }
                                bool pairedNow = false;
                                if (operation == QrFileProtocol.Pair)
                                {
                                    string candidate = QrFileProtocol.ReadAscii(stream, 64);
                                    lock (gate)
                                    {
                                        if (SecondScreenProtocol.EqualToken(token, credential) && !SecondScreenProtocol.EqualToken(token, candidate) && candidate.All(IsHex))
                                        {
                                            // A lost pairing acknowledgement can only be retried by the original phone.
                                            if (secret == null) { secret = candidate; pairedNow = true; }
                                            authenticated = SecondScreenProtocol.EqualToken(secret, candidate);
                                        }
                                    }
                                }
                                else authenticated = (operation == QrFileProtocol.Upload || operation == QrFileProtocol.Download) &&
                                    SecondScreenProtocol.EqualToken(secret, credential);
                                if (!authenticated) { QrFileProtocol.Ack(stream, false); continue; }
                                stopHandshake.Dispose();
                                if (deadline.IsCancellationRequested) continue;
                                lifetime.CancelAfter(Timeout.Infinite);
                                if (pairedNow) Report(Localization.Text("Телефон подключён. Можно отправлять и получать файлы."));
                                QrFileProtocol.Ack(stream, true);
                                if (operation == QrFileProtocol.Upload)
                                {
                                    try { Receive(stream); }
                                    catch (InvalidDataException error)
                                    {
                                        Report(error.Message);
                                        stream.WriteByte(QrFileProtocol.Rejected);
                                        stream.Flush();
                                    }
                                }
                                if (operation == QrFileProtocol.Download) Send(stream, client);
                            }
                        }
                        catch (Exception error)
                        {
                            if (!(error is IOException || error is AuthenticationException || error is SocketException ||
                                error is ObjectDisposedException || error is OperationCanceledException || error is UnauthorizedAccessException || error is ArgumentException)) throw;
                            if (authenticated && !lifetime.IsCancellationRequested)
                            {
                                Trace.WriteLine(error);
                                Report(Localization.Text("Передача прервалась. Можно продолжить в этой сессии."));
                            }
                        }
                        finally
                        {
                            if (authenticated && !lifetime.IsCancellationRequested) lifetime.CancelAfter(SessionIdleLimit);
                        }
                    }
                }
            }
        }

        static bool IsHex(char value) { return value >= 'a' && value <= 'f' || value >= '0' && value <= '9'; }

        void Receive(Stream stream)
        {
            string id = QrFileProtocol.ReadAscii(stream, 32);
            int count = QrFileProtocol.ReadInt(stream);
            if (!id.All(IsHex) || count < 1 || count > QrFileProtocol.MaxEntries) throw new IOException("Invalid QR batch");
            if (incoming == null || incoming.Id != id)
            {
                if (incoming != null) incoming.Dispose();
                NotifyReceived();
                string folder;
                lock (gate) folder = destination;
                incoming = new QrIncomingBatch(id, count, folder);
            }
            if (incoming.Count != count) throw new IOException("QR transfer has changed");
            for (int index = 0; index < count; index++)
            {
                incoming.ReadEntry(stream, index, lifetime.Token, ReceivedFile);
                Report(string.Format(Localization.Text("Сохранено {0} из {1}."), incoming.Completed, count));
            }
            NotifyReceived();
        }

        void ReceivedFile(string path)
        {
            if (history != null) history.Add(new TransferHistoryEntry
            {
                DeviceName = Localization.Text("Android по QR-коду"), Wireless = true, LocalPath = path, State = "completed"
            });
            receivedFiles.Add(path);
        }

        void NotifyReceived()
        {
            if (receivedFiles.Count == 0) return;
            if (received != null) received.Report(new List<string>(receivedFiles));
            receivedFiles.Clear();
        }

        void Send(Stream stream, TcpClient client)
        {
            string batch;
            lock (gate)
            {
                batch = outgoingId;
                sending = client;
            }
            try { SendBatch(stream, batch); }
            catch (Exception error)
            {
                lock (gate)
                {
                    if (batch != outgoingId) return; // User canceled this batch.
                    if (!(error is InvalidDataException || error is FileNotFoundException ||
                        error is DirectoryNotFoundException || error is UnauthorizedAccessException)) throw;
                    outgoing = null;
                    outgoingId = null;
                }
                Report(error.Message);
            }
            finally { lock (gate) sending = null; }
        }

        void SendBatch(Stream stream, string id)
        {
            List<LocalTransferItem> files;
            lock (gate) files = id == outgoingId ? outgoing : null;
            QrFileProtocol.Ack(stream, files != null);
            if (files == null) return;
            QrFileProtocol.WriteAscii(stream, id);
            QrFileProtocol.WriteInt(stream, files.Count);
            var buffer = new byte[QrFileProtocol.ChunkSize];
            for (int index = 0; index < files.Count; index++)
            {
                lifetime.Token.ThrowIfCancellationRequested();
                var file = files[index];
                QrFileProtocol.WriteText(stream, file.IsDirectory ? file.RelativeFolder : file.Name);
                QrFileProtocol.WriteLong(stream, file.IsDirectory ? QrFileProtocol.DirectoryEntry : file.Bytes ?? -1);
                stream.Flush();
                int response = QrFileProtocol.ReadByte(stream);
                if (response == QrFileProtocol.Rejected)
                    throw new InvalidDataException(Localization.Text("Телефон отклонил файл: ") + file.Name);
                if (response == 0 && !file.IsDirectory) SendFile(stream, file, buffer);
                else if (response != 1) throw new IOException("Invalid QR file response");
                if (index + 1 < files.Count)
                    Report(string.Format(Localization.Text("Отправлено {0} из {1}."), index + 1, files.Count));
            }
            lock (gate)
            {
                if (id != outgoingId) return;
                outgoing = null;
                outgoingId = null;
            }
            Report(string.Format(Localization.Text("Отправлено {0} из {1}."), files.Count, files.Count));
        }

        void SendFile(Stream stream, LocalTransferItem file, byte[] buffer)
        {
            long offset = QrFileProtocol.ReadLong(stream);
            if (offset < 0) throw new IOException("Invalid QR resume position");
            byte[] fingerprint = offset == 0 ? null : QrFileProtocol.Read(stream, 32);
            using (var input = File.OpenRead(file.FullName))
            {
                if (file.Bytes.HasValue && input.Length != file.Bytes.Value) throw new InvalidDataException(Localization.Text("Конфликт версий. Файл изменился: ") + file.Name);
                bool resume = offset > 0 && offset <= input.Length && QrFileProtocol.PrefixHash(input, offset, buffer).SequenceEqual(fingerprint);
                if (!resume) input.Position = 0;
                stream.WriteByte(resume ? (byte)1 : (byte)0);
                int count;
                while ((count = input.Read(buffer, 0, buffer.Length)) != 0)
                {
                    lifetime.Token.ThrowIfCancellationRequested();
                    QrFileProtocol.WriteInt(stream, count);
                    stream.Write(buffer, 0, count);
                }
            }
            QrFileProtocol.WriteInt(stream, 0);
            stream.Flush();
            if (QrFileProtocol.ReadByte(stream) != 1) throw new IOException("QR file was not saved");
        }

        void Report(string message) { if (status != null) status.Report(message); }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            lifetime.Cancel();
            Completion.ContinueWith(task =>
            {
                if (incoming != null) incoming.Dispose();
                certificate.Dispose();
                lifetime.Dispose();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }
}
