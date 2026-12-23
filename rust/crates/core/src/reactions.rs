//! Reactions travel as text messages: an emoji and a short hash of the message it's for.
//!
//! MeshCore One writes `@[sender]👍\n<hash>` on channels and `👍\n<hash>` in direct messages; MeshCore Open has its own two
//! formats, which this app reads.

use meshcore::bytes::Writer;
use sha2::{Digest, Sha256};
use unicode_segmentation::UnicodeSegmentation;

const ALPHABET: &[u8; 32] = b"0123456789abcdefghjkmnpqrstvwxyz";

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Reaction {
    /// `to` is whose message it's for (on channels).
    One { emoji: String, to: Option<String>, hash: String },
    Open { emoji: String, hash: String },
    OpenV1 { emoji: String, timestamp: u32, sender: u32, text: u32 },
}

impl Reaction {
    pub fn emoji(&self) -> &str {
        match self {
            Self::One { emoji, .. } | Self::Open { emoji, .. } | Self::OpenV1 { emoji, .. } => emoji,
        }
    }

    /// The reaction a message text stands for, if it is one.
    pub fn parse(text: &str, direct: bool) -> Option<Self> {
        open(text).or_else(|| open_v1(text)).or_else(|| one(text, direct))
    }

    /// Whether it's for this message. `sender` is who wrote it (`None` in direct messages).
    pub fn is_for(&self, sender: Option<&str>, timestamp: u32, text: &str) -> bool {
        match self {
            Self::One { to, hash, .. } => to.as_deref() == sender && *hash == message_hash(text, timestamp),
            Self::Open { hash, .. } => *hash == open_hash(timestamp, sender, text),
            Self::OpenV1 { timestamp: t, sender: s, text: x, .. } => {
                t.abs_diff(timestamp) <= 300 && dart_hash(text.encode_utf16()) == *x && sender.is_none_or(|n| dart_hash(n.encode_utf16()) == *s)
            }
        }
    }
}

pub fn write(emoji: &str, to: Option<&str>, timestamp: u32, text: &str) -> String {
    let hash = message_hash(text, timestamp);
    match to {
        Some(name) => format!("@[{name}]{emoji}\n{hash}"),
        None => format!("{emoji}\n{hash}"),
    }
}

/// Eight letters and digits from the text and the time it was sent.
pub fn message_hash(text: &str, timestamp: u32) -> String {
    let h = Sha256::digest(Writer::default().text(text).u32(timestamp).done());
    let bits = h[..5].iter().fold(0u64, |v, b| v << 8 | u64::from(*b));
    (0..8).rev().map(|i| char::from(ALPHABET[(bits >> (i * 5) & 31) as usize])).collect()
}

/// The hash as this app writes it, from any spelling people may use (O for 0, I and L for 1).
fn normal_hash(s: &str) -> Option<String> {
    let letter = |c: char| match c.to_ascii_lowercase() {
        'o' => Some('0'),
        'i' | 'l' => Some('1'),
        c => ALPHABET.contains(&u8::try_from(c).ok()?).then_some(c),
    };
    (s.len() == 8).then(|| s.chars().map(letter).collect())?
}

fn one(text: &str, direct: bool) -> Option<Reaction> {
    let (body, hash) = text.rsplit_once('\n')?;
    let hash = normal_hash(hash)?;
    let (emoji, to) = match (direct, body.split_once("@[")) {
        (true, None) => (body, None),
        (false, Some(("", after))) => after.split_once(']').map(|(name, emoji)| (emoji, Some(name)))?,
        (false, Some((emoji, after))) => (emoji, Some(after.strip_suffix(']')?)),
        _ => return None,
    };
    let ok = is_emoji(emoji) && to != Some("");
    ok.then(|| Reaction::One { emoji: emoji.into(), to: to.map(str::to_owned), hash })
}

