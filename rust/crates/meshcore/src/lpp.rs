//! Sensor readings (Cayenne LPP, big-endian).


macro_rules! sensors {
    ($($v:ident = $n:expr, $size:expr, $name:expr, $unit:expr;)+) => {
        #[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
        #[repr(u8)]
        pub enum Sensor { $($v = $n),+ }
        impl Sensor {
            pub fn from_byte(b: u8) -> Option<Self> { match b { $($n => Some(Self::$v),)+ _ => None } }
            pub fn size(self) -> usize { match self { $(Self::$v => $size),+ } }
            pub fn name(self) -> &'static str { match self { $(Self::$v => $name),+ } }
            pub fn unit(self) -> &'static str { match self { $(Self::$v => $unit),+ } }
        }
    };
}

sensors! {
    DigitalInput = 0, 1, "Digital Input", "";
    DigitalOutput = 1, 1, "Digital Output", "";
    AnalogInput = 2, 2, "Analog Input", "";
    AnalogOutput = 3, 2, "Analog Output", "";
    Generic = 100, 4, "Sensor", "";
    Illuminance = 101, 2, "Illuminance", "lux";
    Presence = 102, 1, "Presence", "";
    Temperature = 103, 2, "Temperature", "°C";
    Humidity = 104, 1, "Humidity", "%";
    Accelerometer = 113, 6, "Accelerometer", "";
    Barometer = 115, 2, "Pressure", "hPa";
    Voltage = 116, 2, "Voltage", "V";
    Current = 117, 2, "Current", "A";
    Frequency = 118, 4, "Frequency", "Hz";
    Percentage = 120, 1, "Percentage", "%";
    Altitude = 121, 2, "Altitude", "m";
    Load = 122, 3, "Load", "kg";
    Concentration = 125, 2, "Concentration", "ppm";
    Power = 128, 2, "Power", "W";
    Distance = 130, 4, "Distance", "m";
    Energy = 131, 4, "Energy", "kWh";
    Direction = 132, 2, "Direction", "°";
    UnixTime = 133, 4, "Time", "";
    Gyrometer = 134, 6, "Gyrometer", "";
    Colour = 135, 3, "Colour", "";
    Gps = 136, 9, "GPS", "";
    Switch = 142, 1, "Switch", "";
}

#[derive(Debug, Clone, PartialEq)]
pub enum Value {
    On(bool),
    Whole(i64),
    Number(f64),
    Vector(f64, f64, f64),
    Gps { lat: f64, lon: f64, altitude: f64 },
    Colour(u8, u8, u8),
    Time(u32),
}

#[derive(Debug, Clone, PartialEq)]
pub struct Reading {
    pub channel: u8,
    pub sensor: Sensor,
    pub value: Value,
}

fn u(d: &[u8]) -> u32 {
    d.iter().fold(0, |v, b| v << 8 | u32::from(*b))
}

/// Signed, from two or three bytes.
fn i(d: &[u8]) -> f64 {
    let shift = 32 - 8 * d.len() as u32;
    f64::from((u(d) << shift) as i32 >> shift)
}

fn value(s: Sensor, d: &[u8]) -> Value {
    use Sensor::*;
    match s {
        DigitalInput | DigitalOutput | Presence | Switch => Value::On(d[0] != 0),
        Percentage | Illuminance | Concentration | Power | Direction | Generic | Frequency => Value::Whole(u(d).into()),
        Humidity => Value::Number(f64::from(d[0]) * 0.5),
        Temperature => Value::Number(i(d) / 10.0),
        Barometer => Value::Number(f64::from(u(d)) / 10.0),
        Voltage => Value::Number(f64::from(u(d)) / 100.0),
        // Signed: sensors that measure both ways report charging as negative.
        Current | Load => Value::Number(i(d) / 1000.0),
        Altitude => Value::Number(i(d)),
        AnalogInput | AnalogOutput => Value::Number(i(d) / 100.0),
        Distance | Energy => Value::Number(f64::from(u(d)) / 1000.0),
        UnixTime => Value::Time(u(d)),
        Accelerometer => Value::Vector(i(&d[..2]) / 1000.0, i(&d[2..4]) / 1000.0, i(&d[4..]) / 1000.0),
        Gyrometer => Value::Vector(i(&d[..2]) / 100.0, i(&d[2..4]) / 100.0, i(&d[4..]) / 100.0),
        Colour => Value::Colour(d[0], d[1], d[2]),
        Gps => Value::Gps { lat: i(&d[..3]) / 10000.0, lon: i(&d[3..6]) / 10000.0, altitude: i(&d[6..]) / 100.0 },
    }
}

/// Reads until the data ends or a sensor is unknown (its size would be too).
pub fn decode(mut d: &[u8]) -> Vec<Reading> {
    let mut out = vec![];
    while let [channel, code, rest @ ..] = d {
        let Some(sensor) = Sensor::from_byte(*code) else { break };
        let Some(raw) = rest.get(..sensor.size()) else { break };
        out.push(Reading { channel: *channel, sensor, value: value(sensor, raw) });
        d = &rest[sensor.size()..];
    }
    out
}

/// For the demo radio and tests.
#[derive(Default)]
pub struct Encoder(Vec<u8>);

impl Encoder {
    fn add(mut self, ch: u8, s: Sensor, v: &[u8]) -> Self {
        self.0.extend([ch, s as u8]);
        self.0.extend(v);
        self
    }
    pub fn voltage(self, ch: u8, v: f64) -> Self {
        self.add(ch, Sensor::Voltage, &((v * 100.0) as u16).to_be_bytes())
    }
    pub fn temperature(self, ch: u8, c: f64) -> Self {
        self.add(ch, Sensor::Temperature, &((c * 10.0) as i16).to_be_bytes())
    }
    pub fn humidity(self, ch: u8, pct: f64) -> Self {
        self.add(ch, Sensor::Humidity, &[(pct * 2.0) as u8])
    }
    pub fn barometer(self, ch: u8, hpa: f64) -> Self {
        self.add(ch, Sensor::Barometer, &((hpa * 10.0) as u16).to_be_bytes())
    }
    pub fn gps(self, ch: u8, lat: f64, lon: f64, alt: f64) -> Self {
        let b = |v: f64| ((v as i32).to_be_bytes()[1..]).to_vec();
        self.add(ch, Sensor::Gps, &[b(lat * 1e4), b(lon * 1e4), b(alt * 100.0)].concat())
    }
    pub fn done(self) -> Vec<u8> {
        self.0
    }
}
