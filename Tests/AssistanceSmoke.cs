using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Xml;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using DeskLink.Assistance;
using DeskLink.Transfer;
using RDPCOMAPILib;

namespace DeskLink.Tests
{
    internal static class AssistanceSmoke
    {
        private static readonly Size SourceSize = new Size(640, 400);
        private static readonly Color First = Color.FromArgb(236, 54, 161), Second = Color.FromArgb(62, 213, 95);

        private static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }

        private static void Until(Func<bool> ready, string step, Process child = null)
        {
            var clock = Stopwatch.StartNew();
            while (!ready())
            {
                if (child != null && child.HasExited) throw new Exception("Viewer exited at " + step + ": " + child.StandardError.ReadToEnd());
                if (clock.Elapsed.TotalSeconds > (child == null ? 15 : 30)) throw new TimeoutException(step);
                Application.DoEvents();
                Thread.Sleep(15);
            }
        }

        private static Form SourceWindow()
        {
            var area = Screen.PrimaryScreen.Bounds;
            return new Form {
                Text = "同桌传 · 共享测试色块 " + Guid.NewGuid().ToString("N"),
                StartPosition = FormStartPosition.Manual,
                Location = area.Location,
                ClientSize = SourceSize, BackColor = First,
                FormBorderStyle = FormBorderStyle.None, MaximizeBox = false, TopMost = true
            };
        }

        [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);

        // Measure the painted frame itself, including the edges, rather than just the outer WPF/ActiveX box.
        private static Size PaintedFrame(DesktopViewer view, Color color)
        {
            using (var image = new Bitmap(view.Width, view.Height))
            using (var graphics = Graphics.FromImage(image))
            {
                var dc = graphics.GetHdc();
                try { if (!PrintWindow(view.Handle, dc, 3)) return Size.Empty; }
                finally { graphics.ReleaseHdc(dc); }
                bool Matches(int x, int y)
                {
                    var rgb = image.GetPixel(x, y);
                    return Math.Abs(rgb.R - color.R) < 12 && Math.Abs(rgb.G - color.G) < 12 && Math.Abs(rgb.B - color.B) < 12;
                }
                int left = 0, right = image.Width - 1, top = 0, bottom = image.Height - 1;
                while (left <= right && !Matches(left, image.Height / 2)) left++;
                while (right >= left && !Matches(right, image.Height / 2)) right--;
                while (top <= bottom && !Matches(image.Width / 2, top)) top++;
                while (bottom >= top && !Matches(image.Width / 2, bottom)) bottom--;
                return new Size(right - left + 1, bottom - top + 1);
            }
        }

        private static void CheckFit(AssistanceWindow window, DesktopViewer view, Color color)
        {
            var viewport = window.Viewport;
            Until(() =>
            {
                var origin = viewport.PointToScreen(new System.Windows.Point());
                var corner = viewport.PointToScreen(new System.Windows.Point(viewport.ActualWidth, viewport.ActualHeight));
                var scale = Math.Min((corner.X - origin.X) / SourceSize.Width, (corner.Y - origin.Y) / SourceSize.Height);
                var frame = PaintedFrame(view, color);
                return Math.Abs(frame.Width - SourceSize.Width * scale) <= 3 && Math.Abs(frame.Height - SourceSize.Height * scale) <= 3;
            }, "actual pixels did not fit the viewport with the remote aspect ratio");
        }

