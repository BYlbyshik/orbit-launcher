package dev.orbit.launcher.mobile;

import android.content.ContentValues;
import android.content.Context;
import android.database.Cursor;
import android.database.DatabaseUtils;
import android.database.sqlite.SQLiteDatabase;
import android.database.sqlite.SQLiteOpenHelper;

import org.json.JSONArray;
import org.json.JSONObject;

import java.util.ArrayList;
import java.util.Collections;
import java.util.List;
import java.util.UUID;

final class LanChatStore extends SQLiteOpenHelper {
    private static final int MESSAGES_PER_PAGE = 16, CONTACTS_PER_PAGE = 80;
    private static final int MAX_PENDING = 96, MAX_CONTACTS = 64, MAX_GROUPS = 32;
    private static final int ATTACHMENT_LIMIT = 64, ATTACHMENT_PENDING_LIMIT = 24, ATTACHMENT_PEER_LIMIT = 8;

    static final class Pending {
        final long sequence;
        final String id, peer, conversation, text, group;
        Pending(long sequence, String id, String peer, String conversation, String text, String group) {
            this.sequence = sequence; this.id = id; this.peer = peer;
            this.conversation = conversation; this.text = text; this.group = group;
        }
    }

    static final class Invitation {
        final String peer;
        final LanGroup group;
        Invitation(String peer, LanGroup group) { this.peer = peer; this.group = group; }
    }

    LanChatStore(Context context) {
        super(context.getApplicationContext(), "orbit-local-chats.db", null, 8);
    }

    @Override public void onCreate(SQLiteDatabase db) {
        db.execSQL("CREATE TABLE profile (slot INTEGER PRIMARY KEY CHECK(slot=1), title TEXT NOT NULL, revision INTEGER NOT NULL)");
        db.execSQL("INSERT INTO profile VALUES (1,'Orbit Mobile',1)");
        db.execSQL("CREATE TABLE contacts (id TEXT PRIMARY KEY, title TEXT NOT NULL, routes TEXT NOT NULL, alias TEXT, " +
                "revision INTEGER NOT NULL, blocked INTEGER NOT NULL, internet_server TEXT NOT NULL DEFAULT '', " +
                "internet_key TEXT NOT NULL DEFAULT '')");
        createChatTables(db);
        createAttachmentTables(db);
        createDeletionTables(db);
    }

    @Override public void onConfigure(SQLiteDatabase db) {
        db.setForeignKeyConstraintsEnabled(true);
    }

    private void createChatTables(SQLiteDatabase db) {
        db.execSQL("CREATE TABLE rooms (id TEXT PRIMARY KEY, conversation TEXT NOT NULL UNIQUE, title TEXT NOT NULL, " +
                "owner TEXT NOT NULL, members TEXT NOT NULL, state INTEGER NOT NULL)");
        db.execSQL("CREATE TABLE invites (room TEXT REFERENCES rooms(id) ON DELETE CASCADE, peer TEXT NOT NULL, PRIMARY KEY(room,peer))");
        db.execSQL("CREATE TABLE messages (sequence INTEGER PRIMARY KEY, conversation TEXT NOT NULL, peer TEXT NOT NULL, " +
                "id TEXT NOT NULL, text TEXT NOT NULL, stamp INTEGER NOT NULL, outgoing INTEGER NOT NULL, " +
                "delivered INTEGER NOT NULL, unread INTEGER NOT NULL, UNIQUE(conversation,peer,id,outgoing))");
        db.execSQL("CREATE INDEX messages_conversation ON messages(conversation,sequence)");
        db.execSQL("CREATE TABLE deliveries (message INTEGER REFERENCES messages(sequence) ON DELETE CASCADE, " +
                "peer TEXT NOT NULL, state INTEGER NOT NULL DEFAULT 0, PRIMARY KEY(message,peer))");
        db.execSQL("CREATE INDEX deliveries_peer ON deliveries(peer,state,message)");
        db.execSQL("CREATE TABLE receipts (sequence INTEGER PRIMARY KEY, conversation TEXT NOT NULL, peer TEXT NOT NULL, " +
                "id TEXT NOT NULL, UNIQUE(conversation,peer,id))");
    }

    private void createAttachmentTables(SQLiteDatabase db) {
        db.execSQL("CREATE TABLE attachments (message INTEGER PRIMARY KEY REFERENCES messages(sequence) ON DELETE CASCADE, " +
                "length INTEGER NOT NULL, digest TEXT NOT NULL, state INTEGER NOT NULL, data BLOB, voice INTEGER NOT NULL DEFAULT 0, audio_name TEXT, file_name TEXT)");
        db.execSQL("CREATE TABLE attachment_targets (message INTEGER REFERENCES attachments(message) ON DELETE CASCADE, " +
                "peer TEXT NOT NULL, wire TEXT NOT NULL UNIQUE, state INTEGER NOT NULL DEFAULT -1, " +
                "tried INTEGER NOT NULL DEFAULT 0, PRIMARY KEY(message,peer))");
    }

