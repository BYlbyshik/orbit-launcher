package dev.orbit.launcher.mobile;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.io.IOException;
import java.io.FileInputStream;
import java.io.OutputStream;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.security.SecureRandom;
import java.security.cert.CertificateException;
import java.security.cert.X509Certificate;
import java.util.ArrayList;
import java.util.Base64;
import java.util.List;
import java.util.UUID;
import java.util.function.LongConsumer;

import javax.net.ssl.SSLContext;
import javax.net.ssl.SSLSocket;
import javax.net.ssl.TrustManager;
import javax.net.ssl.X509TrustManager;

final class OrbitLink implements ChatBackend {
    private static final String PREFIX = "orbit-mobile1:";
    private static final char[] HEX = "0123456789ABCDEF".toCharArray();
    private static final SecureRandom RANDOM = new SecureRandom();

    final String host;
    final int port;
    final String pin;
    final String device;
    final String key;
    final String invite;
    final String chatGrant;

    private OrbitLink(String host, int port, String pin, String device, String key, String invite) {
        this(host, port, pin, device, key, invite, "");
    }

    private OrbitLink(String host, int port, String pin, String device, String key, String invite, String chatGrant) {
        this.host = host;
        this.port = port;
        this.pin = pin;
        this.device = device;
        this.key = key;
        this.invite = invite;
        this.chatGrant = chatGrant;
    }

    // Keep an immutable authorization snapshot for the lifetime of a chat screen.
    // Calls and the remote panel continue to use their existing connection.
    OrbitLink forChats(JSONObject panel) {
        return new OrbitLink(host, port, pin, device, key, null, grantOf(panel));
    }

    static String grantOf(JSONObject panel) {
        // Existing Windows pairings predate grants and migrate to Guid.Empty.
        return panel.optString("chatGrant", "00000000-0000-0000-0000-000000000000");
    }

    private static final class Invitation {
        final String host, pin, token;
        final int port;

        Invitation(JSONObject value) throws Exception {
            host = address(value.getString("host"));
            port = OrbitLink.port(value.getInt("port"));
            pin = OrbitLink.pin(value.getString("pin"));
            token = value.getString("invite");
            if (!isHex(token)) throw new IOException("Код привязки повреждён.");
        }
    }

    private static Invitation readInvitation(String input) throws Exception {
        String code = input.trim();
        if (code.length() > 900 || !code.startsWith(PREFIX)) throw new IOException("Нужен код из настроек Orbit на ПК.");
        return new Invitation(new JSONObject(new String(Base64.getDecoder().decode(code.substring(PREFIX.length())),
                StandardCharsets.UTF_8)));
    }

    static boolean isPairCode(String input) {
        try { readInvitation(input); return true; }
        catch (Exception unreadable) { return false; }
    }

    static OrbitLink invite(String input, String device) throws Exception {
        var invite = readInvitation(input);
        byte[] key = new byte[32];
        RANDOM.nextBytes(key);
        return new OrbitLink(invite.host, invite.port, invite.pin,
                UUID.fromString(device).toString(), hexadecimal(key), invite.token);
    }

    static OrbitLink restore(JSONObject state, String device) throws Exception {
        String key = state.getString("key");
        if (!isHex(key)) throw new IOException("Сохранённая привязка повреждена.");
        return new OrbitLink(address(state.getString("host")), port(state.getInt("port")), pin(state.getString("pin")),
                UUID.fromString(device).toString(), key, null);
    }

    JSONObject persisted() throws Exception {
        return new JSONObject().put("host", host).put("port", port).put("pin", pin).put("key", key);
    }

    OrbitLink withAddress(String newHost, int newPort) throws IOException {
        return new OrbitLink(address(newHost), port(newPort), pin, device, key, null);
    }

    JSONObject begin(String name) throws Exception {
        return request("begin", new JSONObject().put("invite", invite).put("name", name));
    }

    JSONObject pairStatus() throws Exception { return request("pair", new JSONObject()); }
    // Measured on the UI thread, handed to the network thread as an immutable snapshot.
    // Only include orientations actually seen on the paired device.
    static final class PanelSize {
        private static final class Viewport {
            final int width, height, density;
            Viewport(int width, int height, int density) {
                this.width = width;
                this.height = height;
                this.density = density;
            }
        }

