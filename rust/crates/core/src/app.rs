//! The connection to a radio, from opening it to keeping everything in step with it, and what the user can do with it.

use crate::battery;
use crate::error::{Error, Result, other};
use crate::link::{Target, spawn};
use crate::messages::Outgoing;
use crate::session::{Opened, Session, Signal};
use crate::settings::Settings;
use crate::store::{Chat, Person, RadioRow, Room, Store, now};
use crate::text;
use meshcore::*;
use std::path::{Path, PathBuf};
use std::sync::mpsc::{Receiver, RecvTimeoutError};
use std::sync::{Arc, Condvar, Mutex, MutexGuard};
use std::time::{Duration, Instant};

const BATTERY_EVERY: Duration = Duration::from_secs(120);
/// What this app calls itself to the radio.
const CLIENT: &str = "MCXR";

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum State {
    Offline,
    Connecting,
    /// What's being read, how much of it is done, and how much there is (0 when that's not known).
    Syncing(&'static str, usize, usize),
    Ready,
    /// The connection was lost; the next try is this many seconds away.
    Retrying(u64),
    Failed(String),
}

/// Tells the windows what to draw anew.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Change {
    State,
    Radio,
    Contacts,
    Chats,
    Messages(Chat),
    /// Something the user should read.
    Notice(String),
}

/// The connected radio.
#[derive(Debug, Clone, PartialEq)]
pub struct Radio {
    pub id: String,
    pub info: SelfInfo,
    pub device: DeviceInfo,
    pub battery: Option<Battery>,
}

impl Radio {
    pub fn battery_percent(&self) -> Option<u8> {
        battery::percent(self.battery?.millivolts, &self.device.model)
    }
}

pub(crate) struct Live {
    state: State,
    target: Option<Target>,
    pub(crate) session: Option<Arc<Session>>,
    pub(crate) radio: Option<Radio>,
    /// The radio whose contacts and chats are shown, also while it's not connected.
    shown: Option<(String, String)>,
    /// The region the radio sends to by itself.
    pub(crate) region: Option<String>,
}

#[derive(Default)]
struct Stop(Mutex<bool>, Condvar);

impl Stop {
    fn set(&self) {
        *self.0.lock().unwrap() = true;
        self.1.notify_all();
    }
    fn is_set(&self) -> bool {
        *self.0.lock().unwrap()
    }
    /// Waits that long. True when it was stopped meanwhile.
    fn wait(&self, d: Duration) -> bool {
        *self.1.wait_timeout_while(self.0.lock().unwrap(), d, |stop| !*stop).unwrap().0
    }
}

/// Makes connections (tests have their own).
pub(crate) type Opener = Box<dyn Fn(&Target) -> Opened + Send + Sync>;

pub struct App {
    pub(crate) store: Store,
    settings: Mutex<Settings>,
    settings_file: Option<PathBuf>,
    notify: Box<dyn Fn(Change) + Send + Sync>,
    live: Mutex<Live>,
    /// Ends the thread that looks after the connection.
    stop: Mutex<Arc<Stop>>,
    pub(crate) out: Outgoing,
    pub(crate) incoming: Mutex<crate::messages::Incoming>,
    open: Opener,
}

impl App {
    /// Everything is kept in `folder`.
    pub fn open(folder: &Path, notify: impl Fn(Change) + Send + Sync + 'static) -> Result<Arc<Self>> {
        std::fs::create_dir_all(folder).map_err(|e| Error::Other(format!("The folder {} can't be used: {e}", folder.display())))?;
        let file = folder.join("settings.json");
        Self::new(Store::open(&folder.join("meshcore.db"))?, Settings::load(&file), Some(file), notify, Box::new(Session::open))
    }

