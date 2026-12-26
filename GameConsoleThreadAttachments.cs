using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;

namespace Orbit;

sealed partial class GameConsoleWindow
{
    // One slot per conversation. Once submitted it owns its caption independently
    // of the editable text, even when hashing fails and the user retries later.
    sealed class ThreadAttachment
    {
        internal ChatAttachmentDraft? Draft;
        internal string Caption = "";
        internal bool Sending;
        internal string? Error;
        internal bool Ready => Draft is not null && !Sending && Error is null;
    }

    readonly Dictionary<string, ThreadAttachment> threadAttachments = new(StringComparer.Ordinal);
    readonly CancellationTokenSource threadAttachmentLife = new();
    (ThreadAttachment? Item, ChatAttachmentDraft? Draft, bool Sending, string? Error, bool CanSend) paintedAttachment;

    void ConfigureThreadAttachments()
    {
        DataObject.AddPastingHandler(ThreadInput, (_, e) =>
        {
            if (CaptureThreadAttachment(e.DataObject)) e.CancelCommand();
        });
        Closed += (_, _) =>
        {
            threadAttachmentLife.Cancel();
            threadAttachmentLife.Dispose();
            threadAttachments.Clear();
            PaintThreadAttachment(null, false);
        };
    }

    static bool ThreadAttachmentError(Exception ex) => OrbitSession.ChatError(ex) ||
        ex is ExternalException or NotSupportedException or ArgumentException or System.Security.SecurityException;

    bool PasteThreadAttachment()
    {
        try { return Clipboard.GetDataObject() is { } data && CaptureThreadAttachment(data); }
        catch (Exception ex) when (ThreadAttachmentError(ex))
        {
            ShowThreadStatus("Не удалось прочитать буфер обмена. Повторите вставку.");
            return true;
        }
    }

    bool CaptureThreadAttachment(IDataObject data)
    {
        try
        {
            var prepare = ChatAttachmentDraft.Capture(data);
            if (prepare is null) return false;
            if (ThreadAttach.IsEnabled && threadId is { } id) PrepareThreadAttachment(id, prepare);
            else ShowThreadStatus("Дождитесь отправки или уберите текущее вложение.");
        }
        catch (Exception ex) when (ThreadAttachmentError(ex)) { ShowThreadStatus(ex.Message); }
        return true;
    }

