using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;

namespace Orbit;

static class DroppedLinks
{
    static readonly (string Format, Encoding Encoding)[] Formats =
    {
        ("UniformResourceLocatorW", Encoding.Unicode),
        ("UniformResourceLocator", Encoding.Latin1),
        ("text/uri-list", Encoding.UTF8),
        ("text/x-moz-url", Encoding.Unicode),
        (DataFormats.UnicodeText, Encoding.Unicode),
        (DataFormats.Text, Encoding.Latin1)
    };

    internal static Item? Parse(string text)
    {
        if (text.Length > 8192) return null;
        var lines = text.Trim('\uFEFF', '\0', ' ', '\r', '\n', '\t').Split('\n', StringSplitOptions.TrimEntries);
        foreach (var line in lines)
        {
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (!Uri.TryCreate(line, UriKind.Absolute, out var address) ||
                address.Scheme is not ("http" or "https") || string.IsNullOrEmpty(address.Host)) return null;
            return new Item(address.Host, address.AbsoluteUri);
        }
        return null;
    }

    internal static bool HasSupportedFormat(IDataObject data) =>
        Formats.Any(source => data.GetDataPresent(source.Format, false));

    internal static Item? Read(IDataObject data)
    {
        foreach (var (format, encoding) in Formats)
        {
            try
            {
                if (!data.GetDataPresent(format, false)) continue;
                var text = data.GetData(format, false) switch
                {
                    string value => value,
                    byte[] bytes when bytes.Length <= 8192 => encoding.GetString(bytes),
                    Stream stream => ReadStream(stream, encoding),
                    _ => null
                };
                if (text is not null && Parse(text) is { } item) return item;
            }
            catch (Exception ex) when (ex is IOException or ExternalException or NotSupportedException or ArgumentException) { }
        }
        return null;
    }

    static string? ReadStream(Stream stream, Encoding encoding)
    {
        if (stream.CanSeek) stream.Position = 0;
        var bytes = new byte[8193];
        int length = stream.ReadAtLeast(bytes, bytes.Length, false);
        return length <= 8192 ? encoding.GetString(bytes, 0, length) : null;
    }
}
