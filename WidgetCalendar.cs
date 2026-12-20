using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using static Orbit.Visuals;

namespace Orbit;

static class WidgetCalendar
{
    static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("ru-RU");

    internal static Button Attach(FrameworkElement content, Brush accent)
    {
        Popup? popup = null;
        var anchor = Button(content, () =>
        {
            if (popup?.IsOpen == true) { popup.IsOpen = false; return; }
            if (popup is not null) popup.IsOpen = true;
        }, padding: new Thickness(0));
        anchor.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        anchor.ToolTip = "Открыть календарь";
        System.Windows.Automation.AutomationProperties.SetName(anchor, "Открыть календарь");
        var day = Label("", 13, Muted);
        day.Margin = new Thickness(2, 8, 0, 0);
        var monthLabel = Label("", 15, Text, true);
        var monthGrid = new UniformGrid { Columns = 7, Rows = 6, Width = 252 };
        var body = new StackPanel();
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var date = DateTime.Today;
        var month = new DateTime(date.Year, date.Month, 1);
        var previous = Button(Label("‹", 17), () => SetMonth(-1), padding: new Thickness(8, 3, 10, 3));
        var next = Button(Label("›", 17), () => SetMonth(1), padding: new Thickness(10, 3, 8, 3));
        System.Windows.Automation.AutomationProperties.SetName(previous, "Предыдущий месяц");
        System.Windows.Automation.AutomationProperties.SetName(next, "Следующий месяц");
        DockPanel.SetDock(previous, Dock.Left);
        DockPanel.SetDock(next, Dock.Right);
        header.Children.Add(previous);
        header.Children.Add(next);
        monthLabel.TextAlignment = TextAlignment.Center;
        header.Children.Add(monthLabel);
        body.Children.Add(header);

        var weekdays = new UniformGrid { Columns = 7, Rows = 1, Width = 252 };
        foreach (var value in new[] { "Пн", "Вт", "Ср", "Чт", "Пт", "Сб", "Вс" })
        {
            var label = Label(value, 11, Muted);
            label.HorizontalAlignment = HorizontalAlignment.Center;
            weekdays.Children.Add(label);
        }
        body.Children.Add(weekdays);
        body.Children.Add(monthGrid);
        body.Children.Add(day);
        var surface = Panel(Chrome(ThemeTone.Popup, "#F51B233B"), 14, new Thickness(12), Line);
        surface.Child = body;
        popup = new Popup { PlacementTarget = anchor, Placement = PlacementMode.Top, StaysOpen = false,
            AllowsTransparency = true, VerticalOffset = -5, Child = surface };
        popup.Opened += (_, _) =>
        {
            date = DateTime.Today;
            month = new DateTime(date.Year, date.Month, 1);
            Draw();
            previous.Focus();
        };
        surface.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != System.Windows.Input.Key.Escape) return;
            popup.IsOpen = false;
            anchor.Focus();
            e.Handled = true;
        };
        anchor.Unloaded += (_, _) => popup.IsOpen = false;
        return anchor;

        void SetMonth(int offset)
        {
            if ((offset < 0 && month.Year == 1 && month.Month == 1) ||
                (offset > 0 && month.Year == 9999 && month.Month == 12)) return;
            month = month.AddMonths(offset);
            Draw();
        }

        void Draw(bool focusSelection = false)
        {
            monthLabel.Text = Culture.TextInfo.ToTitleCase(month.ToString("MMMM yyyy", Culture));
            day.Text = date.ToString("dddd, d MMMM yyyy", Culture);
            monthGrid.Children.Clear();
            int first = ((int)month.DayOfWeek + 6) % 7;
            for (int i = 0; i < first; i++) monthGrid.Children.Add(new Border());
            for (int i = 0; i < DateTime.DaysInMonth(month.Year, month.Month); i++)
            {
                DateTime chosen = month.AddDays(i);
                bool selected = chosen == date, today = chosen == DateTime.Today;
                var cell = Button(Label(chosen.Day.ToString(Culture), 12, selected ? Dark : today ? accent : Text, true),
                    () => { date = chosen; Draw(focusSelection: true); }, selected ? accent : Brushes.Transparent, new Thickness(3));
                cell.Height = 27;
                cell.ToolTip = chosen.ToString("D", Culture);
                System.Windows.Automation.AutomationProperties.SetName(cell, (string)cell.ToolTip);
                monthGrid.Children.Add(cell);
                if (selected && focusSelection) cell.Focus();
            }
        }
    }
}
