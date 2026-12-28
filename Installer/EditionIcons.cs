// Build-time vector artwork for the two Windows launch targets. Render all
// scales directly so the orbit and chat dots stay visible at taskbar sizes.
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

static class EditionIcons
{
#if BUILD_ARTWORK
    static int Main(string[] args)
    {
        Write(Path.Combine(args[0],"Launcher.ico"), false);
        Write(Path.Combine(args[0],"Messenger.ico"), true);
        return 0;
    }

    static void Write(string file, bool chat)
    {
        var sizes = new[] {16,20,24,32,40,48,64,96,128,256};
        using (var buffer = new MemoryStream())
        using (var writer = new BinaryWriter(File.Create(file)))
        {
            writer.Write((short)0);
            writer.Write((short)1);
            writer.Write((short)sizes.Length);
            foreach (int side in sizes)
            {
                int offset = (int)buffer.Position;
                using (var image = new Bitmap(side,side,PixelFormat.Format32bppArgb))
                {
                    using (var g = Graphics.FromImage(image))
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.ScaleTransform(side/128F,side/128F);
                        Paint(g,chat,side<=24);
                    }
                    using (var frame = new MemoryStream())
                    {
                        image.Save(frame,ImageFormat.Png);
                        frame.WriteTo(buffer);
                    }
                }
                writer.Write((byte)side);
                writer.Write((byte)side);
                writer.Write((short)0);
                writer.Write((short)1);
                writer.Write((short)32);
                writer.Write((int)buffer.Position-offset);
                writer.Write(6+16*sizes.Length+offset);
            }
            writer.Write(buffer.ToArray());
        }
    }

#endif
    internal static void Paint(Graphics g, bool chat, bool small)
    {
        Color top = chat ? Color.FromArgb(21,224,190) : Color.FromArgb(192,148,255);
        Color bottom = chat ? Color.FromArgb(14,86,178) : Color.FromArgb(72,38,190);
        using (var tile = new GraphicsPath())
        using (var face = new LinearGradientBrush(new Rectangle(3,3,122,122),top,bottom,60F))
        using (var edge = new Pen(Color.FromArgb(110,Color.White),1.8F))
        {
            tile.AddArc(3,3,63,63,180,90);
            tile.AddArc(62,3,63,63,270,90);
            tile.AddArc(62,62,63,63,0,90);
            tile.AddArc(3,62,63,63,90,90);
            tile.CloseFigure();
            g.FillPath(face,tile);
            if (!small) g.DrawPath(edge,tile);
        }
        if (chat)
        {
            using (var balloon = new GraphicsPath())
            {
                balloon.AddBezier(26,60,26,13,103,13,103,60);
                balloon.AddBezier(103,60,103,81,84,95,59,94);
                balloon.AddBezier(59,94,51,99,42,103,30,103);
                balloon.AddLine(30,103,37,85);
                balloon.AddBezier(37,85,30,80,26,74,26,60);
                g.FillPath(Brushes.White, balloon);
            }
            using (var dot = new SolidBrush(Color.FromArgb(9,124,161)))
            {
                float radius=small ? 7 : 6;
                for (int x=44;x<=84;x+=20) g.FillEllipse(dot,x-radius,60-radius,2*radius,2*radius);
            }
        }
        else
        {
            g.TranslateTransform(64,64);
            g.RotateTransform(-29);
            using (var ring = new Pen(Color.White,small?6F:4.6F))
            using (var space = new Pen(Color.FromArgb(117,80,224),small?9F:7F))
            {
                g.DrawEllipse(ring,-54,-16,108,32);
                g.FillEllipse(Brushes.White,-33,-33,66,66);
                g.DrawArc(space,-54,-21,108,32,54,72);
                g.DrawArc(ring,-54,-16,108,32,0,180);
                g.FillEllipse(Brushes.White,34,-18,14,14);
            }
        }
    }
}
