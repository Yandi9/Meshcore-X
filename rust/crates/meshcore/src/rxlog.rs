//! Packets as they travel over the air.

use crate::bytes::{from, hex, slice};
use crate::codes::{PayloadType, RouteType};
use crate::path::PathLen;
use sha2::{Digest, Sha256};

#[derive(Debug, Clone, PartialEq)]
pub struct Packet {
    pub snr: Option<f64>,
    pub rssi: Option<i8>,
    pub raw: Vec<u8>,
    pub route: RouteType,
    pub payload_type: PayloadType,
    pub version: u8,
    pub type_bits: u8,
    pub transport_code: Option<[u8; 4]>,
    pub path_len: u8,
    pub path: Vec<u8>,
    pub payload: Vec<u8>,
}

impl Packet {
    pub fn parse(snr: Option<f64>, rssi: Option<i8>, raw: &[u8]) -> Option<Self> {
        let header = *raw.first()?;
        let route = RouteType::from_byte(header & 3)?;
        let type_bits = header >> 2 & 15;
        let mut o = 1;
        let transport_code = if route.has_transport_code() {
            o += 4;
            Some(raw.get(1..5)?.try_into().unwrap())
        } else {
            None
        };
        let path_len = *raw.get(o)?;
        let bytes = PathLen::decode(path_len)?.bytes();
        let path = raw.get(o + 1..o + 1 + bytes)?.to_vec();
        Some(Self {
            snr,
            rssi,
            raw: raw.to_vec(),
            route,
            payload_type: PayloadType::from_bits(type_bits),
            version: header >> 6,
            type_bits,
            transport_code,
            path_len,
            path,
            payload: from(raw, o + 1 + bytes).to_vec(),
        })
    }

    /// The same for every copy of a packet, whichever way it came.
    pub fn hash(&self) -> String {
        hex(&Sha256::digest(&self.payload)[..8])
    }

    /// First key bytes of the receiver and sender of a direct message.
    pub fn ends(&self) -> Option<(u8, u8)> {
        match (self.payload_type, slice(&self.payload, 0, 2)) {
            (PayloadType::TextMessage, [to, from]) => Some((*to, *from)),
            _ => None,
        }
    }
}
