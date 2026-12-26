package dev.orbit.launcher.mobile;

import org.json.JSONObject;

import java.security.MessageDigest;
import java.util.Locale;

final class LanAttachment {
    static final String PHOTO_NAME = "Фото.jpg";
    static final int QUEUED = -1, OFFERED = 0, ACCEPTED = 1, COMPLETE = 2, DECLINED = 3, CANCELLED = 4, FAILED = 5;

    final long message;
    final String id, peer, chat, caption, digest, group;
    final long length;
    final int state;
    enum Kind { PHOTO, VOICE, AUDIO, FILE }

    final Kind kind;
    final String name, documentKey;

    LanAttachment(long message, String id, String peer, String chat, String caption, String digest, String group,
                  long length, int state, boolean voice, String audioName, String fileName, String documentKey) {
        this.message = message;
        this.id = id;
        this.peer = peer;
        this.chat = chat;
        this.caption = caption;
        this.digest = digest;
        this.group = group;
        this.length = length;
        this.state = state;
        this.kind = kind(voice, audioName, fileName);
        this.name = fileName != null ? fileName : audioName != null ? audioName : voice ? ChatVoiceClip.NAME : PHOTO_NAME;
        this.documentKey = documentKey;
    }

    static Kind kind(boolean voice, String audioName, String fileName) {
        return fileName != null ? Kind.FILE : audioName != null ? Kind.AUDIO : voice ? Kind.VOICE : Kind.PHOTO;
    }

    static boolean validSize(long length, Kind kind) {
        switch (kind) {
            case VOICE: return ChatVoiceClip.validSize(length);
            case AUDIO: return length >= 12 && length <= ChatAudioDraft.MAX_BYTES;
            case FILE: return ChatFileDraft.validSize(length);
            default: return length >= 128 && length <= OrbitLink.MAX_PHOTO_BYTES;
        }
    }

    static String digest(byte[] bytes) throws Exception {
        return hexDigest(MessageDigest.getInstance("SHA-256").digest(bytes));
    }

    static String hexDigest(byte[] digest) {
        char[] result = new char[digest.length * 2];
        String hex = "0123456789ABCDEF";
        for (int i = 0; i < digest.length; i++) {
            result[i * 2] = hex.charAt((digest[i] & 255) >>> 4);
            result[i * 2 + 1] = hex.charAt(digest[i] & 15);
        }
        return new String(result);
    }

    static String caption(JSONObject frame) { return frame.isNull("Text") ? "" : frame.optString("Text").trim(); }

    static String offeredDigest(JSONObject packet) {
        String digest = packet.optString("Digest").toUpperCase(Locale.ROOT);
        return digest.matches("[0-9A-F]{64}") ? digest : null;
    }

    static JSONObject packet(String id, int state, long offset) throws Exception {
        return new JSONObject().put("Id", id).put("State", state).put("Offset", offset);
    }

    static String label(int state) {
        switch (state) {
            case OFFERED: return "offered";
            case ACCEPTED: return "accepted";
            case COMPLETE: return "complete";
            case DECLINED: return "declined";
            case CANCELLED: return "cancelled";
            case FAILED: return "failed";
            default: return "queued";
        }
    }
}
