package dev.orbit.launcher.mobile;

import org.json.JSONObject;

import java.io.ByteArrayInputStream;
import java.nio.charset.StandardCharsets;
import java.security.KeyStore;
import java.security.Signature;
import java.security.cert.CertificateFactory;
import java.security.cert.X509Certificate;
import java.security.interfaces.ECPublicKey;
import java.util.Arrays;
import java.util.Base64;
import java.util.regex.Pattern;

/** Only public certificates cross a fully approved room edge. AndroidKeyStore
 * signs in place. Both platforms use DER ECDSA signatures on this channel. */
final class RoomChatProof {
    private static final Pattern ID = Pattern.compile("[0-9a-f]{24}");
    private static final Pattern BINDING = Pattern.compile("[0-9a-f]{64}");
    private static final String PLATFORM = "android";
    private static final int LIMIT = 2400;

    static boolean edge(String binding, String room, String from, String to) {
        return BINDING.matcher(binding).matches() && ID.matcher(room).matches() &&
                ID.matcher(from).matches() && ID.matcher(to).matches() && !from.equals(to);
    }

    private static byte[] input(String binding, String room, String from, String to, String fingerprint, String platform) {
        return ("Orbit/RoomChat/1\n" + binding + "\n" + room + "\n" + from + "\n" +
                to + "\n" + fingerprint + "\n" + platform).getBytes(StandardCharsets.UTF_8);
    }

    static String sign(KeyStore.PrivateKeyEntry key, String binding, String room, String self, String peer) throws Exception {
        if (key == null || !edge(binding, room, self, peer)) return "";
        var certificate = (X509Certificate) key.getCertificate();
        certificate.checkValidity();
        var signer = Signature.getInstance("SHA256withECDSA");
        signer.initSign(key.getPrivateKey());
        signer.update(input(binding, room, self, peer, LanIdentity.fingerprint(certificate), PLATFORM));
        var b64 = Base64.getEncoder();
        String json = new JSONObject().put("Certificate", b64.encodeToString(certificate.getEncoded()))
                .put("Proof", b64.encodeToString(signer.sign())).put("Platform", PLATFORM).toString();
        return json.getBytes(StandardCharsets.UTF_8).length <= LIMIT ? json : "";
    }

    static String verify(String json, String binding, String room, String self, String peer) {
        if (json == null || json.isEmpty() || json.length() > LIMIT ||
                json.getBytes(StandardCharsets.UTF_8).length > LIMIT || !edge(binding, room, peer, self)) return "";
        try {
            var body = new JSONObject(json);
            if (!(body.opt("Certificate") instanceof String) || !(body.opt("Proof") instanceof String)) return "";
            String platform = body.optString("Platform");
            if (!PLATFORM.equals(platform) && !"windows".equals(platform)) return "";
            var b64 = Base64.getDecoder();
            byte[] der = b64.decode(body.getString("Certificate"));
            byte[] signature = b64.decode(body.getString("Proof"));
            if (der.length == 0 || signature.length < 8 || signature.length > 72) return "";
            var cert = (X509Certificate) CertificateFactory.getInstance("X.509")
                    .generateCertificate(new ByteArrayInputStream(der));
            if (!Arrays.equals(der, cert.getEncoded()) || !(cert.getPublicKey() instanceof ECPublicKey) ||
                    ((ECPublicKey)cert.getPublicKey()).getParams().getCurve().getField().getFieldSize() != 256) return "";
            cert.checkValidity();
            String contact = LanIdentity.fingerprint(cert);
            var verifier = Signature.getInstance("SHA256withECDSA");
            verifier.initVerify(cert.getPublicKey());
            verifier.update(input(binding, room, peer, self, contact, platform));
            return verifier.verify(signature) ? contact : "";
        } catch (Exception invalid) { return ""; }
    }

    private RoomChatProof() { }
}