        private final Viewport portrait, landscape;
        private final int override;

        PanelSize() { this(null, null, 0); }

        private PanelSize(Viewport portrait, Viewport landscape, int override) {
            this.portrait = portrait;
            this.landscape = landscape;
            this.override = override;
        }

        PanelSize measured(boolean wide, int width, int height, int density, int scale) {
            var old = wide ? landscape : portrait;
            if (old != null && old.width == width && old.height == height && old.density == density && scale == override) return this;
            var size = new Viewport(width, height, density);
            return new PanelSize(wide ? portrait : size, wide ? size : landscape, scale);
        }

        private void write(JSONObject data, String name, Viewport size) throws Exception {
            if (size == null) return;
            data.put(name + "WidthPx", size.width).put(name + "HeightPx", size.height)
                .put(name + "DensityDpi", size.density).put(name + "Scale", override);
        }

        private JSONObject data() throws Exception {
            var data = new JSONObject();
            write(data, "portrait", portrait);
            write(data, "landscape", landscape);
            return data;
        }
    }

    JSONObject panel(PanelSize size) throws Exception { return request("panel", size.data()); }
    JSONObject panel(Socket connection) throws Exception {
        return exchange("panel", new JSONObject(), null, null, connection, 2200).status;
    }

    byte[] beaconVerifier() throws java.security.NoSuchAlgorithmException {
        byte[] secret = hexBytes(key);
        try { return MessageDigest.getInstance("SHA-256").digest(secret); }
        finally { java.util.Arrays.fill(secret, (byte) 0); }
    }

    JSONObject presence(String revision, String gameRevision, Socket connection, PanelSize size) throws Exception {
        return revision == null
                ? exchange("presence", size.data(), null, null, connection, 4200).status
                : exchange("panel-watch", size.data().put("panelRevision", revision)
                    .put("gameRevision", gameRevision), null, null, connection, 26000).status;
    }

    JSONObject metrics(boolean landscape, Socket connection) throws Exception {
        return exchange("metrics", new JSONObject().put("landscape", landscape), null, null, connection, 4200).status;
    }

    JSONObject callStatus(String call, String audioRevision) throws Exception {
        return request("call-status", new JSONObject().put("callId", call).put("audioRevision", audioRevision));
    }

    JSONObject watchCall(String revision, Socket connection) throws Exception {
        return exchange("call-watch", new JSONObject().put("callRevision", revision), null, null, connection, 30000).status;
    }

    JSONObject music(String source, String track, String command, long position, String artwork, String previousSource) throws Exception {
        return request("music", new JSONObject().put("music", new JSONObject()
                .put("source", source).put("track", track).put("action", command)
                .put("position", position).put("artwork", artwork).put("previousSource", previousSource)));
    }

    JSONObject voice(String kind, String call, String bridge, String sdp, boolean video,
                     boolean camera, boolean viewing, boolean screen) throws Exception {
        return voice(kind, call, bridge, sdp, video, camera, viewing, screen, null);
    }

    JSONObject voice(String kind, String call, String bridge, String sdp, boolean video,
                     boolean camera, boolean viewing, boolean screen, JSONObject volumes) throws Exception {
        return voice(kind, call, bridge, sdp, video, camera, viewing, screen, volumes, false, false);
    }

    JSONObject voice(String kind, String call, String bridge, String sdp, boolean video,
                     boolean camera, boolean viewing, boolean screen, JSONObject volumes, boolean screenAudio,
                     boolean screenDemand) throws Exception {
        var fields = new JSONObject().put("callId", call).put("bridge", bridge);
        if (volumes != null) fields.put("voiceVolumes", volumes);
        if (sdp != null) fields.put("sdp", sdp).put("video", video).put("screen", screen)
                .put("screenAudio", screenAudio).put("screenDemand", screenDemand);
        if ("voice-video".equals(kind)) fields.put("camera", camera).put("viewing", viewing);
        return request(kind, fields);
    }

