using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Orbit;

static class Visuals
{
    public static readonly Brush Text = Chrome(ThemeTone.Text, "#F2F4FF");
    public static readonly Brush Muted = Chrome(ThemeTone.Muted, "#BCC5DB");
    public static readonly Brush Dark = Chrome(ThemeTone.AccentInk, "#13162A");
    public static readonly Brush Line = Chrome(ThemeTone.Edge, "#3A425F");
    public static SolidColorBrush Chrome(ThemeTone tone, string legacy) => OrbitPalette.Chrome(tone, legacy);
    public static SolidColorBrush Brush(string color) => new((Color)ColorConverter.ConvertFromString(color));
    static Color? buttonTone;
    static double buttonOpacity = 1;

    public static Color? ReadThemeColor(string? hex)
    {
        if (hex is null || hex.Length != 7 || hex[0] != '#') return null;
        if (!int.TryParse(hex.AsSpan(1), System.Globalization.NumberStyles.HexNumber,
            System.Globalization.CultureInfo.InvariantCulture, out int color)) return null;
        return Color.FromRgb((byte)(color >> 16), (byte)(color >> 8), (byte)color);
    }

    public static void SetButtonTheme(string? color, double opacity)
    {
        buttonTone = ReadThemeColor(color);
        buttonOpacity = Math.Clamp(opacity, .35, 1);
    }

    public static Brush ButtonSurface(Brush? fill)
    {
        if (fill is not SolidColorBrush solid) return fill ?? Brushes.Transparent;
        if (ReferenceEquals(solid, OrbitPalette.Accent)) return solid;
        var (role, original) = OrbitPalette.ButtonColor(solid);
        if (original.A == 0) return solid;

        // Preserve the manual button treatment and use the shared control tone in Windows mode.
        Color fallback = original;
        if (Math.Max(original.R, Math.Max(original.G, original.B)) <= 150 && (buttonTone is not null || buttonOpacity != 1))
        {
            var tone = buttonTone ?? original;
            double brightness = Math.Max(1, Math.Max(tone.R, Math.Max(tone.G, tone.B)) / 123d);
            fallback = Color.FromArgb((byte)(original.A * buttonOpacity),
                (byte)(tone.R / brightness), (byte)(tone.G / brightness), (byte)(tone.B / brightness));
        }
        return OrbitPalette.Chrome(role, fallback);
    }

    public static TextBlock Label(string text, double size = 14, Brush? color = null, bool bold = false) => new()
    {
        Text = text, FontSize = size, Foreground = color ?? Text,
        FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, VerticalAlignment = VerticalAlignment.Center
    };
    public static TextBlock Glyph(string glyph, double size = 16, Brush? color = null) =>
        new() { Text = glyph, FontSize = size, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            Foreground = color ?? Text, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };

    public static Border Panel(Brush fill, double radius, Thickness padding = default, Brush? stroke = null) => new()
    {
        Background = fill, CornerRadius = new CornerRadius(radius), Padding = padding,
        BorderBrush = stroke, BorderThickness = stroke is null ? default : new Thickness(1)
    };

