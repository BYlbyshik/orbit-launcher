using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using static Orbit.Visuals;

namespace Orbit;

// Only the Windows interface ID is local to the network profile. Never persist
// a transient interface index, an address, or a copy of the interface list.
internal static class NetworkRoutePreference
{
    const string FileName = "direct-interface.json";

    // Missing and explicitly automatic are equivalent. Do not silently show a
    // failed read or an invalid value as a choice to follow the Windows route.
    internal static Guid? Read(string folder)
    {
        try
        {
            using var stream = File.Open(Path.Combine(folder, FileName), FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete);
            if (stream.Length is 0 or > 1024) return null;
            using var json = JsonDocument.Parse(stream);
            if (json.RootElement.ValueKind != JsonValueKind.Object || json.RootElement.EnumerateObject().Count()!=1 ||
                !json.RootElement.TryGetProperty("Id", out var id) || id.ValueKind != JsonValueKind.String) return null;
            if (id.GetString() == "") return Guid.Empty;
            return Guid.TryParseExact(id.GetString(), "B", out var key) && key != Guid.Empty ? key : null;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return Guid.Empty; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    internal static void Write(string folder, Guid id)
    {
        string path = Path.Combine(folder, FileName);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { Id = id == Guid.Empty ? "" : id.ToString("B") });
        Directory.CreateDirectory(folder);
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                stream.Write(bytes);
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    internal sealed record Choice(Guid Id, string Title, string Icon);

    // Match the direct transport's usable unicast addresses without exposing
    // any address to the view, tooltips or accessibility tree.
    internal static bool Usable(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return false;
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return !address.Equals(IPAddress.IPv6Any) && !address.IsIPv6LinkLocal && !address.IsIPv6Multicast;
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var octets = address.GetAddressBytes();
        return octets[0] is > 0 and < 224 && !(octets[0] == 169 && octets[1] == 254);
    }

    internal static Choice[] Available()
    {
        var result = new List<Choice>();
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up ||
                adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                adapter.Name.StartsWith("Orbit ", StringComparison.OrdinalIgnoreCase) ||
                !Guid.TryParse(adapter.Id, out var id) || id == Guid.Empty) continue;
            try
            {
                if (!adapter.GetIPProperties().UnicastAddresses.Any(entry => Usable(entry.Address))) continue;
            }
            catch (NetworkInformationException) { continue; } // Adapter removed during enumeration.
            bool wifi = adapter.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
            string kind = ChatIdentity.VpnName(adapter) ?? adapter.NetworkInterfaceType switch
            {
                NetworkInterfaceType.Wireless80211 => "Wi-Fi",
                NetworkInterfaceType.Ethernet or NetworkInterfaceType.FastEthernetFx or
                    NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.GigabitEthernet => "Ethernet",
                NetworkInterfaceType.Tunnel => "Туннель",
                _ => "Адаптер"
            };
            string name = adapter.Name.Trim();
            if (name.Length is 0 or > 48 || name.Any(char.IsControl) || name.Contains(':') ||
                name.Count(c => c == '.') >= 3 || name.Count(c => c == '-') >= 5 || Guid.TryParse(name, out _))
                name = kind;
            string title = name.Contains(kind, StringComparison.OrdinalIgnoreCase) ? name : kind + " · " + name;
            if (result.Any(c => c.Title == title)) title += " (" + (result.Count + 1) + ")";
            result.Add(new(id, title, wifi ? "\uE701" : "\uE839"));
        }
        return result.OrderBy(x => x.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }
}

internal sealed partial class GroupNetworkWindow
{
    internal FrameworkElement RoutePicker()
    {
        var slot = Host.NetworkPreferences.ActiveNetwork;
        string folder = NetworkSlot.Folder(slot);
        var refresh = MeshButton("Обновить список", null);
        var choices = new UniformGrid { Columns = 1, Margin = new Thickness(0, 3, 0, 3) };
        var status = MeshText("", 13, Muted);
        var title = MeshText("Адаптер прямой связи", 16, Text, true);
        title.VerticalAlignment = VerticalAlignment.Center;
        title.Margin = default;
        var header = MeshActionLine(title, MeshRow(refresh), 393);
        header.Margin = new Thickness(0, 0, 0, 5);
        var root = MeshStack(header,
            MeshText("Windows учитывает активный VPN. Можно выбрать Ethernet или Wi-Fi вручную. Выбор сохраняется сразу для новых прямых соединений в этой сети.", 13, Muted),
            choices, status,
            MeshText("У Telegram свой маршрут через прокси бота или систему. VPN с блокировкой трафика вне туннеля может запретить прямое соединение.", 13, Muted));
        root.Margin = new Thickness(0, 4, 0, 7);
        NetworkRoutePreference.Choice[] available = [];
        Guid? selected = null;
        bool busy = false, scanFailed = false;
        bool Current() => !meshClosed && root.IsLoaded && Host.NetworkPreferences.ActiveNetwork == slot;
        void Arrange()
        {
            int columns = choices.ActualWidth >= 660 ? 3 : choices.ActualWidth >= 415 ? 2 : 1;
            choices.Columns = Math.Min(columns, Math.Max(1, choices.Children.Count));
        }
        void Notice(string message, bool problem = false)
        {
            status.Text = message;
            status.Foreground = problem ? Chrome(ThemeTone.Danger, "#FFFFB8BE") : Muted;
            status.Visibility = message == "" ? Visibility.Collapsed : Visibility.Visible;
        }
        void Display(bool saved)
        {
            choices.Children.Clear();
            void Add(Guid id, string name, string icon, string hint)
            {
                var button = MeshModeButton(icon, name, hint, () => Choose(id), selected == id);
                button.Margin = new Thickness(0, 0, 7, 7);
                choices.Children.Add(button);
            }
            Add(Guid.Empty, "Выбор Windows", "\uE774", "Использовать системный маршрут, включая VPN.");
            foreach (var item in available)
                Add(item.Id, item.Title, item.Icon, "Использовать только этот адаптер для новых прямых соединений.");
            Arrange();
            if (selected == null) Notice("Не удалось прочитать выбор. Укажите адаптер заново.", true);
            else if (scanFailed) Notice("Не удалось получить список адаптеров. Нажмите «Обновить список».", true);
            else if (selected != Guid.Empty && !available.Any(a => a.Id == selected))
                Notice("Выбранный адаптер недоступен. Подключите его и обновите список или выберите другой маршрут.", true);
            else if (available.Length == 0) Notice("Сейчас нет доступных адаптеров для ручного выбора.");
            else Notice(saved ? "Сохранено. Текущие соединения продолжат работать." : "");
        }
        async void Choose(Guid id)
        {
            if (busy || !Current() || selected == id) return;
            busy = true;
            refresh.IsEnabled = choices.IsEnabled = false;
            try
            {
                await Task.Run(() => NetworkRoutePreference.Write(folder, id));
                if (!Current()) return;
                selected = id;
                Display(true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (Current()) Notice("Не удалось сохранить выбор. Проверьте доступ к папке профиля и повторите.", true);
            }
            finally { busy = false; refresh.IsEnabled = choices.IsEnabled = true; }
        }
        async void Load()
        {
            if (busy || !Current()) return;
            busy = true;
            refresh.IsEnabled = choices.IsEnabled = false;
            Notice("Ищем активные адаптеры…");
            try
            {
                var (id, adapters) = await Task.Run<(Guid?, NetworkRoutePreference.Choice[]?)>(() =>
                {
                    var value = NetworkRoutePreference.Read(folder);
                    try { return (value, NetworkRoutePreference.Available()); }
                    catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or
                        NotSupportedException or UnauthorizedAccessException or InvalidOperationException)
                    {
                        return (value, null);
                    }
                });
                if (!Current()) return;
                selected = id;
                scanFailed = adapters == null;
                available = adapters ?? [];
                Display(false);
            }
            finally { busy = false; refresh.IsEnabled = choices.IsEnabled = true; }
        }
        choices.SizeChanged += (_, e) => { if (e.WidthChanged) Arrange(); };
        refresh.Click += (_, _) => Load();
        root.Loaded += (_, _) => Load();
        return root;
    }
}
