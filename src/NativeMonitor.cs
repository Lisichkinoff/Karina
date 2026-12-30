using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Karina
{
    public static class MonitorWire
    {
        public const int MaximumPacket = 4*1024*1024;
        public static byte[] Header(int type,int size,long pts)
        {
            if(size<0 || size>MaximumPacket-9) throw new IOException(Localization.Text("Слишком большой пакет монитора."));
            byte[] b=new byte[13];uint length=(uint)(size+9);
            for(int i=0;i<4;i++) b[i]=(byte)(length>>(24-8*i));b[4]=(byte)type;
            for(int i=0;i<8;i++) b[i+5]=(byte)((ulong)pts>>(56-8*i));return b;
        }
        public static async Task<byte[]> Read(Stream stream,int count,CancellationToken cancellation)
        {
            if(count<0 || count>MaximumPacket) throw new IOException(Localization.Text("Недопустимый размер пакета."));
            byte[] bytes=new byte[count];for(int offset=0;offset<count;) { int n=await stream.ReadAsync(bytes,offset,count-offset,cancellation).ConfigureAwait(false);if(n==0)throw new EndOfStreamException();offset+=n; }return bytes;
        }
        public static int Length(byte[] b) { long n=((long)b[0]<<24)|((long)b[1]<<16)|((long)b[2]<<8)|b[3];if(n<9 || n>MaximumPacket)throw new IOException(Localization.Text("Недопустимый размер пакета."));return (int)n; }
    }
    // FFmpeg writes one encoded H.264 access unit per AVI video chunk.
    // The length lets us send the frame immediately, without reading the next frame.
    internal sealed class MonitorVideoReader
    {
        readonly Stream stream;
        bool started;
        internal MonitorVideoReader(Stream stream) { this.stream = stream; }

        internal async Task<byte[]> ReadFrame(CancellationToken cancellation)
        {
            if (!started)
            {
                byte[] riff = await MonitorWire.Read(stream, 12, cancellation).ConfigureAwait(false);
                if (Tag(riff, 0) != "RIFF" || Tag(riff, 8) != "AVI ")
                    throw new IOException(Localization.Text("Кодировщик вернул неизвестный формат видео."));

                while (true)
                {
                    byte[] header = await MonitorWire.Read(stream, 8, cancellation).ConfigureAwait(false);
                    uint length = BitConverter.ToUInt32(header, 4);
                    if (Tag(header, 0) == "LIST" && length >= 4)
                    {
                        byte[] kind = await MonitorWire.Read(stream, 4, cancellation).ConfigureAwait(false);
                        if (Tag(kind, 0) == "movi") break;
                        length -= 4;
                    }
                    if (length > 65536) throw new IOException(Localization.Text("Заголовок видео слишком большой."));
                    await MonitorWire.Read(stream, (int)(length + (length & 1)), cancellation).ConfigureAwait(false);
                }
                started = true;
            }
            while (true)
            {
                byte[] header = await MonitorWire.Read(stream, 8, cancellation).ConfigureAwait(false);
                uint length = BitConverter.ToUInt32(header, 4);
                if (Tag(header, 0) != "00dc" || length > MonitorWire.MaximumPacket - 9)
                    throw new IOException(Localization.Text("Кодировщик вернул недопустимый видеокадр."));
                if (length == 0) continue;
                byte[] frame = await MonitorWire.Read(stream, (int)length, cancellation).ConfigureAwait(false);
                if ((length & 1) != 0) await MonitorWire.Read(stream, 1, cancellation).ConfigureAwait(false);
                return frame;
            }
        }

        static string Tag(byte[] bytes, int offset) { return Encoding.ASCII.GetString(bytes, offset, 4); }
        internal static bool HasNal(byte[] frame, int type)
        {
            for (int i = 2; i + 1 < frame.Length; i++)
                if (frame[i] == 1 && frame[i - 1] == 0 && frame[i - 2] == 0 && (frame[i + 1] & 31) == type)
                    return true;
            return false;
        }
    }

    internal sealed class MonitorVideoQueue : IDisposable
    {
        const int MaxFrames = 3;
        readonly Queue<Tuple<byte[], long>> pending = new Queue<Tuple<byte[], long>>();
        readonly SemaphoreSlim ready = new SemaphoreSlim(0, 1);
        bool needsKeyframe = true;
        int restartRate;
        long discarded;
        internal long Discarded { get { lock (pending) return discarded; } }

        internal void Add(byte[] frame, long timestamp)
        {
            lock (pending)
            {
                if (pending.Count >= MaxFrames)
                {
                    discarded += pending.Count;
                    pending.Clear();
                    needsKeyframe = true;
                }
                // A delta picture may reference any of the discarded pictures.
                if (needsKeyframe && !MonitorVideoReader.HasNal(frame, 5)) { discarded++; return; }
                needsKeyframe = false;
                pending.Enqueue(Tuple.Create(frame, timestamp));
                if (ready.CurrentCount == 0) ready.Release();
            }
        }

        internal void Reset(int rate=0)
        {
            lock(pending)
            {
                discarded+=pending.Count;
                pending.Clear();
                needsKeyframe=true;
                if(rate>0)
                {
                    restartRate=rate;
                    if(ready.CurrentCount==0)ready.Release();
                }
            }
        }

        internal async Task Send(Func<byte[], long, Task> send, CancellationToken cancellation, Func<int,Task> restart=null)
        {
            while (true)
            {
                await ready.WaitAsync(cancellation).ConfigureAwait(false);
                while (!cancellation.IsCancellationRequested)
                {
                    Tuple<byte[], long> frame;
                    // Only this writer can reset Android's decoder. Any old frame
                    // already in flight must finish before the reset reaches it.
                    int rate;
                    lock (pending)
                    {
                        rate=restartRate;
                        restartRate=0;
                        if(rate==0 && pending.Count==0)break;
                        frame=rate==0?pending.Dequeue():null;
                    }
                    if(rate!=0)await restart(rate).ConfigureAwait(false);
                    else await send(frame.Item1, frame.Item2).ConfigureAwait(false);
                }
            }
        }

        public void Dispose() { ready.Dispose(); }
    }

    public sealed class NativeMonitorEncoder : IDisposable
    {
        Process process;
        readonly StringBuilder firstLines=new StringBuilder();
        readonly Queue<string> recentLines=new Queue<string>();
        int recentChars;
        bool omitted;
        int? exitCode;

        // Preserve the first failure and the final diagnostic chain, even if a
        // driver floods stderr. StreamDiagnostics limits one entry to 20k chars.
        internal void RecordError(string text)
        {
            if(string.IsNullOrWhiteSpace(text))return;
            string line=text.Length>4000?text.Substring(0,2000)+" … "+text.Substring(text.Length-2000):text;
            lock(recentLines)
            {
                if(firstLines.Length<4096){firstLines.AppendLine(line);return;}
                recentLines.Enqueue(line);recentChars+=line.Length+2;
                while(recentChars>10000)
                {
                    recentChars-=recentLines.Dequeue().Length+2;
                    omitted=true;
                }
            }
        }
        public string LastError
        {
            get
            {
                lock(recentLines)
                    return (firstLines.ToString()+(omitted?"[…]\n":"")+string.Join("\n",recentLines)).Trim();
            }
        }
        internal string Diagnostic
        {
            get { return (exitCode.HasValue?"FFmpeg exit "+exitCode.Value:"FFmpeg")+"\n"+LastError; }
        }
        public static string[] EncoderArguments(string codec)
        {
            if(codec=="nvenc")return new[]{"-c:v","h264_nvenc","-preset","p1","-tune","ull","-zerolatency","1","-delay","0","-rc-lookahead","0","-rc","cbr"};
            if(codec=="amf")return new[]{"-c:v","h264_amf","-usage","ultralowlatency","-quality","speed","-rc","cbr","-async_depth","1"};
            if(codec=="qsv")return new[]{"-c:v","h264_qsv","-preset","veryfast","-async_depth","1","-look_ahead","0"};
            if(codec=="openh264")return new[]{"-c:v","libopenh264","-profile:v","constrained_baseline"};
            if(codec=="mf-hw")return new[]{"-c:v","h264_mf","-hw_encoding","1","-scenario","display_remoting","-rate_control","cbr"};
            if(codec=="mf-sw")return new[]{"-c:v","h264_mf","-hw_encoding","0","-scenario","display_remoting","-rate_control","cbr"};
            throw new ArgumentException(Localization.Text("Неизвестный кодировщик."));
        }
        public static async Task<string> Select(string executable,CancellationToken cancellation,int width=1920,int height=1080,int fps=60)
        {
            var codec=await Probe(executable,cancellation,width,height,fps,null,null).ConfigureAwait(false);
            if(codec==null)throw new IOException(Localization.Text("Не найден рабочий H.264-кодировщик."));
            return codec;
        }

        static string InputFormat(List<string> args,string codec,MonitorCapture.Gpu gpu)
        {
            if(gpu==null)return codec=="openh264"?"format=yuv420p":"format=nv12";
            args.AddRange(new[]{"-init_hw_device","d3d11va=adapter:"+gpu.Index,"-filter_hw_device","adapter"});
            return "format=nv12,hwupload"+(codec=="qsv"?",hwmap=derive_device=qsv,format=qsv":"");
        }

        internal static async Task<string> Probe(string executable,CancellationToken cancellation,int width,int height,int fps,string preferred,MonitorCapture.Gpu gpu)
        {
            MonitorResolution.Validate(width,height,fps);
            var choices=preferred==null?new[]{"nvenc","amf","qsv","mf-hw","mf-sw","openh264"}:
                preferred=="cpu"?new[]{"mf-sw","openh264"}:new[]{preferred};
            foreach(string codec in choices)
            {
                var args=new List<string>{"-hide_banner","-loglevel","error","-nostdin"};
                string filter=InputFormat(args,codec,gpu);
                int frames=fps>60?fps:3;
                if(fps>60)args.AddRange(new[]{"-loglevel","info","-benchmark"});
                args.AddRange(new[]{"-f","lavfi","-i",(fps>60?"testsrc2=s=":"color=black:s=")+width+"x"+height+":r="+fps,
                    "-frames:v",frames.ToString(),"-vf",filter});
                args.AddRange(EncoderArguments(codec));args.AddRange(VideoArguments(width,height,fps));args.AddRange(new[]{"-f","null","-"});
                try
                {
                    var result=await Commands.RunCancellable(executable,8000,cancellation,args.ToArray()).ConfigureAwait(false);
                    if(result.ExitCode!=0)continue;
                    if(fps<=60)return codec;
                    var match=System.Text.RegularExpressions.Regex.Match(result.Error,@"rtime=([0-9.]+)s");
                    double elapsed;
                    if(double.TryParse(match.Groups[1].Value,System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture,out elapsed) && elapsed<=1.0)return codec;
                }
                catch(TimeoutException){}
            }
            return null;
        }
        static string[] CaptureArguments(MonitorCapture capture, int fps)
        {
            return new[]{"-init_hw_device","d3d11va=monitor:"+capture.Adapter,"-filter_hw_device","monitor",
                "-filter_complex","ddagrab=output_idx="+capture.Output+":framerate="+fps};
        }
        internal static async Task<MonitorCapture> SelectCapture(string executable,string codec,ScreenChoice screen,int width,int height,int fps)
        {
            if (codec != "nvenc" || screen.Bounds.Width != width || screen.Bounds.Height != height) return null;
            var capture = MonitorCapture.Find(screen);
            if (capture == null) return null;
            var args = new List<string>{"-hide_banner","-loglevel","error","-nostdin"};
            args.AddRange(CaptureArguments(capture,fps));
            args.AddRange(EncoderArguments(codec));
            args.AddRange(VideoArguments(width,height,fps));
            args.AddRange(new[]{"-frames:v","5","-f","null","-"});
            try
            {
                var result = await Commands.Run(executable,2500,args.ToArray()).ConfigureAwait(false);
                return result.ExitCode == 0 ? capture : null;
            }
            catch (TimeoutException) { return null; }
        }
        internal Stream Start(string executable,string codec,Rectangle bounds,int width,int height,int fps,bool synthetic,MonitorCapture capture, MonitorCapture.Gpu gpu=null,int percent=100)
        {
            var args=new List<string>{"-hide_banner","-loglevel","warning","-nostdin"};
            if(capture!=null)args.AddRange(CaptureArguments(capture,fps));
            else
            {
                string filter=InputFormat(args,codec,gpu);
                if(synthetic)args.AddRange(new[]{"-re","-f","lavfi","-i","testsrc2=s="+width+"x"+height+":r="+fps});
                else args.AddRange(new[]{"-thread_queue_size","1","-probesize","32","-analyzeduration","0","-f","gdigrab","-framerate",fps.ToString(),"-draw_mouse","1","-offset_x",bounds.X.ToString(),"-offset_y",bounds.Y.ToString(),"-video_size",bounds.Width+"x"+bounds.Height,"-i","desktop"});
                args.AddRange(new[]{"-vf",(bounds.Width==width&&bounds.Height==height?"":"scale="+width+":"+height+":flags=fast_bilinear,")+filter});
            }
            args.Add("-an");args.AddRange(EncoderArguments(codec));
            args.AddRange(VideoArguments(width,height,fps,percent));
            args.AddRange(new[]{"-bsf:v","dump_extra","-flush_packets","1","-fps_mode","passthrough","-f","avi","pipe:1"});
            process=new Process{StartInfo=Commands.StartInfo(executable,args)};
            process.ErrorDataReceived+=(s,e)=>RecordError(e.Data);
            process.Start();process.BeginErrorReadLine();return process.StandardOutput.BaseStream;
        }
        internal static int Bitrate(int width,int height,int fps)
        {
            return (int)Math.Min(18000, Math.Max(2000, (long)width * height * fps / 20000));
        }
        static string[] VideoArguments(int width,int height,int fps,int percent=100)
        {
            int bitrate = Bitrate(width,height,fps)*percent/100;
            return new[]{"-flags","+low_delay","-b:v",bitrate+"k","-bufsize",Math.Max(200,bitrate/8)+"k","-g",(fps/2).ToString(),"-bf","0"};
        }
        public void Dispose()
        {
            if(process==null)return;
            try
            {
                if(!process.HasExited)process.Kill();
                if(process.WaitForExit(2000))
                {
                    exitCode=process.ExitCode;
                    process.WaitForExit(); // Drain asynchronous stderr callbacks.
                }
            }
            catch(InvalidOperationException){}catch(System.ComponentModel.Win32Exception){}
            process.Dispose();process=null;
        }
    }
    internal sealed class VideoAttempt
    {
        internal readonly string Codec;
        internal readonly int Rate;
        internal readonly MonitorCapture Capture;
        internal readonly MonitorCapture.Gpu Gpu;
        internal string Method { get { return Capture==null?"GDI":"Desktop Duplication"; } }
        internal string Description { get { return Method+" · "+Codec.ToUpperInvariant()+" · "+Rate+" FPS"; } }

        internal VideoAttempt(string codec,int rate,MonitorCapture capture,MonitorCapture.Gpu gpu)
        { Codec=codec;Rate=rate;Capture=capture;Gpu=gpu; }

        internal IEnumerable<VideoAttempt> Fallbacks(int[] supported)
        {
            // First restart at the negotiated rate, always dropping DXGI capture.
            yield return new VideoAttempt(Codec,Rate,null,Gpu);
            int lower=Rate>60?60:30;
            if(lower<Rate && (supported==null || supported.Contains(lower)))
                yield return new VideoAttempt(Codec,lower,null,Gpu);
            int safe=Rate>30 && (supported==null || supported.Contains(30))?30:Rate;
            if(Codec!="mf-sw" && Codec!="openh264")yield return new VideoAttempt("mf-sw",safe,null,null);
            if(Codec!="openh264")yield return new VideoAttempt("openh264",safe,null,null);
        }
    }

    internal sealed class MonitorMetrics
    {
        internal int Rendered, Decoded, SkippedInput, TargetKbps;
        internal bool Congested;
        internal int VideoRate, VideoRetries;
        internal string VideoCodec, CaptureMethod;
        internal long VideoBytes, Dropped, Sent;
        internal double? Fps, FeedbackMs;
        internal bool LowFps, Stalled;
        internal long TotalDrops { get { return Dropped + SkippedInput + Decoded - Rendered; } }
        internal MonitorMetrics Copy() { return (MonitorMetrics)MemberwiseClone(); }
    }

    // Called under the server lock. Connection heartbeats alone do not prove
    // that the Android decoder has delivered an image to its surface.
    internal sealed class FrameProgress
    {
        long lastProgress = -1;
        int rendered;
        internal void Restart(){lastProgress=-1;}
        internal void Sent(long now) { if (lastProgress < 0) lastProgress = now; }
        internal void Report(int frames, long now)
        {
            if (frames <= rendered) return;
            rendered = frames;
            lastProgress = now;
        }
        internal long Waited(long now) { return lastProgress < 0 ? 0 : now - lastProgress; }
        internal string Message(long now)
        {
            if (Waited(now) < 5000) return null;
            return rendered == 0 ? Localization.Text("Android не вывел первый кадр.") :
                Localization.Text("Изображение на Android перестало обновляться.");
        }
    }

    public sealed class NativeMonitorServer : IDisposable
    {
        readonly TcpListener listener=new TcpListener(IPAddress.Loopback,0);
        readonly CancellationTokenSource lifetime=new CancellationTokenSource();
        readonly Func<ScreenTouchFrame,Task> touch;
        readonly Func<Task> release;
        readonly string executable,codec;
        readonly ScreenChoice screen;
        readonly int width,height,fps;
        readonly bool audioEnabled,synthetic;
        readonly MonitorCapture capture;
        internal MonitorOptions Options;
        internal volatile bool UserExit, Rotate, TransportLost;
        readonly MonitorAdaptation adaptation=new MonitorAdaptation();
        volatile int targetPercent=100;
        TcpClient client;
        Task runner;
        readonly TaskCompletionSource<string> completion=new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        volatile bool authenticated;
        readonly object gate=new object();
        string status=Localization.Text("Ожидаем подключения телефона…");
        readonly MonitorMetrics metrics = new MonitorMetrics();
        readonly FrameProgress progress = new FrameProgress();
        readonly Stopwatch clock = new Stopwatch();
        string stalled;
        internal bool FrameTimeout { get; private set; }
        internal MonitorMetrics Metrics { get { lock (gate) return metrics.Copy(); } }
        public readonly string Token=SecondScreenProtocol.Token();
        public int Port {get;private set;}
        public int DecodedFrames { get { lock(gate) return metrics.Decoded; } }
        public int RenderedFrames { get { lock(gate) return metrics.Rendered; } }
        public Task<string> Completion {get{return completion.Task;}}
        public bool HasClient {get{return authenticated;}}
        public string Status {get{lock(gate)return stalled ?? recoveryStatus ?? status;}}
        internal bool SustainedLowFps { get { lock (gate) return metrics.LowFps; } }
        public NativeMonitorServer(string executable,string codec,ScreenChoice screen,int width,int height,int fps,bool audioEnabled,Func<ScreenTouchFrame,Task> touch,Func<Task> release,bool synthetic=false)
            : this(executable,codec,screen,width,height,fps,audioEnabled,touch,release,synthetic,null) { }
        internal NativeMonitorServer(string executable,string codec,ScreenChoice screen,int width,int height,int fps,bool audioEnabled,Func<ScreenTouchFrame,Task> touch,Func<Task> release,bool synthetic,MonitorCapture capture)
        {this.executable=executable;this.codec=codec;this.screen=screen;this.width=width;this.height=height;this.fps=fps;this.audioEnabled=audioEnabled;this.touch=touch;this.release=release;this.synthetic=synthetic;this.capture=capture;
            metrics.VideoRate=fps;metrics.VideoCodec=codec;metrics.CaptureMethod=capture==null?"GDI":"Desktop Duplication";
        }
        static void PreventHandleInheritance(Socket socket)
        {
            if(!SetHandleInformation(socket.Handle,1,0))throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }
        [DllImport("kernel32.dll",SetLastError=true)]static extern bool SetHandleInformation(IntPtr handle,uint mask,uint flags);
        public void Start()
        {
            listener.Start(2);
            try{PreventHandleInheritance(listener.Server);Port=((IPEndPoint)listener.LocalEndpoint).Port;runner=Accept();}
            catch{listener.Stop();throw;}
        }
        public async Task Stop(){Dispose();if(runner!=null)await runner.ConfigureAwait(false);}
        async Task Accept()
        {
            while(!lifetime.IsCancellationRequested)
            {
                TcpClient incoming=null;
                try
                {
                    incoming=await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    PreventHandleInheritance(incoming.Client);
                    lock(gate){if(client!=null){incoming.Close();continue;}client=incoming;}
                    await Session(incoming).ConfigureAwait(false);
                }
                catch(ObjectDisposedException){break;}
                catch(SocketException){if(lifetime.IsCancellationRequested)break;}
                catch(Exception e){lock(gate)status=Localization.Text("Передача прервана: ")+e.Message;}
                finally{if(incoming!=null)incoming.Close();lock(gate)client=null;}
                // A disconnected authenticated receiver ends the owned display session.
                // Invalid handshakes may be retried until the legitimate client connects.
                if(authenticated)break;
            }
            listener.Stop();completion.TrySetResult(Status);
        }
        async Task Session(TcpClient connection)
        {
            using(connection)
            using(var session=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token))
            using(session.Token.Register(()=>connection.Close()))
            using(var writer=new SemaphoreSlim(1,1))
            {
                connection.NoDelay = true;
                connection.SendBufferSize = 64 * 1024;
                var stream=connection.GetStream();
                using(var timeout=CancellationTokenSource.CreateLinkedTokenSource(session.Token))
                {
                    timeout.CancelAfter(5000);
                    using(timeout.Token.Register(()=>connection.Close()))
                    {
                        byte[] magic=await MonitorWire.Read(stream,8,timeout.Token).ConfigureAwait(false);
                        string token=Encoding.ASCII.GetString(await MonitorWire.Read(stream,64,timeout.Token).ConfigureAwait(false));
                        if(Encoding.ASCII.GetString(magic)!="MRRMN001" || !SecondScreenProtocol.EqualToken(Token,token))throw new IOException(Localization.Text("Недействительный ключ Android-клиента."));
                        lock (gate) status = Localization.Text("Телефон подключён. Ожидаем первый кадр…");
                        authenticated=true;
                    }
                }
                WasapiMonitorAudio audio=null;
                if(audioEnabled) {try{audio=await Task.Run(()=>new WasapiMonitorAudio()).ConfigureAwait(false);}catch(Exception){lock(gate)status=Localization.Text("Видео подключено; системный звук недоступен.");}}
                Func<int,byte[],long,Task> send=async(type,body,pts)=>
                {
                    await writer.WaitAsync(session.Token).ConfigureAwait(false);
                    try
                    {
                        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(session.Token))
                        {
                            deadline.CancelAfter(2500);
                            using (deadline.Token.Register(() => connection.Close()))
                            {
                                byte[] header=MonitorWire.Header(type,body.Length,pts);
                                await stream.WriteAsync(header, 0, header.Length, deadline.Token).ConfigureAwait(false);
                                await stream.WriteAsync(body, 0, body.Length, deadline.Token).ConfigureAwait(false);
                            }
                        }
                    }
                    finally{writer.Release();}
                };
                byte[] hello=Encoding.UTF8.GetBytes(SecondScreenProtocol.Json().Serialize(new{width=width,height=height,fps=fps,sampleRate=audio==null?48000:audio.SampleRate,channels=2,floatAudio=true,frameFeedback=true,pen=Options!=null&&Options.Pen,compatibility=Options!=null&&Options.Compatibility}));
                try { await send(0,hello,0).ConfigureAwait(false); }
                catch { if (audio != null) audio.Dispose(); throw; }
                clock.Restart();
                Task controls=Controls(stream,session.Token);
                Task watchdog=WatchFrames(session.Token);
                Task audioTask=audio==null?Task.FromResult(0):audio.Run((bytes)=>send(2,bytes,clock.Elapsed.Ticks/10),session.Token);
                using (var queue = new MonitorVideoQueue())
                {
                    Task sendVideo = queue.Send(async (frame, pts) =>
                    {
                        await send(1, frame, pts).ConfigureAwait(false);
                        long dropped = queue.Discarded;
                        lock (gate)
                        {
                            progress.Sent(clock.ElapsedMilliseconds);
                            metrics.Sent++;
                            metrics.VideoBytes += frame.Length;
                            metrics.Dropped = dropped;
                        }
                    }, session.Token,rate=>send(4,new[]{(byte)rate},0));
                    Exception failure = null;
                    try
                    {
                        await RunVideo(queue,controls,sendVideo,watchdog,session.Token).ConfigureAwait(false);
                    }
                    catch (Exception error)
                    {
                        failure=error;
                        TransportLost=!VideoFailed && !FrameTimeout && !UserExit &&
                            (sendVideo.IsFaulted || (controls.IsFaulted && (error is EndOfStreamException ||
                            error is SocketException || error is ObjectDisposedException || error.InnerException is SocketException)));
                    }
                    session.Cancel();
                    try { await Task.WhenAll(sendVideo, controls, audioTask, watchdog).ConfigureAwait(false); } catch (Exception) { }
                    if (audio != null) audio.Dispose();
                    await release().ConfigureAwait(false);
                    lock (gate)
                    {
                        stalled = recoveryStatus = null;
                        status = failure == null ? Localization.Text("Телефон отключён.") : Localization.Text("Передача остановлена: ") + failure.Message;
                    }
                }
            }
        }

        internal bool VideoFailed {get;private set;}
        internal Action<string,int> Log;
        string recoveryStatus;
        long recoveryStartUs;

        void ReportVideo(string message,int level)
        {
            var log=Log;
            if(log!=null)log(message,level);
        }

        bool SourceUnchanged()
        {
            if(synthetic)return true;
            if(!VirtualMonitorDriver.HasBounds(screen))return false;
            if(Options==null)return true;
            if(!Options.Duplicate)return VirtualMonitorDriver.IsVirtualScreen(screen.DeviceName);
            return ScreenChoice.Read().Any(s=>s.Primary && s.DeviceName==screen.DeviceName);
        }

        async Task RunVideo(MonitorVideoQueue queue,Task controls,Task sendVideo,Task watchdog,CancellationToken token)
        {
            var attempt=new VideoAttempt(codec,fps,capture,Options==null?null:Options.Gpu);
            var alternatives=new Queue<VideoAttempt>(attempt.Fallbacks(Options==null?null:Options.Supported));
            while(true)
            {
                token.ThrowIfCancellationRequested();
                if(controls.IsCompleted || sendVideo.IsCompleted || watchdog.IsCompleted)
                {
                    await Task.WhenAny(controls,sendVideo,watchdog).Unwrap().ConfigureAwait(false);
                    return;
                }
                if(!SourceUnchanged())throw new IOException(Localization.Text("Расположение экрана изменилось. Перезапустите монитор."));
                int percent=targetPercent;
                Exception failure=null;
                var encoder=new NativeMonitorEncoder();
                using(encoder)
                {
                    try
                    {
                        Stream video=encoder.Start(executable,attempt.Codec,screen.Bounds,width,height,attempt.Rate,
                            synthetic,attempt.Capture,attempt.Gpu,percent);
                        await ReadVideo(encoder,video,queue,controls,sendVideo,watchdog,clock,token,percent).ConfigureAwait(false);
                    }
                    catch(IOException error){failure=error;}
                    catch(System.ComponentModel.Win32Exception error){failure=error;}
                }
                token.ThrowIfCancellationRequested();
                // Socket loss, user exit and the Android watchdog own their own
                // teardown. They must never trigger an encoder fallback.
                if(controls.IsCompleted || sendVideo.IsCompleted || watchdog.IsCompleted)
                {
                    await Task.WhenAny(controls,sendVideo,watchdog).Unwrap().ConfigureAwait(false);
                    return;
                }
                if(failure==null)
                {
                    // A planned Wi-Fi bitrate adjustment preserves the current
                    // capture path, FPS and codec, and consumes no recovery step.
                    queue.Reset();
                    continue;
                }

                ReportVideo(attempt.Description+" · "+width+" × "+height+" · "+failure.Message+"\n"+encoder.Diagnostic,2);
                if(alternatives.Count==0)
                {
                    VideoFailed=true;
                    throw new IOException(Localization.Text("Не удалось восстановить видео на ПК. Подробности в журнале."),failure);
                }
                attempt=alternatives.Dequeue();
                string message=Localization.Text("Восстанавливаем видео на ПК… ")+attempt.Description;
                lock(gate)
                {
                    progress.Restart();
                    stalled=null;
                    recoveryStartUs=clock.Elapsed.Ticks/10;
                    recoveryStatus=message;
                    metrics.Stalled=metrics.LowFps=false;
                    metrics.VideoRetries++;
                    metrics.CaptureMethod=attempt.Method;
                    metrics.VideoRate=attempt.Rate;
                    metrics.VideoCodec=attempt.Codec;
                    metrics.FeedbackMs=null;
                    metrics.Fps=null;
                    metrics.TargetKbps=NativeMonitorEncoder.Bitrate(width,height,attempt.Rate)*percent/100;
                }
                queue.Reset(attempt.Rate);
                ReportVideo(message,1);
                await Task.Delay(180,token).ConfigureAwait(false);
            }
        }

        async Task WatchFrames(CancellationToken cancellation)
        {
            while (true)
            {
                await Task.Delay(250, cancellation).ConfigureAwait(false);
                lock (gate)
                {
                    long now = clock.ElapsedMilliseconds;
                    stalled = progress.Message(now);
                    metrics.Stalled = stalled != null;
                    if (progress.Waited(now) >= 10000)
                    {
                        FrameTimeout = true;
                        throw new IOException(stalled);
                    }
                }
            }
        }

        async Task ReadVideo(NativeMonitorEncoder encoder, Stream video, MonitorVideoQueue queue, Task controls,
            Task sendVideo, Task watchdog, Stopwatch clock, CancellationToken cancellation, int percent)
        {
            using (var buffered = new BufferedStream(video, 65536))
            {
                var reader = new MonitorVideoReader(buffered);
                bool first=true;
                long start=clock.ElapsedMilliseconds;
                while (!cancellation.IsCancellationRequested)
                {
                    using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
                    {
                        Task<byte[]> read = reader.ReadFrame(cancellation);
                        Task completed = await Task.WhenAny(watchdog, controls, sendVideo, read, Task.Delay(5000, deadline.Token)).ConfigureAwait(false);
                        deadline.Cancel();
                        if (completed == read)
                        {
                            byte[] frame;
                            try { frame = await read.ConfigureAwait(false); }
                            catch (EndOfStreamException error) { throw new IOException(Localization.Text("Кодировщик остановлен. ").Trim(), error); }
                            if(first)
                            {
                                if(!MonitorVideoReader.HasNal(frame,5) || !MonitorVideoReader.HasNal(frame,7) || !MonitorVideoReader.HasNal(frame,8))
                                {
                                    if(clock.ElapsedMilliseconds-start>=5000)throw new IOException(Localization.Text("Нет стартового кадра H.264."));
                                    continue;
                                }
                                first=false;
                            }
                            if(percent!=targetPercent)return;
                            queue.Add(frame, clock.Elapsed.Ticks / 10);
                            continue;
                        }

                        // Closing the encoder's pipe interrupts a pending Windows pipe read.
                        encoder.Dispose();
                        try { await read.ConfigureAwait(false); } catch (Exception) { }
                        cancellation.ThrowIfCancellationRequested();
                        if (completed == controls || completed == sendVideo || completed == watchdog)
                        {
                            await completed.ConfigureAwait(false);
                            throw new EndOfStreamException(Localization.Text("Телефон отключён."));
                        }
                        throw new IOException(Localization.Text("Кодировщик не выдаёт кадры. ").Trim());
                    }
                }
            }
        }
        async Task Controls(Stream stream,CancellationToken cancellation)
        {
            var state=new ScreenTouchState();
            var statsClock = Stopwatch.StartNew();
            int lastFrames = 0, lowSamples = 0, lastRetry=0;
            long lastStats = 0, lastDropped = 0;
            while(!cancellation.IsCancellationRequested)
            {
                byte[] packet;
                using(var heartbeat=CancellationTokenSource.CreateLinkedTokenSource(cancellation))
                {
                    heartbeat.CancelAfter(3000);
                    // NetworkStream.ReadAsync on .NET Framework does not reliably abort
                    // an already pending read from cancellation alone.
                    using(heartbeat.Token.Register(()=>stream.Close()))
                    {
                        byte[] size=await MonitorWire.Read(stream,4,heartbeat.Token).ConfigureAwait(false);int length=MonitorWire.Length(size);
                        if(length>16384)throw new IOException(Localization.Text("Слишком большой пакет управления."));
                        packet=await MonitorWire.Read(stream,length,heartbeat.Token).ConfigureAwait(false);
                    }
                }
                if(packet[0]==17)continue;
                if(packet[0]==21 && packet.Length==9){UserExit=true;return;}
                if(packet[0]==20 && packet.Length==10)
                {
                    if(Options!=null && Options.Orientation==2 && !Options.Duplicate)
                        Rotate=(packet[9]==1)!=(height>width);
                    continue;
                }
                if (packet[0] == 19 && packet.Length == 9)
                {
                    // The client echoes the host PTS when it submits a frame for display.
                    // Includes the return trip. No assumptions about clock sync.
                    long pts = 0;
                    for (int i = 1; i < 9; i++) pts = (pts << 8) | packet[i];
                    long now = clock.Elapsed.Ticks / 10;
                    string restored=null;
                    if (pts > 0 && pts <= now) lock (gate)
                    {
                        if(pts>=recoveryStartUs)
                        {
                            metrics.FeedbackMs = (now - pts) / 1000.0;
                            if(recoveryStatus!=null)
                            {
                                recoveryStatus=null;
                                status=restored=Localization.Text("Видео восстановлено. ")+metrics.CaptureMethod+" · "+
                                    metrics.VideoCodec.ToUpperInvariant()+" · "+metrics.VideoRate+" FPS";
                            }
                        }
                    }
                    if(restored!=null)ReportVideo(restored,0);
                    continue;
                }
                if(packet[0]==18)
                {
                    var stats=SecondScreenProtocol.Json().Deserialize<Dictionary<string,int>>(Encoding.UTF8.GetString(packet,9,packet.Length-9));int frames;
                    if(stats.TryGetValue("frames",out frames)&&frames>=RenderedFrames)
                    {
                        int decoded, skippedInput;
                        stats.TryGetValue("skippedInput",out skippedInput);
                        if (!stats.TryGetValue("decoded",out decoded)) decoded = frames;
                        lock (gate)
                        {
                            metrics.Rendered = frames;
                            metrics.Decoded = Math.Max(metrics.Decoded, Math.Max(decoded, frames));
                            metrics.SkippedInput = Math.Max(metrics.SkippedInput, skippedInput);
                            progress.Report(frames,clock.ElapsedMilliseconds);
                        }
                        long now = statsClock.ElapsedMilliseconds;
                        if (frames > 0 && now - lastStats >= 500)
                        {
                            double measured = (frames - lastFrames) * 1000.0 / (now - lastStats);
                            bool firstSample = lastStats == 0;
                            lock (gate)
                            {
                                int rate=metrics.VideoRate;
                                if(lastRetry!=metrics.VideoRetries || recoveryStatus!=null)
                                {
                                    lastRetry=metrics.VideoRetries;
                                    lastDropped=metrics.Dropped;
                                    firstSample=true;
                                }
                                lowSamples = !firstSample && measured < rate * 0.7 ? lowSamples + 1 : 0;
                                if(Options!=null && Options.Wireless && !firstSample)
                                {
                                    bool slow=metrics.Dropped-lastDropped>rate/5 || metrics.FeedbackMs>220 || measured<rate*0.65;
                                    lastDropped=metrics.Dropped;
                                    if(adaptation.Sample(slow) && Options.Adaptive)targetPercent=adaptation.Percent;
                                }
                                metrics.TargetKbps=NativeMonitorEncoder.Bitrate(width,height,rate)*targetPercent/100;
                                metrics.Congested=adaptation.Congested;
                                metrics.LowFps = lowSamples >= 4;
                                metrics.Fps = firstSample ? (double?)null : measured;
                                status = Localization.Text("Монитор · ") + width + " × " + height + Localization.Text(" · лимит ") + rate + Localization.Text(" FPS · на Android ")
                                    + (firstSample ? Localization.Text("измеряем FPS") : measured.ToString("0.0") + " FPS") + " · "
                                    + metrics.CaptureMethod + " · " + metrics.VideoCodec.ToUpperInvariant() + " · " + metrics.TargetKbps + " kbps";
                                if(Options!=null && Options.Requested>rate)status+=Localization.Text(" · снижено с ")+Options.Requested+Localization.Text(" Гц");
                                if(adaptation.Congested)status+=Localization.Text(" · задержки Wi-Fi");
                            }
                            lastFrames = frames;
                            lastStats = now;
                        }
                    }
                    continue;
                }
                if(packet[0]==22)
                {
                    if(Options!=null && Options.Pen)
                    {
                        var pen=SecondScreenProtocol.Json().Deserialize<PenSample>(Encoding.UTF8.GetString(packet,9,packet.Length-9));
                        if(pen!=null && pen.Valid)await touch(new ScreenTouchFrame{pen=pen}).ConfigureAwait(false);
                    }
                    continue;
                }
                if(packet[0]!=16)throw new IOException(Localization.Text("Неизвестный пакет управления."));
                var frame=SecondScreenProtocol.Json().Deserialize<ScreenTouchFrame>(Encoding.UTF8.GetString(packet,9,packet.Length-9));
                if(!state.Accept(frame))throw new IOException(Localization.Text("Нарушен порядок касаний."));
                await touch(frame).ConfigureAwait(false);
            }
        }
        public void Dispose(){lifetime.Cancel();listener.Stop();lock(gate){if(client!=null)client.Close();}}
    }
}
