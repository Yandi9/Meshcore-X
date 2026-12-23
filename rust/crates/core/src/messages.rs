//! Sending and receiving messages: acknowledgements, retries, reactions and repeats.

use crate::app::{App, Change};
use crate::error::{Error, Result, other};
use crate::link::spawn;
use crate::reactions::{self, Reaction};
use crate::session::Session;
use crate::store::{Chat, ChatRow, Message, Status, now, now_ms};
use crate::text;
use meshcore::*;
use std::collections::hash_map::Entry;
use std::collections::{HashMap, HashSet, VecDeque};
use std::sync::{Arc, Condvar, Mutex};
use std::time::{Duration, Instant};

pub const MAX_DIRECT_BYTES: usize = 150;
/// A late acknowledgement still counts for this long.
const LATE: Duration = Duration::from_secs(30);
/// How many messages back a reaction can be for.
const REACTION_REACH: usize = 300;

/// The name goes along with every channel message, so a long one leaves less room.
pub fn max_channel_bytes(name: &str) -> usize {
    139usize.saturating_sub(name.len().max(1) + 2)
}

/// A direct message that waits for its acknowledgement.
struct Pending {
    codes: Vec<[u8; 4]>,
    sent: Instant,
    /// Set when all tries are done.
    until: Option<Instant>,
    arrived: bool,
}

#[derive(Default)]
pub struct Outgoing {
    /// What each chat still has to send, in order; there is a thread for each chat in here.
    queues: Mutex<HashMap<Chat, VecDeque<(String, i64)>>>,
    pending: Mutex<HashMap<i64, Pending>>,
    news: Condvar,
    /// Direct messages the lost connection cut off. They're sent when the radio is back.
    interrupted: Mutex<HashSet<i64>>,
    /// The region the radio was told last. Held while sending: the region is for the next message only.
    region: Mutex<Option<String>>,
}

impl Outgoing {
    pub fn connection_lost(&self) {
        self.forget_region();
        let _pending = self.pending.lock().unwrap();
        self.news.notify_all();
    }

    pub fn forget_region(&self) {
        *self.region.lock().unwrap() = None;
    }

    fn expect(&self, id: i64, code: [u8; 4]) {
        let mut p = self.pending.lock().unwrap();
        let p = p.entry(id).or_insert_with(|| Pending { codes: vec![], sent: Instant::now(), until: None, arrived: false });
        p.codes.push(code);
        p.sent = Instant::now();
    }

    fn arrived(&self, id: i64) -> bool {
        self.pending.lock().unwrap().get(&id).is_some_and(|p| p.arrived)
    }

    /// Waits for the acknowledgement. False when it didn't come, or the connection is gone.
    fn wait(&self, id: i64, time: Duration, session: &Session) -> bool {
        let p = self.pending.lock().unwrap();
        let still = |p: &mut HashMap<i64, Pending>| session.is_alive() && p.get(&id).is_some_and(|p| !p.arrived);
        self.news.wait_timeout_while(p, time, still).unwrap().0.get(&id).is_some_and(|p| p.arrived)
    }

    fn forget(&self, id: i64) {
        self.pending.lock().unwrap().remove(&id);
    }
}

/// What helps to make sense of arriving packets.
#[derive(Default)]
pub struct Incoming {
    /// The chat on screen: its messages are read as they come.
    open: Option<Chat>,
    /// Channel messages as they were heard over the air, a moment before the radio hands them over.
    heard: VecDeque<(u8, u32, String, u8, Vec<u8>)>,
    /// Reactions that came before their message.
    early: VecDeque<(Chat, String, Reaction)>,
}

impl App {
    // What the chat screens show

    pub fn chats(&self) -> Result<Vec<ChatRow>> {
        self.radio_id().map_or(Ok(vec![]), |r| self.store.chats(&r))
    }

    pub fn messages(&self, chat: Chat, limit: usize) -> Result<Vec<Message>> {
        self.radio_id().map_or(Ok(vec![]), |r| self.store.messages(&r, chat, limit))
    }

    pub fn message(&self, id: i64) -> Result<Option<Message>> {
        self.store.message(id)
    }

