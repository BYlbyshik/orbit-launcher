using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;

namespace Orbit;

sealed record VoiceClip(byte[] Wav)
{
    internal const int SampleRate = 16000;
    internal const int BytesPerSecond = SampleRate * 2;
    internal const int HeaderSize = 44;
    internal const int MaxSeconds = 60;
    internal const int MaxSize = HeaderSize + MaxSeconds * BytesPerSecond;
    internal const int MinSize = HeaderSize + BytesPerSecond / 5;
    internal const string Title = "Голосовое сообщение";
    internal const string FileName = Title + ".wav";

    internal static bool ValidSize(long length) => length is >= MinSize and <= MaxSize && length % 2 == 0;
    internal static string Duration(long length) =>
        TimeSpan.FromSeconds(Math.Max(0, length - HeaderSize) / (double)BytesPerSecond).ToString(@"m\:ss");

    static void WriteHeader(Span<byte> header, int length)
    {
        "RIFF"u8.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], length - 8);
        "WAVEfmt "u8.CopyTo(header[8..]);
        BinaryPrimitives.WriteInt32LittleEndian(header[16..], 16);
        BinaryPrimitives.WriteInt16LittleEndian(header[20..], 1);
        BinaryPrimitives.WriteInt16LittleEndian(header[22..], 1);
        BinaryPrimitives.WriteInt32LittleEndian(header[24..], SampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(header[28..], BytesPerSecond);
        BinaryPrimitives.WriteInt16LittleEndian(header[32..], 2);
        BinaryPrimitives.WriteInt16LittleEndian(header[34..], 16);
        "data"u8.CopyTo(header[36..]);
        BinaryPrimitives.WriteInt32LittleEndian(header[40..], length - HeaderSize);
    }

    internal static bool ValidHeader(ReadOnlySpan<byte> header, long length)
    {
        if (header.Length < HeaderSize || !ValidSize(length)) return false;
        Span<byte> expected = stackalloc byte[HeaderSize];
        WriteHeader(expected, (int)length);
        return header[..HeaderSize].SequenceEqual(expected);
    }

    internal static VoiceClip FromRecording(nint pcm, int bytes)
    {
        var wav = new byte[bytes + HeaderSize];
        WriteHeader(wav, wav.Length);
        Marshal.Copy(pcm, wav, HeaderSize, bytes);
        return new VoiceClip(wav);
    }

    internal static VoiceClip ReadFile(string path)
    {
        using var source = File.OpenRead(path);
        long length = source.Length;
        if (!ValidSize(length)) throw new InvalidDataException("Голосовая запись недоступна.");
        var wav = new byte[(int)length];
        source.ReadExactly(wav);
        if (!ValidHeader(wav, wav.Length)) throw new InvalidDataException("Голосовая запись повреждена.");
        return new VoiceClip(wav);
    }
}

sealed class VoiceRecorder : IDisposable
{
    const uint DefaultDevice = uint.MaxValue;
    const uint BufferLength = VoiceClip.MaxSize - VoiceClip.HeaderSize;
    static readonly uint headerSize = (uint)Marshal.SizeOf<WaveHeader>();
    nint device, header, buffer;
    bool prepared, reset;

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    struct WaveFormat
    {
        internal ushort Tag, Channels;
        internal uint Rate, BytesPerSecond;
        internal ushort FrameSize, Bits, Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct WaveHeader
    {
        internal nint Buffer;
        internal uint Capacity, Written;
        internal nuint User;
        internal uint Flags, Loops;
        internal nint Next;
        internal nuint Reserved;
    }

    internal static VoiceRecorder Start()
    {
        var capture = new VoiceRecorder();
        try
        {
            var format = new WaveFormat { Tag = 1, Channels = 1, Rate = VoiceClip.SampleRate,
                BytesPerSecond = VoiceClip.BytesPerSecond, FrameSize = 2, Bits = 16 };
            Check(waveInOpen(out capture.device, DefaultDevice, ref format, 0, 0, 0));
            capture.buffer = Marshal.AllocHGlobal((int)BufferLength);
            capture.header = Marshal.AllocHGlobal((int)headerSize);
            Marshal.StructureToPtr(new WaveHeader { Buffer = capture.buffer, Capacity = BufferLength }, capture.header, false);
            Check(waveInPrepareHeader(capture.device, capture.header, headerSize));
            capture.prepared = true;
            Check(waveInAddBuffer(capture.device, capture.header, headerSize));
            Check(waveInStart(capture.device));
            return capture;
        }
        catch
        {
            capture.Dispose();
            throw;
        }
    }

    internal VoiceClip? Finish()
    {
        Check(waveInReset(device));
        reset = true;
        uint written = Marshal.PtrToStructure<WaveHeader>(header).Written;
        int validBytes = (int)(Math.Min(written, BufferLength) & ~1u);
        return VoiceClip.ValidSize(validBytes + VoiceClip.HeaderSize) ? VoiceClip.FromRecording(buffer, validBytes) : null;
    }

    public void Dispose()
    {
        if (device != 0)
        {
            if (!reset && prepared) waveInReset(device);
            // The input driver owns the memory until it returns the prepared buffer.
            if (prepared && waveInUnprepareHeader(device, header, headerSize) != 0) return;
            prepared = false;
            waveInClose(device);
            device = 0;
        }
        if (header != 0) Marshal.FreeHGlobal(header);
        if (buffer != 0) Marshal.FreeHGlobal(buffer);
        buffer = header = 0;
    }

    static void Check(uint result)
    {
        if (result != 0)
            throw new InvalidOperationException("Микрофон недоступен. Проверьте устройство ввода и разрешения Windows.");
    }

    [DllImport("winmm.dll", ExactSpelling = true)]
    static extern uint waveInOpen(out nint device, uint deviceId, ref WaveFormat format, nuint callback, nuint instance, uint flags);
    [DllImport("winmm.dll", ExactSpelling = true)]
    static extern uint waveInPrepareHeader(nint device, nint header, uint size);
    [DllImport("winmm.dll", ExactSpelling = true)]
    static extern uint waveInAddBuffer(nint device, nint header, uint size);
    [DllImport("winmm.dll", ExactSpelling = true)]
    static extern uint waveInStart(nint device);
    [DllImport("winmm.dll", ExactSpelling = true)]
    static extern uint waveInReset(nint device);
    [DllImport("winmm.dll", ExactSpelling = true)]
    static extern uint waveInUnprepareHeader(nint device, nint header, uint size);
    [DllImport("winmm.dll", ExactSpelling = true)]
    static extern uint waveInClose(nint device);
}
