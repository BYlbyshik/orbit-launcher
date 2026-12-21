using System;
using System.Windows;
using System.Windows.Media;
using static Orbit.Visuals;

namespace Orbit;

sealed class IslandContour(double capWidth) : FrameworkElement
{
    readonly Brush surface = Material.Surface("glass", null, "#243453");
    readonly Pen outline = new(Material.Edge(), 1);
    StreamGeometry? outlinePath;
    Size drawnSize;

    protected override void OnRender(DrawingContext dc)
    {
        if (ActualWidth < capWidth || ActualHeight < 68) return;
        var size = new Size(ActualWidth, ActualHeight);
        if (outlinePath is null || drawnSize != size)
        {
            drawnSize = size;
            outlinePath = BuildOutline(size.Width, size.Height);
        }
        dc.DrawGeometry(surface, outline, outlinePath);
    }

    StreamGeometry BuildOutline(double width, double height)
    {
        double left = (width - Math.Min(capWidth, width - 24)) / 2;
        double right = width - left;
        double edge = width - 1;
        double bottom = height - 1;
        var geometry = new StreamGeometry();
        using (var path = geometry.Open())
        {
            void Line(double x, double y) => path.LineTo(new Point(x, y), true, false);
            void Bend(double x1, double y1, double x2, double y2, double x, double y) =>
                path.BezierTo(new Point(x1, y1), new Point(x2, y2), new Point(x, y), true, false);

            path.BeginFigure(new Point(left + 18, 1), true, true);
            Line(right - 18, 1);
            Bend(right - 8, 1, right, 8, right, 20);
            Line(right, 32);
            Bend(right, 45, right + 9, 49, Math.Min(right + 28, edge - 20), 49);
            Line(edge - 22, 49);
            Bend(edge - 8, 49, edge, 59, edge, 73);
            Line(edge, bottom - 25);
            Bend(edge, bottom - 9, edge - 9, bottom, edge - 25, bottom);
            Line(26, bottom);
            Bend(10, bottom, 1, bottom - 9, 1, bottom - 25);
            Line(1, 73);
            Bend(1, 59, 9, 49, 23, 49);
            Line(Math.Max(left - 28, 23), 49);
            Bend(left - 9, 49, left, 45, left, 32);
            Line(left, 20);
            Bend(left, 8, left + 8, 1, left + 18, 1);
        }
        geometry.Freeze();
        return geometry;
    }
}
