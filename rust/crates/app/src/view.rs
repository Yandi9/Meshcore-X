//! What the screens show, worked out from the app's data: texts, times, distances and colours.

use chrono::{DateTime, Datelike, Local, TimeZone};
use mc_core::store::{Message, Person};
use mc_core::{Chat, ChatRow, Radio, State, Status, text};
use meshcore::{Contact, ContactType, FLOOD, PathLen, SelfInfo, Stats, hex};

/// Whether the clock has 24 hours, and what time it is now.
#[derive(Clone, Copy)]
pub struct Clock {
    pub hours24: bool,
    pub now: DateTime<Local>,
}

impl Clock {
    pub fn now() -> Self {
        Self { hours24: hours24(), now: Local::now() }
    }

    fn at(ms: i64) -> DateTime<Local> {
        Local.timestamp_millis_opt(ms).single().unwrap_or_default()
    }

    pub fn time(&self, ms: i64) -> String {
        Self::at(ms).format(if self.hours24 { "%H:%M" } else { "%-I:%M %p" }).to_string()
    }

    pub fn day(&self, ms: i64) -> String {
        let t = Self::at(ms);
        match (self.now.date_naive() - t.date_naive()).num_days() {
            0 => "Today".into(),
            1 => "Yesterday".into(),
            2..7 => t.format("%A").to_string(),
            _ if t.year() == self.now.year() => t.format("%a, %b %-d").to_string(),
            _ => t.format("%b %-d, %Y").to_string(),
        }
    }

    /// The time today, and the day before that.
    pub fn short(&self, ms: i64) -> String {
        if Self::at(ms).date_naive() == self.now.date_naive() { self.time(ms) } else { self.day(ms) }
    }

    pub fn ago(&self, seconds: i64) -> String {
        match self.now.timestamp() - seconds {
            _ if seconds == 0 => "never".into(),
            ..60 => "just now".into(),
            s @ 60..3600 => format!("{} min ago", s / 60),
            s @ 3600..86_400 => format!("{} h ago", s / 3600),
            s => format!("{} d ago", s / 86_400),
        }
    }
}

#[cfg(windows)]
fn hours24() -> bool {
    #[link(name = "kernel32")]
    unsafe extern "system" {
        fn GetLocaleInfoEx(name: *const u16, kind: u32, data: *mut u16, len: i32) -> i32;
    }
    const LOCALE_ITIME: u32 = 0x23;
    let mut b = [0u16; 4];
    // SAFETY: the buffer is as long as said; no name means the user's own settings.
    let n = unsafe { GetLocaleInfoEx(std::ptr::null(), LOCALE_ITIME, b.as_mut_ptr(), b.len() as i32) };
    n > 0 && b[0] == u16::from(b'1')
}

#[cfg(not(windows))]
fn hours24() -> bool {
    false
}

/// The same name has the same colour, here and in the C# app.
pub fn colour(name: &str) -> u32 {
    const COLOURS: [u32; 12] =
        [0x2463EB, 0x8B5CF6, 0xEC4899, 0xF59E0B, 0x10B981, 0x06B6D4, 0xEF4444, 0x6366F1, 0x84CC16, 0xF97316, 0x14B8A6, 0xA855F7];
    let h = name.encode_utf16().fold(17u32, |h, c| h.wrapping_mul(31).wrapping_add(c.into()));
    COLOURS[(h & 0x7FFF_FFFF) as usize % COLOURS.len()]
}

pub fn initials(name: &str) -> String {
    let first = |w: &str| w.chars().next().map(|c| c.to_uppercase().to_string()).unwrap_or_default();
    let s: String = name.split([' ', '-', '_', '.']).filter(|w| !w.is_empty()).take(2).map(first).collect();
    if s.is_empty() { "?".into() } else { s }
}

pub fn hops(n: usize) -> String {
    match n {
        0 => "direct".into(),
        1 => "1 hop".into(),
        n => format!("{n} hops"),
    }
}

