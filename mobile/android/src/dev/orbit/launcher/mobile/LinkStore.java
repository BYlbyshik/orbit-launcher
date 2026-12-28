package dev.orbit.launcher.mobile;

import android.content.Context;
import android.content.SharedPreferences;
import android.security.keystore.KeyGenParameterSpec;
import android.security.keystore.KeyProperties;

import org.json.JSONObject;

import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.security.KeyStore;
import java.util.Base64;
import java.util.UUID;
import java.util.function.BooleanSupplier;

import javax.crypto.Cipher;
import javax.crypto.KeyGenerator;
import javax.crypto.SecretKey;
import javax.crypto.spec.GCMParameterSpec;

final class LinkStore {
    private static final String ALIAS = "orbit.mobile.assistant";
    // A worker from a destroyed Activity may still finish after its replacement
    // has forgotten the PC. Serialize only the final preference edits.
    private static final Lifecycle writes = new Lifecycle();
    private final SharedPreferences preferences;

    static final class Lifecycle {
        private long revision;

        synchronized long ticket() { return revision; }

        synchronized void save(long ticket, BooleanSupplier commit) throws IOException {
            if (ticket != revision) throw new IOException("Привязка уже отменена.");
            if (!commit.getAsBoolean()) throw new IOException("Не удалось сохранить подключение.");
        }

        synchronized void forget(Runnable remove) {
            revision++;
            remove.run();
        }
    }

    LinkStore(Context context) {
        preferences = context.getSharedPreferences("assistant", Context.MODE_PRIVATE);
    }

    static boolean hasPairing(Context context) {
        var saved = context.getSharedPreferences("assistant", Context.MODE_PRIVATE);
        return saved.contains("connection") && saved.contains("iv");
    }

    String device() {
        String id = preferences.getString("id", null);
        if (id == null) {
            id = UUID.randomUUID().toString();
            preferences.edit().putString("id", id).apply();
        }
        return id;
    }

    OrbitLink load() throws Exception {
        String encrypted = preferences.getString("connection", null);
        String iv = preferences.getString("iv", null);
        if (encrypted == null || iv == null) return null;
        Cipher cipher = Cipher.getInstance("AES/GCM/NoPadding");
        cipher.init(Cipher.DECRYPT_MODE, key(false),
                new GCMParameterSpec(128, Base64.getDecoder().decode(iv)));
        byte[] bytes = cipher.doFinal(Base64.getDecoder().decode(encrypted));
        return OrbitLink.restore(new JSONObject(new String(bytes, StandardCharsets.UTF_8)), device());
    }

    long saveTicket() { return writes.ticket(); }

    void save(OrbitLink link, long ticket) throws Exception {
        Cipher cipher = Cipher.getInstance("AES/GCM/NoPadding");
        cipher.init(Cipher.ENCRYPT_MODE, key(true));
        byte[] encrypted = cipher.doFinal(link.persisted().toString().getBytes(StandardCharsets.UTF_8));
        var editor = preferences.edit().putString("connection", Base64.getEncoder().encodeToString(encrypted))
                .putString("iv", Base64.getEncoder().encodeToString(cipher.getIV()));
        writes.save(ticket, editor::commit);
    }

    void forget() {
        writes.forget(() -> preferences.edit().remove("connection").remove("iv").apply());
    }

    static SecretKey key(boolean create) throws Exception {
        KeyStore store = KeyStore.getInstance("AndroidKeyStore");
        store.load(null);
        if (store.containsAlias(ALIAS)) return (SecretKey) store.getKey(ALIAS, null);
        if (!create) throw new IOException("Ключ подключения больше недоступен.");
        KeyGenerator generator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore");
        generator.init(new KeyGenParameterSpec.Builder(ALIAS, KeyProperties.PURPOSE_ENCRYPT | KeyProperties.PURPOSE_DECRYPT)
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM).setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                .setKeySize(256).build());
        return generator.generateKey();
    }
}
