//! A radio made of code, for trying the app without one and for its tests. It speaks the same protocol.

use crate::link::{Incoming, Link, Sink, spawn};
use crate::reactions::{self, Reaction};
use crate::store::now;
use meshcore::bytes::{Writer, array, from, i32_le, slice, text, u32_le, until_nul};
use meshcore::*;
use std::collections::VecDeque;
use std::sync::mpsc::{Receiver, RecvTimeoutError, Sender, channel};
use std::time::{Duration, Instant};

#[derive(Debug, Clone)]
pub struct Options {
    pub seed: u64,
    /// Other people talk and packets pass by.
    pub chatter: bool,
    /// How fast answers come (tests are in a hurry).
    pub speed: u32,
    /// The connection drops when this message is sent.
    pub drop_on: Option<&'static str>,
}

impl Default for Options {
    fn default() -> Self {
        Self { seed: 42, chatter: true, speed: 1, drop_on: None }
    }
}

pub struct Radio {
    commands: Sender<Vec<u8>>,
}

impl Radio {
    pub fn start(options: Options, sink: Sink) -> Self {
        let (commands, inbox) = channel();
        spawn("demo radio", move || Sim::new(options, sink).run(&inbox));
        Self { commands }
    }
}

impl Link for Radio {
    fn send(&self, frame: &[u8]) -> Result<(), String> {
        self.commands.send(frame.to_vec()).map_err(|_| "The demo radio is off.".into())
    }
}

struct Node {
    contact: Contact,
    private: [u8; 64],
    known: bool,
}

/// Something that happens a bit later.
enum Later {
    Frame(Vec<u8>),
    /// A message waits on the radio.
    Queue(Vec<u8>),
    Traffic,
    Chatter(usize),
    Off,
}

struct Sim {
    sink: Sink,
    options: Options,
    rng: fastrand::Rng,
    nodes: Vec<Node>,
    channels: Vec<Channel>,
    waiting: VecDeque<Vec<u8>>,
    later: Vec<(Instant, Later)>,
    me: SelfInfo,
    clock: u32,
    region: Option<String>,
}

const OK: [u8; 1] = [0];

fn refused(e: ErrorCode) -> Vec<u8> {
    vec![1, e as u8]
}

impl Sim {
    fn new(options: Options, sink: Sink) -> Self {
        let mut rng = fastrand::Rng::with_seed(options.seed);
        let mut identity = || {
            let mut seed = [0; 32];
            rng.fill(&mut seed);
            crypto::identity(&seed)
        };
        let (_, key) = identity();
        let mut nodes = vec![];
        for (name, kind, lat, lon, known) in [
            ("Alice", ContactType::Chat, 1.0064, 1.0278, true),
            ("Bob", ContactType::Chat, 0.9838, 1.0446, true),
            ("Hilltop Repeater", ContactType::Repeater, 1.0332, 1.0086, true),
            ("Ridge RPT", ContactType::Repeater, 0.9619, 0.9677, true),
            ("Town Square", ContactType::Room, 0.9906, 1.0291, true),
            ("Weather Station", ContactType::Sensor, 1.0218, 1.0577, true),
            ("Carol", ContactType::Chat, 0.9728, 1.0188, false),
        ] {
            let (private, key) = identity();
            let c = Contact {
                key,
                type_raw: kind as u8,
                flags: 0,
                path_len: FLOOD,
                path: vec![],
                name: name.into(),
                last_advert: now() - 3000,
                lat,
                lon,
                last_modified: now() - 3600,
            };
            nodes.push(Node { contact: c, private, known });
        }
        let hill = nodes[HILL].contact.key[0];
        for (i, path) in [(HILL, vec![]), (RIDGE, vec![hill]), (ALICE, vec![hill])] {
            nodes[i].contact.path_len = path.len() as u8;
            nodes[i].contact.path = path;
        }
        for n in &mut nodes {
            n.contact.last_advert = now() - rng.u32(60..7200);
        }
        let mut channels: Vec<_> = (0..40).map(|index| Channel { index, name: String::new(), secret: [0; 16] }).collect();
        channels[0] = Channel { index: 0, name: "Public".into(), secret: PUBLIC_CHANNEL_SECRET };
        channels[1] = Channel { index: 1, name: "#test".into(), secret: channel_secret("#test") };
        let me = SelfInfo {
            advert_type: 1,
            tx_power: 20,
            max_tx_power: 22,
            key,
            lat: 1.0,
            lon: 1.0,
            frequency_mhz: 910.525,
            bandwidth_khz: 62.5,
            spreading_factor: 7,
            coding_rate: 5,
            name: "Demo Radio".into(),
            ..Default::default()
        };
        let mut s = Self { sink, options, rng, nodes, channels, waiting: VecDeque::new(), later: vec![], me, clock: 0, region: None };
        let t = now();
        let m = s.direct_frame(ALICE, "Hey! Welcome to the MeshCore demo 👋", t - 600);
        s.waiting.push_back(m);
        for (channel, who, text, ago) in
            [(0, "Bob", "Morning mesh! Anyone hearing the new repeater?", 900), (0, "Alice", "Loud and clear from the hill 📡", 840), (1, "Alice", "Testing 1-2-3 on #test", 300)]
        {
            let m = s.channel_frame(channel, who, text, t - ago);
            s.waiting.push_back(m);
        }
        if s.options.chatter {
            s.after(2500, Later::Traffic);
            s.after(20_000, Later::Chatter(0));
        }
        s
    }