/// The number the screens know a chat by.
pub fn chat_number(c: Chat) -> i32 {
    match c {
        Chat::Contact(id) => i32::try_from(id).unwrap_or(0),
        Chat::Channel(i) => -1 - i32::from(i),
    }
}

pub fn chat_from(n: i32) -> Chat {
    if n < 0 { Chat::Channel((-1 - n) as u8) } else { Chat::Contact(n.into()) }
}

#[derive(Debug, Clone, PartialEq)]
pub struct ChatView {
    pub chat: i32,
    pub name: String,
    pub preview: String,
    pub time: String,
    pub initials: String,
    pub icon: i32,
    pub colour: u32,
    pub unread: String,
    pub mention: bool,
    pub muted: bool,
}

/// The round picture of a chat: its letters, or which icon (1: public, 2: hashtag, 3: private).
pub fn picture(chat: Chat, name: &str, public: bool) -> (String, i32, u32) {
    match chat {
        Chat::Contact(_) => (initials(name), 0, colour(name)),
        Chat::Channel(_) if public => (String::new(), 1, 0x22A559),
        Chat::Channel(_) => (String::new(), if name.starts_with('#') { 2 } else { 3 }, colour(name)),
    }
}

pub fn chat(c: &ChatRow, clock: Clock) -> ChatView {
    let (initials, icon, colour) = picture(c.chat, &c.name, c.public_channel);
    let preview = c.last.as_ref().map_or(String::new(), |m| {
        let t = text::readable(&m.text).replace('\n', " ");
        match (&m.sender, m.outgoing) {
            (_, true) => format!("You: {t}"),
            (Some(s), _) => format!("{s}: {t}"),
            _ => t,
        }
    });
    ChatView {
        chat: chat_number(c.chat),
        name: c.name.clone(),
        preview,
        time: c.last.as_ref().map_or(String::new(), |m| clock.short(m.at)),
        initials,
        icon,
        colour,
        unread: match c.unread {
            0 => String::new(),
            n @ 1..100 => n.to_string(),
            _ => "99+".into(),
        },
        mention: c.mentions > 0,
        muted: c.muted,
    }
}

#[derive(Debug, Clone, PartialEq)]
pub struct MessageView {
    pub id: i32,
    pub day: String,
    pub mine: bool,
    pub sender: String,
    pub colour: u32,
    pub text: String,
    pub info: String,
    pub mark: i32,
    pub status: String,
    pub repeats: i32,
    pub mention: bool,
    pub link: String,
    pub reactions: Vec<(String, bool)>,
}

/// The first web address in a text.
fn web_link(text: &str) -> Option<&str> {
    let at = ["https://", "http://"].iter().filter_map(|p| text.find(p)).min()?;
    let url = text[at..].split(|c: char| c.is_whitespace() || "<>\"".contains(c)).next()?;
    let url = url.trim_end_matches(['.', ',', ';', ':', '!', '?', ')', '\'']);
    (url.len() > 10).then_some(url)
}