    pub(crate) fn new(
        store: Store,
        settings: Settings,
        settings_file: Option<PathBuf>,
        notify: impl Fn(Change) + Send + Sync + 'static,
        open: Opener,
    ) -> Result<Arc<Self>> {
        let shown = store.last_radio()?.map(|r| (r.id, r.name));
        Ok(Arc::new(Self {
            store,
            settings: Mutex::new(settings),
            settings_file,
            notify: Box::new(notify),
            live: Mutex::new(Live { state: State::Offline, target: None, session: None, radio: None, shown, region: None }),
            stop: Mutex::default(),
            out: Outgoing::default(),
            incoming: Mutex::default(),
            open,
        }))
    }

    pub(crate) fn changed(&self, c: Change) {
        (self.notify)(c);
    }

    pub(crate) fn live(&self) -> MutexGuard<'_, Live> {
        self.live.lock().unwrap()
    }

    pub fn settings(&self) -> Settings {
        self.settings.lock().unwrap().clone()
    }

    pub fn change_settings(&self, f: impl FnOnce(&mut Settings)) {
        let mut s = self.settings.lock().unwrap();
        f(&mut s);
        if let Some(Err(e)) = self.settings_file.as_ref().map(|file| s.save(file)) {
            self.changed(Change::Notice(format!("The settings couldn't be saved: {e}")));
        }
    }

    pub fn state(&self) -> State {
        self.live().state.clone()
    }

    pub fn target(&self) -> Option<Target> {
        self.live().target.clone()
    }

    pub fn radio(&self) -> Option<Radio> {
        self.live().radio.clone()
    }

    /// The name of the radio whose data is shown.
    pub fn radio_name(&self) -> Option<String> {
        self.live().shown.clone().map(|(_, name)| name)
    }

    pub fn radio_id(&self) -> Option<String> {
        self.live().shown.clone().map(|(id, _)| id)
    }

    /// Changes what's known about the connection, unless that has been ended meanwhile.
    fn update(&self, stop: &Stop, f: impl FnOnce(&mut Live)) -> Result<()> {
        let mut l = self.live();
        if stop.is_set() {
            return Err(Error::NotConnected);
        }
        f(&mut l);
        Ok(())
    }

    fn set_state(&self, stop: &Stop, s: State) {
        let mut new = false;
        let _ = self.update(stop, |l| {
            new = l.state != s;
            l.state = s;
        });
        if new {
            self.changed(Change::State);
        }
    }

    // Connection

    /// Connects to another radio, or again. What happens shows in the state.
    pub fn connect(self: &Arc<Self>, target: Target) {
        self.disconnect();
        let stop = Arc::new(Stop::default());
        *self.stop.lock().unwrap() = stop.clone();
        let _ = self.update(&stop, |l| l.target = Some(target.clone()));
        self.set_state(&stop, State::Connecting);
        let app = self.clone();
        spawn("radio", move || app.keep_connected(&target, &stop));
    }

    /// Ends the connection at once. Its thread may take a moment longer, but can't change anything any more.
    pub fn disconnect(&self) {
        let session = {
            let mut l = self.live();
            self.stop.lock().unwrap().set();
            l.state = State::Offline;
            l.radio = None;
            l.session.take()
        };
        if let Some(s) = session {
            s.close();
        }
        self.out.connection_lost();
        self.fail_late();
        self.changed(Change::State);
        self.changed(Change::Radio);
    }

    fn keep_connected(self: &Arc<Self>, target: &Target, stop: &Stop) {
        let mut tries = 0u32;
        loop {
            let mut was_ready = false;
            let ended = self.one_connection(target, stop, &mut was_ready);
            let mut session = None;
            if self.update(stop, |l| (session, l.radio) = (l.session.take(), None)).is_err() {
                return;
            }
            if let Some(s) = session {
                s.close();
            }
            self.changed(Change::Radio);
            self.out.connection_lost();
            self.fail_late();
            let reason = ended.err().unwrap_or(Error::NotConnected);
            tries = if was_ready { 1 } else { tries + 1 };
            // The first try tells what's wrong; a connection that worked before is worth waiting for.
            if !self.settings().reconnect || (tries == 1 && !was_ready) {
                return self.set_state(stop, State::Failed(reason.to_string()));
            }
            for left in (1..=30.min(1 << tries.min(5))).rev() {
                self.set_state(stop, State::Retrying(left));
                if stop.wait(Duration::from_secs(1)) {
                    return;
                }
            }
            self.set_state(stop, State::Connecting);
        }
    }

    /// Runs until the connection ends. The error says why.
    fn one_connection(self: &Arc<Self>, target: &Target, stop: &Stop, ready: &mut bool) -> Result<()> {
        let (session, inbox) = (self.open)(target).map_err(Error::Other)?;
        self.update(stop, |l| l.session = Some(session.clone()))?;
        let info = session.start(CLIENT)?;
        self.set_state(stop, State::Syncing("radio", 0, 0));
        let device = session.device()?;
        let id = hex(&info.key);
        let row = RadioRow { id: id.clone(), name: info.name.clone(), model: device.model.clone(), version: device.version.clone(), contacts_at: 0 };
        self.store.save_radio(&row)?;
        self.update(stop, |l| {
            l.shown = Some((id.clone(), info.name.clone()));
            l.radio = Some(Radio { id: id.clone(), info, device, battery: None });
            l.region = None;
        })?;
        self.change_settings(|s| s.remember(target));
        for c in [Change::Radio, Change::Contacts, Change::Chats] {
            self.changed(c);
        }
        // Messages carry the radio's time, so it should be right.
        if session.time().is_ok_and(|t| t.abs_diff(now()) > 5) {
            let _ = session.command(&build::set_time(now()));
        }

        let mut k = Loop { app: self, stop, session: &session, inbox: &inbox, radio: id, contacts_due: None, messages_wait: false, catching_up: true };
        k.first_sync()?;
        *ready = true;
        self.set_state(stop, State::Ready);
        self.resume_unsent(&k.radio)?;
        k.run()
    }

    pub(crate) fn session(&self) -> Result<Arc<Session>> {
        self.live().session.clone().filter(|s| s.is_alive()).ok_or(Error::NotConnected)
    }

    fn shown_radio(&self) -> Result<String> {
        self.radio_id().ok_or(Error::NotConnected)
    }

    // Contacts

    pub fn contacts(&self) -> Result<Vec<Person>> {
        self.radio_id().map_or(Ok(vec![]), |r| self.store.contacts(&r))
    }

    /// Nodes that were heard but aren't in the radio's contacts.
    pub fn heard_nodes(&self) -> Result<Vec<Person>> {
        self.radio_id().map_or(Ok(vec![]), |r| self.store.heard_nodes(&r))
    }

    pub fn contact(&self, id: i64) -> Result<Option<Person>> {
        self.store.contact(id)
    }

    fn person(&self, id: i64) -> Result<Person> {
        self.store.contact(id)?.ok_or_else(|| Error::Other("This contact is gone.".into()))
    }

    fn contacts_changed(&self) {
        self.changed(Change::Contacts);
        self.changed(Change::Chats);
    }

    /// Reads all contacts and channels from the radio again.
    pub fn refresh(&self) -> Result<()> {
        let (session, radio) = (self.session()?, self.shown_radio()?);
        let (list, at) = session.contacts(None)?;
        self.store.save_contacts(&radio, &list, true, at)?;
        self.read_channels(&session, &radio, |_, _| {})?;
        self.contacts_changed();
        Ok(())
    }

    pub fn set_favorite(&self, id: i64, on: bool) -> Result<()> {
        let (session, p) = (self.session()?, self.person(id)?);
        let mut c = p.contact;
        c.flags = if on { c.flags | flags::FAVORITE } else { c.flags & !flags::FAVORITE };
        session.command(&build::update_contact(&c))?;
        self.reread_contact(&session, &c.key)
    }

    pub(crate) fn reread_contact(&self, session: &Session, key: &Key) -> Result<()> {
        let c = session.contact(key)?;
        self.store.save_contacts(&self.shown_radio()?, &[c], false, None)?;
        self.contacts_changed();
        Ok(())
    }

    /// Forgets the path to a contact: the next message finds a new one.
    pub fn reset_path(&self, id: i64) -> Result<()> {
        let (session, p) = (self.session()?, self.person(id)?);
        session.command(&build::for_node(Command::ResetPath, &p.contact.key))?;
        self.reread_contact(&session, &p.contact.key)
    }

    pub fn remove_contact(&self, id: i64) -> Result<()> {
        let (session, p) = (self.session()?, self.person(id)?);
        match session.command(&build::for_node(Command::RemoveContact, &p.contact.key)) {
            Ok(()) | Err(Error::Refused(2)) => {} // 2: the radio didn't have it any more
            Err(e) => return Err(e),
        }
        self.store.remove_contact(&self.shown_radio()?, &p.contact.key)?;
        self.contacts_changed();
        Ok(())
    }

    /// Adds a node that was heard to the radio's contacts.
    pub fn add_heard(&self, id: i64) -> Result<()> {
        let c = self.person(id)?.contact;
        self.add_contact(&c)
    }

    /// Adds a contact from its link or shared card.
    pub fn add_from_link(&self, link: &str) -> Result<()> {
        let Some(s) = text::contact_link(link) else { return other("That doesn't look like a MeshCore contact link.") };
        let c = Contact {
            key: s.key,
            type_raw: s.kind as u8,
            flags: 0,
            path_len: FLOOD,
            path: vec![],
            name: s.name,
            last_advert: 0,
            lat: 0.0,
            lon: 0.0,
            last_modified: 0,
        };
        self.add_contact(&c)
    }

    fn add_contact(&self, c: &Contact) -> Result<()> {
        let session = self.session()?;
        session.command(&build::update_contact(c)).map_err(|e| match e {
            Error::Refused(3) => Error::Other("The radio's contact list is full. Remove a contact first.".into()),
            e => e,
        })?;
        self.reread_contact(&session, &c.key)
    }

    // Channels

    pub fn channels(&self) -> Result<Vec<Room>> {
        self.radio_id().map_or(Ok(vec![]), |r| self.store.channels(&r))
    }

    fn read_channels(&self, session: &Session, radio: &str, mut progress: impl FnMut(usize, usize)) -> Result<()> {
        let max = self.live().radio.as_ref().map_or(0, |r| r.device.max_channels);
        let max = if max == 0 { 8 } else { max.min(255) };
        let known: Vec<u8> = self.store.channels(radio)?.iter().map(|c| c.channel.index).collect();
        for i in 0..max as u8 {
            progress(i.into(), max);
            let c = match session.channel(i) {
                Err(Error::Timeout) => session.channel(i),
                c => c,
            };
            match c {
                Ok(c) if c.is_configured() => self.store.save_channel(radio, &c)?,
                Ok(_) if known.contains(&i) => self.store.remove_channel(radio, i)?,
                Ok(_) => {}
                Err(Error::Refused(_)) => break, // no more slots
                Err(e) => return Err(e),
            }
        }
        // Newer firmware can keep all messages in one region.
        if self.live().radio.as_ref().is_some_and(|r| r.device.protocol >= 11) {
            let region = session.default_region().unwrap_or(None).filter(|r| !r.is_empty());
            self.live().region = region;
        }
        self.out.forget_region();
        Ok(())
    }

    /// Puts a channel in the first free slot, unless the radio has it. Returns its slot.
    fn add_channel(&self, name: &str, secret: [u8; 16]) -> Result<u8> {
        let (session, radio) = (self.session()?, self.shown_radio()?);
        let have = self.channels()?;
        if let Some(c) = have.iter().find(|c| c.channel.secret == secret) {
            return Ok(c.channel.index);
        }
        let max = self.live().radio.as_ref().map_or(8, |r| r.device.max_channels) as u8;
        let free = (0..max).find(|i| have.iter().all(|c| c.channel.index != *i));
        let Some(index) = free else { return other("All channel slots on the radio are in use. Remove a channel first.") };
        let name = utf8_prefix(name.trim(), build::MAX_CHANNEL_NAME).to_owned();
        session.command(&build::set_channel(index, &name, &secret))?;
        self.store.save_channel(&radio, &Channel { index, name, secret })?;
        self.changed(Change::Chats);
        Ok(index)
    }

    pub fn add_public_channel(&self) -> Result<u8> {
        self.add_channel("Public", PUBLIC_CHANNEL_SECRET)
    }

    /// Joins a `#name` channel, or one from a link.
    pub fn join_channel(&self, input: &str) -> Result<u8> {
        if let Some((name, secret)) = text::channel_link(input) {
            return self.add_channel(&name, secret);
        }
        let Some(name) = text::hashtag(input) else { return other("Hashtag names may only use letters, numbers and hyphens.") };
        self.add_channel(&name, channel_secret(&name))
    }

    /// A channel only for those who get its link.
    pub fn create_private_channel(&self, name: &str) -> Result<u8> {
        if name.trim().is_empty() {
            return other("The channel needs a name.");
        }
        let mut secret = [0; 16];
        getrandom::fill(&mut secret).map_err(|e| Error::Other(e.to_string()))?;
        self.add_channel(name, secret)
    }

    pub fn remove_channel(&self, index: u8) -> Result<()> {
        self.session()?.command(&build::set_channel(index, "", &[0; 16]))?;
        self.store.remove_channel(&self.shown_radio()?, index)?;
        self.changed(Change::Chats);
        Ok(())
    }

    // The radio itself

    /// Reads the radio's settings again, after changing them.
    fn reread_radio(&self, session: &Session) -> Result<SelfInfo> {
        let info = session.start(CLIENT)?;
        let row = {
            let mut l = self.live();
            let Some(r) = &mut l.radio else { return Err(Error::NotConnected) };
            r.info = info.clone();
            let row = RadioRow { id: r.id.clone(), name: info.name.clone(), model: r.device.model.clone(), version: r.device.version.clone(), contacts_at: 0 };
            l.shown = Some((row.id.clone(), info.name.clone()));
            row
        };
        self.store.save_radio(&row)?;
        self.changed(Change::Radio);
        Ok(info)
    }

    pub fn rename_radio(&self, name: &str) -> Result<()> {
        if name.trim().is_empty() {
            return other("Name can't be empty.");
        }
        let s = self.session()?;
        s.command(&build::set_name(name.trim()))?;
        self.reread_radio(&s).map(drop)
    }

    pub fn move_radio(&self, lat: f64, lon: f64) -> Result<()> {
        if !(-90.0..=90.0).contains(&lat) || !(-180.0..=180.0).contains(&lon) {
            return other("Latitude goes from -90 to 90, longitude from -180 to 180.");
        }
        let s = self.session()?;
        s.command(&build::set_coordinates(lat, lon))?;
        self.reread_radio(&s).map(drop)
    }

    pub fn set_radio(&self, mhz: f64, khz: f64, sf: u8, cr: u8) -> Result<()> {
        if !(150.0..=2500.0).contains(&mhz) {
            return other("Frequency must be between 150 and 2500 MHz.");
        }
        if !(7.0..=500.0).contains(&khz) {
            return other("Bandwidth must be between 7 and 500 kHz.");
        }
        if !(5..=12).contains(&sf) || !(5..=8).contains(&cr) {
            return other("Spreading factor must be 5–12, coding rate 5–8.");
        }
        let s = self.session()?;
        // Without this the radio would stop repeating.
        let repeat = self.live().radio.as_ref().filter(|r| r.device.protocol >= 9).map(|r| r.device.client_repeat);
        s.command(&build::set_radio(mhz, khz, sf, cr, repeat))?;
        let i = self.reread_radio(&s)?;
        if (i.frequency_mhz - mhz).abs() > 0.001 || (i.bandwidth_khz - khz).abs() > 0.001 || (i.spreading_factor, i.coding_rate) != (sf, cr) {
            return other(format!(
                "The radio didn't keep the new settings — it still reports {:.3} MHz, BW {} kHz, SF{}, CR{}.",
                i.frequency_mhz, i.bandwidth_khz, i.spreading_factor, i.coding_rate
            ));
        }
        Ok(())
    }

    pub fn set_tx_power(&self, dbm: i8) -> Result<()> {
        let s = self.session()?;
        s.command(&build::set_tx_power(dbm))?;
        self.reread_radio(&s).map(drop)
    }

    /// Tells others about this radio: only those in direct range, or everyone.
    pub fn send_advert(&self, everyone: bool) -> Result<()> {
        self.session()?.command(&build::send_advert(everyone))
    }

    /// The radio doesn't answer this one: it goes away and comes back.
    pub fn restart_radio(&self) -> Result<()> {
        match self.session()?.command(&build::reboot()) {
            Err(Error::Timeout | Error::NotConnected) | Ok(()) => Ok(()),
            e => e,
        }
    }

    /// What the radio measured: itself, its receiver and its packets.
    pub fn stats(&self) -> Result<Vec<Stats>> {
        let s = self.session()?;
        (0..3).map(|kind| s.stats(kind)).collect()
    }

    fn read_battery(&self, s: &Session) {
        if let Ok(b) = s.battery() {
            let mut l = self.live();
            if let Some(r) = &mut l.radio
                && r.battery.replace(b) != Some(b)
            {
                drop(l);
                self.changed(Change::Radio);
            }
        }
    }
}

