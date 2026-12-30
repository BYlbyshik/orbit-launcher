package dev.orbit.launcher.mobile;

import android.content.ContentValues;
import android.content.Context;
import android.database.DatabaseUtils;
import android.database.sqlite.SQLiteDatabase;
import android.database.sqlite.SQLiteOpenHelper;

import org.json.JSONObject;

import java.util.ArrayList;
import java.util.Collections;
import java.util.HashMap;
import java.util.HashSet;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Set;

import static dev.orbit.launcher.mobile.MobileCoordinationWire.id;
import static dev.orbit.launcher.mobile.MobileCoordinationWire.nonce;
import static dev.orbit.launcher.mobile.NetworkSession.Line;

/** Accessed only by NetworkSession.worker, in the same order as native commands.
 * The profile, room, local identity and approved member are durable. An edge
 * ticket is checked on ingestion but must never become part of saved history. */
final class NetworkChatHistory extends SQLiteOpenHelper {
    private static final int PAGE = 256;
    private static final String CHAT = "profile=? AND identity=? AND peer=?";
    private String profile, identity;
    private Map<String, String> tickets = new HashMap<>();
    private Set<String> recent = new HashSet<>();
    private final Map<String, Integer> limits = new HashMap<>();

    NetworkChatHistory(Context context) {
        super(context, "orbit-network-chats.db", null, 1);
    }

    @Override public void onCreate(SQLiteDatabase db) {
        db.execSQL("CREATE TABLE lines (seq INTEGER PRIMARY KEY AUTOINCREMENT, profile TEXT NOT NULL, " +
                "identity TEXT NOT NULL, peer TEXT NOT NULL, id TEXT NOT NULL, body TEXT, " +
                "stamp INTEGER NOT NULL, unread INTEGER NOT NULL, UNIQUE(profile,identity,peer,id))");
        db.execSQL("CREATE INDEX thread_lines ON lines(profile,identity,peer,seq)");
        db.execSQL("CREATE INDEX thread_unread ON lines(profile,identity,peer) WHERE unread=1");
    }

    @Override public void onUpgrade(SQLiteDatabase db, int oldVersion, int newVersion) {
        throw new IllegalStateException("Нет миграции сетевой переписки.");
    }

    static final class Changes {
        boolean reset;
        final Set<String> removed = new HashSet<>();
        final Map<String, List<Line>> messages = new HashMap<>();
        final Map<String, Integer> unread = new HashMap<>();
        final Set<String> more = new HashSet<>();
    }

    static String identity(JSONObject state) {
        return state.optString("Room") + "/" + state.optString("Self");
    }

    private String[] chat(String peer) { return new String[]{profile, identity, peer}; }

    private void snapshot(Changes changes, String peer) {
        var db = getReadableDatabase();
        int limit = limits.getOrDefault(peer, PAGE);
        var rows = new ArrayList<Line>();
        try (var cursor = db.rawQuery("SELECT seq,id,body,stamp FROM lines WHERE " + CHAT +
                " AND body IS NOT NULL ORDER BY seq DESC LIMIT " + (limit + 1), chat(peer))) {
            while (cursor.moveToNext()) {
                if (rows.size() == limit) { changes.more.add(peer); break; }
                rows.add(new Line(peer, cursor.getString(1), cursor.getString(2),
                        cursor.getLong(3), cursor.getLong(0)));
            }
        }
        if (rows.isEmpty()) { changes.removed.add(peer); return; }
        Collections.reverse(rows);
        changes.messages.put(peer, Collections.unmodifiableList(rows));
        changes.unread.put(peer, (int) DatabaseUtils.longForQuery(db,
                "SELECT COUNT(*) FROM lines WHERE " + CHAT + " AND unread=1", chat(peer)));
    }

    private void collect(JSONObject state, String field, String prefix, Map<String, String> approved,
                         Set<String> seen, List<Line> pending) {
        var lines = NetworkSession.array(state, field);
        for (int i = 0; i < lines.length(); i++) {
            var row = lines.optJSONObject(i);
            if (row == null) continue;
            String peer = row.optString("Peer"), ticket = row.optString("Ticket");
            String expected = approved.get(peer);
            if (expected == null || !id(ticket)) continue;
            // A final verified message can arrive between the last poll and disconnect.
            if (expected.isEmpty()) expected = tickets.get(peer);
            if (!ticket.equals(expected)) continue;
            String raw = row.optString("ID"), body = row.optString("Text");
            if (!nonce(raw) || body.isEmpty() || body.length() > 1000) continue;
            String key = prefix + raw.toLowerCase(Locale.ROOT);
            String entry = peer + "/" + key;
            if (seen.add(entry) && !recent.contains(entry))
                pending.add(new Line(peer, key, body, System.currentTimeMillis(), 0));
        }
    }

