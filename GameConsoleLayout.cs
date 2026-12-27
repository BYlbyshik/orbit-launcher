using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace Orbit;

sealed partial class GameConsoleWindow
{
    bool televisionShelf;
    double consoleTextScale;
    int televisionTileWidth;
    int televisionTileHeight;

    void FitLayout()
    {
        double width = ActualWidth > 0 ? ActualWidth : Width;
        double height = ActualHeight > 0 ? ActualHeight : Height;
        bool tv = appearance.Layout == GameConsoleLayout.Television;
        bool shortScreen = height < 650;
        double inset = appearance.SafeArea > 0 ? appearance.SafeArea / 100d : tv ? .024 : 0;
        bool customInset = appearance.SafeArea > 0;
        double side = customInset ? width * inset : Math.Max(width < 1080 ? 18 : 36, width * Math.Max(.022, inset));
        double top = customInset ? height * inset : Math.Max(width < 1080 ? 14 : 24, height * Math.Max(.032, inset));
        double bottom = customInset ? height * inset : Math.Max(width < 1080 ? 12 : 22, height * Math.Max(.027, inset));
        // Keep mouse travel independent of monitor width. TV mode retains its full-size shelf.
        if (!tv && !appearance.FullWidth)
        {
            double density = Math.Sqrt(appearance.Scale / 100d);
            double frameWidth = Math.Clamp(height * 1.65, 1280, 1560 * density);
            side = Math.Max(side, (width - frameWidth) * .5);
            double vertical = (height - 960 * density) * .5;
            top = Math.Max(top, vertical);
            bottom = Math.Max(bottom, vertical);
        }
        ConsoleShell.Margin = new Thickness(side, top, side, bottom);
        PhoneLayer.Margin = ConsoleShell.Margin;
        WindowLayer.Margin = ConsoleShell.Margin;
        WindowsCaption.Visibility = width - 2 * side < 1180 ? Visibility.Collapsed : Visibility.Visible;
        QuickCaption.Visibility = width - 2 * side < 1270 ? Visibility.Collapsed : Visibility.Visible;
        ExitCaption.Visibility = width - 2 * side < 1060 ? Visibility.Collapsed : Visibility.Visible;
        FitQuick();
        PhoneCaption.Visibility = width - 2 * side < 1030 ? Visibility.Collapsed : Visibility.Visible;
        PhoneDetail.Visibility = width - 2 * side < 720 ? Visibility.Collapsed : Visibility.Visible;
        PhoneBadge.Visibility = width - 2 * side < 590 ? Visibility.Collapsed : Visibility.Visible;

        bool appearanceOnly = appearanceOpen && (width < 1080 || height < 640 && width < 1320);
        bool sidePanel = appearanceOpen || meterEditorOpen || chatPanelOpen || queueOpen || runEditorOpen;
        bool editorOnly = appearanceOnly || meterEditorOpen && width < 740 || queueOpen && width < 860 ||
            (chatPanelOpen || runEditorOpen) && (width < 860 || height < 645 && width < 1200);
        bool shelf = tv && width - 2 * side >= 640 && height - top - bottom >= 502 && !sidePanel && !editorOnly;
        bool stacked = !editorOnly && (shelf || width < 860 && height >= 660);
        double interior = Math.Max(0, width - 2 * side);
        double autoScale = Math.Clamp(Math.Min(interior / 1860, (height - top - bottom) / 943), 1, 1.27);
        double scale = Math.Round(Math.Min(appearance.Scale / 100d * (tv ? 1.13 : autoScale), shortScreen ? 1.22 : 1.58), 2);
        ExitHint.MaxWidth = interior * .62;
        FitConsoleSizes(scale, shelf, height);
        FitBoardWidgets();
        bool compactHeader = shelf && height < 780 || height < 620;
        HeaderActions.MaxWidth = interior * (interior < 860 ? .74 : .66);
        OrbitBrand.Visibility = compactHeader || interior < 740 ? Visibility.Collapsed : Visibility.Visible;
        ConsoleTitle.Text = interior < 930 || compactHeader ? "Игры" : "Игровой режим";
        ConsoleTitle.FontSize = Math.Min(28 * scale, Math.Clamp(interior * .032, 22, 46));
        ConsoleEmblem.Width = ConsoleEmblem.Height = compactHeader || interior < 740 ? 38 : 54 * scale;
        ConsoleHeader.Margin = new Thickness(0, 0, 0, compactHeader ? 9 : height > 900 ? 23 : 15);
        bool compactLibrary = !shelf && (shortScreen || stacked && height < 910);
        LibraryLabel.Visibility = compactLibrary || shelf && interior < 1060 ? Visibility.Collapsed : Visibility.Visible;
        LibraryCard.Padding = new Thickness(shelf && height < 680 ? 9 : interior < 1240 ? 12 : Math.Round(18 * scale));
        bool slimQueue = height - top - bottom < 750;
        bool shortQueue = height - top - bottom < 590;
        Resources["ConsoleQueueArtist"] = slimQueue ? Visibility.Collapsed : Visibility.Visible;
        double itemInset = shortQueue ? 2 : slimQueue ? 3 : 5;
        Resources["ConsoleQueuePadding"] = new Thickness(9, itemInset, 9, itemInset);
        QueueCard.Padding = new Thickness(shortQueue ? 10 : slimQueue ? 11 : 15);
        QueueHeader.Margin = new Thickness(0, 0, 0, shortQueue ? 7 : 12);
        QueueNow.Margin = shortQueue ? new Thickness(0, 3, 0, 5) : new Thickness(0, 6, 0, 9);
        QueueNow.Padding = new Thickness(slimQueue ? 9 : 13);
        SpectrumHost.Margin = new Thickness(0, 0, 0, shortQueue ? 5 : 10);
        SpectrumHost.Height = slimQueue ? 30 : 42;
        QueueCover.Width = QueueCover.Height = slimQueue ? 52 : 64;
        AppearanceCard.Width = appearanceOnly ? interior : Math.Min(interior, Math.Clamp(interior * .43, 416, 575));
        HeroCard.Visibility = editorOnly ? Visibility.Collapsed : Visibility.Visible;
        if (appearanceOpen) LibraryCard.Visibility = Visibility.Collapsed;

        double heroWeight = appearance.Layout == GameConsoleLayout.Library ? 1 :
            !appearance.FullWidth && !tv ? interior >= 1110 ? 1.48 : 1.32 : 2;
        double libraryWeight = appearance.Layout == GameConsoleLayout.Library ? 1.42 : 1;
        HeroColumn.Width = new GridLength(editorOnly ? 0 : stacked ? 1 : heroWeight, GridUnitType.Star);
        LibraryColumn.Width = appearanceOpen && !appearanceOnly ? new GridLength(AppearanceCard.Width) :
            sidePanel && !stacked && !editorOnly && width < 1310
            ? new GridLength(402) : new GridLength(stacked ? 0 : libraryWeight, GridUnitType.Star);
        HeroRow.Height = new GridLength(stacked && !shelf ? .87 : 1, GridUnitType.Star);
        LibraryRow.Height = shelf ? GridLength.Auto : new GridLength(stacked ? 1 : 0, GridUnitType.Star);
        foreach (var panel in new FrameworkElement[] { LibraryCard, QueueCard, MeterEditor, ChatCard, RunProfileCard })
        {
            Grid.SetRow(panel, stacked ? 1 : 0);
            Grid.SetColumn(panel, stacked ? 0 : 1);
        }
        HeroCard.Margin = stacked ? new Thickness(0, 0, 0, 12) : new Thickness(0, 0, interior > 1750 ? 24 : 16, 0);
        FitConsoleLibrary(shelf, compactLibrary);
        FitLibraryArtwork();
        FitHero();
        FitCompactPanels(height);
        FitMeterStrip();
        UpdateLaunchButtons();
    }

