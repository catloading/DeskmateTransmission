using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows.Forms;
using System.Xml;
using DeskLink.Transfer;
using Microsoft.Win32;
using RDPCOMAPILib;

namespace DeskLink.Assistance
{
    internal static class DesktopSharing
    {
        internal const string ViewerClass = "32BE5ED2-5C86-480F-A914-0FF8885A1B3F";
        internal static readonly bool Available = Environment.OSVersion.Version >= new Version(10, 0, 16299) &&
            Registered(ViewerClass) && Registered("9B78F0E6-3E05-4A5B-B2E8-E743A8956B65");

        private static bool Registered(string clsid)
        {
            try
            {
                using (var key = Registry.ClassesRoot.OpenSubKey(@"CLSID\{" + clsid + @"}\InprocServer32")) return key != null;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException || ex is System.Security.SecurityException) { return false; }
        }

        // Windows invitations can advertise several network adapters. Use only the authenticated chat peer's IPv4 route.
        internal static string ForAddress(string ticket, IPAddress endpoint)
        {
            if (string.IsNullOrEmpty(ticket) || ticket.Length > AssistMessage.MaxTicketBytes || endpoint.AddressFamily != AddressFamily.InterNetwork)
                throw new InvalidDataException("桌面邀请或网络地址无效。");
            var xml = new XmlDocument { XmlResolver = null };
            using (var reader = XmlReader.Create(new StringReader(ticket), new XmlReaderSettings {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = AssistMessage.MaxTicketBytes }))
                xml.Load(reader);
            var auth = xml.SelectSingleNode("/E/A") as XmlElement;
            var routes = xml.SelectNodes("/E/C/T/L").Cast<XmlElement>().ToList();
            if (auth == null || !auth.HasAttribute("ID") || routes.Count == 0) throw new InvalidDataException("Windows 桌面邀请无效。");
            var route = routes.FirstOrDefault(e => IPAddress.TryParse(e.GetAttribute("N"), out var ip) && ip.Equals(endpoint));
            if (route == null)
            {
                if (routes.Select(r => r.GetAttribute("P")).Distinct().Count() != 1) throw new InvalidDataException("无法确定对方的桌面连接端口。");
                route = routes[0];
            }
            if (!int.TryParse(route.GetAttribute("P"), NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port < 1 || port > 65535)
                throw new InvalidDataException("桌面连接端口无效。");
            var result = new XmlDocument { XmlResolver = null };
            var envelope = result.AppendChild(result.CreateElement("E"));
            var identity = (XmlElement)envelope.AppendChild(result.CreateElement("A"));
            foreach (var name in new[] { "KH", "KH2", "CE", "ID" })
                if (auth.HasAttribute(name)) identity.SetAttribute(name, auth.GetAttribute(name));
            var connection = envelope.AppendChild(result.CreateElement("C"));
            var transport = (XmlElement)connection.AppendChild(result.CreateElement("T"));
            var original = (XmlElement)route.ParentNode;
            transport.SetAttribute("ID", original.GetAttribute("ID")); transport.SetAttribute("SID", original.GetAttribute("SID"));
            var location = (XmlElement)transport.AppendChild(result.CreateElement("L"));
            location.SetAttribute("P", port.ToString(CultureInfo.InvariantCulture)); location.SetAttribute("N", endpoint.ToString());
            return result.OuterXml;
        }

        internal static string NewPassword()
        {
            byte[] bytes = new byte[24];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return Convert.ToBase64String(bytes);
        }
    }

    internal sealed class SharedDesktop : IDisposable
    {
        private readonly IPAddress expectedPeer;
        private readonly string group;
        private readonly CTRL_LEVEL allowed;
        private RDPSRAPIInvitation invitation;
        private IRDPSRAPIAttendee attendee;
        private bool disposed;
        internal RDPSession Session { get; private set; }
        internal event Action Connected;
        internal event Action Ended;

        internal SharedDesktop(Guid call, IPAddress peer, bool control)
        {
            group = call.ToString("N"); expectedPeer = peer;
            allowed = control ? CTRL_LEVEL.CTRL_LEVEL_INTERACTIVE : CTRL_LEVEL.CTRL_LEVEL_VIEW;
        }