pub fn messages(list: &[Message], clock: Clock) -> Vec<MessageView> {
    let mut out: Vec<MessageView> = vec![];
    let (mut day, mut before) = (String::new(), None);
    for m in list {
        let d = clock.day(m.at);
        let new_day = d != day;
        let sender = if m.outgoing { None } else { m.sender.as_deref() };
        let show_sender = sender.is_some() && (new_day || before != Some(sender));
        let mut info: Vec<String> = vec![];
        if !m.outgoing {
            info.extend(m.snr.map(|s| format!("SNR {s}")));
            info.extend(PathLen::decode(m.path_len).filter(|_| m.path_len != FLOOD).map(|p| hops(p.hops)));
        }
        info.push(clock.time(m.at));
        let (mark, status) = match m.status {
            _ if !m.outgoing => (0, String::new()),
            Status::Waiting => (1, "Waiting for the radio".into()),
            Status::Sending => (1, String::new()),
            Status::Retrying => (1, format!("Not confirmed yet, try {}", m.tries + 1)),
            Status::Sent => (2, String::new()),
            Status::Delivered => (3, String::new()),
            Status::Failed => (4, "Not delivered. Right-click it to send it again.".into()),
        };
        out.push(MessageView {
            id: m.id as i32,
            day: if new_day { d.clone() } else { String::new() },
            mine: m.outgoing,
            sender: if show_sender { sender.unwrap_or_default().into() } else { String::new() },
            colour: colour(sender.unwrap_or_default()),
            text: text::readable(&m.text),
            info: info.join(" · "),
            mark,
            status,
            repeats: m.repeats as i32,
            mention: m.mention,
            link: web_link(&m.text).unwrap_or_default().into(),
            reactions: m.reactions.iter().map(|(e, n, mine)| (if *n > 1 { format!("{e} {n}") } else { e.clone() }, *mine)).collect(),
        });
        day = d;
        before = Some(sender);
    }
    out
}

pub fn kind(c: &Contact) -> (i32, &'static str) {
    match c.kind() {
        ContactType::Chat => (1, "Companion"),
        ContactType::Repeater => (2, "Repeater"),
        ContactType::Room => (3, "Room server"),
        ContactType::Sensor => (4, "Sensor"),
    }
}

#[derive(Debug, Clone, PartialEq)]
pub struct ContactView {
    pub id: i32,
    pub name: String,
    pub detail: String,
    pub when: String,
    pub kind: i32,
    pub favorite: bool,
}

/// When something was last heard of a node, in seconds. A clock that runs ahead doesn't count.
pub fn last_heard(p: &Person, clock: Clock) -> i64 {
    let advert = i64::from(p.contact.last_advert);
    let advert = if advert > clock.now.timestamp() + 300 { 0 } else { advert };
    advert.max(p.heard / 1000)
}

pub fn contact(p: &Person, clock: Clock) -> ContactView {
    let (kind, name) = kind(&p.contact);
    let path = match p.contact.hops() {
        Some(n) if !p.contact.is_flood() => hops(n),
        _ => "no path yet".into(),
    };
    ContactView {
        id: p.id as i32,
        name: name_of(&p.contact),
        detail: format!("{name} · {path}"),
        when: clock.ago(last_heard(p, clock)),
        kind,
        favorite: p.contact.flags & meshcore::flags::FAVORITE != 0,
    }
}

/// A node that never said its name goes by its key.
pub fn name_of(c: &Contact) -> String {
    if c.name.is_empty() { hex(&c.key[..4]).to_uppercase() } else { c.name.clone() }
}

/// In groups, which are easier to compare and can go on in the next line.
fn key(k: &[u8]) -> String {
    k.chunks(4).map(|c| hex(c).to_uppercase()).collect::<Vec<_>>().join(" ")
}

fn kilometres(a: (f64, f64), b: (f64, f64)) -> f64 {
    let (la, lb) = (a.0.to_radians(), b.0.to_radians());
    let h = ((lb - la) / 2.0).sin().powi(2) + la.cos() * lb.cos() * ((b.1 - a.1).to_radians() / 2.0).sin().powi(2);
    6371.0 * 2.0 * h.sqrt().min(1.0).asin()
}

/// The Maidenhead square radio amateurs use, such as JJ01ma.
fn grid(lat: f64, lon: f64) -> String {
    let (x, y) = ((lon + 180.0).clamp(0.0, 359.999_99), (lat + 90.0).clamp(0.0, 179.999_99));
    let letter = |base: u8, n: f64| char::from(base + n as u8);
    [
        letter(b'A', x / 20.0),
        letter(b'A', y / 10.0),
        letter(b'0', x % 20.0 / 2.0),
        letter(b'0', y % 10.0),
        letter(b'a', x % 2.0 * 12.0),
        letter(b'a', y % 1.0 * 24.0),
    ]
    .iter()
    .collect()
}

