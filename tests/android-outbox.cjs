const test = require('node:test');
const assert = require('node:assert/strict');
const { readFileSync, unlinkSync } = require('node:fs');
const { randomUUID } = require('node:crypto');
const { tmpdir } = require('node:os');
const { join } = require('node:path');
const sqlite = process.getBuiltinModule?.('node:sqlite');

// Run the store's actual queries against a disposable SQLite database, with no Android device.
const source = readFileSync(join(__dirname,
  '../mobile/android/src/dev/orbit/launcher/mobile/LanChatStore.java'), 'utf8');
const statements = source.replace(/"\s*\+\s*"/g, '').split('"').filter((_, i) => i % 2);
function sql(prefix) {
  const matches = statements.filter(s => s.startsWith(prefix));
  assert.equal(matches.length, 1, prefix);
  return matches[0];
}

test('standalone outbox survives restart and excludes deleted and cancelled rows', {
  skip: sqlite ? false : 'node:sqlite requires Node 22.13 or later'
}, () => {
  const file = join(tmpdir(), 'orbit-outbox-' + randomUUID() + '.db');
  const open = () => new sqlite.DatabaseSync(file, { enableForeignKeyConstraints: true });
  let db = open();
  try {
    for (const statement of statements.filter(s => s.startsWith('CREATE TABLE '))) db.exec(statement);
    const queue = (seq, conversation, ...peers) => {
      db.prepare('INSERT INTO messages VALUES (?, ?, ?, ?, ?, ?, 1, 0, 0)')
        .run(seq, conversation, 'sender', 'id-' + seq, 'text', seq);
      for (const peer of peers) db.prepare(sql('INSERT INTO deliveries (message,peer) VALUES')).run(seq, peer);
    };
    const heads = () => db.prepare(sql('SELECT m.sequence,m.id,d.peer')).all()
      .map(row => row.sequence + '/' + row.peer).sort();
    const eligible = (seq, peer) => db.prepare(sql('SELECT count(*) FROM deliveries d JOIN messages'))
      .get(seq, peer)['count(*)'] === 1;
    queue(1, 'a', 'a');
    queue(2, 'a', 'a');
    db.exec("INSERT INTO rooms VALUES ('room-id','group','Friends','sender','[]',1)");
    queue(3, 'group', 'a', 'b');
    db.prepare(sql('UPDATE deliveries SET state=? WHERE message=?')).run(1, 3, 'a');
    assert.deepEqual(heads(), ['1/a', '3/b']);
    assert.ok(eligible(1, 'a') && eligible(3, 'b') && !eligible(3, 'a'));

    // Between route selection and the TLS handshake, delete the direct message and leave the room.
    db.prepare(sql('INSERT OR IGNORE INTO deleted_submissions')).run('id-1');
    db.prepare('DELETE FROM messages WHERE ' + sql('conversation=? AND sequence=? AND outgoing=?')).run('a', 1, 1);
    db.prepare(sql('UPDATE messages SET unread=0,delivered=')).run('group');
    assert.ok(!eligible(1, 'a') && !eligible(3, 'b'));
    db.close();
    db = null;
    db = open();
    assert.deepEqual(heads(), ['2/a']);
    assert.ok(eligible(2, 'a') && !eligible(1, 'a') && !eligible(3, 'b'));
    assert.equal(db.prepare(sql('SELECT count(*) FROM deleted_submissions')).get('id-1')['count(*)'], 1);
    // A delayed ACK for the deleted row cannot dequeue the replacement.
    const acknowledge = db.prepare(sql('UPDATE deliveries SET state=? WHERE message=?'));
    assert.equal(acknowledge.run(1, 1, 'a').changes, 0);
    assert.deepEqual(heads(), ['2/a']);
    assert.equal(acknowledge.run(1, 2, 'a').changes, 1);
    assert.deepEqual(heads(), []);
  } finally {
    db?.close();
    unlinkSync(file);
  }
});
