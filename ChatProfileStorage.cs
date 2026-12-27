using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Orbit;

// An array deliberately fails the old object-only ChatProfile reader. It must
// never interpret an encrypted file as an empty profile and save over it.
internal static class ChatProfileStorage
{
    internal const int MaximumBytes = 8 * 1024 * 1024;
    const int EnvelopeLimit = 12 * 1024 * 1024; // includes Base64 and DPAPI overhead
    const string Raw = "Orbit/LocalChat/DPAPI/1";
    const string Compressed = Raw + "/br";
    static readonly byte[] RawEntropy = Encoding.UTF8.GetBytes(Raw);
    static readonly byte[] CompressedEntropy = Encoding.UTF8.GetBytes(Compressed);
    static readonly JsonSerializerOptions LocalJson = new() { Encoder = JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All) };

    internal static ChatProfile Load(string path)
    {
        byte[] file;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length is <= 0 or > EnvelopeLimit) throw Damaged();
            file = new byte[checked((int)stream.Length)];
            stream.ReadExactly(file);
        }
        catch (FileNotFoundException) { return ChatProfile.Empty; }

        try
        {
            var reader = new Utf8JsonReader(file);
            if (!reader.Read()) throw Damaged();
            if (reader.TokenType == JsonTokenType.StartObject)
            {
                // Preserve the exact old JSON, including fields from older builds.
                // Verify recovery before atomically replacing the only copy.
                var legacy = Parse(file);
                var envelope = Protect(file);
                var recovered = Unprotect(envelope);
                try
                {
                    if (!recovered.AsSpan().SequenceEqual(file)) throw Damaged();
                }
                finally { CryptographicOperations.ZeroMemory(recovered); }
                ChatIdentity.ReplaceFile(path, envelope);
                return legacy;
            }
            var plain = Unprotect(file);
            try { return Parse(plain); }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        catch (JsonException) { throw Damaged(); }
        catch (CryptographicException ex)
        {
            throw new InvalidDataException("Windows не смогла открыть историю чатов. Войдите в исходный профиль Windows на этом ПК. Если файл повреждён, восстановите его из копии. Orbit оставил данные без изменений.", ex);
        }
        finally { CryptographicOperations.ZeroMemory(file); }
    }

    static InvalidDataException Damaged() =>
        new("Не удалось прочитать профиль чатов. Проверьте версию Orbit и целостность файла. Данные не изменены.");

    static ChatProfile Parse(byte[] bytes) =>
        bytes.Length is > 0 and <= MaximumBytes && JsonSerializer.Deserialize<ChatProfile>(bytes)
            is { Name: not null, Contacts: not null, Messages: not null, Groups: not null, Receipts: not null,
                BlockedContacts: not null, Attachments: not null, FileCancellations: not null, RemovedFileCancellations: not null,
                RemovedFileReceipts: not null, DeletedSubmissions: not null, HistoryRevision: >= 0 } loaded &&
        loaded.RoomLinks is { Length: <= 512 } && loaded.RoomLinks.All(x => x is { Room: not null, Member: not null, Contact: not null }) &&
        loaded.Contacts.All(c => c is { Id: not null, Name: not null, Routes: not null } &&
            c.Routes.All(r => r is { Address: not null })) &&
        loaded.Messages.All(m => m is { Peer: not null, Text: not null, PendingRecipients: not null } &&
            !m.PendingRecipients.Contains(null)) &&
        loaded.Groups.All(g => g is { Name: not null, Owner: not null, Members: not null } &&
            !g.Members.Contains(null)) &&
        loaded.Attachments.All(f => f is { Peer: not null, Name: not null, Digest: not null }) &&
        loaded.BlockedContacts.All(c => c is { Id: not null, Name: not null }) &&
        Valid(loaded.Receipts) && Valid(loaded.FileCancellations) &&
        Valid(loaded.RemovedFileCancellations) && Valid(loaded.RemovedFileReceipts)
            ? loaded : throw Damaged();

    static bool Valid(ChatReceipt[] entries) => entries.All(r => r is { Peer: not null });

    internal static void Save(string path, ChatProfile profile)
    {
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(profile, LocalJson);
        try { ChatIdentity.ReplaceFile(path, Protect(plain)); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    static byte[] Protect(byte[] plain)
    {
        if (plain.Length > MaximumBytes)
            throw new InvalidDataException("История чатов превышает 8 МБ. Предыдущий профиль сохранён.");
        byte[]? compressed = plain.Length >= 16384 ? Compress(plain) : null;
        try
        {
            var encrypted = ProtectedData.Protect(compressed ?? plain, compressed == null ? RawEntropy : CompressedEntropy,
                DataProtectionScope.CurrentUser);
            var file = JsonSerializer.SerializeToUtf8Bytes(new object[] { compressed == null ? Raw : Compressed, encrypted });
            if (file.Length > EnvelopeLimit) throw Damaged();
            return file;
        }
        catch (CryptographicException ex)
        {
            throw new IOException("Windows не смогла защитить историю чатов. Предыдущий профиль сохранён.", ex);
        }
        finally { if (compressed != null) CryptographicOperations.ZeroMemory(compressed); }
    }

    static byte[] Unprotect(byte[] file)
    {
        var reader = new Utf8JsonReader(file);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray ||
            !reader.Read() || reader.TokenType != JsonTokenType.String) throw Damaged();
        bool compressed = reader.ValueTextEquals(Compressed);
        if ((!compressed && !reader.ValueTextEquals(Raw)) ||
            !reader.Read() || reader.TokenType != JsonTokenType.String ||
            !reader.TryGetBytesFromBase64(out var encrypted) || encrypted.Length == 0 ||
            !reader.Read() || reader.TokenType != JsonTokenType.EndArray || reader.Read()) throw Damaged();
        var data = ProtectedData.Unprotect(encrypted, compressed ? CompressedEntropy : RawEntropy, DataProtectionScope.CurrentUser);
        if (!compressed) return data;
        try
        {
            if (data.Length <= sizeof(int)) throw Damaged();
            int size = BinaryPrimitives.ReadInt32LittleEndian(data);
            if (size is <= 0 or > MaximumBytes) throw Damaged();
            var plain = new byte[size];
            using var decoder = new BrotliDecoder();
            if (decoder.Decompress(data.AsSpan(sizeof(int)), plain, out int used, out int produced) == OperationStatus.Done &&
                used == data.Length - sizeof(int) && produced == size) return plain;
            CryptographicOperations.ZeroMemory(plain);
            throw Damaged();
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    // Only keep the compressed representation if it is smaller. The length
    // field is inside DPAPI protection and checked before any allocation.
    static byte[]? Compress(byte[] plain)
    {
        var scratch = ArrayPool<byte>.Shared.Rent(plain.Length);
        try
        {
            BinaryPrimitives.WriteInt32LittleEndian(scratch, plain.Length);
            if (!BrotliEncoder.TryCompress(plain, scratch.AsSpan(sizeof(int), plain.Length - sizeof(int) - 1),
                    out int written, quality: 1, window: 20)) return null;
            return scratch.AsSpan(0, written + sizeof(int)).ToArray();
        }
        finally { ArrayPool<byte>.Shared.Return(scratch, clearArray: true); }
    }
}
