//! What the radio tells about itself, its contacts and its messages.

use crate::bytes::hex;
use crate::codes::*;
use crate::path::{FLOOD, PathLen};
use sha2::{Digest, Sha256};

pub type Key = [u8; 32];

/// Contact flags, as bits.
pub mod flags {
    pub const FAVORITE: u8 = 0x01;
    pub const TELEMETRY_BASE: u8 = 0x02;
    pub const TELEMETRY_LOCATION: u8 = 0x04;
    pub const TELEMETRY_ENVIRONMENT: u8 = 0x08;
    /// May run commands on this radio (firmware 1.18).
    pub const REMOTE_CLI: u8 = 0x10;
}

#[derive(Debug, Clone, PartialEq)]
pub struct Contact {
    pub key: Key,
    /// The raw type byte is kept: a newer firmware may have more types than this app knows.
    pub type_raw: u8,
    pub flags: u8,
    pub path_len: u8,
    pub path: Vec<u8>,
    pub name: String,
    pub last_advert: u32,
    pub lat: f64,
    pub lon: f64,
    pub last_modified: u32,
}

impl Contact {
    pub fn kind(&self) -> ContactType {
        ContactType::from_byte(self.type_raw).unwrap_or(ContactType::Chat)
    }
    pub fn id(&self) -> String {
        hex(&self.key)
    }
    pub fn is_flood(&self) -> bool {
        self.path_len == FLOOD
    }
    pub fn hops(&self) -> Option<usize> {
        PathLen::decode(self.path_len).map(|p| p.hops)
    }
    pub fn has_location(&self) -> bool {
        self.lat != 0.0 || self.lon != 0.0
    }
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct SelfInfo {
    pub advert_type: u8,
    pub tx_power: i8,
    pub max_tx_power: i8,
    pub key: Key,
    pub lat: f64,
    pub lon: f64,
    pub multi_acks: u8,
    pub advert_location_policy: u8,
    pub telemetry_environment: u8,
    pub telemetry_location: u8,
    pub telemetry_base: u8,
    pub manual_add_contacts: bool,
    pub frequency_mhz: f64,
    pub bandwidth_khz: f64,
    pub spreading_factor: u8,
    pub coding_rate: u8,
    pub name: String,
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct DeviceInfo {
    /// The companion protocol version (14 = firmware 1.18).
    pub protocol: u8,
    pub max_contacts: usize,
    pub max_channels: usize,
    pub ble_pin: u32,
    pub build: String,
    pub model: String,
    pub version: String,
    pub client_repeat: bool,
    pub path_hash_mode: u8,
}

impl DeviceInfo {
    pub fn supports_channel_data(&self) -> bool {
        self.protocol >= 11
    }
    pub fn supports_unscoped_flood(&self) -> bool {
        self.protocol >= 12
    }
    pub fn supports_radio_cli(&self) -> bool {
        self.protocol >= 14
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Battery {
    pub millivolts: u16,
    /// Used and total storage in KB, when the radio tells.
    pub storage: Option<(u32, u32)>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Channel {
    pub index: u8,
    pub name: String,
    pub secret: [u8; 16],
}

impl Channel {
    pub fn is_configured(&self) -> bool {
        !self.name.is_empty() || self.secret != [0; 16]
    }
}

/// The key of the channel every radio starts with.
pub const PUBLIC_CHANNEL_SECRET: [u8; 16] =
    [0x8B, 0x33, 0x87, 0xE9, 0xC5, 0xCD, 0xEA, 0x6A, 0xC9, 0xE5, 0xED, 0xBA, 0xA1, 0x15, 0xCD, 0x72];

/// The key a name (`#test`) or passphrase stands for.
pub fn channel_secret(passphrase: &str) -> [u8; 16] {
    if passphrase.is_empty() { [0; 16] } else { crate::bytes::array(&Sha256::digest(passphrase.as_bytes())) }
}

/// The key of a region (`usa` and `#usa` are the same one).
pub fn region_key(name: &str) -> Option<[u8; 16]> {
    let t = name.trim();
    match t.chars().next()? {
        '$' => None,
        '#' => Some(channel_secret(t)),
        _ => Some(channel_secret(&format!("#{t}"))),
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Sent {
    pub flood: bool,
    /// The code of the acknowledgement to expect.
    pub ack: [u8; 4],
    pub timeout_ms: u32,
}

#[derive(Debug, Clone, PartialEq)]
pub struct DirectMessage {
    pub sender: [u8; 6],
    pub path_len: u8,
    pub text_type: u8,
    pub timestamp: u32,
    /// The start of the author's key, in room posts.
    pub author: Option<[u8; 4]>,
    pub text: String,
    pub snr: Option<f64>,
}

#[derive(Debug, Clone, PartialEq)]
pub struct ChannelMessage {
    pub channel: u8,
    pub path_len: u8,
    pub text_type: u8,
    pub timestamp: u32,
    pub text: String,
    pub snr: Option<f64>,
}

/// Channel data that isn't text: pictures and tunes.
#[derive(Debug, Clone, PartialEq)]
pub struct ChannelData {
    pub channel: u8,
    pub path_len: u8,
    pub kind: u16,
    pub data: Vec<u8>,
    pub snr: f64,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Login {
    /// 2 admin, 1 may post, 0 read only.
    pub permissions: u8,
    pub is_admin: bool,
    pub node: Vec<u8>,
    pub server_time: Option<u32>,
    pub firmware_level: Option<u8>,
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct Status {
    pub node: Vec<u8>,
    pub battery_mv: u16,
    pub tx_queue: u16,
    pub noise_floor: i16,
    pub last_rssi: i16,
    pub received: u32,
    pub sent: u32,
    pub airtime: u32,
    pub uptime: u32,
    pub sent_flood: u32,
    pub sent_direct: u32,
    pub received_flood: u32,
    pub received_direct: u32,
    pub full_events: u16,
    pub last_snr: f64,
    pub direct_duplicates: u16,
    pub flood_duplicates: u16,
    pub extra: StatusExtra,
}

#[derive(Debug, Clone, PartialEq)]
pub enum StatusExtra {
    Repeater { rx_airtime: u32, receive_errors: u32 },
    Room { posted: Option<u16>, pushed: Option<u16> },
}

impl Default for StatusExtra {
    fn default() -> Self {
        Self::Repeater { rx_airtime: 0, receive_errors: 0 }
    }
}

#[derive(Debug, Clone, PartialEq)]
pub enum Stats {
    Core { battery_mv: u16, uptime: u32, errors: u16, queue: u8 },
    Radio { noise_floor: i16, last_rssi: i8, last_snr: f64, tx_airtime: u32, rx_airtime: u32 },
    Packets { received: u32, sent: u32, flood_tx: u32, direct_tx: u32, flood_rx: u32, direct_rx: u32, receive_errors: u32 },
}

#[derive(Debug, Clone, PartialEq)]
pub struct Trace {
    pub tag: u32,
    pub auth: u32,
    pub flags: u8,
    pub path_len: u8,
    /// Each hop (no hash: this radio) with the signal it was heard at.
    pub hops: Vec<(Option<Vec<u8>>, f64)>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct DiscoveredPath {
    pub node: [u8; 6],
    pub out_len: u8,
    pub out: Vec<u8>,
    pub in_len: u8,
    pub inbound: Vec<u8>,
}

#[derive(Debug, Clone, PartialEq)]
pub struct Discovered {
    pub node_type: u8,
    pub snr_in: f64,
    pub snr: f64,
    pub rssi: i8,
    pub path_len: u8,
    pub tag: [u8; 4],
    pub key: Vec<u8>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct OwnerInfo {
    pub firmware: String,
    pub name: String,
    pub owner: String,
}

#[derive(Debug, Clone, PartialEq)]
pub struct Neighbour {
    pub key: Vec<u8>,
    pub seconds_ago: i32,
    pub snr: f64,
}