    JSONObject selectVideo(String call, String bridge, boolean camera, boolean viewing, String target) throws Exception {
        var fields = new JSONObject().put("callId", call).put("bridge", bridge)
                .put("camera", camera).put("viewing", viewing);
        if (viewing && target != null) fields.put("videoTarget", target);
        return request("voice-video", fields);
    }

    JSONObject screenControl(String call, String bridge, int projection, boolean sharing) throws Exception {
        return request("voice-screen", new JSONObject().put("callId", call).put("bridge", bridge)
                .put("projection", projection).put("screen", sharing));
    }

    JSONObject callControl(String kind, String call, String conversation, boolean muted) throws Exception {
        return callControl(kind, call, conversation, muted, null);
    }

    JSONObject callControl(String kind, String call, String conversation, boolean muted, String audioRevision) throws Exception {
        var fields = new JSONObject().put("requestId", UUID.randomUUID().toString());
        if (call != null) fields.put("callId", call);
        if (conversation != null) fields.put("conversation", conversation);
        if ("call-mute".equals(kind)) fields.put("muted", muted).put("audioRevision", audioRevision);
        return request(kind, fields);
    }

    @Override public JSONObject chats(int start) throws Exception {
        return request("chat-list", new JSONObject().put("start", start));
    }

    @Override public JSONObject messages(String chat, String before) throws Exception {
        var fields = new JSONObject().put("conversation", chat);
        if (before != null) fields.put("before", before);
        return request("chat-history", fields);
    }

    @Override public JSONObject sendText(String chat, String text, String requestId) throws Exception {
        return request("chat-send", new JSONObject().put("conversation", chat).put("text", text).put("requestId", requestId));
    }

    static final int MAX_PHOTO_BYTES = 2 * 1024 * 1024;

    @Override public JSONObject sendPhoto(String chat, String text, String requestId, byte[] image) throws Exception {
        if (image.length < 128 || image.length > MAX_PHOTO_BYTES) throw new IOException("Недопустимый размер фото.");
        return exchange("chat-photo", new JSONObject().put("conversation", chat).put("text", text)
                .put("requestId", requestId).put("length", image.length), image, null).status;
    }

    @Override public JSONObject decidePhoto(String chat, String photo, boolean accept) throws Exception {
        return request(accept ? "chat-photo-accept" : "chat-photo-decline",
                new JSONObject().put("conversation", chat).put("photoId", photo));
    }

    @Override public MediaReply viewPhoto(String chat, String photo) throws Exception {
        return exchange("chat-photo-view", new JSONObject().put("conversation", chat)
                .put("photoId", photo), null, "photo");
    }

    @Override public JSONObject sendSound(String chat, String text, String requestId, byte[] bytes, String name) throws Exception {
        if (name == null ? !ChatVoiceClip.valid(bytes) : !ChatAudioDraft.valid(name, bytes))
            throw new IOException("Недопустимый аудиофайл.");
        var fields = new JSONObject().put("conversation", chat).put("text", text).put("requestId", requestId)
                .put("length", bytes.length).put("media", name == null ? "voice" : "audio");
        if (name != null) fields.put("fileName", name);
        return exchange("chat-sound", fields, bytes, null).status;
    }

    @Override public JSONObject decideSound(String chat, String id, boolean accept, boolean audio) throws Exception {
        return request(accept ? "chat-sound-accept" : "chat-sound-decline", soundFields(chat, id, audio));
    }

    @Override public MediaReply viewSound(String chat, String id, boolean audio) throws Exception {
        return exchange("chat-sound-view", soundFields(chat, id, audio), null, "sound");
    }

    private static JSONObject soundFields(String chat, String id, boolean audio) throws Exception {
        return new JSONObject().put("conversation", chat).put("mediaId", id).put("media", audio ? "audio" : "voice");
    }

    @Override public JSONObject sendFile(String chat, String text, String requestId, ChatFileDraft file) throws Exception {
        return sendFile(chat, text, requestId, file, ignored -> { });
    }

    // Only one upload runs on the media lane. Closing it must not affect calls, text or downloads.
    private volatile Socket fileSocket;

    void interruptFile() {
        var active = fileSocket;
        if (active != null) try { active.close(); } catch (IOException ignored) { }
    }

