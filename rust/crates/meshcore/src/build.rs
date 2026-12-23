//! Command frames for the radio.

use crate::bytes::{Writer, slice, utf8_prefix};
use crate::codes::*;
use crate::model::{Contact, Key};
use crate::path::{FLOOD, PathLen};

/// No frame may be longer.
pub const MAX_FRAME: usize = 176;
/// The most channel data every client can read.
pub const MAX_CHANNEL_DATA: usize = 163;
pub const MAX_CHANNEL_NAME: usize = 31;

fn cmd(c: Command) -> Writer {
    Writer::new(&[c as u8])
}

fn scaled_degrees(v: f64, max: f64) -> i32 {
    if v.is_finite() { (v.clamp(-max, max) * 1e6) as i32 } else { 0 }
}

fn scaled_radio(v: f64, min: u32, max: u32) -> u32 {
    if v.is_finite() { (v * 1000.0).round().clamp(min.into(), max.into()) as u32 } else { min }
}

pub fn app_start(client: &str) -> Vec<u8> {
    cmd(Command::AppStart).u8(3).raw(&[0x20; 6]).text(&client.chars().take(5).collect::<String>()).done()
}
pub fn device_query() -> Vec<u8> {
    cmd(Command::DeviceQuery).u8(3).done()
}
/// A command without anything else.
pub fn simple(c: Command) -> Vec<u8> {
    vec![c as u8]
}
pub fn set_time(epoch: u32) -> Vec<u8> {
    cmd(Command::SetTime).u32(epoch).done()
}
pub fn set_name(name: &str) -> Vec<u8> {
    cmd(Command::SetName).text(utf8_prefix(name, 31)).done()
}
pub fn set_coordinates(lat: f64, lon: f64) -> Vec<u8> {
    cmd(Command::SetCoordinates).i32(scaled_degrees(lat, 90.0)).i32(scaled_degrees(lon, 180.0)).u32(0).done()
}
pub fn set_tx_power(dbm: i8) -> Vec<u8> {
    cmd(Command::SetTxPower).i8(dbm).done()
}
pub fn set_radio(mhz: f64, khz: f64, sf: u8, cr: u8, client_repeat: Option<bool>) -> Vec<u8> {
    let w = cmd(Command::SetRadio).u32(scaled_radio(mhz, 150_000, 2_500_000)).u32(scaled_radio(khz, 7000, 500_000)).u8(sf).u8(cr);
    match client_repeat {
        Some(r) => w.u8(r.into()),
        None => w,
    }
    .done()
}
pub fn send_advert(flood: bool) -> Vec<u8> {
    let w = cmd(Command::SendAdvertisement);
    if flood { w.u8(1) } else { w }.done()
}
pub fn reboot() -> Vec<u8> {
    cmd(Command::Reboot).text("reboot").done()
}
pub fn factory_reset() -> Vec<u8> {
    cmd(Command::FactoryReset).text("reset").done()
}

// Contacts

/// All contacts, or the ones changed after `since`.
pub fn get_contacts(since: Option<u32>) -> Vec<u8> {
    let w = cmd(Command::GetContacts);
    match since {
        Some(s) => w.u32(s),
        None => w,
    }
    .done()
}
/// A command about one node.
pub fn for_node(c: Command, key: &Key) -> Vec<u8> {
    cmd(c).raw(key).done()
}
pub fn export_contact(key: Option<&Key>) -> Vec<u8> {
    cmd(Command::ExportContact).raw(key.map_or(&[], |k| k.as_slice())).done()
}
pub fn import_contact(card: &[u8]) -> Vec<u8> {
    cmd(Command::ImportContact).raw(card).done()
}
/// Adds or changes a contact. The time of the change is left to the radio's clock.
pub fn update_contact(c: &Contact) -> Vec<u8> {
    cmd(Command::UpdateContact)
        .raw(&c.key)
        .u8(c.type_raw)
        .u8(c.flags)
        .u8(c.path_len)
        .padded(&c.path, 64)
        .padded(utf8_prefix(&c.name, 32).as_bytes(), 32)
        .u32(c.last_advert)
        .i32(scaled_degrees(c.lat, 90.0))
        .i32(scaled_degrees(c.lon, 180.0))
        .done()
}

// Messages

/// A direct message, or a command for a node (see [`TextType`]).
pub fn send_text(to: &[u8], kind: TextType, attempt: u8, epoch: u32, text: &str) -> Vec<u8> {
    cmd(Command::SendMessage).u8(kind as u8).u8(attempt).u32(epoch).raw(slice(to, 0, 6)).text(text).done()
}
pub fn send_channel_text(channel: u8, epoch: u32, text: &str) -> Vec<u8> {
    cmd(Command::SendChannelMessage).u8(0).u8(channel).u32(epoch).text(text).done()
}
/// Channel data, flooded. `None` when it doesn't fit.
pub fn send_channel_data(channel: u8, kind: u16, data: &[u8]) -> Option<Vec<u8>> {
    (data.len() <= MAX_CHANNEL_DATA).then(|| cmd(Command::SendChannelData).u8(channel).u8(FLOOD).u16(kind).raw(data).done())
}
pub fn login(node: &Key, password: &str) -> Vec<u8> {
    cmd(Command::SendLogin).raw(node).text(password).done()
}
pub fn binary_request(node: &Key, kind: BinaryRequest, payload: &[u8]) -> Vec<u8> {
    cmd(Command::BinaryRequest).raw(node).u8(kind as u8).raw(payload).done()
}
/// A request to a node this radio isn't signed in to. The way back is the path in reverse, hop by hop.
pub fn anon_request(node: &Key, kind: AnonRequest, path_len: u8, path: &[u8]) -> Vec<u8> {
    let size = PathLen::decode(path_len).filter(|p| p.bytes() == path.len()).map_or(1, |p| p.hash_size);
    let back: Vec<u8> = path.rchunks(size).flatten().copied().collect();
    cmd(Command::SendAnonReq).raw(node).u8(kind as u8).u8(path_len).raw(&back).done()
}

