using System;
using System.Drawing;
using System.Reflection;
using System.Windows.Forms;

namespace Morror
{
    public sealed class TrayController : IDisposable
    {
        readonly NotifyIcon notification;
        readonly ContextMenuStrip menu;
        readonly ToolStripMenuItem stopItem;
        readonly ToolStripMenuItem pinItem;
        readonly ToolStripMenuItem transferItem;
        readonly Icon icon;
        Action balloonAction;
        bool disposed;

        public TrayController(Action open, Action stop, Action exit, Action<bool> setPinned = null, Action transfer = null)
        {
            icon = CreateIcon();
            menu = new ContextMenuStrip();
            menu.Items.Add(new ToolStripMenuItem(Localization.Text("Открыть Karina"), null, (s, e) => open()) { Name = "open" });
            stopItem = new ToolStripMenuItem(Localization.Text("Остановить трансляцию"), null, (s, e) => stop()) { Name = "stop", Enabled = false };
            menu.Items.Add(stopItem);
            pinItem = new ToolStripMenuItem(Localization.Text("Поверх остальных окон")) { Name = "pin", CheckOnClick = true, Enabled = false };
            pinItem.Click += (s, e) => { if (setPinned != null) setPinned(pinItem.Checked); };
            menu.Items.Add(pinItem);
            transferItem = new ToolStripMenuItem(Localization.Text("Фото и файлы"), null, (s, e) => { if (transfer != null) transfer(); }) { Name = "transfer", Enabled = false };
            menu.Items.Add(transferItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem(Localization.Text("Выйти из Karina"), null, (s, e) => exit()) { Name = "exit" });
            notification = new NotifyIcon { Icon = icon, Text = Localization.Text("Karina — настройки трансляции"), ContextMenuStrip = menu, Visible = true };
            notification.DoubleClick += (s, e) => open();
            notification.BalloonTipClicked += (s, e) =>
            {
                var action = balloonAction ?? open;
                balloonAction = null;
                action();
            };
        }

        public void SetRunning(bool running)
        {
            SetRunning(running ? 1 : 0);
        }

        internal void SetRunning(int streams, bool camera = false)
        {
            if (disposed) return;
            stopItem.Enabled = streams != 0 || camera;
            stopItem.Text = Localization.Text(camera && streams == 0 ? "Выключить камеру" :
                streams > 1 || camera ? "Остановить все трансляции" : "Остановить трансляцию");
            pinItem.Enabled = streams == 1;
            notification.Text = camera ? Localization.Text("Karina — камера включена") :
                streams > 0 ? Localization.Text("Karina — трансляция активна") : Localization.Text("Karina — настройки трансляции");
        }

        public void SetPinned(bool pinned) { if (!disposed) pinItem.Checked = pinned; }
        public void SetTransferAvailable(bool available) { if (!disposed) transferItem.Enabled = available; }

        public void ExplainHidden()
        {
            if (disposed) return;
            balloonAction = null;
            notification.ShowBalloonTip(3500, Localization.Text("Karina в трее"), Localization.Text("Настройки скрыты. Дважды нажмите на значок Karina рядом с часами, чтобы открыть их."), ToolTipIcon.Info);
        }

        public void FileTransferNotice(string message, bool failed)
        {
            if (disposed) return;
            balloonAction = null;
            notification.ShowBalloonTip(6000, Localization.Text("Karina — передача файла"), message, failed ? ToolTipIcon.Warning : ToolTipIcon.Info);
        }

        public void ReceivedFilesNotice(string message, Action openFolder)
        {
            if (disposed) return;
            balloonAction = openFolder;
            notification.ShowBalloonTip(6000, Localization.Text("Karina — получено из Android"), message, ToolTipIcon.Info);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            notification.Visible = false;
            notification.Dispose();
            menu.Dispose();
            icon.Dispose();
        }

        static Icon CreateIcon()
        {
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Karina.ico"))
            using (var source = new Icon(stream, 32, 32)) return (Icon)source.Clone();
        }
    }
}
