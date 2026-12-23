//! Compares this crate with the C# app, whose results are in golden.json (made by tools/golden).

use meshcore::*;
use serde_json::Value as Json;

fn golden() -> Json {
    serde_json::from_str(include_str!("golden.json")).unwrap()
}

/// One field of a result, written like the C# generator does.
trait Field {
    fn show(&self) -> String;
}
macro_rules! shown { ($($t:ty),+) => { $(impl Field for $t { fn show(&self) -> String { self.to_string() } })+ } }
shown!(u8, i8, u16, i16, u32, i32, i64, usize, &str, String);
impl Field for bool {
    fn show(&self) -> String {
        u8::from(*self).to_string()
    }
}
impl Field for f64 {
    fn show(&self) -> String {
        format!("{:.0}", (self * 1e6).round_ties_even()).replace("-0", "0").to_string()
    }
}
impl Field for Vec<u8> {
    fn show(&self) -> String {
        hex(self)
    }
}
impl<const N: usize> Field for [u8; N] {
    fn show(&self) -> String {
        hex(self)
    }
}
impl<T: Field> Field for Option<T> {
    fn show(&self) -> String {
        self.as_ref().map_or("-".into(), Field::show)
    }
}
macro_rules! j { ($($x:expr),+ $(,)?) => { [$(Field::show(&$x)),+].join("|") } }

fn t(s: &str) -> String {
    hex(s.as_bytes())
}
fn list<T>(items: &[T], sep: &str, f: impl Fn(&T) -> String) -> String {
    items.iter().map(f).collect::<Vec<_>>().join(sep)
}

fn contact(c: &Contact) -> String {
    let kind = c.type_raw;
    j!(c.key, kind, c.flags, c.path_len, c.path, t(&c.name), c.last_advert, c.lat, c.lon, c.last_modified)
}

fn status(s: &Status) -> String {
    let extra = match s.extra {
        StatusExtra::Repeater { rx_airtime, receive_errors } => j!("r", rx_airtime, receive_errors),
        StatusExtra::Room { posted, pushed } => j!("room", posted, pushed),
    };
    j!(
        s.battery_mv, s.tx_queue, s.noise_floor, s.last_rssi, s.received, s.sent, s.airtime, s.uptime, s.sent_flood, s.sent_direct,
        s.received_flood, s.received_direct, s.full_events, s.last_snr, s.direct_duplicates, s.flood_duplicates, extra
    )
}

fn readings(d: &[u8]) -> String {
    list(&lpp::decode(d), ";", |r| {
        let v = match r.value {
            lpp::Value::On(v) => j!("on", v),
            lpp::Value::Whole(v) => j!("whole", v),
            lpp::Value::Number(v) => j!("number", v),
            lpp::Value::Vector(x, y, z) => j!("vector", x, y, z),
            lpp::Value::Gps { lat, lon, altitude } => j!("gps", lat, lon, altitude),
            lpp::Value::Colour(r, g, b) => j!("colour", r, g, b),
            lpp::Value::Time(v) => j!("time", v),
        };
        j!(r.channel, r.sensor as u8, r.sensor.name(), r.sensor.unit(), v)
    })
}