pub fn contact_facts(p: &Person, known: &[Person], me: Option<&SelfInfo>, clock: Clock) -> Vec<(String, String)> {
    let c = &p.contact;
    let mut f = vec![];
    let mut add = |label: &str, value: String| f.push((label.to_owned(), value));
    let path = match PathLen::decode(c.path_len) {
        Some(l) if !c.is_flood() && l.hops > 0 => {
            let size = c.path.len() / l.hops;
            let name = |h: &[u8]| {
                let mut fits = known.iter().filter(|k| k.contact.kind() == ContactType::Repeater && k.contact.key.starts_with(h));
                match (fits.next(), fits.next()) {
                    (Some(k), None) => format!("{} ({})", name_of(&k.contact), hex(h).to_uppercase()),
                    // More than one fits, or none.
                    _ => hex(h).to_uppercase(),
                }
            };
            format!("{}: {}", hops(l.hops), c.path.chunks(size.max(1)).map(name).collect::<Vec<_>>().join(" → "))
        }
        Some(_) if !c.is_flood() => "Direct, without repeaters".into(),
        _ => "Not known yet: messages go to the whole mesh".into(),
    };
    add("Path", path);
    add("Last advert", clock.ago(c.last_advert.into()));
    add("Last heard", clock.ago(last_heard(p, clock)));
    if let Some(n) = p.advert_hops {
        add("Advert reached us", if n == 0 { "directly".into() } else { format!("over {}", hops(n.into())) });
    }
    if c.has_location() {
        add("Location", format!("{:.5}, {:.5}", c.lat, c.lon));
        add("Grid square", grid(c.lat, c.lon));
        if let Some(m) = me.filter(|m| m.lat != 0.0 || m.lon != 0.0) {
            let km = kilometres((m.lat, m.lon), (c.lat, c.lon));
            add("Distance", format!("{km:.1} km ({:.1} mi)", km * 0.621_371));
        }
    }
    add("Public key", key(&c.key));
    f
}

pub fn radio_facts(r: &Radio) -> Vec<(String, String)> {
    let mut f = vec![("Model".to_owned(), r.device.model.clone()), ("Firmware".into(), format!("{} ({})", r.device.version, r.device.build))];
    if let Some((used, total)) = r.battery.and_then(|b| b.storage) {
        f.push(("Storage".into(), format!("{used} of {total} KB used")));
    }
    f.push(("Room for".into(), format!("{} contacts, {} channels", r.device.max_contacts, r.device.max_channels)));
    f.push(("Public key".into(), key(&r.info.key)));
    f
}

fn duration(s: u32) -> String {
    match s {
        0..3600 => format!("{} min", s / 60),
        3600..86_400 => format!("{} h {} min", s / 3600, s % 3600 / 60),
        _ => format!("{} d {} h", s / 86_400, s % 86_400 / 3600),
    }
}

pub fn stats(list: &[Stats]) -> Vec<(String, String)> {
    let mut f = vec![];
    for s in list {
        let mut add = |label: &str, value: String| f.push((label.to_owned(), value));
        match s {
            Stats::Core { uptime, queue, .. } => {
                add("Running for", duration(*uptime));
                add("Waiting to be sent", queue.to_string());
            }
            Stats::Radio { noise_floor, last_rssi, last_snr, tx_airtime, rx_airtime } => {
                add("Noise floor", format!("{noise_floor} dBm"));
                add("Last packet", format!("{last_rssi} dBm, SNR {last_snr}"));
                add("Time sending", duration(*tx_airtime));
                add("Time receiving", duration(*rx_airtime));
            }
            Stats::Packets { received, sent, receive_errors, .. } => {
                add("Packets received", received.to_string());
                add("Packets sent", sent.to_string());
                add("Damaged packets", receive_errors.to_string());
            }
        }
    }
    f
}

