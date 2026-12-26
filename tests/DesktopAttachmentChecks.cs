using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Orbit;

sealed partial class LocalMessenger
{
    internal void SeedEarlierPage(string peer)
    {
        var then = DateTimeOffset.UtcNow.AddDays(-1);
        var earlier = Enumerable.Range(0, 110).Select(index => new ChatMessage(Guid.NewGuid(), peer,
            index == 1 ? "Встреча у старого маяка" : "Маршрут " + index, then.AddSeconds(index), false, true));
        Change(profile => profile with { Messages = earlier.Concat(profile.Messages).ToArray() });
    }
}

// Built only in the temporary integration fixture. It uses routed input on hidden
// windows, with synthetic clipboard data and the two existing loopback profiles.
sealed partial class OrbitSession
{
    internal static readonly TaskCompletionSource HashStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal static readonly TaskCompletionSource AllowHash = new(TaskCreationOptions.RunContinuationsAsynchronously);

    async Task CheckDesktopAttachments(LocalMessenger local, LocalMessenger peer, string other,
        byte[] wav, byte[] jpeg, CancellationToken token)
    {
        var previous = selectChat;
        var window = new Window { Width = 900, Height = 680, WindowStyle = WindowStyle.None,
            Background = new SolidColorBrush(Color.FromRgb(19, 26, 42)) };
        var content = LocalChatContent(local, window, peer.Id);
        window.Content = content;
        ShowCallFixture(window);
        window.UpdateLayout();

        T Control<T>(string name) where T : FrameworkElement => CallTree<T>(content).Single(el => el.Name == name);
        var input = Control<TextBox>("ChatMessageInput");
        var send = Control<Button>("ChatSend");
        var tray = Control<Border>("ChatAttachmentTray");
        var mode = Control<Button>("ChatAttachmentMode");
        var retry = Control<Button>("ChatRetryAttachment");

        async Task Wait(Func<bool> ready, string checkpoint)
        {
            long until = Environment.TickCount64 + 10000;
            while (!ready())
            {
                if (Environment.TickCount64 > until) throw new TimeoutException("Desktop attachments: " + checkpoint);
                await Task.Delay(35, token);
            }
        }

        void Paste(string format, object data)
        {
            var args = new DataObjectPastingEventArgs(new DataObject(format, data), false, format)
                { RoutedEvent = DataObject.PastingEvent };
            input.RaiseEvent(args);
            AssertChat(args.CommandCancelled, "file/bitmap paste fell through to text");
        }

        void Snapshot(string file)
        {
            window.UpdateLayout();
            var target = new RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth + content.Margin.Left + content.Margin.Right),
                (int)Math.Ceiling(content.ActualHeight + content.Margin.Top + content.Margin.Bottom), 96, 96, PixelFormats.Pbgra32);
            var canvas = new DrawingVisual();
            using (var context = canvas.RenderOpen())
            {
                context.DrawRectangle(window.Background, null, new Rect(0, 0, target.PixelWidth, target.PixelHeight));
                var brush = new VisualBrush(content) { ViewboxUnits = BrushMappingMode.Absolute,
                    Viewbox = new Rect(VisualTreeHelper.GetOffset(content).X, VisualTreeHelper.GetOffset(content).Y,
                        content.ActualWidth, content.ActualHeight) };
                context.DrawRectangle(brush, null, new Rect(content.Margin.Left, content.Margin.Top,
                    content.ActualWidth, content.ActualHeight));
            }
            target.Render(canvas);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(target));
            using var stream = File.Create(file);
            encoder.Save(stream);
        }

        try
        {
            const string caption = "Подпись к снимку";
            var sample = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgr24, null, new byte[] { 221, 193, 81 }, 3);
            sample.Freeze();
            var picture = ChatAttachmentDraft.FromBitmap(sample);
            AssertChat(picture.Png != null && ChatPhoto.ValidSize(ChatPhoto.NormalizeDraft(picture.Png, token).Length) &&
                ChatPhoto.ValidSize(ChatPhoto.NormalizeDraft(jpeg, token).Length), "PNG or JPEG normalization");
            AssertChat(ChatAttachmentDraft.Capture(new DataObject(DataFormats.UnicodeText, "обычный текст")) == null,
                "plain paste intercepted");
            Paste(DataFormats.Bitmap, sample);
            await Wait(() => tray.IsVisible && mode.IsVisible && send.IsEnabled, "clipboard preview");
            input.Text = caption;
            selectChat!(other);
            AssertChat(!tray.IsVisible && input.Text.Length == 0, "draft exposed to another chat");
            selectChat!(peer.Id);
            AssertChat(tray.IsVisible && input.Text == caption && ((TextBlock)mode.Content).Text == "Фото", "missing photo draft");
            GameConsoleWindow.PressChat(mode);
            AssertChat(((TextBlock)mode.Content).Text == "Файл", "original toggle");
            GameConsoleWindow.PressChat(mode);
            Snapshot("chat-draft.png");
            GameConsoleWindow.PressChat(send);
            await Wait(() => peer.Profile.Attachments.Any(x => x.Caption == caption) && !tray.IsVisible, "inline offer");
            var photo = peer.Profile.Attachments.Single(x => x.Caption == caption);
            AssertChat(photo.Photo && photo.Path == null && photo.State == ChatFileState.Offered, "implicit photo consent");
            peer.AcceptChatPhoto(photo.Id);
            await Wait(() => peer.Profile.Attachments.Any(x => x.Id == photo.Id && x.State == ChatFileState.Complete), "inline photo");
            AssertChat(ChatPhoto.Load(peer.Profile.Attachments.Single(x => x.Id == photo.Id).Path!).PixelWidth == 1, "tiny photo");

            string path = Path.GetFullPath("fixture-slow.bin");
            await File.WriteAllBytesAsync(path, new byte[128 * 1024], token);
            Paste(DataFormats.FileDrop, new[] { path });
            await Wait(() => tray.IsVisible && send.IsEnabled, "file preview");
            input.Text = "Подпись остаётся с файлом";
            GameConsoleWindow.PressChat(send);
            await HashStarted.Task.WaitAsync(TimeSpan.FromSeconds(6), token);
            AssertChat(tray.IsVisible && input.Text.Length == 0, "file did not detach");
            input.Text = "Сообщение во время подготовки";
            AssertChat(send.IsEnabled, "file blocked next text");
            GameConsoleWindow.PressChat(send);
            await Wait(() => input.Text.Length == 0 &&
                peer.Profile.Messages.Count(m => m.Text == "Сообщение во время подготовки") == 1, "parallel text");
            input.Text = "Ещё один черновик";
            AllowHash.TrySetResult();
            await Wait(() => peer.Profile.Attachments.Any(x => x.Name == "fixture-slow.bin") && !tray.IsVisible, "file released");
            var slow = peer.Profile.Attachments.Single(x => x.Name == "fixture-slow.bin");
            AssertChat(input.Text == "Ещё один черновик" && slow.Caption == "Подпись остаётся с файлом", "late completion edited draft");
            peer.DeclineFile(slow.Id);

            string missing = Path.GetFullPath("restore-me.bin");
            await File.WriteAllBytesAsync(missing, new byte[8192], token);
            Paste(DataFormats.FileDrop, new[] { missing });
            await Wait(() => tray.IsVisible && send.IsEnabled, "retry draft");
            File.Delete(missing);
            input.Text = "Только для файла";
            GameConsoleWindow.PressChat(send);
            await Wait(() => retry.IsVisible, "missing file retry");
            input.Text = "Новый текст";
            await File.WriteAllBytesAsync(missing, new byte[8192], token);
            GameConsoleWindow.PressChat(retry);
            await Wait(() => !tray.IsVisible && peer.Profile.Attachments.Any(x => x.Name == "restore-me.bin"), "retry after restoring");
            var recovered = peer.Profile.Attachments.Single(x => x.Name == "restore-me.bin");
            AssertChat(input.Text == "Новый текст" && recovered.Caption == "Только для файла", "retry lost original caption");
            peer.DeclineFile(recovered.Id);

            string music = Path.GetFullPath("synthetic.wav");
            await File.WriteAllBytesAsync(music, wav, token);
            await peer.OfferFile(local.Id, music, token);
            await Wait(() => CallTree<Button>(content).Any(el => el.Name == "ChatAcceptAudio" && el.IsVisible), "in-chat audio action");
            var clip = local.Profile.Attachments.Single(x => x.Name == "synthetic.wav");
            AssertChat(!clip.CachedMedia && clip.Path == null && clip.State == ChatFileState.Offered, "implicit audio consent");
            GameConsoleWindow.PressChat(Control<Button>("ChatAcceptAudio"));
            await Wait(() => local.Profile.Attachments.Any(x => x.Id == clip.Id && x.State == ChatFileState.Complete && x.InlineAudio),
                "audio stored inline");
            var saved = local.Profile.Attachments.Single(x => x.Id == clip.Id);
            AssertChat((await File.ReadAllBytesAsync(saved.Path!, token)).SequenceEqual(wav), "changed audio bytes");
            var search = Control<TextBox>("ChatSearch");
            var list = Control<StackPanel>("ChatDirectory");
            Button[] Results() => list.Children.OfType<Button>().Where(el => el.IsVisible).ToArray();
            search.Text = "идёт устаревший запрос";
            search.Text = "полярная станция";
            await Wait(() => Results().Length == 1 && ((string)Results()[0].Tag).StartsWith("group:"), "group search");
            search.Text = "НИКИТА";
            await Wait(() => Results().Length == 1 && (string)Results()[0].Tag == peer.Id, "contact search");
            search.Text = "во время подготовки";
            await Wait(() => Results().Length == 1 && CallTree<TextBlock>(Results()[0]).Any(el =>
                el.Text.Contains("во время подготовки")), "message search");
            GameConsoleWindow.PressChat(Results()[0]);
            await Wait(() => CallTree<Border>(content).Any(el => el.Name == "ChatSearchMatch" &&
                CallTree<TextBlock>(el).Any(text => text.Text == "Сообщение во время подготовки")), "search result jump");
            search.Text = "restore-me.bin";
            await Wait(() => Results().Length == 1 && CallTree<TextBlock>(Results()[0]).Any(el =>
                el.Text.Contains("restore-me.bin")), "attachment search");
            GameConsoleWindow.PressChat(Results()[0]);
            AssertChat(Results().Length == 1, "selection hid the filtered list");
            await Wait(() => CallTree<Border>(content).Any(el => el.Name == "ChatSearchMatch" &&
                CallTree<TextBlock>(el).Any(text => text.Text == "restore-me.bin")), "file result jump");
            AssertChat(input.Text == "Новый текст", "search modified composer");
            search.Clear();
            await Wait(() => Results().Length == 3, "clear search");
            Snapshot("chat-directory.png");
            local.SeedEarlierPage(other);
            selectChat!(other);
            await Wait(() => CallTree<Button>(content).Any(el => el.Name == "ChatEarlier"), "missing page control");
            GameConsoleWindow.PressChat(Control<Button>("ChatEarlier"));
            await Wait(() => CallTree<TextBlock>(content).Any(el => el.Text == "Встреча у старого маяка"), "earlier page");
            selectChat!(peer.Id);
            search.Text = "старого маяка";
            await Wait(() => Results().Length == 1 && (string)Results()[0].Tag == other, "history search");
            GameConsoleWindow.PressChat(Results()[0]);
            await Wait(() => CallTree<Border>(content).Any(el => el.Name == "ChatSearchMatch" &&
                CallTree<TextBlock>(el).Any(text => text.Text == "Встреча у старого маяка")), "match outside initial page");
            search.Clear();
            selectChat!(peer.Id);
            AssertChat(input.Text == "Новый текст", "old history lookup lost draft");
            Console.WriteLine("Chat search: rapid changes, contact, group, message and attachment navigation preserved the draft.");
            window.Width = 430;
            window.UpdateLayout();
            selectChat!(peer.Id);
            Paste(DataFormats.Bitmap, sample);
            await Wait(() => mode.IsVisible && send.IsEnabled, "narrow mode");
            Snapshot("chat-narrow.png");
            var corner = send.TranslatePoint(new Point(send.ActualWidth, send.ActualHeight), content);
            AssertChat(corner.X <= content.ActualWidth && corner.X >= content.ActualWidth - 26 &&
                corner.Y <= content.ActualHeight && corner.Y >= content.ActualHeight - 26, "composer outside compact viewport " + corner);
            AssertChat(mode.ActualWidth >= 40 && send.ActualWidth > 24 && input.ActualWidth >= 80, "composer clipped");
            GameConsoleWindow.PressChat(Control<Button>("ChatRemoveAttachment"));
            AssertChat(!tray.IsVisible && input.Text == "Новый текст", "removing attachment cleared text");
            Console.WriteLine("Desktop composer: PNG/JPEG, preview, consent, parallel text, failed file retry, WAV in chat and narrow mode passed.");
        }
        finally
        {
            AllowHash.TrySetResult();
            window.Close();
            selectChat = previous;
        }
    }
}