fn canon(e: &Event) -> String {
    use Event::*;
    match e {
        Ok(v) => j!("ok", *v),
        Error(c) => j!("error", *c),
        SelfInfo(s) => j!(
            "self", s.advert_type, s.tx_power, s.max_tx_power, s.key, s.lat, s.lon, s.multi_acks, s.advert_location_policy,
            s.telemetry_environment, s.telemetry_location, s.telemetry_base, s.manual_add_contacts, s.frequency_mhz, s.bandwidth_khz,
            s.spreading_factor, s.coding_rate, t(&s.name)
        ),
        DeviceInfo(d) => j!(
            "device", d.protocol, d.max_contacts, d.max_channels, d.ble_pin, t(&d.build), t(&d.model), t(&d.version), d.client_repeat, d.path_hash_mode
        ),
        Battery(b) => j!("battery", b.millivolts, b.storage.map(|s| s.0), b.storage.map(|s| s.1)),
        Time(v) => j!("time", *v),
        CustomVars(v) => {
            let mut v = v.clone();
            v.sort();
            j!("vars", list(&v, ",", |(k, v)| t(k) + "=" + &t(v)))
        }
        Channel(c) => j!("channel", c.index, t(&c.name), c.secret),
        Stats(meshcore::Stats::Core { battery_mv, uptime, errors, queue }) => j!("core", *battery_mv, *uptime, *errors, *queue),
        Stats(meshcore::Stats::Radio { noise_floor, last_rssi, last_snr, tx_airtime, rx_airtime }) => {
            j!("radio", *noise_floor, *last_rssi, *last_snr, *tx_airtime, *rx_airtime)
        }
        Stats(meshcore::Stats::Packets { received, sent, flood_tx, direct_tx, flood_rx, direct_rx, receive_errors }) => {
            j!("packets", *received, *sent, *flood_tx, *direct_tx, *flood_rx, *direct_rx, *receive_errors)
        }
        AutoAdd { mask, max_hops } => j!("autoadd", *mask, *max_hops),
        DefaultFloodScope(None) => "scope|-".into(),
        DefaultFloodScope(Some((n, k))) => j!("scope", t(n), *k),
        CliReply(s) => j!("cli", t(s)),
        RepeatFrequencies(v) => j!("repeat", list(v, ",", |(a, b)| format!("{a}-{b}"))),
        ContactsStart(n) => j!("contacts", *n),
        Contact(c) => "contact|".to_string() + &contact(c),
        NewContact(c) => "new|".to_string() + &contact(c),
        ContactsEnd(v) => j!("end", v.unwrap_or(0)),
        ContactDeleted(k) => j!("deleted", *k),
        ContactsFull => "full".into(),
        ContactUri(u) => j!("uri", u.clone()),
        Sent(s) => j!("sent", s.flood, s.ack, s.timeout_ms),
        DirectMessage(m) => j!("dm", m.sender, m.path_len, m.text_type, m.timestamp, m.author, t(&m.text), m.snr),
        ChannelMessage(m) => j!("cm", m.channel, m.path_len, m.text_type, m.timestamp, t(&m.text), m.snr),
        ChannelData(m) => j!("cd", m.channel, m.path_len, m.kind, m.data, m.snr),
        NoMoreMessages => "nomore".into(),
        MessagesWaiting => "waiting".into(),
        Advert(k) => j!("advert", *k),
        PathUpdate(k) => j!("pathupdate", *k),
        Ack { code, trip_ms } => j!("ack", *code, *trip_ms),
        Trace(v) => {
            j!("trace", v.tag, v.auth, v.flags, v.path_len, list(&v.hops, ",", |(h, s)| h.as_deref().map_or("-".into(), hex) + "@" + &s.show()))
        }
        Path(p) => j!("path", p.node, p.out_len, p.out, p.in_len, p.inbound),
        LoginOk(l) => j!("login", l.permissions, l.is_admin, l.node, l.server_time, l.firmware_level),
        LoginFailed(n) => j!("loginfailed", *n),
        Status(s) => j!("status", s.node, status(s)),
        Telemetry { node, data } => j!("telemetry", *node, *data),
        Binary { tag, data } => j!("binary", *tag, *data),
        SignStart(n) => j!("signstart", *n),
        Signature(d) => j!("signature", *d),
        Disabled => "disabled".into(),
        Raw { snr, rssi, data } => j!("raw", *snr, *rssi, *data),
        HeardUnreadable(d) => j!("heardraw", *d),
        Heard(p) => j!(
            "heard", p.snr, p.rssi, p.raw, p.route as u8, p.payload_type as u8, p.version, p.type_bits, p.transport_code, p.path_len, p.path,
            p.payload, p.hash(), p.ends().map(|e| vec![e.0]), p.ends().map(|e| vec![e.1])
        ),
        Control { snr, rssi, path_len, kind, data } => j!("control", *snr, *rssi, *path_len, *kind, *data),
        Discovered(d) => j!("discovered", d.node_type, d.snr_in, d.snr, d.rssi, d.path_len, d.tag, d.key),
        AdvertPath { heard_at, path_len, path } => j!("advertpath", *heard_at, *path_len, *path),
        Tuning { rx_delay_base, airtime_factor } => j!("tuning", *rx_delay_base, *airtime_factor),
        PrivateKey(k) => j!("privatekey", *k),
        Unreadable { .. } => "unreadable".into(),
    }
}

