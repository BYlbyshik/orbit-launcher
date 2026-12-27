package dev.orbit.launcher.mobile;

import java.util.HashMap;
import java.util.HashSet;
import java.util.LinkedHashMap;
import java.util.function.Function;

/** JOIN is silent. An INVITE must only ever come from the original call action. */
final class LanGroupJoinRetry {
    enum Receipt {
        DELIVERED, LIMITED, UNREACHABLE, CONTACT, ENDED, ANSWERED, MEDIA;
        static Receipt from(String reply) {
            if ("ack".equals(reply)) return DELIVERED;
            if ("rate-limited".equals(reply)) return LIMITED;
            if ("group-declined".equals(reply)) return ENDED;
            return UNREACHABLE;
        }
    }

    // At most one observation per member. A later socket callback must not
    // overwrite a received JOIN, a media failure or an explicit END.
    private final LinkedHashMap<String,Receipt> reports = new LinkedHashMap<>();
    void report(String peer, Receipt value) {
        var old = reports.get(peer);
        if (value != Receipt.ANSWERED && value != Receipt.ENDED && value != Receipt.MEDIA &&
                (old == Receipt.ANSWERED || old == Receipt.ENDED || old == Receipt.MEDIA)) return;
        reports.put(peer, value);
    }

    String detail(boolean timeout, Function<String,String> name) {
        if (reports.isEmpty()) return timeout
                ? "Устройства группы не ответили. Проверьте локальный чат и общую сеть." : "";
        var lines = new StringBuilder();
        for (Receipt state : Receipt.values()) {
            if (state == Receipt.ANSWERED) continue;
            int count = 0;
            String first = null;
            for (var entry : reports.entrySet()) if (entry.getValue() == state) {
                if (first == null) first = entry.getKey();
                count++;
            }
            if (first == null) continue;
            String reason;
            switch (state) {
                case DELIVERED:
                    reason = joining ? timeout ? "Запрос дошёл, вход не подтверждён." : "Запрос доставлен. Ждём входа."
                            : timeout ? "Вызов доставлен, ответа нет." : "Вызов доставлен. Ждём ответа.";
                    break;
                case LIMITED: reason = "Слишком много вызовов. Подождите перед повтором."; break;
                case CONTACT: reason = "Нет доступа к контакту. Добавьте друг друга в локальном чате."; break;
                case ENDED: reason = "Устройство завершило вызов или занято."; break;
                case MEDIA: reason = "Связь со звуком не установлена. Проверьте общую сеть или VPN."; break;
                default: reason = "Доставка не подтверждена. Проверьте локальный чат и общий Wi-Fi или VPN.";
            }
            if (lines.length() > 0) lines.append('\n');
            lines.append(name.apply(first));
            if (count > 1) lines.append(" +").append(count - 1);
            lines.append(" · ").append(reason);
        }
        return lines.toString();
    }
    static final long WINDOW = 40000;
    private static final long INTERVAL = 6500;
    private final HashMap<String, Long> next = new HashMap<>(), recovery = new HashMap<>();
    private final HashSet<String> inFlight = new HashSet<>();
    private long joinUntil;
    private final boolean joining;
    private boolean retrying;

    LanGroupJoinRetry(boolean inviting, long now) {
        // A participant can lose the very first JOIN, before any WebRTC link exists.
        // A new host waits for a participant to accept the original invitation.
        joining = !inviting;
        if (joining) joinUntil = now + WINDOW;
    }

    boolean joining() { return joining; }
    boolean retrying() { return retrying; }

    void connected(long now) {
        if (joinUntil == 0) joinUntil = now + WINDOW;
    }

    void lost(String peer, long now) {
        // Only a previously established link gets a fresh window after ICE repair.
        recovery.put(peer, now + WINDOW);
    }

    boolean begin(String peer, long now, boolean linked, boolean declined) {
        if (linked || declined || now >= recovery.getOrDefault(peer, joinUntil) ||
                now < next.getOrDefault(peer, 0L) || !inFlight.add(peer)) return false;
        if (next.put(peer, now + INTERVAL) != null) retrying = true;
        return true;
    }

    // Neither a failed send nor a transport ACK proves that READY arrived.
    void finished(String peer) { inFlight.remove(peer); }
}
