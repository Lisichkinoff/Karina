using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Karina
{
    // adb 37.0.1 can return OKAY followed by FAIL + length + reason. Its CLI
    // interprets FAIL as a length and loses the reason ("protocol fault").
    internal static class AdbPairing
    {
        internal static async Task<CommandResult> Run(string adb, string[] args, CancellationToken token)
        {
            int port = 5037;
            string portSetting = Environment.GetEnvironmentVariable("ANDROID_ADB_SERVER_PORT");
            // Let adb handle custom server addresses and non-TCP sockets.
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ADB_SERVER_SOCKET")) ||
                !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ANDROID_ADB_SERVER_ADDRESS")) ||
                (!string.IsNullOrEmpty(portSetting) && (!int.TryParse(portSetting, out port) || port < 1 || port > 65535)))
                return await Commands.RunCancellable(adb, 25000, token, args);

            var start = await Commands.RunCancellable(adb, 8000, token, "start-server");
            if (start.ExitCode != 0) return start;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            using (var client = new TcpClient())
            using (timeout.Token.Register(client.Close))
            {
                timeout.CancelAfter(25000);
                try
                {
                    await client.ConnectAsync(IPAddress.Loopback, port);
                    var stream = client.GetStream();
                    string query = "host:pair:" + args[2] + ":" + args[1];
                    byte[] data = Encoding.ASCII.GetBytes(query.Length.ToString("X4", CultureInfo.InvariantCulture) + query);
                    await stream.WriteAsync(data, 0, data.Length);
                    return await ReadResponse(stream);
                }
                catch (Exception e)
                {
                    token.ThrowIfCancellationRequested();
                    if (timeout.IsCancellationRequested)
                        throw new TimeoutException(Localization.Text("Телефон не ответил вовремя. Проверьте подключение и повторите попытку."));
                    if (!(e is IOException || e is SocketException || e is ObjectDisposedException)) throw;
                    return new CommandResult { ExitCode = 1, Error = "ADB protocol fault: " + e.Message };
                }
            }
        }

        internal static async Task<CommandResult> ReadResponse(Stream stream)
        {
            string status = await Read(stream, 4);
            if (status == "OKAY") status = await Read(stream, 4);
            else if (status != "FAIL") throw new IOException("Invalid ADB status");
            bool failed = status == "FAIL";
            string header = failed ? await Read(stream, 4) : status;
            int length;
            if (!int.TryParse(header, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out length))
                throw new IOException("Invalid ADB response length");
            string message = await Read(stream, length);
            return new CommandResult { ExitCode = failed ? 1 : 0, Output = failed ? "" : message, Error = failed ? message : "" };
        }

        static async Task<string> Read(Stream stream, int count)
        {
            var bytes = new byte[count];
            int offset = 0;
            while (offset < count)
            {
                int n = await stream.ReadAsync(bytes, offset, count - offset);
                if (n == 0) throw new EndOfStreamException();
                offset += n;
            }
            return Encoding.UTF8.GetString(bytes);
        }
    }
}
