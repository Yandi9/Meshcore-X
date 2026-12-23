//! The ways to reach a radio: USB, WiFi and the built-in demo radio.

use crate::demo;
use meshcore::frame;
use serde::{Deserialize, Serialize};
use std::io::{ErrorKind, Read, Write};
use std::net::{Shutdown, TcpStream, ToSocketAddrs};
use std::sync::Mutex;
use std::sync::mpsc::{Receiver, Sender, TryRecvError, channel};
use std::thread;
use std::time::Duration;

pub const WIFI_PORT: u16 = 5000;
const BAUD: u32 = 115_200;

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub enum Target {
    Demo,
    Usb(String),
    Wifi(String, u16),
}

impl Target {
    /// `host` or `host:port`.
    pub fn wifi(address: &str) -> Option<Self> {
        let a = address.trim();
        let (host, port) = match a.rsplit_once(':') {
            Some((h, p)) if !h.contains(':') => (h, p.parse().ok().filter(|p| *p > 0)?),
            _ => (a, WIFI_PORT),
        };
        (!host.is_empty() && !host.contains(char::is_whitespace)).then(|| Self::Wifi(host.into(), port))
    }

    pub fn describe(&self) -> String {
        match self {
            Self::Demo => "Demo radio".into(),
            Self::Usb(p) => p.clone(),
            Self::Wifi(h, WIFI_PORT) => h.clone(),
            Self::Wifi(h, p) => format!("{h}:{p}"),
        }
    }
}

pub enum Incoming {
    Frame(Vec<u8>),
    Closed(String),
}

/// Gets what the radio sends, on the link's own thread.
pub type Sink = Box<dyn FnMut(Incoming) + Send>;

/// An open connection. Dropping it closes it.
pub trait Link: Send + Sync {
    fn send(&self, frame: &[u8]) -> Result<(), String>;
}

pub fn open(target: &Target, sink: Sink) -> Result<Box<dyn Link>, String> {
    Ok(match target {
        Target::Demo => Box::new(demo::Radio::start(demo::Options::default(), sink)),
        Target::Usb(port) => Box::new(Usb::open(port, sink)?),
        Target::Wifi(host, port) => Box::new(Wifi::open(host, *port, sink)?),
    })
}

/// USB serial ports, with what's plugged in when Windows knows it.
pub fn usb_ports() -> Vec<(String, String)> {
    let mut ports: Vec<_> = serialport::available_ports()
        .unwrap_or_default()
        .into_iter()
        .map(|p| {
            let product = match p.port_type {
                serialport::SerialPortType::UsbPort(u) => u.product.or(u.manufacturer).unwrap_or_else(|| "USB".into()),
                serialport::SerialPortType::BluetoothPort => "Bluetooth".into(),
                _ => String::new(),
            };
            (p.port_name, product)
        })
        .collect();
    ports.sort_by_key(|(name, _)| (name.len(), name.clone()));
    ports
}

/// One thread both reads and writes: on Windows a waiting read would hold up a write to the same port.
struct Usb {
    out: Sender<Vec<u8>>,
}

impl Usb {
    fn open(name: &str, mut sink: Sink) -> Result<Self, String> {
        let mut port = serialport::new(name, BAUD)
            .timeout(Duration::from_millis(20))
            .dtr_on_open(true)
            .open()
            .map_err(|e| format!("Could not open {name}: {e}"))?;
        let _ = port.write_request_to_send(true);
        let _ = port.clear(serialport::ClearBuffer::Input);
        let (out, queue) = channel();
        spawn("usb", move || {
            let reason = run_usb(&mut *port, &queue, &mut sink);
            sink(Incoming::Closed(reason));
        });
        Ok(Self { out })
    }
}

