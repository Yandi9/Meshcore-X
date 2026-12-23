//! What message texts mean: sender names, mentions, shared contacts, links to channels and contacts.

use meshcore::bytes::array;
use meshcore::*;
use sha2::{Digest, Sha256};

/// Channel messages start with their sender: `Name: text`.
pub fn split_sender(text: &str) -> (Option<&str>, &str) {
    match text.split_once(':') {
        Some((name, rest)) if !name.is_empty() => (Some(name.trim()), rest.trim()),
        _ => (None, text),
    }
}

/// The names in `@[Name]` mentions.
pub fn mentions(text: &str) -> impl Iterator<Item = &str> {
    text.split("@[").skip(1).filter_map(|p| p.split_once(']')).map(|(name, _)| name).filter(|n| !n.is_empty())
}

pub fn mentions_name(text: &str, name: &str) -> bool {
    !name.is_empty() && mentions(text).any(|m| m.to_lowercase() == name.to_lowercase())
}

/// The text as people read it: `@Name` for mentions, the name for a shared contact.
pub fn readable(text: &str) -> String {
    let mut out = String::with_capacity(text.len());
    let mut rest = text;
    while let Some(at) = rest.find(['@', '<']) {
        out.push_str(&rest[..at]);
        rest = &rest[at..];
        let (shown, len) = if let Some((name, _)) = rest.strip_prefix("@[").and_then(|r| r.split_once(']')).filter(|(n, _)| !n.is_empty()) {
            (format!("@{name}"), name.len() + 3)
        } else if let Some((contact, len)) = shared_contact(rest) {
            (contact.name, len)
        } else {
            (rest[..1].into(), 1)
        };
        out.push_str(&shown);
        rest = &rest[len..];
    }
    out + rest
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Shared {
    pub name: String,
    pub key: Key,
    pub kind: ContactType,
}

/// A contact shared in a text (`<key:type:name>`) and how long that is.
fn shared_contact(text: &str) -> Option<(Shared, usize)> {
    let inner = text.strip_prefix('<')?;
    let inner = &inner[..inner.find('>')?];
    let mut p = inner.splitn(3, ':');
    let (key, kind, name) = (p.next()?, p.next()?, p.next()?);
    let key = from_hex(key).filter(|k| k.len() == 32)?;
    let kind = ContactType::from_byte(kind.parse().ok()?)?;
    (!name.is_empty()).then(|| (Shared { name: name.into(), key: array(&key), kind }, inner.len() + 2))
}

/// What an answer starts with: the name and the beginning of the text.
pub fn reply_prefix(name: &str, text: &str) -> String {
    use unicode_segmentation::UnicodeSegmentation;
    let text = text.strip_prefix("@[").and_then(|r| r.split_once(']')).map_or(text, |(_, t)| t.trim_start());
    let mut start = text.graphemes(true);
    let preview: String = start.by_ref().take(10).collect();
    format!("@[{name}]\n>{preview}{}\n", if start.next().is_some() { ".." } else { "" })
}

/// The same message has the same key, however often it arrives.
pub fn dedup_key(chat: &str, sender: Option<&str>, timestamp: u32, text: &str) -> String {
    let hash = hex(&Sha256::digest(text.as_bytes())[..4]);
    format!("{chat}-{timestamp}-{}-{hash}", sender.unwrap_or_default())
}

/// `#name` in lower case, when it's a name channels can have.
pub fn hashtag(input: &str) -> Option<String> {
    let name = input.trim().trim_start_matches('#').to_ascii_lowercase();
    let ok = name.chars().all(|c| c.is_ascii_alphanumeric() || c == '-') && !name.starts_with('-') && !name.is_empty();
    (ok && name.len() < 31).then(|| format!("#{name}"))
}

/// The parts of a `meshcore://…` link.
fn link<'a>(url: &'a str, what: &str) -> Option<Vec<(String, String)>> {
    let url = url.trim();
    let rest = url.get(..11).filter(|p| p.eq_ignore_ascii_case("meshcore://")).map(|_| &url[11..])?;
    let (path, query) = rest.split_once('?')?;
    if !path.trim_end_matches('/').eq_ignore_ascii_case(what) {
        return None;
    }
    let decode = |s: &'a str| {
        let s = s.replace('+', " ").into_bytes();
        let mut out = vec![];
        let mut i = 0;
        while i < s.len() {
            match (s[i], s.get(i + 1..i + 3).and_then(|h| from_hex(std::str::from_utf8(h).ok()?))) {
                (b'%', Some(b)) => {
                    out.push(b[0]);
                    i += 3;
                }
                (b, _) => {
                    out.push(b);
                    i += 1;
                }
            }
        }
        String::from_utf8_lossy(&out).into_owned()
    };
    Some(query.split('&').filter_map(|p| p.split_once('=')).map(|(k, v)| (decode(k), decode(v))).collect())
}

