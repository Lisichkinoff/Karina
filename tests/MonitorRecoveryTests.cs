using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Karina;

partial class SecondScreenTests
{
    const string RecoveryFixture="KARINA_TEST_RECOVERY";
    const string DdaFailure="Failed to acquire next frame from Desktop Duplication";
    const string ThreadFailure="[fc#0] Terminating thread with return code -542398533 (Generic error in an external library)";

    // This test executable stands in for FFmpeg. It never executes the supplied
    // desktop capture arguments. The phone test uses the real encoder with testsrc2.
    static int FaultingEncoder(string[] args)
    {
        string mode=Environment.GetEnvironmentVariable(RecoveryFixture);
        bool dxgi=args.Contains("-filter_complex");
        string codec=args[Array.IndexOf(args,"-c:v")+1];
        bool reduced=args[Array.IndexOf(args,"-g")+1]=="15";
        bool fail=mode=="exhaust" || dxgi || !reduced || (mode=="software" && codec!="h264_mf");
        if(dxgi)Console.Error.WriteLine(DdaFailure);
        if(mode=="stall" && dxgi)Thread.Sleep(30000);
        if(mode=="android" || mode!="exhaust" && !dxgi)
        {
            using(var output=new BinaryWriter(Console.OpenStandardOutput()))
            using(var encoder=new NativeMonitorEncoder())
            {
                int fps=reduced?30:60;
                MonitorVideoReader reader=null;
                if(mode=="android")
                {
                    var path=Environment.GetEnvironmentVariable("KARINA_TEST_FFMPEG");
                    var input=encoder.Start(path,"nvenc",new Rectangle(0,0,1600,720),1600,720,fps,true,null);
                    reader=new MonitorVideoReader(new BufferedStream(input,65536));
                }
                output.Write(Encoding.ASCII.GetBytes("RIFF"));output.Write(uint.MaxValue);
                output.Write(Encoding.ASCII.GetBytes("AVI LIST"));output.Write(uint.MaxValue);
                output.Write(Encoding.ASCII.GetBytes("movi"));
                for(int i=0;i<(mode=="android"?fps*(fail?2:10):fail?3:400);i++)
                {
                    byte[] frame=reader==null?new byte[]{0,0,1,0x67,0x42,0,0,1,0x68,0x12,0,0,1,0x65}:
                        reader.ReadFrame(CancellationToken.None).GetAwaiter().GetResult();
                    output.Write(Encoding.ASCII.GetBytes("00dc"));output.Write(frame.Length);output.Write(frame);
                    if(frame.Length%2!=0)output.Write((byte)0);
                    output.Flush();
                    if(reader==null)Thread.Sleep(20);
                }
            }
        }
        Console.Error.WriteLine(ThreadFailure);
        return -542398533;
    }

    static NativeMonitorServer FixtureServer(string mode,Action<string,int> log,Func<ScreenTouchFrame,Task> touch)
    {
        Environment.SetEnvironmentVariable(RecoveryFixture,mode);
        var screen=new ScreenChoice{Name="Synthetic",Bounds=new Rectangle(0,0,1600,720)};
        var server=new NativeMonitorServer(Assembly.GetExecutingAssembly().Location,"nvenc",screen,
            1600,720,60,false,touch,()=>Task.FromResult(0),true,new MonitorCapture(0,0));
        server.Options=new MonitorOptions{Supported=new[]{30,60}};
        server.Log=log;
        server.Start();
        return server;
    }

