using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace Orbit;

// DWM composites the source into the destination HWND. Orbit never reads its pixels.
sealed class WindowThumbnail(Border viewport, RunningWindow source) : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    struct Bounds { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    struct SizeI { public int Width, Height; }
    [StructLayout(LayoutKind.Sequential)]
    struct Properties
    {
        public uint Flags;
        public Bounds Destination, Source;
        public byte Opacity;
        public int Visible, ClientOnly;
    }

    [DllImport("dwmapi.dll")] static extern int DwmRegisterThumbnail(nint destination, nint source, out nint thumbnail);
    [DllImport("dwmapi.dll")] static extern int DwmUnregisterThumbnail(nint thumbnail);
    [DllImport("dwmapi.dll")] static extern int DwmQueryThumbnailSourceSize(nint thumbnail, out SizeI size);
    [DllImport("dwmapi.dll")] static extern int DwmUpdateThumbnailProperties(nint thumbnail, ref Properties properties);

    nint handle;
    Bounds previous;
    internal bool Live => handle != 0;

    internal void Update(Window owner)
    {
        if (!viewport.IsVisible || !owner.IsVisible || owner.WindowState == WindowState.Minimized ||
            viewport.ActualWidth < 2 || viewport.ActualHeight < 2 || !owner.IsAncestorOf(viewport) ||
            PresentationSource.FromVisual(owner) is not HwndSource { CompositionTarget: { } target } host ||
            !RunningApps.CanPreview(source))
        {
            Dispose();
            return;
        }

        if (handle == 0 && DwmRegisterThumbnail(host.Handle, source.Handle, out handle) < 0)
        {
            handle = 0;
            return;
        }
        if (DwmQueryThumbnailSourceSize(handle, out var size) < 0 || size.Width <= 0 || size.Height <= 0)
        {
            Dispose();
            return;
        }

        var relative = viewport.TransformToAncestor(owner).TransformBounds(new Rect(viewport.RenderSize));
        var box = Rect.Transform(relative, target.TransformToDevice);
        double scale = Math.Min(box.Width / size.Width, box.Height / size.Height);
        int width = Math.Max(1, (int)Math.Floor(size.Width * scale));
        int height = Math.Max(1, (int)Math.Floor(size.Height * scale));
        int left = (int)Math.Round(box.Left + (box.Width - width) / 2);
        int top = (int)Math.Round(box.Top + (box.Height - height) / 2);
        var bounds = new Bounds { Left = left, Top = top, Right = left + width, Bottom = top + height };
        if (bounds.Equals(previous)) return;
        var properties = new Properties { Flags = 1 | 4 | 8 | 16, Destination = bounds, Opacity = 255, Visible = 1 };
        if (DwmUpdateThumbnailProperties(handle, ref properties) < 0) { Dispose(); return; }
        previous = bounds;
        if (viewport.Child != null) viewport.Child.Visibility = Visibility.Hidden;
    }

    public void Dispose()
    {
        if (handle == 0) return;
        DwmUnregisterThumbnail(handle);
        handle = 0;
        previous = default;
        if (viewport.Child != null) viewport.Child.Visibility = Visibility.Visible;
    }
}
