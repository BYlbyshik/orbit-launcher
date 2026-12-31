using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Microsoft.Win32;
using static Orbit.Visuals;

namespace Orbit;

// One relative source rectangle drives both the circular preview and saved square.
internal sealed class ChatAvatarCrop(BitmapSource source)
{
    double x = .5, y = .5;
    internal readonly ImageBrush Brush = new(source) { ViewboxUnits = BrushMappingMode.RelativeToBoundingBox };

    internal void Update(double zoom, double dx = 0, double dy = 0)
    {
        double span = Math.Min(source.PixelWidth, source.PixelHeight) / Math.Clamp(zoom, 1, 5);
        double w = span / source.PixelWidth, h = span / source.PixelHeight;
        x = Math.Clamp(x - dx * w, w / 2, 1 - w / 2);
        y = Math.Clamp(y - dy * h, h / 2, 1 - h / 2);
        Brush.Viewbox = new Rect(x - w / 2, y - h / 2, w, h);
    }

    internal static Brush Backdrop
    {
        get
        {
            var brush = Visuals.Brush("#222831");
            brush.Freeze();
            return brush;
        }
    }

    internal BitmapSource Render()
    {
        int side = ChatAvatars.Side;
        var image = new RenderTargetBitmap(side, side, 96, 96, PixelFormats.Pbgra32);
        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
        using (var context = visual.RenderOpen())
        {
            var rect = new Rect(0, 0, side, side);
            context.DrawRectangle(Backdrop, null, rect);
            context.DrawRectangle(Brush, null, rect);
        }
        image.Render(visual);
        image.Freeze();
        return image;
    }

    internal static BitmapSource Load(Stream input)
    {
        if (input.Length is < 8 or > 32 * 1024 * 1024) throw new InvalidDataException();
        Span<byte> header = stackalloc byte[8];
        input.ReadExactly(header);
        input.Position = 0;
        const BitmapCreateOptions options = BitmapCreateOptions.IgnoreColorProfile | BitmapCreateOptions.DelayCreation;
        BitmapDecoder reader = header[0] == 255 && header[1] == 216
            ? new JpegBitmapDecoder(input, options, BitmapCacheOption.None)
            : header.SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })
                ? new PngBitmapDecoder(input, options, BitmapCacheOption.None) : throw new InvalidDataException();
        var frame = reader.Frames[0];
        int w = frame.PixelWidth, h = frame.PixelHeight;
        if (w < 1 || h < 1 || w > 16384 || h > 16384 || (long)w * h > 64000000) throw new InvalidDataException();
        int orientation = 1;
        try
        {
            if (reader is JpegBitmapDecoder && frame.Metadata is BitmapMetadata meta &&
                meta.GetQuery("/app1/ifd/{ushort=274}") is ushort value) orientation = value;
        }
        catch (NotSupportedException) { }
        input.Position = 0;
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        bitmap.StreamSource = input;
        if (w >= h && w > 2048) bitmap.DecodePixelWidth = 2048;
        if (h > w && h > 2048) bitmap.DecodePixelHeight = 2048;
        bitmap.Rotation = orientation switch
        {
            3 or 4 => Rotation.Rotate180, 5 or 6 => Rotation.Rotate90,
            7 or 8 => Rotation.Rotate270, _ => Rotation.Rotate0
        };
        bitmap.EndInit();
        BitmapSource result = orientation is 2 or 4 or 5 or 7
            ? new TransformedBitmap(bitmap, new ScaleTransform(-1, 1)) : bitmap;
        result.Freeze();
        return result;
    }
}

sealed partial class OrbitSession
{
    void EditChatAvatar(Window window)
    {
        var (dialog, body) = CreateEditor("Фото профиля", 420);
        dialog.Owner = window;
        var picker = BuildChatAvatarEditor(dialog, body, Accent);
        ShowEditor(dialog, picker);
    }