    static async Task Recovery()
    {
        var path=new VideoAttempt("nvenc",144,new MonitorCapture(0,0),null);
        var fallbacks=path.Fallbacks(new[]{30,60,144}).ToArray();
        Check(fallbacks.All(v=>v.Capture==null) && fallbacks.Select(v=>v.Rate).SequenceEqual(new[]{144,60,30,30}),
            "After DXGI failure use GDI at negotiated FPS, then lower FPS, then CPU");
        Check(!path.Fallbacks(new[]{30,144}).Any(v=>v.Rate==60),"Recovery respects Android decoder capabilities");
        var errors=new NativeMonitorEncoder();
        errors.RecordError(DdaFailure);
        for(int i=0;i<2000;i++)errors.RecordError(new string('x',100));
        errors.RecordError(ThreadFailure);
        Check(errors.LastError.Length<19000 && errors.LastError.Contains(DdaFailure) && errors.LastError.Contains(ThreadFailure),
            "Bounded FFmpeg diagnostics retain the primary failure and final code");

        foreach(string mode in new[]{"recover","software","exhaust","stall"})
        {
            var log=new List<string>();
            int input=0;
            var server=FixtureServer(mode,(text,level)=>{lock(log)log.Add(text);},
                f=>{Interlocked.Increment(ref input);return Task.FromResult(0);});
            Exception error=null;
            try
            {
                using(var connection=new TcpClient())
                using(var timeout=new CancellationTokenSource(17000))
                using(timeout.Token.Register(connection.Close))
                {
                    await connection.ConnectAsync(IPAddress.Loopback,server.Port);
                    var stream=connection.GetStream();
                    byte[] auth=Encoding.ASCII.GetBytes("MRRMN001"+server.Token);
                    await stream.WriteAsync(auth,0,auth.Length);
                    int hello=0,frames=0;
                    var resets=new List<int>();
                    if(mode=="stall")
                    {
                        for(int i=0;i<6;i++){await Task.Delay(900);await Send(stream,17,null);}
                    }
                    try
                    {
                        while(!server.Completion.IsCompleted)
                        {
                            int size=MonitorWire.Length(await MonitorWire.Read(stream,4,timeout.Token));
                            var packet=await MonitorWire.Read(stream,size,timeout.Token);
                            if(packet[0]==0){hello++;continue;}
                            if(packet[0]==4)
                            {
                                resets.Add(packet[9]);
                                if(resets.Count==1)await Send(stream,16,Frame("start",1));
                                if(resets.Count==2)await Send(stream,16,Frame("end",2));
                                continue;
                            }
                            if(packet[0]!=1)throw new IOException("Unexpected recovery packet");
                            if(resets.Count==0)throw new IOException("Video preceded its reset");
                            var ack=MonitorWire.Header(19,0,0);
                            Array.Copy(packet,1,ack,5,8);
                            await stream.WriteAsync(ack,0,ack.Length);
                            await Send(stream,18,new {frames=++frames});
                            if(resets.Count<(mode=="software"?3:2))continue;
                            await Until(()=>server.RenderedFrames>=frames && input==2,"Stalled recovery");
                            Check(hello==1 && resets[0]==60 && resets[1]==30 && server.HasClient && !server.TransportLost &&
                                server.Metrics.VideoRate==30 && server.Metrics.CaptureMethod=="GDI" && !server.Completion.IsCompleted,
                                "Same authenticated socket, single hello, working touch and 30 FPS recovery: "+mode);
                            Check(server.Metrics.VideoCodec==(mode=="software"?"mf-sw":"nvenc"),"Correct active encoder after "+mode);
                            await Send(stream,21,null);
                            break;
                        }
                    }
                    catch(IOException){if(mode!="exhaust")throw;}
                    await Until(()=>server.Completion.IsCompleted,"Recovery failed to terminate");
                    if(mode=="exhaust")
                        Check(server.VideoFailed && !server.TransportLost && server.Metrics.VideoRetries==4 &&
                            server.Status.Contains("на ПК") && !server.Status.Contains("Устройство отключено"),
                            "Exhaustion is bounded and identifies a PC video failure");
                    else Check(server.UserExit && !server.VideoFailed,"User exit cancels recovery");
                    if(mode!="stall")Check(log.Any(s=>s.Contains(DdaFailure)&&s.Contains(ThreadFailure)),
                        "Full FFmpeg failure reaches the same journal entry");
                }
            }
            catch(Exception e){error=e;}
            await server.Stop();
            Environment.SetEnvironmentVariable(RecoveryFixture,null);
            if(error!=null)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        }
    }

    static async Task AndroidRecovery(string ffmpeg,string adb,string serial,string apk,long version)
    {
        Environment.SetEnvironmentVariable("KARINA_TEST_FFMPEG",ffmpeg);
        int restored=0;
        var server=FixtureServer("android",(message,level)=>{
            Console.WriteLine(message);
            if(level==0)Interlocked.Increment(ref restored);
        },frame=>Task.FromResult(0));
        int port=0;Exception error=null;
        try
        {
            long installed=await AndroidMonitorClient.InstalledVersion(adb,serial);
            if(installed>version)throw new IOException("Newer Karina already installed on test device");
            if(installed<version)await AndroidMonitorClient.Install(adb,serial,apk);
            if(await AndroidMonitorClient.InstalledVersion(adb,serial)!=version)throw new IOException("Check the test APK version");
            var options=new MonitorOptions{Requested=60};
            if(!await options.Probe(adb,serial,ffmpeg,new Size(1600,720),false) || options.Rate<60 || !options.Supported.Contains(30))
                throw new IOException("Test requires 30/60 FPS. Selected "+options.Rate+", link "+options.LinkKbps+" kbps");
            Console.WriteLine("PASS Android preflight: "+options.Size+", link sample "+options.LinkKbps+" kbps");
            port=await AndroidMonitorClient.OpenDownloadTunnel(adb,serial,server.Port);
            var launch=await Commands.Run(adb,10000,"-s",serial,"shell","am","start","-n","ru.morror.monitor/.MonitorActivity",
                "--ei","port",port.ToString(),"--es","token",server.Token);
            if(launch.ExitCode!=0 || launch.Combined.Contains("Error"))throw new IOException("Monitor launch failed: "+launch.Combined.Replace(server.Token,"[token]"));
            int initial=0,atRetry=0;
            var clock=Stopwatch.StartNew();
            while(clock.ElapsedMilliseconds<20000 && !server.Completion.IsCompleted)
            {
                var stats=server.Metrics;
                if(stats.VideoRetries==0)initial=stats.Rendered;
                if(stats.VideoRetries==1)atRetry=stats.Rendered;
                if(stats.VideoRetries==2 && restored==2 && stats.Rendered>=atRetry+30)break;
                await Task.Delay(100);
            }
            Console.WriteLine("Rendered frames: "+initial+" -> "+atRetry+" -> "+server.RenderedFrames+"; "+server.Status);
            Check(initial>0 && atRetry>initial && server.RenderedFrames>=atRetry+30 && restored==2 && server.Metrics.VideoRate==30 &&
                !server.Completion.IsCompleted,"Android rendered after both failures without restarting the receiver or tunnel");
        }
        catch(Exception e){error=e;}
        await server.Stop();
        if(port>0)await AndroidMonitorClient.CloseDownloadTunnel(adb,serial,port);
        if(error!=null)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }
}