/// Handles what the radio reports, one thing after another.
struct Loop<'a> {
    app: &'a Arc<App>,
    stop: &'a Stop,
    session: &'a Arc<Session>,
    inbox: &'a Receiver<Signal>,
    radio: String,
    /// When to read the changed contacts. Adverts come in bursts, so not at once.
    contacts_due: Option<Instant>,
    messages_wait: bool,
    /// Messages from before this connection are being read.
    catching_up: bool,
}

impl Loop<'_> {
    fn first_sync(&mut self) -> Result<()> {
        let (app, stop) = (self.app, self.stop);
        app.set_state(stop, State::Syncing("contacts", 0, 0));
        self.read_contacts()?;
        app.read_channels(self.session, &self.radio, |i, n| app.set_state(stop, State::Syncing("channels", i, n)))?;
        app.contacts_changed();
        app.set_state(stop, State::Syncing("messages", 0, 0));
        self.read_messages(true)?;
        self.catching_up = false;
        Ok(())
    }

    /// The contacts that changed since the last time, or all of them when that's not known.
    fn read_contacts(&mut self) -> Result<()> {
        self.contacts_due = None;
        let store = &self.app.store;
        let at = store.radio(&self.radio)?.map_or(0, |r| r.contacts_at);
        let max = self.app.live().radio.as_ref().map_or(0, |r| r.device.max_contacts);
        // A full radio drops old contacts by itself; and a time far ahead comes from a clock that was wrong.
        let full = max > 0 && store.contacts(&self.radio)?.len() >= max;
        let since = (at > 0 && !full && at < now() + 2 * 86_400).then(|| at - 1);
        let (list, at) = self.session.contacts(since)?;
        store.save_contacts(&self.radio, &list, since.is_none(), at)?;
        self.app.contacts_changed();
        Ok(())
    }

    fn read_messages(&mut self, show: bool) -> Result<()> {
        self.messages_wait = false;
        let mut n = 0;
        while let Some(m) = self.session.message()? {
            n += 1;
            if show {
                self.app.set_state(self.stop, State::Syncing("messages", n, 0));
            }
            self.message(m)?;
        }
        Ok(())
    }

    fn message(&mut self, e: Event) -> Result<()> {
        match e {
            Event::DirectMessage(m) => {
                if !self.app.receive_direct(&self.radio, &m, self.catching_up)? {
                    // The radio knows the sender, or it couldn't have read the message: this app is behind.
                    self.read_contacts()?;
                    if !self.app.receive_direct(&self.radio, &m, self.catching_up)? {
                        self.app.changed(Change::Notice(format!("A message came from an unknown contact: {}", m.text)));
                    }
                }
            }
            Event::ChannelMessage(m) => self.app.receive_channel(&self.radio, &m, self.catching_up)?,
            Event::ChannelData(d) => self.app.receive_data(&self.radio, &d)?,
            _ => {}
        }
        Ok(())
    }

    fn run(&mut self) -> Result<()> {
        let mut battery = Instant::now();
        // What came in during the sync, and a last look for messages.
        self.messages_wait = true;
        loop {
            if !self.session.is_alive() {
                // Read what's left: it may say why.
                let why = self.inbox.try_iter().find_map(|s| if let Signal::Closed(w) = s { Some(w) } else { None });
                return other(why.filter(|w| !w.is_empty()).unwrap_or_else(|| "The connection was lost.".into()));
            }
            let now = Instant::now();
            if self.messages_wait {
                self.tolerate(Self::read_messages_quietly);
            }
            if self.contacts_due.is_some_and(|t| t <= now) {
                self.tolerate(Self::read_contacts);
            }
            if battery <= now {
                self.app.read_battery(self.session);
                battery = now + BATTERY_EVERY;
            }
            let late = self.app.fail_late();
            let next = [Some(battery), self.contacts_due, late].into_iter().flatten().min().unwrap_or(battery);
            match self.inbox.recv_timeout(next.saturating_duration_since(Instant::now())) {
                Ok(Signal::Event(e)) => {
                    if let Err(e) = self.event(e) {
                        self.app.changed(Change::Notice(e.to_string()));
                    }
                }
                Ok(Signal::Wake) | Err(RecvTimeoutError::Timeout) => {}
                Ok(Signal::Closed(why)) => return other(if why.is_empty() { "The connection was lost.".into() } else { why }),
                Err(RecvTimeoutError::Disconnected) => return Err(Error::NotConnected),
            }
        }
    }

    fn read_messages_quietly(&mut self) -> Result<()> {
        self.read_messages(false)
    }

    /// A slow answer isn't worth ending the connection for.
    fn tolerate(&mut self, f: fn(&mut Self) -> Result<()>) {
        if let Err(e) = f(self)
            && self.session.is_alive()
        {
            self.app.changed(Change::Notice(e.to_string()));
        }
    }

    fn contacts_in(&mut self, seconds: u64) {
        self.contacts_due = Some(Instant::now() + Duration::from_secs(seconds));
    }

    fn event(&mut self, e: Event) -> Result<()> {
        let (app, store) = (self.app, &self.app.store);
        match e {
            Event::MessagesWaiting => self.messages_wait = true,
            Event::DirectMessage(_) | Event::ChannelMessage(_) | Event::ChannelData(_) => self.message(e)?,
            Event::Ack { code, trip_ms } => app.acknowledged(code, trip_ms)?,
            Event::Advert(key) => {
                if store.heard_contact(&self.radio, &key)? {
                    app.changed(Change::Contacts);
                }
                self.contacts_in(5);
            }
            Event::PathUpdate(_) => self.contacts_in(2),
            Event::NewContact(c) => {
                store.save_heard_node(&self.radio, &c)?;
                app.changed(Change::Contacts);
            }
            Event::ContactDeleted(key) => {
                store.remove_contact(&self.radio, &key)?;
                app.contacts_changed();
            }
            Event::ContactsFull => app.changed(Change::Notice("The radio's contact list is full. New nodes can't be added until you remove some.".into())),
            Event::Heard(p) => app.heard(&self.radio, &p)?,
            _ => {}
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests;
