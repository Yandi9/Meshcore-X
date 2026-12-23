//! Frames from the radio to [`Event`]s. A frame that's too short or unknown becomes [`Event::Unreadable`], never a panic.

use crate::bytes::*;
use crate::codes::*;
use crate::event::Event;
use crate::model::*;
use crate::path::{FLOOD, PathLen};
use crate::rxlog::Packet;

const CONTACT: usize = 147;

type Parsed = Result<Event, String>;

pub fn parse(frame: &[u8]) -> Event {
    let unreadable = |reason: String| Event::Unreadable { frame: frame.to_vec(), reason };
    let Some((&code, p)) = frame.split_first() else { return unreadable("empty frame".into()) };
    match Response::from_byte(code) {
        Some(r) => body(r, p).unwrap_or_else(unreadable),
        None => unreadable(format!("unknown code 0x{code:02X}")),
    }
}

fn need(p: &[u8], n: usize) -> Result<(), String> {
    if p.len() < n { Err(format!("too short: {} of {n} bytes", p.len())) } else { Ok(()) }
}

fn body(r: Response, p: &[u8]) -> Parsed {
    Ok(match r {
        Response::Ok => Event::Ok((p.len() >= 4).then(|| u32_le(p, 0))),
        Response::Error => Event::Error(p.first().copied()),
        Response::SelfInfo => self_info(p)?,
        Response::DeviceInfo => device_info(p)?,
        Response::Battery => {
            need(p, 2)?;
            if p.len() > 2 {
                need(p, 10)?;
            }
            Event::Battery(Battery { millivolts: u16_le(p, 0), storage: (p.len() >= 10).then(|| (u32_le(p, 2), u32_le(p, 6))) })
        }
        Response::CurrentTime => {
            need(p, 4)?;
            Event::Time(u32_le(p, 0))
        }
        Response::Disabled => Event::Disabled,
        Response::PrivateKey => {
            need(p, 64)?;
            Event::PrivateKey(p[..64].to_vec())
        }
        Response::AdvertPath => {
            need(p, 5)?;
            let len = PathLen::decode(p[4]).ok_or("reserved path length")?.bytes();
            need(p, 5 + len)?;
            Event::AdvertPath { heard_at: u32_le(p, 0), path_len: p[4], path: p[5..5 + len].to_vec() }
        }
        Response::TuningParams => {
            need(p, 8)?;
            Event::Tuning { rx_delay_base: f64::from(u32_le(p, 0)) / 1000.0, airtime_factor: f64::from(u32_le(p, 4)) / 1000.0 }
        }
        Response::AutoAddConfig => {
            need(p, 1)?;
            Event::AutoAdd { mask: p[0], max_hops: p.get(1).copied().unwrap_or(0) }
        }
        Response::AllowedRepeatFreq => Event::RepeatFrequencies(p.chunks_exact(8).map(|c| (u32_le(c, 0), u32_le(c, 4))).collect()),
        Response::DefaultFloodScope => match p.len() {
            0 => Event::DefaultFloodScope(None),
            47 => Event::DefaultFloodScope(Some((text(until_nul(&p[..31])), array(&p[31..])))),
            n => return Err(format!("wrong size: {n}")),
        },
        Response::CliReply => Event::CliReply(String::from_utf8(until_nul(p).to_vec()).unwrap_or_default()),
        Response::ContactStart => {
            need(p, 4)?;
            Event::ContactsStart(u32_le(p, 0))
        }
        Response::Contact => Event::Contact(contact(p)?),
        Response::NewAdvertisement => Event::NewContact(contact(p)?),
        Response::ContactEnd => Event::ContactsEnd((p.len() >= 4).then(|| u32_le(p, 0))),
        Response::ContactUri => Event::ContactUri(format!("meshcore://{}", hex(p))),
        Response::MessageSent => {
            need(p, 9)?;
            Event::Sent(Sent { flood: p[0] == 1, ack: array(&p[1..5]), timeout_ms: u32_le(p, 5) })
        }
        Response::NoMoreMessages => Event::NoMoreMessages,
        Response::ContactMessage => direct_message(p, None)?,
        Response::ContactMessageV3 => {
            need(p, 15)?;
            direct_message(&p[3..], Some(snr(p[0])))?
        }
        Response::ChannelMessage => channel_message(p, None)?,
        Response::ChannelMessageV3 => {
            need(p, 10)?;
            channel_message(&p[3..], Some(snr(p[0])))?
        }
        Response::ChannelData => {
            need(p, 8)?;
            Event::ChannelData(ChannelData {
                channel: p[3],
                path_len: p[4],
                kind: u16_le(p, 5),
                data: slice(p, 8, p[7].into()).to_vec(),
                snr: snr(p[0]),
            })
        }
        Response::Ack => {
            need(p, 4)?;
            Event::Ack { code: array(p), trip_ms: (p.len() >= 8).then(|| u32_le(p, 4)) }
        }
        Response::MessagesWaiting => Event::MessagesWaiting,
        Response::Advertisement => Event::Advert(key(p)?),
        Response::PathUpdate => Event::PathUpdate(key(p)?),
        Response::ContactDeleted => Event::ContactDeleted(key(p)?),
        Response::ContactsFull => Event::ContactsFull,
        Response::Status => {
            need(p, 58)?;
            let mut s = status_body(&p[7..], false).ok_or("too short")?;
            s.node = p[1..7].to_vec();
            Event::Status(s)
        }
        Response::Telemetry => {
            need(p, 7)?;
            Event::Telemetry { node: array(&p[1..7]), data: p[7..].to_vec() }
        }
        Response::Binary => {
            need(p, 5)?;
            Event::Binary { tag: array(&p[1..5]), data: p[5..].to_vec() }
        }
        Response::PathDiscovery => discovered_path(p)?,
        Response::ControlData => control(p)?,
        Response::LoginSuccess => Event::LoginOk(login(p)),
        Response::LoginFailed => Event::LoginFailed((p.len() >= 7).then(|| array(&p[1..7]))),
        Response::SignStart => {
            need(p, 5)?;
            Event::SignStart(u32_le(p, 1))
        }
        Response::Signature => Event::Signature(p.to_vec()),
        Response::Stats => stats(p)?,
        Response::ChannelInfo => {
            need(p, 49)?;
            Event::Channel(Channel { index: p[0], name: text(until_nul(&p[1..33])), secret: array(&p[33..49]) })
        }
        Response::CustomVars => Event::CustomVars(custom_vars(p)),
        Response::RawData => {
            need(p, 3)?;
            Event::Raw { snr: snr(p[0]), rssi: p[1] as i8, data: p[3..].to_vec() }
        }
        Response::LogData => {
            let (s, rssi, raw) = if p.len() >= 2 { (Some(snr(p[0])), Some(p[1] as i8), &p[2..]) } else { (None, None, p) };
            Packet::parse(s, rssi, raw).map_or_else(|| Event::HeardUnreadable(raw.to_vec()), Event::Heard)
        }
        Response::TraceData => trace(p)?,
    })
}

