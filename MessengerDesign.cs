using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using static Orbit.Visuals;

namespace Orbit;

static class MessengerDesign
{
    internal static Brush Rule => Chrome(ThemeTone.Edge, "#225C7494");
    internal static Brush Side => Chrome(ThemeTone.Surface, "#A6202335");

    internal static FrameworkElement Emblem()
    {
        var mark = new Grid { Width=48, Height=42, Margin=new Thickness(0,0,0,18), IsHitTestVisible=false };
        var body = new Ellipse { Width=24, Height=24, Fill=OrbitPalette.Accent };
        mark.Children.Add(body);
        var orbit = new Ellipse { Width=42, Height=15, Stroke=OrbitPalette.Accent, StrokeThickness=1.6,
            RenderTransformOrigin=new Point(.5,.5), RenderTransform=new RotateTransform(-31) };
        mark.Children.Add(orbit);
        mark.Children.Add(new Path { Data=Geometry.Parse("M12,30 C16,31 32,22 36,14"), StrokeThickness=2,
            Stroke=Chrome(ThemeTone.Window,"#161421") });
        mark.Children.Add(new Ellipse { Fill=OrbitPalette.Accent, Width=5, Height=5, Margin=new Thickness(30,0,0,24) });
        return mark;
    }

    // A single, immutable geometry for the wallpaper. No bitmaps or frame timer.
    static readonly Geometry sky = MakeSky();
    static Geometry MakeSky()
    {
        var group = new GeometryGroup();
        void Add(string drawing) => group.Children.Add(Geometry.Parse(drawing));
        Add("M36,70 a16,16 0 1 1 32,0 a16,16 0 1 1 -32,0 M36,69 C5,96 78,66 78,56 Q78,52 66,56");
        Add("M212,108 l33,-13 -11,31 -8,-12 Z M226,114 L245,95 M216,122 l-12,9 M207,121 l-15,7");
        Add("M108,246 Q96,250 95,264 L87,270 97,274 101,282 107,274 Q120,272 126,241 Q114,241 108,246 Z M87,284 l7,-6 M114,257 a3.5,3.5 0 1 0 0,-7 a3.5,3.5 0 1 0 0,7");
        Add("M314,240 C315,221 333,213 347,222 C364,233 356,251 340,252 L329,252 318,259 320,249 Q315,246 314,240 Z M327,234 L345,234 M327,240 L338,240");
        Add("M330,22 A17,17 0 1 0 350,44 Q327,46 330,22 Z M124,147 L138,133 164,147 149,161");
        foreach (var (x,y) in new[]{(144,28),(245,242),(397,151),(41,195),(185,321),(314,194),(349,98),(202,181),(24,316)})
            group.Children.Add(new PathGeometry { Figures={new PathFigure(new Point(x,y-6),
                new PathSegment[]{ new QuadraticBezierSegment(new Point(x,y),new Point(x+5,y),true),
                    new QuadraticBezierSegment(new Point(x,y),new Point(x,y+6),true),
                    new QuadraticBezierSegment(new Point(x,y),new Point(x-5,y),true),
                    new QuadraticBezierSegment(new Point(x,y),new Point(x,y-6),true) }, true)} });
        var rng = new Random(430);
        for (int i=0;i<36;i++) group.Children.Add(new EllipseGeometry(new Point(rng.Next(6,410),rng.Next(6,330)),1,1));
        group.Freeze();
        return group;
    }

    internal static Brush Wallpaper()
    {
        if (SystemParameters.HighContrast) return Brushes.Transparent;
        var drawing = new GeometryDrawing(null, new Pen(OrbitPalette.Accent,1.35)
            { LineJoin=PenLineJoin.Round, StartLineCap=PenLineCap.Round, EndLineCap=PenLineCap.Round },sky);
        var bounds = new Rect(0,0,420,340);
        return new DrawingBrush(drawing) { TileMode=TileMode.Tile, Viewbox=bounds, ViewboxUnits=BrushMappingMode.Absolute,
            Viewport=bounds, ViewportUnits=BrushMappingMode.Absolute, Opacity=.085 };
    }

    internal static Button ActionButton(string icon,string title,Action? command, double size=36)
    {
        var button = Button(Glyph(icon,17,Muted),command,Brushes.Transparent,new Thickness(0));
        button.Width=button.Height=size;
        button.VerticalAlignment=VerticalAlignment.Center;
        button.ToolTip=title;
        AutomationProperties.SetName(button,title);
        return button;
    }

    // Keep quotes readable on earlier versions and phones using the same plain text.
    internal static string Quote(string text)
    {
        int split = text.IndexOf('\n');
        if (text.StartsWith("> ",StringComparison.Ordinal) && split >= 2 && split < text.Length-1)
            text = text[(split+1)..];
        string line = text.Trim().Replace("\r\n"," ").Replace('\r',' ').Replace('\n',' ');
        if (line.Length > 120)
        {
            int cut = char.IsLowSurrogate(line[120]) ? 119 : 120;
            line = line[..cut] + "…";
        }
        return "> " + line + Environment.NewLine;
    }