    private void createDeletionTables(SQLiteDatabase db) {
        db.execSQL("CREATE TABLE message_sequence (slot INTEGER PRIMARY KEY CHECK(slot=1), value INTEGER NOT NULL)");
        db.execSQL("INSERT INTO message_sequence SELECT 1,COALESCE(MAX(sequence),0) FROM messages");
        db.execSQL("CREATE TABLE deleted_submissions (sequence INTEGER PRIMARY KEY,id TEXT NOT NULL UNIQUE)");
        db.execSQL("CREATE TABLE attachment_cancellations (wire TEXT PRIMARY KEY,peer TEXT NOT NULL,group_id TEXT, " +
                "tried INTEGER NOT NULL DEFAULT 0)");
    }

    @Override public void onUpgrade(SQLiteDatabase db, int oldVersion, int newVersion) {
        if (oldVersion < 1 || newVersion != 8) throw new IllegalStateException("Нет миграции локальной переписки.");
        if (oldVersion < 3) {
            if (oldVersion == 1) migrateText(db);
            createAttachmentTables(db);
        } else if (oldVersion == 3) {
            db.execSQL("ALTER TABLE photos RENAME TO attachments");
            db.execSQL("ALTER TABLE photo_targets RENAME TO attachment_targets");
            db.execSQL("ALTER TABLE attachments ADD COLUMN voice INTEGER NOT NULL DEFAULT 0");
        }
        if (oldVersion < 5) createDeletionTables(db);
        if (oldVersion >= 3 && oldVersion < 6) db.execSQL("ALTER TABLE attachments ADD COLUMN audio_name TEXT");
        if (oldVersion >= 3 && oldVersion < 7) db.execSQL("ALTER TABLE attachments ADD COLUMN file_name TEXT");
        if (oldVersion < 8) {
            db.execSQL("ALTER TABLE contacts ADD COLUMN internet_server TEXT NOT NULL DEFAULT ''");
            db.execSQL("ALTER TABLE contacts ADD COLUMN internet_key TEXT NOT NULL DEFAULT ''");
        }
    }

    private void migrateText(SQLiteDatabase db) {
        db.execSQL("ALTER TABLE messages RENAME TO legacy_messages");
        db.execSQL("ALTER TABLE receipts RENAME TO legacy_receipts");
        createChatTables(db);
        db.execSQL("INSERT INTO messages SELECT sequence,peer,peer,id,text,stamp,outgoing,delivered,unread FROM legacy_messages");
        db.execSQL("INSERT INTO deliveries (message,peer) SELECT sequence,peer FROM messages WHERE outgoing=1 AND delivered=0");
        db.execSQL("INSERT INTO receipts SELECT sequence,peer,peer,id FROM legacy_receipts");
        db.execSQL("DROP TABLE legacy_messages");
        db.execSQL("DROP TABLE legacy_receipts");
    }

    String title() {
        return DatabaseUtils.stringForQuery(getReadableDatabase(), "SELECT title FROM profile WHERE slot=1", null);
    }

    long revision() {
        return DatabaseUtils.longForQuery(getReadableDatabase(), "SELECT revision FROM profile WHERE slot=1", null);
    }

    void rename(String name) {
        if (!LanContact.validName(name)) throw new IllegalArgumentException("Имя должно содержать от 1 до 48 знаков.");
        long version = Math.max(revision() + 1, 621355968000000000L + System.currentTimeMillis() * 10000L);
        getWritableDatabase().execSQL("UPDATE profile SET title=?, revision=? WHERE slot=1 AND title<>?",
                new Object[] { name.trim(), version, name.trim() });
    }

    List<LanContact> contacts() throws Exception {
        var result = new ArrayList<LanContact>();
        try (Cursor rows = getReadableDatabase().rawQuery("SELECT id,title,routes,alias,revision,blocked,internet_server,internet_key FROM contacts", null)) {
            while (rows.moveToNext()) {
                result.add(new LanContact(rows.getString(0), rows.getString(1),
                        LanContact.readRoutes(new JSONArray(rows.getString(2))), rows.getString(3), rows.getLong(4),
                        rows.getInt(5) != 0, rows.getString(6), rows.getString(7)));
            }
        }
        return result;
    }

    void save(LanContact contact, boolean newContact) throws Exception {
        if (newContact && DatabaseUtils.longForQuery(getReadableDatabase(), "SELECT count(*) FROM contacts", null) >= MAX_CONTACTS)
            throw new IllegalStateException("Достигнут лимит контактов.");
        var values = new ContentValues();
        values.put("id", contact.id);
        values.put("title", contact.name);
        values.put("routes", LanContact.writeRoutes(contact.routes).toString());
        values.put("alias", contact.alias);
        values.put("revision", contact.revision);
        values.put("blocked", contact.blocked ? 1 : 0);
        values.put("internet_server", contact.internetServer);
        values.put("internet_key", contact.internetKey);
        if (getWritableDatabase().insertWithOnConflict("contacts", null, values, SQLiteDatabase.CONFLICT_REPLACE) < 0)
            throw new java.io.IOException("Не удалось сохранить контакт.");
    }

    void remove(String peer) {
        var db = getWritableDatabase();
        db.beginTransaction();
        try {
            db.delete("contacts", "id=?", new String[] { peer });
            settlePeer(db, peer);
            db.setTransactionSuccessful();
        } finally { db.endTransaction(); }
    }