    void FitHero()
    {
        double width = HeroCard.ActualWidth, height = HeroCard.ActualHeight;
        if (width <= 0 || height <= 0) return;
        double scale = consoleTextScale;
        bool inline = width >= 585 && height < 205 * scale;
        bool shortCard = height < 245 * scale;
        bool showIcon = HeroIcon.Source is not null && height >= 350 * scale;
        HeroIcon.Visibility = showIcon ? Visibility.Visible : Visibility.Collapsed;
        double gutter = Math.Round(Math.Clamp(Math.Min(width * .048, height * .083), 23, 76));
        HeroContent.Margin = inline ? new Thickness(21, 8, 21, 8) :
            shortCard ? new Thickness(18, 12, 18, 16) : new Thickness(gutter, 18, gutter, gutter);
        HeroContent.VerticalAlignment = inline ? VerticalAlignment.Center : VerticalAlignment.Bottom;
        Grid.SetColumnSpan(HeroCaption, inline ? 1 : 2);
        Grid.SetRow(HeroActionBox, inline ? 0 : 1);
        Grid.SetColumn(HeroActionBox, inline ? 1 : 0);
        HeroActionBox.Margin = inline ? new Thickness(16, 0, 0, 0) : new Thickness(0, shortCard ? 9 : Math.Min(28 * scale, height * .049), 0, 0);
        HeroNavigator.Visibility = !inline && width >= 735 * Math.Sqrt(scale) && height >= 270 &&
            Library.Items.Count > 1 && LibraryCard.Visibility == Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
        HeroActionBox.MaxWidth = inline ? width * .54 : double.PositiveInfinity;
        HeroActionBox.MaxHeight = Math.Max(30, height - 19);
        HeroMeta.Visibility = Library.SelectedIndex >= 0 && height >= (inline ? 90 : 190 * scale)
            ? Visibility.Visible : Visibility.Collapsed;
        HeroDetail.Visibility = height >= (inline ? 125 : 218) * scale && width >= (inline ? 785 : 480)
            ? Visibility.Visible : Visibility.Collapsed;
        bool wrap = !inline && height >= (showIcon ? 395 : 320) * scale;
        double frame = Math.Max(0, ActualWidth - ConsoleShell.Margin.Left - ConsoleShell.Margin.Right);
        bool focused = !televisionShelf && !appearance.FullWidth;
        HeroActionBox.HorizontalAlignment = HorizontalAlignment.Left;
        double text = Math.Clamp(Math.Min(Math.Min(frame * (televisionShelf ? .035 : .044), width * .086) * scale,
            height * (inline ? .29 : .186)), 22, focused ? 66 : 100);
        HeroTitle.FontSize = text;
        HeroTitle.TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap;
        HeroTitle.MaxHeight = Math.Ceiling(text * (wrap ? 2.67 : 1.4));
    }

