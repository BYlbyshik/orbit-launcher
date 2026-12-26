using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Orbit;

sealed partial class OrbitSession
{
    void RefreshConsoleSpeaker()
    {
        if (gameConsole is { IsChatPanelActive: true } or { IslandVisible: true }) RefreshConsoleChatBadge();
    }

    void RefreshConsoleChatBadge()
    {
        if (gameConsole is not { } console) return;
        var call = localCall;
        console.UpdateGameChat(call is null ? null : new GameConsoleCall(call.SessionId, call.DockTitle,
            call.Ringing ? call.IncomingCaption : call.DockStatus, call.Ringing, call.HasMedia, call.MicMuted,
            call.Conversation, call.ParticipantCount, call.CurrentSpeaker, call.PlaybackPaused, call.AudioRevision), dockUnread, DirectState);
    }

    void AttachConsoleChat(GameConsoleWindow console)
    {
        var presence = new ChatPresenceView(service => console.VisibleChatTargets()
            .SelectMany(id => ChatPresenceTargets(service, id)), Render, DuringFullscreen: true);

        void Render()
        {
            if (!console.IsChatPanelActive || localChat is not { } service) return;
            var profile = service.Profile;
            var pinned = settings.IslandChatPins.ToHashSet(StringComparer.Ordinal);
            var unread = profile.UnreadCounts;
            var blocked = profile.BlockedContacts.Select(contact => contact.Id).ToHashSet(StringComparer.Ordinal);
            bool listening = service.Listening;
            string offline = profile.Enabled ? "Ожидаем LAN / VPN" : "Сеть чата выключена";
            var rows = profile.Contacts.Select(contact =>
            {
                bool denied = blocked.Contains(contact.Id);
                string detail = denied ? "Заблокирован" : !listening ? offline :
                    service.Online(contact.Id) ? "На связи" : "Связь не подтверждена";
                return new GameConsoleConversation(contact.Id, contact.DisplayName, false, detail,
                    unread.GetValueOrDefault(contact.Id), listening && !denied);
            }).Concat(profile.Groups.Where(group => group.State == ChatGroupState.Joined).Select(group =>
            {
                int reachable = 0, peers = 0;
                foreach (string member in group.Members)
                {
                    if (member == service.Id || blocked.Contains(member)) continue;
                    peers++;
                    if (listening && service.Online(member)) reachable++;
                }
                return new GameConsoleConversation(group.Conversation, group.Name, true,
                    listening ? $"Группа · {reachable} из {peers} на связи" : $"Группа · {offline}",
                    unread.GetValueOrDefault(group.Conversation), listening && peers > 0);
            })).OrderByDescending(row => pinned.Contains(row.Id))
                .ThenByDescending(row => row.Unread > 0).ThenBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(row => row.Id, StringComparer.Ordinal).ToArray();
            console.SetConversations(rows, "Добавь контакт или прими приглашение в «Все чаты».");
            console.RefreshThread(service);
        }

        async void Watch(bool visible)
        {
            WatchChatPresence(presence, visible);
            if (visible) RefreshConsoleChatBadge();
            if (!visible || localChat is not null) return;
            try
            {
                await GetLocalChat();
                if (!console.IsChatPanelActive) return;
                Render();
                QueueChatPresenceProbe();
            }
            catch (Exception ex) when (ChatError(ex))
            {
                if (console.IsChatPanelActive) console.SetConversations(Array.Empty<GameConsoleConversation>(),
                    "Чаты недоступны. Открой «Все чаты», чтобы повторить.");
            }
        }

        async Task Call(string id)
        {
            if (localCall is not null || !CanCallFromWidget(id))
            {
                console.ReportConsoleChat("Этот контакт сейчас недоступен для звонка.");
                return;
            }
            await CallContactAsync(id, background: true);
            if (localCall is null) console.ReportConsoleChat("Звонок не начался.", onlyIfClear: true);
        }

        async Task Control(CallButtonState displayed, GameConsoleCallAction action)
        {
            if (displayed.DirectKey is not null)
            {
                if (localCall is null && gameConsole == console)
                    console.RunGameDirect(DirectState, displayed, action, DirectControl);
                return;
            }
            if (localCall is not { } call || call.Buttons != displayed) return;
            switch (action)
            {
                case GameConsoleCallAction.Answer when call.Ringing:
                    DismissIncomingCallNotice(call);
                    await call.Answer();
                    break;
                case GameConsoleCallAction.ToggleMic when call.HasMedia:
                    call.SetCallMicMuted(!displayed.Muted);
                    break;
                case GameConsoleCallAction.End:
                    call.Shutdown();
                    break;
                case GameConsoleCallAction.Open:
                    OpenTrackedCall(call);
                    break;
            }
        }

        if (TransportWindow.Available) console.EnableDirectLink(OpenMessenger);
        console.IslandOpening += RefreshConsoleChatBadge;
        console.ChatPanelActivityChanged += Watch;
        console.ConversationCallRequested += Call;
        console.CallActionRequested += Control;
        console.Closed += (_, _) => WatchChatPresence(presence, false);
        RefreshConsoleChatBadge();
    }
}
