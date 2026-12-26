using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Orbit;

sealed partial class GameConsoleWindow
{
    // This is a face for a single bar sample. History and background polling
    // are still reserved for charts. No separate animation or sampling timer.
    sealed class MeterDial : Control
    {
        readonly Geometry glyph;
        double? level;
        internal double? Level => level;

        internal MeterDial(WidgetMetric metric)
        {
            Focusable = false;
            IsHitTestVisible = false;
            Visibility = Visibility.Collapsed;
            VerticalAlignment = VerticalAlignment.Center;
            Margin = new Thickness(6, 0, 3, 0);
            SetResourceReference(WidthProperty, "ConsoleDialSize");
            SetResourceReference(HeightProperty, "ConsoleDialSize");
            SetResourceReference(ForegroundProperty, "ConsoleAccent");
            SetResourceReference(BorderBrushProperty, "ConsoleText");
            glyph = Geometry.Parse(metric switch
            {
                WidgetMetric.Cpu => "M5,5 H19 V19 H5Z M9,9 H15 V15 H9Z M9,2 V5 M15,2 V5 M9,19 V22 M15,19 V22 M2,9 H5 M2,15 H5 M19,9 H22 M19,15 H22",
                WidgetMetric.Gpu => "M2,6 H22 V17 H2Z M6,17 V20 H15 V17 M8,9 A2.5,2.5 0 1 1 7.99,9 M15,10 H18 M15,13 H18",
                WidgetMetric.Memory or WidgetMetric.FreeMemory => "M2,6 H22 V17 H2Z M6,10 V13 M10,10 V13 M14,10 V13 M18,10 V13 M6,17 V20 M10,17 V20 M14,17 V20 M18,17 V20",
                WidgetMetric.Download => "M12,3 V16 M6,10 L12,16 L18,10 M4,17 V21 H20 V17",
                WidgetMetric.Upload => "M12,16 V3 M6,9 L12,3 L18,9 M4,17 V21 H20 V17",
                _ => "M3,13 L6,5 H18 L21,13 V19 H3Z M3,13 H21 M16,16 H18"
            });
            glyph.Freeze();
        }

        internal void ShowLevel(double? next, GameMotion motion, bool animate)
        {
            var before = level;
            motion.Finish(this);
            void Set(double? value)
            {
                if (level == value) return;
                level = value;
                InvalidateVisual();
            }
            if (animate && IsVisible && before is double start && next is double end && Math.Abs(start - end) >= .02)
                motion.Start(this, 210, left => Set(end + (start - end) * left));
            else Set(next);
        }

        protected override void OnRender(DrawingContext dc)
        {
            double scale = Math.Min(ActualWidth, ActualHeight) / 52;
            if (scale <= 0) return;
            dc.PushTransform(new ScaleTransform(scale, scale));
            var center = new Point(26, 26);
            var pen = new Pen(Foreground, 4) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            dc.PushOpacity(.19);
            dc.DrawEllipse(null, pen, center, 22, 22);
            dc.Pop();
            if (level is >= 1)
                dc.DrawEllipse(null, pen, center, 22, 22);
            else if (level is > 0)
            {
                var arc = new StreamGeometry();
                using (var ctx = arc.Open())
                {
                    double angle = level.Value * Math.Tau;
                    ctx.BeginFigure(new Point(26, 4), false, false);
                    ctx.ArcTo(new Point(26 + 22 * Math.Sin(angle), 26 - 22 * Math.Cos(angle)),
                        new Size(22, 22), 0, level > .5, SweepDirection.Clockwise, true, false);
                }
                arc.Freeze();
                dc.DrawGeometry(null, pen, arc);
            }
            dc.PushTransform(new TranslateTransform(14, 14));
            dc.DrawGeometry(null, new Pen(BorderBrush, 1.65)
            {
                LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round
            }, glyph);
            dc.Pop();
            dc.Pop();
        }
    }

    static GameConsoleMeter NextMeterView(GameConsoleMeter card, bool background)
    {
        var next = VisibleView(card, background) switch
        {
            WidgetView.Number => (WidgetView.Bar, false),
            WidgetView.Bar when !card.Dial => (WidgetView.Bar, true),
            WidgetView.Bar when background => (WidgetView.Chart, false),
            _ => (WidgetView.Number, false)
        };
        return card with { View = next.Item1, Dial = next.Item2 };
    }

    void FitDial(MeterReading row, double width)
    {
        if (row.Dial == null || row.Bar == null || row.Value == null) return;
        bool fits = width >= (WidgetMetrics.IsPercent(row.Card.Metric) ? 132 : 174) * consoleTextScale;
        if (fits == (row.Bar.Visibility == Visibility.Collapsed)) return;
        row.Dial.Visibility = fits ? Visibility.Visible : Visibility.Collapsed;
        row.Bar.Visibility = fits ? Visibility.Collapsed : Visibility.Visible;
        row.Value.SetResourceReference(TextBlock.FontSizeProperty, fits ? "ConsoleDialValueSize" : "ConsoleMeterValueSize");
    }
}
