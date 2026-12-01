using System;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DeskLink.Transfer;

namespace DeskLink.Assistance
{
    // WindowsFormsHost paints into its own HWND. An owned, click-through window can overlay that surface.
    public partial class ViewerStatusWindow : Window
    {
        private readonly Window owner;
        private readonly TransferSession link;
        private readonly IPAddress address;
        private readonly DispatcherTimer poll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        private bool measuring, closed, positionPending;

        internal ViewerStatusWindow(Window owner, TransferSession link, bool control)
        {
            InitializeComponent();
            Owner = owner; this.owner = owner; this.link = link; address = link.PeerAddress;
            Mode.Text = control ? "键鼠可控" : "仅观看";
            Left = owner.Left; Top = owner.Top;
            owner.LocationChanged += PositionChanged;
            owner.StateChanged += OwnerStateChanged;
            owner.DpiChanged += DpiUpdated;
            owner.SizeChanged += SizeUpdated;
            SizeChanged += SizeUpdated;
            LocationChanged += PositionChanged;
            poll.Tick += Measure;
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            var handle = new WindowInteropHelper(this).Handle;
            const int exStyle = -20, transparent = 0x20, noActivate = 0x08000000;
            SetWindowLong(handle, exStyle, GetWindowLong(handle, exStyle) | transparent | noActivate);
        }

        internal void Open()
        {
            if (closed || owner.WindowState == WindowState.Minimized) return;
            Show(); UpdateLayout(); Position();
        }

        internal void SetResolution(int width, int height) { Resolution.Text = width + " × " + height; }

        internal void Connected()
        {
            Dot.Fill = Brushes.PaleGreen; Network.Text = "已连接";
            poll.Start(); Measure(this, EventArgs.Empty);
        }

        private async void Measure(object sender, EventArgs e)
        {
            if (closed || measuring || !IsVisible) return;
            measuring = true;
            long? elapsed = null;
            try
            {
                using (var ping = new Ping())
                {
                    var reply = await ping.SendPingAsync(address, 1200);
                    if (reply.Status == IPStatus.Success) elapsed = reply.RoundtripTime;
                }
            }
            catch (Exception ex) when (ex is PingException || ex is SocketException || ex is System.Security.SecurityException) { }
            finally { measuring = false; }
            if (closed) return;
            double? rtt = elapsed.HasValue ? elapsed.Value : link.PairedRoundTripMs();
            if (!rtt.HasValue) { Network.Text = "已连接 · 延迟未知"; return; }
            string duration = rtt < 1 ? "<1" : Math.Round(rtt.Value).ToString();
            Network.Text = (elapsed.HasValue ? "Ping " : "TCP ") + duration + " ms";
        }

        private void OwnerStateChanged(object sender, EventArgs e)
        {
            if (owner.WindowState == WindowState.Minimized) Hide();
            else Open();
        }
        private void SizeUpdated(object sender, SizeChangedEventArgs e) { QueuePosition(); }
        private void PositionChanged(object sender, EventArgs e) { QueuePosition(); }
        private void DpiUpdated(object sender, DpiChangedEventArgs e) { QueuePosition(); }

        private void QueuePosition()
        {
            if (closed || positionPending || Dispatcher.HasShutdownStarted) return;
            positionPending = true;
            Dispatcher.BeginInvoke(new Action(() => { positionPending = false; Position(); }), DispatcherPriority.Loaded);
        }

        private void Position()
        {
            if (closed || !IsVisible || !owner.IsVisible || owner.WindowState == WindowState.Minimized) return;
            var handle = new WindowInteropHelper(this).Handle;
            var ownerHandle = new WindowInteropHelper(owner).Handle;
            if (handle == IntPtr.Zero || !GetWindowRect(handle, out var bounds) || !GetClientRect(ownerHandle, out var client)) return;
            var dpi = VisualTreeHelper.GetDpi(owner);
            var corner = new NativePoint { X = client.Right - (int)Math.Round(9 * dpi.DpiScaleX), Y = (int)Math.Round(9 * dpi.DpiScaleY) };
            if (!ClientToScreen(ownerHandle, ref corner)) return;
            int left = corner.X - (bounds.Right - bounds.Left), top = corner.Y;
            const uint noSize = 1, noZOrder = 4, noActivate = 16;
            if (bounds.Left != left || bounds.Top != top) SetWindowPos(handle, IntPtr.Zero, left, top, 0, 0, noSize | noZOrder | noActivate);
        }

        protected override void OnClosed(EventArgs e)
        {
            closed = true; poll.Stop(); poll.Tick -= Measure;
            owner.LocationChanged -= PositionChanged; owner.StateChanged -= OwnerStateChanged; owner.DpiChanged -= DpiUpdated;
            owner.SizeChanged -= SizeUpdated;
            base.OnClosed(e);
        }

        [StructLayout(LayoutKind.Sequential)] private struct Rect { internal int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] private struct NativePoint { internal int X, Y; }
        [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr window, out Rect rect);
        [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr window, ref NativePoint point);
        [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr window, int index);
        [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr window, int index, int value);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out Rect rect);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    }
}