    /// Says which chat is on screen, which reads it.
    pub fn show_chat(&self, chat: Option<Chat>) -> Result<()> {
        self.incoming.lock().unwrap().open = chat;
        if let (Some(c), Some(radio)) = (chat, self.radio_id()) {
            self.store.mark_read(&radio, c)?;
            self.changed(Change::Chats);
        }
        Ok(())
    }

    pub fn set_muted(&self, chat: Chat, muted: bool) -> Result<()> {
        self.store.set_muted(&self.radio_id().ok_or(Error::NotConnected)?, chat, muted)?;
        self.changed(Change::Chats);
        Ok(())
    }

    /// How many bytes a message in this chat may have.
    pub fn max_bytes(&self, chat: Chat) -> usize {
        match chat {
            Chat::Contact(_) => MAX_DIRECT_BYTES,
            Chat::Channel(_) => max_channel_bytes(&self.radio_name().unwrap_or_default()),
        }
    }

    // Sending

    /// Saves a message and sends it in the background.
    pub fn send(self: &Arc<Self>, chat: Chat, text: &str) -> Result<i64> {
        self.session()?;
        let radio = self.radio_id().ok_or(Error::NotConnected)?;
        let text = text.trim();
        let max = self.max_bytes(chat);
        if text.is_empty() {
            return other("There's nothing to send.");
        }
        if text.len() > max {
            return other(format!("Message is too long (max {max} bytes)."));
        }
        if let Chat::Contact(id) = chat {
            let kind = self.store.contact(id)?.map(|p| p.contact.kind());
            if kind != Some(ContactType::Chat) {
                return other("Only people can get direct messages.");
            }
        }
        let m = Message { outgoing: true, status: Status::Waiting, ..Message::new(chat, text) };
        let id = self.store.add_message(&radio, &m, None)?.unwrap_or(0);
        self.message_changed(chat);
        self.queue(chat, radio, id);
        Ok(id)
    }

    /// Sends a message again, as a new one.
    pub fn send_again(self: &Arc<Self>, id: i64) -> Result<()> {
        self.session()?;
        let radio = self.radio_id().ok_or(Error::NotConnected)?;
        if let Some(m) = self.store.message(id)?.filter(|m| m.outgoing && matches!(m.status, Status::Failed | Status::Sent)) {
            self.out.forget(id);
            self.store.restart_message(id, now())?;
            self.message_changed(m.chat);
            self.queue(m.chat, radio, id);
        }
        Ok(())
    }

    pub fn delete_message(&self, id: i64) -> Result<()> {
        if let Some(m) = self.store.message(id)? {
            self.store.delete_message(id)?;
            self.message_changed(m.chat);
        }
        Ok(())
    }

    /// Nothing is being sent.
    #[cfg(test)]
    pub(crate) fn out_is_empty(&self) -> bool {
        self.out.queues.lock().unwrap().is_empty()
    }

    fn message_changed(&self, chat: Chat) {
        self.changed(Change::Messages(chat));
        self.changed(Change::Chats);
    }

    fn set_status(&self, chat: Chat, id: i64, s: Status) -> Result<()> {
        if self.store.set_status(id, s)? {
            self.message_changed(chat);
        }
        Ok(())
    }

    fn queue(self: &Arc<Self>, chat: Chat, radio: String, id: i64) {
        match self.out.queues.lock().unwrap().entry(chat) {
            Entry::Occupied(mut e) => e.get_mut().push_back((radio, id)),
            Entry::Vacant(e) => {
                e.insert([(radio, id)].into());
                let app = self.clone();
                spawn("send", move || app.send_queued(chat));
            }
        }
    }

    fn send_queued(self: &Arc<Self>, chat: Chat) {
        loop {
            // Stays in the queue while it's being sent, so it's known to be on its way.
            let next = {
                let mut q = self.out.queues.lock().unwrap();
                match q.get(&chat).and_then(|q| q.front()) {
                    Some(n) => n.clone(),
                    None => {
                        q.remove(&chat);
                        return;
                    }
                }
            };
            let (radio, id) = &next;
            let result = match chat {
                Chat::Contact(contact) => self.send_direct(radio, id.to_owned(), contact),
                Chat::Channel(channel) => self.send_channel(radio, id.to_owned(), channel),
            };
            if let Some(q) = self.out.queues.lock().unwrap().get_mut(&chat) {
                q.pop_front();
            }
            match result {
                Ok(Next::Done) => {}
                Ok(Next::Later) => {
                    self.out.interrupted.lock().unwrap().insert(*id);
                    // The connection may be back already.
                    if self.session_of(radio).is_ok() {
                        let _ = self.resume_unsent(radio);
                    }
                }
                Err(e) => {
                    self.out.forget(*id);
                    let _ = self.set_status(chat, *id, Status::Failed);
                    if e != Error::NotConnected {
                        self.changed(Change::Notice(e.to_string()));
                    }
                }
            }
        }
    }