/// What the line at the bottom says about the connection.
pub fn state(s: &State, target: Option<&mc_core::Target>) -> String {
    let to = target.map(mc_core::Target::describe).unwrap_or_default();
    match s {
        State::Offline => "Not connected".into(),
        State::Connecting => format!("Connecting to {to}…"),
        State::Syncing(what, 0, _) => format!("Reading {what}…"),
        State::Syncing(what, n, 0) => format!("Reading {what}… {n}"),
        State::Syncing(what, n, all) => format!("Reading {what}… {n} of {all}"),
        State::Ready => to,
        State::Retrying(s) => format!("Connection lost. Next try in {s} s"),
        State::Failed(why) => why.clone(),
    }
}

pub struct Preset {
    pub name: &'static str,
    pub mhz: f64,
    pub khz: f64,
    pub sf: u8,
    pub cr: u8,
}

/// kHz, as LoRa chips have them.
pub const BANDWIDTHS: [f64; 10] = [7.8, 10.4, 15.6, 20.8, 31.25, 41.7, 62.5, 125.0, 250.0, 500.0];

const fn p(name: &'static str, mhz: f64, khz: f64, sf: u8, cr: u8) -> Preset {
    Preset { name, mhz, khz, sf, cr }
}

pub const PRESETS: &[Preset] = &[
    p("USA / Canada", 910.525, 62.5, 7, 5),
    p("Canada: British Columbia", 909.0, 62.5, 7, 5),
    p("USA: WCMesh (Southern California)", 927.875, 62.5, 7, 5),
    p("USA: PhillyMesh", 919.5, 500.0, 10, 5),
    p("USA: LVMesh", 910.525, 500.0, 10, 5),
    p("Costa Rica", 910.525, 125.0, 11, 5),
    p("Chile", 927.875, 62.5, 8, 5),
    p("Brazil", 923.125, 62.5, 8, 8),
    p("EU / UK / Switzerland", 869.618, 62.5, 8, 8),
    p("Netherlands / Hungary / Slovakia", 869.618, 62.5, 7, 5),
    p("Czech Republic", 869.432, 62.5, 7, 5),
    p("Portugal 868", 869.618, 62.5, 7, 6),
    p("Portugal 433", 433.375, 62.5, 9, 6),
    p("EU 433 MHz (narrow)", 433.65, 62.5, 8, 8),
    p("EU 433 MHz (long range)", 433.65, 250.0, 11, 5),
    p("Australia", 915.8, 250.0, 10, 5),
    p("Australia (narrow)", 916.575, 62.5, 7, 7),
    p("Australia (mid)", 915.075, 125.0, 9, 5),
    p("Australia: SA, WA", 923.125, 62.5, 8, 8),
    p("Australia: QLD", 923.125, 62.5, 8, 5),
    p("New Zealand (narrow)", 917.375, 62.5, 7, 5),
    p("New Zealand (Gisborne)", 917.375, 250.0, 11, 5),
    p("Vietnam (narrow)", 920.25, 62.5, 8, 5),
];