/// Exactly one emoji.
pub fn is_emoji(s: &str) -> bool {
    let Some(first) = s.chars().next().map(|c| c as u32) else { return false };
    let always = matches!(first, 0x2390..=0x23FF | 0x24C2 | 0x25AA..=0x25FE | 0x2600..=0x27BF | 0x2934 | 0x2935 | 0x2B05..=0x2B55
        | 0x3030 | 0x303D | 0x3297 | 0x3299 | 0x1F000..=0x1FAFF);
    // Digits and signs are emoji only with something after them, like in 1️⃣.
    let with_more = matches!(first, 0x23 | 0x2A | 0x30..=0x39 | 0xA9 | 0xAE | 0x203C | 0x2049 | 0x2122 | 0x2139 | 0x2194..=0x2199
        | 0x21A9 | 0x21AA | 0x231A | 0x231B | 0x2328);
    s.graphemes(true).count() == 1 && (always || with_more && s.chars().count() > 1)
}

// MeshCore Open

fn lower_hex(s: &str) -> bool {
    s.bytes().all(|b| matches!(b, b'0'..=b'9' | b'a'..=b'f'))
}

/// `r:1a2b:05`
fn open(text: &str) -> Option<Reaction> {
    let (hash, index) = text.strip_prefix("r:")?.split_once(':')?;
    if hash.len() != 4 || index.len() != 2 || !lower_hex(hash) || !lower_hex(index) {
        return None;
    }
    let emoji = OPEN_EMOJI.get(usize::from_str_radix(index, 16).ok()?)?;
    Some(Reaction::Open { emoji: (*emoji).into(), hash: hash.into() })
}

/// `r:<milliseconds>_<sender hash>_<text hash>:👍`
fn open_v1(text: &str) -> Option<Reaction> {
    let (id, emoji) = text.strip_prefix("r:")?.rsplit_once(':')?;
    let mut p = id.split('_');
    let (ms, sender, hash) = (p.next()?.parse::<u64>().ok()?, p.next()?.parse().ok()?, p.next()?.parse().ok()?);
    if emoji.is_empty() || p.next().is_some() {
        return None;
    }
    Some(Reaction::OpenV1 { emoji: emoji.into(), timestamp: u32::try_from(ms / 1000).ok()?, sender, text: hash })
}

/// Dart's `String.hashCode`.
fn dart_hash(units: impl Iterator<Item = u16>) -> u32 {
    let mut h = units.fold(0u32, |mut h, u| {
        h = h.wrapping_add(u.into());
        h = h.wrapping_add(h << 10);
        h ^ h >> 6
    });
    h = h.wrapping_add(h << 3);
    h ^= h >> 11;
    h = h.wrapping_add(h << 15);
    (h & ((1 << 30) - 1)).max(1)
}

fn open_hash(timestamp: u32, sender: Option<&str>, text: &str) -> String {
    let units = timestamp.to_string().encode_utf16().chain(sender.unwrap_or_default().encode_utf16()).chain(text.encode_utf16().take(5)).collect::<Vec<_>>();
    format!("{:04x}", dart_hash(units.into_iter()) & 0xFFFF)
}

