package dev.orbit.launcher.mobile;

import android.content.Context;
import android.net.wifi.WifiManager;
import android.os.SystemClock;

import org.json.JSONObject;

import java.io.IOException;
import java.net.DatagramPacket;
import java.net.Inet4Address;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.MulticastSocket;
import java.net.NetworkInterface;
import java.net.Socket;
import java.net.SocketTimeoutException;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.util.Arrays;
import java.util.HashSet;

import javax.crypto.Mac;
import javax.crypto.spec.SecretKeySpec;

final class MobilePcDiscovery implements AutoCloseable {
    private static final int PORT = 32721;
    private static final byte[] LABEL = "ORB-MOB-1".getBytes(StandardCharsets.US_ASCII);
    private static final int HEADER_LENGTH = LABEL.length + 4 + 2 + 16;
    private static final int PROOF_LENGTH = 32;
    private static final int MAX_PACKET = HEADER_LENGTH + 16 * PROOF_LENGTH;
    private final Context context;
    private volatile boolean closed;
    private MulticastSocket listener;
    private Socket connection;

    static final class Recovered {
        final OrbitLink link;
        final JSONObject panel;
        Recovered(OrbitLink link, JSONObject panel) { this.link = link; this.panel = panel; }
    }

    MobilePcDiscovery(Context context) {
        this.context = context.getApplicationContext();
    }

    Recovered find(OrbitLink previous) throws Exception {
        var mac = Mac.getInstance("HmacSHA256");
        byte[] verifier = previous.beaconVerifier();
        try { mac.init(new SecretKeySpec(verifier, "HmacSHA256")); }
        finally { Arrays.fill(verifier, (byte) 0); }

        WifiManager.MulticastLock wifi = null;
        try (var socket = new MulticastSocket(null)) {
            synchronized (this) {
                if (closed) return null;
                listener = socket;
            }
            socket.setReuseAddress(true);
            socket.bind(new InetSocketAddress(PORT));
            wifi = acquireWifi();
            joinNetworks(socket);
            long deadline = SystemClock.elapsedRealtime() + 4500;
            var attempted = new HashSet<InetSocketAddress>();
            var packet = new DatagramPacket(new byte[MAX_PACKET + 1], MAX_PACKET + 1);
            while (!closed && attempted.size() < 3) {
                long remaining = deadline - SystemClock.elapsedRealtime();
                if (remaining <= 0) break;
                socket.setSoTimeout((int) remaining);
                packet.setLength(packet.getData().length);
                try { socket.receive(packet); }
                catch (SocketTimeoutException timeout) { break; }

                InetSocketAddress endpoint = verifiedEndpoint(packet, mac);
                if (endpoint == null || (previous.port == endpoint.getPort() &&
                        previous.host.equals(endpoint.getAddress().getHostAddress())) || !attempted.add(endpoint)) continue;
                var next = previous.withAddress(endpoint.getAddress().getHostAddress(), endpoint.getPort());
                try (var transport = new Socket()) {
                    synchronized (this) {
                        if (closed) return null;
                        connection = transport;
                    }
                    JSONObject panel = next.panel(transport);
                    if ("panel".equals(panel.optString("state"))) return new Recovered(next, panel);
                } catch (IOException unavailable) {
                    if (closed) return null;
                } finally {
                    synchronized (this) { connection = null; }
                }
            }
            return null;
        } finally {
            synchronized (this) { listener = null; }
            if (wifi != null && wifi.isHeld()) wifi.release();
        }
    }

    private static InetSocketAddress verifiedEndpoint(DatagramPacket packet, Mac mac) throws IOException {
        byte[] data = packet.getData();
        int length = packet.getLength();
        int proofBytes = length - HEADER_LENGTH;
        if (length > MAX_PACKET || proofBytes < PROOF_LENGTH || proofBytes % PROOF_LENGTH != 0) return null;
        for (int i = 0; i < LABEL.length; i++) if (data[i] != LABEL[i]) return null;

        mac.update(data, 0, HEADER_LENGTH);
        byte[] expected = mac.doFinal();
        for (int offset = HEADER_LENGTH; offset < length; offset += PROOF_LENGTH) {
            if (!MessageDigest.isEqual(expected, Arrays.copyOfRange(data, offset, offset + PROOF_LENGTH))) continue;
            int portOffset = LABEL.length + 4;
            int port = ((data[portOffset] & 255) << 8) | (data[portOffset + 1] & 255);
            InetAddress address = InetAddress.getByAddress(Arrays.copyOfRange(data, LABEL.length, portOffset));
            if (port < 1024 || address.isAnyLocalAddress() || address.isLoopbackAddress() ||
                    address.isMulticastAddress() || data[LABEL.length] == (byte) 255) return null;
            return new InetSocketAddress(address, port);
        }
        return null;
    }

    private WifiManager.MulticastLock acquireWifi() {
        var manager = context.getSystemService(WifiManager.class);
        if (manager == null) return null;
        try {
            var lock = manager.createMulticastLock("OrbitMobileRecovery");
            lock.acquire();
            return lock;
        } catch (RuntimeException unavailable) { return null; }
    }

    private static void joinNetworks(MulticastSocket socket) throws IOException {
        var group = new InetSocketAddress(InetAddress.getByName("239.255.71.29"), PORT);
        for (var networks = NetworkInterface.getNetworkInterfaces(); networks != null && networks.hasMoreElements();) {
            var network = networks.nextElement();
            try {
                if (!network.isUp() || network.isLoopback() || !network.supportsMulticast()) continue;
                for (var addresses = network.getInetAddresses(); addresses.hasMoreElements();) {
                    if (!(addresses.nextElement() instanceof Inet4Address)) continue;
                    socket.joinGroup(group, network);
                    break;
                }
            } catch (IOException unavailable) { }
        }
    }

    @Override public synchronized void close() {
        closed = true;
        if (listener != null) listener.close();
        if (connection != null) {
            try { connection.close(); }
            catch (IOException ignored) { }
        }
    }
}