    /// The session, if it's still the same radio.
    fn session_of(&self, radio: &str) -> Result<(Arc<Session>, SelfInfo)> {
        let l = self.live();
        match (&l.session, &l.radio) {
            (Some(s), Some(r)) if r.id == radio && s.is_alive() => Ok((s.clone(), r.info.clone())),
            _ => Err(Error::NotConnected),
        }
    }

    fn send_channel(&self, radio: &str, id: i64, channel: u8) -> Result<Next> {
        let Some(m) = self.store.message(id)? else { return Ok(Next::Done) };
        let (session, _) = self.session_of(radio)?;
        self.set_status(m.chat, id, Status::Sending)?;
        self.in_region(&session, Some(channel), || session.command(&build::send_channel_text(channel, m.sent_at, &m.text)))?;
        self.set_status(m.chat, id, Status::Sent)?;
        Ok(Next::Done)
    }

    /// Tries the known path first. Then it's forgotten, and the message goes everywhere.
    fn send_direct(&self, radio: &str, id: i64, contact: i64) -> Result<Next> {
        let (Some(m), Some(to)) = (self.store.message(id)?, self.store.contact(contact)?) else { return Ok(Next::Done) };
        let (session, me) = self.session_of(radio)?;
        let (key, path_before) = (to.contact.key, to.contact.path_len);
        let s = self.settings();
        let (direct, flood) = (s.direct_attempts.clamp(1, 4), s.flood_attempts.min(4));
        self.set_status(m.chat, id, Status::Sending)?;
        let mut arrived = false;
        for attempt in 0..direct + flood {
            if attempt > 0 {
                self.store.set_tries(id, attempt)?;
                self.set_status(m.chat, id, Status::Retrying)?;
            }
            if attempt == direct && !self.store.contact(contact)?.is_none_or(|p| p.contact.is_flood()) {
                // Best effort: the message can still go the old way.
                let _ = session.command(&build::for_node(Command::ResetPath, &key));
                let _ = self.reread_contact(&session, &key);
            }
            self.out.expect(id, crypto::expected_ack(m.sent_at, attempt, &m.text, &me.key));
            let frame = build::send_text(&key, TextType::Plain, attempt, m.sent_at, &m.text);
            let sent = match self.in_region(&session, None, || session.send(&frame)) {
                Ok(s) => s,
                Err(_) if !session.is_alive() => return self.keep(id, m.chat),
                Err(e) => return Err(e),
            };
            self.out.expect(id, sent.ack);
            if attempt == 0 {
                self.set_status(m.chat, id, Status::Sent)?;
            }
            let time = Duration::from_millis((u64::from(sent.timeout_ms) * 6 / 5).max(1000));
            arrived = self.out.wait(id, time, &session);
            if arrived || !session.is_alive() {
                break;
            }
        }
        if !arrived && !session.is_alive() {
            return self.keep(id, m.chat);
        }
        if arrived {
            self.out.forget(id);
        } else {
            self.set_status(m.chat, id, Status::Sent)?;
            if let Some(p) = self.out.pending.lock().unwrap().get_mut(&id) {
                p.until = Some(p.sent + LATE);
            }
            session.wake();
        }
        // The radio may have learned a new path on the way.
        if session.contact(&key).is_ok_and(|c| c.path_len != path_before) {
            let _ = self.reread_contact(&session, &key);
        }
        Ok(Next::Done)
    }

    /// The connection went away before the message arrived: it goes again when the radio is back, with the same time, so
    /// it's still one message to the other side.
    fn keep(&self, id: i64, chat: Chat) -> Result<Next> {
        let arrived = self.out.arrived(id);
        self.out.forget(id);
        if arrived {
            return Ok(Next::Done);
        }
        self.set_status(chat, id, Status::Waiting)?;
        Ok(Next::Later)
    }

