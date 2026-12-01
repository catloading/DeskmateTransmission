using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using DeskLink.Transfer;
using Microsoft.Win32;

namespace DeskLink.Assistance
{
    public partial class AssistanceWindow : Window
    {
        private enum Stage { Requesting, Asking, OpeningShare, OpeningViewer, Sharing, Viewing, Finished }
        private Stage stage;
        private readonly TransferSession link;
        private readonly Guid id;
        private readonly string peerName;
        private readonly Func<bool> stillPaired;
        private readonly DispatcherTimer deadline = new DispatcherTimer();
        internal SharedDesktop SharingSession { get; private set; }
        private DesktopViewer viewer;
        private ViewerStatusWindow status;
        private int remoteWidth, remoteHeight;
        internal string Outcome { get; private set; }
        internal bool IsSharing { get { return stage == Stage.OpeningShare || stage == Stage.Sharing; } }
        internal bool AllowsControl { get; private set; }
        internal event Action SharingStarted;

        internal AssistanceWindow(TransferSession link, Guid id, string name, bool incoming, Func<bool> stillPaired)
        {
            this.link = link; this.id = id; peerName = name; this.stillPaired = stillPaired;
            stage = incoming ? Stage.Asking : Stage.Requesting;
            InitializeComponent(); Title = name + " · 远程协助";
            Heading.Text = incoming ? name + " 请求查看你的桌面" : "等待 " + name + " 允许共享";
            Detail.Text = incoming ? "请选择本次权限。共享后此窗口会收起，你可以在设备会话或同桌传托盘菜单中结束共享。" : "对方确认后，这个窗口会显示对方正在使用的桌面。";
            EndButton.Content = incoming ? "拒绝" : "取消请求";
            if (incoming)
            {
                ViewButton.Visibility = ControlButton.Visibility = Visibility.Visible;
                ShowActivated = false; Topmost = true;
            }
            deadline.Tick += (s, e) => End(AssistEnd.Expired, true, "屏幕协助等待超时，请重新发起。");
            SystemEvents.SessionSwitch += SessionSwitched;
            SystemEvents.PowerModeChanged += PowerChanged;
        }

        internal bool Matches(TransferSession session, Guid? requestId = null)
        { return link == session && (!requestId.HasValue || id == requestId.Value); }

        internal void Begin()
        {
            Show();
            SetDeadline(60);
            if (stage == Stage.Requesting) Post(AssistMessage.Request(id));
        }

        private void SetDeadline(int seconds)
        {
            deadline.Stop(); deadline.Interval = TimeSpan.FromSeconds(seconds); deadline.Start();
        }

        private async void Post(AssistMessage message)
        {
            try { await link.SendAssistance(message); }
            catch (Exception) { if (stage != Stage.Finished) End(AssistEnd.Unavailable, false, "当前设备连接已断开。"); }
        }

        private void GrantView(object sender, RoutedEventArgs e) { StartSharing(false); }
        private void GrantControl(object sender, RoutedEventArgs e) { StartSharing(true); }

        private void StartSharing(bool control)
        {
            if (stage != Stage.Asking) return;
            if (!stillPaired()) { Lost(); return; }
            stage = Stage.OpeningShare;
            ViewButton.Visibility = ControlButton.Visibility = Visibility.Collapsed;
            AllowsControl = control;
            EndButton.Content = "结束共享"; Topmost = false;
            Heading.Text = "等待 " + peerName + " 连接桌面";
            Detail.Text = control ? "本次已允许对方使用鼠标和键盘。" : "本次仅允许观看。";
            SetDeadline(35);
            try
            {
                SharingSession = new SharedDesktop(id, link.PeerAddress, control);
                SharingSession.Connected += () => Later(() =>
                {
                    if (stage != Stage.OpeningShare) return;
                    stage = Stage.Sharing; deadline.Stop();
                    Heading.Text = "正在向 " + peerName + " 共享桌面";
                });
                SharingSession.Ended += () => Later(() => End(AssistEnd.Finished, true, "屏幕共享已结束。"));
                string password = DesktopSharing.NewPassword();
                string ticket = SharingSession.Open(link.LocalAddress, password);
                if (stage != Stage.OpeningShare || !stillPaired()) { Lost(); return; }
                SharingStarted?.Invoke();
                Hide();
                Post(AssistMessage.Grant(id, control, ticket, password));
            }
            catch (Exception ex) { NativeFailure(ex); }
        }

