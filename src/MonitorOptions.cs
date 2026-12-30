using System;
using System.Collections.Generic;
using System.Drawing;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Karina
{
    internal sealed class MonitorOptions
    {
        internal static readonly int[] Rates = { 30, 60, 90, 120, 144, 0 };
        internal int ForcedOrientation=-1;
        internal int Orientation, Placement, X, Y, Scale, Requested;
        internal bool Duplicate, Adaptive, Trackpad, Pen, Wireless, Touch, Compatibility;
        internal string Encoder;
        internal MonitorCapture.Gpu Gpu;
        internal Size Size;
        internal int Rate, LinkKbps, DisplayLimit=144;
        internal string Codec;
        internal int[] Supported;

        internal static Point Position(Rectangle primary, Size size, int placement, int x, int y)
        {
            switch (placement)
            {
                case 0: return new Point(primary.Right, primary.Top);
                case 1: return new Point(primary.Left-size.Width,primary.Top);
                case 2: return new Point(primary.Left,primary.Top-size.Height);
                case 3: return new Point(primary.Left,primary.Bottom);
                default: return new Point(x,y);
            }
        }

        internal static bool Fits(Rectangle target, Rectangle[] screens)
        {
            return !screens.Any(s=>s.IntersectsWith(target)) && screens.Any(s=>
                ((s.Right==target.Left || s.Left==target.Right) && s.Top<target.Bottom && s.Bottom>target.Top) ||
                ((s.Bottom==target.Top || s.Top==target.Bottom) && s.Left<target.Right && s.Right>target.Left));
        }

        internal Point Layout(ScreenChoice[] screens)
        {
            var primary=screens.First(s=>s.Primary).Bounds;
            var point=Position(primary,Size,Placement,X,Y);
            var physical=screens.Select(s=>s.Bounds).ToArray();
            if (!Fits(new Rectangle(point,Size),physical) && Placement==0)
            {
                var edge=physical.OrderByDescending(s=>s.Right).First();
                point=new Point(edge.Right,edge.Top);
            }
            if (!Fits(new Rectangle(point,Size),physical))
                throw new IOException(Localization.Text("Совместите края экранов без наложения. Проверьте координаты X и Y."));
            return point;
        }

        internal bool Parse(string output, Size expected)
        {
            var m=Regex.Match(output,@"Karina:(\d{1,4})x(\d{1,4}):\d{1,4}((?:,\d{2,3})*)");
            if (!m.Success) return false;
            var found=new Size(int.Parse(m.Groups[1].Value),int.Parse(m.Groups[2].Value));
            if(found!=expected && found!=new Size(expected.Height,expected.Width))return false;
            Size=found;
            Supported=m.Groups[3].Value.Split(new[]{','},StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToArray();
            return true;
        }

        // Send a bounded sample in the video direction. The shell consumes it in memory.
        internal static async Task<int> Measure(string adb,string serial)
        {
            var start=Commands.StartInfo(adb,new[]{"-s",serial,"shell","-T","head -c 524288 | wc -c"});
            start.RedirectStandardInput=true;
            using(var process=new Process{StartInfo=start})
            using(var deadline=new CancellationTokenSource(6000))
            {
                process.Start();
                using(deadline.Token.Register(()=>{try{process.Kill();}catch(InvalidOperationException){}catch(System.ComponentModel.Win32Exception){}}))
                {
                    // Windows adb reads redirected stdin in text mode. A binary
                    // 0x1a terminates the probe before Android receives the sample.
                    var sample=new byte[384*1024];
                    new Random().NextBytes(sample);
                    byte[] bytes=System.Text.Encoding.ASCII.GetBytes(Convert.ToBase64String(sample));
                    var time=Stopwatch.StartNew();
                    await process.StandardInput.BaseStream.WriteAsync(bytes,0,bytes.Length).ConfigureAwait(false);
                    process.StandardInput.BaseStream.Close();
                    string count=await process.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
                    if(count.Trim()!=bytes.Length.ToString())return 0;
                    return (int)(bytes.Length*8L/Math.Max(1,time.ElapsedMilliseconds));
                }
            }
        }

        internal IEnumerable<int> Candidates(bool audio)
        {
            int ceiling=Requested==0?90:Requested;
            return Rates.Where(rate=>rate>0 && rate<=ceiling && rate<=DisplayLimit && Supported.Contains(rate) &&
                (LinkKbps==0 ? rate<=30 : LinkKbps >= (NativeMonitorEncoder.Bitrate(Size.Width,Size.Height,rate)+(audio?3072:0))*1.25))
                .OrderByDescending(rate=>rate);
        }

        internal async Task<bool> Probe(string adb,string serial,string ffmpeg,Size size,bool audio)
        {
            var response=await Commands.Run(adb,9000,"-s",serial,"shell","am","broadcast","--user","current","--include-stopped-packages",
                "-n","ru.morror.monitor/.MonitorProbe","--ei","width",size.Width.ToString(),"--ei","height",size.Height.ToString(),
                "--ei","orientation",Duplicate?"0":(ForcedOrientation<0?Orientation:ForcedOrientation).ToString());
            if(!Parse(response.Output,size))throw new IOException(Localization.Text("Android не сообщил возможности декодера. Разблокируйте устройство и повторите запуск."));
            if(Supported.Length==0)return false;
            try { LinkKbps=await Measure(adb,serial); } catch(IOException) { LinkKbps=0; }
            foreach(int rate in Candidates(audio))
            {
                Codec=await NativeMonitorEncoder.Probe(ffmpeg,CancellationToken.None,Size.Width,Size.Height,rate,Encoder,Gpu);
                if(Codec!=null){Rate=rate;return true;}
            }
            return false;
        }
    }

    internal sealed class MonitorAdaptation
    {
        int bad, good;
        internal int Percent=100;
        internal bool Congested;
        internal bool Sample(bool slow)
        {
            bad=slow?bad+1:0;
            good=slow?0:good+1;
            int before=Percent;
            if(bad>=3){Percent=Math.Max(35,Percent-20);bad=0;Congested=true;}
            if(good>=12){Percent=Math.Min(100,Percent+10);good=0;Congested=false;}
            return before!=Percent;
        }
    }
}
