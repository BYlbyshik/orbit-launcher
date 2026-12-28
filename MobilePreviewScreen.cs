using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;

namespace Orbit;

// Raw usable pixels, after Android system bars and the extra space required by
// display cutouts. A local size override takes precedence over the desktop slider.
sealed record MobileViewport(int Width, int Height, int DensityDpi, int LocalScale)
{
    internal static MobileViewport? Read(int width, int height, int density, int scale)
    {
        if (width is < 128 or > 8192 || height is < 128 or > 8192 || density is < 72 or > 960 ||
            scale != 0 && scale is < 85 or > 125) return null;
        double dp = density / 160d;
        if (width / dp is < 180 or > 3000 || height / dp is < 130 or > 3200) return null;
        return new(width, height, density, scale);
    }

    internal static MobileViewport Example(bool landscape) =>
        landscape ? new(760, 390, 160, 0) : new(390, 735, 160, 0);

    internal int Scale(int scale) => LocalScale == 0 ? Math.Clamp(scale, 85, 125) : LocalScale;
    // Keep Android's two float operations and integer division. Rounding dp
    // before counting columns can move a whole row at fractional densities.
    internal int Px(int value, int scale) =>
        (int)Math.Floor(value * Scale(scale) / 100f * (DensityDpi / 160f) + .5d);
    internal int Columns(bool landscape, int scale) =>
        Math.Clamp((Width - 2 * Px(landscape ? 14 : 19, scale)) / Px(105, scale), 2, landscape ? 6 : 4);

    internal readonly record struct GridSize(int Columns, int PitchX, int PitchY, int VisibleRows);

    internal GridSize Grid(bool landscape, int scale, bool music, MobileGridOptions field)
    {
        int Dp(int value) => Px(value, scale);
        int width = Width - 2 * Dp(landscape ? 14 : 19);
        bool stacked = width < Dp(landscape ? 320 : 260);
        int header = Dp(stacked ? 80 : landscape ? 47 : 54);
        int footer = !landscape && music ? Dp(5) + Dp(42) + Dp(6) : 0;
        int height = Height - Dp(landscape ? 6 : 17) - Dp(landscape ? 4 : 0) - header - footer - Dp(6);
        int gap = Dp(8);
        // The touch target is independent of the interface size override.
        int minimum = (int)Math.Floor(48 * (DensityDpi / 160f) + .5d) + gap;
        int wanted = field.Columns == 0 ? Columns(landscape, scale) : field.Columns;
        int columns = Math.Min(wanted, Math.Max(2, (width + gap) / minimum));
        int pitchX = (width + gap) / columns;
        int pitchY = field.Rows == 0 ? pitchX : Math.Max(minimum, height / field.Rows);
        return new(columns, pitchX, pitchY, Math.Max(0, height / pitchY));
    }
}

sealed record MobilePreviewDevice(MobileDevice Device, MobileViewport? Portrait, MobileViewport? Landscape)
{
    internal MobileViewport? Screen(bool wide) => wide ? Landscape : Portrait;
}

sealed partial class MobileHost
{
    readonly Dictionary<Guid, (MobileViewport? Portrait, MobileViewport? Landscape)> screens = new();
    int notifyScreens;

    // Called only under gate after authentication. Keep dimensions in memory
    // for this pairing session. Never rewrite a device file on resize.
    void RecordPanelSize(Command request)
    {
        var old = screens.GetValueOrDefault(request.Device);
        var portrait = MobileViewport.Read(request.PortraitWidthPx, request.PortraitHeightPx,
            request.PortraitDensityDpi, request.PortraitScale) ?? old.Portrait;
        var landscape = MobileViewport.Read(request.LandscapeWidthPx, request.LandscapeHeightPx,
            request.LandscapeDensityDpi, request.LandscapeScale) ?? old.Landscape;
        if (old == (portrait, landscape)) return;
        screens[request.Device] = (portrait, landscape);
        if (Interlocked.Exchange(ref notifyScreens, 1) != 0) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            Interlocked.Exchange(ref notifyScreens, 0);
            Changed?.Invoke();
        });
    }

    internal MobilePreviewDevice[] PreviewDevices()
    {
        lock (gate)
        {
            if (closed) return Array.Empty<MobilePreviewDevice>();
            return devices.Where(d => screens.ContainsKey(d.Device.Id)).Select(d =>
            {
                var size = screens[d.Device.Id];
                return new MobilePreviewDevice(d.Device, size.Portrait, size.Landscape);
            }).ToArray();
        }
    }
}

sealed partial class OrbitSession
{
    Guid? previewDevice;

    void BindMobilePreview(MobileBoardPreview board, Action redraw)
    {
        board.Computer = Environment.MachineName;
        var selector = new MonitorPicker<Guid>(new[] { (Guid.Empty, "Пример экрана") }, Guid.Empty);
        var row = selector.Control;
        row.Margin = new Thickness(0, 0, 0, 6);
        row.ToolTip = "Размеры экрана подключённого телефона. Раскладка общая для всех устройств.";
        board.SetSelector(row);
        MobilePreviewDevice[] phones = Array.Empty<MobilePreviewDevice>();

        void Draw()
        {
            board.Phone = phones.FirstOrDefault(phone => phone.Device.Id == selector.Value);
            redraw();
        }
        void Update()
        {
            var next = mobileHost?.PreviewDevices() ?? Array.Empty<MobilePreviewDevice>();
            if (next.SequenceEqual(phones)) return;
            phones = next;
            if (previewDevice != Guid.Empty && !phones.Any(p => p.Device.Id == previewDevice))
                previewDevice = phones.FirstOrDefault(p => mobileHost?.PhoneOnline(p.Device.Id) == true)?.Device.Id ??
                    phones.FirstOrDefault()?.Device.Id;
            selector.Replace(phones.Select((phone, index) => (phone.Device.Id,
                    phone.Device.Name + (phones.Count(item => item.Device.Name == phone.Device.Name) > 1 ? $" · {index + 1}" : "")))
                .Append((Guid.Empty, "Пример экрана")), previewDevice ?? Guid.Empty);
            row.Visibility = phones.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            Draw();
        }
        selector.Changed += () => { previewDevice = selector.Value; Draw(); };
        row.Visibility = Visibility.Collapsed;
        board.Loaded += (_, _) => { MobileOptionsChanged += Update; Update(); };
        board.Unloaded += (_, _) => MobileOptionsChanged -= Update;
    }
}