        internal void Receive(AssistMessage message)
        {
            if (message.Id != id || stage == Stage.Finished) return;
            if (message.Action == AssistAction.End)
            {
                End(message.Reason, false, ReasonText(message.Reason)); return;
            }
            if (stage != Stage.Requesting || (message.Action != AssistAction.GrantView && message.Action != AssistAction.GrantControl)) return;
            if (!stillPaired()) { Lost(); return; }
            stage = Stage.OpeningViewer; SetDeadline(35);
            bool control = message.Action == AssistAction.GrantControl;
            Actions.Visibility = Visibility.Collapsed;
            SizeToContent = SizeToContent.Manual; ResizeMode = ResizeMode.CanResize;
            Width = Math.Min(1000, SystemParameters.WorkArea.Width);
            Height = Math.Min(710, SystemParameters.WorkArea.Height);
            MinWidth = 360; MinHeight = 240;
            Left = SystemParameters.WorkArea.Left + (SystemParameters.WorkArea.Width - Width) / 2;
            Top = SystemParameters.WorkArea.Top + (SystemParameters.WorkArea.Height - Height) / 2;
            Viewport.Visibility = Visibility.Visible;
            try
            {
                status = new ViewerStatusWindow(this, link, control);
                viewer = new DesktopViewer(); DesktopSurface.Child = viewer;
                Viewport.SizeChanged += (s, e) => FitDesktop();
                viewer.RemoteSizeChanged += (width, height) => Later(() =>
                {
                    if (stage != Stage.OpeningViewer && stage != Stage.Viewing) return;
                    remoteWidth = width; remoteHeight = height;
                    status.SetResolution(width, height); FitDesktop();
                });
                status.Open();
                viewer.Connected += () => Later(() =>
                {
                    if (stage != Stage.OpeningViewer) return;
                    stage = Stage.Viewing; deadline.Stop();
                    status.Connected();
                });
                viewer.Ended += reason => Later(() => End(stage == Stage.OpeningViewer ? AssistEnd.Unavailable : AssistEnd.Finished, true, reason));
                Later(() =>
                {
                    if (stage != Stage.OpeningViewer) return;
                    if (!stillPaired()) { Lost(); return; }
                    try { viewer.Connect(message, link.PeerAddress, Environment.MachineName); }
                    catch (Exception ex) { NativeFailure(ex); }
                });
            }
            catch (Exception ex) { NativeFailure(ex); }
        }

        private void FitDesktop()
        {
            if (remoteWidth <= 0 || remoteHeight <= 0 || Viewport.ActualWidth <= 0 || Viewport.ActualHeight <= 0) return;
            double scale = Math.Min(Viewport.ActualWidth / remoteWidth, Viewport.ActualHeight / remoteHeight);
            DesktopSurface.Width = remoteWidth * scale;
            DesktopSurface.Height = remoteHeight * scale;
        }

        private void Later(Action action)
        {
            if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(action, DispatcherPriority.Normal);
        }

        private void NativeFailure(Exception ex)
        {
            End(AssistEnd.Unavailable, true, "Windows 桌面共享未能启动（0x" + ex.HResult.ToString("X8") + "）。请检查系统桌面共享组件和网络许可。");
        }

        private void SessionSwitched(object sender, SessionSwitchEventArgs e)
        {
            if (e.Reason == SessionSwitchReason.SessionLock || e.Reason == SessionSwitchReason.SessionLogoff ||
                e.Reason == SessionSwitchReason.ConsoleDisconnect || e.Reason == SessionSwitchReason.RemoteDisconnect)
                Later(() => End(AssistEnd.Finished, true, "Windows 会话已锁定或断开，屏幕协助已结束。"));
        }

        private void PowerChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Suspend) Later(() => End(AssistEnd.Finished, true, "电脑进入睡眠，屏幕协助已结束。"));
        }

        internal void Present()
        {
            if (stage == Stage.Finished) return;
            if (!IsVisible) Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
        }

        internal void Lost() { End(AssistEnd.Finished, false, "设备连接已断开，屏幕协助已结束。"); }
        internal void Stop() { End(stage == Stage.Asking ? AssistEnd.Declined : AssistEnd.Finished, true, null); }
        private void EndClicked(object sender, RoutedEventArgs e) { Stop(); }

        private static string ReasonText(AssistEnd reason)
        {
            switch (reason)
            {
                case AssistEnd.Declined: return "对方拒绝了本次屏幕协助。";
                case AssistEnd.Busy: return "对方正在处理另一个屏幕协助会话。";
                case AssistEnd.Expired: return "屏幕协助邀请已过期。";
                case AssistEnd.Unavailable: return "对方的桌面共享组件或网络连接暂不可用。";
                default: return "对方已结束本次屏幕协助。";
            }
        }

        private void End(AssistEnd reason, bool notify, string text)
        {
            if (stage == Stage.Finished) return;
            Finish(reason, notify, text);
            Close();
        }

        private void Finish(AssistEnd reason, bool notify, string text)
        {
            stage = Stage.Finished; Outcome = text; deadline.Stop();
            SystemEvents.SessionSwitch -= SessionSwitched;
            SystemEvents.PowerModeChanged -= PowerChanged;
            try { SharingSession?.Dispose(); }
            finally
            {
                status?.Close(); status = null;
                if (viewer != null) { DesktopSurface.Child = null; viewer.Dispose(); }
                if (notify && link.Connected) Post(AssistMessage.End(id, reason));
            }
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (IsSharing) { e.Cancel = true; Hide(); }
            else if (stage != Stage.Finished) Finish(stage == Stage.Asking ? AssistEnd.Declined : AssistEnd.Finished, true, null);
            base.OnClosing(e);
        }

        protected override void OnClosed(EventArgs e)
        {
            if (stage != Stage.Finished) Finish(AssistEnd.Finished, true, null);
            base.OnClosed(e);
        }

        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            if (e.Key == Key.Escape && (stage == Stage.Asking || stage == Stage.Requesting))
            { e.Handled = true; Stop(); return; }
            base.OnPreviewKeyDown(e);
        }
    }
}