fn key(p: &[u8]) -> Result<Key, String> {
    need(p, 32)?;
    Ok(array(p))
}

fn degrees(p: &[u8], o: usize) -> f64 {
    f64::from(i32_le(p, o)) / 1e6
}

fn self_info(p: &[u8]) -> Parsed {
    need(p, 57)?;
    let telemetry = p[45];
    Ok(Event::SelfInfo(SelfInfo {
        advert_type: p[0],
        tx_power: p[1] as i8,
        max_tx_power: p[2] as i8,
        key: array(&p[3..35]),
        lat: degrees(p, 35),
        lon: degrees(p, 39),
        multi_acks: p[43],
        advert_location_policy: p[44],
        telemetry_environment: telemetry >> 4 & 3,
        telemetry_location: telemetry >> 2 & 3,
        telemetry_base: telemetry & 3,
        manual_add_contacts: p[46] > 0,
        frequency_mhz: f64::from(u32_le(p, 47)) / 1000.0,
        bandwidth_khz: f64::from(u32_le(p, 51)) / 1000.0,
        spreading_factor: p[55],
        coding_rate: p[56],
        name: trim_control(&text(&p[57..])),
    }))
}

fn device_info(p: &[u8]) -> Parsed {
    need(p, 1)?;
    let mut d = DeviceInfo { protocol: p[0], ..Default::default() };
    if d.protocol >= 3 {
        need(p, 79)?;
        let field = |o: usize, n: usize| trim_control(&text(until_nul(&p[o..o + n])));
        d.max_contacts = usize::from(p[1]) * 2;
        d.max_channels = p[2].into();
        d.ble_pin = u32_le(p, 3);
        d.build = field(7, 12);
        d.model = field(19, 40);
        d.version = field(59, 20);
        d.client_repeat = d.protocol >= 9 && p.get(79).is_some_and(|b| *b != 0);
        d.path_hash_mode = if d.protocol >= 10 { p.get(80).copied().unwrap_or(0) } else { 0 };
    }
    Ok(Event::DeviceInfo(d))
}