        internal string Open(IPAddress localAddress, string password)
        {
            if (disposed || Session != null) throw new InvalidOperationException();
            try
            {
                Session = new RDPSession();
                Session.Properties["PortProtocol"] = (int)AddressFamily.InterNetwork;
                Session.Properties["PortId"] = 0;
                Session.Properties["EnforceStrongEncryption"] = true;
                Session.Properties["DefaultAttendeeControlLevel"] = (int)CTRL_LEVEL.CTRL_LEVEL_NONE;
                Session.OnAttendeeConnected += OnJoin;
                Session.OnAttendeeDisconnected += OnLeave;
                Session.OnControlLevelChangeRequest += OnControlRequested;
                Session.OnError += OnError;
                Session.Open();
                invitation = Session.Invitations.CreateInvitation("DeskLink", group, password, 1);
                return DesktopSharing.ForAddress(invitation.ConnectionString, localAddress);
            }
            catch { Dispose(); throw; }
        }

        private void OnJoin(object value)
        {
            var joined = (IRDPSRAPIAttendee)value;
            try
            {
                var tcp = joined.ConnectivityInfo as IRDPSRAPITcpConnectionInfo;
                if (disposed || attendee != null || invitation == null || joined.Invitation.GroupName != group ||
                    tcp == null || !IPAddress.TryParse(tcp.PeerIP, out var ip) || !expectedPeer.MapToIPv6().Equals(ip.MapToIPv6()))
                { joined.TerminateConnection(); return; }
                attendee = joined;
                invitation.Revoked = true;
                joined.ControlLevel = allowed;
                Connected?.Invoke();
            }
            catch (COMException)
            {
                try { joined.TerminateConnection(); } catch (COMException) { }
                if (!disposed) Ended?.Invoke();
            }
        }

        private void OnControlRequested(object value, CTRL_LEVEL requested)
        {
            var requester = (IRDPSRAPIAttendee)value;
            if (disposed || attendee == null || (requested != CTRL_LEVEL.CTRL_LEVEL_VIEW && requested != CTRL_LEVEL.CTRL_LEVEL_INTERACTIVE)) return;
            try
            {
                if (requester.Id == attendee.Id) requester.ControlLevel = requested == CTRL_LEVEL.CTRL_LEVEL_VIEW ? requested : allowed;
            }
            catch (COMException) { Ended?.Invoke(); }
        }

        private void OnLeave(object info) { if (!disposed) Ended?.Invoke(); }
        private void OnError(object info) { if (!disposed) Ended?.Invoke(); }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            if (Session == null) return;
            try { if (invitation != null) invitation.Revoked = true; } catch (COMException) { }
            try
            {
                Session.OnAttendeeConnected -= OnJoin;
                Session.OnAttendeeDisconnected -= OnLeave;
                Session.OnControlLevelChangeRequest -= OnControlRequested;
                Session.OnError -= OnError;
            }
            catch (COMException) { }
            try { Session.Close(); } catch (COMException) { }
            invitation = null; attendee = null;
            Marshal.ReleaseComObject(Session); Session = null;
        }
    }

    internal sealed class DesktopViewer : AxHost
    {
        private IRDPSRAPIViewer viewer;
        private _IRDPSessionEvents_Event events;
        private bool control, connected, foundZoomSettings;
        private IMsRdpExtendedSettings legacyZoom;
        private int remoteWidth, remoteHeight;
        private uint appliedZoom = 100;
        internal event Action Connected;
        internal event Action<string> Ended;
        internal event Action<int, int> RemoteSizeChanged;

        internal DesktopViewer() : base(DesktopSharing.ViewerClass) { Dock = DockStyle.Fill; }

        internal void Connect(AssistMessage grant, IPAddress peer, string displayName)
        {
            string ticket = DesktopSharing.ForAddress(grant.Ticket, peer);
            control = grant.Action == AssistAction.GrantControl;
            CreateControl();
            viewer = (IRDPSRAPIViewer)GetOcx();
            events = (_IRDPSessionEvents_Event)viewer;
            events.OnConnectionEstablished += Established;
            events.OnConnectionFailed += Failed;
            events.OnConnectionTerminated += Terminated;
            events.OnSharedDesktopSettingsChanged += DesktopSettingsChanged;
            EnableUpscaling();
            viewer.SmartSizing = true;
            viewer.Connect(ticket, displayName, grant.Password);
        }