    JSONObject sendFile(String chat, String text, String requestId, ChatFileDraft file, LongConsumer progress) throws Exception {
        var fields = new JSONObject().put("conversation", chat).put("text", text).put("requestId", requestId)
                .put("fileName", file.name).put("length", file.length).put("fileDigest", file.digest);
        try (var socket = new Socket()) {
            fileSocket = socket;
            if (Thread.currentThread().isInterrupted()) throw new InterruptedException();
            return exchange("chat-file", fields, null, null, socket, 22000, (in, out, response) -> {
                if (!"upload".equals(response.optString("state"))) return new MediaReply(response, null);
                // Hosts predating file resumption always start at zero.
                long offset = response.has("fileOffset") ? response.getLong("fileOffset") : 0;
                if (offset < 0 || offset > file.length) throw new IllegalStateException("Некорректная позиция файла.");
                try (var source = new FileInputStream(file.source)) {
                    if (source.getChannel().size() != file.length) throw new IllegalStateException("Файл изменился.");
                    source.getChannel().position(offset);
                    progress.accept(offset);
                    long bytes = ChatFileDraft.copy(source, out, file.length - offset, null,
                            count -> progress.accept(offset + count));
                    if (bytes != file.length - offset) throw new IllegalStateException("Файл изменился.");
                }
                out.flush();
                return new MediaReply(readReply(in), null);
            }).status;
        } finally { fileSocket = null; }
    }

    @Override public JSONObject decideFile(String chat, String id, boolean accept) throws Exception {
        return request(accept ? "chat-file-accept" : "chat-file-decline", fileFields(chat, id));
    }

    @Override public JSONObject downloadFile(String chat, String id, long expectedLength, OutputStream destination) throws Exception {
        var download = new FileDownload(destination, expectedLength);
        int failures = 0;
        while (true) {
            long start = download.offset;
            try {
                var fields = fileFields(chat, id).put("fileOffset", start).put("streamFile", true);
                var status = exchange("chat-file-view", fields, null, null, new Socket(), 22000,
                        (in, out, header) -> new MediaReply(download.read(in, header), null)).status;
                if (!"file".equals(status.optString("state"))) return status;
                if (download.offset == expectedLength) break;
                failures = 0;
            } catch (IOException failure) {
                if (download.offset > start) failures = 0;
                if (++failures >= 3 || Thread.currentThread().isInterrupted()) throw failure;
                Thread.sleep(150L * failures);
            }
        }
        if (!LanAttachment.hexDigest(download.hash.digest()).equalsIgnoreCase(download.digest))
            throw new IOException("Полученная копия повреждена.");
        return new JSONObject().put("state", "file");
    }

    private static final class FileDownload {
        private final OutputStream destination;
        private final MessageDigest hash;
        private final long length;
        private long offset;
        private String digest;

        FileDownload(OutputStream destination, long length) throws Exception {
            this.destination = destination;
            this.length = length;
            hash = MessageDigest.getInstance("SHA-256");
        }

        JSONObject read(DataInputStream input, JSONObject header) throws Exception {
            String state = header.optString("state");
            boolean stream = "file-stream".equals(state);
            if (!stream && !"file".equals(state)) return header;
            String receivedDigest = header.getString("fileDigest");
            long receivedLength = header.getLong("fileLength");
            if (digest == null) digest = receivedDigest;
            if (!ChatFileDraft.validSize(length) || length != receivedLength || !digest.equals(receivedDigest) ||
                    offset > length) throw new IOException("Файл на ПК изменился во время передачи.");
            if (stream) {
                var buffer = new byte[65536];
                while (offset < length) {
                    if (Thread.currentThread().isInterrupted()) throw new IOException("Передача прервана.");
                    int bytes = input.read(buffer, 0, (int)Math.min(buffer.length, length - offset));
                    if (bytes < 0) throw new java.io.EOFException("Передача прервана.");
                    write(buffer, bytes);
                }
            } else {
                int bytes = header.getInt("length");
                byte[] part = Base64.getDecoder().decode(header.getString("fileData"));
                if (bytes < 0 || bytes > 64 * 1024 || part.length != bytes ||
                        bytes > length - offset || bytes == 0 && offset < length)
                    throw new IOException("Получена неполная часть файла.");
                write(part, bytes);
            }
            return header.put("state", "file");
        }