// Channels

pub fn get_channel(index: u8) -> Vec<u8> {
    cmd(Command::GetChannel).u8(index).done()
}
pub fn set_channel(index: u8, name: &str, secret: &[u8; 16]) -> Vec<u8> {
    cmd(Command::SetChannel).u8(index).padded(utf8_prefix(name, MAX_CHANNEL_NAME).as_bytes(), 32).raw(secret).done()
}

// Settings

pub fn get_stats(kind: u8) -> Vec<u8> {
    cmd(Command::GetStats).u8(kind).done()
}
pub fn set_tuning(rx_delay: u32, airtime_factor: u32) -> Vec<u8> {
    cmd(Command::SetTuning).u32(rx_delay).u32(airtime_factor).u16(0).done()
}
/// Telemetry modes are 0 (nobody), 1 (allowed contacts) and 2 (everyone).
pub fn set_other_params(manual_add: bool, environment: u8, location: u8, base: u8, advert_location: u8, multi_acks: Option<u8>) -> Vec<u8> {
    let telemetry = (environment & 3) << 4 | (location & 3) << 2 | base & 3;
    let w = cmd(Command::SetOtherParams).u8(manual_add.into()).u8(telemetry).u8(advert_location);
    match multi_acks {
        Some(m) => w.u8(m),
        None => w,
    }
    .done()
}
pub fn set_auto_add(mask: u8, max_hops: u8) -> Vec<u8> {
    cmd(Command::SetAutoAddConfig).u8(mask).u8(max_hops).done()
}
/// This radio's telemetry, or another node's.
pub fn get_telemetry(node: Option<&Key>) -> Vec<u8> {
    cmd(Command::GetSelfTelemetry).raw(&[0; 3]).raw(node.map_or(&[], |k| k.as_slice())).done()
}
pub fn set_device_pin(pin: u32) -> Vec<u8> {
    cmd(Command::SetDevicePin).u32(pin).done()
}
pub fn set_custom_var(key: &str, value: &str) -> Vec<u8> {
    cmd(Command::SetCustomVar).text(key).text(":").text(value).done()
}
pub fn import_private_key(key: &[u8]) -> Vec<u8> {
    cmd(Command::ImportPrivateKey).raw(key).done()
}
pub fn set_path_hash_mode(mode: u8) -> Vec<u8> {
    cmd(Command::SetPathHashMode).u8(0).u8(mode.min(2)).done()
}
/// Runs a command line on this radio (firmware 1.18).
pub fn run_cli(line: &str) -> Vec<u8> {
    cmd(Command::RunCliCommand).text(line).done()
}

// Paths, regions, discovery

pub fn discover_path(node: &Key) -> Vec<u8> {
    cmd(Command::PathDiscovery).u8(0).raw(node).done()
}
pub fn send_trace(tag: u32, auth: u32, flags: u8, path: &[u8]) -> Vec<u8> {
    cmd(Command::SendTrace).u32(tag).u32(auth).u8(flags).raw(path).done()
}
/// The region of the next messages; all zeros is the radio's own default.
pub fn set_flood_scope(key: &[u8; 16]) -> Vec<u8> {
    cmd(Command::SetFloodScope).u8(0).raw(key).done()
}
/// The next messages go out without a region (firmware 1.16).
pub fn set_flood_unscoped() -> Vec<u8> {
    cmd(Command::SetFloodScope).u8(1).done()
}
pub fn set_default_flood_scope(scope: Option<(&str, &[u8; 16])>) -> Vec<u8> {
    let w = cmd(Command::SetDefaultFloodScope);
    match scope.filter(|(n, _)| !n.is_empty()) {
        Some((name, key)) => w.padded(utf8_prefix(name, 30).as_bytes(), 31).raw(key),
        None => w,
    }
    .done()
}
/// Asks the nodes in direct range who they are. `filter` has a bit for each [`ContactType`].
pub fn discover_nodes(filter: u8, prefix_only: bool, tag: u32, since: Option<u32>) -> Vec<u8> {
    let w = cmd(Command::SendControlData).u8(0x80 | u8::from(prefix_only)).u8(filter).u32(tag);
    match since {
        Some(s) => w.u32(s),
        None => w,
    }
    .done()
}
pub fn advert_path(node: &Key) -> Vec<u8> {
    cmd(Command::GetAdvertPath).u8(0).raw(node).done()
}
