using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    static bool PictureCaptionVisible(MenuWidget widget) =>
        widget.PictureCaption ?? !string.IsNullOrWhiteSpace(widget.Title);

    Border BuildPictureCard(Border card, MenuWidget widget, Button options, List<MenuWidget> widgets, bool onDesktop)
    {
        card.Padding = default;
        card.BorderThickness = default;
        var layer = new Grid();
        card.Child = layer;
        var picture = new PictureViewport(false, 17)
        {
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch
        };
        layer.Children.Add(picture);
        picture.IsHitTestVisible = true;
        picture.Cursor = Cursors.Hand;
        picture.ToolTip = "Дважды нажмите, чтобы открыть изображение";
        picture.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount != 2) return;
            e.Handled = true;
            OpenWidgetPicture(widget);
        };
        picture.SetFrame(widget.PictureFill, widget.PictureZoom, widget.PictureX, widget.PictureY);
        var pending = Label("Изображение", 12, Muted);
        pending.HorizontalAlignment = HorizontalAlignment.Center;
        layer.Children.Add(pending);
        BindPicture(picture, widget, () => pending.Visibility = Visibility.Collapsed);

        if (PictureCaptionVisible(widget))
        {
            var badge = Panel(Chrome(ThemeTone.Popup, "#D21A2234"), 9, new Thickness(9, 5, 9, 5));
            badge.Margin = new Thickness(9);
            badge.HorizontalAlignment = HorizontalAlignment.Left;
            badge.VerticalAlignment = VerticalAlignment.Bottom;
            badge.IsHitTestVisible = false;
            var caption = Label(DisplayWidgetTitle(widget), 12, Text, true);
            caption.TextTrimming = TextTrimming.CharacterEllipsis;
            badge.Child = caption;
            layer.Children.Add(badge);
        }

        var toolbar = new DockPanel
        {
            Height = 31, Margin = new Thickness(6), VerticalAlignment = VerticalAlignment.Top,
            Background = Brushes.Transparent
        };
        layer.Children.Add(toolbar);
        options.Background = Chrome(ThemeTone.Popup, "#D21A2234");
        options.Width = 32;
        DockPanel.SetDock(options, Dock.Right);
        toolbar.Children.Add(options);
        if (!onDesktop)
        {
            var grip = Panel(Brush("#B5F1F4FF"), 2);
            grip.Width = 22;
            grip.Height = 3;
            grip.HorizontalAlignment = HorizontalAlignment.Center;
            grip.VerticalAlignment = VerticalAlignment.Center;
            grip.IsHitTestVisible = false;
            grip.Opacity = 0;
            toolbar.Children.Add(grip);
            toolbar.MouseEnter += (_, _) => grip.Opacity = 1;
            toolbar.MouseLeave += (_, _) => grip.Opacity = 0;
            toolbar.Cursor = Cursors.SizeAll;
            toolbar.ToolTip = "Перетащите за верх карточки";
            EnableWidgetDrag(toolbar, options, widgets, widget);
        }
        return card;
    }

    void OpenWidgetPicture(MenuWidget widget)
    {
        if (File.Exists(widget.Content)) Launch(new Item("Изображение", widget.Content));
        else Report("Изображение не найдено.");
    }

    static void BindPicture(PictureViewport viewport, MenuWidget widget, Action? ready = null) =>
        IconLoader.Bind(viewport, new Item("Картинка", widget.Content, widget.Content), value =>
        {
            viewport.Source = value;
            ready?.Invoke();
        }, size: 1200);

    bool EditPictureFrame(MenuWidget widget, double width, double height)
    {
        var (dialog, body) = CreateEditor("Кадрирование картинки", 530);
        if (!double.IsFinite(width) || !double.IsFinite(height) || width < 1 || height < 1)
        {
            width = 300;
            height = 180;
        }
        double factor = Math.Min(460 / width, 285 / height);
        var picture = new PictureViewport(true, 12)
        {
            Width = width * factor, Height = height * factor, HorizontalAlignment = HorizontalAlignment.Center
        };
        picture.SetFrame(widget.PictureFill, widget.PictureZoom, widget.PictureX, widget.PictureY);
        var backdrop = Panel(Chrome(ThemeTone.Inset, "#101727"), 13);
        backdrop.Child = picture;
        body.Children.Add(backdrop);
        BindPicture(picture, widget);

        var hint = Label("Перетащите изображение или используйте стрелки для смещения.", 12, Muted);
        hint.TextWrapping = TextWrapping.Wrap;
        hint.Margin = new Thickness(0, 9, 0, 0);
        body.Children.Add(hint);

        var size = new DockPanel { Margin = new Thickness(0, 13, 0, 0) };
        var zoom = new Slider
        {
            Minimum = 1, Maximum = 3, TickFrequency = .01, SmallChange = .05, LargeChange = .25,
            IsMoveToPointEnabled = true, Value = picture.Zoom, IsEnabled = picture.Fill,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(9, 0, 9, 0)
        };
        System.Windows.Automation.AutomationProperties.SetName(zoom, "Масштаб картинки");
        var amount = Label($"{zoom.Value:P0}", 12, Accent, true);
        amount.Width = 43;
        var mode = Button(Label(picture.Fill ? "Заполнение" : "Вписано", 12, Text, true), null, Brush("#51495678"));
        mode.ToolTip = "Переключить между заполнением и вписыванием";
        mode.Click += (_, _) =>
        {
            picture.SetFrame(!picture.Fill, zoom.Value, picture.X, picture.Y);
            mode.Content = Label(picture.Fill ? "Заполнение" : "Вписано", 12, Text, true);
            zoom.IsEnabled = picture.Fill;
        };
        size.Children.Add(mode);
        DockPanel.SetDock(amount, Dock.Right);
        size.Children.Add(amount);
        size.Children.Add(zoom);
        body.Children.Add(size);
        zoom.ValueChanged += (_, _) =>
        {
            picture.SetFrame(picture.Fill, zoom.Value, picture.X, picture.Y);
            amount.Text = $"{zoom.Value:P0}";
        };

        var actions = new DockPanel { Margin = new Thickness(0, 13, 0, 0) };
        var reset = Button(Label("По центру", 12, Muted), () =>
        {
            zoom.Value = 1;
            picture.SetFrame(picture.Fill, 1, .5, .5);
        });
        DockPanel.SetDock(reset, Dock.Left);
        actions.Children.Add(reset);
        var right = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = Button(Label("Отмена", 13, Muted), () => dialog.DialogResult = false);
        cancel.IsCancel = true;
        var save = Button(Label("Сохранить кадр", 13, Dark, true), () => dialog.DialogResult = true, Accent);
        save.IsDefault = true;
        right.Children.Add(cancel);
        right.Children.Add(save);
        actions.Children.Add(right);
        body.Children.Add(actions);
        if (!ShowEditor(dialog, picture)) return false;
        widget.PictureFill = picture.Fill;
        widget.PictureZoom = picture.Zoom;
        widget.PictureX = picture.X;
        widget.PictureY = picture.Y;
        return true;
    }
}