fn value<'a>(q: &'a [(String, String)], key: &str) -> Option<&'a str> {
    q.iter().find(|(k, _)| k == key).map(|(_, v)| v.as_str()).filter(|v| !v.is_empty())
}

pub fn channel_link(url: &str) -> Option<(String, [u8; 16])> {
    let q = link(url, "channel/add")?;
    let name = value(&q, "name")?.to_owned();
    match value(&q, "secret") {
        Some(s) => from_hex(s).filter(|s| s.len() == 16).map(|s| (name, array(&s))),
        None => hashtag(name.strip_prefix('#')?).map(|n| (n.clone(), channel_secret(&n))),
    }
}

pub fn contact_link(url: &str) -> Option<Shared> {
    if let Some((c, _)) = shared_contact(url.trim()) {
        return Some(c);
    }
    let q = link(url, "contact/add")?;
    let key = from_hex(value(&q, "public_key")?).filter(|k| k.len() == 32)?;
    let kind = value(&q, "type").and_then(|t| ContactType::from_byte(t.parse().ok()?)).unwrap_or(ContactType::Chat);
    Some(Shared { name: value(&q, "name")?.into(), key: array(&key), kind })
}

fn encode(s: &str) -> String {
    s.bytes().fold(String::new(), |out, b| match b {
        b'a'..=b'z' | b'A'..=b'Z' | b'0'..=b'9' | b'-' | b'_' | b'.' | b'~' => out + &char::from(b).to_string(),
        _ => out + &format!("%{b:02X}"),
    })
}

pub fn share_channel(name: &str, secret: &[u8; 16]) -> String {
    format!("meshcore://channel/add?name={}&secret={}", encode(name), hex(secret).to_uppercase())
}

pub fn share_contact(name: &str, key: &Key, kind: ContactType) -> String {
    format!("meshcore://contact/add?name={}&public_key={}&type={}", encode(name), hex(key).to_uppercase(), kind as u8)
}

/// Who sent a picture or tune (the start of a channel data packet).
pub fn data_sender(data: &[u8]) -> Option<String> {
    let len = usize::from(*data.first().filter(|l| **l < 0x80)?);
    String::from_utf8(data.get(1..1 + len)?.to_vec()).ok().filter(|n| !n.is_empty())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn senders_and_mentions() {
        assert_eq!(split_sender("Alice: hi: there"), (Some("Alice"), "hi: there"));
        assert_eq!((split_sender("no sender"), split_sender(": x")), ((None, "no sender"), (None, ": x")));
        assert!(mentions_name("hey @[demo radio], hi", "Demo Radio"));
        assert!(!mentions_name("hey @demo", "demo") && !mentions_name("@[]", ""));
        assert_eq!(readable("@[Bob] mail a@b.c < @[Al"), "@Bob mail a@b.c < @[Al");
        let key = "ab".repeat(32);
        assert_eq!(readable(&format!("add <{key}:2:Hill top> now")), "add Hill top now");
        assert_eq!(reply_prefix("Bob", "@[Al] a long message"), "@[Bob]\n>a long mes..\n");
        assert_eq!(reply_prefix("Bob", "short"), "@[Bob]\n>short\n");
    }

    #[test]
    fn links() {
        let (name, secret) = channel_link("MeshCore://channel/add?name=My+chat%20%26%20co&secret=000102030405060708090A0B0C0D0E0F").unwrap();
        assert_eq!((name.as_str(), secret[15]), ("My chat & co", 15));
        assert_eq!(channel_link(&share_channel(&name, &secret)), Some((name, secret)));
        assert_eq!(channel_link("meshcore://channel/add?name=%23Test").unwrap(), ("#test".into(), channel_secret("#test")));
        assert_eq!(channel_link("meshcore://channel/add?name=Test"), None);
        assert_eq!(channel_link("https://example.com/channel/add?name=%23a"), None);
        let c = contact_link(&share_contact("Zoë", &[7; 32], ContactType::Repeater)).unwrap();
        assert_eq!((c.name.as_str(), c.key, c.kind), ("Zoë", [7; 32], ContactType::Repeater));
        assert_eq!(contact_link("meshcore://contact/add?name=x&public_key=00"), None);
        assert_eq!((hashtag(" ##Test-1 "), hashtag("a b"), hashtag("-a"), hashtag("")), (Some("#test-1".into()), None, None, None));
    }

    #[test]
    fn who_sent_a_picture() {
        assert_eq!(data_sender(&[3, b'B', b'o', b'b', 0x10]), Some("Bob".into()));
        assert_eq!((data_sender(&[9, b'B']), data_sender(&[]), data_sender(&[0, 1])), (None, None, None));
    }
}
