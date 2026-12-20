using System;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Orbit;

sealed class DropFeedback : Adorner
{
    static readonly Brush Fill = Visuals.Chrome(ThemeTone.Glow, "#197CA8DA");
    static readonly Pen Edge = new(Visuals.Chrome(ThemeTone.Edge, "#969BC8ED"), 1.2);

    DropFeedback(UIElement element) : base(element)
    {
        IsHitTestVisible = false;
        Opacity = 0;
    }

    public static Action<bool> Track(FrameworkElement element)
    {
        AdornerLayer? layer = null;
        DropFeedback? feedback = null;
        bool shown = false;

        void Remove()
        {
            if (feedback is not null) layer?.Remove(feedback);
            layer = null;
            feedback = null;
            shown = false;
        }

        element.Unloaded += (_, _) => Remove();
        return active =>
        {
            if (active == shown) return;
            if (active && feedback is null)
            {
                layer = AdornerLayer.GetAdornerLayer(element);
                if (layer is null) return;
                feedback = new DropFeedback(element);
                layer.Add(feedback);
            }
            shown = active;
            if (feedback is null) return;
            if (!SystemParameters.ClientAreaAnimation)
            {
                if (active) feedback.Opacity = 1; else Remove();
                return;
            }
            var fade = new DoubleAnimation(active ? 1 : 0, TimeSpan.FromMilliseconds(active ? 100 : 145));
            if (!active) fade.Completed += (_, _) => { if (!shown) Remove(); };
            feedback.BeginAnimation(OpacityProperty, fade);
        };
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (ActualWidth <= 3 || ActualHeight <= 3) return;
        var rect = new Rect(1.3, 1.3, ActualWidth - 2.6, ActualHeight - 2.6);
        dc.DrawRoundedRectangle(Fill, Edge, rect, 12, 12);
    }
}
