using System;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Karina;
using Point = System.Drawing.Point;

// Run on an interactive Windows desktop. Never inject into an obscured target.
class ToolbarInputTests
{
    [StructLayout(LayoutKind.Sequential)]
    struct LastInput { public uint size, time; }
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LastInput info);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] static extern void mouse_event(uint flags, int x, int y, uint data, UIntPtr extra);
    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr CreateSyntheticPointerDevice(uint type, uint maxCount, uint feedback);
    [DllImport("user32.dll", SetLastError = true)] static extern bool InjectSyntheticPointerInput(IntPtr device, ref PointerInput pointer, uint count);
    [DllImport("user32.dll")] static extern void DestroySyntheticPointerDevice(IntPtr device);

    // POINTER_TYPE_INFO on x64. No optional pen pressure or touch contact area.
    [StructLayout(LayoutKind.Explicit, Size = 152)]
    struct PointerInput
    {
        [FieldOffset(0)] public uint type;
        [FieldOffset(8)] public uint pointerType;
        [FieldOffset(12)] public uint id;
        [FieldOffset(20)] public uint flags;
        [FieldOffset(40)] public Point location;
        [FieldOffset(56)] public Point rawLocation;
    }

    static Point? movedTo;
    static async Task Tap(string kind, Point point, IntPtr target)
    {
        if (WindowFromPoint(point) != target) throw new Exception("Test toolbar is obscured");
        if (kind == "mouse")
        {
            System.Windows.Forms.Cursor.Position = point;
            movedTo = point;
            await Task.Delay(40);
            var actual = System.Windows.Forms.Cursor.Position;
            if (Math.Abs(actual.X - point.X) > 2 || Math.Abs(actual.Y - point.Y) > 2 || WindowFromPoint(actual) != target)
                throw new Exception("Test window moved. Expected " + point + ", cursor " + actual);
            mouse_event(2, 0, 0, 0, UIntPtr.Zero);
            mouse_event(4, 0, 0, 0, UIntPtr.Zero);
        }
        else
        {
            // ScreenTouchInjection is specific to the second screen and deliberately
            // filters cursor movement. Use ordinary Windows input for both pointers.
            uint type = kind == "touch" ? 2u : 3u;
            IntPtr device = CreateSyntheticPointerDevice(type, 1, 3);
            if (device == IntPtr.Zero) throw new Win32Exception();
            try
            {
                // InjectSyntheticPointerInput addresses the virtual desktop from its
                // top left. PointToScreen and WindowFromPoint use the primary origin.
                var desktop = System.Windows.Forms.SystemInformation.VirtualScreen;
                var relative = new Point(point.X - desktop.Left, point.Y - desktop.Top);
                if (!desktop.Contains(point) || WindowFromPoint(point) != target ||
                    System.Windows.Forms.SystemInformation.VirtualScreen != desktop)
                    throw new Exception("Test display configuration changed");
                var input = new PointerInput { type = type, pointerType = type, id = 1,
                    location = relative, rawLocation = relative, flags = 0x10006 };
                if (!InjectSyntheticPointerInput(device, ref input, 1)) throw new Win32Exception();
                await Task.Delay(70);
                input.flags = 0x40000;
                if (!InjectSyntheticPointerInput(device, ref input, 1)) throw new Win32Exception();
            }
            finally { DestroySyntheticPointerDevice(device); }
        }
    }

    static async Task Run()
    {
        var input = new LastInput { size = (uint)Marshal.SizeOf(typeof(LastInput)) };
        for (int attempt = 0; ; attempt++)
        {
            if (GetLastInputInfo(ref input) && unchecked((uint)Environment.TickCount - input.time) >= 3000) break;
            if (attempt == 40) throw new Exception("Test requires an idle desktop. No test input was sent.");
            await Task.Delay(500);
        }
        var theme = LocalizedXaml.Load<Window>("MainWindow.xaml");
        var owner = new Window { Width = 560, Height = 300, Title = "Karina toolbar input test",
            Topmost = true, Left = 0, Top = 0, ResizeMode = ResizeMode.NoResize, WindowStyle = WindowStyle.None,
            Content = new TextBlock { Text = "Karina · Проверка панели", HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center } };
        Point original = System.Windows.Forms.Cursor.Position;
        try
        {
            owner.Show();
            owner.Activate();
            var handle = new WindowInteropHelper(owner).Handle;
            owner.PreviewMouseDown += (s,e) => Console.WriteLine("Owner click at {0}", e.GetPosition(owner));
            int calls = 0;
            bool lostFocus = false;
            using (var toolbar = new MirrorToolbar(theme, handle, value => calls++, () => {}, null, null,
                () => {}, Console.WriteLine, null, true, () => {}))
            {
                toolbar.Configure(1, 0, false);
                var panel = (Window)typeof(MirrorToolbar).GetField("window", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(toolbar);
                panel.Activated += (s,e) => lostFocus = true;
                await Task.Delay(500);
                if (GetForegroundWindow() != handle && System.Windows.Forms.Cursor.Position == original)
                {
                    var blank = owner.PointToScreen(new System.Windows.Point(120, 120));
                    await Tap("mouse", new Point((int)blank.X, (int)blank.Y), handle);
                    await Task.Delay(350);
                }
                Console.WriteLine("Owner {0}, foreground {1}, active {2}", handle, GetForegroundWindow(), owner.IsActive);
                int messages = 0, failures = 0;
                var source = HwndSource.FromHwnd(new WindowInteropHelper(panel).Handle);
                source.AddHook(delegate(IntPtr hwnd, int message, IntPtr w, IntPtr l, ref bool handled) {
                    if (message == 0x246 || message == 0x240 || message == 0x201 || message == 0x203)
                    {
                        messages++;
                        Console.WriteLine("Native message 0x{0:X}, position 0x{1:X}", message, l.ToInt64());
                    }
                    return IntPtr.Zero;
                });
                var pin = (Button)panel.FindName("MirrorPin");
                var center = pin.PointToScreen(new System.Windows.Point(pin.ActualWidth / 2, pin.ActualHeight / 2));
                foreach (string kind in new[] { "mouse", "touch", "pen" })
                {
                    IntPtr foreground = GetForegroundWindow();
                    if (foreground != handle || !owner.IsActive)
                        throw new Exception("The test mirror must be in the foreground on an idle, interactive desktop.");
                    int before = calls;
                    messages = 0;
                    try
                    {
                        await Tap(kind, new Point((int)center.X, (int)center.Y), new WindowInteropHelper(panel).Handle);
                        await Task.Delay(600);
                        Console.WriteLine("{0} native down={1}, commands={2}, foreground before={3}, after={4}, toolbar activated={5}",
                            kind, messages, calls - before, foreground, GetForegroundWindow(), lostFocus);
                        if (calls != before + 1 || lostFocus || GetForegroundWindow() != foreground || foreground != handle)
                            failures++;
                    }
                    catch (Exception error) { Console.WriteLine(kind + " " + error.Message); failures++; }
                }
                if (failures != 0) throw new Exception("Input checks failed: " + failures);
            }
        }
        finally
        {
            Point current = System.Windows.Forms.Cursor.Position;
            if (movedTo.HasValue && Math.Abs(current.X - movedTo.Value.X) <= 2 && Math.Abs(current.Y - movedTo.Value.Y) <= 2)
                System.Windows.Forms.Cursor.Position = original;
            owner.Close();
            theme.Close();
        }
    }

    [STAThread]
    static int Main()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Startup += async (s,e) =>
        {
            try { await Run(); app.Shutdown(0); }
            catch (Exception error) { Console.Error.WriteLine(error); app.Shutdown(1); }
        };
        return app.Run();
    }
}
