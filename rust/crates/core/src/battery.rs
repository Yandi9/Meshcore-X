//! How full a battery is, from its voltage.

/// The voltages (mV) at 100%, 90% … 0%.
type Curve = [u16; 11];

const LI_ION: Curve = [4190, 4050, 3990, 3890, 3800, 3720, 3630, 3530, 3420, 3300, 3100];

fn curve(model: &str) -> &'static Curve {
    match model {
        "Seeed Tracker T1000-e" | "Seeed Tracker T1000-E" => &[4190, 4042, 3957, 3885, 3820, 3776, 3746, 3725, 3696, 3644, 3100],
        "Seeed Wio Tracker L1" => &[4200, 3876, 3826, 3763, 3713, 3660, 3573, 3485, 3422, 3359, 3300],
        "Seeed SenseCap Solar" => &[4200, 3986, 3922, 3812, 3734, 3645, 3527, 3420, 3281, 3087, 2786],
        "RAK WisMesh Tag" => &[4160, 4020, 3940, 3870, 3810, 3760, 3740, 3720, 3680, 3620, 2990],
        "LilyGo T-Beam 1W" => &[7950, 7850, 7750, 7580, 7440, 7310, 7150, 7005, 6860, 6685, 6000],
        "Elecrow ThinkNode M6" => &[4080, 3990, 3935, 3880, 3825, 3770, 3715, 3660, 3605, 3550, 3450],
        _ => &LI_ION,
    }
}

/// `None` when the radio has no battery to measure.
pub fn percent(millivolts: u16, model: &str) -> Option<u8> {
    let c = curve(model);
    if millivolts == 0 {
        return None;
    }
    if millivolts >= c[0] {
        return Some(100);
    }
    let Some(i) = c.windows(2).position(|w| millivolts > w[1]) else { return Some(0) };
    let part = f64::from(millivolts - c[i + 1]) / f64::from(c[i] - c[i + 1]);
    Some(((9 - i) as f64 * 10.0 + part * 10.0).round() as u8)
}

#[cfg(test)]
mod tests {
    use super::percent;

    #[test]
    fn percentages() {
        for (mv, want) in [(0, None), (2000, Some(0)), (3100, Some(0)), (3300, Some(10)), (3720, Some(50)), (3760, Some(55)), (4190, Some(100)), (5000, Some(100))] {
            assert_eq!(percent(mv, ""), want, "{mv}");
        }
        assert_eq!(percent(3760, "RAK WisMesh Tag"), Some(50));
    }
}
