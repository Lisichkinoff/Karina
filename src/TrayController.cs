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
            menu.Items.Add(new ToolStripMenuItem("Открыть Karina", null, (s, e) => open()) { Name = "open" });
            stopItem = new ToolStripMenuItem("Остановить трансляцию", null, (s, e) => stop()) { Name = "stop", Enabled = false };
            menu.Items.Add(stopItem);
            pinItem = new ToolStripMenuItem("Поверх остальных окон") { Name = "pin", CheckOnClick = true, Enabled = false };
            pinItem.Click += (s, e) => { if (setPinned != null) setPinned(pinItem.Checked); };
            menu.Items.Add(pinItem);
            transferItem = new ToolStripMenuItem("Фото и файлы", null, (s, e) => { if (transfer != null) transfer(); }) { Name = "transfer", Enabled = false };
            menu.Items.Add(transferItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("Выйти из Karina", null, (s, e) => exit()) { Name = "exit" });
            notification = new NotifyIcon { Icon = icon, Text = "Karina — настройки трансляции", ContextMenuStrip = menu, Visible = true };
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
            if (disposed) return;
            stopItem.Enabled = running;
            pinItem.Enabled = running;
            notification.Text = running ? "Karina — трансляция активна" : "Karina — настройки трансляции";
        }

        public void SetPinned(bool pinned) { if (!disposed) pinItem.Checked = pinned; }
        public void SetTransferAvailable(bool available) { if (!disposed) transferItem.Enabled = available; }

        public void ExplainHidden()
        {
            if (disposed) return;
            balloonAction = null;
            notification.ShowBalloonTip(3500, "Karina в трее", "Настройки скрыты. Дважды нажмите на значок Karina рядом с часами, чтобы открыть их.", ToolTipIcon.Info);
        }

        public void FileTransferNotice(string message, bool failed)
        {
            if (disposed) return;
            balloonAction = null;
            notification.ShowBalloonTip(6000, "Karina — передача файла", message, failed ? ToolTipIcon.Warning : ToolTipIcon.Info);
        }

        public void ReceivedFilesNotice(string message, Action openFolder)
        {
            if (disposed) return;
            balloonAction = openFolder;
            notification.ShowBalloonTip(6000, "Karina — получено из Android", message, ToolTipIcon.Info);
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