    void blockPending(String peer) {
        var db = getWritableDatabase();
        db.beginTransaction();
        try { settlePeer(db, peer); db.setTransactionSuccessful(); }
        finally { db.endTransaction(); }
    }

    private void settlePeer(SQLiteDatabase db, String peer) {
        db.delete("invites", "peer=?", new String[] { peer });
        db.delete("attachment_cancellations", "peer=?", new String[] { peer });
        db.execSQL("UPDATE deliveries SET state=2 WHERE peer=? AND state=0", new Object[] { peer });
        settleMessages(db);
        db.execSQL("UPDATE attachment_targets SET state=4 WHERE peer=? AND state<2", new Object[] { peer });
        db.execSQL("UPDATE attachments SET state=4 WHERE state<2 AND message IN " +
                "(SELECT sequence FROM messages WHERE peer=? AND outgoing=0)", new Object[] { peer });
    }

    boolean received(String conversation, String peer, String id) {
        try (var row = getReadableDatabase().rawQuery(
                "SELECT 1 FROM receipts WHERE conversation=? AND peer=? AND id=? UNION SELECT 1 FROM messages " +
                "WHERE conversation=? AND peer=? AND id=? AND outgoing=0",
                new String[] { conversation, peer, id, conversation, peer, id })) {
            return row.moveToFirst();
        }
    }

    void receive(String conversation, String peer, String id, String text) {
        var db = getWritableDatabase();
        db.beginTransaction();
        try {
            insert(db, conversation, peer, id, text, false);
            rememberReceipt(db, conversation, peer, id);
            trim(db);
            db.setTransactionSuccessful();
        } finally { db.endTransaction(); }
    }

    void enqueue(String conversation, String sender, String id, String text, List<String> recipients, List<String> skipped) {
        var db = getWritableDatabase();
        db.beginTransaction();
        try {
            ensureSubmission(db, id);
            boolean known;
            try (var row = db.rawQuery("SELECT conversation,text FROM messages WHERE id=? AND outgoing=1", new String[] { id })) {
                known = row.moveToFirst();
                if (known && (!conversation.equals(row.getString(0)) || !text.equals(row.getString(1))))
                    throw new IllegalArgumentException("Запрос уже использован для другого сообщения.");
            }
            if (!known) {
                if (DatabaseUtils.longForQuery(db, "SELECT count(*) FROM messages WHERE outgoing=1 AND delivered=0", null) >= MAX_PENDING)
                    throw new IllegalStateException("Очередь сообщений заполнена.");
                long sequence = insert(db, conversation, sender, id, text, true);
                for (String peer : recipients)
                    db.execSQL("INSERT INTO deliveries (message,peer) VALUES (?,?)", new Object[] { sequence, peer });
                for (String peer : skipped)
                    db.execSQL("INSERT INTO deliveries (message,peer,state) VALUES (?,?,2)", new Object[] { sequence, peer });
            }
            db.setTransactionSuccessful();
        } finally { db.endTransaction(); }
    }

    private void rememberReceipt(SQLiteDatabase db, String conversation, String peer, String id) {
        db.execSQL("INSERT OR REPLACE INTO receipts (conversation,peer,id) VALUES (?,?,?)", new Object[] { conversation, peer, id });
        db.execSQL("DELETE FROM receipts WHERE sequence NOT IN (SELECT sequence FROM receipts ORDER BY sequence DESC LIMIT 4096)");
    }

    void cancelAttachmentOffer(String conversation, String peer, String id) {
        rememberReceipt(getWritableDatabase(), conversation, peer, id);
    }

    private void ensureSubmission(SQLiteDatabase db, String id) {
        if (DatabaseUtils.longForQuery(db, "SELECT count(*) FROM deleted_submissions WHERE id=?", new String[] { id }) != 0)
            throw new IllegalStateException("Сообщение уже удалено.");
    }

    private long insert(SQLiteDatabase db, String conversation, String peer, String id, String text, boolean outgoing) {
        db.execSQL("UPDATE message_sequence SET value=value+1 WHERE slot=1");
        long sequence = DatabaseUtils.longForQuery(db, "SELECT value FROM message_sequence WHERE slot=1", null);
        var values = new ContentValues();
        values.put("sequence", sequence);
        values.put("conversation", conversation);
        values.put("peer", peer);
        values.put("id", id);
        values.put("text", text);
        values.put("stamp", System.currentTimeMillis());
        values.put("outgoing", outgoing ? 1 : 0);
        values.put("delivered", outgoing ? 0 : 1);
        values.put("unread", outgoing ? 0 : 1);
        return db.insertOrThrow("messages", null, values);
    }