    /// After connecting: sends what was cut off, and gives up on what an earlier run of the app left behind.
    pub(crate) fn resume_unsent(self: &Arc<Self>, radio: &str) -> Result<()> {
        for m in self.store.unsent(radio)? {
            if self.out.interrupted.lock().unwrap().remove(&m.id) {
                self.queue(m.chat, radio.to_owned(), m.id);
            } else if !self.out.queues.lock().unwrap().values().flatten().any(|(_, id)| *id == m.id) {
                self.set_status(m.chat, m.id, Status::Failed)?;
            }
        }
        Ok(())
    }

    /// Sends with the region the channel belongs to. For direct messages (no channel) it's the radio's own.
    fn in_region<T>(&self, session: &Session, channel: Option<u8>, mut send: impl FnMut() -> Result<T>) -> Result<T> {
        let mut last = self.out.region.lock().unwrap();
        let (protocol, own) = {
            let l = self.live();
            (l.radio.as_ref().map_or(0, |r| r.device.protocol), l.region.clone())
        };
        let wanted = match channel {
            Some(i) => self.channels()?.into_iter().find(|c| c.channel.index == i).and_then(|c| c.scope),
            None => None,
        };
        let own_key = own.as_deref().and_then(region_key).unwrap_or_default();
        let (name, frame) = match wanted.as_deref() {
            Some("all") if protocol >= 12 => ("*".to_owned(), build::set_flood_unscoped()),
            Some("all") => (String::new(), build::set_flood_scope(&[0; 16])),
            Some(s) => (s.to_owned(), build::set_flood_scope(&region_key(s.trim_start_matches("region:")).unwrap_or(own_key))),
            None => (own.unwrap_or_default(), build::set_flood_scope(&own_key)),
        };
        // Older firmware has no regions.
        if protocol >= 8 && (channel.is_some() || last.as_ref() != Some(&name)) {
            *last = None;
            match session.command(&frame) {
                Ok(()) => *last = Some(name),
                // A channel message must not leave its region; a direct one mostly has a path anyway.
                Err(e) if channel.is_some() => return Err(e),
                Err(_) => {}
            }
        }
        // A busy radio has room again a moment later.
        for wait in [500, 1000, 2000] {
            match send() {
                Err(Error::Refused(2 | 3)) => std::thread::sleep(Duration::from_millis(wait)),
                r => return r,
            }
        }
        send()
    }

    pub(crate) fn acknowledged(&self, code: [u8; 4], trip_ms: Option<u32>) -> Result<()> {
        let mut pending = self.out.pending.lock().unwrap();
        let Some((&id, p)) = pending.iter_mut().find(|(_, p)| !p.arrived && p.codes.contains(&code)) else { return Ok(()) };
        p.arrived = true;
        let trip = trip_ms.unwrap_or(p.sent.elapsed().as_millis() as u32);
        if p.until.is_some() {
            pending.remove(&id);
        }
        self.store.set_delivered(id, trip)?;
        self.out.news.notify_all();
        drop(pending);
        if let Some(m) = self.store.message(id)? {
            self.message_changed(m.chat);
        }
        Ok(())
    }

    /// Gives up on messages whose acknowledgement is too late, or can't come any more. Returns when the next one is due.
    pub(crate) fn fail_late(&self) -> Option<Instant> {
        let gone = self.session().is_err();
        let (mut late, mut next) = (vec![], None);
        self.out.pending.lock().unwrap().retain(|id, p| match p.until {
            Some(t) if t <= Instant::now() || gone => {
                late.push(*id);
                false
            }
            t => {
                next = [next, t].into_iter().flatten().min();
                true
            }
        });
        for id in late {
            if let Ok(Some(m)) = self.store.message(id) {
                let _ = self.set_status(m.chat, id, Status::Failed);
            }
        }
        next
    }

    // Reactions