    void FitConsoleSizes(double scale, bool shelf, double height)
    {
        if (consoleTextScale != scale)
        {
            consoleTextScale = scale;
            foreach (var (key, size) in new[]
            {
                ("ButtonText", 15d), ("HeaderSize", 30d), ("SectionSize", 23d), ("EntryNameSize", 18d),
                ("EntryDetailSize", 12.5), ("PlayTextSize", 19d), ("PlayHeight", 55d), ("LibraryRowHeight", 66d),
                ("PlayWidth", 167d), ("SourceSize", 12d), ("ThumbWidth", 95d), ("ThumbHeight", 52d), ("ThumbAction", 36d),
                ("MeterHeight", 79d), ("MeterTitleSize", 12d), ("MeterValueSize", 16d), ("ChartHeight", 22d),
                ("DialSize", 48d), ("DialValueSize", 23d)
            }) Resources["Console" + key] = Math.Round(size * scale, 1);
        }
        if (!shelf) return;
        int tileHeight = (int)Math.Clamp(height * .145, 94, 140);
        Resources["ConsoleTileTextSize"] = Math.Round(Math.Min(18 * scale, tileHeight * .185), 1);
        Resources["ConsoleTileDetail"] = tileHeight >= 100 * scale ? Visibility.Visible : Visibility.Collapsed;
        int tileWidth = (int)Math.Clamp(tileHeight * 1.62 * Math.Sqrt(scale), 148, 260);
        if (televisionTileWidth != tileWidth)
        {
            televisionTileWidth = tileWidth;
            Resources["ConsoleTileWidth"] = (double)tileWidth;
        }
        if (televisionTileHeight != tileHeight)
        {
            televisionTileHeight = tileHeight;
            Resources["ConsoleTileHeight"] = (double)tileHeight;
            Resources["ConsoleShelfHeight"] = (double)tileHeight + 8;
        }
    }

