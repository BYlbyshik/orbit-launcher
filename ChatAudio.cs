using System;
using System.IO;

namespace Orbit;

static class ChatAudio
{
    internal const int MaxSize = 8 * 1024 * 1024;
    internal const int HeaderSize = 12;

    internal static string? Extension(string name)
    {
        string extension = Path.GetExtension(name).ToLowerInvariant();
        return extension is ".mp3" or ".m4a" or ".wav" ? extension : null;
    }

    internal static bool ValidSize(long length) => length is >= HeaderSize and <= MaxSize;

    internal static bool ValidHeader(string name, ReadOnlySpan<byte> header, long length) =>
        header.Length >= HeaderSize && ValidSize(length) && (Extension(name) switch
        {
            ".wav" => header[..4].SequenceEqual("RIFF"u8) && header[8..12].SequenceEqual("WAVE"u8),
            ".m4a" => header[4..8].SequenceEqual("ftyp"u8),
            ".mp3" => header[..3].SequenceEqual("ID3"u8) || header[0] == 255 && (header[1] & 224) == 224,
            _ => false
        });
}
