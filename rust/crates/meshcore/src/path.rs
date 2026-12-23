//! The path length byte: the upper two bits say how many bytes stand for one hop, the lower six how many hops there are.

/// No known path: the message is flooded.
pub const FLOOD: u8 = 0xFF;
pub const MAX_PATH_BYTES: usize = 64;
pub const MAX_HOPS: usize = 63;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct PathLen {
    pub hash_size: usize,
    pub hops: usize,
}

impl PathLen {
    /// `None` for the reserved hash size (which includes [`FLOOD`]).
    pub fn decode(b: u8) -> Option<Self> {
        let mode = usize::from(b >> 6);
        (mode < 3).then(|| Self { hash_size: mode + 1, hops: usize::from(b & 63) })
    }
    pub fn encode(self) -> u8 {
        ((self.hash_size.clamp(1, 3) - 1) as u8) << 6 | self.hops.min(MAX_HOPS) as u8
    }
    pub fn bytes(self) -> usize {
        self.hash_size * self.hops
    }
}

/// `"A1"`, `"B2C3"`… for each hop.
pub fn hop_names(path: &[u8], hash_size: usize) -> Vec<String> {
    path.chunks(hash_size.max(1)).map(|h| crate::bytes::hex(h).to_uppercase()).collect()
}
