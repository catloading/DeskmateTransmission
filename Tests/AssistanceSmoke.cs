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
        private static readonly Color First = Color.FromArgb(236, 54, 161), Second = Color.FromArgb(62, 213, 95);

        private static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }

        private static void Until(Func<bool> ready, string step, Process child = null)
        {
            var clock = Stopwatch.StartNew();
            while (!ready())
            {
                if (child != null && child.HasExited) throw new Exception("Viewer exited at " + step + ": " + child.StandardError.ReadToEnd());
                if (clock.Elapsed.TotalSeconds > 25) throw new TimeoutException(step);
                Application.DoEvents();
                Thread.Sleep(15);
            }
        }

        private static Form SourceWindow()
        {
            var area = Screen.PrimaryScreen.WorkingArea;
            return new Form {
                Text = "同桌传 · 共享测试色块 " + Guid.NewGuid().ToString("N"),
                StartPosition = FormStartPosition.Manual,
                Location = new Point(area.Left + 16, area.Top + 28),
                ClientSize = new Size(320, 200), BackColor = First,
                FormBorderStyle = FormBorderStyle.FixedSingle, MaximizeBox = false, TopMost = true
            };
        }

        [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);

        // Render only the viewer HWND into memory. The native host has already restricted the source to the test form.
        private static bool Shows(DesktopViewer view, Color expected)
        {
            using (var image = new Bitmap(view.Width, view.Height))
            using (var graphics = Graphics.FromImage(image))
            {
                var dc = graphics.GetHdc();
                bool painted;
                try { painted = PrintWindow(view.Handle, dc, 3); } finally { graphics.ReleaseHdc(dc); }
                if (!painted) return false;
                for (int y = 2; y < image.Height; y += 4)
                    for (int x = 2; x < image.Width; x += 4)
                    {
                        var rgb = image.GetPixel(x, y);
                        if (Math.Abs(rgb.R - expected.R) < 12 && Math.Abs(rgb.G - expected.G) < 12 &&
                            Math.Abs(rgb.B - expected.B) < 12) return true;
                    }
                return false;
            }
        }

        [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();

        // Both processes run on this PC. Require the live pointer and foreground HWND to belong to
        // our isolated source form before sending a single test click or character through the native viewer.
        private static void ExerciseControl(DesktopViewer view, IntPtr source)
        {
            var input = (IRDPViewerInputSink)view.GetOcx();
            const uint x = 160, y = 100;
            input.SendMouseMoveEvent(x, y);
            Until(() => WindowFromPoint(Cursor.Position) == source, "test pointer did not reach the isolated source");
            input.SendMouseButtonEvent(RDPSRAPI_MOUSE_BUTTON_TYPE.RDPSRAPI_MOUSE_BUTTON_BUTTON1, true, x, y);
            input.SendMouseButtonEvent(RDPSRAPI_MOUSE_BUTTON_TYPE.RDPSRAPI_MOUSE_BUTTON_BUTTON1, false, x, y);
            Until(() => GetForegroundWindow() == source, "test source did not receive focus");
            input.SendKeyboardEvent(RDPSRAPI_KBD_CODE_TYPE.RDPSRAPI_KBD_CODE_UNICODE, 'q', false, false, false);
            input.SendKeyboardEvent(RDPSRAPI_KBD_CODE_TYPE.RDPSRAPI_KBD_CODE_UNICODE, 'q', true, false, false);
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
                            window.Topmost = true;
                            var view = (DesktopViewer)window.DesktopSurface.Child;
                            bool connected = false; view.Connected += () => connected = true;
                            Until(() => connected || !window.IsVisible, "native viewer connect");
                            Check(connected, "Native connection failed: " + window.Outcome);
                            Until(() => Shows(view, First), "first synthetic frame");
                            if (!control)
                                ((IRDPSRAPIViewer)view.GetOcx()).RequestControl(CTRL_LEVEL.CTRL_LEVEL_INTERACTIVE);
                            link.SendText(Guid.NewGuid(), "first-" + call);
                            Until(() => Shows(view, Second), "updated synthetic frame");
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
                source.MouseDown += (s, e) => { if (e.Button == MouseButtons.Left) clicked = true; };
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
            Console.WriteLine("PASS: two paired processes, two live synthetic screen updates per session, enforced view-only, real click and typing on the isolated test form after an interactive grant, native disconnect on host stop.");
        }
    }
}