    void FitConsoleLibrary(bool shelf, bool compact)
    {
        // On handhelds and small windows keep the refresh control on the search
        // line, leaving space for the actual games even at larger text scales.
        LibrarySearchColumn.Width = compact ? GridLength.Auto : new GridLength(shelf ? .79 : 0, GridUnitType.Star);
        Grid.SetRow(LibraryHeading, compact ? 2 : 0);
        Grid.SetColumn(LibraryHeading, compact ? 2 : 0);
        Grid.SetColumnSpan(LibraryHeading, compact || shelf ? 1 : 3);
        Grid.SetColumnSpan(LibrarySearchSurface, compact ? 2 : shelf ? 1 : 3);
        LibraryHeading.Margin = compact ? new Thickness(6, 0, 0, 0) :
            shelf ? new Thickness(0, 0, 11, 0) : new Thickness(0, 0, 0, 11);
        SearchHint.Text = compact ? "Поиск" : "Поиск по библиотеке";
        if (shelf == televisionShelf && Library.ItemsPanel is not null) return;
        televisionShelf = shelf;
        Library.ItemsPanel = (ItemsPanelTemplate)Resources[shelf ? "ConsoleHorizontalShelf" : "ConsoleVerticalList"];
        Library.ItemContainerStyle = (Style)Resources[shelf ? "ConsoleShelfRow" : "ConsoleLibraryRow"];
        Library.ItemTemplate = (DataTemplate)Resources[shelf ? "ConsoleWideCover" : "ConsoleListCover"];
        Library.Margin = shelf ? new Thickness(0) : new Thickness(0, 0, -9, 0);
        ScrollViewer.SetHorizontalScrollBarVisibility(Library, shelf ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(Library, shelf ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto);
        if (shelf)
        {
            Library.SetResourceReference(MinHeightProperty, "ConsoleShelfHeight");
            Library.SetResourceReference(MaxHeightProperty, "ConsoleShelfHeight");
        }
        else
        {
            Library.ClearValue(MinHeightProperty);
            Library.ClearValue(MaxHeightProperty);
        }
        LibraryHeadingColumn.Width = shelf ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        LibraryTabsColumn.Width = new GridLength(shelf ? 1 : 0, GridUnitType.Star);
        Grid.SetRow(LibraryCategoryBar, shelf ? 0 : 1);
        Grid.SetColumn(LibraryCategoryBar, shelf ? 1 : 0);
        Grid.SetRow(LibrarySearchSurface, shelf ? 0 : 2);
        Grid.SetColumn(LibrarySearchSurface, shelf ? 2 : 0);
        Grid.SetColumnSpan(LibraryCategoryBar, shelf ? 1 : 3);
        LibraryCategoryBar.Margin = shelf ? new Thickness(0, 0, 8, 0) : new Thickness(0, 0, 0, 9);
        if (Library.SelectedItem is { } selected)
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (!closed && ReferenceEquals(Library.SelectedItem, selected)) Library.ScrollIntoView(selected);
            });
    }

    void ScrollTelevisionLibrary(object sender, MouseWheelEventArgs e)
    {
        if (!televisionShelf || e.Delta == 0 || !ShiftTelevisionSelection(e.Delta > 0 ? -1 : 1)) return;
        e.Handled = true;
    }

    bool ShiftTelevisionSelection(int offset)
    {
        if (Library.Items.Count == 0) return false;
        int next = Math.Clamp(Library.SelectedIndex + offset, 0, Library.Items.Count - 1);
        Library.SelectedIndex = next;
        if (Library.SelectedItem is { } selected) Library.ScrollIntoView(selected);
        return true;
    }
}