    void ThreadDragOver(object sender, DragEventArgs e)
    {
        try
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            e.Handled = true;
            e.Effects = ThreadAttach.IsEnabled && e.Data.GetData(DataFormats.FileDrop) is string[] { Length: 1 }
                ? DragDropEffects.Copy : DragDropEffects.None;
        }
        catch (Exception ex) when (ThreadAttachmentError(ex))
        {
            e.Handled = true;
            e.Effects = DragDropEffects.None;
        }
    }

    void ThreadDrop(object sender, DragEventArgs e)
    {
        ThreadDragOver(sender, e);
        if (e.Handled && e.Effects == DragDropEffects.Copy) CaptureThreadAttachment(e.Data);
    }

    void ChooseThreadAttachment(object sender, RoutedEventArgs e)
    {
        if (!ThreadAttach.IsEnabled || threadId is not { } id) return;
        var dialog = new OpenFileDialog { Title = "Прикрепить файл", CheckFileExists = true, Multiselect = false };
        if (dialog.ShowDialog(this) != true) return;
        string path = dialog.FileName;
        PrepareThreadAttachment(id, () => ChatAttachmentDraft.FromFile(path));
    }

    async void PrepareThreadAttachment(string id, Func<ChatAttachmentDraft> prepare)
    {
        if (closed || threadId != id || !ThreadAttach.IsEnabled) return;
        var item = new ThreadAttachment();
        if (!threadAttachments.TryAdd(id, item)) return;
        var token = threadAttachmentLife.Token;
        ShowThreadStatus("");
        UpdateThreadActions();
        ThreadInput.Focus();
        try
        {
            var draft = await Task.Run(prepare, token);
            if (token.IsCancellationRequested) return;
            if (draft.Png is { } png && threadAttachments.Values.Sum(other =>
                (long)(other.Draft?.Png?.Length ?? 0)) + png.Length > 24 * 1024 * 1024)
                throw new InvalidDataException("Слишком много изображений в черновиках. Отправьте или уберите одно из них.");
            item.Draft = draft;
        }
        catch (Exception ex) when (ThreadAttachmentError(ex))
        {
            threadAttachments.Remove(id);
            if (!token.IsCancellationRequested && threadId == id) ShowThreadStatus(ex.Message);
        }
        finally
        {
            if (!token.IsCancellationRequested && threadId == id) UpdateThreadActions();
        }
    }

    void ToggleThreadAttachmentMode(object sender, RoutedEventArgs e)
    {
        if (threadId is not { } id || ThreadInput.IsReadOnly ||
            threadAttachments.GetValueOrDefault(id) is not { Ready: true, Draft: { CanSendAsPhoto: true } draft } item) return;
        item.Draft = draft with { SendAsPhoto = !draft.SendAsPhoto };
        UpdateThreadActions();
    }

    void RemoveThreadAttachment(object sender, RoutedEventArgs e)
    {
        if (threadId is not { } id || threadAttachments.GetValueOrDefault(id) is not { Draft: not null, Sending: false }) return;
        threadAttachments.Remove(id);
        ShowThreadStatus("");
        UpdateThreadActions();
        ThreadInput.Focus();
    }

    async void RetryThreadAttachment(object sender, RoutedEventArgs e)
    {
        if (!IsChatPanelActive || ThreadInput.IsReadOnly || threadId is not { } id || threadService is not { } service ||
            threadAttachments.GetValueOrDefault(id) is not { Error: not null } item) return;
        await SendThreadAttachment(service, id, item);
    }

    async Task SendThreadAttachment(LocalMessenger service, string id, ThreadAttachment item)
    {
        if (item.Sending || item.Draft is not { } draft) return;
        var token = threadAttachmentLife.Token;
        bool first = item.Ready;
        item.Sending = true;
        item.Error = null;
        if (first)
        {
            item.Caption = ThreadInput.Text;
            ThreadInput.Clear();
        }
        ShowThreadStatus("");
        UpdateThreadActions();
        ThreadInput.Focus();
        try
        {
            // The messenger's normal file-offer and media protocols handle consent.
            // Neither this work nor retry takes the quick text send lock.
            await Task.Run(() => draft.SendAsync(service, id, item.Caption, token), token);
            threadAttachments.Remove(id);
            if (!token.IsCancellationRequested && threadId == id && IsChatPanelActive)
            {
                if (!service.Listening) ShowThreadStatus("Отправим, когда включится сеть.");
                RefreshThread(service);
            }
        }
        catch (Exception ex) when (ThreadAttachmentError(ex))
        {
            item.Error = ex.Message;
        }
        finally
        {
            item.Sending = false;
            if (!token.IsCancellationRequested && threadId == id) UpdateThreadActions();
        }
    }

    void PaintThreadAttachment(ThreadAttachment? item, bool canSend)
    {
        var draft = item?.Draft;
        // Text changes and presence notifications also refresh actions.
        // Keep the preview and dynamic brushes untouched while just typing.
        var next = (item, draft, item?.Sending == true, item?.Error, canSend);
        if (paintedAttachment == next) return;
        paintedAttachment = next;
        ThreadAttachmentTray.Visibility = item is null ? Visibility.Collapsed : Visibility.Visible;
        ThreadAttachmentPreview.Source = draft?.Preview;
        ThreadAttachmentPreview.Visibility = draft?.Preview is null ? Visibility.Collapsed : Visibility.Visible;
        ThreadAttachmentIcon.Visibility = draft?.Preview is null ? Visibility.Visible : Visibility.Collapsed;
        ThreadAttachmentName.Text = item is null ? "" : draft?.Name ?? "Готовим вложение…";
        ThreadAttachmentName.ToolTip = draft?.Name;
        ThreadRemoveAttachment.Visibility = draft is not null && item?.Sending == false ? Visibility.Visible : Visibility.Collapsed;
        ThreadAttachmentRetry.Visibility = item?.Error is null ? Visibility.Collapsed : Visibility.Visible;
        ThreadAttachmentRetry.IsEnabled = canSend;
        ThreadAttachmentMode.Visibility = item?.Ready == true && draft?.CanSendAsPhoto == true
            ? Visibility.Visible : Visibility.Collapsed;
        ThreadAttachmentMode.IsEnabled = canSend;
        bool photo = draft?.SendAsPhoto == true;
        ThreadAttachmentMode.Content = photo ? "Фото" : "Файл";
        string tooltip = photo ? "Отправить как файл" : "Отправить как фото";
        ThreadAttachmentMode.ToolTip = tooltip;
        AutomationProperties.SetName(ThreadAttachmentMode, tooltip);
        string size = draft?.Length switch
        {
            long bytes when bytes >= 1048576 => $"{bytes / 1048576d:0.#} МБ",
            long bytes when bytes >= 1024 => $"{bytes / 1024d:0.#} КБ",
            long bytes => $"{bytes} Б",
            _ => ""
        };
        ThreadAttachmentDetail.Text = draft is null ? "" :
            item?.Error is { } error ? "Ошибка · " + error :
            item?.Sending == true ? "Отправляем · Можно писать дальше" :
            size + (photo ? " · В чате" : " · По согласию");
        ThreadAttachmentDetail.ToolTip = item?.Caption is { Length: > 0 } caption
            ? ThreadAttachmentDetail.Text + "\n" + caption : ThreadAttachmentDetail.Text;
        ThreadAttachmentDetail.SetResourceReference(TextBlock.ForegroundProperty,
            item?.Error is null && item?.Sending != true ? "ConsoleMuted" : "ConsoleAccent");
    }
}