sealed class PictureViewport : FrameworkElement
{
    readonly double radius;
    ImageSource? source;
    Point dragPoint;
    double initialX, initialY;
    public bool Fill { get; private set; }
    public double Zoom { get; private set; } = 1;
    public double X { get; private set; } = .5;
    public double Y { get; private set; } = .5;

    public ImageSource? Source
    {
        get => source;
        set { source = value; InvalidateVisual(); }
    }

    public PictureViewport(bool editable, double radius)
    {
        this.radius = radius;
        Focusable = editable;
        IsHitTestVisible = editable;
        if (editable) Cursor = Cursors.SizeAll;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
        System.Windows.Automation.AutomationProperties.SetName(this, "Положение картинки");
    }

    public void SetFrame(bool fill, double zoom, double x, double y)
    {
        Fill = fill;
        Zoom = double.IsFinite(zoom) ? Math.Clamp(zoom, 1, 3) : 1;
        X = double.IsFinite(x) ? Math.Clamp(x, 0, 1) : .5;
        Y = double.IsFinite(y) ? Math.Clamp(y, 0, 1) : .5;
        InvalidateVisual();
    }

    internal Rect ImageBounds(Size view)
    {
        if (source is null || source.Width <= 0 || source.Height <= 0 || view.Width <= 0 || view.Height <= 0)
            return Rect.Empty;
        double horizontal = view.Width / source.Width, vertical = view.Height / source.Height;
        double scale = Fill ? Math.Max(horizontal, vertical) * Zoom : Math.Min(horizontal, vertical);
        double width = source.Width * scale, height = source.Height * scale;
        double left = width > view.Width ? (view.Width - width) * X : (view.Width - width) / 2;
        double top = height > view.Height ? (view.Height - height) * Y : (view.Height - height) / 2;
        return new Rect(left, top, width, height);
    }

    protected override void OnRender(DrawingContext dc)
    {
        var view = new Rect(RenderSize);
        dc.DrawRectangle(Brushes.Transparent, null, view);
        var image = ImageBounds(RenderSize);
        if (source is null || image.IsEmpty) return;
        dc.PushClip(new RectangleGeometry(view, radius, radius));
        dc.DrawImage(source, image);
        dc.Pop();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (!Fill || source is null) return;
        Focus();
        dragPoint = e.GetPosition(this);
        initialX = X;
        initialY = Y;
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!IsMouseCaptured || e.LeftButton != MouseButtonState.Pressed) return;
        var image = ImageBounds(RenderSize);
        if (image.IsEmpty) return;
        Vector delta = e.GetPosition(this) - dragPoint;
        double overflowX = image.Width - ActualWidth, overflowY = image.Height - ActualHeight;
        SetFrame(Fill, Zoom, overflowX > .1 ? initialX - delta.X / overflowX : initialX,
            overflowY > .1 ? initialY - delta.Y / overflowY : initialY);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (!IsMouseCaptured) return;
        ReleaseMouseCapture();
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (!Fill) return;
        double step = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? .1 : .025;
        switch (e.Key)
        {
            case Key.Left: SetFrame(Fill, Zoom, X + step, Y); break;
            case Key.Right: SetFrame(Fill, Zoom, X - step, Y); break;
            case Key.Up: SetFrame(Fill, Zoom, X, Y + step); break;
            case Key.Down: SetFrame(Fill, Zoom, X, Y - step); break;
            default: return;
        }
        e.Handled = true;
    }
}