        private void write(byte[] buffer, int bytes) {
            try { destination.write(buffer, 0, bytes); }
            catch (IOException error) { throw new java.io.UncheckedIOException("Не удалось сохранить файл.", error); }
            hash.update(buffer, 0, bytes);
            offset += bytes;
        }
    }

    private static JSONObject fileFields(String chat, String id) throws Exception {
        return new JSONObject().put("conversation", chat).put("mediaId", id);
    }

    byte[] wallpaper(String id) throws Exception {
        return exchange("wallpaper", new JSONObject().put("wallpaperId", id), null, "wallpaper").bytes;
    }

    @Override public JSONObject deleteMessage(String chat, String key) throws Exception {
        return request("chat-delete", new JSONObject().put("conversation", chat).put("messageKey", key));
    }

    @Override public JSONObject markRead(String chat, java.util.List<String> seen) throws Exception {
        return request("chat-read", new JSONObject().put("conversation", chat).put("seen", new JSONArray(seen)));
    }

    JSONObject launch(String shortcut, String resumeRevision) throws Exception {
        // A hidden window can require a trip through Explorer. Wait for the
        // PC's seven-second command budget without retrying a possible launch.
        return exchange("launch", new JSONObject().put("shortcut", UUID.fromString(shortcut).toString())
                .put("gameRevision", resumeRevision).put("requestId", UUID.randomUUID().toString()),
                null, null, new Socket(), 8200).status;
    }

    private JSONObject request(String kind, JSONObject data) throws Exception {
        return exchange(kind, data, null, null).status;
    }

    private MediaReply exchange(String kind, JSONObject data, byte[] upload, String download) throws Exception {
        return exchange(kind, data, upload, download, new Socket(), upload != null || download != null ? 22000 : 4200);
    }

    private MediaReply exchange(String kind, JSONObject data, byte[] upload, String download, Socket connection, int timeout) throws Exception {
        return exchange(kind, data, upload, download, connection, timeout, null);
    }

    byte[][] panelIcons(String revision, String[] ids, Socket connection) throws Exception {
        if (ids.length < 1 || ids.length > 6) throw new IOException("Invalid icon batch");
        var data = new JSONObject().put("panelRevision", revision)
                .put("iconIds", new JSONArray(java.util.Arrays.asList(ids)));
        var result = new byte[ids.length][];
        exchange("panel-icons", data, null, null, connection, 5500, (in, out, header) -> {
            JSONArray lengths = header.optJSONArray("iconLengths");
            if (!"icons".equals(header.optString("state")) || lengths == null || lengths.length() != ids.length)
                throw new IOException("Icon batch unavailable");
            for (int i = 0; i < ids.length; i++) {
                int length = lengths.optInt(i);
                if (length < 32 || length > 270336) throw new IOException("Invalid PNG size");
                result[i] = new byte[length];
                in.readFully(result[i]);
            }
            return new MediaReply(header, null);
        });
        return result;
    }

    static boolean matchesIcon(byte[] data, String hash) throws Exception {
        return hash.equals(hexadecimal(MessageDigest.getInstance("SHA-256").digest(data)));
    }

    private interface FileExchange {
        MediaReply transfer(DataInputStream in, DataOutputStream out, JSONObject response) throws Exception;
    }

