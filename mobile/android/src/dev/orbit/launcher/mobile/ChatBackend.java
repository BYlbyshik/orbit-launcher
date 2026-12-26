package dev.orbit.launcher.mobile;

import org.json.JSONObject;

import java.io.OutputStream;
import java.util.List;

interface ChatBackend {
    JSONObject chats(int start) throws Exception;
    JSONObject messages(String chat, String before) throws Exception;
    JSONObject sendText(String chat, String text, String requestId) throws Exception;
    JSONObject markRead(String chat, List<String> seen) throws Exception;
    JSONObject deleteMessage(String chat, String key) throws Exception;

    JSONObject sendPhoto(String chat, String text, String requestId, byte[] image) throws Exception;
    JSONObject decidePhoto(String chat, String photo, boolean accept) throws Exception;
    MediaReply viewPhoto(String chat, String photo) throws Exception;

    JSONObject sendSound(String chat, String text, String requestId, byte[] bytes, String name) throws Exception;
    JSONObject decideSound(String chat, String id, boolean accept, boolean audio) throws Exception;
    MediaReply viewSound(String chat, String id, boolean audio) throws Exception;

    JSONObject sendFile(String chat, String text, String requestId, ChatFileDraft file) throws Exception;
    JSONObject decideFile(String chat, String id, boolean accept) throws Exception;
    JSONObject downloadFile(String chat, String id, long expectedLength, OutputStream destination) throws Exception;

    final class MediaReply {
        final JSONObject status;
        final byte[] bytes;

        MediaReply(JSONObject status, byte[] bytes) {
            this.status = status;
            this.bytes = bytes;
        }
    }
}