/// The preset with these settings, counted from 1; 0 is "own settings".
pub fn preset_of(i: &SelfInfo) -> i32 {
    let same = |p: &Preset| {
        (p.mhz - i.frequency_mhz).abs() < 0.0005 && (p.khz - i.bandwidth_khz).abs() < 0.05 && (p.sf, p.cr) == (i.spreading_factor, i.coding_rate)
    };
    PRESETS.iter().position(same).map_or(0, |n| n as i32 + 1)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn clock() -> Clock {
        Clock { hours24: true, now: Local.with_ymd_and_hms(2026, 5, 20, 15, 30, 0).unwrap() }
    }

    fn at(day: u32, hour: u32) -> i64 {
        Local.with_ymd_and_hms(2026, 5, day, hour, 5, 0).unwrap().timestamp_millis()
    }

    #[test]
    fn times() {
        let c = clock();
        let days: Vec<_> = [at(20, 9), at(19, 23), at(18, 9), at(1, 9)].iter().map(|t| c.short(*t)).collect();
        assert_eq!(days, ["09:05", "Yesterday", "Monday", "Fri, May 1"]);
        assert_eq!(Clock { hours24: false, ..c }.time(at(20, 21)), "9:05 PM");
        let now = c.now.timestamp();
        let ago: Vec<_> = [0, now + 5, now - 59, now - 60, now - 7200, now - 200_000].iter().map(|t| c.ago(*t)).collect();
        assert_eq!(ago, ["never", "just now", "just now", "1 min ago", "2 h ago", "2 d ago"]);
    }

    #[test]
    fn names() {
        assert_eq!((initials("Ridge RPT"), initials("élan"), initials("--"), initials("a-b.c")), ("RR".into(), "É".into(), "?".into(), "AB".into()));
        // The colours in the C# app's pictures.
        assert_eq!((colour("Alice"), colour("Bob")), (0xF59E0B, 0x10B981));
        for c in [Chat::Contact(7), Chat::Channel(0), Chat::Channel(39)] {
            assert_eq!(chat_from(chat_number(c)), c);
        }
    }

    #[test]
    fn places() {
        assert_eq!((grid(1.0064, 1.0278).as_str(), grid(90.0, 180.0).as_str(), grid(-90.0, -180.0).as_str()), ("JJ01ma", "RR99xx", "AA00aa"));
        assert!((kilometres((1.0, 1.0), (1.0064, 1.0278)) - 3.2).abs() < 0.05);
    }

    #[test]
    fn a_conversation() {
        let m = |id: i64, sender: Option<&str>, t: i64, text: &str| Message {
            id,
            at: t,
            outgoing: sender.is_none(),
            sender: sender.map(str::to_owned),
            snr: sender.map(|_| 6.5),
            path_len: if id == 2 { 0 } else { 2 },
            ..Message::new(Chat::Channel(0), text)
        };
        let list = [
            m(1, Some("Bob"), at(19, 9), "see https://example.com/a."),
            m(2, Some("Bob"), at(20, 9), "hi @[Al]"),
            m(3, Some("Bob"), at(20, 9), "again"),
            Message { status: Status::Failed, ..m(4, None, at(20, 10), "me") },
            m(5, Some("Bob"), at(20, 11), "back"),
        ];
        let v = messages(&list, clock());
        assert_eq!(v.iter().map(|m| m.day.as_str()).collect::<Vec<_>>(), ["Yesterday", "Today", "", "", ""]);
        assert_eq!(v.iter().map(|m| m.sender.as_str()).collect::<Vec<_>>(), ["Bob", "Bob", "", "", "Bob"]);
        assert_eq!((v[0].link.as_str(), v[1].text.as_str(), v[1].link.as_str()), ("https://example.com/a", "hi @Al", ""));
        assert_eq!((v[0].info.as_str(), v[1].info.as_str(), v[3].info.as_str()), ("SNR 6.5 · 2 hops · 09:05", "SNR 6.5 · direct · 09:05", "10:05"));
        assert_eq!((v[3].mark, v[3].status.is_empty(), v[4].mark), (4, false, 0));
    }

    #[test]
    fn presets_are_found_again() {
        for (n, p) in PRESETS.iter().enumerate() {
            let i = SelfInfo { frequency_mhz: p.mhz, bandwidth_khz: p.khz, spreading_factor: p.sf, coding_rate: p.cr, ..Default::default() };
            assert_eq!(preset_of(&i), n as i32 + 1, "{}", p.name);
            assert!(BANDWIDTHS.contains(&p.khz));
        }
        assert_eq!(preset_of(&SelfInfo::default()), 0);
    }
}
