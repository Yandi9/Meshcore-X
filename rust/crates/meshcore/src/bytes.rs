//! Little-endian reading, padding and text helpers. Reads past the end give zero, like the firmware's own tolerance for
//! short frames.

pub fn u16_le(d: &[u8], o: usize) -> u16 {
    d.get(o..o + 2).map_or(0, |b| u16::from_le_bytes(b.try_into().unwrap()))
}

pub fn i16_le(d: &[u8], o: usize) -> i16 {
    u16_le(d, o) as i16
}

pub fn u32_le(d: &[u8], o: usize) -> u32 {
    d.get(o..o + 4).map_or(0, |b| u32::from_le_bytes(b.try_into().unwrap()))
}

pub fn i32_le(d: &[u8], o: usize) -> i32 {
    u32_le(d, o) as i32
}

/// Up to `len` bytes from `start`; shorter (or empty) when the data ends first.
pub fn slice(d: &[u8], start: usize, len: usize) -> &[u8] {
    let start = start.min(d.len());
    &d[start..start.saturating_add(len).min(d.len())]
}

pub fn from(d: &[u8], start: usize) -> &[u8] {
    &d[start.min(d.len())..]
}

/// Exactly `N` bytes, zero padded or cut.
pub fn array<const N: usize>(d: &[u8]) -> [u8; N] {
    let mut a = [0; N];
    let n = N.min(d.len());
    a[..n].copy_from_slice(&d[..n]);
    a
}

pub fn until_nul(d: &[u8]) -> &[u8] {
    &d[..d.iter().position(|b| *b == 0).unwrap_or(d.len())]
}

pub fn snr(b: u8) -> f64 {
    f64::from(b as i8) / 4.0
}

pub fn hex(d: &[u8]) -> String {
    use std::fmt::Write;
    d.iter().fold(String::with_capacity(d.len() * 2), |mut s, b| {
        let _ = write!(s, "{b:02x}");
        s
    })
}

pub fn from_hex(s: &str) -> Option<Vec<u8>> {
    let s = s.trim().as_bytes();
    if s.len() % 2 != 0 {
        return None;
    }
    s.chunks(2).map(|p| Some((char::from(p[0]).to_digit(16)? * 16 + char::from(p[1]).to_digit(16)?) as u8)).collect()
}

/// UTF-8 text; broken bytes become `�`.
pub fn text(d: &[u8]) -> String {
    String::from_utf8_lossy(d).into_owned()
}

/// The longest valid start of the text: the firmware cuts names at a byte count, sometimes inside a character.
pub fn text_prefix(d: &[u8]) -> String {
    match std::str::from_utf8(d) {
        Ok(s) => s.to_owned(),
        Err(e) => text(&d[..e.valid_up_to()]),
    }
}

/// Without control characters at either end.
pub fn trim_control(s: &str) -> String {
    s.trim_matches(|c: char| c.is_control()).to_owned()
}

/// As much of `s` as fits in `max` bytes without cutting a character (or an emoji made of several) in half.
pub fn utf8_prefix(s: &str, max: usize) -> &str {
    if s.len() <= max {
        return s;
    }
    let mut end = 0;
    for (i, c) in s.char_indices() {
        let next = i + c.len_utf8();
        // Only stop where a new visible character starts.
        if !joins_previous(c) && !s[..i].ends_with('\u{200d}') && !flag_pair(s, i) {
            end = i;
        }
        if next > max {
            return &s[..end];
        }
    }
    s
}

/// Characters that belong to the one before: joiners, variation selectors, skin tones, combining marks, tags.
fn joins_previous(c: char) -> bool {
    matches!(c as u32, 0x200d | 0xfe00..=0xfe0f | 0x1f3fb..=0x1f3ff | 0x300..=0x36f | 0x483..=0x489 | 0x591..=0x5bd
        | 0x610..=0x61a | 0x64b..=0x65f | 0x900..=0x903 | 0x93a..=0x94f | 0x1ab0..=0x1aff | 0x1dc0..=0x1dff | 0x20d0..=0x20f0
        | 0x3099 | 0x309a | 0xe0020..=0xe007f)
}

/// The second half of a flag, which is two letters long.
fn flag_pair(s: &str, at: usize) -> bool {
    let is_flag = |c: char| (0x1f1e6..=0x1f1ff).contains(&(c as u32));
    s[at..].chars().next().is_some_and(is_flag) && s[..at].chars().rev().take_while(|c| is_flag(*c)).count() % 2 == 1
}

/// Builds frames.
#[derive(Default, Clone)]
pub struct Writer(Vec<u8>);

impl Writer {
    pub fn new(first: &[u8]) -> Self {
        Self(first.to_vec())
    }
    pub fn u8(mut self, v: u8) -> Self {
        self.0.push(v);
        self
    }
    pub fn i8(self, v: i8) -> Self {
        self.u8(v as u8)
    }
    pub fn u16(self, v: u16) -> Self {
        self.raw(&v.to_le_bytes())
    }
    pub fn u32(self, v: u32) -> Self {
        self.raw(&v.to_le_bytes())
    }
    pub fn i32(self, v: i32) -> Self {
        self.raw(&v.to_le_bytes())
    }
    pub fn raw(mut self, v: &[u8]) -> Self {
        self.0.extend_from_slice(v);
        self
    }
    pub fn text(self, s: &str) -> Self {
        self.raw(s.as_bytes())
    }
    /// Exactly `len` bytes: cut or zero padded.
    pub fn padded(mut self, v: &[u8], len: usize) -> Self {
        let n = v.len().min(len);
        self.0.extend_from_slice(&v[..n]);
        self.0.resize(self.0.len() + len - n, 0);
        self
    }
    pub fn len(&self) -> usize {
        self.0.len()
    }
    pub fn is_empty(&self) -> bool {
        self.0.is_empty()
    }
    pub fn done(self) -> Vec<u8> {
        self.0
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn text_is_cut_between_visible_characters() {
        assert_eq!(utf8_prefix("hello", 3), "hel");
        assert_eq!(utf8_prefix("aé", 2), "a");
        assert_eq!(utf8_prefix("ab👍🏽", 6), "ab"); // a thumb without its skin tone would be another emoji
        assert_eq!(utf8_prefix("👨‍👩‍👧!", 10), "");
        assert_eq!(utf8_prefix("x🇵🇷🇺🇸", 10), "x🇵🇷");
        assert_eq!(utf8_prefix("👋", 4), "👋");
    }

    #[test]
    fn short_data_reads_as_zero() {
        assert_eq!((u32_le(&[1, 2], 0), u16_le(&[1, 2], 0), slice(&[1, 2, 3], 2, 9)), (0, 513, &[3u8][..]));
        assert_eq!(text_prefix(b"caf\xc3"), "caf");
        assert_eq!(from_hex("0aFF"), Some(vec![10, 255]));
        assert_eq!((from_hex("0"), from_hex("zz")), (None, None));
    }
}