    fn run(mut self, inbox: &Receiver<Vec<u8>>) {
        loop {
            let next = self.later.iter().map(|(at, _)| *at).min();
            let wait = next.map_or(Duration::from_secs(3600), |at| at.saturating_duration_since(Instant::now()));
            match inbox.recv_timeout(wait) {
                Ok(c) => {
                    if c.first() == Some(&(Command::SendMessage as u8)) && self.options.drop_on.is_some_and(|t| c.ends_with(t.as_bytes())) {
                        return (self.sink)(Incoming::Closed("The connection was lost.".into()));
                    }
                    if !c.is_empty() {
                        self.command(&c);
                    }
                }
                Err(RecvTimeoutError::Timeout) => {}
                Err(RecvTimeoutError::Disconnected) => return,
            }
            while let Some(i) = self.later.iter().position(|(at, _)| *at <= Instant::now()) {
                match self.later.remove(i).1 {
                    Later::Frame(f) => self.push(f),
                    Later::Queue(f) => self.queue(f),
                    Later::Traffic => self.traffic(),
                    Later::Chatter(i) => self.chatter(i),
                    Later::Off => return (self.sink)(Incoming::Closed("The radio restarted.".into())),
                }
            }
        }
    }

    fn push(&mut self, f: impl Into<Vec<u8>>) {
        (self.sink)(Incoming::Frame(f.into()));
    }

    fn queue(&mut self, f: Vec<u8>) {
        self.waiting.push_back(f);
        self.push([0x83]);
    }

    fn after(&mut self, ms: u64, what: Later) {
        let at = Instant::now() + Duration::from_millis(ms) / self.options.speed.max(1);
        self.later.push((at, what));
    }

    fn time(&self) -> u32 {
        now().wrapping_add(self.clock)
    }

    fn find(&mut self, prefix: &[u8]) -> Option<&mut Node> {
        self.nodes.iter_mut().find(|n| n.known && n.contact.key.starts_with(prefix))
    }

    /// Answers "OK" when the node is known.
    fn change(&mut self, key: &[u8], f: impl FnOnce(&mut Node)) {
        let t = self.time();
        let found = self.find(key).map(|n| {
            f(n);
            n.contact.last_modified = t;
        });
        self.push(if found.is_some() { OK.to_vec() } else { refused(ErrorCode::NotFound) });
    }

