using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Orbit;

sealed record MobileIconAsset(string Hash, byte[] Png, string? Preview);

static class MobilePanelIcons
{
    // Windows pads a small legacy icon to the top left of an otherwise empty jumbo cell.
    internal static BitmapSource? Unpad(BitmapSource image)
    {
        int width = image.PixelWidth, height = image.PixelHeight;
        if (width > 256 || height > 256) return image;
        var bgra = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        var data = new byte[width * height * 4];
        bgra.CopyPixels(data, width * 4, 0);
        int left = width, top = height, right = -1, bottom = -1;
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                if (data[(y * width + x) * 4 + 3] == 0) continue;
                left = Math.Min(x, left);
                right = Math.Max(x, right);
                top = Math.Min(y, top);
                bottom = Math.Max(y, bottom);
            }
        if (right < 0) return null;
        if (Math.Max(right - left + 1, bottom - top + 1) >= width * .75) return image;
        return new CroppedBitmap(image, new Int32Rect(left, top, right - left + 1, bottom - top + 1));
    }

    static byte[] Encode(ImageSource source, int size)
    {
        double ratio = size / Math.Max(source.Width, source.Height);
        var target = new Rect((size - source.Width * ratio) / 2, (size - source.Height * ratio) / 2,
            source.Width * ratio, source.Height * ratio);
        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
        using (var draw = visual.RenderOpen()) draw.DrawImage(source, target);
        var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var buffer = new MemoryStream();
        encoder.Save(buffer);
        return buffer.ToArray();
    }

    internal static MobileIconAsset Render(ImageSource source)
    {
        byte[] png = Encode(source, 256);
        if (png.Length > 270336) png = Encode(source, 192);
        var preview = Encode(source, 32);
        return new MobileIconAsset(Convert.ToHexString(SHA256.HashData(png)), png,
            preview.Length <= MobileHost.MaximumIconBytes ? Convert.ToBase64String(preview) : null);
    }

    internal static Task<Dictionary<Guid, MobileIconAsset>> Prepare(MobileShortcut[] selected,
        Dictionary<Guid, MobileIconAsset> result, Func<bool> stale)
    {
        var missing = selected.Where(tile => !result.ContainsKey(tile.Id))
            .Select(tile => (tile.Id, tile.App, Vector: MobileImLauncher.Reserved(tile.App) ? MobileImLauncher.Icon(tile.App) : null))
            .ToArray();
        if (missing.Length == 0) return Task.FromResult(result);
        var completion = new TaskCompletionSource<Dictionary<Guid, MobileIconAsset>>(TaskCreationOptions.RunContinuationsAsynchronously);
        // One STA for the batch, so Explorer handlers and PNG encoding stay off the UI thread.
        var worker = new Thread(() =>
        {
            foreach (var tile in missing)
            {
                if (stale()) break;
                try
                {
                    if ((tile.Vector ?? Catalog.PhoneIcon(tile.App)) is { Width: > 0, Height: > 0 } source)
                        result[tile.Id] = Render(source);
                }
                catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or COMException
                    or UnauthorizedAccessException or InvalidOperationException or FormatException or System.Security.SecurityException) { }
            }
            completion.TrySetResult(result);
        }) { IsBackground = true, Name = "Orbit mobile icons" };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        return completion.Task;
    }
}

sealed partial class MobileHost
{
    MobileGridOptions portraitOptions = new(), landscapeOptions = new();
    Dictionary<Guid, MobileIconAsset> panelArtwork = new();

    internal Dictionary<Guid, MobileIconAsset> CurrentArtwork()
    {
        lock (gate) return new(panelArtwork);
    }

    async Task SendPanelIcons(Command command, Stream connection, CancellationToken token)
    {
        Reply reply = new("denied");
        byte[][]? pictures = null;
        lock (gate)
        {
            if (!closed && command.Device != Guid.Empty && ValidSecret(command.Key) &&
                command.IconIds is { Length: > 0 and <= 6 } ids && ids.Distinct().Count() == ids.Length)
            {
                string digest = Convert.ToHexString(SHA256.HashData(Convert.FromHexString(command.Key!)));
                if (devices.Any(entry => entry.Device.Id == command.Device && MatchesSecret(entry.KeyHash, digest)))
                {
                    if (command.PanelRevision != panelRevision || !ids.All(panelArtwork.ContainsKey)) reply = new("changed");
                    else
                    {
                        pictures = ids.Select(id => panelArtwork[id].Png).ToArray();
                        reply = new("icons", IconLengths: pictures.Select(p => p.Length).ToArray());
                    }
                }
            }
        }
        await WriteReply(connection, reply, token).ConfigureAwait(false);
        if (pictures != null)
            foreach (var png in pictures) await connection.WriteAsync(png, token).ConfigureAwait(false);
    }
}
