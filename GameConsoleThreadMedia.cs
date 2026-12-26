using System;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Orbit;

sealed partial class GameConsoleWindow
{
    CancellationTokenSource? threadMediaLife;
    ChatPhotoPreviews? threadPhotos;
    ChatVoicePlayback? threadPlayback;

    void StartThreadMedia()
    {
        threadMediaLife = new();
        threadPhotos = new(ThreadScroll, threadMediaLife.Token, () => IsChatPanelActive);
        threadPlayback = new();
    }

    void ReleaseThreadMedia()
    {
        threadMediaLife?.Cancel();
        threadMediaLife?.Dispose();
        threadMediaLife = null;
        threadPhotos?.Reset();
        threadPhotos = null;
        threadPlayback?.Dispose();
        threadPlayback = null;
    }

    void RefreshThreadMedia(MobileChatMessage[] rows)
    {
        threadPhotos?.RetainIds(rows.Where(row => row.Photo?.CanView == true).Select(row => row.Photo!.Id));
        threadPhotos?.Refresh();
        if (threadPlayback is not { } playback) return;
        foreach (var old in shownReplies)
            if ((old.Voice ?? old.Audio) is { } file && playback.Selected(file.Id) &&
                !rows.Any(row => (row.Voice ?? row.Audio) is { CanView: true } current && current.Id == file.Id))
                playback.Stop();
    }

    void AddThreadMedia(StackPanel stack, MobileChatMessage row, MobileChatAttachment media)
    {
        if (threadService is not { } service || threadId is not { } id || threadMediaLife is null ||
            threadPlayback is not { } playback || threadPhotos is null) return;
        var token = threadMediaLife.Token;
        var kind = row.Photo is not null ? ChatCacheKind.Photo : row.Voice is not null ? ChatCacheKind.Voice :
            row.Audio is not null ? ChatCacheKind.Audio : ChatCacheKind.File;
        string label = kind switch
        {
            ChatCacheKind.Photo => "Фотография",
            ChatCacheKind.Voice => "Голосовое  ·  " + VoiceClip.Duration(media.Length),
            _ => media.Name ?? "Вложение"
        };
        bool Current() => !token.IsCancellationRequested && IsChatPanelActive && threadId == id;
        ChatAttachment? Lookup() => MobileChats.Attachment(service, id, media.Id, kind);
        Button ActionButton(string name, string title, RoutedEventHandler handle)
        {
            var button = new Button
            {
                Name = name, Tag = media.Id, Style = (Style)FindResource("ConsoleButton"),
                Content = new TextBlock { Text = title, FontSize = 13, TextWrapping = TextWrapping.Wrap },
                Padding = new Thickness(9, 5, 9, 5), Margin = new Thickness(0, 3, 4, 3)
            };
            AutomationProperties.SetName(button, title);
            button.Click += handle;
            return button;
        }

        if (kind != ChatCacheKind.File && !row.Outgoing && media.State == "offered")
        {
            var size = media.Length < 1048576 ? $"{Math.Ceiling(media.Length / 1024d)} КБ" : $"{media.Length / 1048576d:0.#} МБ";
            var title = new TextBlock { Text = label + "  ·  " + size, TextWrapping = TextWrapping.Wrap, FontSize = 14 };
            title.SetResourceReference(TextBlock.ForegroundProperty, "ConsoleText");
            stack.Children.Add(title);
            var actions = new WrapPanel();
            async void Decide(object sender, RoutedEventArgs args)
            {
                if (!Current() || !actions.IsEnabled || Lookup() is not { Outgoing: false, State: ChatFileState.Offered } file) return;
                actions.IsEnabled = false;
                bool accept = ((Button)sender).Name == "AcceptMedia";
                ShowThreadStatus("");
                try
                {
                    await System.Threading.Tasks.Task.Run(() =>
                    {
                        if (!accept) service.DeclineFile(file.Id);
                        else if (kind == ChatCacheKind.Photo) service.AcceptChatPhoto(file.Id);
                        else if (kind == ChatCacheKind.Voice) service.AcceptVoiceClip(file.Id);
                        else if (kind == ChatCacheKind.Audio) service.AcceptChatAudio(file);
                    });
                    if (Current()) RefreshThread(service);
                }
                catch (Exception ex) when (OrbitSession.ChatError(ex))
                {
                    if (Current()) ShowThreadStatus(ex.Message);
                    actions.IsEnabled = true;
                }
            }
            actions.Children.Add(ActionButton("AcceptMedia", "Принять", Decide));
            actions.Children.Add(ActionButton("DeclineMedia", "Отклонить", Decide));
            stack.Children.Add(actions);
            return;
        }

        if (media.CanView && kind != ChatCacheKind.File && Lookup() is { } item && MobileChats.CanView(item))
        {
            if (kind == ChatCacheKind.Photo)
            {
                var preview = ActionButton("ThreadPhoto", "Открыть фотографию в чате", ExpandConversation);
                var view = threadPhotos.Add(item);
                view.MaxWidth = 235;
                preview.Content = view;
                preview.Padding = new Thickness(2);
                preview.ToolTip = "Открыть в полном чате";
                stack.Children.Add(preview);
                return;
            }

            async void Play(object sender, RoutedEventArgs args)
            {
                if (!Current() || Lookup() is not { } latest || !MobileChats.CanView(latest)) return;
                ShowThreadStatus("");
                try
                {
                    if (latest.Voice) await playback.Toggle(media.Id, () => VoiceClip.ReadFile(latest.Path!), token);
                    else playback.ToggleAudio(media.Id, latest.Path!, () =>
                    {
                        if (Current()) ShowThreadStatus("Не удалось воспроизвести аудиофайл.");
                    });
                }
                catch (Exception ex) when (OrbitSession.ChatError(ex) || ex is TimeoutException)
                {
                    if (Current()) ShowThreadStatus(ex.Message);
                }
            }
            var control = ActionButton("PlayMedia", label, Play);
            void Update()
            {
                bool playing = playback.Selected(media.Id);
                ((TextBlock)control.Content).Text = playing ? "■   Остановить" : "▶   " + label;
                AutomationProperties.SetName(control, (playing ? "Остановить · " : "Прослушать · ") + label);
            }
            control.Loaded += (_, _) => { playback.Changed += Update; Update(); };
            control.Unloaded += (_, _) => playback.Changed -= Update;
            stack.Children.Add(control);
            return;
        }
        var open = ActionButton("FullChatMedia", label + "  ↗", ExpandConversation);
        open.ToolTip = "Открыть вложение в полном чате";
        stack.Children.Add(open);
    }
}
