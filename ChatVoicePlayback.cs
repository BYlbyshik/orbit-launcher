using System;
using System.Buffers.Binary;
using System.IO;
using System.Media;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Threading;

namespace Orbit;

sealed class ChatVoicePlayback : IDisposable
{
    readonly DispatcherTimer timer = new(DispatcherPriority.Background);
    SoundPlayer? player;
    MediaPlayer? audioPlayer;
    MemoryStream? source;
    object? active;
    int request;

    internal event Action? Changed;
    internal bool Selected(object? key) => active is not null && Equals(active, key);

    internal ChatVoicePlayback() => timer.Tick += (_, _) => Stop();

    internal async Task Toggle(object key, Func<VoiceClip> load, CancellationToken token, Func<bool>? stillWanted = null)
    {
        bool alreadySelected = Selected(key);
        Stop();
        if (alreadySelected) return;

        int version = request;
        active = key;
        Changed?.Invoke();
        try
        {
            byte[] wav = await Task.Run(() => SoftenVoice(load(), token), token);
            if (version != request || token.IsCancellationRequested) return;
            if (stillWanted?.Invoke() == false) { Stop(); return; }

            source = new MemoryStream(wav, writable: false);
            player = new SoundPlayer(source);
            player.Load();
            player.Play();
            timer.Interval = TimeSpan.FromSeconds((wav.Length - VoiceClip.HeaderSize) /
                (double)VoiceClip.BytesPerSecond);
            timer.Start();
        }
        catch
        {
            if (version == request) Stop();
            throw;
        }
    }

    static byte[] SoftenVoice(VoiceClip voice, CancellationToken token)
    {
        if (!VoiceClip.ValidHeader(voice.Wav, voice.Wav.Length))
            throw new InvalidDataException("Голосовая запись повреждена.");

        var wav = (byte[])voice.Wav.Clone();
        Span<byte> pcm = wav.AsSpan(VoiceClip.HeaderSize);
        int frames = pcm.Length / sizeof(short);
        int fadeFrames = VoiceClip.SampleRate * 24 / 1000;
        const int knee = 14000;
        const int headroom = 4000;
        for (int frame = 0; frame < frames; frame++)
        {
            if ((frame & 4095) == 0) token.ThrowIfCancellationRequested();
            var bytes = pcm[(frame * sizeof(short))..];
            int sample = BinaryPrimitives.ReadInt16LittleEndian(bytes);
            double magnitude = Math.Abs(sample) * .8;
            if (magnitude > knee)
            {
                double excess = magnitude - knee;
                magnitude = knee + headroom * excess / (headroom + excess);
            }
            double edge = Math.Min(1, Math.Min(frame, frames - 1 - frame) / (double)fadeFrames);
            double gain = edge * edge * (3 - 2 * edge);
            BinaryPrimitives.WriteInt16LittleEndian(bytes, (short)(Math.Sign(sample) * magnitude * gain));
        }
        return wav;
    }

    internal void ToggleAudio(object key, string path, Action failed)
    {
        bool alreadySelected = Selected(key);
        Stop();
        if (alreadySelected) return;
        if (!Path.IsPathFullyQualified(path) || ChatAudio.Extension(path) is null)
        {
            failed();
            return;
        }

        var media = new MediaPlayer { Volume = .55 };
        try
        {
            audioPlayer = media;
            active = key;
            media.MediaEnded += (_, _) => { if (audioPlayer == media) Stop(); };
            media.MediaFailed += (_, _) =>
            {
                if (audioPlayer != media) return;
                Stop();
                failed();
            };
            media.Open(new Uri(path, UriKind.Absolute));
            media.Play();
            Changed?.Invoke();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or UriFormatException)
        {
            Stop();
            failed();
        }
    }

    internal void Stop()
    {
        request++;
        timer.Stop();
        player?.Stop();
        player?.Dispose();
        source?.Dispose();
        player = null;
        source = null;
        var media = audioPlayer;
        audioPlayer = null;
        media?.Close();
        if (active is null) return;
        active = null;
        Changed?.Invoke();
    }

    public void Dispose() => Stop();
}