    List<Pending> pending() {
        var result = new ArrayList<Pending>();
        try (var rows = getReadableDatabase().rawQuery("SELECT m.sequence,m.id,d.peer,m.conversation,m.text,r.id " +
                "FROM deliveries d JOIN messages m ON m.sequence=d.message LEFT JOIN rooms r ON r.conversation=m.conversation " +
                "WHERE d.state=0 AND m.delivered=0 AND NOT EXISTS (SELECT 1 FROM invites i WHERE i.room=r.id AND i.peer=d.peer) " +
                "AND m.sequence=(SELECT MIN(q.sequence) FROM deliveries p JOIN messages q ON q.sequence=p.message " +
                "WHERE p.peer=d.peer AND p.state=0 AND q.delivered=0 AND q.conversation=m.conversation) ORDER BY m.sequence", null)) {
            while (rows.moveToNext()) result.add(new Pending(rows.getLong(0), rows.getString(1), rows.getString(2),
                    rows.getString(3), rows.getString(4), rows.getString(5)));
        }
        return result;
    }

    boolean stillPending(Pending message) {
        return DatabaseUtils.longForQuery(getReadableDatabase(),
                "SELECT count(*) FROM deliveries d JOIN messages m ON m.sequence=d.message " +
                "WHERE d.message=? AND d.peer=? AND d.state=0 AND m.delivered=0",
                new String[] { Long.toString(message.sequence), message.peer }) != 0;
    }

    void delivered(Pending message, boolean declined) {
        var db = getWritableDatabase();
        db.beginTransaction();
        try {
            db.execSQL("UPDATE deliveries SET state=? WHERE message=? AND peer=? AND state=0",
                    new Object[] { declined ? 2 : 1, message.sequence, message.peer });
            settleMessages(db);
            db.setTransactionSuccessful();
        } finally { db.endTransaction(); }
    }

    private void settleMessages(SQLiteDatabase db) {
        db.execSQL("UPDATE messages SET delivered=CASE WHEN EXISTS (SELECT 1 FROM deliveries d WHERE d.message=sequence AND d.state=2) " +
                "THEN 2 ELSE 1 END WHERE outgoing=1 AND delivered=0 AND NOT EXISTS " +
                "(SELECT 1 FROM deliveries d WHERE d.message=sequence AND d.state=0)");
        trim(db);
    }

    private void trim(SQLiteDatabase db) {
        db.execSQL("DELETE FROM messages WHERE delivered<>0 AND sequence NOT IN (SELECT message FROM attachments) AND sequence NOT IN " +
                "(SELECT sequence FROM messages WHERE delivered<>0 AND sequence NOT IN (SELECT message FROM attachments) " +
                "ORDER BY sequence DESC LIMIT 500)");
    }

    LanGroup group(String value, boolean byConversation) throws Exception {
        try (var row = getReadableDatabase().rawQuery("SELECT id,title,owner,members,state FROM rooms WHERE " +
                (byConversation ? "conversation" : "id") + "=?", new String[] { value })) {
            return row.moveToFirst() ? readGroup(row) : null;
        }
    }

    private LanGroup readGroup(Cursor row) throws Exception {
        var json = new JSONArray(row.getString(3));
        var members = new ArrayList<String>();
        for (int i = 0; i < json.length(); i++) members.add(json.getString(i));
        return new LanGroup(row.getString(0), row.getString(1), row.getString(2), members, row.getInt(4));
    }

    boolean saveGroup(LanGroup group, boolean invite) {
        var db = getWritableDatabase();
        db.beginTransaction();
        try {
            if (DatabaseUtils.longForQuery(db, "SELECT count(*) FROM rooms", null) >= MAX_GROUPS) return false;
            db.execSQL("INSERT INTO rooms VALUES (?,?,?,?,?,?)", new Object[] { group.id, group.conversation(), group.name,
                    group.owner, new JSONArray(group.members).toString(), group.state });
            if (invite) for (String peer : group.members)
                if (!peer.equals(group.owner)) db.execSQL("INSERT INTO invites VALUES (?,?)", new Object[] { group.id, peer });
            db.setTransactionSuccessful();
            return true;
        } finally { db.endTransaction(); }
    }

    List<Invitation> invitations() throws Exception {
        var result = new ArrayList<Invitation>();
        try (var row = getReadableDatabase().rawQuery("SELECT r.id,r.title,r.owner,r.members,r.state,i.peer " +
                "FROM invites i JOIN rooms r ON r.id=i.room WHERE r.state=1 ORDER BY i.rowid", null)) {
            while (row.moveToNext()) result.add(new Invitation(row.getString(5), readGroup(row)));
        }
        return result;
    }

    void invited(Invitation invitation) {
        getWritableDatabase().delete("invites", "room=? AND peer=?", new String[] { invitation.group.id, invitation.peer });
    }

    void decide(LanGroup group, boolean join) {
        var db = getWritableDatabase();
        db.beginTransaction();
        try {
            db.execSQL("UPDATE rooms SET state=? WHERE id=?", new Object[] { join ? LanGroup.JOINED : LanGroup.LEFT, group.id });
            if (!join) {
                db.execSQL("UPDATE messages SET unread=0,delivered=CASE WHEN delivered=0 THEN 3 ELSE delivered END WHERE conversation=?",
                        new Object[] { group.conversation() });
                db.delete("invites", "room=?", new String[] { group.id });
                db.execSQL("UPDATE attachment_targets SET state=4 WHERE state<2 AND message IN " +
                        "(SELECT sequence FROM messages WHERE conversation=?)", new Object[] { group.conversation() });
                db.execSQL("UPDATE attachments SET state=4 WHERE state<2 AND message IN " +
                        "(SELECT sequence FROM messages WHERE conversation=?)", new Object[] { group.conversation() });
                trim(db);
            }
            db.setTransactionSuccessful();
        } finally { db.endTransaction(); }
    }