    internal static Button BuildChatAvatarEditor(Window dialog, StackPanel body, Brush accent)
    {
        // CreateEditor attaches body directly to the window. Release that
        // logical parent before wrapping the content for low-height displays.
        dialog.Content = null;
        dialog.Content = new ScrollViewer
        {
            Content = body, MaxHeight = Math.Max(220, SystemParameters.WorkArea.Height - 80),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        const double side = 204;
        var face = new Ellipse { Fill = Brushes.Transparent, Focusable = true };
        var empty = Glyph("\uE77B", 72, Muted);
        var preview = new Grid { Width = side, Height = side, Children = {
            new Ellipse { Fill = ChatAvatarCrop.Backdrop }, empty, face,
            new Ellipse { Stroke = MessengerDesign.Rule, StrokeThickness = 2, IsHitTestVisible = false }
        }};
        body.Children.Add(preview);
        var zoom = new Slider { Minimum = 1, Maximum = 5, Value = 1, IsEnabled = false,
            Style = MenuTheme.PlaybackSlider, Margin = new Thickness(12, 0, 12, 0) };
        var scale = Label("100%", 13, Muted);
        DockPanel.SetDock(scale, Dock.Right);
        body.Children.Add(new DockPanel { Margin = new Thickness(0, 15, 0, 10),
            Children = { Label("Масштаб", 13, Muted), scale, zoom } });
        var hint = Label("", 13, Muted);
        hint.TextWrapping = TextWrapping.Wrap;
        hint.MinHeight = 38;
        body.Children.Add(hint);
        var actions = new Grid { Margin = new Thickness(0, 8, 0, 18) };
        actions.ColumnDefinitions.Add(new ColumnDefinition());
        actions.ColumnDefinitions.Add(new ColumnDefinition());
        var choose = Button("Выбрать фото…", null);
        var remove = Button("Убрать фото", null);
        choose.Margin = new Thickness(0, 0, 4, 0);
        remove.Margin = new Thickness(4, 0, 0, 0);
        Grid.SetColumn(remove, 1);
        actions.Children.Add(choose);
        actions.Children.Add(remove);
        body.Children.Add(actions);
        var cancel = Button("Отмена", null, Brushes.Transparent);
        cancel.IsCancel = true;
        var save = Button("Сохранить", null, accent);
        save.Foreground = Dark;
        save.IsDefault = true;
        save.Margin = new Thickness(8, 0, 0, 0);
        body.Children.Add(new StackPanel { Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, save } });

        ChatAvatarCrop? crop = null;
        bool original = false, saving = false;
        void SetPhoto(BitmapSource? image, bool changed)
        {
            crop = image == null ? null : new ChatAvatarCrop(image);
            zoom.Value = 1;
            crop?.Update(1);
            face.Fill = crop == null ? Brushes.Transparent : crop.Brush;
            empty.Visibility = crop == null ? Visibility.Visible : Visibility.Collapsed;
            face.Cursor = crop == null ? Cursors.Arrow : Cursors.SizeAll;
            zoom.IsEnabled = remove.IsEnabled = crop != null;
            save.IsEnabled = changed && (crop != null || original);
            hint.Text = crop != null ? "Перетащите фото или используйте стрелки. Колесо мыши меняет масштаб."
                : original ? "Фото исчезнет после сохранения." : "Выберите изображение JPG или PNG до 32 МБ.";
        }
        void Pan(double x, double y)
        {
            if (crop == null || x == 0 && y == 0) return;
            crop.Update(zoom.Value, x / side, y / side);
            save.IsEnabled = true;
        }
        Point start = default;
        face.MouseLeftButtonDown += (_, e) =>
        {
            if (crop == null) return;
            face.Focus();
            start = e.GetPosition(face);
            face.CaptureMouse();
        };
        face.MouseMove += (_, e) =>
        {
            if (!face.IsMouseCaptured) return;
            var next = e.GetPosition(face);
            Pan(next.X - start.X, next.Y - start.Y);
            start = next;
        };
        face.MouseLeftButtonUp += (_, _) => face.ReleaseMouseCapture();
        face.MouseWheel += (_, e) =>
        {
            if (crop == null) return;
            zoom.Value = Math.Clamp(zoom.Value + e.Delta / 800.0, 1, 5);
            e.Handled = true;
        };
        face.KeyDown += (_, e) =>
        {
            switch (e.Key)
            {
                case Key.Left: Pan(-4, 0); break;
                case Key.Right: Pan(4, 0); break;
                case Key.Up: Pan(0, -4); break;
                case Key.Down: Pan(0, 4); break;
                default: return;
            }
            e.Handled = true;
        };
        zoom.ValueChanged += (_, _) =>
        {
            crop?.Update(zoom.Value);
            scale.Text = zoom.Value.ToString("P0");
            save.IsEnabled = crop != null;
        };
        remove.Click += (_, _) => SetPhoto(null, true);
        choose.Click += async (_, _) =>
        {
            var picker = new OpenFileDialog { Filter = "Изображения (*.jpg, *.jpeg, *.png)|*.jpg;*.jpeg;*.png" };
            if (picker.ShowDialog(dialog) != true) return;
            body.IsEnabled = false;
            try
            {
                string path = picker.FileName;
                var image = await Task.Run(() =>
                {
                    using var input = File.OpenRead(path);
                    return ChatAvatarCrop.Load(input);
                });
                if (dialog.IsVisible) SetPhoto(image, true);
            }
            catch (Exception) { hint.Text = "Не удалось открыть фото. Выберите JPG или PNG до 32 МБ и 64 Мп."; }
            finally { body.IsEnabled = true; }
        };
        dialog.Closing += (_, e) => { if (saving) e.Cancel = true; };
        save.Click += async (_, _) =>
        {
            saving = true;
            body.IsEnabled = false;
            try
            {
                var pixels = crop?.Render();
                await Task.Run(() => ChatAvatars.SaveOwn(pixels == null ? null : ChatAvatars.Encode(pixels)));
            }
            catch (Exception) { hint.Text = "Не удалось сохранить фото. Попробуйте ещё раз."; return; }
            finally { body.IsEnabled = true; saving = false; }
            dialog.DialogResult = true;
        };
        body.IsEnabled = false;
        dialog.Loaded += async (_, _) =>
        {
            try
            {
                var photo = await Task.Run(() => ChatAvatars.OwnBytes() is { } data
                    ? ChatAvatarCrop.Load(new MemoryStream(data, writable: false)) : null);
                original = photo != null;
                SetPhoto(photo, false);
            }
            catch (Exception) { SetPhoto(null, false); }
            finally { body.IsEnabled = true; choose.Focus(); }
        };
        return choose;
    }
}
