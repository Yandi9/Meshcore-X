//! One connection to a radio: commands with their answers, and everything the radio reports by itself.

use crate::error::{Error, Result};
use crate::link::{self, Incoming, Link, Sink, Target};
use meshcore::*;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::mpsc::{Receiver, RecvTimeoutError, Sender, channel};
use std::sync::{Arc, Mutex};
use std::time::Duration;

const TIMEOUT: Duration = Duration::from_secs(5);

/// What arrives for the app besides the answers to its commands.
#[derive(Debug)]
pub enum Signal {
    Event(Event),
    Closed(String),
    /// Wakes the loop that reads the signals.
    Wake,
}

/// A session and what arrives on it, or why there's none.
pub type Opened = std::result::Result<(Arc<Session>, Receiver<Signal>), String>;

/// The command waiting for its answer.
struct Waiting {
    wants: Box<dyn Fn(&Event) -> bool + Send>,
    answer: Sender<Event>,
}

struct Shared {
    alive: AtomicBool,
    waiting: Mutex<Option<Waiting>>,
}

pub struct Session {
    link: Mutex<Option<Arc<dyn Link>>>,
    shared: Arc<Shared>,
    /// Held during an exchange: the radio answers one command at a time.
    turn: Mutex<()>,
    signals: Sender<Signal>,
}

impl Session {
    pub fn open(target: &Target) -> Opened {
        Self::over(|sink| link::open(target, sink))
    }

    pub fn over(connect: impl FnOnce(Sink) -> std::result::Result<Box<dyn Link>, String>) -> Opened {
        let shared = Arc::new(Shared { alive: AtomicBool::new(true), waiting: Mutex::new(None) });
        let (signals, inbox) = channel();
        let (s, out) = (shared.clone(), signals.clone());
        let sink = Box::new(move |i| match i {
            Incoming::Frame(f) => {
                let e = meshcore::parse(&f);
                let waiting = s.waiting.lock().unwrap();
                match &*waiting {
                    Some(w) if (w.wants)(&e) => drop(w.answer.send(e)),
                    _ => drop(out.send(Signal::Event(e))),
                }
            }
            Incoming::Closed(why) => {
                s.alive.store(false, Ordering::SeqCst);
                *s.waiting.lock().unwrap() = None;
                let _ = out.send(Signal::Closed(why));
            }
        });
        let link = connect(sink)?;
        Ok((Arc::new(Self { link: Mutex::new(Some(link.into())), shared, turn: Mutex::new(()), signals }), inbox))
    }

    pub fn is_alive(&self) -> bool {
        self.shared.alive.load(Ordering::SeqCst)
    }

    pub fn wake(&self) {
        let _ = self.signals.send(Signal::Wake);
    }

    pub fn close(&self) {
        self.shared.alive.store(false, Ordering::SeqCst);
        *self.shared.waiting.lock().unwrap() = None;
        *self.link.lock().unwrap() = None;
        let _ = self.signals.send(Signal::Closed(String::new()));
    }

    /// Sends a command and gives each event it asked for to `take`, until that has its answer.
    fn exchange<T>(
        &self,
        frame: &[u8],
        wants: impl Fn(&Event) -> bool + Send + 'static,
        mut take: impl FnMut(Event) -> Option<T>,
    ) -> Result<T> {
        let _turn = self.turn.lock().unwrap();
        let (answer, answers) = channel();
        let wants = move |e: &Event| matches!(e, Event::Error(_) | Event::Disabled) || wants(e);
        *self.shared.waiting.lock().unwrap() = Some(Waiting { wants: Box::new(wants), answer });
        let link = self.link.lock().unwrap().clone().filter(|_| self.is_alive());
        let sent = link.ok_or(Error::NotConnected).and_then(|l| l.send(frame).map_err(Error::Other));
        let result = sent.and_then(|()| {
            loop {
                match answers.recv_timeout(TIMEOUT) {
                    Ok(Event::Error(code)) => return Err(Error::Refused(code.unwrap_or(0))),
                    Ok(Event::Disabled) => return Err(Error::Disabled),
                    Ok(e) => {
                        if let Some(v) = take(e) {
                            return Ok(v);
                        }
                    }
                    Err(RecvTimeoutError::Timeout) => return Err(Error::Timeout),
                    Err(RecvTimeoutError::Disconnected) => return Err(Error::NotConnected),
                }
            }
        });
        *self.shared.waiting.lock().unwrap() = None;
        // Something that arrived just behind the answer isn't lost.
        answers.try_iter().for_each(|e| drop(self.signals.send(Signal::Event(e))));
        result
    }

