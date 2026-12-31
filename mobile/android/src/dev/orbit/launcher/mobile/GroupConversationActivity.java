package dev.orbit.launcher.mobile;

import android.app.Activity;
import android.content.Intent;
import android.widget.Toast;

/** Separate Activity component so Android can return to a live, independent
 * one-to-one connection without replacing that connection's WebView. */
public final class GroupConversationActivity extends TransportActivity {
    enum Focus { INBOX, AUDIO, VIDEO, SCREEN, FILE, VOICE }

    static void open(Activity host, String profile, String peer, String ticket, String name, Focus focus) {
        var session = NetworkSession.current();
        if (session == null || !session.hasPeer(profile, peer, ticket, true)) {
            Toast.makeText(host, "Подключение изменилось. Откройте чат ещё раз.", Toast.LENGTH_SHORT).show();
            return;
        }
        host.startActivity(new Intent(host, GroupConversationActivity.class)
                .putExtra("profile", profile).putExtra("peer", peer).putExtra("ticket", ticket)
                .putExtra("peerName", name).putExtra("mediaFocus", focus.name()));
    }
}
