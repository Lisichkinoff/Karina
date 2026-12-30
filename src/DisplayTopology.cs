using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace Karina
{
    // CCD preserves the exact timings of existing paths while enabling one IDD
    // target. Legacy ChangeDisplaySettingsEx can reject a detached IDD source.
    internal static class DisplayTopology
    {
        const uint SuppliedConfig = 0x20, Validate = 0x40, ApplyConfig = 0x80, SaveToDatabase = 0x200;
        [StructLayout(LayoutKind.Sequential)] internal struct Luid
        {public uint low;public int high;}
        [StructLayout(LayoutKind.Sequential)] internal struct Rational
        {public uint numerator,denominator;}
        [StructLayout(LayoutKind.Sequential)] internal struct Source
        {public Luid adapter;public uint id,mode,status;}
        [StructLayout(LayoutKind.Sequential)] internal struct Target
        {
            public Luid adapter;public uint id,mode,technology,rotation,scaling;
            public Rational refresh;public uint scanline;public int available;public uint status;
        }
        [StructLayout(LayoutKind.Sequential)] internal struct DisplayPath
        {public Source source;public Target target;public uint flags;}
        [StructLayout(LayoutKind.Sequential)] internal struct SourceMode
        {public uint width,height,pixelFormat;public int x,y;}
        [StructLayout(LayoutKind.Explicit,Size=48)] internal struct ModeData
        {
            [FieldOffset(0)]public SourceMode source;
            [FieldOffset(0)]public ulong timing0;
            [FieldOffset(8)]public ulong timing1;
            [FieldOffset(16)]public ulong timing2;
            [FieldOffset(24)]public ulong timing3;
            [FieldOffset(32)]public ulong timing4;
            [FieldOffset(40)]public ulong timing5;
        }
        [StructLayout(LayoutKind.Sequential)] internal struct DisplayMode
        {public uint type,id;public Luid adapter;public ModeData data;}
        [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)] struct SourceName
        {
            public uint type,size;public Luid adapter;public uint id;
            [MarshalAs(UnmanagedType.ByValTStr,SizeConst=32)]public string name;
        }
        internal sealed class Snapshot
        {
            internal DisplayPath[] paths;
            internal DisplayMode[] modes;
            internal void Restore()
            {
                int result=SetDisplayConfig((uint)paths.Length,paths,(uint)modes.Length,modes,0x80|0x20);
                if(result!=0)throw new Win32Exception(result,Localization.Text("Не удалось восстановить исходную конфигурацию дисплеев Windows."));
            }
        }
        internal static Snapshot Read(bool all=false)
        {
            uint flags=all?1u:2u;
            for(int attempt=0;attempt<5;attempt++)
            {
                uint paths,modes;int result=GetDisplayConfigBufferSizes(flags,out paths,out modes);
                if(result!=0)throw new Win32Exception(result,Localization.Text("Не удалось прочитать конфигурацию дисплеев Windows."));
                if(paths>1024||modes>4096)throw new IOException(Localization.Text("Windows вернула слишком большую конфигурацию дисплеев."));
                var p=new DisplayPath[paths];var m=new DisplayMode[modes];
                result=QueryDisplayConfig(flags,ref paths,p,ref modes,m,IntPtr.Zero);
                if(result==122)continue;
                if(result!=0)throw new Win32Exception(result,Localization.Text("Не удалось прочитать пути дисплеев Windows."));
                Array.Resize(ref p,(int)paths);Array.Resize(ref m,(int)modes);
                return new Snapshot{paths=p,modes=m};
            }
            throw new IOException(Localization.Text("Конфигурация дисплеев меняется. Повторите подключение Karina."));
        }
        internal static string Name(DisplayPath path)
        {
            var name=new SourceName{type=1,size=(uint)Marshal.SizeOf(typeof(SourceName)),adapter=path.source.adapter,id=path.source.id};
            return DisplayConfigGetDeviceInfo(ref name)==0?name.name:null;
        }
        internal static string Describe()
        {
            return string.Join("\n",Read(true).paths.Select(p=>Name(p)+" active="+((p.flags&1)!=0)+" available="+p.target.available+" source="+p.source.id+" target="+p.target.id+" rate="+p.target.refresh.numerator+"/"+p.target.refresh.denominator));
        }
        // Per-source DPI offsets are optional on Windows. Do not edit the registry or
        // change a shared source if this Windows build cannot query the scale range.
        [StructLayout(LayoutKind.Sequential)] struct DpiRange
        {
            public int type,size;public Luid adapter;public uint id;
            public int minimum,current,maximum;
        }
        [StructLayout(LayoutKind.Sequential)] struct DpiChange
        {
            public int type,size;public Luid adapter;public uint id;
            public int value;
        }
        [DllImport("user32.dll")]static extern int DisplayConfigGetDeviceInfo(ref DpiRange range);
        [DllImport("user32.dll")]static extern int DisplayConfigSetDeviceInfo(ref DpiChange change);
        internal static bool SetScale(string device,int index)
        {
            if(index==0)return true;
            if(index<1 || index>5 || !VirtualMonitorDriver.IsVirtualScreen(device))return false;
            var matching=Read().paths.Where(p=>Name(p)==device).ToArray();
            if(matching.Length!=1)return false;
            var source=matching[0].source;
            var range=new DpiRange{type=-3,size=Marshal.SizeOf(typeof(DpiRange)),adapter=source.adapter,id=source.id};
            if(DisplayConfigGetDeviceInfo(ref range)!=0 || range.minimum>0 || range.minimum< -15)return false;
            int value=range.minimum+index-1;
            if(value>range.maximum)return false;
            if(value==range.current)return true;
            var change=new DpiChange{type=-4,size=Marshal.SizeOf(typeof(DpiChange)),adapter=source.adapter,id=source.id,value=value};
            return DisplayConfigSetDeviceInfo(ref change)==0 && DisplayConfigGetDeviceInfo(ref range)==0 && range.current==value;
        }

        internal static int Attach(string device,int width,int height,int fps,int x,int y)
        {
            var configured=CreateAttachment(Read(true),p=>string.Equals(Name(p),device,StringComparison.OrdinalIgnoreCase),width,height,fps,x,y);
            if(configured==null)return 1167; // ERROR_DEVICE_NOT_CONNECTED
            return Apply(configured);
        }
        internal static Snapshot CreateAttachment(Snapshot snapshot,Func<DisplayPath,bool> selected,int width,int height,int fps,int x,int y)
        {
            MonitorResolution.Validate(width,height,fps);
            var candidates=snapshot.paths.Where(p=>p.target.available!=0&&selected(p)).ToArray();
            if(candidates.Length==0)return null;
            var path=candidates.FirstOrDefault(p=>(p.flags&1)!=0);
            if((path.flags&1)==0)path=candidates[0];
            var active=snapshot.paths.Where(p=>(p.flags&1)!=0&&!selected(p)).ToList();
            var modes=snapshot.modes.ToList();
            int sourceIndex=modes.FindIndex(m=>m.type==1&&m.id==path.source.id&&m.adapter.low==path.source.adapter.low&&m.adapter.high==path.source.adapter.high);
            if(sourceIndex<0){sourceIndex=modes.Count;modes.Add(new DisplayMode());}
            path.source.mode=(uint)sourceIndex;
            modes[sourceIndex]=new DisplayMode{type=1,id=path.source.id,adapter=path.source.adapter,
                data=new ModeData{source=new SourceMode{width=(uint)width,height=(uint)height,pixelFormat=4,x=x,y=y}}};
            path.target.mode=uint.MaxValue;path.target.rotation=1;path.target.scaling=1;
            path.target.refresh=new Rational{numerator=(uint)fps,denominator=1};path.target.scanline=1;path.flags|=1;
            active.Add(path);
            return new Snapshot{paths=active.ToArray(),modes=modes.ToArray()};
        }
        static int Apply(Snapshot snapshot, bool persist = false)
        {
            int result=SetDisplayConfig((uint)snapshot.paths.Length,snapshot.paths,(uint)snapshot.modes.Length,snapshot.modes,Validate|SuppliedConfig);
            if(result!=0)return result;
            uint flags = ApplyConfig | SuppliedConfig | (persist ? SaveToDatabase : 0);
            return SetDisplayConfig((uint)snapshot.paths.Length,snapshot.paths,(uint)snapshot.modes.Length,snapshot.modes,flags);
        }
        internal static int Detach(IEnumerable<string> devices)
        {
            var names = new HashSet<string>(devices, StringComparer.OrdinalIgnoreCase);
            var snapshot = CreateDetachment(Read(), path => names.Contains(Name(path)));
            return snapshot == null ? 0 : Apply(snapshot, true);
        }

        internal static Snapshot CreateDetachment(Snapshot active, Func<DisplayPath, bool> detach)
        {
            var remaining = active.paths.Where(path => !detach(path)).ToArray();
            if (remaining.Length == active.paths.Length) return null;
            if (remaining.Length == 0) throw new IOException(Localization.Text("Нельзя отключить единственный активный дисплей Windows."));
            return new Snapshot { paths = remaining, modes = active.modes };
        }
        [DllImport("user32.dll")]static extern int GetDisplayConfigBufferSizes(uint flags,out uint paths,out uint modes);
        [DllImport("user32.dll")]static extern int QueryDisplayConfig(uint flags,ref uint pathCount,[Out]DisplayPath[] paths,ref uint modeCount,[Out]DisplayMode[] modes,IntPtr topology);
        [DllImport("user32.dll")]static extern int SetDisplayConfig(uint pathCount,[In]DisplayPath[] paths,uint modeCount,[In]DisplayMode[] modes,uint flags);
        [DllImport("user32.dll",CharSet=CharSet.Unicode)]static extern int DisplayConfigGetDeviceInfo(ref SourceName name);
    }
}
