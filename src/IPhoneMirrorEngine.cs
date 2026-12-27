using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Karina
{
    // Windows x64 ABI from iPhoneMirror v1.8.3, CoreApi.h (version 18).
    internal interface IIPhoneMirrorEngine : IDisposable
    {
        bool HasSession { get; }
        string DriverTool { get; }
        void Initialize();
        IPhoneMirrorEngine.Device[] Devices(bool wiFi, bool refreshMetadata);
        void Listen();
        bool ReceiverReady();
        void Start(IPhoneMirrorEngine.Device device, bool wiFi, bool usbCompatibility);
        void Attach(IntPtr window);
        IPhoneMirrorEngine.CaptureStatus Status();
        bool HasVideoFrame();
        BitmapSource CaptureFrame();
        void Stop();
        void StopListening();
    }

    internal sealed class IPhoneMirrorEngine : IIPhoneMirrorEngine
    {
        const string Core = "iPhoneMirror.Core.dll";
        const uint Api = 18;
        const uint CompatibleUsbProjection = 2;
        internal const string ReceiverName = "Karina";
        IntPtr module;
        ulong session;
        bool initialized, listening, preciseTimer;
        readonly string directory;

        internal IPhoneMirrorEngine(string directory) { this.directory = directory; }
        public bool HasSession { get { return session != 0; } }
        internal string WirelessHost { get { return Path.Combine(directory, "Wireless", "iPhoneMirror.WirelessHost.exe"); } }
        public string DriverTool { get { return Path.Combine(directory, "iPhoneMirror.Driver.exe"); } }

        public void Initialize()
        {
            if (initialized) return;
            string path = Path.Combine(directory, Core);
            if (!File.Exists(path)) throw new IOException(Localization.Text("В сборке отсутствует компонент iPhone. Установите полный пакет Karina."));
            foreach (string library in new[] { "mfplat.dll", "mf.dll", "d3d11.dll", "dxgi.dll" })
                if (!File.Exists(Path.Combine(Environment.SystemDirectory, library)))
                    throw new IOException(library + Localization.Text(" отсутствует. Проверьте мультимедийные компоненты Windows и драйвер видеокарты. В Windows N установите Media Feature Pack."));
            // Resolve native dependencies from the bundled core directory and System32.
            module = LoadLibraryEx(path, IntPtr.Zero, 0x100 | 0x800);
            if (module == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), Localization.Text("Не удалось загрузить компонент iPhone. Переустановите полную сборку Karina и проверьте компоненты Visual C++ x64."));
            try
            {
                if (im_api_version() != Api) throw new IOException(Localization.Text("Версия компонента iPhone не соответствует этой сборке Karina."));
                Check(im_initialize(), Localization.Text("Не удалось запустить компонент iPhone"));
                initialized = true;
            }
            catch
            {
                FreeLibrary(module);
                module = IntPtr.Zero;
                throw;
            }
        }

        public Device[] Devices(bool wiFi, bool refreshMetadata)
        {
            uint count = 0;
            Check(wiFi ? im_refresh_wireless_devices(null, ref count) : im_refresh_devices_ex(null, ref count, refreshMetadata ? 1 : 0),
                Localization.Text("Не удалось обновить список iPhone"), !wiFi);
            for (int attempt = 0; attempt < 3 && count != 0; attempt++)
            {
                if (count > 64) throw new IOException(Localization.Text("Компонент iPhone вернул слишком много устройств."));
                var devices = new Device[count];
                int result = wiFi ? im_refresh_wireless_devices(devices, ref count) : im_refresh_devices_ex(devices, ref count, 0);
                if (result == -3) continue;
                Check(result, Localization.Text("Не удалось получить список iPhone"), !wiFi);
                return devices.Take((int)count).Where(d => !string.IsNullOrEmpty(d.Id) && (wiFi || d.UsbConnected != 0)).ToArray();
            }
            return new Device[0];
        }

        public void Listen()
        {
            if (!File.Exists(WirelessHost)) throw new IOException(Localization.Text("В сборке отсутствует приёмник AirPlay."));
            Check(im_wireless_receiver_start_ex(ReceiverName, WirelessHost, 1920, 1080, 60), Localization.Text("Не удалось запустить AirPlay"));
            listening = true;
        }

        public bool ReceiverReady()
        {
            int running, ready;
            Check(im_wireless_receiver_get_status(out running, out ready), Localization.Text("Не удалось проверить состояние AirPlay"));
            if (running == 0) throw new IOException(Localization.Text("Приёмник AirPlay завершился. Проверьте журнал и доступ к частной сети в брандмауэре Windows."));
            return ready != 0;
        }

        public void Start(Device device, bool wiFi, bool usbCompatibility)
        {
            if (!wiFi && !File.Exists(Path.Combine(directory, "libusb-1.0.dll")))
                throw new IOException(Localization.Text("Отсутствует библиотека USB. Установите полный пакет Karina."));
            var options = new CaptureOptions
            {
                Size = (uint)Marshal.SizeOf(typeof(CaptureOptions)), ApiVersion = Api, PlayAudio = 1, Volume = 1,
                UsbMode = !wiFi && usbCompatibility ? CompatibleUsbProjection : 0
            };
            // The native session performs the authoritative driver check and USB
            // configuration switch. A legacy libusb0 probe can reject other supported
            // backends and enters the USB filter unnecessarily before capture.
            Check(wiFi ? im_wireless_session_create(device.Id, ref options, out session) : im_session_create(device.Id, ref options, out session),
                Localization.Text("Не удалось начать трансляцию"), !wiFi);
        }

        public void Attach(IntPtr window)
        {
            if (window == IntPtr.Zero) throw new IOException(Localization.Text("Не удалось создать окно трансляции iPhone."));
            // The native D3D renderer waits for new frames in 1 ms intervals.
            // Request that resolution only while a preview is attached.
            if (!preciseTimer) preciseTimer = timeBeginPeriod(1) == 0;
            Check(im_session_attach_preview(session, window), Localization.Text("Не удалось открыть изображение iPhone"));
        }

        public CaptureStatus Status()
        {
            var status = new CaptureStatus { Size = (uint)Marshal.SizeOf(typeof(CaptureStatus)), ApiVersion = Api };
            Check(im_session_get_status(session, ref status), Localization.Text("Не удалось проверить трансляцию"));
            return status;
        }

        public bool HasVideoFrame()
        {
            long timestamp;
            Check(im_session_get_latest_video_timestamp(session, out timestamp), Localization.Text("Не удалось проверить наличие кадра iPhone"));
            return timestamp != 0;
        }

        public BitmapSource CaptureFrame()
        {
            var info = new VideoFrameInfo { Size = (uint)Marshal.SizeOf(typeof(VideoFrameInfo)), ApiVersion = Api };
            byte[] buffer = null;
            uint size = 0;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                int result = im_session_copy_latest_video_frame(session, ref info, buffer, ref size, 0, 0);
                if (result == -3)
                {
                    // The phone can rotate or change resolution between the size query and the copy.
                    if (size == 0 || size > 128 * 1024 * 1024) throw new IOException(Localization.Text("Некорректный размер кадра iPhone."));
                    buffer = new byte[size];
                    continue;
                }
                Check(result, Localization.Text("Не удалось скопировать кадр iPhone"));
                var image = BitmapSource.Create((int)info.Width, (int)info.Height, 96, 96, PixelFormats.Bgr32, null, buffer, (int)info.Stride);
                image.Freeze();
                return image;
            }
            throw new IOException(Localization.Text("Размер кадра iPhone изменился. Повторите снимок."));
        }

        public void Stop()
        {
            if (session == 0) return;
            ulong handle = session;
            session = 0;
            try { Check(im_session_stop(handle), Localization.Text("Windows не подтвердила завершение трансляции")); }
            finally
            {
                try { im_session_destroy(handle); }
                finally
                {
                    if (preciseTimer) timeEndPeriod(1);
                    preciseTimer = false;
                }
            }
        }

        public void StopListening()
        {
            if (!listening) return;
            listening = false;
            im_wireless_receiver_stop();
        }

        public void Dispose()
        {
            if (module == IntPtr.Zero) return;
            try
            {
                try { Stop(); }
                finally
                {
                    try { StopListening(); }
                    finally { if (initialized) im_shutdown(); }
                }
            }
            finally
            {
                initialized = false;
                FreeLibrary(module);
                module = IntPtr.Zero;
            }
        }

        static void Check(int code, string message, bool usb = false)
        {
            if (code == 0) return;
            string detail = Marshal.PtrToStringUni(im_last_error());
            Trace.WriteLine("iPhoneMirror: " + code + " " + detail);
            string guidance = usb && (code == -4 || code == -7 || code == -9 || code == -10)
                ? Localization.Text(" Для USB: разблокируйте iPhone, проверьте доверие и «Настроить USB в Windows».") : "";
            throw new IOException(message + Localization.Text(" (код ") + code + ")." + guidance +
                (string.IsNullOrWhiteSpace(detail) ? "" : "\n" + detail));
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct Device
        {
            public uint Size, ApiVersion, DeviceId, MuxPort;
            public int State, UsbConnected, PairRecordPresent, LockdownAccessible;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Id;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Name;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string ProductType;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string OsVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string ConnectionType;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 192)] public string Description;
            public string Label { get { return string.IsNullOrWhiteSpace(Name) ? "iPhone" : Name; } }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct CaptureOptions
        {
            public uint Size, ApiVersion, Width, Height, Fps;
            public int PlayAudio;
            public float Volume;
            public uint UsbWidth, UsbHeight, UsbMode, Decoder, Color;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct CaptureStatus
        {
            public uint Size, ApiVersion;
            public int State;
            public uint Width, Height;
            public double Fps, Latency;
            public ulong VideoFrames, AudioPackets;
            public uint SampleRate, Channels;
            public int FailureKind, FailureStage, ErrorCode;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 192)] public string Message;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct VideoFrameInfo
        {
            public uint Size, ApiVersion, Width, Height, Stride, PixelFormat;
            public long Timestamp;
        }

        [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint period);
        [DllImport("winmm.dll")] static extern uint timeEndPeriod(uint period);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr LoadLibraryEx(string file, IntPtr reserved, uint flags);
        [DllImport("kernel32.dll")] static extern bool FreeLibrary(IntPtr handle);
        [DllImport(Core, CallingConvention = CallingConvention.Cdecl)] static extern uint im_api_version();
        [DllImport(Core, CallingConvention = CallingConvention.Cdecl)] static extern int im_initialize();
        [DllImport(Core, CallingConvention = CallingConvention.Cdecl)] static extern void im_shutdown();
        [DllImport(Core, CallingConvention = CallingConvention.Cdecl)] static extern IntPtr im_last_error();
        [DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
        static extern int im_refresh_devices_ex([Out] Device[] devices, ref uint count, int refreshMetadata);
        [DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
        static extern int im_refresh_wireless_devices([Out] Device[] devices, ref uint count);
        [DllImport(Core, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        static extern int im_wireless_receiver_start_ex(string name, string host, uint width, uint height, uint fps);
        [DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
        static extern int im_wireless_receiver_get_status(out int running, out int ready);
        [DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
        static extern void im_wireless_receiver_stop();
        [DllImport(Core, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        static extern int im_session_create(string id, ref CaptureOptions options, out ulong handle);
        [DllImport(Core, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        static extern int im_wireless_session_create(string id, ref CaptureOptions options, out ulong handle);
        [DllImport(Core, CallingConvention = CallingConvention.Cdecl)] static extern int im_session_get_status(ulong handle, ref CaptureStatus status);
        [DllImport(Core, CallingConvention = CallingConvention.Cdecl)] static extern int im_session_attach_preview(ulong handle, IntPtr window);
        [DllImport(Core, CallingConvention = CallingConvention.Cdecl)] static extern int im_session_get_latest_video_timestamp(ulong handle, out long timestamp);
        [DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
        static extern int im_session_copy_latest_video_frame(ulong handle, ref VideoFrameInfo info, [Out] byte[] buffer,
            ref uint bufferSize, uint maxWidth, uint maxHeight);
        [DllImport(Core, CallingConvention = CallingConvention.Cdecl)] static extern int im_session_stop(ulong handle);
        [DllImport(Core, CallingConvention = CallingConvention.Cdecl)] static extern void im_session_destroy(ulong handle);
    }
}