    fn command(&mut self, c: &[u8]) {
        use Command::*;
        let Some(code) = Command::from_byte(c[0]) else { return self.push(refused(ErrorCode::UnsupportedCommand)) };
        match code {
            AppStart => self.self_info(),
            DeviceQuery => {
                let w = Writer::new(&[0x0D, 14, 100, 40]).u32(123_456).padded(b"29 Sep 2026", 12).padded(b"Demo Radio (simulated)", 40);
                self.push(w.padded(b"v1.18.0-sim", 20).u8(0).u8(0).done());
            }
            GetBattery => {
                let mv = self.rng.u16(3930..3970);
                self.push(Writer::new(&[0x0C]).u16(mv).u32(128).u32(1024).done());
            }
            GetTime => self.push(Writer::new(&[9]).u32(self.time()).done()),
            SetTime => {
                self.clock = u32_le(c, 1).wrapping_sub(now());
                self.push(OK);
            }
            SetName => {
                self.me.name = text(&c[1..]);
                self.push(OK);
            }
            SetCoordinates => {
                (self.me.lat, self.me.lon) = (f64::from(i32_le(c, 1)) / 1e6, f64::from(i32_le(c, 5)) / 1e6);
                self.push(OK);
            }
            SetTxPower => {
                self.me.tx_power = c[1] as i8;
                self.push(OK);
            }
            SetRadio => {
                (self.me.frequency_mhz, self.me.bandwidth_khz) = (f64::from(u32_le(c, 1)) / 1000.0, f64::from(u32_le(c, 5)) / 1000.0);
                (self.me.spreading_factor, self.me.coding_rate) = (c[9], c[10]);
                self.push(OK);
            }
            Reboot => self.after(200, Later::Off),
            GetStats => {
                let s = match c.get(1) {
                    Some(0) => Writer::new(&[0x18, 0]).u16(3950).u32(86_400).u16(0).u8(0),
                    Some(1) => {
                        let (noise, rssi, snr) = (self.rng.i16(-116..-107), self.rng.i8(-95..-75), self.rng.i8(-20..40));
                        Writer::new(&[0x18, 1]).u16(noise as u16).i8(rssi).i8(snr).u32(120).u32(900)
                    }
                    _ => Writer::new(&[0x18, 2]).u32(1200).u32(300).u32(200).u32(100).u32(900).u32(300).u32(2),
                };
                self.push(s.done());
            }
            GetContacts => {
                let since = if c.len() >= 5 { u32_le(c, 1) } else { 0 };
                let known = || self.nodes.iter().filter(|n| n.known).map(|n| &n.contact);
                let list: Vec<_> = known().filter(|c| c.last_modified > since).map(|c| contact_frame(3, c)).collect();
                let last = known().map(|c| c.last_modified).max().unwrap_or(0);
                self.push(Writer::new(&[2]).u32(list.len() as u32).done());
                list.into_iter().for_each(|f| self.push(f));
                self.push(Writer::new(&[4]).u32(last).done());
            }
            GetContactByKey => {
                let f = self.find(slice(c, 1, 32)).map(|n| contact_frame(3, &n.contact));
                self.push(f.unwrap_or_else(|| refused(ErrorCode::NotFound)));
            }
            UpdateContact => {
                let (t, key) = (self.time(), array(&c[1..]));
                let path_len = c[35];
                let path = slice(c, 36, PathLen::decode(path_len).map_or(0, PathLen::bytes)).to_vec();
                let n = match self.nodes.iter().position(|n| n.contact.key == key) {
                    Some(i) => &mut self.nodes[i],
                    None => {
                        let contact = Contact { key, type_raw: c[33], flags: 0, path_len, path: vec![], name: text(until_nul(slice(c, 100, 32))), last_advert: 0, lat: 0.0, lon: 0.0, last_modified: t };
                        self.nodes.push(Node { contact, private: [0; 64], known: true });
                        self.nodes.last_mut().unwrap()
                    }
                };
                n.known = true;
                (n.contact.flags, n.contact.path_len, n.contact.path, n.contact.last_modified) = (c[34], path_len, path, t);
                self.push(OK);
            }
            RemoveContact => self.change(slice(c, 1, 32), |n| n.known = false),
            ResetPath => self.change(slice(c, 1, 32), |n| (n.contact.path_len, n.contact.path) = (FLOOD, vec![])),
            GetChannel => {
                let f = self.channels.get(usize::from(c[1])).map(|ch| Writer::new(&[0x12, ch.index]).padded(ch.name.as_bytes(), 32).raw(&ch.secret).done());
                self.push(f.unwrap_or_else(|| refused(ErrorCode::NotFound)));
            }
            SetChannel => {
                let i = usize::from(c[1]);
                self.channels[i] = Channel { index: c[1], name: text(until_nul(slice(c, 2, 32))), secret: array(from(c, 34)) };
                self.push(OK);
            }
            GetMessage => {
                let f = self.waiting.pop_front().unwrap_or(vec![0x0A]);
                self.push(f);
            }
            SendMessage => self.sent_direct(c),
            SendChannelMessage => self.sent_channel(c[2], u32_le(c, 3), &text(from(c, 7))),
            SendAdvertisement | SetFloodScope | SetOtherParams | ShareContact => self.push(OK),
            GetDefaultFloodScope => {
                let w = Writer::new(&[0x1C]);
                self.push(match &self.region {
                    Some(r) => w.padded(r.as_bytes(), 31).raw(&region_key(r).unwrap_or_default()).done(),
                    None => w.done(),
                });
            }
            SetDefaultFloodScope => {
                self.region = (c.len() > 1).then(|| text(until_nul(slice(c, 1, 31))));
                self.push(OK);
            }
            _ => self.push(refused(ErrorCode::UnsupportedCommand)),
        }
    }