    private MediaReply exchange(String kind, JSONObject data, byte[] upload, String download, Socket connection, int timeout,
                                FileExchange file) throws Exception {
        if (!chatGrant.isEmpty() && kind.startsWith("chat-")) data.put("chatGrant", chatGrant);
        String message = data.put("version", 1).put("kind", kind).put("device", device)
                .put("key", key).toString();
        var context = SSLContext.getInstance("TLS");
        final byte[] fingerprint = hexBytes(pin);
        context.init(null, new TrustManager[] { new X509TrustManager() {
            @Override public X509Certificate[] getAcceptedIssuers() { return new X509Certificate[0]; }

            @Override public void checkClientTrusted(X509Certificate[] chain, String type) throws CertificateException {
                throw new CertificateException("Client certificates are not used by the assistant");
            }

            @Override public void checkServerTrusted(X509Certificate[] chain, String type) throws CertificateException {
                if (chain == null || chain.length == 0) throw new CertificateException("Missing Orbit certificate");
                chain[0].checkValidity();
                try {
                    byte[] received = MessageDigest.getInstance("SHA-256").digest(chain[0].getEncoded());
                    if (!MessageDigest.isEqual(fingerprint, received)) throw new CertificateException("Orbit certificate changed");
                } catch (java.security.NoSuchAlgorithmException failure) {
                    throw new CertificateException(failure);
                }
            }
        } }, null);
        try (Socket transport = connection) {
            transport.connect(new InetSocketAddress(host, port), 3500);
            try (var tls = (SSLSocket) context.getSocketFactory().createSocket(transport, host, port, true)) {
                List<String> protocols = new ArrayList<>();
                for (String protocol : tls.getSupportedProtocols())
                    if ("TLSv1.2".equals(protocol) || "TLSv1.3".equals(protocol)) protocols.add(protocol);
                tls.setEnabledProtocols(protocols.toArray(new String[0]));
                tls.setSoTimeout(timeout);
                tls.startHandshake();
                var out = new DataOutputStream(tls.getOutputStream());
                OrbitFrames.ASSISTANT_REQUEST.write(out, message);

                var in = new DataInputStream(tls.getInputStream());
                JSONObject response = readReply(in);
                if (file != null) return file.transfer(in, out, response);
                if (upload != null && "upload".equals(response.optString("state"))) {
                    out.write(upload);
                    out.flush();
                    response = readReply(in);
                }
                byte[] body = null;
                if (download != null && download.equals(response.optString("state"))) {
                    int length = response.getInt("length");
                    int limit = "sound".equals(download) ? ChatAudioDraft.MAX_BYTES :
                            "wallpaper".equals(download) ? 768 * 1024 : MAX_PHOTO_BYTES;
                    int minimum = "sound".equals(download) ? 12 : 128;
                    if (length < minimum || length > limit) throw new IOException("Неверный размер вложения.");
                    body = new byte[length];
                    in.readFully(body);
                }
                return new MediaReply(response, body);
            }
        }
    }

    private static JSONObject readReply(DataInputStream in) throws Exception {
        return new JSONObject(OrbitFrames.ASSISTANT_REPLY.read(in));
    }

    private static String address(String text) throws IOException {
        String selected = text.trim();
        String[] parts = selected.split("\\.", -1);
        if (parts.length != 4) throw new IOException("Введите IPv4-адрес компьютера.");
        var normalized = new StringBuilder();
        for (String part : parts) {
            if (!part.matches("[0-9]{1,3}") || Integer.parseInt(part) > 255)
                throw new IOException("Введите IPv4-адрес компьютера.");
            if (normalized.length() > 0) normalized.append('.');
            normalized.append(Integer.parseInt(part));
        }
        return normalized.toString();
    }

    private static int port(int port) throws IOException {
        if (port < 1024 || port > 65535) throw new IOException("Неверный порт подключения.");
        return port;
    }

    private static String pin(String value) throws IOException {
        if (!isHex(value)) throw new IOException("В коде подключения отсутствует сертификат ПК.");
        return value;
    }

    private static boolean isHex(String value) { return value != null && value.matches("[0-9a-fA-F]{64}"); }

    private static byte[] hexBytes(String value) {
        byte[] bytes = new byte[value.length() / 2];
        for (int i = 0; i < bytes.length; i++) bytes[i] = (byte)Integer.parseInt(value.substring(i * 2, i * 2 + 2), 16);
        return bytes;
    }

    private static String hexadecimal(byte[] value) {
        char[] chars = new char[value.length * 2];
        for (int i = 0; i < value.length; i++) {
            chars[i * 2] = HEX[(value[i] & 0xFF) >>> 4];
            chars[i * 2 + 1] = HEX[value[i] & 0xF];
        }
        return new String(chars);
    }
}
