package dev.orbit.launcher.mobile;

import dev.orbit.launcher.mobile.LanAttachment.Kind;

import java.nio.file.Files;

// The submitted content has no dependency on the composer, its thumbnail, or a temporary URI.
final class ChatSubmission {
    final String text, name;
    final Kind kind;
    private byte[] inline;
    private ChatFileDraft data;

    ChatSubmission(String text, ChatPhotoDraft photo, byte[] voice, ChatAudioDraft audio, ChatFileDraft file) {
        this.text = text;
        kind = photo != null ? Kind.PHOTO : voice != null ? Kind.VOICE :
                audio != null ? Kind.AUDIO : file != null ? Kind.FILE : null;
        name = audio != null ? audio.name : file != null ? file.name : "";
        inline = photo != null ? photo.jpeg : audio != null ? audio.bytes : voice;
        data = file;
    }

    ChatSubmission(String text, Kind kind, String name, ChatFileDraft data) {
        this.text = text;
        this.kind = kind;
        this.name = name;
        this.data = data;
    }

    boolean hasAttachment() { return kind != null; }
    ChatFileDraft file() { return kind == Kind.FILE ? data : null; }
    ChatFileDraft stored() { return data; }

    void staged(ChatFileDraft blob) {
        data = blob;
        inline = null;
    }

    void discard() { if (data != null) data.discard(); }

    // Only the active inline attachment is brought back into memory. Regular files are streamed.
    byte[] bytes() {
        if (inline != null) return inline;
        try {
            if (data != null && kind != Kind.FILE && LanAttachment.validSize(data.length, kind) &&
                    data.source.length() == data.length) {
                byte[] bytes = Files.readAllBytes(data.source.toPath());
                if (data.digest.equals(LanAttachment.digest(bytes))) return bytes;
            }
        } catch (Exception unreadable) { /* Keep it in the queue for the user's decision. */ }
        throw new IllegalStateException("Не удалось прочитать сохранённое вложение. Прикрепите его заново.");
    }
}
