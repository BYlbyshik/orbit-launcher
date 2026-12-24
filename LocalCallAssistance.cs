using System;
using System.ComponentModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace Orbit;

sealed partial class LocalCall
{
    enum Assistance { Idle, Requested, Invited, Confirming, Host, Helper }

    static readonly TimeSpan InvitationWindow = TimeSpan.FromMinutes(3);
    Assistance assistance;
    DateTime assistanceDeadline;
    Guid assistanceRequest, sendingInvitation;
    byte[]? receivedInvitation;
    TaskCompletionSource<bool>? invitationReceipt;
    WindowsAssistanceInvitation.AssistanceWindow? nativeAssistance;
    CancellationTokenSource? assistanceLaunch;
    bool startingAssistance, closingAssistance;

    async Task AssistanceCommand(string type)
    {
        if (ended || room is not null || caller is null) return;
        if (type == "close-help")
        {
            if (assistance != Assistance.Idle || nativeAssistance is not null)
                RevokeAssistance("Запрос помощи отозван.");
            return;
        }

        if (startingAssistance || closingAssistance || !links.TryGetValue(caller.Id, out var link) || link.Phase != Phase.Connected) return;
        TickAssistance();
        switch (type)
        {
            case "ask-help" when assistance == Assistance.Idle && nativeAssistance is null:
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
                    assistanceDeadline = DateTime.UtcNow.Add(InvitationWindow);
                    AssistanceStatus("Ждём файл приглашения Windows от собеседника.");
                }
                else ResetAssistance("Не удалось подтвердить запрос помощи.");
                break;
            case "launch-help" when nativeAssistance is null &&
                (assistance == Assistance.Host || assistance == Assistance.Helper && receivedInvitation is not null):
                await OpenRemoteAssistance();
                break;
            case "send-help-invitation" when assistance == Assistance.Host && sendingInvitation == Guid.Empty:
                await SendAssistanceInvitation(caller.Id);
                break;
        }
    }

    async Task SendAssistanceInvitation(string helper)
    {
        Guid request = assistanceRequest;
        var picker = new OpenFileDialog
        {
            Title = "Отправить приглашение Windows",
            Filter = "Приглашение удалённой помощи Windows (*.msrcIncident)|*.msrcIncident",
            CheckFileExists = true,
            Multiselect = false
        };
        try
        {
            if (picker.ShowDialog(window) == true)
                await ShareAssistanceFile(helper, request, picker.FileName);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        { if (CurrentAssistance(request, Assistance.Host)) AssistanceStatus("Не удалось открыть выбор файла."); }
    }

    async Task ShareAssistanceFile(string helper, Guid request, string path)
    {
        if (!CurrentAssistance(request, Assistance.Host) || sendingInvitation != Guid.Empty) return;
        Guid transfer = Guid.NewGuid();
        sendingInvitation = transfer;
        var receipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        invitationReceipt = receipt;
        string result = "Собеседник не подтвердил получение приглашения.";
        try
        {
            byte[] payload = await WindowsAssistanceInvitation.Read(path, token);
            if (!CurrentAssistance(request, Assistance.Host)) return;
            AssistanceStatus("Отправляем приглашение собеседнику…");
            string wire = WindowsAssistanceInvitation.Format(request, transfer, payload);
            if (await Send(helper, ChatCallAction.AssistInvitation, wire) &&
                await receipt.Task.WaitAsync(TimeSpan.FromSeconds(6), token) && CurrentAssistance(request, Assistance.Host))
            {
                assistanceDeadline = DateTime.MaxValue;
                result = "Собеседник получил приглашение. Пароль, который показала Windows, передайте ему в разговоре.";
            }
        }
        catch (TimeoutException) { }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        { result = "Не удалось отправить приглашение. " + ex.Message; }
        finally
        {
            if (sendingInvitation == transfer)
            {
                sendingInvitation = Guid.Empty;
                invitationReceipt = null;
                if (CurrentAssistance(request, Assistance.Host)) AssistanceStatus(result);
            }
        }
    }

    void ReceiveAssistance(ChatCallSignal signal)
    {
        if (room is not null || !links.TryGetValue(signal.Peer, out var link) || link.Phase != Phase.Connected) return;
        TickAssistance();
        if (signal.Action is ChatCallAction.AssistInvitation or ChatCallAction.AssistInvitationReceived)
        {
            ReceiveAssistanceInvitation(signal);
            return;
        }
        if (!Guid.TryParseExact(signal.Description, "N", out var request)) return;
        if (signal.Action == ChatCallAction.AssistRequest && assistance == Assistance.Idle &&
            nativeAssistance is null && !startingAssistance)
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
                assistanceDeadline = DateTime.UtcNow.Add(InvitationWindow);
                AssistanceStatus("В помощи Windows выберите «Пригласить того, кому доверяете» и сохраните приглашение как файл.");
            }
            else if (signal.Action == ChatCallAction.AssistCancel && assistance != Assistance.Idle)
                ResetAssistance("Запрос помощи закрыт.");
        }
    }

    void ReceiveAssistanceInvitation(ChatCallSignal signal)
    {
        if (!WindowsAssistanceInvitation.TryReadIds(signal.Description, out Guid request, out Guid transfer)) return;
        if (signal.Action == ChatCallAction.AssistInvitationReceived)
        {
            if (CurrentAssistance(request, Assistance.Host) && sendingInvitation == transfer)
                invitationReceipt?.TrySetResult(true);
            return;
        }
        if (!CurrentAssistance(request, Assistance.Helper) || nativeAssistance is not null) return;
        receivedInvitation = null;
        if (WindowsAssistanceInvitation.Decode(signal.Description!, DateTimeOffset.UtcNow) is not { } payload)
        {
            AssistanceStatus("Получен просроченный файл или приглашение без защиты паролем.");
            return;
        }

        receivedInvitation = payload;
        AssistanceStatus("Получено приглашение Windows. Откройте его и введите пароль, который назовёт собеседник.");
        _ = Send(signal.Peer, ChatCallAction.AssistInvitationReceived, WindowsAssistanceInvitation.FormatIds(request, transfer));
    }

    bool CurrentAssistance(Guid request, Assistance role) =>
        !ended && assistance == role && assistanceRequest == request && DateTime.UtcNow < assistanceDeadline;

    void ClearAssistance()
    {
        assistance = Assistance.Idle;
        assistanceRequest = sendingInvitation = Guid.Empty;
        receivedInvitation = null;
        invitationReceipt?.TrySetResult(false);
        invitationReceipt = null;
    }

    void RevokeAssistance(string caption)
    {
        if (caller is not null && assistanceRequest != Guid.Empty)
            _ = Send(caller.Id, ChatCallAction.AssistCancel, assistanceRequest.ToString("N"));
        ResetAssistance(caption);
    }

    void ResetAssistance(string caption)
    {
        assistanceLaunch?.Cancel();
        ClearAssistance();
        if (nativeAssistance is not { } native)
        {
            AssistanceStatus(caption);
            return;
        }

        if (ended) native.EndNow();
        if (closingAssistance) return;
        closingAssistance = true;
        AssistanceStatus(caption + " Закрываем окно Windows…");
        _ = FinishNativeAssistance(native, caption);
    }

    async Task FinishNativeAssistance(WindowsAssistanceInvitation.AssistanceWindow native, string caption)
    {
        bool closed = await native.CloseAsync();
        if (!ReferenceEquals(nativeAssistance, native)) return;
        closingAssistance = false;
        if (closed || ended)
        {
            nativeAssistance = null;
            native.Dispose();
        }
        AssistanceStatus(closed ? caption + " Окно помощи Windows закрыто."
            : caption + " Закройте оставшееся окно помощи средствами Windows.");
    }

    async Task ObserveNativeAssistance(WindowsAssistanceInvitation.AssistanceWindow native)
    {
        try { await native.Exited; }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { return; }
        if (!ReferenceEquals(nativeAssistance, native) || closingAssistance) return;
        nativeAssistance = null;
        native.Dispose();
        if (!ended) RevokeAssistance("Окно помощи Windows закрыто.");
    }

    void AssistanceStatus(string caption)
    {
        if (ended) return;
        browser?.Post(new
        {
            type = "assistance", state = assistance.ToString().ToLowerInvariant(), caption,
            canSend = assistance == Assistance.Host && sendingInvitation == Guid.Empty,
            canOpenInvitation = assistance == Assistance.Helper && receivedInvitation is not null,
            nativeOpen = nativeAssistance is not null, starting = startingAssistance, closing = closingAssistance
        });
    }

    async Task OpenRemoteAssistance()
    {
        if (!File.Exists(WindowsAssistanceInvitation.Executable))
        {
            AssistanceStatus("Штатная удалённая помощь Windows недоступна на этом компьютере.");
            return;
        }

        Guid request = assistanceRequest;
        Assistance role = assistance;
        byte[]? invitation = role == Assistance.Helper ? receivedInvitation : null;
        string caption;
        WindowsAssistanceInvitation.AssistanceWindow? observe = null;
        using var launch = new CancellationTokenSource();
        assistanceLaunch = launch;
        startingAssistance = true;
        AssistanceStatus("Ожидаем запуска помощи Windows…");
        try
        {
            var native = await WindowsAssistanceInvitation.OpenAsync(invitation, launch.Token);
            if (!CurrentAssistance(request, role))
            {
                if (ended) native.EndNow();
                if (await native.CloseAsync() || ended)
                {
                    native.Dispose();
                    caption = "Запрос помощи отозван.";
                }
                else
                {
                    nativeAssistance = native;
                    caption = "Запрос помощи отозван. Закройте оставшееся окно помощи средствами Windows.";
                    observe = native;
                }
            }
            else
            {
                nativeAssistance = native;
                if (invitation is not null)
                {
                    assistanceDeadline = DateTime.MaxValue;
                    receivedInvitation = null;
                }
                caption = invitation is null
                    ? "В открытом окне Windows сохраните приглашение как файл и отправьте его из Orbit."
                    : "Окно Windows открыто. Введите пароль. Собеседник продолжает управлять допуском к экрану.";
                observe = native;
            }
        }
        catch (OperationCanceledException) when (launch.IsCancellationRequested)
        {
            caption = "Запрос помощи отозван.";
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            caption = CurrentAssistance(request, role) ? "Запуск помощи Windows отменён." : "Запрос помощи отозван.";
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            caption = CurrentAssistance(request, role) ? "Windows не удалось открыть удалённую помощь. " + ex.Message
                : "Запрос помощи отозван.";
        }
        finally
        {
            assistanceLaunch = null;
            startingAssistance = false;
        }

        AssistanceStatus(caption);
        if (observe is not null) _ = ObserveNativeAssistance(observe);
    }

    void TickAssistance()
    {
        if (assistance != Assistance.Idle && DateTime.UtcNow >= assistanceDeadline)
            RevokeAssistance("Время запроса помощи истекло.");
    }
}