    static readonly ControlTemplate ButtonTemplate = (ControlTemplate)XamlReader.Parse("""
        <ControlTemplate TargetType="Button" xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
          <Grid x:Name="Motion" RenderTransformOrigin=".5,.5">
            <Grid.RenderTransform><ScaleTransform ScaleX="1" ScaleY="1"/></Grid.RenderTransform>
            <Border CornerRadius="14" Background="{TemplateBinding Background}"
                    BorderBrush="{TemplateBinding BorderBrush}" BorderThickness="{TemplateBinding BorderThickness}"/>
            <Border x:Name="Hover" CornerRadius="14" Background="{DynamicResource OrbitButtonHover}" Opacity="0" IsHitTestVisible="False"/>
            <Border x:Name="Press" CornerRadius="14" Background="{DynamicResource OrbitButtonPress}" Opacity="0" IsHitTestVisible="False"/>
            <Border x:Name="Focus" CornerRadius="14" BorderBrush="{DynamicResource OrbitButtonFocus}" BorderThickness="1" Opacity="0" IsHitTestVisible="False"/>
            <ContentPresenter Margin="{TemplateBinding Padding}"
                              HorizontalAlignment="{TemplateBinding HorizontalContentAlignment}"
                              VerticalAlignment="{TemplateBinding VerticalContentAlignment}"/>
          </Grid>
          <ControlTemplate.Triggers>
            <Trigger Property="IsMouseOver" Value="True">
              <Trigger.EnterActions><BeginStoryboard><Storyboard>
                <DoubleAnimation Storyboard.TargetName="Hover" Storyboard.TargetProperty="Opacity" To="1" Duration="0:0:0.14"/>
              </Storyboard></BeginStoryboard></Trigger.EnterActions>
              <Trigger.ExitActions><BeginStoryboard><Storyboard>
                <DoubleAnimation Storyboard.TargetName="Hover" Storyboard.TargetProperty="Opacity" To="0" Duration="0:0:0.20"/>
              </Storyboard></BeginStoryboard></Trigger.ExitActions>
            </Trigger>
            <Trigger Property="IsPressed" Value="True">
              <Trigger.EnterActions><BeginStoryboard><Storyboard>
                <DoubleAnimation Storyboard.TargetName="Press" Storyboard.TargetProperty="Opacity" To="1" Duration="0:0:0.07"/>
                <DoubleAnimation Storyboard.TargetName="Motion" Storyboard.TargetProperty="(UIElement.RenderTransform).(ScaleTransform.ScaleX)" To=".972" Duration="0:0:0.09"/>
                <DoubleAnimation Storyboard.TargetName="Motion" Storyboard.TargetProperty="(UIElement.RenderTransform).(ScaleTransform.ScaleY)" To=".972" Duration="0:0:0.09"/>
              </Storyboard></BeginStoryboard></Trigger.EnterActions>
              <Trigger.ExitActions><BeginStoryboard><Storyboard>
                <DoubleAnimation Storyboard.TargetName="Press" Storyboard.TargetProperty="Opacity" To="0" Duration="0:0:0.15"/>
                <DoubleAnimation Storyboard.TargetName="Motion" Storyboard.TargetProperty="(UIElement.RenderTransform).(ScaleTransform.ScaleX)" To="1" Duration="0:0:0.17"/>
                <DoubleAnimation Storyboard.TargetName="Motion" Storyboard.TargetProperty="(UIElement.RenderTransform).(ScaleTransform.ScaleY)" To="1" Duration="0:0:0.17"/>
              </Storyboard></BeginStoryboard></Trigger.ExitActions>
            </Trigger>
            <Trigger Property="IsKeyboardFocused" Value="True"><Setter TargetName="Focus" Property="Opacity" Value=".62"/></Trigger>
            <Trigger Property="IsEnabled" Value="False"><Setter TargetName="Motion" Property="Opacity" Value=".5"/></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
        """);

    public static readonly Style ScrollbarStyle = (Style)XamlReader.Parse("""
        <Style TargetType="ScrollBar" xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
               xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
          <Setter Property="Width" Value="6"/>
          <Setter Property="Template">
            <Setter.Value>
              <ControlTemplate TargetType="ScrollBar">
                <Border Background="{DynamicResource OrbitScrollTrack}" CornerRadius="3">
                  <Track x:Name="PART_Track" IsDirectionReversed="True">
                    <Track.DecreaseRepeatButton>
                      <RepeatButton Command="ScrollBar.PageUpCommand" Opacity="0" Focusable="False"/>
                    </Track.DecreaseRepeatButton>
                    <Track.Thumb>
                      <Thumb MinHeight="20">
                        <Thumb.Template>
                          <ControlTemplate TargetType="Thumb">
                            <Grid Background="Transparent">
                              <Border x:Name="Grip" Width="4" HorizontalAlignment="Center" CornerRadius="2" Margin="0,1"
                                      Opacity="0.5" Background="{DynamicResource OrbitScrollThumb}"/>
                            </Grid>
                            <ControlTemplate.Triggers>
                              <Trigger Property="IsMouseOver" Value="True">
                                <Setter TargetName="Grip" Property="Opacity" Value="0.9"/>
                              </Trigger>
                              <Trigger Property="IsDragging" Value="True">
                                <Setter TargetName="Grip" Property="Opacity" Value="1"/>
                              </Trigger>
                            </ControlTemplate.Triggers>
                          </ControlTemplate>
                        </Thumb.Template>
                      </Thumb>
                    </Track.Thumb>
                    <Track.IncreaseRepeatButton>
                      <RepeatButton Command="ScrollBar.PageDownCommand" Opacity="0" Focusable="False"/>
                    </Track.IncreaseRepeatButton>
                  </Track>
                </Border>
              </ControlTemplate>
            </Setter.Value>
          </Setter>
        </Style>
        """);

