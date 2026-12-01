using System;
using System.Windows;
using DeskLink.Assistance;
using DeskLink.Transfer;

namespace DeskLink
{
    public partial class MainWindow
    {
        private AssistanceWindow assistance;

        private bool CanAssist(Conversation c, TransferSession link)
        {
            return !closing && c != null && c.Trusted && c.Session == link && link != null && link.SupportsAssistance;
        }

        private void ConfigureAssistance(Conversation c, TransferSession link)
        {
            link.AssistanceAvailable += () =>
            {
                if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!closing && selected == c && c.Session == link) UpdateView();
                }));
            };
            link.AssistanceReceived += message =>
            {
                if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(new Action(() => OnAssistance(c, link, message)));
            };
        }

        private void OnAssistance(Conversation c, TransferSession link, AssistMessage message)
        {
            if (!CanAssist(c, link)) return;
            if (message.Action != AssistAction.Request)
            {
                if (assistance?.Matches(link, message.Id) == true) assistance.Receive(message);
                return;
            }
            if (assistance != null)
            {
                if (!assistance.Matches(link, message.Id)) TellBusy(link, message.Id);
                return;
            }
            OpenAssistance(c, link, message.Id, true);
        }

        private static async void TellBusy(TransferSession link, Guid id)
        {
            try { await link.SendAssistance(AssistMessage.End(id, AssistEnd.Busy)); }
            catch (Exception ex) when (ex is System.IO.IOException || ex is ObjectDisposedException || ex is System.Net.Sockets.SocketException) { }
        }

        private void RequestAssistance(object sender, RoutedEventArgs e)
        {
            var c = selected; var link = c?.Session;
            if (assistance != null)
            {
                if (assistance.IsSharing && assistance.Matches(link)) assistance.Stop();
                else assistance.Present();
                return;
            }
            if (CanAssist(c, link)) OpenAssistance(c, link, Guid.NewGuid(), false);
        }

        private void OpenAssistance(Conversation c, TransferSession link, Guid id, bool incoming)
        {
            var window = new AssistanceWindow(link, id, c.DisplayName, incoming, () => CanAssist(c, link));
            assistance = window;
            window.SharingStarted += () =>
            {
                Tray?.SetSharing(c.DisplayName, window.AllowsControl, window.Stop);
                UpdateView();
            };
            window.Closed += (s, e) =>
            {
                if (assistance == window)
                {
                    assistance = null;
                    Tray?.SetSharing(null, false, null);
                }
                if (!closing)
                {
                    UpdateView();
                    if (!string.IsNullOrEmpty(window.Outcome)) Notice(window.Outcome);
                }
            };
            window.Begin();
        }
    }
}