        // The first method in the documented IMsRdpExtendedSettings vtable is put_Property(BSTR, VARIANT*).
        [ComImport, Guid("302D8188-0052-4807-806A-362B628F9AC5"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMsRdpExtendedSettings
        {
            void SetProperty([MarshalAs(UnmanagedType.BStr)] string name, [In, MarshalAs(UnmanagedType.Struct)] ref object value);
        }

        private delegate bool EnumChild(IntPtr child, IntPtr param);
        [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumChild callback, IntPtr param);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("atl.dll")] private static extern bool AtlAxWinInit();
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("atl.dll")] private static extern int AtlAxGetControl(IntPtr host, [MarshalAs(UnmanagedType.IUnknown)] out object control);

        // The sharing viewer hosts the RDP client in an ATL child. EnableZoom must be set before connecting.
        private void EnableUpscaling()
        {
            if (!AtlAxWinInit()) return;
            EnumChildWindows(Handle, (child, param) =>
            {
                if (AtlAxGetControl(child, out var control) != 0 || control == null) return true;
                try
                {
                    var settings = control as IMsRdpExtendedSettings;
                    if (settings == null) return true;
                    foundZoomSettings = true;
                    if (connected) legacyZoom = settings;
                    else
                    {
                        object enable = true;
                        try { settings.SetProperty("EnableZoom", ref enable); }
                        catch (COMException) { legacyZoom = settings; }
                    }
                    return false;
                }
                finally { if (legacyZoom == null) Marshal.ReleaseComObject(control); }
            }, IntPtr.Zero);
        }

        private void Established()
        {
            if (viewer == null) return;
            try
            {
                connected = true;
                if (!foundZoomSettings) EnableUpscaling();
                UpdateLegacyZoom();
                viewer.RequestControl(control ? CTRL_LEVEL.CTRL_LEVEL_INTERACTIVE : CTRL_LEVEL.CTRL_LEVEL_VIEW);
                Connected?.Invoke();
            }
            catch (COMException) { Failed(); }
        }

        private void DesktopSettingsChanged(int width, int height, int colorDepth)
        {
            if (width <= 0 || height <= 0) return;
            remoteWidth = width; remoteHeight = height;
            RemoteSizeChanged?.Invoke(width, height);
            UpdateLegacyZoom();
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            UpdateLegacyZoom();
        }

        // Older clients expose ZoomLevel instead of the automatic above-native SmartSizing option.
        private void UpdateLegacyZoom()
        {
            if (!connected || legacyZoom == null || viewer == null || remoteWidth == 0 || remoteHeight == 0) return;
            double fit = Math.Min((double)ClientSize.Width / remoteWidth, (double)ClientSize.Height / remoteHeight);
            uint percent = (uint)Math.Max(100, Math.Floor(fit * 100));
            if (percent == appliedZoom) return;
            bool leaveSmartSizing = appliedZoom == 100;
            appliedZoom = percent;
            try
            {
                if (leaveSmartSizing) viewer.SmartSizing = false;
                object zoom = percent;
                legacyZoom.SetProperty("ZoomLevel", ref zoom);
                if (percent == 100) viewer.SmartSizing = true;
            }
            catch (COMException)
            {
                try { viewer.SmartSizing = true; } catch (COMException) { }
                appliedZoom = 100;
            }
        }

        private void Failed() { Ended?.Invoke("桌面连接未建立，请检查两端的局域网连接和专用网络防火墙许可。"); }
        private void Terminated(int reason, int extended) { Ended?.Invoke("桌面连接已结束。"); }

        protected override void Dispose(bool disposing)
        {
            if (disposing && viewer != null)
            {
                if (events != null)
                {
                    try
                    {
                        events.OnConnectionEstablished -= Established;
                        events.OnConnectionFailed -= Failed;
                        events.OnConnectionTerminated -= Terminated;
                        events.OnSharedDesktopSettingsChanged -= DesktopSettingsChanged;
                    }
                    catch (COMException) { }
                    events = null;
                }
                if (legacyZoom != null) { Marshal.ReleaseComObject(legacyZoom); legacyZoom = null; }
                try { viewer.Disconnect(); } catch (COMException) { }
                viewer = null;
            }
            base.Dispose(disposing);
        }
    }
}