fn contact(p: &[u8]) -> Result<Contact, String> {
    need(p, CONTACT)?;
    let path_len = p[34];
    let bytes = if path_len == FLOOD { 0 } else { PathLen::decode(path_len).ok_or("reserved path length")?.bytes() };
    Ok(Contact {
        key: array(p),
        type_raw: p[32],
        flags: p[33],
        path_len,
        path: p[35..35 + bytes.min(64)].to_vec(),
        name: trim_control(&text_prefix(until_nul(&p[99..131]))),
        last_advert: u32_le(p, 131),
        lat: degrees(p, 135),
        lon: degrees(p, 139),
        last_modified: u32_le(p, 143),
    })
}

fn direct_message(p: &[u8], snr: Option<f64>) -> Parsed {
    need(p, 12)?;
    let kind = p[7];
    let signed = kind == TextType::Signed as u8;
    if signed {
        need(p, 16)?;
    }
    Ok(Event::DirectMessage(DirectMessage {
        sender: array(p),
        path_len: p[6],
        text_type: kind,
        timestamp: u32_le(p, 8),
        author: signed.then(|| array(&p[12..16])),
        text: text(&p[if signed { 16 } else { 12 }..]),
        snr,
    }))
}

fn channel_message(p: &[u8], snr: Option<f64>) -> Parsed {
    need(p, 7)?;
    Ok(Event::ChannelMessage(ChannelMessage {
        channel: p[0],
        path_len: p[1],
        text_type: p[2],
        timestamp: u32_le(p, 3),
        text: text(&p[7..]),
        snr,
    }))
}

/// A status without the node's key, as it comes in a binary reply.
pub fn status(p: &[u8], room: bool) -> Option<Status> {
    status_body(p, room)
}

fn status_body(p: &[u8], room: bool) -> Option<Status> {
    if p.len() < 48 {
        return None;
    }
    let word = |o: usize| (p.len() >= o + 4).then(|| u32_le(p, o));
    Some(Status {
        node: vec![],
        battery_mv: u16_le(p, 0),
        tx_queue: u16_le(p, 2),
        noise_floor: i16_le(p, 4),
        last_rssi: i16_le(p, 6),
        received: u32_le(p, 8),
        sent: u32_le(p, 12),
        airtime: u32_le(p, 16),
        uptime: u32_le(p, 20),
        sent_flood: u32_le(p, 24),
        sent_direct: u32_le(p, 28),
        received_flood: u32_le(p, 32),
        received_direct: u32_le(p, 36),
        full_events: u16_le(p, 40),
        last_snr: f64::from(i16_le(p, 42)) / 4.0,
        direct_duplicates: u16_le(p, 44),
        flood_duplicates: u16_le(p, 46),
        extra: if room {
            StatusExtra::Room { posted: word(48).map(|w| w as u16), pushed: word(48).map(|w| (w >> 16) as u16) }
        } else {
            StatusExtra::Repeater { rx_airtime: word(48).unwrap_or(0), receive_errors: word(52).unwrap_or(0) }
        },
    })
}

fn login(p: &[u8]) -> Login {
    let mut l = Login { permissions: 0, is_admin: false, node: vec![], server_time: None, firmware_level: None };
    if p.len() < 7 {
        return l;
    }
    l.is_admin = p[0] == 1;
    l.node = p[1..7].to_vec();
    if p.len() >= 13 {
        l.permissions = if l.is_admin { 2 } else { u8::from(p[11] == 2) };
        l.server_time = Some(u32_le(p, 7)).filter(|t| *t != 0);
        l.firmware_level = Some(p[12]);
    } else {
        l.permissions = match p[0] {
            1 => 2,
            2 => 0,
            _ => 1,
        };
    }
    l
}

fn stats(p: &[u8]) -> Parsed {
    need(p, 1)?;
    let d = &p[1..];
    Ok(Event::Stats(match p[0] {
        0 => {
            need(d, 9)?;
            Stats::Core { battery_mv: u16_le(d, 0), uptime: u32_le(d, 2), errors: u16_le(d, 6), queue: d[8] }
        }
        1 => {
            need(d, 12)?;
            Stats::Radio {
                noise_floor: i16_le(d, 0),
                last_rssi: d[2] as i8,
                last_snr: snr(d[3]),
                tx_airtime: u32_le(d, 4),
                rx_airtime: u32_le(d, 8),
            }
        }
        2 => {
            need(d, 24)?;
            let w = |i: usize| u32_le(d, i * 4);
            Stats::Packets { received: w(0), sent: w(1), flood_tx: w(2), direct_tx: w(3), flood_rx: w(4), direct_rx: w(5), receive_errors: w(6) }
        }
        n => return Err(format!("unknown statistics {n}")),
    }))
}