        [DllImport("user32.dll", EntryPoint="WindowFromPhysicalPoint")] private static extern IntPtr WindowFromPoint(Point point);
        [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr window, int index);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);
        [DllImport("user32.dll")] private static extern bool IsChild(IntPtr parent, IntPtr child);
        [DllImport("user32.dll")] private static extern bool ScreenToClient(IntPtr window, ref Point point);
        [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr window, ref Point point);
        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

        // Park the native pointer on the isolated source, then click the scaled viewer child at 3/4, 2/3.
        // The sharer checks the received coordinates. Type only after the test form receives focus.
        private static void ExerciseControl(DesktopViewer view, IntPtr source)
        {
            var pixel = new Point(view.ClientSize.Width * 3 / 4, view.ClientSize.Height * 2 / 3);
            var client = view.PointToScreen(pixel);
            IntPtr target = WindowFromPoint(client);
            Check(target == view.Handle || IsChild(view.Handle, target), "Expected the synthetic viewer under the click");
            Check(ScreenToClient(target, ref client), "Viewer coordinates unavailable");
            var coordinates = new IntPtr((client.Y << 16) | (client.X & 0xffff));
            var park = new Point(160, 100);
            Check(ClientToScreen(source, ref park) && WindowFromPoint(park) == source, "Synthetic source is covered");
            Cursor.Position = park;
            Until(() => WindowFromPoint(Cursor.Position) == source, "Test pointer is outside the synthetic form");
            SendMessage(target, 0x0201, new IntPtr(1), coordinates);
            SendMessage(target, 0x0202, IntPtr.Zero, coordinates);
            Until(() => GetForegroundWindow() == source, "test source did not receive focus");
            // On one PC the host click also deactivates the viewer. Notify the native viewer
            // of focus as on a second PC while the isolated form keeps the real keyboard focus.
            const int wmSetFocus = 0x0007, wmKillFocus = 0x0008;
            Application.DoEvents();
            SendMessage(target, wmSetFocus, IntPtr.Zero, IntPtr.Zero);
            try
            {
                Check(GetForegroundWindow() == source, "Synthetic form lost focus before typing");
                var input = (IRDPViewerInputSink)view.GetOcx();
                input.SendKeyboardEvent(RDPSRAPI_KBD_CODE_TYPE.RDPSRAPI_KBD_CODE_UNICODE, 'q', false, false, false);
                input.SendKeyboardEvent(RDPSRAPI_KBD_CODE_TYPE.RDPSRAPI_KBD_CODE_UNICODE, 'q', true, false, false);
            }
            finally { SendMessage(target, wmKillFocus, IntPtr.Zero, IntPtr.Zero); }
        }

        internal static void Viewer(string root)
        {
            var profile = new LocalStore(Path.Combine(root, "assist-guest"));
            var offer = File.ReadAllLines(Path.Combine(root, "assist-pair"));
            using (var net = new DeviceNetwork(profile.Root, "观看测试"))
            using (var link = new TransferSession(Pairing.Join(offer[0], offer[1], "观看测试", CancellationToken.None, net.Local),
                () => profile.Folder, profile, true))
            {
                var messages = new ConcurrentQueue<AssistMessage>(); link.AssistanceReceived += messages.Enqueue;
                link.Start();
                Until(() => link.SupportsAssistance, "viewer capability");
                var app = new App(); app.InitializeComponent(); app.ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown;
                try
                {
                    foreach (bool control in new[] { false, true })
                    {
                        Guid call = Guid.NewGuid();
                        var window = new AssistanceWindow(link, call, "共享测试", false, () => link.Connected);
                        app.MainWindow = window;
                        try
                        {
                            window.Begin();
                            Until(() => messages.Any(m => m.Id == call), "host approval");
                            var grant = messages.Single(m => m.Id == call);
                            Check(grant.Action == (control ? AssistAction.GrantControl : AssistAction.GrantView), "Unexpected grant");
                            window.Receive(grant);
                            window.Width = 445; window.Height = 345;
                            var area = System.Windows.SystemParameters.WorkArea;
                            window.Left = area.Right - window.Width - 12; window.Top = area.Top + 28;
                            var view = (DesktopViewer)window.DesktopSurface.Child;
                            bool connected = false; view.Connected += () => connected = true;
                            Until(() => connected || !window.IsVisible, "native viewer connect");
                            Check(connected, "Native connection failed: " + window.Outcome);
                            var hud = window.OwnedWindows.OfType<ViewerStatusWindow>().Single();
                            Until(() => hud.Resolution.Text == SourceSize.Width + " × " + SourceSize.Height &&
                                (hud.Network.Text.StartsWith("Ping ") || hud.Network.Text.StartsWith("TCP ") || hud.Network.Text.Contains("延迟未知")), "live HUD metrics");
                            Check(window.Actions.Visibility == System.Windows.Visibility.Collapsed &&
                                Math.Abs(window.Viewport.ActualHeight - ((System.Windows.FrameworkElement)window.Content).ActualHeight) < 1,
                                "Viewer header still occupies desktop space");
                            CheckFit(window, view, First);
                            if (!control)
                            {
                                window.Width = 365; window.Height = 245; window.UpdateLayout();
                                CheckFit(window, view, First);
                            }
                            var before = view.Width;
                            window.WindowState = System.Windows.WindowState.Maximized;
                            Until(() => view.Width > before, "maximize did not grow the video surface");
                            CheckFit(window, view, First);
                            window.Activate();
                            var hudHwnd = new System.Windows.Interop.WindowInteropHelper(hud).Handle;
                            Until(() =>
                            {
                                if (!GetWindowRect(hudHwnd, out var bounds)) return false;
                                var edge = window.Viewport.PointToScreen(new System.Windows.Point(window.Viewport.ActualWidth - 9, 9));
                                var hit = WindowFromPoint(new Point((bounds.Left + bounds.Right) / 2, (bounds.Top + bounds.Bottom) / 2));
                                const int noActivateAndClickThrough = 0x08000020;
                                return Math.Abs(bounds.Right - edge.X) <= 2 && Math.Abs(bounds.Top - edge.Y) <= 2 &&
                                    (GetWindowLong(hudHwnd, -20) & noActivateAndClickThrough) == noActivateAndClickThrough &&
                                    hit != hudHwnd && !IsChild(hudHwnd, hit);
                            }, "HUD failed to follow the top-right corner or intercepted input");
                            if (!control)
                            {
                                window.WindowState = System.Windows.WindowState.Minimized;
                                Until(() => !hud.IsVisible, "HUD remained visible after minimize");
                                window.WindowState = System.Windows.WindowState.Normal;
                                Until(() => hud.IsVisible, "HUD missing after restore");
                                CheckFit(window, view, First);
                            }
                            if (!control)
                                ((IRDPSRAPIViewer)view.GetOcx()).RequestControl(CTRL_LEVEL.CTRL_LEVEL_INTERACTIVE);
                            link.SendText(Guid.NewGuid(), "first-" + call);
                            CheckFit(window, view, Second);
                            if (control) ExerciseControl(view, new IntPtr(long.Parse(offer[2])));
                            link.SendText(Guid.NewGuid(), "second-" + call);
                            Until(() => !window.IsVisible, "sharer stop did not close actual viewer window");
                        }
                        finally { if (window.IsVisible) window.Close(); }
                    }
                }
                finally { app.Shutdown(); }
            }
        }

        private static void RestrictTo(SharedDesktop host, Form source)
        {
            var rect = source.RectangleToScreen(source.ClientRectangle);
            host.Session.SetDesktopSharedRect(rect.Left, rect.Top, rect.Right, rect.Bottom);
            var filter = host.Session.ApplicationFilter; filter.Enabled = true;
            IRDPSRAPIWindow target = null;
            Until(() => (target = filter.Windows.Cast<IRDPSRAPIWindow>().FirstOrDefault(w => w.Name == source.Text)) != null,
                "native filter could not find the synthetic source window");
            foreach (IRDPSRAPIApplication app in filter.Applications)
                if (app.Shared) app.Shared = false;
            foreach (IRDPSRAPIWindow window in filter.Windows)
                if (window.Shared) window.Shared = false;
            target.Shared = true;
            Check(filter.Enabled && target.Shared && !filter.Windows.Cast<IRDPSRAPIWindow>().Any(w => w.Shared && w.Id != target.Id),
                "Test source is not isolated");
        }

        internal static void VerifyHiddenShare(AssistanceWindow share, AssistMessage grant, IPAddress peer, Action stop)
        {
            using (var source = SourceWindow())
            using (var form = new Form { Text = "观看共享测试色块", ClientSize = SourceSize, StartPosition = FormStartPosition.Manual,
                Location = new Point(Screen.PrimaryScreen.WorkingArea.Right - SourceSize.Width - 12, 50) })
            using (var view = new DesktopViewer())
            {
                source.Show(); Application.DoEvents();
                // The test peer holds the invitation in memory and attaches only after this filter is in place.
                RestrictTo(share.SharingSession, source);
                bool connected = false, ended = false;
                view.Connected += () => connected = true; view.Ended += reason => ended = true;
                form.Controls.Add(view); form.Show(); Application.DoEvents();
                view.Connect(grant, peer, "共享状态测试");
                Until(() => connected || ended, "viewer attached to the hidden WPF sharer");
                Check(connected && !share.IsVisible, "Sharing dialog should be hidden throughout the live session");
                Until(() => PaintedFrame(view, First).Width > 0, "hidden share first frame");
                share.Present(); share.Close();
                Check(!share.IsVisible && share.IsSharing, "Window close disposed the active share");
                source.BackColor = Second; source.Refresh();
                Until(() => PaintedFrame(view, Second).Width > 0, "closing the host window interrupted live updates");
                stop();
                Until(() => ended, "tray stop did not end the live desktop connection");
            }
        }

        private static void CheckInvitationRoutes()
        {
            var peer = IPAddress.Parse("192.0.2.10");
            const string routes = "<E><A ID='test'/><C><T ID='1' SID='0'><L P='53000' N='192.0.2.9'/>" +
                "<L P='53001' N='192.0.2.10'/></T></C></E>";
            var ticket = new XmlDocument { XmlResolver = null };
            ticket.LoadXml(DesktopSharing.ForAddress(routes, peer));
            var endpoints = ticket.SelectNodes("/E/C/T/L").Cast<XmlElement>().ToList();
            Check(endpoints.Count == 1 && endpoints[0].GetAttribute("N") == peer.ToString() &&
                endpoints[0].GetAttribute("P") == "53001", "Invitation retained the wrong adapter or port");
            try { DesktopSharing.ForAddress(routes, IPAddress.Parse("192.0.2.11")); }
            catch (InvalidDataException) { return; }
            throw new Exception("Accepted an ambiguous desktop route");
        }

        internal static void Run(string root)
        {
            CheckInvitationRoutes();
            Check(DesktopSharing.Available, "Missing Windows Desktop Sharing component");
            var profile = new LocalStore(Path.Combine(root, "assist-host"));
            using (var net = new DeviceNetwork(profile.Root, "共享测试"))
            using (var invite = new Invitation("共享测试", net.Local))
            using (var source = SourceWindow())
            {
                source.Show(); Application.DoEvents();
                File.WriteAllLines(Path.Combine(root, "assist-pair"), new[] { Discovery.Addresses().First().Ip + ":" + invite.Port, invite.Code, source.Handle.ToInt64().ToString() });
                bool clicked = false, typed = false;
                source.MouseDown += (s, e) =>
                {
                    if (e.Button == MouseButtons.Left && Math.Abs(e.X - SourceSize.Width * 3 / 4) <= 3 &&
                        Math.Abs(e.Y - SourceSize.Height * 2 / 3) <= 3) clicked = true;
                };
                source.KeyPress += (s, e) => { if (e.KeyChar == 'q') typed = true; };
                var start = new ProcessStartInfo(Process.GetCurrentProcess().MainModule.FileName, "assist-viewer \"" + root + "\"")
                    { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
                using (var child = Process.Start(start))
                try
                {
                    Until(() => invite.Accepted.IsCompleted, "test pairing", child);
                    using (var link = new TransferSession(invite.Accepted.GetAwaiter().GetResult(), () => profile.Folder, profile, true))
                    {
                        var requests = new ConcurrentQueue<AssistMessage>();
                        link.AssistanceReceived += m => { if (m.Action == AssistAction.Request) requests.Enqueue(m); };
                        var receipts = new ConcurrentQueue<string>(); link.ItemReceived += item => receipts.Enqueue(item.Content);
                        link.Start();
                        foreach (bool control in new[] { false, true })
                        {
                            Until(() => !requests.IsEmpty, "request", child);
                            Check(requests.TryDequeue(out var request) && request.Action == AssistAction.Request, "Expected a request");
                            using (var host = new SharedDesktop(request.Id, link.PeerAddress, control))
                            {
                                source.BackColor = First; source.Refresh();
                                bool joined = false, requestedControl = false;
                                host.Connected += () => joined = true;
                                string password = DesktopSharing.NewPassword();
                                string ticket = host.Open(link.LocalAddress, password);
                                RestrictTo(host, source);
                                host.Session.OnControlLevelChangeRequest += (who, level) =>
                                { if (level == CTRL_LEVEL.CTRL_LEVEL_INTERACTIVE) requestedControl = true; };
                                link.SendAssistance(AssistMessage.Grant(request.Id, control, ticket, password)).GetAwaiter().GetResult();
                                Until(() => joined, "host attendee admission", child);
                                Until(() => receipts.Contains("first-" + request.Id), "viewer first frame", child);
                                Until(() => requestedControl, "host received requested control level", child);
                                var attendee = host.Session.Attendees.Cast<IRDPSRAPIAttendee>().Single();
                                Check(attendee.Invitation.Revoked, "The used native invitation is still valid");
                                Check(attendee.ControlLevel == (control ? CTRL_LEVEL.CTRL_LEVEL_INTERACTIVE : CTRL_LEVEL.CTRL_LEVEL_VIEW),
                                    "Windows granted the wrong attendee permission");
                                clicked = typed = false;
                                source.BackColor = Second; source.Refresh();
                                Until(() => receipts.Contains("second-" + request.Id), "second frame confirmation", child);
                                if (control) Until(() => clicked && typed, "remote click and typing delivered to test form", child);
                            }
                        }
                        Until(() => child.HasExited, "viewer exit");
                        Check(child.ExitCode == 0, child.StandardError.ReadToEnd());
                    }
                }
                finally { if (!child.HasExited) { child.Kill(); child.WaitForExit(); } }
            }
            Console.WriteLine("PASS: two paired processes, remote resolution and network overlay, click-through/minimize/restore, measured pixel fit on resize and maximize, enforced view-only, scaled click coordinates and typing on the isolated test form, native disconnect on host stop.");
        }
    }
}