    /// Waits until the radio has taken it.
    pub fn react(&self, id: i64, emoji: &str) -> Result<()> {
        let (session, name) = (self.session()?, self.radio_name().unwrap_or_default());
        let Some(m) = self.store.message(id)? else { return other("This message is gone.") };
        match m.chat {
            Chat::Channel(channel) => {
                let to = if m.outgoing { &name } else { m.sender.as_deref().unwrap_or_default() };
                let text = reactions::write(emoji, Some(to), m.sent_at, &m.text);
                self.in_region(&session, Some(channel), || session.command(&build::send_channel_text(channel, now(), &text)))?;
            }
            Chat::Contact(contact) => {
                let Some(to) = self.store.contact(contact)? else { return other("This contact is gone.") };
                let frame = build::send_text(&to.contact.key, TextType::Plain, 0, now(), &reactions::write(emoji, None, m.sent_at, &m.text));
                self.in_region(&session, None, || session.send(&frame))?;
            }
        }
        if self.store.add_reaction(id, emoji, &name, true)? {
            self.message_changed(m.chat);
        }
        Ok(())
    }

    /// True when the text was a reaction, which isn't shown as a message.
    fn receive_reaction(&self, radio: &str, chat: Chat, sender: &str, text: &str) -> Result<bool> {
        let Some(r) = Reaction::parse(text, matches!(chat, Chat::Contact(_))) else { return Ok(false) };
        let me = self.radio_name().unwrap_or_default();
        let list = self.store.messages(radio, chat, REACTION_REACH)?;
        let target = list.iter().rev().find(|m| {
            // MeshCore Open's short hash fits many messages: only a recent one is meant.
            let recent = !matches!(r, Reaction::Open { .. }) || m.sent_at.abs_diff(now()) <= 300;
            recent && r.is_for(self.author(m, &me), m.sent_at, &m.text)
        });
        match target {
            Some(m) => {
                if self.store.add_reaction(m.id, r.emoji(), sender, false)? {
                    self.message_changed(chat);
                }
            }
            None => {
                let mut i = self.incoming.lock().unwrap();
                i.early.push_back((chat, sender.to_owned(), r));
                if i.early.len() > 100 {
                    i.early.pop_front();
                }
            }
        }
        Ok(true)
    }

    /// Who wrote it, as reactions name them: nobody in direct messages.
    fn author<'a>(&self, m: &'a Message, me: &'a str) -> Option<&'a str> {
        match m.chat {
            Chat::Contact(_) => None,
            Chat::Channel(_) if m.outgoing => Some(me),
            Chat::Channel(_) => Some(m.sender.as_deref().unwrap_or_default()),
        }
    }

    // Receiving

    /// A sender's clock may be wrong: then the time of arrival is better.
    fn time_of(sent_at: u32, catching_up: bool) -> i64 {
        let (now, sent) = (now_ms(), i64::from(sent_at) * 1000);
        let plausible = sent <= now + 300_000 && sent >= now - 180 * 86_400_000;
        if catching_up && plausible { sent.min(now) } else { now }
    }

    /// Saves a new message and counts it as unread, unless its chat is on screen.
    fn receive(&self, radio: &str, m: &Message, dedup: &str, catching_up: bool) -> Result<()> {
        let Some(id) = self.store.add_message(radio, m, Some(dedup))? else { return Ok(()) };
        let (open, early) = {
            let mut i = self.incoming.lock().unwrap();
            let mut early = vec![];
            i.early.retain(|(chat, sender, r)| {
                let mine = *chat == m.chat && r.is_for(self.author(m, ""), m.sent_at, &m.text);
                if mine {
                    early.push((sender.clone(), r.emoji().to_owned()));
                }
                !mine
            });
            (i.open == Some(m.chat) && !catching_up, early)
        };
        for (sender, emoji) in early {
            self.store.add_reaction(id, &emoji, &sender, false)?;
        }
        if !open {
            self.store.add_unread(radio, m.chat, m.mention)?;
        }
        self.message_changed(m.chat);
        Ok(())
    }

    /// False when the sender isn't in the contacts.
    pub(crate) fn receive_direct(&self, radio: &str, m: &DirectMessage, catching_up: bool) -> Result<bool> {
        let Some(from) = self.store.contact_by_prefix(radio, &m.sender)? else { return Ok(false) };
        self.store.heard_contact(radio, &from.contact.key)?;
        // Room posts and answers to commands have their own screens, which this version doesn't have yet.
        if m.text_type != TextType::Plain as u8 {
            return Ok(true);
        }
        let chat = Chat::Contact(from.id);
        let dedup = text::dedup_key(&format!("dm-{}", from.id), None, m.timestamp, &m.text);
        if self.store.has_message(radio, &dedup)? || self.receive_reaction(radio, chat, &from.contact.name, &m.text)? {
            return Ok(true);
        }
        let message = Message {
            sent_at: m.timestamp,
            at: Self::time_of(m.timestamp, catching_up),
            path_len: m.path_len,
            snr: m.snr,
            mention: text::mentions_name(&m.text, &self.radio_name().unwrap_or_default()),
            ..Message::new(chat, &m.text)
        };
        self.receive(radio, &message, &dedup, catching_up)?;
        Ok(true)
    }

