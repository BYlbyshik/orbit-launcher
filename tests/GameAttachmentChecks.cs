using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Orbit;

sealed partial class OrbitSession
{
    async Task CheckGameAttachments(GameConsoleWindow panel, LocalMessenger a, LocalMessenger b,
        LocalMessenger c, string group, CancellationToken token)
    {
        async Task Wait(Func<bool> ready, string checkpoint)
        {
            long until = Environment.TickCount64 + 16000;
            while (!ready())
            {
                if (Environment.TickCount64 > until) throw new TimeoutException("Game attachments: " + checkpoint);
                await Task.Delay(35, token);
            }
        }

        async Task Open(string conversation)
        {
            GameConsoleWindow.PressChat(panel.BackFromChat);
            await panel.OpenThreadForTest(conversation);
        }

        bool PreviewReady() => panel.ThreadAttachmentTray.IsVisible && panel.ThreadAttachmentPreview.Source != null &&
            panel.ThreadAttachmentName.Text.Length > 0 && panel.ThreadAttachmentMode.IsEnabled && panel.SendThreadReply.IsEnabled;
        bool Empty() => !panel.ThreadAttachmentTray.IsVisible && panel.ThreadInput.Text.Length == 0 &&
            panel.ThreadAttach.IsEnabled && !panel.SendThreadReply.IsEnabled;

        async Task Paste(string format, object value)
        {
            // Raise only the WPF event on this textbox. The OS clipboard is never read or changed.
            var data = new DataObject(format, value);
            panel.ThreadInput.RaiseEvent(new DataObjectPastingEventArgs(data, false, format)
                { RoutedEvent = DataObject.PastingEvent });
            await Wait(PreviewReady, "preview for " + format);
        }

        const string photo = "Снимок северного склона";
        const string original = "Исходник для Никиты";
        static ChatAttachment[] Items(LocalMessenger chat, string caption) =>
            chat.Profile.Attachments.Where(x => x.Caption == caption).ToArray();

        var pixels = new byte[1920 * 1080 * 3];
        Array.Fill(pixels, (byte)192, 0, pixels.Length / 2);
        var bitmap = BitmapSource.Create(1920, 1080, 96, 96, PixelFormats.Bgr24, null, pixels, 1920 * 3);
        bitmap.Freeze();

        int before = a.Profile.Attachments.Length;
        await Open(group);
        await Wait(Empty, "empty group composer");
        await Paste(DataFormats.Bitmap, bitmap);
        panel.ThreadInput.Text = photo;
        await Open(c.Id);
        await Wait(Empty, "group draft leaked into private chat");
        await Open(group);
        await Wait(PreviewReady, "restored group draft");
        AssertChat(panel.ThreadInput.Text == photo && a.Profile.Attachments.Length == before,
            "lost caption or sent without a click");
        GameConsoleWindow.PressChat(panel.ThreadRemoveAttachment);
        AssertChat(!panel.ThreadAttachmentTray.IsVisible && panel.ThreadInput.Text == photo,
            "removing attachment removed the caption");
        await Paste(DataFormats.Bitmap, bitmap);
        GameConsoleWindow.PressChat(panel.SendThreadReply);
        await Wait(() => Empty() && Items(b, photo).Length > 0 && Items(c, photo).Length > 0, "group offers");
        var offers = Items(a, photo);
        var accept = Items(b, photo).Single();
        var decline = Items(c, photo).Single();
        AssertChat(offers.Length == 2 && offers.All(x => x.Photo && x.Outgoing && x.Conversation == group) &&
            offers[0].BatchId.HasValue && offers[0].BatchId == offers[1].BatchId &&
            new[] { accept, decline }.All(x => x.Photo && !x.Outgoing && x.Conversation == group &&
                x.Peer == a.Id && x.State == ChatFileState.Offered && x.Path == null),
            "incorrect group batch or photo already downloaded");

        b.AcceptChatPhoto(accept.Id);
        AssertChat(c.DeclineFile(decline.Id), "could not decline photo");
        await Wait(() => Items(b, photo).Any(x => x.State == ChatFileState.Complete) &&
            Items(a, photo).Any(x => x.Peer == b.Id && x.State == ChatFileState.Complete) &&
            Items(a, photo).Any(x => x.Peer == c.Id && x.State == ChatFileState.Declined), "individual group decisions");
        var received = Items(b, photo).Single();
        var decoded = ChatPhoto.Load(received.Path!);
        var jpeg = await File.ReadAllBytesAsync(received.Path!, token);
        AssertChat(decoded.PixelWidth == ChatPhoto.MaximumDimension && decoded.PixelHeight == 900 &&
            ChatPhoto.ValidSize(jpeg.Length) && (await File.ReadAllBytesAsync(offers[0].Path!, token)).SequenceEqual(jpeg) &&
            Items(c, photo).Single() is { State: ChatFileState.Declined, Path: null },
            "wrong normalized JPEG, changed bytes or download after refusal");

        // A second paste uses a real synthetic file so that the original can be compared byte for byte.
        await Open(c.Id);
        await Wait(Empty, "private composer after group send");
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var buffer = new MemoryStream();
        png.Save(buffer);
        byte[] source = buffer.ToArray();
        string path = Path.GetFullPath("chat-original-" + Guid.NewGuid().ToString("N") + ".png");
        await File.WriteAllBytesAsync(path, source, token);
        await Paste(DataFormats.FileDrop, new[] { path });
        GameConsoleWindow.PressChat(panel.ThreadAttachmentMode);
        panel.ThreadInput.Text = original;
        GameConsoleWindow.PressChat(panel.SendThreadReply);
        await Wait(() => Empty() && Items(c, original).Length > 0, "private original offer");
        var file = Items(c, original).Single();
        AssertChat(file.Conversation == a.Id && !file.Photo && file.Name == Path.GetFileName(path) &&
            file.State == ChatFileState.Offered && file.Path == null, "original converted or auto-accepted");
        string destination = path + ".received";
        c.AcceptFile(file.Id, destination);
        await Wait(() => Items(c, original).Any(x => x.State == ChatFileState.Complete) &&
            Items(a, original).Any(x => x.State == ChatFileState.Complete), "private original transfer");
        AssertChat((await File.ReadAllBytesAsync(destination, token)).SequenceEqual(source) &&
            Items(a, original).Length == 1 && Items(c, original).Length == 1 && Items(b, original).Length == 0 &&
            Items(a, photo).Length == 2 && Items(b, photo).Length == 1 && Items(c, photo).Length == 1 &&
            !a.Profile.Messages.Any(m => m.Text == photo || m.Text == original) && Empty(),
            "private bytes, duplicate messages, leaked original or stale composer");
        Console.WriteLine("Game attachments: isolated drafts, group photo consent, JPEG resize and private original bytes passed.");
    }
}