    private boolean append(SQLiteDatabase db, Line line) {
        var values = new ContentValues();
        values.put("profile", profile);
        values.put("identity", identity);
        values.put("peer", line.peer);
        values.put("id", line.id);
        values.put("body", line.text);
        values.put("stamp", line.time);
        values.put("unread", line.self ? 0 : 1);
        return db.insertWithOnConflict("lines", null, values, SQLiteDatabase.CONFLICT_IGNORE) != -1;
    }

    // A retry can outlive the UI page that originally submitted this ID.
    // Null means that no accepted command with this ID has been recorded.
    String previousSend(String slot, String scope, Line line) {
        try (var row = getReadableDatabase().rawQuery("SELECT body FROM lines WHERE " + CHAT + " AND id=?",
                new String[]{slot, scope, line.peer, line.id})) {
            if (!row.moveToFirst()) return null;
            return line.text.equals(row.getString(0)) ? "" : "Этот номер сообщения уже использован.";
        }
    }

    void reset() {
        profile = identity = null;
        tickets.clear();
        limits.clear();
        recent.clear();
    }

    Changes sync(String slot, JSONObject state, boolean opening, Line sent) {
        var changes = new Changes();
        // A missing roster cannot authorize display or prove a member was
        // removed. Only reconcile stored peers against an explicit roster.
        var members = state.optJSONArray("Members");
        if (!MobileCoordination.managed(state) || members == null) {
            boolean revoked = state.optBoolean("Revoked") && (opening || slot.equals(profile));
            changes.reset = true;
            reset();
            if (revoked) erase(slot);
            return changes;
        }
        String scope = identity(state);
        if (opening || !slot.equals(profile) || !scope.equals(identity)) {
            reset();
            profile = slot;
            identity = scope;
            changes.reset = true;
        }
        var approved = new HashMap<String, String>();
        for (int i = 0; i < members.length(); ++i) {
            var member = members.optJSONObject(i);
            if (member == null || !member.optBoolean("Approved")) continue;
            String peer = member.optString("ID");
            if (!id(peer) || peer.equals(state.optString("Self"))) continue;
            approved.put(peer, member.optBoolean("Linked") ? member.optString("Ticket") : "");
        }
        var pending = new ArrayList<Line>();
        var seen = new HashSet<String>();
        collect(state, "Messages", "in/", approved, seen, pending);
        collect(state, "SentMessages", "out/", approved, seen, pending);
        if (sent != null && approved.containsKey(sent.peer)) pending.add(sent);
        changes.removed.addAll(tickets.keySet());
        changes.removed.removeAll(approved.keySet());
        if (changes.reset || !changes.removed.isEmpty() || !pending.isEmpty()) {
            var db = getWritableDatabase();
            var changed = new HashSet<String>();
            db.beginTransaction();
            try {
                if (changes.reset) {
                    db.delete("lines", "profile=? AND identity<>?", new String[]{profile, identity});
                    try (var rows = db.rawQuery("SELECT DISTINCT peer FROM lines WHERE profile=? AND identity=?",
                            new String[]{profile, identity})) {
                        while (rows.moveToNext()) {
                            String peer = rows.getString(0);
                            if (approved.containsKey(peer)) changed.add(peer);
                            else changes.removed.add(peer);
                        }
                    }
                }
                for (String peer : changes.removed) {
                    db.delete("lines", CHAT, chat(peer));
                    limits.remove(peer);
                }
                for (Line line : pending) if (append(db, line)) {
                    changed.add(line.peer);
                    limits.computeIfPresent(line.peer, (peer, limit) -> limit + 1);
                }
                db.setTransactionSuccessful();
            } finally { db.endTransaction(); }
            for (String peer : changed) snapshot(changes, peer);
        }
        recent = seen;
        tickets = approved;
        return changes;
    }

    Changes edit(String slot, String scope, String peer, long through, String delete) {
        if (!slot.equals(profile) || !scope.equals(identity) || !tickets.containsKey(peer)) return null;
        if (delete != null) {
            // Keep the ID while the native rolling window can still replay this text.
            getWritableDatabase().execSQL("UPDATE lines SET body=NULL,unread=0 WHERE " + CHAT + " AND id=?",
                    new Object[]{slot, scope, peer, delete});
        } else if (through > 0) {
            getWritableDatabase().execSQL("UPDATE lines SET unread=0 WHERE " + CHAT + " AND seq<=? AND unread=1",
                    new Object[]{slot, scope, peer, through});
        } else {
            limits.put(peer, limits.getOrDefault(peer, PAGE) + PAGE);
        }
        var changes = new Changes();
        snapshot(changes, peer);
        return changes;
    }

    void erase(String slot) {
        getWritableDatabase().delete("lines", "profile=?", new String[]{slot});
    }
}