    fn self_info(&mut self) {
        let m = &self.me;
        let w = Writer::new(&[5, 1]).i8(m.tx_power).i8(m.max_tx_power).raw(&m.key).i32((m.lat * 1e6) as i32).i32((m.lon * 1e6) as i32).raw(&[0; 4]);
        let w = w.u32((m.frequency_mhz * 1000.0).round() as u32).u32((m.bandwidth_khz * 1000.0).round() as u32);
        let f = w.u8(m.spreading_factor).u8(m.coding_rate).text(&m.name).done();
        self.push(f);
    }

    // Messages from others

    fn direct_frame(&mut self, from: usize, text: &str, t: u32) -> Vec<u8> {
        let c = &self.nodes[from].contact;
        let hops = if c.path_len == FLOOD { 2 } else { c.path_len };
        Writer::new(&[0x10]).i8(self.rng.i8(-10..40)).u16(0).raw(&c.key[..6]).u8(hops).u8(0).u32(t).text(text).done()
    }

    fn channel_frame(&mut self, channel: u8, who: &str, text: &str, t: u32) -> Vec<u8> {
        Writer::new(&[0x11]).i8(self.rng.i8(-8..30)).u16(0).u8(channel).raw(&[2, 0]).u32(t).text(who).text(": ").text(text).done()
    }

    /// A channel message as it goes over the air.
    fn group_packet(&self, channel: u8, who: &str, text: &str, t: u32, path: &[u8]) -> Vec<u8> {
        let secret = &self.channels[usize::from(channel)].secret;
        let sealed = crypto::channel::seal_text(t, 0, &format!("{who}: {text}"), secret);
        [&[header(PayloadType::GroupText, RouteType::Flood), path.len() as u8], path, &[crypto::channel::hash(secret)], &sealed].concat()
    }

    fn key(&self, node: usize) -> u8 {
        self.nodes[node].contact.key[0]
    }

    fn sent_direct(&mut self, c: &[u8]) {
        let (kind, attempt, t, text) = (c[1], c[2], u32_le(c, 3), text(from(c, 13)));
        let Some(i) = self.nodes.iter().position(|n| n.known && n.contact.key.starts_with(slice(c, 7, 6))) else {
            return self.push(refused(ErrorCode::NotFound));
        };
        let node = self.nodes[i].contact.clone();
        let ack = crypto::expected_ack(t, attempt, &text, &self.me.key);
        let flood = node.is_flood();
        self.push(Writer::new(&[6, flood.into()]).raw(&ack).u32(if flood { 6000 } else { 3000 } / self.options.speed).done());
        // Bob doesn't hear the first try.
        if kind != 0 || node.name == "Bob" && attempt == 0 {
            return;
        }
        let trip = self.rng.u32(500..1400);
        self.after(trip.into(), Later::Frame(Writer::new(&[0x82]).raw(&ack).u32(trip).done()));
        if node.kind() != ContactType::Chat || Reaction::parse(&text, true).is_some() {
            return;
        }
        let reply = if text.contains('?') { "Good question — let me check and get back to you.".into() } else { format!("Got it: \"{text}\" 👍") };
        let now = self.time();
        let f = self.direct_frame(i, &reply, now);
        if let Some(shared) = crypto::direct::shared_secret(&self.nodes[i].private, &self.me.key) {
            let sealed = crypto::direct::seal_text(self.me.key[0], node.key[0], now, 0, &reply, &shared);
            let raw = [&[header(PayloadType::TextMessage, RouteType::Direct), node.path.len() as u8], &node.path[..], &sealed].concat();
            self.after(2990, Later::Frame(heard(&raw, 7.5, -80)));
        }
        self.after(3000, Later::Queue(f));
    }