#[rustfmt::skip]
const OPEN_EMOJI: &[&str] = &[
    "👍", "❤️", "😂", "🎉", "👏", "🔥",
    "😀", "😃", "😄", "😁", "😅", "😂", "🤣", "😊",
    "😇", "🙂", "🙃", "😉", "😌", "😍", "🥰", "😘",
    "😗", "😙", "😚", "😋", "😛", "😝", "😜", "🤪",
    "🤨", "🧐", "🤓", "😎", "🥸", "🤩", "🥳", "😏",
    "😒", "😞", "😔", "😟", "😕", "🙁", "😣", "😖",
    "😫", "😩", "🥺", "😢", "😭", "😤", "😠", "😡",
    "🤬", "🤯", "😳", "🥵", "🥶", "😱", "😨", "😰",
    "😥", "😓", "🤗", "🤔", "🤭", "🤫", "🤥", "😶",
    "👍", "👎", "👊", "✊", "🤛", "🤜", "🤞", "✌️",
    "🤟", "🤘", "👌", "🤌", "🤏", "👈", "👉", "👆",
    "👇", "☝️", "👋", "🤚", "🖐️", "✋", "🖖", "👏",
    "🙌", "👐", "🤲", "🤝", "🙏", "✍️", "💅", "🤳",
    "💪",
    "❤️", "🧡", "💛", "💚", "💙", "💜", "🖤", "🤍",
    "🤎", "💔", "❤️‍🔥", "❤️‍🩹", "💕", "💞", "💓", "💗",
    "💖", "💘", "💝", "💟", "💌", "💢", "💥", "💫",
    "💦", "💨", "🕳️", "💬", "👁️‍🗨️", "🗨️", "🗯️", "💭",
    "🎉", "🎊", "🎈", "🎁", "🎀", "🪅", "🪆", "🏆",
    "🥇", "🥈", "🥉", "⚽", "⚾", "🥎", "🏀", "🏐",
    "🏈", "🏉", "🎾", "🥏", "🎳", "🏏", "🏑", "🏒",
    "🥍", "🏓", "🏸", "🥊", "🥋", "🥅", "⛳", "🔥",
    "⭐", "🌟", "✨", "⚡", "💡", "🔦", "🏮", "🪔",
    "📱", "💻", "⌚", "📷", "📺", "📻", "🎵", "🎶",
    "🚀",
];

#[cfg(test)]
mod tests {
    use super::*;

    /// Made by the C# app's code.
    #[test]
    fn matches_the_csharp_app() {
        let rows: Vec<Vec<String>> = serde_json::from_str(include_str!("../tests/reactions.json")).unwrap();
        assert!(rows.len() > 60);
        for r in rows {
            let ts = r[1].parse().unwrap();
            match r[0].as_str() {
                "hash" => assert_eq!(message_hash(&r[2], ts), r[3]),
                "open" => assert_eq!(open_hash(ts, (!r[2].is_empty()).then_some(r[2].as_str()), &r[3]), r[4]),
                "dart" => assert_eq!(dart_hash(r[2].encode_utf16()).to_string(), r[3]),
                "emoji" => assert_eq!(is_emoji(&r[2]).to_string(), r[3], "{}", r[2]),
                "parse" => {
                    let got = Reaction::parse(&r[2], r[1] == "1").map_or("-".into(), |p| match p {
                        Reaction::One { emoji, to, hash } => format!("one {emoji} {} {hash}", to.unwrap_or("-".into())),
                        Reaction::Open { emoji, hash } => format!("open {emoji} {hash}"),
                        Reaction::OpenV1 { emoji, timestamp, sender, text } => format!("v1 {emoji} {timestamp} {sender} {text}"),
                    });
                    assert_eq!(got, r[3], "{:?}", r[2]);
                }
                other => panic!("{other}"),
            }
        }
    }

    #[test]
    fn finds_its_message() {
        let r = |t: &str, d| Reaction::parse(t, d).unwrap();
        assert!(r(&write("👍", Some("Bob"), 5, "hi"), false).is_for(Some("Bob"), 5, "hi"));
        assert!(!r(&write("👍", Some("Bob"), 5, "hi"), false).is_for(Some("Al"), 5, "hi"));
        assert!(r(&write("❤️", None, 5, "hi"), true).is_for(None, 5, "hi"));
        assert!(!r(&write("❤️", None, 5, "hi"), true).is_for(None, 6, "hi"));
        assert!(r(&format!("r:{}:00", open_hash(9, None, "hello there")), true).is_for(None, 9, "hello world"));
        let v1 = format!("r:9000_{}_{}:🔥", dart_hash("Bob".encode_utf16()), dart_hash("hey".encode_utf16()));
        assert!(r(&v1, false).is_for(Some("Bob"), 100, "hey") && !r(&v1, false).is_for(Some("Bob"), 999, "hey"));
    }
}
