using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    string? PickThemeColor(string title, string initial)
    {
        Color original = ReadThemeColor(initial) ?? Color.FromRgb(45, 59, 87);
        var (dialog, body) = CreateEditor(title, 540);
        dialog.MaxHeight = Math.Max(360, SystemParameters.WorkArea.Height - 30);
        dialog.Content = null;
        dialog.Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

        var plane = new PaletteField(hueStrip: false) { Height = 190 };
        var hueStrip = new PaletteField(hueStrip: true) { Width = 25, Margin = new Thickness(10, 0, 0, 0) };
        System.Windows.Automation.AutomationProperties.SetName(plane, "Насыщенность и яркость");
        System.Windows.Automation.AutomationProperties.SetName(hueStrip, "Цветовой тон");
        var chooser = new DockPanel();
        DockPanel.SetDock(hueStrip, Dock.Right);
        chooser.Children.Add(hueStrip);
        chooser.Children.Add(plane);
        body.Children.Add(chooser);

        var fields = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        var patches = new UniformGrid { Columns = 2, Width = 136, Margin = new Thickness(0, 0, 10, 0) };
        DockPanel.SetDock(patches, Dock.Left);
        fields.Children.Add(patches);
        Border AddPatch(string label, Color color)
        {
            var stack = new StackPanel { Margin = new Thickness(0, 0, 5, 0) };
            var patch = Panel(new SolidColorBrush(color), 9, stroke: Chrome(ThemeTone.Edge, "#697C99"));
            patch.Height = 27;
            stack.Children.Add(patch);
            var caption = Label(label, 10, Muted);
            caption.HorizontalAlignment = HorizontalAlignment.Center;
            stack.Children.Add(caption);
            patches.Children.Add(stack);
            return patch;
        }

        AddPatch("До", original);
        var selectedPatch = AddPatch("После", original);
        var hexSurface = Input(out var hex, "HEX, например #6B87CE", Accent, Hex(original));
        hexSurface.Height = 42;
        hex.MaxLength = 12;
        fields.Children.Add(hexSurface);
        body.Children.Add(fields);

        var channels = new UniformGrid { Columns = 3, Margin = new Thickness(0, 11, 0, 0) };
        body.Children.Add(channels);
        var sliders = new Slider[3];
        var readouts = new TextBlock[3];
        for (int i = 0; i < sliders.Length; i++)
        {
            string label = "RGB"[i].ToString();
            var group = new StackPanel { Margin = new Thickness(0, 0, 10, 0) };
            readouts[i] = Label(label, 11, Muted, true);
            group.Children.Add(readouts[i]);
            sliders[i] = new Slider { Minimum = 0, Maximum = 255, TickFrequency = 1,
                IsSnapToTickEnabled = true, IsMoveToPointEnabled = true, SmallChange = 1, LargeChange = 16 };
            System.Windows.Automation.AutomationProperties.SetName(sliders[i], label);
            group.Children.Add(sliders[i]);
            channels.Children.Add(group);
        }

        var swatches = new WrapPanel { Margin = new Thickness(0, 7, 0, 0) };
        var captionSwatch = Label("Быстрые и недавние цвета", 11.5, Muted);
        captionSwatch.Margin = new Thickness(0, 11, 0, 0);
        body.Children.Add(captionSwatch);
        body.Children.Add(swatches);
        var common = new[] { "#F2F4FF", "#171B2A", "#2B3C68", "#7AA6F0", "#AF8AE8", "#EE9EB7", "#FFCA92", "#B8F4D6", "#50B9AF", "#E77776" };

        double h = 0, s = 0, v = 0;
        bool updating = false;
        Color selected = original;
        void Sync(bool writeHex)
        {
            updating = true;
            plane.Set(h, s, v);
            hueStrip.Set(h, s, v);
            selectedPatch.Background = new SolidColorBrush(selected);
            if (writeHex) hex.Text = Hex(selected);
            int[] rgb = { selected.R, selected.G, selected.B };
            for (int i = 0; i < sliders.Length; i++)
            {
                sliders[i].Value = rgb[i];
                readouts[i].Text = $"{"RGB"[i]}  {rgb[i]}";
            }
            updating = false;
        }

        void SetFromRgb(Color value, bool writeHex)
        {
            selected = value;
            (double tone, s, v) = ToHsv(value);
            if (s > 0) h = tone;
            Sync(writeHex);
        }

        void SetFromHsv()
        {
            selected = FromHsv(h, s, v);
            Sync(writeHex: true);
        }

        plane.Changed += (x, y) => { s = x; v = 1 - y; SetFromHsv(); };
        hueStrip.Changed += (_, y) => { h = y * 360; SetFromHsv(); };
        foreach (var slider in sliders)
            slider.ValueChanged += (_, _) =>
            {
                if (!updating) SetFromRgb(Color.FromRgb((byte)sliders[0].Value, (byte)sliders[1].Value, (byte)sliders[2].Value), true);
            };

        var status = Label("", 11, Chrome(ThemeTone.Danger, "#FFC1C7"));
        status.Margin = new Thickness(0, 6, 0, 0);
        body.Children.Add(status);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 7, 0, 0) };
        var cancel = Button(Label("Отмена", 13, Muted), () => dialog.DialogResult = false);
        cancel.IsCancel = true;
        var apply = Button(Label("Применить", 13, Dark, true), () =>
        {
            if (ParseHex(hex.Text) is not { } parsed) return;
            selected = parsed;
            dialog.DialogResult = true;
        }, Accent);
        apply.IsDefault = true;
        buttons.Children.Add(cancel);
        buttons.Children.Add(apply);
        body.Children.Add(buttons);

        hex.TextChanged += (_, _) =>
        {
            if (updating) { status.Text = ""; apply.IsEnabled = true; return; }
            var value = ParseHex(hex.Text);
            apply.IsEnabled = value is not null;
            status.Text = value is null ? "Введите три или шесть шестнадцатеричных цифр." : "";
            if (value is { } valid) SetFromRgb(valid, writeHex: false);
        };
        foreach (var color in settings.RecentThemeColors.Take(12).Concat(common).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (ReadThemeColor(color) is not { } value) continue;
            var dot = Panel(new SolidColorBrush(value), 6, stroke: Chrome(ThemeTone.Edge, "#8BA0C2"));
            dot.Width = dot.Height = 22;
            var button = Button(dot, () => SetFromRgb(value, true), padding: new Thickness(3));
            button.ToolTip = color;
            System.Windows.Automation.AutomationProperties.SetName(button, color);
            swatches.Children.Add(button);
        }

        SetFromRgb(original, true);
        if (!ShowEditor(dialog, hex)) return null;
        string result = Hex(selected);
        settings.RecentThemeColors.RemoveAll(value => value.Equals(result, StringComparison.OrdinalIgnoreCase));
        settings.RecentThemeColors.Insert(0, result);
        if (settings.RecentThemeColors.Count > 12)
            settings.RecentThemeColors.RemoveRange(12, settings.RecentThemeColors.Count - 12);
        return result;
    }

    internal static string Hex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    internal static Color? ParseHex(string raw)
    {
        string text = raw.Trim().TrimStart('#');
        if (text.Length == 3) text = string.Concat(text.SelectMany(value => new[] { value, value }));
        return ReadThemeColor("#" + text);
    }

    internal static (double Hue, double Saturation, double Value) ToHsv(Color color)
    {
        double r = color.R / 255d, g = color.G / 255d, b = color.B / 255d;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
        double delta = max - min;
        if (delta == 0) return (0, 0, max);
        double h = max == r ? (g - b) / delta : max == g ? 2 + (b - r) / delta : 4 + (r - g) / delta;
        return ((h * 60 + 360) % 360, delta / max, max);
    }

    internal static Color FromHsv(double hue, double saturation, double value)
    {
        double sector = (hue % 360) / 60;
        double chroma = value * saturation, x = chroma * (1 - Math.Abs(sector % 2 - 1)), offset = value - chroma;
        var (r, g, b) = (int)sector switch
        {
            0 => (chroma, x, 0d), 1 => (x, chroma, 0d), 2 => (0d, chroma, x),
            3 => (0d, x, chroma), 4 => (x, 0d, chroma), _ => (chroma, 0d, x)
        };
        return Color.FromRgb((byte)Math.Round(255 * (r + offset)), (byte)Math.Round(255 * (g + offset)),
            (byte)Math.Round(255 * (b + offset)));
    }

    internal sealed class PaletteField : FrameworkElement
    {
        static readonly Pen Outer = new(Brushes.Black, 3.2);
        static readonly Pen Inner = new(Brushes.White, 1.4);
        static readonly Brush WhiteFade = new LinearGradientBrush(Colors.White, Color.FromArgb(0, 255, 255, 255), 0);
        static readonly Brush BlackFade = new LinearGradientBrush(Color.FromArgb(0, 0, 0, 0), Colors.Black, 90);
        static readonly Brush Rainbow = new LinearGradientBrush(new GradientStopCollection(
            Enumerable.Range(0, 7).Select(i => new GradientStop(FromHsv(i * 60, 1, 1), i / 6d))), 90);
        readonly bool hueStrip;
        double hue, saturation, brightness;
        public event Action<double, double>? Changed;

        public PaletteField(bool hueStrip)
        {
            this.hueStrip = hueStrip;
            Focusable = true;
            Cursor = Cursors.Cross;
            SnapsToDevicePixels = true;
        }

        public void Set(double h, double s, double v)
        {
            hue = h;
            saturation = s;
            brightness = v;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            if (ActualWidth <= 0 || ActualHeight <= 0) return;
            var box = new Rect(0, 0, ActualWidth, ActualHeight);
            var rounded = new RectangleGeometry(box, 8, 8);
            dc.PushClip(rounded);
            if (hueStrip) dc.DrawRectangle(Rainbow, null, box);
            else
            {
                dc.DrawRectangle(new SolidColorBrush(FromHsv(hue, 1, 1)), null, box);
                dc.DrawRectangle(WhiteFade, null, box);
                dc.DrawRectangle(BlackFade, null, box);
            }
            dc.Pop();
            double Margin(double pixels, double extent) => Math.Clamp(pixels, Math.Min(5, extent / 2), Math.Max(extent - 5, extent / 2));
            if (hueStrip)
            {
                double position = Margin(hue / 360 * ActualHeight, ActualHeight);
                dc.DrawRoundedRectangle(null, Outer, new Rect(2, position - 3, Math.Max(0, ActualWidth - 4), 6), 3, 3);
                dc.DrawRoundedRectangle(null, Inner, new Rect(2, position - 3, Math.Max(0, ActualWidth - 4), 6), 3, 3);
            }
            else
            {
                var point = new Point(Margin(saturation * ActualWidth, ActualWidth), Margin((1 - brightness) * ActualHeight, ActualHeight));
                dc.DrawEllipse(null, Outer, point, 5, 5);
                dc.DrawEllipse(null, Inner, point, 5, 5);
            }
        }

        void PointAt(Point point)
        {
            if (ActualWidth <= 0 || ActualHeight <= 0) return;
            Changed?.Invoke(Math.Clamp(point.X / ActualWidth, 0, 1), Math.Clamp(point.Y / ActualHeight, 0, 1));
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            Focus();
            CaptureMouse();
            PointAt(e.GetPosition(this));
            e.Handled = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (IsMouseCaptured && e.LeftButton == MouseButtonState.Pressed) PointAt(e.GetPosition(this));
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            if (IsMouseCaptured) { PointAt(e.GetPosition(this)); ReleaseMouseCapture(); }
            e.Handled = true;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            double step = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? .08 : .015;
            e.Handled = Nudge(e.Key, step);
        }

        internal bool Nudge(Key key, double step)
        {
            double x = saturation, y = hueStrip ? hue / 360 : 1 - brightness;
            switch (key)
            {
                case Key.Up: y -= step; break;
                case Key.Down: y += step; break;
                case Key.Left when !hueStrip: x -= step; break;
                case Key.Right when !hueStrip: x += step; break;
                default: return false;
            }
            Changed?.Invoke(Math.Clamp(x, 0, 1), Math.Clamp(y, 0, 1));
            return true;
        }
    }
}
