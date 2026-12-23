//! The framing of USB and WiFi connections: a direction byte, the length, then the frame. (Bluetooth sends bare frames.)

pub const OUTBOUND: u8 = b'<';
pub const INBOUND: u8 = b'>';
const HEADER: usize = 3;
const MAX: usize = 4096;

pub fn encode(payload: &[u8]) -> Vec<u8> {
    let mut f = Vec::with_capacity(HEADER + payload.len());
    f.push(OUTBOUND);
    f.extend_from_slice(&(payload.len() as u16).to_le_bytes());
    f.extend_from_slice(payload);
    f
}

/// Finds the frames in what arrives, however it's cut up.
#[derive(Default)]
pub struct Decoder {
    buf: Vec<u8>,
}

impl Decoder {
    pub fn push(&mut self, data: &[u8]) -> Vec<Vec<u8>> {
        self.buf.extend_from_slice(data);
        let mut frames = vec![];
        let mut at = 0;
        while let Some(start) = self.buf[at..].iter().position(|b| *b == INBOUND) {
            at += start;
            let rest = &self.buf[at..];
            if rest.len() < HEADER {
                break;
            }
            let len = usize::from(u16::from_le_bytes([rest[1], rest[2]]));
            if len > MAX {
                at += 1; // not a frame start: look for the next one
                continue;
            }
            if rest.len() < HEADER + len {
                break;
            }
            frames.push(rest[HEADER..HEADER + len].to_vec());
            at += HEADER + len;
        }
        if self.buf[at..].contains(&INBOUND) { self.buf.drain(..at) } else { self.buf.drain(..) };
        frames
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn frames_survive_any_cutting_and_noise() {
        assert_eq!(encode(&[1, 2]), [b'<', 2, 0, 1, 2]);
        let stream = [b"noise".as_slice(), &[b'>', 2, 0, 7, 8], &[b'>', 0, 0], &[b'>', 0xff, 0xff], &[b'>', 1, 0, b'>']].concat();
        for cut in 1..stream.len() {
            let mut d = Decoder::default();
            let got: Vec<_> = stream.chunks(cut).flat_map(|c| d.push(c)).collect();
            assert_eq!(got, [vec![7, 8], vec![], vec![b'>']], "cut every {cut}");
            assert!(d.buf.is_empty());
        }
    }
}