    internal static TextBlock Paragraph(string text, string? query, StackPanel lines)
    {
        TextBlock Highlight(string value, double size, Brush ink)
        {
            var label = Label(value,size,ink);
            label.TextWrapping = TextWrapping.Wrap;
            if (string.IsNullOrEmpty(query)) return label;
            int start = value.IndexOf(query,StringComparison.OrdinalIgnoreCase);
            if (start < 0) return label;
            label.Inlines.Clear();
            if (start != 0) label.Inlines.Add(new Run(value[..start]));
            label.Inlines.Add(new Run(value.Substring(start,query.Length))
                { Background = OrbitPalette.Accent, Foreground = Dark });
            if (start + query.Length < value.Length) label.Inlines.Add(new Run(value[(start+query.Length)..]));
            return label;
        }
        int split = text.IndexOf('\n');
        if (text.StartsWith("> ",StringComparison.Ordinal) && split > 2 && split < text.Length-1)
        {
            var quote = Highlight(text[2..split].TrimEnd(),13,Muted);
            lines.Children.Add(new Border { BorderBrush=OrbitPalette.Accent, BorderThickness=new Thickness(3,0,0,0),
                Padding=new Thickness(8,1,0,1), Margin=new Thickness(0,1,0,5), Child=quote });
            text = text[(split+1)..];
        }
        var paragraph = Highlight(text,15,Text);
        paragraph.LineHeight = 21;
        return paragraph;
    }

    internal static void Emojis(Button face,TextBox input)
    {
        var popup = new Popup { PlacementTarget=face, Placement=PlacementMode.Top, StaysOpen=false,
            AllowsTransparency=true, VerticalOffset=-8, HorizontalOffset=-10 };
        var palette = Panel(Chrome(ThemeTone.Popup,"#FF222439"),18,new Thickness(11),OrbitGlass.Rim());
        var rows = new StackPanel();
        var icons = new UniformGrid { Columns=7 };
        var caption = Label("Эмодзи",13,Muted,true);
        caption.Margin=new Thickness(5,2,0,7);
        rows.Children.Add(caption);
        rows.Children.Add(icons);
        palette.Child=rows;
        popup.Child=palette;
        void Close()
        {
            popup.IsOpen=false;
            if (input.IsVisible && input.IsEnabled) input.Focus();
        }
        void Insert(string value)
        {
            int index=input.SelectionStart;
            if (input.IsEnabled && input.Text.Length-input.SelectionLength+value.Length<=input.MaxLength)
            {
                input.SelectedText=value;
                input.Select(index+value.Length,0);
            }
            Close();
        }
        face.Click+=(_,_) =>
        {
            if (popup.IsOpen) { Close(); return; }
            if (icons.Children.Count==0)
            {
                foreach (string value in "😀 😁 😂 🥲 😊 😍 😎 🥳 🤩 🤔 😅 😭 😮 🤯 😴 😤 😌 😐 🤝 👍 👎 👏 🙌 👋 💪 🙏 ❤️ 💜 🔥 ✨ 🎉 🚀 🎮 🎧 💬".Split(' '))
                {
                    var icon=Label(value,19);
                    icon.FontFamily=new FontFamily("Segoe UI Emoji");
                    var option=Button(icon,()=>Insert(value),Brushes.Transparent,new Thickness(0));
                    option.Height=option.Width=37;
                    AutomationProperties.SetName(option,value);
                    icons.Children.Add(option);
                }
            }
            popup.IsOpen=true;
            ((Button)icons.Children[0]).Focus();
        };
        palette.PreviewKeyDown+=(_,e)=>{if(e.Key==Key.Escape){e.Handled=true; Close();}};
        face.IsVisibleChanged+=(_,_)=>{if (!face.IsVisible) popup.IsOpen=false;};
        face.IsEnabledChanged+=(_,_)=>{if (!face.IsEnabled) popup.IsOpen=false;};
    }
}

// Let the timestamp share a short line. Long text and delivery errors get a
// separate metadata row without reserving an empty column along the message.
sealed class ChatTextLine : System.Windows.Controls.Panel
{
    readonly TextBlock message;
    readonly WrapPanel delivery;
    bool inline;
    const double Gap=10;
    internal ChatTextLine(TextBlock message,WrapPanel delivery)
    {
        this.message=message;
        this.delivery=delivery;
        Children.Add(message);
        Children.Add(delivery);
    }
    protected override Size MeasureOverride(Size available)
    {
        delivery.Measure(available);
        message.Measure(available);
        var body=message.DesiredSize;
        var meta=delivery.DesiredSize;
        inline=body.Height<=24 && meta.Height<=20 && body.Width+Gap+meta.Width<=available.Width;
        return inline ? new Size(body.Width+Gap+meta.Width,Math.Max(body.Height,meta.Height))
            : new Size(Math.Max(body.Width,meta.Width),body.Height+meta.Height+1);
    }
    protected override Size ArrangeOverride(Size size)
    {
        var meta=delivery.DesiredSize;
        message.Arrange(new Rect(0,0,inline ? Math.Max(0,size.Width-Gap-meta.Width) : size.Width,message.DesiredSize.Height));
        delivery.Arrange(new Rect(Math.Max(0,size.Width-meta.Width),Math.Max(0,size.Height-meta.Height),meta.Width,meta.Height));
        return size;
    }
}
