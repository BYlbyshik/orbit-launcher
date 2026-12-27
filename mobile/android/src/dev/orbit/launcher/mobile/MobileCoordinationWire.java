package dev.orbit.launcher.mobile;

import org.json.JSONObject;

import java.nio.charset.StandardCharsets;
import java.security.SecureRandom;
import java.util.Arrays;
import java.util.Base64;
import java.util.UUID;
import java.util.regex.Pattern;

import javax.crypto.Cipher;
import javax.crypto.spec.GCMParameterSpec;
import javax.crypto.spec.SecretKeySpec;

/** Windows CoordinationBinding and CoordinationPeer, independent of the UI
 * and Telegram API. Never include a bot token in either wire representation. */
final class MobileCoordinationWire {
    private static final SecureRandom rng = new SecureRandom();
    private static final String PREFIX = "ORBIT1.";
    private static final Pattern ID = Pattern.compile("[a-fA-F0-9]{24}");
    private static final Pattern NONCE = Pattern.compile("[a-fA-F0-9]{32}");
    static String run() { return UUID.randomUUID().toString().replace("-", ""); }
    static boolean id(String s) { return s != null && ID.matcher(s).matches(); }
    static boolean nonce(String s) { return s != null && NONCE.matcher(s).matches(); }

    static final class Binding {
        final long bot;
        final String username, key, nonce, ack;
        private Binding(long bot, String username, String key, String nonce, String ack) {
            if (bot < 1 || bot >= (1L << 52) || !username.matches("[a-zA-Z0-9_]{5,32}")
                    || key.length() != 44 || Base64.getDecoder().decode(key).length != 32
                    || !nonce(nonce) || !ack.isEmpty() && !nonce(ack)) throw new IllegalArgumentException();
            this.bot = bot;
            this.username = username;
            this.key = key;
            this.nonce = nonce;
            this.ack = ack;
        }
        static Binding create(long id, String name) {
            byte[] secret = new byte[32];
            rng.nextBytes(secret);
            try { return new Binding(id, name, Base64.getEncoder().encodeToString(secret), run(), ""); }
            finally { Arrays.fill(secret, (byte)0); }
        }
        String encode(String echo) {
            if (!echo.isEmpty() && !nonce(echo)) throw new IllegalArgumentException();
            // The desktop parser verifies canonical System.Text.Json bytes,
            // including property order, escaped '+' and unescaped '/'.
            String json = "{\"Bot\":" + bot + ",\"Username\":\"" + username + "\",\"Key\":\""
                    + key.replace("+","\\u002B") + "\",\"Nonce\":\"" + nonce + "\",\"Ack\":\"" + echo + "\"}";
            return Base64.getUrlEncoder().withoutPadding().encodeToString(json.getBytes(StandardCharsets.US_ASCII));
        }
        static Binding read(String wire) {
            if (wire == null || wire.length() <= 32 || wire.length() > 512) return null;
            try {
                var j = new JSONObject(new String(Base64.getUrlDecoder().decode(wire), StandardCharsets.UTF_8));
                var b = new Binding(j.getLong("Bot"), j.getString("Username"), j.getString("Key"),
                        j.getString("Nonce"), j.getString("Ack"));
                return b.encode(b.ack).equals(wire) ? b : null;
            } catch (Exception bad) { return null; }
        }
    }

    static boolean valid(String kind, String data) {
        if (kind == null || data == null) return false;
        switch (kind) {
            case "knock": return data.isEmpty();
            case "compare": return data.length() >= 8 && data.length() <= 80 && data.chars().noneMatch(Character::isISOControl);
            case "offer":
            case "answer":
                return data.length() > 8 && data.length() <= 28000 &&
                        data.startsWith(kind.equals("offer") ? "OG3." : "GA3.") && NetworkSignal.validWire(data.substring(4));
            default: return false;
        }
    }

    private static Cipher cipher(int mode, String room, String from, String to, Binding source, Binding target, byte[] iv)
            throws Exception {
        if (!id(room) || !id(from) || !id(to) || from.equals(to) || source.bot == target.bot)
            throw new IllegalArgumentException();
        var result = Cipher.getInstance("AES/GCM/NoPadding");
        byte[] raw = Base64.getDecoder().decode(source.key);
        try {
            result.init(mode, new SecretKeySpec(raw, "AES"), new GCMParameterSpec(128, iv));
            String context = "Orbit network coordination/1/" + room + "/" + from + "/" + to + "/" + source.bot + "/" + target.bot;
            result.updateAAD(context.getBytes(StandardCharsets.US_ASCII));
            return result;
        } finally { Arrays.fill(raw, (byte)0); }
    }

    static String seal(String room, String from, String to, Binding local, Binding remote,
                       String kind, String run, String data, long time, long sequence) throws Exception {
        if (!valid(kind, data) || !nonce(run) || sequence <= 0) throw new IllegalArgumentException();
        byte[] clear = new JSONObject().put("Kind",kind).put("Attempt",run).put("Data",data)
                .put("Time",time).put("Sequence",sequence).toString().getBytes(StandardCharsets.UTF_8);
        if (clear.length > 72000) throw new IllegalArgumentException();
        byte[] iv = new byte[12], boxed = new byte[clear.length + 28];
        rng.nextBytes(iv);
        try {
            var aes = cipher(Cipher.ENCRYPT_MODE,room,from,to,local,remote,iv);
            System.arraycopy(iv,0,boxed,0,12);
            // JCA appends the tag. CoordinationPeer places it before the ciphertext.
            byte[] encrypted = aes.doFinal(clear);
            System.arraycopy(encrypted,clear.length,boxed,12,16);
            System.arraycopy(encrypted,0,boxed,28,clear.length);
            return PREFIX + Base64.getEncoder().encodeToString(boxed);
        } finally { Arrays.fill(clear, (byte)0); }
    }

    static JSONObject open(String room, String self, String member, Binding local, Binding remote,
                           long sender, String text, long now, long received) {
        if (sender != remote.bot || text == null || text.length() <= 45 || text.length() > 98304 ||
                !text.startsWith(PREFIX)) return null;
        try {
            byte[] box = Base64.getDecoder().decode(text.substring(PREFIX.length()));
            if (box.length < 29 || box.length > 72028) return null;
            var aes = cipher(Cipher.DECRYPT_MODE,room,member,self,remote,local,Arrays.copyOf(box,12));
            byte[] encrypted = new byte[box.length-12];
            System.arraycopy(box,28,encrypted,0,box.length-28);
            System.arraycopy(box,12,encrypted,box.length-28,16);
            byte[] clear = aes.doFinal(encrypted);
            try {
                var j = new JSONObject(new String(clear, StandardCharsets.UTF_8));
                long time = j.getLong("Time");
                if (!(j.opt("Sequence") instanceof Number) || j.getLong("Sequence") <= received ||
                        time < now-180 || time > now+30 || !nonce(j.optString("Attempt")) ||
                        !(j.opt("Data") instanceof String) || !valid(j.optString("Kind"), j.getString("Data"))) return null;
                return j;
            } finally { Arrays.fill(clear, (byte)0); }
        } catch (Exception bad) { return null; }
    }
}