fn run_usb(port: &mut dyn serialport::SerialPort, queue: &Receiver<Vec<u8>>, sink: &mut Sink) -> String {
    let mut decoder = frame::Decoder::default();
    let mut buf = [0; 1024];
    loop {
        loop {
            match queue.try_recv() {
                Ok(f) => {
                    if let Err(e) = write_all(port, &f) {
                        return e.to_string();
                    }
                }
                Err(TryRecvError::Empty) => break,
                Err(TryRecvError::Disconnected) => return String::new(),
            }
        }
        match port.read(&mut buf) {
            Ok(0) => return "The USB connection ended.".into(),
            Ok(n) => decoder.push(&buf[..n]).into_iter().for_each(|f| sink(Incoming::Frame(f))),
            Err(e) if matches!(e.kind(), ErrorKind::TimedOut | ErrorKind::Interrupted | ErrorKind::WouldBlock) => {}
            Err(e) => return e.to_string(),
        }
    }
}

/// The port's short timeout is meant for reading; a write may take longer.
fn write_all(port: &mut dyn serialport::SerialPort, mut data: &[u8]) -> std::io::Result<()> {
    let mut patience = 250;
    while !data.is_empty() {
        match port.write(data) {
            Ok(n) => data = &data[n..],
            Err(e) if e.kind() == ErrorKind::TimedOut && patience > 0 => patience -= 1,
            Err(e) => return Err(e),
        }
    }
    Ok(())
}

impl Link for Usb {
    fn send(&self, f: &[u8]) -> Result<(), String> {
        self.out.send(frame::encode(f)).map_err(|_| "The USB connection ended.".into())
    }
}

struct Wifi {
    stream: Mutex<TcpStream>,
}

impl Wifi {
    fn open(host: &str, port: u16, mut sink: Sink) -> Result<Self, String> {
        // Without the system's error number, which helps nobody.
        let failed = |e: std::io::Error| {
            let e = e.to_string();
            format!("Could not connect to {host}:{port}: {}", e.split(" (os error").next().unwrap_or(&e))
        };
        let mut last = None;
        let stream = (host, port)
            .to_socket_addrs()
            .map_err(failed)?
            .find_map(|a| TcpStream::connect_timeout(&a, Duration::from_secs(8)).map_err(|e| last = Some(e)).ok())
            .ok_or_else(|| last.map_or_else(|| format!("Nothing found at {host}."), failed))?;
        let _ = stream.set_nodelay(true);
        let _ = stream.set_write_timeout(Some(Duration::from_secs(5)));
        let mut reader = stream.try_clone().map_err(failed)?;
        spawn("wifi", move || {
            let mut decoder = frame::Decoder::default();
            let mut buf = [0; 4096];
            let reason = loop {
                match reader.read(&mut buf) {
                    Ok(0) => break "The radio closed the connection.".into(),
                    Ok(n) => decoder.push(&buf[..n]).into_iter().for_each(|f| sink(Incoming::Frame(f))),
                    Err(e) if e.kind() == ErrorKind::Interrupted => {}
                    Err(e) => break e.to_string(),
                }
            };
            sink(Incoming::Closed(reason));
        });
        Ok(Self { stream: Mutex::new(stream) })
    }
}

impl Link for Wifi {
    fn send(&self, f: &[u8]) -> Result<(), String> {
        self.stream.lock().unwrap().write_all(&frame::encode(f)).map_err(|e| e.to_string())
    }
}

impl Drop for Wifi {
    fn drop(&mut self) {
        let _ = self.stream.lock().unwrap().shutdown(Shutdown::Both);
    }
}