/// Rows as strings, and a report of the first differences.
fn rows(g: &Json, name: &str) -> Vec<Vec<String>> {
    let row = |r: &Json| r.as_array().unwrap().iter().map(|s| s.as_str().unwrap().to_owned()).collect();
    g[name].as_array().unwrap().iter().map(row).collect()
}

#[derive(Default)]
struct Check {
    done: usize,
    wrong: Vec<String>,
}
impl Check {
    fn same(&mut self, what: &str, got: String, expected: &str) {
        self.done += 1;
        if got != expected {
            self.wrong.push(format!("{what}\n   got {got}\n  want {expected}"));
        }
    }
    fn end(self, least: usize) {
        assert!(self.done >= least, "only {} checked", self.done);
        assert!(self.wrong.is_empty(), "{} of {} differ:\n{}", self.wrong.len(), self.done, self.wrong[..self.wrong.len().min(12)].join("\n"));
    }
}

fn raw(s: &str) -> Vec<u8> {
    from_hex(s).unwrap()
}
fn string(s: &str) -> String {
    String::from_utf8(raw(s)).unwrap()
}

#[test]
fn frames() {
    let mut c = Check::default();
    for r in rows(&golden(), "frames") {
        c.same(&r[0], canon(&parse(&raw(&r[0]))), &r[1]);
    }
    c.end(4000);
}

#[test]
fn bodies() {
    let mut c = Check::default();
    for r in rows(&golden(), "bodies") {
        let d = raw(&r[1]);
        let got = match r[0].as_str() {
            "status" => parse::status(&d, false).map_or("-".into(), |s| status(&s)),
            "room" => parse::status(&d, true).map_or("-".into(), |s| status(&s)),
            "neighbours" => {
                let (total, n) = parse::neighbours(&d, 4);
                format!("{total};{}", list(&n, ";", |n| j!(n.key, n.seconds_ago, n.snr)))
            }
            "acl" => list(&parse::access_list(&d), ";", |(k, p)| j!(*k, *p)),
            "lpp" => readings(&d),
            "owner" => {
                let o = parse::owner_info(&d);
                j!(t(&o.firmware), t(&o.name), t(&o.owner))
            }
            "regions" => list(&parse::regions(&d).unwrap(), ",", |r| t(r)),
            other => panic!("{other}"),
        };
        c.same(&format!("{} {}", r[0], r[1]), got, &r[2]);
    }
    c.end(500);
}