    fn sent_channel(&mut self, channel: u8, t: u32, text: &str) {
        if !self.channels.get(usize::from(channel)).is_some_and(Channel::is_configured) {
            return self.push(refused(ErrorCode::NotFound));
        }
        self.push(OK);
        // Two repeaters pass it on.
        let (name, hill, ridge) = (self.me.name.clone(), self.key(HILL), self.key(RIDGE));
        let first = self.group_packet(channel, &name, text, t, &[hill]);
        let second = self.group_packet(channel, &name, text, t, &[hill, ridge]);
        self.after(700, Later::Frame(heard(&first, 9.25, -71)));
        self.after(1600, Later::Frame(heard(&second, 2.5, -97)));
        if Reaction::parse(text, false).is_none() {
            let reaction = reactions::write("👍", Some(&name), t, text);
            let f = self.channel_frame(channel, "Alice", &reaction, t + 2);
            self.after(2500, Later::Queue(f));
        }
    }

    fn chatter(&mut self, i: usize) {
        let mention = format!("@[{}] you're coming in loud and clear", self.me.name);
        let lines = [
            ("Bob", "Anyone out near the beach today?"),
            ("Alice", "Signal is great from the library roof 📡"),
            ("Bob", "Just added a solar panel to my node ☀️"),
            ("Alice", &mention),
            ("Bob", "Weather looks good for the hike tomorrow"),
        ];
        let (who, text) = lines[i % lines.len()];
        let (t, hill) = (self.time(), self.key(HILL));
        let packet = self.group_packet(0, who, text, t, &[hill]);
        self.push(heard(&packet, 5.5, -88));
        let f = self.channel_frame(0, who, text, t);
        self.queue(f);
        let n = self.rng.usize(..self.nodes.len());
        if self.nodes[n].known {
            let c = &mut self.nodes[n].contact;
            (c.last_advert, c.last_modified) = (t, t);
            let f = [&[0x80][..], &c.key].concat();
            self.push(f);
        }
        if i == 0 {
            let carol = self.nodes.iter_mut().find(|n| n.contact.name == "Carol").map(|n| {
                n.contact.last_advert = t;
                contact_frame(0x8A, &n.contact)
            });
            self.push(carol.unwrap_or_default());
        }
        let wait = self.rng.u64(45_000..75_000);
        self.after(wait, Later::Chatter(i + 1));
    }

    /// Other people's packets passing by.
    fn traffic(&mut self) {
        let n = self.rng.usize(..self.nodes.len());
        let (from, hill, ridge) = (self.nodes[n].contact.clone(), self.key(HILL), self.key(RIDGE));
        let mut noise = vec![0; self.rng.usize(20..60)];
        self.rng.fill(&mut noise);
        let (kind, payload) = match self.rng.u8(..10) {
            0..3 => (PayloadType::GroupText, noise),
            3..5 => {
                let w = Writer::default().raw(&from.key).u32(self.time()).raw(&[0; 64]).u8(0x80 | from.type_raw);
                (PayloadType::Advert, w.text(&from.name).done())
            }
            5..7 => (PayloadType::TextMessage, [&[hill, from.key[0]], &noise[..]].concat()),
            7 => (PayloadType::Ack, noise[..4].to_vec()),
            _ => (PayloadType::Request, [&[hill, from.key[0]], &noise[..]].concat()),
        };
        let path: &[u8] = match self.rng.u8(..3) {
            0 => &[],
            1 => &[hill],
            _ => &[ridge, hill],
        };
        let raw = [&[header(kind, RouteType::Flood), path.len() as u8], path, &payload].concat();
        let (snr, rssi) = (9.0 - 4.0 * path.len() as f64 + self.rng.f64() * 3.0, -72 - 11 * path.len() as i8 - self.rng.i8(0..6));
        self.push(heard(&raw, snr, rssi));
        let wait = self.rng.u64(1500..5500);
        self.after(wait, Later::Traffic);
    }
}

const ALICE: usize = 0;
const HILL: usize = 2;
const RIDGE: usize = 3;

fn header(p: PayloadType, r: RouteType) -> u8 {
    (p as u8) << 2 | r as u8
}

fn heard(raw: &[u8], snr: f64, rssi: i8) -> Vec<u8> {
    [&[0x88, (snr * 4.0).round() as i8 as u8, rssi as u8], raw].concat()
}

fn contact_frame(code: u8, c: &Contact) -> Vec<u8> {
    let w = Writer::new(&[code]).raw(&c.key).u8(c.type_raw).u8(c.flags).u8(c.path_len).padded(&c.path, 64).padded(c.name.as_bytes(), 32);
    w.u32(c.last_advert).i32((c.lat * 1e6) as i32).i32((c.lon * 1e6) as i32).u32(c.last_modified).done()
}