pub(crate) fn spawn(name: &str, f: impl FnOnce() + Send + 'static) -> thread::JoinHandle<()> {
    thread::Builder::new().name(name.into()).spawn(f).expect("a thread can be started")
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Read;
    use std::net::TcpListener;
    use std::sync::Arc;
    use std::time::Instant;

    #[test]
    fn addresses() {
        let w = |h: &str, p| Some(Target::Wifi(h.into(), p));
        assert_eq!(Target::wifi(" 192.168.1.50 "), w("192.168.1.50", 5000));
        assert_eq!(Target::wifi("radio.local:4403"), w("radio.local", 4403));
        assert_eq!(Target::wifi("fe80::1"), w("fe80::1", 5000));
        for bad in ["", "a b", ":5000", "host:0", "host:x", "host:99999"] {
            assert_eq!(Target::wifi(bad), None, "{bad}");
        }
        assert_eq!((w("h", 5000).unwrap().describe(), w("h", 1).unwrap().describe()), ("h".into(), "h:1".into()));
    }

    /// The demo radio at the far end of a real connection: it reads `<` frames and answers with `>` frames.
    fn serve(mut from: impl Read, to: impl Write + Send + 'static) {
        let to = Arc::new(Mutex::new(to));
        let out = to.clone();
        let sink = Box::new(move |i| {
            if let Incoming::Frame(f) = i {
                let mut o = out.lock().unwrap();
                // In pieces, as they arrive over the air.
                let whole = [&[b'>', f.len() as u8, (f.len() >> 8) as u8], &f[..]].concat();
                for part in whole.chunks(20) {
                    let _ = o.write_all(part).and_then(|()| o.flush());
                }
            }
        });
        let radio = demo::Radio::start(demo::Options { chatter: false, speed: 10, ..Default::default() }, sink);
        let (mut buf, mut have) = ([0; 64], vec![]);
        loop {
            match from.read(&mut buf) {
                Ok(0) => return,
                Ok(n) => have.extend(&buf[..n]),
                Err(e) if e.kind() == ErrorKind::TimedOut => {}
                Err(_) => return,
            }
            while have.len() >= 3 && have.len() >= 3 + usize::from(have[1]) {
                assert_eq!((have[0], have[2]), (b'<', 0));
                let rest = have.split_off(3 + usize::from(have[1]));
                radio.send(&have[3..]).unwrap();
                have = rest;
            }
        }
    }

    /// Asks for the contacts and gets all of them. Then the far end goes away.
    fn use_radio(target: &Target, end: impl FnOnce()) {
        let (s, signals) = crate::session::Session::open(target).unwrap();
        assert_eq!(s.start("test").unwrap().name, "Demo Radio");
        assert_eq!(s.contacts(None).unwrap().0.len(), 6);
        assert!(s.message().unwrap().is_some());
        end();
        let from = Instant::now();
        while s.is_alive() {
            assert!(from.elapsed() < Duration::from_secs(5), "the end of the connection isn't noticed");
            thread::sleep(Duration::from_millis(10));
        }
        assert!(signals.iter().any(|s| matches!(s, crate::session::Signal::Closed(why) if !why.is_empty())));
        assert_eq!(s.time(), Err(crate::error::Error::NotConnected));
    }

    #[test]
    fn over_wifi() {
        let server = TcpListener::bind("127.0.0.1:0").unwrap();
        let port = server.local_addr().unwrap().port();
        let (give, get) = channel();
        spawn("server", move || {
            let (s, _) = server.accept().unwrap();
            give.send(s.try_clone().unwrap()).unwrap();
            serve(s.try_clone().unwrap(), s);
        });
        use_radio(&Target::Wifi("127.0.0.1".into(), port), || get.recv().unwrap().shutdown(Shutdown::Both).unwrap());
        // Nobody listens there any more.
        let e = open(&Target::Wifi("127.0.0.1".into(), port), Box::new(|_| {})).err().unwrap();
        assert!(e.starts_with("Could not connect to 127.0.0.1:"), "{e}");
    }

    #[cfg(unix)]
    #[test]
    fn over_usb() {
        use serialport::SerialPort;
        let (mut far, near) = serialport::TTYPort::pair().unwrap();
        far.set_timeout(Duration::from_millis(20)).unwrap();
        let name = near.name().unwrap();
        let reader = far.try_clone_native().unwrap();
        let stop = Arc::new(std::sync::atomic::AtomicBool::new(false));
        struct Ending<R>(R, Arc<std::sync::atomic::AtomicBool>);
        impl<R: Read> Read for Ending<R> {
            fn read(&mut self, b: &mut [u8]) -> std::io::Result<usize> {
                if self.1.load(std::sync::atomic::Ordering::SeqCst) { Ok(0) } else { self.0.read(b) }
            }
        }
        let r = Ending(reader, stop.clone());
        let server = spawn("server", move || serve(r, far));
        use_radio(&Target::Usb(name), move || {
            stop.store(true, std::sync::atomic::Ordering::SeqCst);
            server.join().unwrap();
            drop(near);
        });
        assert!(open(&Target::Usb("/dev/nothing".into()), Box::new(|_| {})).is_err());
    }
}