    boolean queueAttachment(String chat, String sender, String id, String caption, String digest, byte[] data, long length,
                            List<String> peers, LanAttachment.Kind kind, String name) {
        var db = getWritableDatabase();
        db.beginTransaction();
        try {
            ensureSubmission(db, id);
            try (var row = db.rawQuery("SELECT m.conversation,m.text,p.digest,p.voice,p.audio_name,p.file_name FROM messages m " +
                    "LEFT JOIN attachments p ON p.message=m.sequence WHERE m.id=? AND m.outgoing=1", new String[] { id })) {
                if (row.moveToFirst()) return chat.equals(row.getString(0)) && caption.equals(row.getString(1)) &&
                        digest.equals(row.getString(2)) && LanAttachment.kind(row.getInt(3) != 0, row.getString(4), row.getString(5)) == kind &&
                        java.util.Objects.equals(row.getString(kind == LanAttachment.Kind.FILE ? 5 : 4), name);
            }
            if (!reserveAttachment(db, true)) return false;
            long sequence = insert(db, chat, sender, id, caption, true);
            db.execSQL("UPDATE messages SET delivered=1 WHERE sequence=?", new Object[] { sequence });
            db.execSQL("INSERT INTO attachments(message,length,digest,state,data,voice,audio_name,file_name) VALUES (?,?,?,?,?,?,?,?)",
                    new Object[] { sequence, length, digest, LanAttachment.COMPLETE, data, kind == LanAttachment.Kind.VOICE ? 1 : 0,
                            kind == LanAttachment.Kind.AUDIO ? name : null, kind == LanAttachment.Kind.FILE ? name : null });
            for (String peer : peers) db.execSQL("INSERT INTO attachment_targets(message,peer,wire) VALUES (?,?,?)",
                    new Object[] { sequence, peer, UUID.randomUUID().toString() });
            db.setTransactionSuccessful();
            return true;
        } finally { db.endTransaction(); }
    }

    boolean receiveAttachment(String chat, String peer, String id, String caption, String digest, long length,
                              LanAttachment.Kind kind, String name) {
        var db = getWritableDatabase();
        db.beginTransaction();
        try {
            if (DatabaseUtils.longForQuery(db, "SELECT count(*) FROM attachments p JOIN messages m ON m.sequence=p.message " +
                    "WHERE m.outgoing=0 AND m.peer=? AND p.state<2", new String[] { peer }) >= ATTACHMENT_PEER_LIMIT ||
                    !reserveAttachment(db, false)) return false;
            long sequence = insert(db, chat, peer, id, caption, false);
            db.execSQL("INSERT INTO attachments(message,length,digest,state,voice,audio_name,file_name) VALUES (?,?,?,?,?,?,?)",
                    new Object[] { sequence, length, digest, LanAttachment.OFFERED, kind == LanAttachment.Kind.VOICE ? 1 : 0,
                            kind == LanAttachment.Kind.AUDIO ? name : null, kind == LanAttachment.Kind.FILE ? name : null });
            rememberReceipt(db, chat, peer, id);
            db.setTransactionSuccessful();
            return true;
        } finally { db.endTransaction(); }
    }

    private boolean reserveAttachment(SQLiteDatabase db, boolean outgoing) {
        // Two offline peers must still be able to receive each other's first offer.
        long pending = DatabaseUtils.longForQuery(db, "SELECT count(*) FROM attachments p WHERE p.state<2 OR EXISTS " +
                "(SELECT 1 FROM attachment_targets t WHERE t.message=p.message AND t.state<2)", null);
        if (pending >= ATTACHMENT_PENDING_LIMIT) return false;
        if (outgoing && pending == ATTACHMENT_PENDING_LIMIT - 1 &&
                DatabaseUtils.longForQuery(db, "SELECT EXISTS(SELECT 1 FROM attachments WHERE state<2) OR " +
                        "EXISTS(SELECT 1 FROM attachment_targets WHERE state IN (0,1))", null) == 0) return false;
        if (DatabaseUtils.longForQuery(db, "SELECT count(*) FROM attachments", null) >= ATTACHMENT_LIMIT)
            db.execSQL("DELETE FROM messages WHERE sequence=(SELECT MIN(p.message) FROM attachments p WHERE p.state>=2 " +
                    "AND NOT EXISTS (SELECT 1 FROM attachment_targets t WHERE t.message=p.message AND t.state<2))");
        return true;
    }

    LanAttachment incomingAttachment(String chat, String peer, String wire) {
        try (var rows = getReadableDatabase().rawQuery("SELECT m.sequence,m.id,m.peer,m.conversation,m.text,p.digest,r.id,p.length,p.state,p.voice,p.audio_name,p.file_name,NULL " +
                "FROM attachments p JOIN messages m ON m.sequence=p.message LEFT JOIN rooms r ON r.conversation=m.conversation " +
                "WHERE m.outgoing=0 AND m.conversation=? AND m.peer=? AND m.id=?", new String[] { chat, peer, wire })) {
            return rows.moveToFirst() ? attachment(rows) : null;
        }
    }

