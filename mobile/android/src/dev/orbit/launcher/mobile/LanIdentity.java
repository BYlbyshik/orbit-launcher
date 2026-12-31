package dev.orbit.launcher.mobile;

import android.security.keystore.KeyGenParameterSpec;
import android.security.keystore.KeyProperties;

import java.net.Socket;
import java.security.GeneralSecurityException;
import java.security.KeyPairGenerator;
import java.security.KeyStore;
import java.security.MessageDigest;
import java.security.Principal;
import java.security.PrivateKey;
import java.security.cert.CertificateException;
import java.security.cert.X509Certificate;
import java.security.spec.ECGenParameterSpec;
import java.util.Arrays;
import java.util.Date;
import java.util.function.Predicate;

import javax.net.ssl.KeyManager;
import javax.net.ssl.SSLContext;
import javax.net.ssl.TrustManager;
import javax.net.ssl.X509KeyManager;
import javax.net.ssl.X509TrustManager;
import javax.security.auth.x500.X500Principal;

final class LanIdentity {
    private static final String ALIAS = "orbit.mobile.local-chat";
    private static final char[] HEX = "0123456789ABCDEF".toCharArray();
    final String id;
    final SSLContext tls;
    private final KeyManager keyManager;
    private final TrustManager trustManager;

    private LanIdentity(KeyStore.PrivateKeyEntry entry, Predicate<String> allowed) throws Exception {
        var own = (X509Certificate) entry.getCertificate();
        id = fingerprint(own);
        var key = entry.getPrivateKey();
        keyManager = new X509KeyManager() {
            @Override public String[] getClientAliases(String kind, Principal[] issuers) {
                return ec(kind) ? new String[] { ALIAS } : null;
            }

            @Override public String chooseClientAlias(String[] kinds, Principal[] issuers, Socket socket) {
                return kinds != null && Arrays.stream(kinds).anyMatch(LanIdentity::ec) ? ALIAS : null;
            }

            @Override public String[] getServerAliases(String kind, Principal[] issuers) {
                return getClientAliases(kind, issuers);
            }

            @Override public String chooseServerAlias(String kind, Principal[] issuers, Socket socket) {
                return ec(kind) ? ALIAS : null;
            }

            @Override public X509Certificate[] getCertificateChain(String alias) {
                return ALIAS.equals(alias) ? new X509Certificate[] { own } : null;
            }

            @Override public PrivateKey getPrivateKey(String alias) { return ALIAS.equals(alias) ? key : null; }
        };
        trustManager = new X509TrustManager() {
            @Override public void checkClientTrusted(X509Certificate[] chain, String authType) throws CertificateException {
                verify(chain, allowed);
            }

            @Override public void checkServerTrusted(X509Certificate[] chain, String authType) throws CertificateException {
                verify(chain, allowed);
            }

            @Override public X509Certificate[] getAcceptedIssuers() { return new X509Certificate[0]; }
        };
        tls = freshContext();
    }

    SSLContext freshContext() throws GeneralSecurityException {
        var context = SSLContext.getInstance("TLS");
        context.init(new KeyManager[] { keyManager }, new TrustManager[] { trustManager }, null);
        return context;
    }

    private static boolean ec(String value) { return value != null && (value.equals("EC") || value.startsWith("EC_")); }

    // Merely opening a network must never create or replace a LAN identity.
    static KeyStore.PrivateKeyEntry existing() throws Exception {
        KeyStore store = KeyStore.getInstance("AndroidKeyStore");
        store.load(null);
        return (KeyStore.PrivateKeyEntry) store.getEntry(ALIAS, null);
    }

    static synchronized LanIdentity open(Predicate<String> allowed) throws Exception {
        KeyStore store = KeyStore.getInstance("AndroidKeyStore");
        store.load(null);
        if (!store.containsAlias(ALIAS)) {
            long now = System.currentTimeMillis();
            var generator = KeyPairGenerator.getInstance(KeyProperties.KEY_ALGORITHM_EC, "AndroidKeyStore");
            generator.initialize(new KeyGenParameterSpec.Builder(ALIAS, KeyProperties.PURPOSE_SIGN | KeyProperties.PURPOSE_VERIFY)
                    .setAlgorithmParameterSpec(new ECGenParameterSpec("secp256r1"))
                    .setDigests(KeyProperties.DIGEST_NONE, KeyProperties.DIGEST_SHA256, KeyProperties.DIGEST_SHA384, KeyProperties.DIGEST_SHA512)
                    .setCertificateSubject(new X500Principal("CN=Orbit Mobile Local Chat"))
                    .setCertificateNotBefore(new Date(now - 86400000L))
                    .setCertificateNotAfter(new Date(now + 12L * 366 * 86400000L)).build());
            generator.generateKeyPair();
        }
        return new LanIdentity((KeyStore.PrivateKeyEntry) store.getEntry(ALIAS, null), allowed);
    }

    private static void verify(X509Certificate[] chain, Predicate<String> allowed) throws CertificateException {
        if (chain == null || chain.length == 0) throw new CertificateException("Missing Orbit contact certificate");
        chain[0].checkValidity();
        if (!allowed.test(fingerprint(chain[0]))) throw new CertificateException("Unknown Orbit contact");
    }

    static String fingerprint(java.security.cert.Certificate certificate) throws CertificateException {
        try {
            byte[] result = MessageDigest.getInstance("SHA-256").digest(certificate.getEncoded());
            char[] hex = new char[result.length * 2];
            for (int i = 0; i < result.length; i++) {
                hex[i * 2] = HEX[(result[i] & 255) >>> 4];
                hex[i * 2 + 1] = HEX[result[i] & 15];
            }
            return new String(hex);
        } catch (java.security.GeneralSecurityException error) { throw new CertificateException(error); }
    }
}
