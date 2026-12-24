using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

namespace Orbit;

sealed partial class LocalCall
{
    enum Assistance { Idle, Requested, Invited, Confirming, Host, Helper }

    static string RemoteAssistance => Path.Combine(Environment.SystemDirectory, "msra.exe");
    Assistance assistance;
    DateTime assistanceDeadline;
    Guid assistanceRequest;

    async Task AssistanceCommand(string type)
    {
        if (room is not null || caller is null || !links.TryGetValue(caller.Id, out var link) ||
            link.Phase != Phase.Connected || ended) return;
        switch (type)
        {
            case "ask-help" when assistance == Assistance.Idle:
                assistanceRequest = Guid.NewGuid();
                assistance = Assistance.Requested;
                assistanceDeadline = DateTime.UtcNow.AddSeconds(50);
                AssistanceStatus("Ждём согласия собеседника.");
                Guid invite = assistanceRequest;
                if (!await Send(caller.Id, ChatCallAction.AssistRequest, invite.ToString("N")) &&
                    !ended && assistanceRequest == invite && assistance == Assistance.Requested)
                    ResetAssistance("Не удалось отправить запрос помощи.");
                break;
            case "accept-help" when assistance == Assistance.Invited:
                Guid accepted = assistanceRequest;
                assistance = Assistance.Confirming;
                AssistanceStatus("Подтверждаем запрос…");
                bool delivered = await Send(caller.Id, ChatCallAction.AssistAccept, accepted.ToString("N"));
                if (ended || assistanceRequest != accepted || assistance != Assistance.Confirming) return;
                if (delivered)
                {
                    assistance = Assistance.Helper;
                    assistanceDeadline = DateTime.UtcNow.AddSeconds(60);
                    AssistanceStatus("Откройте помощь Windows и выберите «Помочь тому, кто пригласил».");
                }
                else ResetAssistance("Не удалось подтвердить запрос помощи.");
                break;
            case "close-help" when assistance != Assistance.Idle:
                _ = Send(caller.Id, ChatCallAction.AssistCancel, assistanceRequest.ToString("N"));
                ResetAssistance("Запрос помощи отозван.");
                break;
            case "launch-help" when assistance is Assistance.Host or Assistance.Helper:
                OpenRemoteAssistance();
                break;
        }
    }

    void ReceiveAssistance(ChatCallSignal signal)
    {
        if (room is not null || !links.TryGetValue(signal.Peer, out var link) || link.Phase != Phase.Connected ||
            !Guid.TryParseExact(signal.Description, "N", out var request)) return;
        if (signal.Action == ChatCallAction.AssistRequest && assistance == Assistance.Idle)
        {
            assistanceRequest = request;
            assistance = Assistance.Invited;
            assistanceDeadline = DateTime.UtcNow.AddSeconds(50);
            AssistanceStatus(link.Peer.Name + " просит помочь с его компьютером.");
        }
        else if (request == assistanceRequest)
        {
            if (signal.Action == ChatCallAction.AssistAccept && assistance == Assistance.Requested)
            {
                assistance = Assistance.Host;
                assistanceDeadline = DateTime.UtcNow.AddSeconds(60);
                AssistanceStatus("Собеседник согласился. Откройте помощь Windows и выберите «Пригласить того, кому доверяете».");
            }
            else if (signal.Action == ChatCallAction.AssistCancel && assistance != Assistance.Idle)
                ResetAssistance("Запрос помощи закрыт.");
        }
    }

    void ResetAssistance(string caption)
    {
        assistance = Assistance.Idle;
        assistanceRequest = Guid.Empty;
        AssistanceStatus(caption);
    }

    void AssistanceStatus(string caption) => browser?.Post(new
    {
        type = "assistance", state = assistance.ToString().ToLowerInvariant(), caption
    });

    void OpenRemoteAssistance()
    {
        if (!File.Exists(RemoteAssistance))
        {
            AssistanceStatus("Штатная удалённая помощь Windows недоступна на этом компьютере.");
            return;
        }
        try
        {
            using var opened = Process.Start(new ProcessStartInfo(RemoteAssistance) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            AssistanceStatus("Windows не удалось открыть удалённую помощь.");
        }
    }

    void TickAssistance()
    {
        if (assistance != Assistance.Idle && DateTime.UtcNow >= assistanceDeadline)
            ResetAssistance("Время запроса помощи истекло.");
    }
}