    LanAttachment incomingAttachment(String chat, long id) {
        try (var rows = getReadableDatabase().rawQuery("SELECT m.sequence,m.id,m.peer,m.conversation,m.text,p.digest,r.id,p.length,p.state,p.voice,p.audio_name,p.file_name,NULL " +
                "FROM attachments p JOIN messages m ON m.sequence=p.message LEFT JOIN rooms r ON r.conversation=m.conversation " +
                "WHERE m.outgoing=0 AND m.conversation=? AND m.sequence=?", new String[] { chat, Long.toString(id) })) {
            return rows.moveToFirst() ? attachment(rows) : null;
        }
    }

    boolean pendingAttachment(String peer, String wire) {
        return DatabaseUtils.longForQuery(getReadableDatabase(),
                "SELECT EXISTS(SELECT 1 FROM attachment_targets WHERE peer=? AND wire=? AND state<2)",
                new String[] { peer, wire }) != 0;
    }

    List<LanAttachment> pendingAttachments() {
        try (var rows = getReadableDatabase().rawQuery("SELECT m.sequence,t.wire,t.peer,m.conversation,m.text,p.digest,r.id,p.length,t.state,p.voice,p.audio_name,p.file_name,m.id, " +
                "t.tried AS priority FROM attachment_targets t JOIN attachments p ON p.message=t.message JOIN messages m ON m.sequence=p.message " +
                "LEFT JOIN rooms r ON r.conversation=m.conversation WHERE t.state<2 AND NOT EXISTS " +
                "(SELECT 1 FROM invites i WHERE i.room=r.id AND i.peer=t.peer) " +
                "UNION ALL SELECT 0,wire,peer,NULL,NULL,NULL,group_id,0,?,0,NULL,NULL,NULL,tried FROM attachment_cancellations " +
                "ORDER BY priority", new String[] { Integer.toString(LanAttachment.CANCELLED) })) {
            var pending = new ArrayList<LanAttachment>();
            while (rows.moveToNext()) pending.add(attachment(rows));
            return pending;
        }
    }

    private LanAttachment attachment(Cursor row) {
        String key = row.isNull(11) ? null : documentKey(row.getLong(0), row.getString(12));
        return new LanAttachment(row.getLong(0), row.getString(1), row.getString(2), row.getString(3), row.getString(4),
                row.getString(5), row.getString(6), row.getLong(7), row.getInt(8), row.getInt(9) != 0,
                row.getString(10), row.getString(11), key);
    }

    static String documentKey(long sequence, String outgoingId) {
        return outgoingId != null ? "out-" + UUID.fromString(outgoingId) : "in-" + sequence;
    }

    java.util.Set<String> documentKeys() {
        var keys = new java.util.HashSet<String>();
        try (var rows = getReadableDatabase().rawQuery("SELECT m.sequence,m.id,m.outgoing FROM attachments p " +
                "JOIN messages m ON m.sequence=p.message WHERE p.file_name IS NOT NULL AND p.state IN (1,2)", null)) {
            while (rows.moveToNext()) keys.add(documentKey(rows.getLong(0), rows.getInt(2) != 0 ? rows.getString(1) : null));
        }
        return keys;
    }

    private static boolean fileSpace(SQLiteDatabase db, java.io.File directory, long length) {
        long available = (directory.isDirectory() ? directory : directory.getParentFile()).getUsableSpace();
        try (var rows = db.rawQuery("SELECT message,length FROM attachments " +
                "WHERE file_name IS NOT NULL AND state=1", null)) {
            while (rows.moveToNext()) {
                var partial = new java.io.File(directory, documentKey(rows.getLong(0), null) + ".part");
                long remaining = Math.max(0, rows.getLong(1) - partial.length());
                if (remaining > available - length) return false;
                available -= remaining;
            }
        }
        return length <= available;
    }

    boolean acceptDocument(LanAttachment offer, java.io.File directory) {
        var db = getWritableDatabase();
        db.beginTransaction();
        try {
            if (!fileSpace(db, directory, offer.length) || !updateAttachment(offer, LanAttachment.ACCEPTED, null)) return false;
            db.setTransactionSuccessful();
            return true;
        } finally { db.endTransaction(); }
    }

    long documentLength(String chat, long id) {
        try (var rows = getReadableDatabase().rawQuery("SELECT p.length FROM attachments p JOIN messages m ON m.sequence=p.message " +
                "WHERE p.message=? AND m.conversation=? AND p.state=2 AND p.file_name IS NOT NULL",
                new String[] { Long.toString(id), chat })) {
            return rows.moveToFirst() ? rows.getLong(0) : -1;
        }
    }

    String documentKey(String chat, long id) {
        try (var rows = getReadableDatabase().rawQuery("SELECT m.id,m.outgoing FROM attachments p JOIN messages m ON m.sequence=p.message " +
                "WHERE p.message=? AND m.conversation=? AND p.state=2 AND p.file_name IS NOT NULL",
                new String[] { Long.toString(id), chat })) {
            return rows.moveToFirst() ? documentKey(id, rows.getInt(1) != 0 ? rows.getString(0) : null) : null;
        }
    }