#[test]
fn commands() {
    use meshcore::build::*;
    let g = golden();
    let k: Key = std::array::from_fn(|i| i as u8 + 1);
    let at = 1_798_000_000;
    let contact = Contact {
        key: k,
        type_raw: 2,
        flags: flags::FAVORITE | flags::TELEMETRY_BASE,
        path_len: 0x42,
        path: vec![1, 2, 3, 4],
        name: "Hilltop 📡 with a very long name indeed".into(),
        last_advert: at,
        lat: 45.123456789,
        lon: -200.5,
        last_modified: at,
    };
    let usa = region_key("usa").unwrap();
    let mut left = g["commands"].as_object().unwrap().clone();
    let mut c = Check::default();
    let mut same = |name: &str, got: Vec<u8>| c.same(name, hex(&got), left.remove(name).unwrap().as_str().unwrap());
    same("app_start", app_start("MC1W"));
    same("app_start_long", app_start("LongName"));
    same("device_query", device_query());
    same("battery", simple(Command::GetBattery));
    same("get_time", simple(Command::GetTime));
    same("set_time", set_time(at));
    same("set_name", set_name("Demo Radio"));
    same("set_name_long", set_name("A name with an emoji at the end👍🏽"));
    same("coordinates", set_coordinates(45.1234567, -120.7654321));
    same("coordinates_bad", set_coordinates(f64::NAN, 500.0));
    same("tx", set_tx_power(-5));
    same("radio", set_radio(910.525, 62.5, 7, 5, None));
    same("radio_repeat", set_radio(869.618, 41.67, 8, 8, Some(true)));
    same("radio_bad", set_radio(1.0, 9999.0, 12, 5, None));
    same("advert", send_advert(false));
    same("advert_flood", send_advert(true));
    same("reboot", reboot());
    same("reset", factory_reset());
    same("contacts", get_contacts(None));
    same("contacts_since", get_contacts(Some(at)));
    same("reset_path", for_node(Command::ResetPath, &k));
    same("remove", for_node(Command::RemoveContact, &k));
    same("share", for_node(Command::ShareContact, &k));
    same("export_self", export_contact(None));
    same("export", export_contact(Some(&k)));
    same("import", import_contact(&[9, 8, 7]));
    same("update", update_contact(&contact));
    same("get_message", simple(Command::GetMessage));
    same("dm", send_text(&k, TextType::Plain, 2, at, "Hello 👋"));
    same("command", send_text(&k, TextType::CliData, 0, at, "ver"));
    same("remote_command", send_text(&k, TextType::CliCommand, 0, at, "get name"));
    same("channel_text", send_channel_text(3, at, "Hi all"));
    same("channel_data", send_channel_data(1, 0x1234, &[1, 2, 3]).unwrap());
    same("login", login(&k, "password"));
    same("logout", for_node(Command::SendLogout, &k));
    same("status", for_node(Command::SendStatusRequest, &k));
    same("binary", binary_request(&k, BinaryRequest::Neighbours, &[0, 10]));
    same("anon", anon_request(&k, AnonRequest::Regions, 0x42, &[1, 2, 3, 4]));
    same("anon_odd", anon_request(&k, AnonRequest::Basic, 0xFF, &[1, 2, 3]));
    same("get_channel", get_channel(5));
    same("set_channel", set_channel(2, "#a-channel-with-a-name-over-the-limit", &PUBLIC_CHANNEL_SECRET));
    same("stats", get_stats(1));
    same("tuning", set_tuning(1500, 2000));
    same("other", set_other_params(true, 2, 1, 2, 1, Some(1)));
    same("other_short", set_other_params(false, 0, 2, 1, 0, None));
    same("auto_add", set_auto_add(0x1E, 3));
    same("telemetry_self", get_telemetry(None));
    same("telemetry", get_telemetry(Some(&k)));
    same("pin", set_device_pin(123_456));
    same("var", set_custom_var("gps", "1"));
    same("import_key", import_private_key(&k));
    same("hash_mode", set_path_hash_mode(9));
    same("cli", run_cli("get wifi.ssid"));
    same("discover_path", discover_path(&k));
    same("trace", send_trace(77, 88, 1, &[1, 2, 3, 4]));
    same("scope", set_flood_scope(&usa));
    same("unscoped", set_flood_unscoped());
    same("default_scope", set_default_flood_scope(Some(("usa", &usa))));
    same("default_scope_none", set_default_flood_scope(None));
    same("discover", discover_nodes(0x1C, false, 5, Some(6)));
    same("advert_path", advert_path(&k));
    same("by_key", for_node(Command::GetContactByKey, &k));
    c.end(60);
    assert!(left.is_empty(), "not checked: {:?}", left.keys());
    assert_eq!(send_channel_data(1, 1, &[0; MAX_CHANNEL_DATA + 1]), None);
}