    static readonly ControlTemplate TextBoxTemplate = (ControlTemplate)XamlReader.Parse("""
        <ControlTemplate TargetType="TextBox" xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                         xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
          <ScrollViewer x:Name="PART_ContentHost" Focusable="False"
                        VerticalContentAlignment="{TemplateBinding VerticalContentAlignment}"/>
        </ControlTemplate>
        """);

    public static Border Input(out TextBox field, string placeholder, Brush accent, string value = "",
        UIElement? leading = null, UIElement? trailing = null, bool multiline = false)
    {
        var outline = Brush("#627B92BD");
        var surface = Panel(Chrome(ThemeTone.Inset, "#CC11172B"), 15,
            new Thickness(14, multiline ? 10 : 0, 10, multiline ? 10 : 0), outline);
        surface.Height = multiline ? 142 : 49;
        var row = new DockPanel();
        surface.Child = row;
        if (leading is not null) row.Children.Add(leading);
        if (trailing is not null)
        {
            DockPanel.SetDock(trailing, Dock.Right);
            row.Children.Add(trailing);
        }
        var editor = new Grid();
        row.Children.Add(editor);
        var hint = Label(placeholder, 15, Muted);
        hint.IsHitTestVisible = false;
        hint.TextTrimming = TextTrimming.CharacterEllipsis;
        if (multiline) hint.VerticalAlignment = VerticalAlignment.Top;
        editor.Children.Add(hint);
        var box = new TextBox
        {
            Text = value, Foreground = Text, CaretBrush = accent, SelectionBrush = Chrome(ThemeTone.Selected, "#9B5575A2"),
            Template = TextBoxTemplate, Background = Brushes.Transparent, BorderThickness = default,
            FontSize = 15, VerticalContentAlignment = multiline ? VerticalAlignment.Top : VerticalAlignment.Center,
            TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
            AcceptsReturn = multiline,
            VerticalScrollBarVisibility = multiline ? ScrollBarVisibility.Auto : ScrollBarVisibility.Hidden
        };
        System.Windows.Automation.AutomationProperties.SetName(box, placeholder);
        editor.Children.Add(box);
        hint.Visibility = value.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        box.TextChanged += (_, _) => hint.Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var normalEdge = Chrome(ThemeTone.Edge, "#627B92BD");
        var focusEdge = Chrome(ThemeTone.Edge, "#9B97AEDA");
        void FocusColor(Color next)
        {
            if (OrbitPalette.MotionEnabled) outline.BeginAnimation(SolidColorBrush.ColorProperty,
                new ColorAnimation(next, TimeSpan.FromMilliseconds(160)));
            else
            {
                outline.BeginAnimation(SolidColorBrush.ColorProperty, null);
                outline.Color = next;
            }
        }
        box.GotKeyboardFocus += (_, _) => FocusColor(focusEdge.Color);
        box.LostKeyboardFocus += (_, _) => FocusColor(normalEdge.Color);
        void RefreshOutline() => FocusColor(box.IsKeyboardFocused ? focusEdge.Color : normalEdge.Color);
        EventHandler changed = (_, _) => RefreshOutline();
        bool watchingOutline = false;
        box.Loaded += (_, _) =>
        {
            if (watchingOutline) return;
            watchingOutline = true;
            if (!normalEdge.IsFrozen) normalEdge.Changed += changed;
            if (!focusEdge.IsFrozen && !ReferenceEquals(normalEdge, focusEdge)) focusEdge.Changed += changed;
            RefreshOutline();
        };
        box.Unloaded += (_, _) =>
        {
            // A transient panel can be removed before WPF delivers the pending Loaded event.
            if (!watchingOutline) return;
            watchingOutline = false;
            if (!normalEdge.IsFrozen) normalEdge.Changed -= changed;
            if (!focusEdge.IsFrozen && !ReferenceEquals(normalEdge, focusEdge)) focusEdge.Changed -= changed;
        };
        // The text box template is transparent, so the surrounding surface receives clicks in empty space.
        surface.MouseLeftButtonDown += (_, _) => box.Focus();
        field = box;
        return surface;
    }

