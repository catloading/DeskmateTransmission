using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace DeskLink.Transfer
{
    internal enum AssistAction : byte { Request = 1, GrantView, GrantControl, End }
    internal enum AssistEnd : byte { Finished = 1, Declined, Busy, Expired, Unavailable }

    internal sealed class AssistMessage
    {
        internal readonly Guid Id;
        internal readonly AssistAction Action;
        internal readonly AssistEnd Reason;
        internal readonly string Ticket, Password;
        internal const int MaxTicketBytes = 32768;

        private AssistMessage(Guid id, AssistAction action, AssistEnd reason = 0, string ticket = null, string password = null)
        { Id = id; Action = action; Reason = reason; Ticket = ticket; Password = password; }

        internal static AssistMessage Request(Guid id) { return new AssistMessage(id, AssistAction.Request); }
        internal static AssistMessage Grant(Guid id, bool control, string ticket, string password)
        {
            return new AssistMessage(id, control ? AssistAction.GrantControl : AssistAction.GrantView, 0, ticket, password);
        }
        internal static AssistMessage End(Guid id, AssistEnd reason) { return new AssistMessage(id, AssistAction.End, reason); }

        internal void Write(BinaryWriter writer)
        {
            writer.Write(Id.ToByteArray()); writer.Write((byte)Action);
            if (Action == AssistAction.End) writer.Write((byte)Reason);
            if (Action == AssistAction.GrantView || Action == AssistAction.GrantControl)
            {
                Wire.PutString(writer, Ticket, MaxTicketBytes);
                Wire.PutString(writer, Password, 128);
            }
        }

        internal static AssistMessage Read(Guid id, BinaryReader reader)
        {
            if (id == Guid.Empty) throw new InvalidDataException("屏幕协助编号无效。");
            var action = (AssistAction)reader.ReadByte();
            AssistMessage result;
            switch (action)
            {
                case AssistAction.Request: result = Request(id); break;
                case AssistAction.GrantView:
                case AssistAction.GrantControl:
                    string ticket = Wire.GetString(reader, MaxTicketBytes);
                    string password = Wire.GetString(reader, 128);
                    if (ticket.Length == 0 || password.Length < 16) throw new InvalidDataException("屏幕协助邀请无效。");
                    result = Grant(id, action == AssistAction.GrantControl, ticket, password);
                    break;
                case AssistAction.End:
                    var reason = (AssistEnd)reader.ReadByte();
                    if (!Enum.IsDefined(typeof(AssistEnd), reason)) throw new InvalidDataException("结束原因无效。");
                    result = End(id, reason);
                    break;
                default: throw new InvalidDataException("未知的屏幕协助请求。");
            }
            if (reader.BaseStream.Position != reader.BaseStream.Length) throw new InvalidDataException("屏幕协助消息格式无效。");
            return result;
        }
    }

    internal sealed partial class TransferSession
    {
        private const string AssistanceCapability = "DeskLink/attended-screen/1";
        private readonly bool advertiseAssistance;
        private int remoteAssistance;
        private readonly object assistWriteGate = new object();
        private Task lastAssistWrite = Task.CompletedTask;
        internal bool SupportsAssistance { get { return Connected && Volatile.Read(ref remoteAssistance) != 0; } }
        internal IPAddress PeerAddress { get { return ((IPEndPoint)peer.Client.Client.RemoteEndPoint).Address; } }
        internal IPAddress LocalAddress { get { return ((IPEndPoint)peer.Client.Client.LocalEndPoint).Address; } }
        internal event Action AssistanceAvailable;
        internal event Action<AssistMessage> AssistanceReceived;

        // Windows SIO_TCP_INFO, version 0 (mstcpip.h). RttUs is the paired socket's last smoothed RTT.
        internal double? PairedRoundTripMs()
        {
            const int tcpInfo = unchecked((int)0xD8000027), rttOffset = 20;
            try
            {
                var socket = peer.Client.Client;
                if (!Connected || socket == null) return null;
                var info = new byte[88];
                if (socket.IOControl(tcpInfo, new byte[4], info) < rttOffset + 4) return null;
                uint microseconds = BitConverter.ToUInt32(info, rttOffset);
                return microseconds == 0 ? (double?)null : microseconds / 1000.0;
            }
            catch (Exception ex) when (ex is SocketException || ex is ObjectDisposedException || ex is NotSupportedException ||
                ex is System.Security.SecurityException) { return null; }
        }

        private void EnableAssistance()
        {
            if (Interlocked.Exchange(ref remoteAssistance, 1) == 0) AssistanceAvailable?.Invoke();
        }

        private void ReceiveAssistance(Guid id, BinaryReader reader)
        {
            if (!SupportsAssistance) throw new InvalidDataException("设备尚未协商屏幕协助。");
            var message = AssistMessage.Read(id, reader);
            AssistanceReceived?.Invoke(message);
        }

        internal Task SendAssistance(AssistMessage message)
        {
            lock (assistWriteGate)
                return lastAssistWrite = lastAssistWrite.ContinueWith(_ =>
                {
                    if (!SupportsAssistance) throw new IOException("当前连接不支持屏幕协助。");
                    Send(Packet.ScreenAssist, message.Write);
                }, TaskScheduler.Default);
        }
    }
}