    /// A command the radio answers with "OK".
    pub fn command(&self, frame: &[u8]) -> Result<()> {
        self.exchange(frame, |e| matches!(e, Event::Ok(None)), |_| Some(()))
    }

    pub fn start(&self, client: &str) -> Result<SelfInfo> {
        // A radio that just restarted (or a board that restarts when its port opens) misses the first one.
        let ask = || {
            self.exchange(&build::app_start(client), |e| matches!(e, Event::SelfInfo(_)), |e| match e {
                Event::SelfInfo(i) => Some(i),
                _ => None,
            })
        };
        ask().or_else(|e| if e == Error::Timeout { ask() } else { Err(e) })
    }

    pub fn device(&self) -> Result<DeviceInfo> {
        self.exchange(&build::device_query(), |e| matches!(e, Event::DeviceInfo(_)), |e| match e {
            Event::DeviceInfo(d) => Some(d),
            _ => None,
        })
    }

    pub fn time(&self) -> Result<u32> {
        self.exchange(&build::simple(Command::GetTime), |e| matches!(e, Event::Time(_)), |e| match e {
            Event::Time(t) => Some(t),
            _ => None,
        })
    }

    pub fn battery(&self) -> Result<Battery> {
        self.exchange(&build::simple(Command::GetBattery), |e| matches!(e, Event::Battery(_)), |e| match e {
            Event::Battery(b) => Some(b),
            _ => None,
        })
    }

    pub fn stats(&self, kind: u8) -> Result<Stats> {
        self.exchange(&build::get_stats(kind), |e| matches!(e, Event::Stats(_)), |e| match e {
            Event::Stats(s) => Some(s),
            _ => None,
        })
    }

    pub fn default_region(&self) -> Result<Option<String>> {
        let frame = build::simple(Command::GetDefaultFloodScope);
        self.exchange(&frame, |e| matches!(e, Event::DefaultFloodScope(_)), |e| match e {
            Event::DefaultFloodScope(s) => Some(s.map(|(name, _)| name)),
            _ => None,
        })
    }

    /// All contacts (or those changed since then) and the time of the last change.
    pub fn contacts(&self, since: Option<u32>) -> Result<(Vec<Contact>, Option<u32>)> {
        let mut list = vec![];
        let wants = |e: &Event| matches!(e, Event::ContactsStart(_) | Event::Contact(_) | Event::ContactsEnd(_));
        self.exchange(&build::get_contacts(since), wants, |e| match e {
            Event::Contact(c) => {
                list.push(c);
                None
            }
            Event::ContactsEnd(last) => Some(last),
            _ => None,
        })
        .map(|last| (list, last))
    }

    pub fn contact(&self, key: &Key) -> Result<Contact> {
        self.exchange(&build::for_node(Command::GetContactByKey, key), |e| matches!(e, Event::Contact(_)), |e| match e {
            Event::Contact(c) => Some(c),
            _ => None,
        })
    }

    pub fn channel(&self, index: u8) -> Result<Channel> {
        self.exchange(&build::get_channel(index), |e| matches!(e, Event::Channel(_)), |e| match e {
            Event::Channel(c) if c.index == index => Some(c),
            _ => None,
        })
    }

    /// The next message the radio kept, if there is one.
    pub fn message(&self) -> Result<Option<Event>> {
        use Event::*;
        let wants = |e: &Event| matches!(e, DirectMessage(_) | ChannelMessage(_) | ChannelData(_) | NoMoreMessages);
        self.exchange(&build::simple(Command::GetMessage), wants, |e| Some((e != NoMoreMessages).then_some(e)))
    }

    /// Sends something the radio answers with the code of the acknowledgement to expect.
    pub fn send(&self, frame: &[u8]) -> Result<Sent> {
        self.exchange(frame, |e| matches!(e, Event::Sent(_)), |e| match e {
            Event::Sent(s) => Some(s),
            _ => None,
        })
    }
}
