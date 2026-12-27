package dev.orbit.launcher.mobile;

import android.content.Context;
import android.security.keystore.KeyGenParameterSpec;
import android.security.keystore.KeyProperties;
import android.util.AtomicFile;

import java.io.DataInputStream;
import java.io.File;
import java.io.FileNotFoundException;
import java.io.FileOutputStream;
import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.security.KeyStore;
import java.security.MessageDigest;
import java.util.Base64;

import javax.crypto.Cipher;
import javax.crypto.KeyGenerator;
import javax.crypto.SecretKey;
import javax.crypto.spec.GCMParameterSpec;

/** One authenticated file per network, excluded from device backups.
 * Called from the session worker. Never expose a provider exception to the UI.
 */
final class MobileBotStore {
    private static final String ALIAS = "orbit.mobile.coordination.v1";
    private static final int IV = 12, TAG = 16, MAX = 1024 * 1024;
    private static final Object LOCK = new Object();
    private final Context app;

    MobileBotStore(Context context) { app = context.getApplicationContext(); }

    private AtomicFile file(String slot) throws Exception {
        if (slot == null || slot.isEmpty() || slot.length() > 256) throw new IOException();
        byte[] name = MessageDigest.getInstance("SHA-256").digest(slot.getBytes(StandardCharsets.UTF_8));
        String id = Base64.getUrlEncoder().withoutPadding().encodeToString(name);
        File root = app.getNoBackupFilesDir();
        if (root == null) throw new IOException();
        return new AtomicFile(new File(root, "coord-" + id + ".dat"));
    }

    private static SecretKey key(boolean create) throws Exception {
        KeyStore keys = KeyStore.getInstance("AndroidKeyStore");
        keys.load(null);
        if (keys.containsAlias(ALIAS)) return (SecretKey) keys.getKey(ALIAS, null);
        if (!create) throw new IOException();
        var generator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore");
        generator.init(new KeyGenParameterSpec.Builder(ALIAS,
                KeyProperties.PURPOSE_ENCRYPT | KeyProperties.PURPOSE_DECRYPT)
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                .setRandomizedEncryptionRequired(true).setKeySize(256).build());
        return generator.generateKey();
    }

    private static byte[] readBlob(AtomicFile file) throws IOException {
        try (var stream = file.openRead(); var data = new DataInputStream(stream)) {
            long length = stream.getChannel().size();
            if (length < IV + TAG || length > MAX + IV + TAG) throw new IOException();
            byte[] buffer = new byte[(int)length];
            data.readFully(buffer);
            if (data.read() != -1) throw new IOException();
            return buffer;
        } catch (FileNotFoundException missing) {
            File base = file.getBaseFile();
            if (base.exists() || new File(base.getPath() + ".bak").exists()) throw missing;
            return null;
        }
    }

    byte[] read(String slot) throws IOException {
        synchronized (LOCK) {
            try {
                byte[] blob = readBlob(file(slot));
                if (blob == null) return null;
                Cipher cipher = Cipher.getInstance("AES/GCM/NoPadding");
                cipher.init(Cipher.DECRYPT_MODE, key(false), new GCMParameterSpec(8 * TAG, blob, 0, IV));
                cipher.updateAAD(slot.getBytes(StandardCharsets.UTF_8));
                return cipher.doFinal(blob, IV, blob.length - IV);
            } catch (Exception e) {
                throw new IOException("Не удалось открыть защищённый профиль координации.");
            }
        }
    }

    void write(String slot, byte[] plaintext) throws IOException {
        synchronized (LOCK) {
            try {
                AtomicFile target = file(slot);
                if (plaintext == null || plaintext.length > MAX) throw new IOException();
                Cipher cipher = Cipher.getInstance("AES/GCM/NoPadding");
                cipher.init(Cipher.ENCRYPT_MODE, key(true));
                cipher.updateAAD(slot.getBytes(StandardCharsets.UTF_8));
                byte[] iv = cipher.getIV();
                if (iv == null || iv.length != IV) throw new IOException();
                byte[] blob = new byte[IV + plaintext.length + TAG];
                System.arraycopy(iv, 0, blob, 0, IV);
                int n = cipher.doFinal(plaintext, 0, plaintext.length, blob, IV);
                if (n != blob.length - IV) throw new IOException();
                FileOutputStream out = target.startWrite();
                try {
                    out.write(blob);
                    out.getFD().sync();
                    target.finishWrite(out);
                } catch (Exception e) {
                    target.failWrite(out);
                    throw e;
                }
                // AtomicFile.finishWrite() does not surface every storage error.
                if (!MessageDigest.isEqual(blob, readBlob(target))) throw new IOException();
            } catch (Exception e) {
                throw new IOException("Не удалось сохранить защищённый профиль координации.");
            }
        }
    }

    void remove(String slot) throws IOException {
        synchronized (LOCK) {
            try {
                AtomicFile target = file(slot);
                target.delete();
                if (readBlob(target) != null) throw new IOException();
            } catch (Exception e) {
                throw new IOException("Не удалось удалить профиль координации.");
            }
        }
    }
}