#[test]
fn encryption() {
    let mut c = Check::default();
    for r in rows(&golden(), "crypto") {
        let key = |i: usize| -> [u8; 32] { raw(&r[i]).try_into().unwrap() };
        let secret = |i: usize| -> [u8; 16] { raw(&r[i]).try_into().unwrap() };
        let n = |i: usize| -> u32 { r[i].parse().unwrap() };
        match r[0].as_str() {
            "channel_text" => {
                let (s, text) = (secret(1), string(&r[4]));
                let sealed = crypto::channel::seal_text(n(2), n(3) as u8, &text, &s);
                c.same("channel text", hex(&sealed), &r[5]);
                c.same("channel hash", crypto::channel::hash(&s).to_string(), &r[6]);
                let open = crypto::channel::open_text(&sealed, &s).unwrap();
                c.same("opened", j!(open.timestamp, open.kind, t(&open.text)), &format!("{}|{}|{}", r[2], r[3], r[7]));
                assert_eq!(crypto::channel::open_text(&sealed, &[7; 16]), None);
            }
            "channel_data" => {
                let (s, d) = (secret(1), raw(&r[3]));
                let sealed = crypto::channel::seal_data(n(2) as u16, &d, &s);
                c.same("channel data", hex(&sealed), &r[4]);
                assert_eq!(crypto::channel::open_data(&sealed, &s), Some((n(2) as u16, d)));
            }
            "direct" => {
                let ((priv_a, pub_a), (priv_b, pub_b)) = (crypto::identity(&key(1)), crypto::identity(&key(2)));
                c.same("private key", hex(&priv_a), &r[3]);
                c.same("public key", hex(&pub_a), &r[4]);
                c.same("public key", hex(&pub_b), &r[5]);
                let shared = crypto::direct::shared_secret(&priv_a, &pub_b).unwrap();
                c.same("shared secret", hex(&shared), &r[6]);
                assert_eq!(crypto::direct::shared_secret(&priv_b, &pub_a), Some(shared));
                let sealed = crypto::direct::seal_text(pub_b[0], pub_a[0], n(7), n(10) as u8, &string(&r[8]), &shared);
                c.same("direct text", hex(&sealed), &r[9]);
                c.same("opened", t(&crypto::direct::open_text(&sealed, &shared).unwrap().text), &r[11]);
            }
            "ack" => c.same("ack", hex(&crypto::expected_ack(n(1), n(2) as u8, &string(&r[3]), &key(4))), &r[5]),
            "transport" => c.same("transport code", crypto::transport_code(&secret(1), n(2) as u8, &raw(&r[3])).to_string(), &r[4]),
            "region" => c.same("region", region_key(&string(&r[1])).show(), &r[2]),
            "secret" => c.same("secret", hex(&channel_secret(&string(&r[1]))), &r[2]),
            other => panic!("{other}"),
        }
    }
    c.end(400);
}

#[test]
fn text_is_cut_between_characters() {
    let mut c = Check::default();
    for r in rows(&golden(), "prefixes") {
        let s = string(&r[0]);
        c.same(&format!("{s} at {}", r[1]), t(utf8_prefix(&s, r[1].parse().unwrap())), &r[2]);
    }
    c.end(150);
}

/// Whatever arrives, reading it never panics.
#[test]
fn random_frames() {
    let mut x = 0x2545_F491_4F6C_DD1Du64;
    let mut next = || {
        x ^= x << 13;
        x ^= x >> 7;
        x ^= x << 17;
        x
    };
    for _ in 0..300_000 {
        let frame: Vec<u8> = (0..next() % 200).map(|_| next() as u8).collect();
        parse(&frame);
        lpp::decode(&frame);
        parse::neighbours(&frame, 4);
        parse::regions(&frame);
        parse::owner_info(&frame);
        parse::status(&frame, true);
    }
}