fn custom_vars(p: &[u8]) -> Vec<(String, String)> {
    let Ok(s) = std::str::from_utf8(p) else { return vec![] };
    let mut vars: Vec<(String, String)> = vec![];
    for (k, v) in s.split(',').filter_map(|pair| pair.split_once(':')).filter(|(k, v)| !k.is_empty() && !v.is_empty()) {
        match vars.iter_mut().find(|(n, _)| n == k) {
            Some(known) => known.1 = v.into(),
            None => vars.push((k.into(), v.into())),
        }
    }
    vars
}

fn discovered_path(p: &[u8]) -> Parsed {
    need(p, 9)?;
    let mut o = 7;
    let mut part = || -> Result<(u8, Vec<u8>), String> {
        let Some(&len) = p.get(o) else { return Ok((0, vec![])) };
        let bytes = PathLen::decode(len).map_or(0, PathLen::bytes);
        need(p, o + 1 + bytes)?;
        let path = p[o + 1..o + 1 + bytes].to_vec();
        o += 1 + bytes;
        Ok((len, path))
    };
    let (out_len, out) = part()?;
    let (in_len, inbound) = part()?;
    Ok(Event::Path(DiscoveredPath { node: array(&p[1..7]), out_len, out, in_len, inbound }))
}

fn control(p: &[u8]) -> Parsed {
    need(p, 4)?;
    let (heard, rssi, path_len, kind, data) = (snr(p[0]), p[1] as i8, p[2], p[3], &p[4..]);
    if kind & 0xF0 == 0x90 && data.len() >= 5 {
        let key = match data.len() {
            37.. => &data[5..37],
            13.. => &data[5..13],
            _ => &data[5..],
        };
        return Ok(Event::Discovered(Discovered {
            node_type: kind & 15,
            snr_in: snr(data[0]),
            snr: heard,
            rssi,
            path_len,
            tag: array(&data[1..5]),
            key: key.to_vec(),
        }));
    }
    Ok(Event::Control { snr: heard, rssi, path_len, kind, data: data.to_vec() })
}

fn trace(p: &[u8]) -> Parsed {
    need(p, 11)?;
    let (len, flags) = (usize::from(p[1]), p[2]);
    let size = 1usize << (flags & 3);
    let count = len / size;
    let signals = 11 + len;
    need(p, signals + count + 1)?;
    let mut hops: Vec<_> = (0..count)
        .map(|i| {
            let h = &p[11 + i * size..11 + (i + 1) * size];
            (h.iter().any(|b| *b != 0xFF).then(|| h.to_vec()), snr(p[signals + i]))
        })
        .collect();
    hops.push((None, snr(p[signals + count])));
    Ok(Event::Trace(Trace { tag: u32_le(p, 3), auth: u32_le(p, 7), flags, path_len: p[1], hops }))
}

// The bodies of binary replies.

/// The number of neighbours the node has in all, and the ones in this reply.
pub fn neighbours(d: &[u8], key_len: usize) -> (usize, Vec<Neighbour>) {
    let (total, count) = (i16_le(d, 0), i16_le(d, 2));
    if d.len() < 4 || total < 0 || count < 0 {
        return (0, vec![]);
    }
    let list = d[4..].chunks_exact(key_len + 5).take(count as usize);
    let list = list.map(|e| Neighbour { key: e[..key_len].to_vec(), seconds_ago: i32_le(e, key_len), snr: snr(e[key_len + 4]) });
    (total as usize, list.collect())
}

/// Who may do what on a node: the start of a key and its permission byte.
pub fn access_list(d: &[u8]) -> Vec<([u8; 6], u8)> {
    d.chunks_exact(7).filter(|e| e[..6] != [0; 6]).map(|e| (array(e), e[6])).collect()
}

pub fn owner_info(d: &[u8]) -> OwnerInfo {
    let t = text(until_nul(d));
    let mut parts = t.splitn(3, '\n').map(str::to_owned);
    let mut next = || parts.next().unwrap_or_default();
    OwnerInfo { firmware: next(), name: next(), owner: next() }
}

pub fn regions(d: &[u8]) -> Option<Vec<String>> {
    let s = String::from_utf8(d.get(4..)?.to_vec()).ok()?;
    Some(trim_control(&s).split(',').map(str::trim).filter(|r| !r.is_empty() && *r != "*").map(str::to_owned).collect())
}
