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
        let failed = |e: std::io::Error| format!("Could not connect to {host}:{port}: {e}");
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