    void settleCancellation(String wire, boolean done) {
        var db = getWritableDatabase();
        if (done) db.delete("attachment_cancellations", "wire=?", new String[] { wire });
        else db.execSQL("UPDATE attachment_cancellations SET tried=? WHERE wire=?", new Object[] { System.currentTimeMillis(), wire });
    }

    void updateTarget(LanAttachment photo, int state) {
        getWritableDatabase().execSQL("UPDATE attachment_targets SET state=?,tried=? WHERE wire=? AND state<2",
                new Object[] { state, System.currentTimeMillis(), photo.id });
    }

    boolean updateAttachment(LanAttachment photo, int state, byte[] image) {
        var values = new ContentValues();
        values.put("state", state);
        if (image != null) values.put("data", image);
        return getWritableDatabase().update("attachments", values, "message=? AND state=?",
                new String[] { Long.toString(photo.message), Integer.toString(photo.state) }) == 1;
    }

    byte[] attachmentBytes(String chat, long id, LanAttachment.Kind kind) {
        try (var rows = getReadableDatabase().rawQuery("SELECT p.length FROM attachments p JOIN messages m ON m.sequence=p.message " +
                "WHERE p.message=? AND m.conversation=? AND p.state=2 AND p.data IS NOT NULL AND p.voice=? AND (p.audio_name IS NOT NULL)=CAST(? AS INTEGER)",
                new String[] { Long.toString(id), chat, kind == LanAttachment.Kind.VOICE ? "1" : "0",
                        kind == LanAttachment.Kind.AUDIO ? "1" : "0" })) {
            if (!rows.moveToFirst()) return null;
            int length = rows.getInt(0);
            if (!LanAttachment.validSize(length, kind)) return null;
            byte[] image = new byte[length];
            // Read in chunks so a maximum-size attachment fits even in a small CursorWindow.
            for (int offset = 0; offset < image.length;) {
                try (var part = getReadableDatabase().rawQuery("SELECT substr(data,?,262144) FROM attachments WHERE message=? AND state=2",
                        new String[] { Integer.toString(offset + 1), Long.toString(id) })) {
                    if (!part.moveToFirst() || part.isNull(0)) return null;
                    byte[] data = part.getBlob(0);
                    if (data.length == 0 || data.length > image.length - offset) return null;
                    System.arraycopy(data, 0, image, offset, data.length);
                    offset += data.length;
                }
            }
            return image;
        }
    }

    JSONObject conversations(int start) throws Exception {
        var chats = new JSONArray();
        boolean more;
        try (var rows = getReadableDatabase().rawQuery("SELECT list.id,list.title,list.kind,list.state, " +
                "COALESCE(MAX(m.stamp),0) AS updated, COALESCE(SUM(m.unread),0) AS unread FROM " +
                "(SELECT id,COALESCE(NULLIF(alias,''),title) AS title,0 AS kind,blocked AS state FROM contacts UNION ALL " +
                "SELECT conversation,title,1,state FROM rooms WHERE state<>2) list " +
                "LEFT JOIN messages m ON m.conversation=list.id GROUP BY list.id ORDER BY " +
                "CASE WHEN list.kind=1 AND list.state=0 THEN 0 ELSE 1 END,updated DESC,list.title COLLATE NOCASE,list.id LIMIT ? OFFSET ?",
                new String[] { Integer.toString(CONTACTS_PER_PAGE + 1), Integer.toString(Math.max(0, start)) })) {
            while (chats.length() < CONTACTS_PER_PAGE && rows.moveToNext()) {
                boolean group = rows.getInt(2) != 0;
                int state = rows.getInt(3);
                boolean writable = group ? state == LanGroup.JOINED : state == 0;
                chats.put(new JSONObject().put("id", rows.getString(0)).put("name", rows.getString(1)).put("group", group)
                        .put("canSend", writable).put("invited", group && state == LanGroup.INVITED)
                        .put("updated", rows.getLong(4)).put("unread", writable ? rows.getInt(5) : 0));
            }
            more = chats.length() == CONTACTS_PER_PAGE && rows.moveToNext();
        }
        return new JSONObject().put("state", "chats").put("chats", chats).put("more", more);
    }

