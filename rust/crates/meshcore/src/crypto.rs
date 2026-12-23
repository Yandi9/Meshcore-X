//! Encryption of channel and direct messages: AES-128-ECB with a two-byte HMAC-SHA256.

use crate::bytes::{Writer, array, from, slice, u16_le, u32_le, until_nul};
use crate::model::Key;
use aes::Aes128;
use aes::cipher::{BlockDecrypt, BlockEncrypt, KeyInit, generic_array::GenericArray};
use curve25519_dalek::edwards::{CompressedEdwardsY, EdwardsPoint};
use curve25519_dalek::montgomery::MontgomeryPoint;
use hmac::{Hmac, Mac};
use sha2::{Digest, Sha256, Sha512};

const MAC: usize = 2;

fn mac(data: &[u8], key: &[u8]) -> [u8; 32] {
    let mut m = <Hmac<Sha256> as Mac>::new_from_slice(key).expect("any key length works");
    m.update(data);
    m.finalize().into_bytes().into()
}

fn seal(plain: Vec<u8>, key: &[u8]) -> Vec<u8> {
    let cipher = Aes128::new(&GenericArray::from(array::<16>(key)));
    let mut ct = plain;
    ct.resize(ct.len().div_ceil(16) * 16, 0);
    for b in ct.chunks_mut(16) {
        cipher.encrypt_block(GenericArray::from_mut_slice(b));
    }
    [&mac(&ct, key)[..MAC], &ct].concat()
}

/// `None` when the key doesn't fit or the data is broken. The result still has its block padding.
fn open(sealed: &[u8], key: &[u8]) -> Option<Vec<u8>> {
    let (tag, ct) = (slice(sealed, 0, MAC), from(sealed, MAC));
    if ct.len() < 16 || ct.len() % 16 != 0 || mac(ct, key)[..MAC] != *tag {
        return None;
    }
    let cipher = Aes128::new(&GenericArray::from(array::<16>(key)));
    let mut pt = ct.to_vec();
    for b in pt.chunks_mut(16) {
        cipher.decrypt_block(GenericArray::from_mut_slice(b));
    }
    Some(pt)
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Text {
    pub timestamp: u32,
    pub kind: u8,
    pub text: String,
}

pub mod channel {
    use super::*;

    /// The byte that marks a channel's packets.
    pub fn hash(secret: &[u8; 16]) -> u8 {
        Sha256::digest(secret)[0]
    }

    pub fn open_text(sealed: &[u8], secret: &[u8; 16]) -> Option<Text> {
        let pt = open(sealed, secret)?;
        Some(Text { timestamp: u32_le(&pt, 0), kind: pt[4], text: String::from_utf8(until_nul(&pt[5..]).to_vec()).ok()? })
    }

    pub fn seal_text(timestamp: u32, kind: u8, text: &str, secret: &[u8; 16]) -> Vec<u8> {
        seal(Writer::default().u32(timestamp).u8(kind).text(text).done(), secret)
    }

    /// The type and content of a picture, a tune…
    pub fn open_data(sealed: &[u8], secret: &[u8; 16]) -> Option<(u16, Vec<u8>)> {
        let pt = open(sealed, secret)?;
        Some((u16_le(&pt, 0), pt.get(3..3 + usize::from(pt[2]))?.to_vec()))
    }

    pub fn seal_data(kind: u16, data: &[u8], secret: &[u8; 16]) -> Vec<u8> {
        seal(Writer::default().u16(kind).u8(data.len() as u8).raw(data).done(), secret)
    }
}

pub mod direct {
    use super::*;

    /// The secret two nodes share: from one's private and the other's public key.
    pub fn shared_secret(private: &[u8], public: &Key) -> Option<[u8; 32]> {
        let u = CompressedEdwardsY(*public).decompress()?.to_montgomery();
        Some(MontgomeryPoint(u.0).mul_clamped(private.get(..32)?.try_into().ok()?).0)
    }

    /// Opens `[receiver][sender][mac][data]`. The kind still holds the attempt in its lower two bits.
    pub fn open_text(packet: &[u8], shared: &[u8; 32]) -> Option<Text> {
        let pt = open(from(packet, 2), shared)?;
        let kind = pt[4];
        let author = if kind >> 2 == crate::TextType::Signed as u8 { 4 } else { 0 };
        Some(Text { timestamp: u32_le(&pt, 0), kind, text: String::from_utf8(until_nul(from(&pt, 5 + author)).to_vec()).ok()? })
    }

    pub fn seal_text(to: u8, from: u8, timestamp: u32, kind: u8, text: &str, shared: &[u8; 32]) -> Vec<u8> {
        [&[to, from][..], &seal(Writer::default().u32(timestamp).u8(kind).text(text).done(), shared)].concat()
    }
}

/// An identity from a seed: the 64-byte private key as the firmware stores it, and the public key.
pub fn identity(seed: &[u8; 32]) -> ([u8; 64], Key) {
    let mut h: [u8; 64] = Sha512::digest(seed).into();
    h[0] &= 248;
    h[31] &= 63;
    h[31] |= 64;
    (h, EdwardsPoint::mul_base_clamped(array(&h)).compress().0)
}

/// The code that proves a direct message arrived.
pub fn expected_ack(timestamp: u32, attempt: u8, text: &str, sender: &Key) -> [u8; 4] {
    let mut h = Sha256::new();
    h.update(timestamp.to_le_bytes());
    h.update([attempt & 3]);
    h.update(text.as_bytes());
    h.update(sender);
    array(&h.finalize())
}

/// The region mark of a packet. 0 and 0xFFFF are reserved.
pub fn transport_code(region_key: &[u8; 16], type_bits: u8, payload: &[u8]) -> u16 {
    let m = mac(&[&[type_bits & 15], payload].concat(), region_key);
    match u16_le(&m, 0) {
        0 => 1,
        0xFFFF => 0xFFFE,
        c => c,
    }
}
