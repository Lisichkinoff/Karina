using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;

namespace Karina
{
    internal sealed class PenSample
    {
        public double x {get;set;}
        public double y {get;set;}
        public int pressure {get;set;}
        public int tiltX {get;set;}
        public int tiltY {get;set;}
        public bool down {get;set;}
        public bool exit {get;set;}
        public bool barrel {get;set;}
        public bool eraser {get;set;}
        internal bool Valid {get{return x>=0 && x<=1 && y>=0 && y<=1 && pressure>=0 && pressure<=1024 &&
            tiltX>=-90 && tiltX<=90 && tiltY>=-90 && tiltY<=90 && !(down && exit);}}
    }

    internal sealed class MonitorInput : IDisposable
    {
        readonly Rectangle bounds;
        readonly ScreenTouchInjection touch;
        readonly Stopwatch gesture = new Stopwatch();
        Point last;
        bool tap;
        double scroll;
        IntPtr pen;
        bool contact;
        Point tip;

        internal MonitorInput(Rectangle bounds, bool pad, bool stylus)
        {
            this.bounds=bounds;
            if(!pad)touch=new ScreenTouchInjection(bounds);
            if(stylus)
            {
                pen=CreateSyntheticPointerDevice(3,1,3);
                if(pen==IntPtr.Zero)throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        }

        internal void Apply(ScreenTouchFrame frame)
        {
            if(frame.pen!=null)
            {
                if(pen!=IntPtr.Zero)SendPen(frame.pen);
                return;
            }
            if(touch!=null){touch.Apply(frame);return;}
            if(frame.type=="cancel"){Cancel();return;}
            if(frame.points.Length==0)
            {
                if(tap)
                {
                    bool right=gesture.ElapsedMilliseconds>=550;
                    mouse_event(right?8u:2u,0,0,0,UIntPtr.Zero);
                    mouse_event(right?16u:4u,0,0,0,UIntPtr.Zero);
                }
                tap=false;return;
            }
            var point=new Point((int)Math.Round(frame.points.Average(p=>p.x)*bounds.Width),
                (int)Math.Round(frame.points.Average(p=>p.y)*bounds.Height));
            if(frame.type!="move")
            {
                tap=frame.type=="start" && frame.points.Length==1;
                last=point;gesture.Restart();scroll=0;return;
            }
            int dx=point.X-last.X,dy=point.Y-last.Y;
            if(tap && Math.Abs(dx)+Math.Abs(dy)<5)return;
            tap=false;last=point;
            if(frame.points.Length==1)mouse_event(1,dx,dy,0,UIntPtr.Zero);
            if(frame.points.Length==2)
            {
                scroll+=dy;
                int steps=(int)(scroll/32);
                if(steps!=0){mouse_event(0x800,0,0,steps*120,UIntPtr.Zero);scroll-=steps*32;}
            }
        }

        // POINTER_TYPE_INFO reserves space for the largest union member (touch).
        [StructLayout(LayoutKind.Sequential)] internal struct PenInfo
        {
            public ScreenTouchInjection.PointerInfo pointer;
            public uint flags,mask,pressure,rotation;
            public int tiltX,tiltY;
        }
        [StructLayout(LayoutKind.Explicit)] internal struct PointerUnion
        {
            [FieldOffset(0)]public PenInfo value;
            [FieldOffset(0)]public ScreenTouchInjection.TouchInfo padding;
        }
        [StructLayout(LayoutKind.Sequential)] internal struct Input
        {
            public uint type;
            public PointerUnion data;
        }

        void SendPen(PenSample sample)
        {
            var point=SecondScreenProtocol.MapToScreen(new ScreenContact{x=sample.x,y=sample.y},bounds);
            uint flags=sample.down?(contact?0x20006u:0x10006u):contact?0x40002u:0x20002u;
            if(contact && !sample.down)point=tip;
            // Synthetic pen locations use the virtual desktop origin, including
            // any displays above or to the left of the primary display.
            var location=new ScreenTouchInjection.NativePoint{x=point.X-GetSystemMetrics(76),y=point.Y-GetSystemMetrics(77)};
            var input=new Input{type=3};
            input.data.value=new PenInfo{
                pointer=new ScreenTouchInjection.PointerInfo{pointerType=3,pointerId=1,pointerFlags=flags,
                    location=location,locationRaw=location},
                mask=13,flags=(sample.barrel?1u:0u)|(sample.eraser?6u:0u),
                pressure=sample.down?(uint)sample.pressure:0,tiltX=sample.tiltX,tiltY=sample.tiltY};
            if(!sample.exit || contact)
            {
                if(!InjectSyntheticPointerInput(pen,ref input,1))throw new Win32Exception(Marshal.GetLastWin32Error());
                contact=sample.down;tip=point;
            }
            if(sample.exit)
            {
                input.data.value.pointer.pointerFlags=0x20000;
                InjectSyntheticPointerInput(pen,ref input,1);
            }
        }

        internal void Cancel()
        {
            tap=false;
            if(touch!=null)touch.Cancel();
            if(pen!=IntPtr.Zero){DestroySyntheticPointerDevice(pen);pen=IntPtr.Zero;}
        }
        public void Dispose(){Cancel();if(touch!=null)touch.Dispose();}
        [DllImport("user32.dll")]static extern int GetSystemMetrics(int index);
        [DllImport("user32.dll")]static extern void mouse_event(uint flags,int dx,int dy,int data,UIntPtr extra);
        [DllImport("user32.dll",SetLastError=true)]static extern IntPtr CreateSyntheticPointerDevice(uint type,uint count,uint feedback);
        [DllImport("user32.dll",SetLastError=true)]static extern bool InjectSyntheticPointerInput(IntPtr device,ref Input input,uint count);
        [DllImport("user32.dll")]static extern void DestroySyntheticPointerDevice(IntPtr device);
    }
}