    public static Button Button(object? content, Action? click, Brush? fill = null, Thickness? padding = null)
    {
        var button = new Button
        {
            Content = content, Template = ButtonTemplate, Foreground = Text, Cursor = System.Windows.Input.Cursors.Hand,
            FocusVisualStyle = null,
            Background = ButtonSurface(fill), BorderThickness = new Thickness(1), BorderBrush = Brushes.Transparent,
            Padding = padding ?? new Thickness(12, 6, 12, 6), VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center
        };
        if (click is not null) button.Click += (_, _) => click();
        return button;
    }

    public static void LaunchFeedback(FrameworkElement element)
    {
        if (!OrbitPalette.MotionEnabled) return;
        var flash = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
        flash.KeyFrames.Add(new LinearDoubleKeyFrame(.62, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(45))));
        flash.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(200)),
            new CubicEase { EasingMode = EasingMode.EaseOut }));
        element.BeginAnimation(UIElement.OpacityProperty, flash);
    }

    public static void InteractiveIcon(FrameworkElement icon, Button owner, double scale, double lift)
    {
        var zoom = new ScaleTransform(1, 1);
        var up = new TranslateTransform();
        var motion = new TransformGroup();
        motion.Children.Add(zoom);
        motion.Children.Add(up);
        icon.RenderTransformOrigin = new Point(.5, .5);
        icon.RenderTransform = motion;
        void Animate(bool over)
        {
            DoubleAnimation To(double value) => new(value, TimeSpan.FromMilliseconds(!OrbitPalette.MotionEnabled ? 1 : over ? 205 : 260))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            over &= OrbitPalette.MotionEnabled;
            zoom.BeginAnimation(ScaleTransform.ScaleXProperty, To(over ? scale : 1));
            zoom.BeginAnimation(ScaleTransform.ScaleYProperty, To(over ? scale : 1));
            up.BeginAnimation(TranslateTransform.YProperty, To(over ? -lift : 0));
        }

        owner.MouseEnter += (_, _) => Animate(true);
        owner.MouseLeave += (_, _) => Animate(false);
    }

    public static FrameworkElement AppIcon(Item app, int size, bool square = false)
    {
        var image = new Image { Width = size, Height = size, Stretch = Stretch.Uniform };
        var layer = new Grid { Width = size, Height = size };
        var plate = PlaceholderIcon(app, size);
        layer.Children.Add(plate);
        layer.Children.Add(image);
        IconLoader.Bind(layer, app, source =>
        {
            image.Source = source;
            plate.Visibility = Visibility.Collapsed;
        }, square: square);
        return layer;
    }

    static FrameworkElement PlaceholderIcon(Item app, int size)
    {

        var colors = new[] { "#9688DF", "#58B5B1", "#C485B5", "#698FCF", "#BE8C66" };
        int index = (int)((uint)StringComparer.OrdinalIgnoreCase.GetHashCode(app.Target) % colors.Length);
        string? symbol = app.Target switch
        {
            "ms-settings:" => "\uE713",
            "calculator:" => "\uE8EF",
            _ when app.Target.StartsWith("steam:") => "\uE7FC",
            _ when app.Target.StartsWith("https:") || app.Target.StartsWith("http:") => "\uE774",
            _ => null
        };
        var tint = Brush(colors[index]).Color;
        var fill = new LinearGradientBrush(tint,
            Color.FromRgb((byte)(tint.R * .57), (byte)(tint.G * .58), (byte)(tint.B * .72)), 120);
        var plate = Panel(fill, size * .26, stroke: Brush("#40FFFFFF"));
        plate.Width = plate.Height = size;
        var mark = symbol is null
            ? Label(app.Name.Length > 0 ? app.Name[..1].ToUpperInvariant() : "?", size * .49, bold: true)
            : Glyph(symbol, size * .48);
        mark.HorizontalAlignment = HorizontalAlignment.Center;
        plate.Child = mark;
        return plate;
    }
}