    JSONObject history(String conversation, String before) throws Exception {
        long end = Long.MAX_VALUE;
        if (before != null) {
            end = sequence(before);
            if (end <= 0) return page(Collections.emptyList(), false);
        }
        var result = new ArrayList<JSONObject>();
        boolean group = conversation.startsWith(LanGroup.PREFIX);
        boolean more;
        try (var rows = getReadableDatabase().rawQuery("SELECT m.sequence,m.text,m.stamp,m.outgoing,m.delivered,m.unread, " +
                "COALESCE(NULLIF(c.alias,''),c.title),p.state,(SELECT MIN(t.state) FROM attachment_targets t WHERE t.message=m.sequence), " +
                "(SELECT COUNT(*) FROM attachment_targets t WHERE t.message=m.sequence AND t.state=2), " +
                "(SELECT COUNT(*) FROM attachment_targets t WHERE t.message=m.sequence),p.voice,p.length,p.audio_name,p.file_name,m.id FROM messages m " +
                "LEFT JOIN contacts c ON c.id=m.peer LEFT JOIN attachments p ON p.message=m.sequence " +
                "WHERE m.conversation=? AND m.sequence<? ORDER BY m.sequence DESC LIMIT ?",
                new String[] { conversation, Long.toString(end), Integer.toString(MESSAGES_PER_PAGE + 1) })) {
            while (result.size() < MESSAGES_PER_PAGE && rows.moveToNext()) {
                boolean outgoing = rows.getInt(3) != 0;
                var item = new JSONObject().put("key", (outgoing ? "o:" : "i:") + rows.getLong(0))
                        .put("text", rows.getString(1)).put("time", rows.getLong(2)).put("outgoing", outgoing)
                        .put("unread", rows.getInt(5) != 0);
                if (!group && rows.isNull(7)) item.put("wireId", rows.getString(15));
                if (group && !outgoing) item.put("author", rows.isNull(6) ? "Участник" : rows.getString(6));
                if (!rows.isNull(7)) {
                    int local = rows.getInt(7), target = rows.getInt(8);
                    int delivered = rows.getInt(9), targets = rows.getInt(10);
                    String state = LanAttachment.label(outgoing ? target : local);
                    if (outgoing && targets > 1 && target >= LanAttachment.COMPLETE && delivered > 0 && delivered < targets)
                        state = "partial";
                    boolean voice = rows.getInt(11) != 0;
                    var attachment = new JSONObject().put("id", Long.toString(rows.getLong(0)))
                            .put("state", state).put("canView", local == LanAttachment.COMPLETE);
                    if (voice) attachment.put("duration", ChatVoiceClip.milliseconds(rows.getInt(12)));
                    String audioName = rows.getString(13), fileName = rows.getString(14);
                    if (audioName != null || fileName != null)
                        attachment.put("name", fileName != null ? fileName : audioName).put("length", rows.getLong(12));
                    item.put(fileName != null ? "file" : audioName != null ? "audio" : voice ? "voice" : "photo", attachment);
                } else if (outgoing) {
                    int state = rows.getInt(4);
                    item.put("delivery", state == 0 ? "queued" : state == 1 ? "delivered" : state == 2 ? "partial" : "cancelled");
                }
                result.add(item);
            }
            more = result.size() == MESSAGES_PER_PAGE && rows.moveToNext();
        }
        Collections.reverse(result);
        return page(result, more);
    }

    static long sequence(String key) {
        if (!key.startsWith("i:") && !key.startsWith("o:")) return 0;
        try { return Long.parseLong(key.substring(2)); }
        catch (NumberFormatException error) { return 0; }
    }

    private JSONObject page(List<JSONObject> page, boolean more) throws Exception {
        return new JSONObject().put("state", "history").put("messages", new JSONArray(page)).put("more", more);
    }

    boolean deleteMessage(String conversation, String key) {
        long message = sequence(key);
        if (message <= 0) return false;
        int outgoing = key.startsWith("o:") ? 1 : 0;
        var db = getWritableDatabase();
        db.beginTransaction();
        try {
            String[] match = { conversation, Long.toString(message), Integer.toString(outgoing) };
            try (var row = db.rawQuery("SELECT id,peer FROM messages WHERE conversation=? AND sequence=? AND outgoing=?", match)) {
                if (!row.moveToFirst()) return true;
                String id = row.getString(0);
                if (outgoing == 0) rememberReceipt(db, conversation, row.getString(1), id);
                else {
                    db.execSQL("INSERT OR IGNORE INTO deleted_submissions(id) VALUES (?)", new Object[] { id });
                    db.execSQL("DELETE FROM deleted_submissions WHERE sequence NOT IN " +
                            "(SELECT sequence FROM deleted_submissions ORDER BY sequence DESC LIMIT 4096)");
                    db.execSQL("INSERT OR IGNORE INTO attachment_cancellations(wire,peer,group_id) " +
                            "SELECT t.wire,t.peer,r.id FROM attachment_targets t JOIN messages m ON m.sequence=t.message " +
                            "LEFT JOIN rooms r ON r.conversation=m.conversation WHERE t.message=? AND t.state<2",
                            new Object[] { message });
                    db.execSQL("DELETE FROM attachment_cancellations WHERE rowid NOT IN " +
                            "(SELECT rowid FROM attachment_cancellations ORDER BY rowid DESC LIMIT 256)");
                }
            }
            db.delete("messages", "conversation=? AND sequence=? AND outgoing=?", match);
            db.setTransactionSuccessful();
            return true;
        } finally { db.endTransaction(); }
    }

    void read(String conversation, List<String> keys) {
        var db = getWritableDatabase();
        db.beginTransaction();
        try {
            for (String key : keys) {
                long row = sequence(key);
                if (key.startsWith("i:") && row > 0) db.execSQL(
                        "UPDATE messages SET unread=0 WHERE conversation=? AND sequence=? AND outgoing=0",
                        new Object[] { conversation, row });
            }
            db.setTransactionSuccessful();
        } finally { db.endTransaction(); }
    }
}
