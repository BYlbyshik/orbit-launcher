using System;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Threading.Tasks;

namespace Orbit;

sealed partial class GameConsoleWindow
{
    readonly DispatcherTimer boardClockTimer = new(DispatcherPriority.Background);
    string? requestedPicture;

    void ConfigurePhotoAnchors()
    {
        string[] labels = { "Слева вверху", "Сверху", "Справа вверху", "Слева", "По центру",
            "Справа", "Слева внизу", "Снизу", "Справа внизу" };
        for (int i = 0; i < labels.Length; i++)
        {
            int index = i;
            var button = new Button
            {
                Style = (Style)Resources["ConsoleAccentOption"], Padding = new(0), Margin = new(2),
                Content = "↖↑↗←●→↙↓↘"[i].ToString(), ToolTip = labels[i], Tag = i.ToString()
            };
            AutomationProperties.SetName(button, labels[i]);
            button.Click += (_, _) =>
            {
                appearance = appearance with { PhotoAnchor = index };
                AlignBoardPhoto();
            };
            PhotoAnchors.Children.Add(button);
        }
    }

    void AlignBoardPhoto()
    {
        int anchor = appearance.PhotoAnchor;
        PaintSelection(PhotoAnchors, anchor.ToString());
        if (BoardPhoto.Background is not ImageBrush picture) return;
        BoardPhoto.Background = Frozen(new ImageBrush(picture.ImageSource)
        {
            Stretch = Stretch.UniformToFill,
            AlignmentX = (AlignmentX)(anchor % 3), AlignmentY = (AlignmentY)(anchor / 3)
        });
    }

    void AdjustBoardWidth(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!appearanceOpen || syncingAppearance) return;
        appearance = appearance with { ClockWidth = (int)ClockWidthSlider.Value, PhotoWidth = (int)PhotoWidthSlider.Value };
        FitMeterStrip();
    }

    void FitBoardWidgets()
    {
        bool photo = !string.IsNullOrWhiteSpace(appearance.Picture);
        bool tv = appearance.Layout == GameConsoleLayout.Television;
        BoardSizeButton.IsEnabled = !tv;
        BoardSizeButton.Content = tv || appearance.FullWidth ? "Вся ширина" : "По центру";
        BoardClockButton.Content = appearance.ShowClock ? "Скрыть часы" : "Показать часы";
        ClockSizing.Visibility = appearance.ShowClock ? Visibility.Visible : Visibility.Collapsed;
        BoardPhotoButton.Content = photo ? "Заменить картинку" : "Выбрать картинку";
        RemoveBoardPhoto.Visibility = photo ? Visibility.Visible : Visibility.Collapsed;
        BoardClock.Visibility = ClockSizing.Visibility;
        if (requestedPicture != appearance.Picture)
        {
            requestedPicture = appearance.Picture;
            BoardPhoto.Background = null;

            if (photo) LoadBoardPicture(appearance.Picture!);
            else BoardPhotoHint.Text = "";
        }
        BoardPhoto.Visibility = PhotoSizing.Visibility = BoardPhoto.Background != null ? Visibility.Visible : Visibility.Collapsed;
        RefreshBoardClock();
    }

    void RefreshBoardClock()
    {
        boardClockTimer.Stop();
        if (closed || BoardClock.Visibility != Visibility.Visible) return;
        var now = DateTime.Now;
        BoardTime.Text = now.ToString("HH:mm");
        BoardDate.Text = now.ToString("ddd, d MMMM", CultureInfo.GetCultureInfo("ru-RU"));
        if (!consoleActive || metersHidden && !(appearanceOpen && widgetsTab)) return;
        boardClockTimer.Interval = TimeSpan.FromMilliseconds(60050 - now.Second * 1000 - now.Millisecond);
        boardClockTimer.Start();
    }

    void ToggleBoardSize(object sender, RoutedEventArgs e)
    {
        appearance = appearance with { FullWidth = !appearance.FullWidth };
        FitLayout();
    }

    void ToggleBoardClock(object sender, RoutedEventArgs e)
    {
        appearance = appearance with { ShowClock = !appearance.ShowClock };
        FitLayout();
    }

    void ChooseBoardPhoto(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Фото на игровой панели", Filter = "Изображения|*.png;*.jpg;*.jpeg;*.bmp",
            CheckFileExists = true, Multiselect = false
        };
        if (dialog.ShowDialog(this) != true) return;
        requestedPicture = null;
        appearance = appearance with { Picture = dialog.FileName };
        FitLayout();
    }

    void ClearBoardPhoto(object sender, RoutedEventArgs e)
    {
        appearance = appearance with { Picture = null };
        FitLayout();
    }

    async void LoadBoardPicture(string path)
    {
        BoardPhotoHint.Text = "Загружаем изображение…";
        try
        {
            var image = await Task.Run(() =>
            {
                if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
                    throw new InvalidDataException();
                using var stream = File.OpenRead(path);
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.DecodePixelWidth = 544;
                bitmap.StreamSource = stream;
                bitmap.EndInit();
                bitmap.Freeze();
                return bitmap;
            });
            if (closed || path != requestedPicture) return;
            BoardPhoto.Background = new ImageBrush(image);
            AlignBoardPhoto();
            BoardPhotoHint.Text = Path.GetFileName(path);
            FitLayout();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or
            InvalidOperationException or ArgumentException or FormatException or System.Runtime.InteropServices.COMException)
        {
            if (!closed && path == requestedPicture)
                BoardPhotoHint.Text = "Не удалось открыть картинку. Выберите локальный PNG или JPEG.";
        }
    }

    // Stagger the real controls, with no captured desktop, blocking splash or perpetual rendering.
    void AnimateConsoleEntry(bool quick)
    {
        if (!ConsoleMotion) return;
        void Enter(FrameworkElement element, double x, double y, int delay, int length)
        {
            var shift = new TranslateTransform();
            element.RenderTransform = shift;
            DoubleAnimationUsingKeyFrames Motion(double from, double to)
            {
                var animation = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
                animation.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.Zero)));
                if (delay > 0) animation.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(delay))));
                animation.KeyFrames.Add(new EasingDoubleKeyFrame(to, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(delay + length)),
                    new CubicEase { EasingMode = EasingMode.EaseOut }));
                return animation;
            }
            shift.BeginAnimation(TranslateTransform.XProperty, Motion(x, 0));
            shift.BeginAnimation(TranslateTransform.YProperty, Motion(y, 0));
            element.BeginAnimation(OpacityProperty, Motion(.04, 1));
        }
        if (quick)
        {
            Enter(QuickHeader, 0, -16, 0, 245);
            Enter(QuickStage, 0, 24, 45, 295);
            Enter(QuickFilters, 0, -8, 0, 275);
        }
        else
        {
            Enter(ConsoleHeader, 0, -18, 0, 265);
            Enter(HeroCard, -30, 0, 0, 325);
            Enter(LibraryCard, 30, 0, 40, 275);
            Enter(MusicBar, 0, 22, 65, 280);
            Enter(ConsoleFooter, 0, 26, 85, 290);
        }
        var zoom = new ScaleTransform();
        SceneLayer.RenderTransformOrigin = new Point(.5, .5);
        SceneLayer.RenderTransform = zoom;
        zoom.BeginAnimation(ScaleTransform.ScaleXProperty, Fade(1.05, 1, 485));
        zoom.BeginAnimation(ScaleTransform.ScaleYProperty, Fade(1.05, 1, 485));
    }
}