    pub(crate) fn receive_channel(&self, radio: &str, m: &ChannelMessage, catching_up: bool) -> Result<()> {
        let chat = Chat::Channel(m.channel);
        let (sender, body) = text::split_sender(&m.text);
        let me = self.radio_name().unwrap_or_default();
        let dedup = text::dedup_key(&format!("ch-{}", m.channel), sender, m.timestamp, body);
        if self.store.has_message(radio, &dedup)? || self.receive_reaction(radio, chat, sender.unwrap_or("Unknown"), body)? {
            return Ok(());
        }
        let heard = {
            let i = self.incoming.lock().unwrap();
            i.heard.iter().find(|h| (h.0, h.1, &h.2) == (m.channel, m.timestamp, &m.text)).map(|h| (h.3, h.4.clone()))
        };
        let (path_len, path) = heard.map_or((m.path_len, None), |(len, path)| (len, Some(path)));
        let message = Message {
            sender: sender.map(str::to_owned),
            sent_at: m.timestamp,
            at: Self::time_of(m.timestamp, catching_up),
            path_len,
            path,
            snr: m.snr,
            mention: sender != Some(me.as_str()) && text::mentions_name(body, &me),
            ..Message::new(chat, body)
        };
        self.receive(radio, &message, &dedup, catching_up)
    }

    /// Pictures and tunes. This version says that one came.
    pub(crate) fn receive_data(&self, radio: &str, d: &ChannelData) -> Result<()> {
        let what = match d.kind {
            0x0120 => "🖼 Pixel drawing (this version can't show it yet)",
            0x0180 => "🎵 Tune (this version can't play it yet)",
            _ => return Ok(()),
        };
        let m = Message { sender: text::data_sender(&d.data), path_len: d.path_len, snr: Some(d.snr), ..Message::new(Chat::Channel(d.channel), what) };
        // They carry no time: the same one again within some minutes is a repeat.
        let dedup = text::dedup_key(&format!("data-{}", d.channel), None, now() / 300, &hex(&d.data));
        self.receive(radio, &m, &dedup, false)
    }

    /// A packet from the air. It shows which way messages went, and that repeaters pass on this radio's own.
    pub(crate) fn heard(&self, radio: &str, p: &Packet) -> Result<()> {
        if p.payload_type == PayloadType::Advert
            && p.route.is_flood()
            && let (Some(key), Some(path)) = (p.payload.get(..32), PathLen::decode(p.path_len))
        {
            return self.store.set_advert_hops(radio, key, path.hops);
        }
        if p.payload_type != PayloadType::GroupText || p.payload.is_empty() {
            return Ok(());
        }
        for c in self.store.channels(radio)?.into_iter().map(|c| c.channel) {
            if crypto::channel::hash(&c.secret) != p.payload[0] {
                continue;
            }
            let Some(t) = crypto::channel::open_text(&p.payload[1..], &c.secret) else { continue };
            let (sender, body) = text::split_sender(&t.text);
            let mine = sender.is_some() && sender == self.radio_name().as_deref();
            match self.store.find_channel_message(radio, c.index, mine, sender, t.timestamp, body)? {
                Some(m) if mine => {
                    self.store.add_repeat(m.id)?;
                    self.changed(Change::Messages(m.chat));
                }
                Some(m) => self.store.set_path(m.id, p.path_len, &p.path)?,
                None => {
                    let mut i = self.incoming.lock().unwrap();
                    i.heard.push_back((c.index, t.timestamp, t.text, p.path_len, p.path.clone()));
                    if i.heard.len() > 50 {
                        i.heard.pop_front();
                    }
                }
            }
            break;
        }
        Ok(())
    }
}

enum Next {
    Done,
    /// The connection was lost on the way.
    Later,
}
