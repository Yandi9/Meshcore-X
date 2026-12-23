//! Everything the app keeps: radios, contacts, channels, messages and reactions, in one SQLite file.

use crate::error::Result;
use meshcore::*;
use rusqlite::{Connection, OptionalExtension, Row, params};
use std::path::Path;
use std::sync::{Mutex, MutexGuard};

pub fn now_ms() -> i64 {
    std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map_or(0, |d| d.as_millis() as i64)
}

pub fn now() -> u32 {
    (now_ms() / 1000) as u32
}

/// A conversation: with a contact (its row in the store) or on a channel of the radio.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum Chat {
    Contact(i64),
    Channel(u8),
}

impl Chat {
    fn columns(self) -> (Option<i64>, Option<u8>) {
        match self {
            Self::Contact(id) => (Some(id), None),
            Self::Channel(i) => (None, Some(i)),
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Status {
    Waiting = 0,
    Sending = 1,
    Retrying = 2,
    Sent = 3,
    Delivered = 4,
    Failed = 5,
}

impl Status {
    fn from(n: u8) -> Self {
        [Self::Waiting, Self::Sending, Self::Retrying, Self::Sent, Self::Delivered].get(usize::from(n)).copied().unwrap_or(Self::Failed)
    }
}

#[derive(Debug, Clone, PartialEq)]
pub struct Person {
    pub id: i64,
    pub contact: Contact,
    /// When this app last heard from it, in milliseconds.
    pub heard: i64,
    /// How many repeaters its last advert came through.
    pub advert_hops: Option<u8>,
    pub muted: bool,
    pub unread: u32,
    pub mentions: u32,
}

#[derive(Debug, Clone, PartialEq)]
pub struct Room {
    pub channel: Channel,
    pub muted: bool,
    pub unread: u32,
    pub mentions: u32,
    /// The region its messages stay in: `None` for the radio's own, `all`, or `region:NAME`.
    pub scope: Option<String>,
}

#[derive(Debug, Clone, PartialEq)]
pub struct Message {
    pub id: i64,
    pub chat: Chat,
    pub outgoing: bool,
    pub sender: Option<String>,
    pub text: String,
    /// The time in the packet, by its sender's clock.
    pub sent_at: u32,
    /// The time to show and sort by, in milliseconds.
    pub at: i64,
    pub status: Status,
    pub tries: u8,
    pub path_len: u8,
    pub path: Option<Vec<u8>>,
    pub snr: Option<f64>,
    pub trip_ms: Option<u32>,
    /// How often this radio heard a repeater pass it on.
    pub repeats: u32,
    pub mention: bool,
    /// Emoji, how many sent it, and whether this radio did.
    pub reactions: Vec<(String, u32, bool)>,
}

impl Message {
    pub fn new(chat: Chat, text: &str) -> Self {
        let at = now_ms();
        Self {
            id: 0,
            chat,
            outgoing: false,
            sender: None,
            text: text.into(),
            sent_at: (at / 1000) as u32,
            at,
            status: Status::Delivered,
            tries: 0,
            path_len: 0xFF,
            path: None,
            snr: None,
            trip_ms: None,
            repeats: 0,
            mention: false,
            reactions: vec![],
        }
    }
}

/// A line of the chat list.
#[derive(Debug, Clone, PartialEq)]
pub struct ChatRow {
    pub chat: Chat,
    pub name: String,
    pub public_channel: bool,
    pub muted: bool,
    pub pinned: bool,
    pub unread: u32,
    pub mentions: u32,
    pub last: Option<Message>,
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct RadioRow {
    pub id: String,
    pub name: String,
    pub model: String,
    pub version: String,
    /// When its contact list last changed, by the radio's clock.
    pub contacts_at: u32,
}

const SCHEMA: &str = "
CREATE TABLE radio(id TEXT PRIMARY KEY, name TEXT NOT NULL, model TEXT NOT NULL, version TEXT NOT NULL, contacts_at INTEGER NOT NULL DEFAULT 0, used_at INTEGER NOT NULL);
CREATE TABLE contact(id INTEGER PRIMARY KEY, radio TEXT NOT NULL, key BLOB NOT NULL, type INTEGER NOT NULL, flags INTEGER NOT NULL, path_len INTEGER NOT NULL,
    path BLOB NOT NULL, name TEXT NOT NULL, last_advert INTEGER NOT NULL, lat REAL NOT NULL, lon REAL NOT NULL, modified INTEGER NOT NULL,
    heard INTEGER NOT NULL DEFAULT 0, advert_hops INTEGER, muted INTEGER NOT NULL DEFAULT 0, unread INTEGER NOT NULL DEFAULT 0, mentions INTEGER NOT NULL DEFAULT 0,
    -- 1 while the radio knows it, 0 for a node that was only heard
    saved INTEGER NOT NULL DEFAULT 1, UNIQUE(radio, key));
CREATE TABLE channel(radio TEXT NOT NULL, idx INTEGER NOT NULL, name TEXT NOT NULL, secret BLOB NOT NULL, muted INTEGER NOT NULL DEFAULT 0, pinned INTEGER NOT NULL DEFAULT 0,
    unread INTEGER NOT NULL DEFAULT 0, mentions INTEGER NOT NULL DEFAULT 0, scope TEXT, PRIMARY KEY(radio, idx));
CREATE TABLE message(id INTEGER PRIMARY KEY, radio TEXT NOT NULL, contact INTEGER, channel INTEGER, outgoing INTEGER NOT NULL, sender TEXT, text TEXT NOT NULL,
    sent_at INTEGER NOT NULL, at INTEGER NOT NULL, status INTEGER NOT NULL, tries INTEGER NOT NULL DEFAULT 0, path_len INTEGER NOT NULL, path BLOB, snr REAL,
    trip_ms INTEGER, repeats INTEGER NOT NULL DEFAULT 0, mention INTEGER NOT NULL DEFAULT 0, dedup TEXT, UNIQUE(radio, dedup));
CREATE INDEX message_contact ON message(contact, at) WHERE contact IS NOT NULL;
CREATE INDEX message_channel ON message(radio, channel, at) WHERE channel IS NOT NULL;
CREATE TABLE reaction(message INTEGER NOT NULL REFERENCES message(id) ON DELETE CASCADE, emoji TEXT NOT NULL, sender TEXT NOT NULL, mine INTEGER NOT NULL,
    at INTEGER NOT NULL, PRIMARY KEY(message, sender, emoji)) WITHOUT ROWID;
PRAGMA user_version = 1;
";

pub struct Store(Mutex<Connection>);

const MESSAGE: &str = "SELECT id, contact, channel, outgoing, sender, text, sent_at, at, status, tries, path_len, path, snr, trip_ms, repeats, mention FROM message";
const CONTACT: &str = "SELECT id, key, type, flags, path_len, path, name, last_advert, lat, lon, modified, heard, advert_hops, muted, unread, mentions FROM contact";

fn message(r: &Row) -> rusqlite::Result<Message> {
    let chat = match r.get::<_, Option<i64>>(1)? {
        Some(c) => Chat::Contact(c),
        None => Chat::Channel(r.get(2)?),
    };
    Ok(Message {
        id: r.get(0)?,
        chat,
        outgoing: r.get(3)?,
        sender: r.get(4)?,
        text: r.get(5)?,
        sent_at: r.get(6)?,
        at: r.get(7)?,
        status: Status::from(r.get(8)?),
        tries: r.get(9)?,
        path_len: r.get(10)?,
        path: r.get(11)?,
        snr: r.get(12)?,
        trip_ms: r.get(13)?,
        repeats: r.get(14)?,
        mention: r.get(15)?,
        reactions: vec![],
    })
}

fn person(r: &Row) -> rusqlite::Result<Person> {
    Ok(Person {
        id: r.get(0)?,
        contact: Contact {
            key: r.get(1)?,
            type_raw: r.get(2)?,
            flags: r.get(3)?,
            path_len: r.get(4)?,
            path: r.get(5)?,
            name: r.get(6)?,
            last_advert: r.get(7)?,
            lat: r.get(8)?,
            lon: r.get(9)?,
            last_modified: r.get(10)?,
        },
        heard: r.get(11)?,
        advert_hops: r.get(12)?,
        muted: r.get(13)?,
        unread: r.get(14)?,
        mentions: r.get(15)?,
    })
}

impl Store {
    pub fn open(file: &Path) -> Result<Self> {
        Self::prepare(Connection::open(file)?)
    }

    pub fn in_memory() -> Result<Self> {
        Self::prepare(Connection::open_in_memory()?)
    }

    fn prepare(db: Connection) -> Result<Self> {
        db.execute_batch("PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL; PRAGMA foreign_keys = ON;")?;
        if db.query_row("PRAGMA user_version", [], |r| r.get::<_, i64>(0))? == 0 {
            db.execute_batch(&format!("BEGIN; {SCHEMA} COMMIT;"))?;
        }
        Ok(Self(Mutex::new(db)))
    }

    fn db(&self) -> MutexGuard<'_, Connection> {
        self.0.lock().unwrap()
    }

    // Radios

    pub fn save_radio(&self, r: &RadioRow) -> Result<()> {
        self.db().execute(
            "INSERT INTO radio(id, name, model, version, used_at) VALUES(?1, ?2, ?3, ?4, ?5)
             ON CONFLICT(id) DO UPDATE SET name = ?2, model = ?3, version = ?4, used_at = ?5",
            params![r.id, r.name, r.model, r.version, now_ms()],
        )?;
        Ok(())
    }

    /// The radio used last.
    pub fn last_radio(&self) -> Result<Option<RadioRow>> {
        self.radio_where("ORDER BY used_at DESC LIMIT 1", [])
    }

    pub fn radio(&self, id: &str) -> Result<Option<RadioRow>> {
        self.radio_where("WHERE id = ?1", [id])
    }

    fn radio_where(&self, rest: &str, p: impl rusqlite::Params) -> Result<Option<RadioRow>> {
        let row = |r: &Row| Ok(RadioRow { id: r.get(0)?, name: r.get(1)?, model: r.get(2)?, version: r.get(3)?, contacts_at: r.get(4)? });
        Ok(self.db().query_row(&format!("SELECT id, name, model, version, contacts_at FROM radio {rest}"), p, row).optional()?)
    }

    // Contacts

    /// Saves contacts as the radio has them. With `all`, the others are no longer on the radio.
    pub fn save_contacts(&self, radio: &str, list: &[Contact], all: bool, changed_at: Option<u32>) -> Result<()> {
        let mut db = self.db();
        let t = db.transaction()?;
        if all {
            t.execute("UPDATE contact SET saved = 0 WHERE radio = ?1", [radio])?;
        }
        for c in list {
            upsert(&t, radio, c, true)?;
        }
        if let Some(at) = changed_at {
            t.execute("UPDATE radio SET contacts_at = ?2 WHERE id = ?1", params![radio, at])?;
        }
        Ok(t.commit()?)
    }

    /// A node that was heard but isn't in the radio's contacts. True when it's new.
    pub fn save_heard_node(&self, radio: &str, c: &Contact) -> Result<bool> {
        let db = self.db();
        let known: Option<bool> = db.query_row("SELECT saved FROM contact WHERE radio = ?1 AND key = ?2", params![radio, c.key], |r| r.get(0)).optional()?;
        if known != Some(true) {
            upsert(&db, radio, c, false)?;
            db.execute("UPDATE contact SET heard = ?3 WHERE radio = ?1 AND key = ?2", params![radio, c.key, now_ms()])?;
        }
        Ok(known.is_none())
    }

    pub fn contacts(&self, radio: &str) -> Result<Vec<Person>> {
        self.people("WHERE radio = ?1 AND saved = 1", [radio])
    }

    pub fn heard_nodes(&self, radio: &str) -> Result<Vec<Person>> {
        self.people("WHERE radio = ?1 AND saved = 0 AND heard > 0 ORDER BY heard DESC", [radio])
    }

    pub fn contact(&self, id: i64) -> Result<Option<Person>> {
        Ok(self.people("WHERE id = ?1", [id])?.pop())
    }

    pub fn contact_by_prefix(&self, radio: &str, prefix: &[u8]) -> Result<Option<Person>> {
        Ok(self.people("WHERE radio = ?1 AND saved = 1 AND substr(key, 1, ?3) = ?2 LIMIT 1", params![radio, prefix, prefix.len() as i64])?.pop())
    }

    fn people(&self, rest: &str, p: impl rusqlite::Params) -> Result<Vec<Person>> {
        let db = self.db();
        let mut q = db.prepare_cached(&format!("{CONTACT} {rest}"))?;
        Ok(q.query_map(p, person)?.collect::<rusqlite::Result<_>>()?)
    }

    pub fn remove_contact(&self, radio: &str, key: &Key) -> Result<()> {
        self.db().execute("UPDATE contact SET saved = 0, heard = 0, unread = 0, mentions = 0 WHERE radio = ?1 AND key = ?2", params![radio, key])?;
        Ok(())
    }

    /// False when it's not a contact.
    pub fn heard_contact(&self, radio: &str, key: &Key) -> Result<bool> {
        Ok(self.db().execute("UPDATE contact SET heard = ?3 WHERE radio = ?1 AND key = ?2 AND saved = 1", params![radio, key, now_ms()])? > 0)
    }

    pub fn set_advert_hops(&self, radio: &str, key: &[u8], hops: usize) -> Result<()> {
        self.db().execute("UPDATE contact SET advert_hops = ?3 WHERE radio = ?1 AND key = ?2", params![radio, key, hops as i64])?;
        Ok(())
    }

    // Channels

    pub fn channels(&self, radio: &str) -> Result<Vec<Room>> {
        let db = self.db();
        let mut q = db.prepare_cached("SELECT idx, name, secret, muted, unread, mentions, scope FROM channel WHERE radio = ?1 ORDER BY idx")?;
        let rows = q.query_map([radio], |r| {
            let channel = Channel { index: r.get(0)?, name: r.get(1)?, secret: r.get(2)? };
            Ok(Room { channel, muted: r.get(3)?, unread: r.get(4)?, mentions: r.get(5)?, scope: r.get(6)? })
        })?;
        Ok(rows.collect::<rusqlite::Result<_>>()?)
    }

    /// Saves a channel. Another channel in the same slot starts afresh, without the messages of the one before.
    pub fn save_channel(&self, radio: &str, c: &Channel) -> Result<()> {
        let db = self.db();
        let before: Option<[u8; 16]> =
            db.query_row("SELECT secret FROM channel WHERE radio = ?1 AND idx = ?2", params![radio, c.index], |r| r.get(0)).optional()?;
        if before.is_some_and(|s| s != c.secret) {
            remove_channel(&db, radio, c.index)?;
        }
        db.execute(
            "INSERT INTO channel(radio, idx, name, secret) VALUES(?1, ?2, ?3, ?4) ON CONFLICT(radio, idx) DO UPDATE SET name = ?3",
            params![radio, c.index, c.name, c.secret],
        )?;
        Ok(())
    }

    pub fn remove_channel(&self, radio: &str, index: u8) -> Result<()> {
        remove_channel(&self.db(), radio, index)
    }

    // Chats

    /// The chats to list: every channel, and contacts with messages. Pinned ones first, then by their last message.
    pub fn chats(&self, radio: &str) -> Result<Vec<ChatRow>> {
        let mut rows: Vec<ChatRow> = vec![];
        let db = self.db();
        let last = |what: &str, id: i64| -> rusqlite::Result<Option<Message>> {
            db.prepare_cached(&format!("{MESSAGE} WHERE radio = ?1 AND {what} = ?2 ORDER BY at DESC, id DESC LIMIT 1"))?
                .query_row(params![radio, id], message)
                .optional()
        };
        let mut q = db.prepare_cached("SELECT idx, name, muted, pinned, unread, mentions, secret FROM channel WHERE radio = ?1")?;
        let mut r = q.query([radio])?;
        while let Some(r) = r.next()? {
            let index: u8 = r.get(0)?;
            let name: String = r.get(1)?;
            rows.push(ChatRow {
                chat: Chat::Channel(index),
                name: if name.is_empty() { format!("Channel {index}") } else { name },
                public_channel: r.get::<_, [u8; 16]>(6)? == PUBLIC_CHANNEL_SECRET,
                muted: r.get(2)?,
                pinned: r.get(3)?,
                unread: r.get(4)?,
                mentions: r.get(5)?,
                last: last("channel", index.into())?,
            });
        }
        let mut q = db.prepare_cached(
            "SELECT id, name, muted, flags & 1, unread, mentions FROM contact c WHERE radio = ?1 AND EXISTS(SELECT 1 FROM message WHERE contact = c.id)",
        )?;
        let mut r = q.query([radio])?;
        while let Some(r) = r.next()? {
            let id: i64 = r.get(0)?;
            rows.push(ChatRow {
                chat: Chat::Contact(id),
                name: r.get(1)?,
                public_channel: false,
                muted: r.get(2)?,
                pinned: r.get(3)?,
                unread: r.get(4)?,
                mentions: r.get(5)?,
                last: last("contact", id)?,
            });
        }
        rows.sort_by_key(|c| (!c.pinned, std::cmp::Reverse(c.last.as_ref().map_or(0, |m| m.at))));
        Ok(rows)
    }

    pub fn add_unread(&self, radio: &str, chat: Chat, mention: bool) -> Result<()> {
        self.on_chat(radio, chat, "unread = unread + 1, mentions = mentions + ?3", mention)
    }

    pub fn mark_read(&self, radio: &str, chat: Chat) -> Result<()> {
        self.on_chat(radio, chat, "unread = 0, mentions = ?3", 0)
    }

    pub fn set_muted(&self, radio: &str, chat: Chat, muted: bool) -> Result<()> {
        self.on_chat(radio, chat, "muted = ?3", muted)
    }

    fn on_chat(&self, radio: &str, chat: Chat, set: &str, value: impl rusqlite::ToSql) -> Result<()> {
        let (sql, id) = match chat {
            Chat::Contact(id) => (format!("UPDATE contact SET {set} WHERE radio = ?1 AND id = ?2"), id),
            Chat::Channel(i) => (format!("UPDATE channel SET {set} WHERE radio = ?1 AND idx = ?2"), i.into()),
        };
        self.db().execute(&sql, params![radio, id, value])?;
        Ok(())
    }

    // Messages

    /// Saves a message and gives it its id. `None` when it's already there.
    pub fn add_message(&self, radio: &str, m: &Message, dedup: Option<&str>) -> Result<Option<i64>> {
        let (contact, channel) = m.chat.columns();
        let db = self.db();
        let added = db.execute(
            "INSERT OR IGNORE INTO message(radio, contact, channel, outgoing, sender, text, sent_at, at, status, path_len, path, snr, mention, dedup)
             VALUES(?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13, ?14)",
            params![
                radio, contact, channel, m.outgoing, m.sender, m.text, m.sent_at, m.at, m.status as u8, m.path_len, m.path, m.snr, m.mention, dedup
            ],
        )?;
        Ok((added > 0).then(|| db.last_insert_rowid()))
    }

    /// The newest messages of a chat, oldest first, with their reactions.
    pub fn messages(&self, radio: &str, chat: Chat, limit: usize) -> Result<Vec<Message>> {
        let db = self.db();
        let (contact, channel) = chat.columns();
        let which = if contact.is_some() { "contact = ?2" } else { "channel = ?2" };
        let id = contact.or(channel.map(i64::from));
        let mut q = db.prepare_cached(&format!("{MESSAGE} WHERE radio = ?1 AND {which} ORDER BY at DESC, id DESC LIMIT ?3"))?;
        let mut list: Vec<Message> = q.query_map(params![radio, id, limit as i64], message)?.collect::<rusqlite::Result<_>>()?;
        list.reverse();
        let mut q = db.prepare_cached("SELECT emoji, count(*), max(mine) FROM reaction WHERE message = ?1 GROUP BY emoji ORDER BY 2 DESC, min(at)")?;
        for m in &mut list {
            m.reactions = q.query_map([m.id], |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)))?.collect::<rusqlite::Result<_>>()?;
        }
        Ok(list)
    }

    pub fn message(&self, id: i64) -> Result<Option<Message>> {
        Ok(self.db().query_row(&format!("{MESSAGE} WHERE id = ?1"), [id], message).optional()?)
    }

    pub fn has_message(&self, radio: &str, dedup: &str) -> Result<bool> {
        Ok(self.db().query_row("SELECT EXISTS(SELECT 1 FROM message WHERE radio = ?1 AND dedup = ?2)", params![radio, dedup], |r| r.get(0))?)
    }

    pub fn delete_message(&self, id: i64) -> Result<()> {
        self.db().execute("DELETE FROM message WHERE id = ?1", [id])?;
        Ok(())
    }

    /// Changes the status, unless the message has arrived already. True when it was changed.
    pub fn set_status(&self, id: i64, s: Status) -> Result<bool> {
        Ok(self.db().execute("UPDATE message SET status = ?2 WHERE id = ?1 AND status <> 4", params![id, s as u8])? > 0)
    }

    /// Sending again starts over, with a new time.
    pub fn restart_message(&self, id: i64, sent_at: u32) -> Result<()> {
        self.db().execute("UPDATE message SET status = 0, tries = 0, repeats = 0, trip_ms = NULL, sent_at = ?2 WHERE id = ?1", params![id, sent_at])?;
        Ok(())
    }

    pub fn set_tries(&self, id: i64, tries: u8) -> Result<()> {
        self.db().execute("UPDATE message SET tries = ?2 WHERE id = ?1", params![id, tries])?;
        Ok(())
    }

    pub fn set_delivered(&self, id: i64, trip_ms: u32) -> Result<()> {
        self.db().execute("UPDATE message SET status = 4, trip_ms = ?2 WHERE id = ?1", params![id, trip_ms])?;
        Ok(())
    }

    /// Messages that were still being sent.
    pub fn unsent(&self, radio: &str) -> Result<Vec<Message>> {
        let db = self.db();
        let mut q = db.prepare_cached(&format!("{MESSAGE} WHERE radio = ?1 AND outgoing = 1 AND status < 3 ORDER BY id"))?;
        Ok(q.query_map([radio], message)?.collect::<rusqlite::Result<_>>()?)
    }

    /// Finds a channel message by what's in its packet.
    pub fn find_channel_message(&self, radio: &str, channel: u8, outgoing: bool, sender: Option<&str>, sent_at: u32, text: &str) -> Result<Option<Message>> {
        let sql = format!(
            "{MESSAGE} WHERE radio = ?1 AND channel = ?2 AND outgoing = ?3 AND sent_at = ?4 AND text = ?5 AND (?3 OR sender IS ?6) ORDER BY id DESC LIMIT 1"
        );
        Ok(self.db().prepare_cached(&sql)?.query_row(params![radio, channel, outgoing, sent_at, text, sender], message).optional()?)
    }

    pub fn add_repeat(&self, id: i64) -> Result<()> {
        self.db().execute("UPDATE message SET repeats = repeats + 1 WHERE id = ?1", [id])?;
        Ok(())
    }

    /// The path a received message took, once it's known from the packet itself.
    pub fn set_path(&self, id: i64, path_len: u8, path: &[u8]) -> Result<()> {
        self.db().execute("UPDATE message SET path_len = ?2, path = ?3 WHERE id = ?1 AND path IS NULL", params![id, path_len, path])?;
        Ok(())
    }

    /// False when this sender already reacted like that, or the message is gone.
    pub fn add_reaction(&self, message: i64, emoji: &str, sender: &str, mine: bool) -> Result<bool> {
        let sql = "INSERT OR IGNORE INTO reaction SELECT id, ?2, ?3, ?4, ?5 FROM message WHERE id = ?1";
        Ok(self.db().execute(sql, params![message, emoji, sender, mine, now_ms()])? > 0)
    }
}

fn upsert(db: &Connection, radio: &str, c: &Contact, saved: bool) -> Result<()> {
    db.prepare_cached(
        "INSERT INTO contact(radio, key, type, flags, path_len, path, name, last_advert, lat, lon, modified, saved) VALUES(?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12)
         ON CONFLICT(radio, key) DO UPDATE SET type = ?3, flags = ?4, path_len = ?5, path = ?6, name = ?7, last_advert = ?8, lat = ?9, lon = ?10, modified = ?11, saved = ?12",
    )?
    .execute(params![radio, c.key, c.type_raw, c.flags, c.path_len, c.path, c.name, c.last_advert, c.lat, c.lon, c.last_modified, saved])?;
    Ok(())
}

fn remove_channel(db: &Connection, radio: &str, index: u8) -> Result<()> {
    db.execute("DELETE FROM channel WHERE radio = ?1 AND idx = ?2", params![radio, index])?;
    db.execute("DELETE FROM message WHERE radio = ?1 AND channel = ?2", params![radio, index])?;
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    fn contact(n: u8, name: &str) -> Contact {
        Contact { key: [n; 32], type_raw: 1, flags: 0, path_len: FLOOD, path: vec![], name: name.into(), last_advert: 5, lat: 1.5, lon: -2.5, last_modified: 6 }
    }

    fn store() -> Store {
        let s = Store::in_memory().unwrap();
        s.save_radio(&RadioRow { id: "r".into(), name: "Test".into(), ..Default::default() }).unwrap();
        s
    }

    #[test]
    fn contacts_follow_the_radio() {
        let s = store();
        s.save_contacts("r", &[contact(1, "A"), contact(2, "B")], true, Some(77)).unwrap();
        assert_eq!(s.radio("r").unwrap().unwrap().contacts_at, 77);
        let a = s.contact_by_prefix("r", &[1; 6]).unwrap().unwrap();
        assert_eq!(a.contact, contact(1, "A"));
        assert_eq!(s.contact_by_prefix("other", &[1; 6]).unwrap(), None);
        s.add_unread("r", Chat::Contact(a.id), false).unwrap();
        // A change to one keeps the others; its own unread count stays too.
        s.save_contacts("r", &[contact(1, "A2")], false, None).unwrap();
        let a = s.contact(a.id).unwrap().unwrap();
        assert_eq!((a.contact.name.as_str(), a.unread, s.contacts("r").unwrap().len()), ("A2", 1, 2));
        // Gone from the radio, and only heard since.
        s.save_contacts("r", &[contact(2, "B")], true, None).unwrap();
        assert_eq!(s.contacts("r").unwrap().len(), 1);
        assert!(!s.save_heard_node("r", &contact(2, "B")).unwrap());
        assert!(s.save_heard_node("r", &contact(3, "C")).unwrap() && !s.save_heard_node("r", &contact(3, "C")).unwrap());
        assert_eq!(s.heard_nodes("r").unwrap().iter().map(|p| p.contact.name.as_str()).collect::<Vec<_>>(), ["C"]);
        assert!(!s.heard_contact("r", &[3; 32]).unwrap() && s.heard_contact("r", &[2; 32]).unwrap());
    }

    #[test]
    fn messages_and_chats() {
        let s = store();
        s.save_contacts("r", &[contact(1, "A"), contact(2, "Silent")], true, None).unwrap();
        let a = Chat::Contact(s.contact_by_prefix("r", &[1]).unwrap().unwrap().id);
        for (i, name) in ["Public", "#test"].into_iter().enumerate() {
            s.save_channel("r", &Channel { index: i as u8, name: name.into(), secret: [i as u8; 16] }).unwrap();
        }
        let add = |chat, text: &str, at, dedup| s.add_message("r", &Message { at, sender: Some("A".into()), ..Message::new(chat, text) }, dedup).unwrap();
        let first = add(Chat::Channel(1), "one", 10, Some("x")).unwrap();
        assert_eq!(add(Chat::Channel(1), "one", 10, Some("x")), None);
        assert!(s.has_message("r", "x").unwrap() && !s.has_message("q", "x").unwrap());
        add(Chat::Channel(1), "two", 20, None).unwrap();
        add(a, "direct", 15, None).unwrap();
        let names = |s: &Store| s.chats("r").unwrap().into_iter().map(|c| c.name).collect::<Vec<_>>();
        assert_eq!(names(&s), ["#test", "A", "Public"]);
        assert_eq!(s.chats("r").unwrap()[0].last.as_ref().unwrap().text, "two");
        // A favourite contact is on top.
        s.save_contacts("r", &[Contact { flags: flags::FAVORITE, ..contact(1, "A") }], false, None).unwrap();
        assert_eq!(names(&s), ["A", "#test", "Public"]);

        assert!(s.add_reaction(first, "👍", "B", false).unwrap() && !s.add_reaction(first, "👍", "B", false).unwrap());
        assert!(s.add_reaction(first, "🔥", "B", false).unwrap() && s.add_reaction(first, "🔥", "me", true).unwrap());
        assert!(!s.add_reaction(999, "🔥", "me", true).unwrap());
        let list = s.messages("r", Chat::Channel(1), 50).unwrap();
        assert_eq!(list.iter().map(|m| m.text.as_str()).collect::<Vec<_>>(), ["one", "two"]);
        assert_eq!(list[0].reactions, [("🔥".to_owned(), 2, true), ("👍".to_owned(), 1, false)]);
        assert_eq!(s.messages("r", Chat::Channel(1), 1).unwrap()[0].text, "two");
        s.delete_message(first).unwrap();
        assert_eq!(s.db().query_row("SELECT count(*) FROM reaction", [], |r| r.get::<_, i64>(0)).unwrap(), 0);

        s.add_unread("r", Chat::Channel(1), true).unwrap();
        s.add_unread("r", Chat::Channel(1), false).unwrap();
        let c = |s: &Store| s.channels("r").unwrap().into_iter().find(|c| c.channel.index == 1).map(|c| (c.unread, c.mentions));
        assert_eq!(c(&s), Some((2, 1)));
        s.mark_read("r", Chat::Channel(1)).unwrap();
        assert_eq!(c(&s), Some((0, 0)));
        // Another channel in the slot doesn't inherit anything; a new name does.
        s.save_channel("r", &Channel { index: 1, name: "renamed".into(), secret: [1; 16] }).unwrap();
        assert_eq!(s.messages("r", Chat::Channel(1), 50).unwrap().len(), 1);
        s.save_channel("r", &Channel { index: 1, name: "new".into(), secret: [9; 16] }).unwrap();
        assert_eq!(s.messages("r", Chat::Channel(1), 50).unwrap().len(), 0);
    }

    #[test]
    fn a_delivered_message_stays_delivered() {
        let s = store();
        let id = s.add_message("r", &Message { outgoing: true, status: Status::Waiting, ..Message::new(Chat::Channel(0), "x") }, None).unwrap().unwrap();
        assert_eq!(s.unsent("r").unwrap().len(), 1);
        assert!(s.set_status(id, Status::Sent).unwrap());
        s.set_delivered(id, 420).unwrap();
        assert!(!s.set_status(id, Status::Failed).unwrap());
        let m = s.message(id).unwrap().unwrap();
        assert_eq!((m.status, m.trip_ms, s.unsent("r").unwrap().len()), (Status::Delivered, Some(420), 0));
    }
}
