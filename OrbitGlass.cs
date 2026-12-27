using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using static Orbit.Visuals;

namespace Orbit;

// Palette-bound layers. No screenshot of the desktop, full-screen blur, or idle render loop.
static class OrbitGlass
{
    static GradientStop Tone(SolidColorBrush brush,double at)
    {
        var stop = new GradientStop { Offset = at };
        BindingOperations.SetBinding(stop, GradientStop.ColorProperty, new Binding("Color"){Source=brush});
        return stop;
    }

    static readonly LinearGradientBrush surface = new()
    {
        StartPoint = new Point(.15,0), EndPoint = new Point(.62,1),
        GradientStops = {
            Tone(Chrome(ThemeTone.Control,"#A545526C"),0),
            Tone(Chrome(ThemeTone.Surface,"#C12A374F"),.29),
            Tone(Chrome(ThemeTone.Inset,"#B01D2840"),1) }
    };
    static readonly LinearGradientBrush rim = new()
    {
        StartPoint = new Point(.03,0),EndPoint = new Point(.97,1),
        GradientStops = {
            Tone(Chrome(ThemeTone.Text,"#65FFFFFF"),0),
            Tone(Chrome(ThemeTone.Edge,"#254F6483"),.33),
            Tone(Chrome(ThemeTone.Edge,"#40556B88"),.76),
            Tone(Chrome(ThemeTone.Glow,"#6CA2CDE6"),1) }
    };
    static readonly LinearGradientBrush selected = new()
    {
        StartPoint = new Point(0,0),EndPoint = new Point(1,1),
        GradientStops = {
            Tone(Chrome(ThemeTone.Selected,"#E6415A7D"),0),
            Tone(Chrome(ThemeTone.Selected,"#AB395470"),.65),
            Tone(Chrome(ThemeTone.Control,"#C048526B"),1) }
    };
    internal static Brush Surface(bool bright=false) => SystemParameters.HighContrast
        ? SystemColors.WindowBrush : bright ? selected : surface;
    internal static Brush Rim() => SystemParameters.HighContrast ? SystemColors.WindowTextBrush : rim;
    internal static Brush Sky()
    {
        if (SystemParameters.HighContrast) return Brushes.Transparent;
        var wash = new RadialGradientBrush { Center=new Point(.14,.08),GradientOrigin=new Point(.14,.08),
            RadiusX=.74,RadiusY=.8 };
        wash.GradientStops.Add(Tone(Chrome(ThemeTone.Glow,"#24478899"),0));
        wash.GradientStops.Add(Tone(Chrome(ThemeTone.Glow,"#00478899"),1));
        return wash;
    }
}
