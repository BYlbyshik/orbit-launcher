using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Orbit;

static class ChatAvatarChecks
{
    static readonly string Lan = "lan:" + new string('A', 64);
    static readonly string Net = "net:" + new string('b', 24);
    static void Check(bool ok, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!ok) throw new InvalidOperationException("Failed at line " + line);
    }

    static void Reject(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Invalid input accepted.");
    }

    [STAThread]
    static int Main(string[] args)
    {
        if (!Path.GetFileName(Environment.CurrentDirectory).StartsWith("orbit-avatar-check-", StringComparison.Ordinal))
            return 2;
        var root = Path.Combine(Environment.CurrentDirectory, "synthetic");
        typeof(Catalog).GetProperty("Data", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, root);
        try
        {
            if (args[0] == "write")
            {
                var body = new StackPanel();
                var dialog = new Window { Content = body };
                var picker = OrbitSession.BuildChatAvatarEditor(dialog, body, Brushes.CornflowerBlue);
                Check(dialog.Content is ScrollViewer scroll && scroll.Content == body);
                Check(picker.Content is "Выбрать фото…");
                body.Measure(new Size(370, 600));
                Check(body.DesiredSize.Height > 300);
                dialog.Close();
                var noise = new byte[768 * 384 * 3];
                new Random(123).NextBytes(noise);
                var source = BitmapSource.Create(768, 384, 96, 96, PixelFormats.Bgr24, null, noise, 768 * 3);
                var png = new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(source));
                using var buffer = new MemoryStream();
                png.Save(buffer);
                buffer.Position = 0;
                var crop = new ChatAvatarCrop(ChatAvatarCrop.Load(buffer));
                crop.Update(1);
                Check(crop.Brush.Viewbox.X == .25 && crop.Brush.Viewbox.Width == .5);
                crop.Update(2, 10, -10);
                Check(crop.Brush.Viewbox.X == 0 && crop.Brush.Viewbox.Y == .5);
                var photo = ChatAvatars.Encode(crop.Render());
                Check(photo.Length is > 500 and <= 28672);
                var image = ChatAvatarCrop.Load(new MemoryStream(photo));
                Check(image.PixelWidth == 256 && image.PixelHeight == 256);
                var expected = Convert.ToHexString(SHA256.HashData(photo)).ToLowerInvariant();
                int updates = 0;
                ChatAvatars.ChangedByUser += () => ++updates;
                ChatAvatars.SaveOwn(photo);
                Check(ChatAvatars.Revision == expected && ChatAvatars.OwnBytes()!.SequenceEqual(photo));
                Reject(() => ChatAvatars.Commit("../", expected, photo));
                Reject(() => ChatAvatars.Commit(Lan, new string('a',64), photo));
                Reject(() => ChatAvatars.Commit(Net, expected, null));
                Reject(() => ChatAvatars.SaveOwn(new byte[28673]));
                Reject(() => ChatAvatars.SaveOwn(new byte[48]));
                Reject(() => ChatAvatars.Encode(source));
                ChatAvatars.Commit(Net, expected, photo);
                Check(ChatAvatars.CachedHash(Lan, Net) == expected && ChatAvatars.CachedHash(Lan) == "");
                ChatAvatars.Commit(Lan, expected, photo);
                Check(ChatAvatars.Cached(Lan.ToLowerInvariant(), expected));
                Check(ChatAvatars.Matches(Net, Lan, expected));
                ChatAvatars.Commit(Net, "", null);
                Check(ChatAvatars.Matches(Lan, Net, "") && updates == 1);
                var files = Directory.GetFiles(Path.Combine(root,"ChatAvatars"));
                Check(files.Length == 3 && files.All(path => File.ReadAllBytes(path).AsSpan().IndexOf(photo) < 0));
            }
            else if (args[0] == "reload")
            {
                Check(ChatAvatars.Revision.Length == 64 && ChatAvatars.Cached(Lan, ChatAvatars.Revision));
                Check(ChatAvatars.Matches(Lan,Net,"") && ChatAvatars.CachedHash(Lan, Net) == "");
                ChatAvatars.SaveOwn(null);
                Check(ChatAvatars.OwnBytes() == null && ChatAvatars.Revision == "");
            }
            else Check(ChatAvatars.OwnBytes() == null && ChatAvatars.CachedHash(Lan).Length == 64);
            Console.WriteLine("PASS avatars " + args[0]);
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}
