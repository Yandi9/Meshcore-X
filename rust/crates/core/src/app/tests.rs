//! The whole app against the demo radio.

use super::*;
use crate::demo;
use crate::store::{Message, Status};
use std::sync::atomic::{AtomicUsize, Ordering};

struct Test {
    app: Arc<App>,
    changes: Arc<Mutex<Vec<Change>>>,
}

/// An app with a quiet, fast demo radio. The connections after the first use the later options.
fn start(settings: Settings, options: Vec<demo::Options>) -> Test {
    let changes = Arc::new(Mutex::new(vec![]));
    let (log, n) = (changes.clone(), AtomicUsize::new(0));
    let open = Box::new(move |_: &Target| {
        let o = &options[n.fetch_add(1, Ordering::SeqCst).min(options.len() - 1)];
        Session::over(|sink| Ok(Box::new(demo::Radio::start(o.clone(), sink))))
    });
    let app = App::new(Store::in_memory().unwrap(), settings, None, move |c| log.lock().unwrap().push(c), open).unwrap();
    app.connect(Target::Demo);
    let t = Test { app, changes };
    t.until("ready", || t.app.state() == State::Ready);
    t
}

fn quiet() -> demo::Options {
    demo::Options { chatter: false, speed: 10, ..Default::default() }
}

impl Test {
    fn until(&self, what: &str, done: impl Fn() -> bool) {
        let end = Instant::now() + Duration::from_secs(20);
        while !done() {
            assert!(Instant::now() < end, "waited too long for: {what}. State: {:?}, last changes: {:?}", self.app.state(), self.changes.lock().unwrap().iter().rev().take(8).collect::<Vec<_>>());
            std::thread::sleep(Duration::from_millis(10));
        }
    }
    fn person(&self, name: &str) -> Person {
        self.app.contacts().unwrap().into_iter().find(|p| p.contact.name == name).unwrap_or_else(|| panic!("no {name}"))
    }
    fn chat(&self, name: &str) -> Chat {
        Chat::Contact(self.person(name).id)
    }
    fn texts(&self, chat: Chat) -> Vec<String> {
        self.app.messages(chat, 100).unwrap().into_iter().map(|m| m.text).collect()
    }
    fn message(&self, id: i64) -> Message {
        self.app.message(id).unwrap().unwrap()
    }
    fn notices(&self) -> Vec<String> {
        self.changes.lock().unwrap().iter().filter_map(|c| if let Change::Notice(n) = c { Some(n.clone()) } else { None }).collect()
    }
}

#[test]
fn connects_and_reads_everything() {
    let t = start(Settings::default(), vec![quiet()]);
    let r = t.app.radio().unwrap();
    assert_eq!((r.info.name.as_str(), r.device.version.as_str(), r.device.max_channels), ("Demo Radio", "v1.18.0-sim", 40));
    t.until("battery", || t.app.radio().is_some_and(|r| r.battery_percent().is_some_and(|p| (70..80).contains(&p))));
    assert_eq!(t.app.contacts().unwrap().len(), 6);
    assert_eq!(t.app.channels().unwrap().iter().map(|c| c.channel.name.clone()).collect::<Vec<_>>(), ["Public", "#test"]);
    assert_eq!(t.texts(Chat::Channel(0)), ["Morning mesh! Anyone hearing the new repeater?", "Loud and clear from the hill 📡"]);
    let chats = t.app.chats().unwrap();
    assert_eq!(chats.iter().map(|c| (c.name.as_str(), c.unread)).collect::<Vec<_>>(), [("#test", 1), ("Alice", 1), ("Public", 2)]);
    assert_eq!(chats[2].last.as_ref().unwrap().sender.as_deref(), Some("Alice"));
    // Old messages keep their own time.
    assert!(now().abs_diff((chats[2].last.as_ref().unwrap().at / 1000) as u32) > 800);
    t.app.show_chat(Some(Chat::Channel(0))).unwrap();
    assert_eq!(t.app.chats().unwrap()[2].unread, 0);
    assert_eq!(t.app.settings().recent, [Target::Demo]);
    assert_eq!(t.notices(), Vec::<String>::new());

    t.app.disconnect();
    assert_eq!((t.app.state(), t.app.radio(), t.app.radio_name()), (State::Offline, None, Some("Demo Radio".into())));
    assert_eq!(t.app.chats().unwrap().len(), 3);
    assert_eq!(t.app.send(Chat::Channel(0), "x"), Err(Error::NotConnected));
}

#[test]
fn direct_messages_arrive_and_get_answers() {
    let t = start(Settings::default(), vec![quiet()]);
    let alice = t.chat("Alice");
    t.app.show_chat(Some(alice)).unwrap();
    let id = t.app.send(alice, " Hello Alice ").unwrap();
    t.until("delivery", || t.message(id).status == Status::Delivered);
    let m = t.message(id);
    assert_eq!((m.text.as_str(), m.tries, m.outgoing), ("Hello Alice", 0, true));
    assert!((500..1400).contains(&m.trip_ms.unwrap()));
    t.until("the answer", || t.texts(alice).last().is_some_and(|x| x == "Got it: \"Hello Alice\" 👍"));
    assert_eq!(t.app.chats().unwrap().iter().find(|c| c.chat == alice).unwrap().unread, 0, "the chat is on screen");
    // A reaction to the answer.
    let answer = t.app.messages(alice, 1).unwrap()[0].id;
    t.app.react(answer, "❤️").unwrap();
    assert_eq!(t.app.messages(alice, 1).unwrap()[0].reactions, [("❤️".to_owned(), 1, true)]);

    // Bob needs a second try.
    let id = t.app.send(t.chat("Bob"), "Hi Bob?").unwrap();
    t.until("Bob", || t.message(id).status == Status::Delivered);
    assert_eq!(t.message(id).tries, 1);
    let e = t.app.send(alice, &"x".repeat(151)).unwrap_err().to_string();
    assert_eq!(e, "Message is too long (max 150 bytes).");
    assert!(t.app.send(t.chat("Hilltop Repeater"), "x").is_err() && t.app.send(alice, "  ").is_err());
}

#[test]
fn messages_go_out_in_order() {
    let t = start(Settings::default(), vec![quiet()]);
    let ids: Vec<_> = (0..5).map(|i| t.app.send(t.chat("Alice"), &format!("number {i}")).unwrap()).collect();
    t.until("all of them", || ids.iter().all(|i| t.message(*i).status == Status::Delivered));
    let answers = || t.texts(t.chat("Alice")).into_iter().filter(|x| x.starts_with("Got it")).collect::<Vec<_>>();
    t.until("the answers", || answers().len() == 5);
    assert_eq!(answers(), (0..5).map(|i| format!("Got it: \"number {i}\" 👍")).collect::<Vec<_>>());
}

#[test]
fn channel_messages_are_repeated_and_reacted_to() {
    let t = start(Settings::default(), vec![quiet()]);
    let id = t.app.send(Chat::Channel(1), "Testing the mesh").unwrap();
    t.until("sending", || t.message(id).status == Status::Sent);
    t.until("two repeats", || t.message(id).repeats == 2);
    let mine = || t.app.messages(Chat::Channel(1), 1).unwrap()[0].reactions.clone();
    t.until("a reaction", || mine() == [("👍".to_owned(), 1, false)]);
    t.app.react(id, "👍").unwrap();
    assert_eq!(mine(), [("👍".to_owned(), 2, true)]);
    // A slot without a channel.
    let id = t.app.send(Chat::Channel(9), "x").unwrap();
    t.until("the failure", || t.message(id).status == Status::Failed);
    assert_eq!(t.notices(), ["The radio doesn't know this contact or channel."]);
    // The name takes some of the room.
    assert_eq!(t.app.max_bytes(Chat::Channel(1)), 139 - 10 - 2);
}

#[test]
fn channels_come_and_go() {
    let t = start(Settings::default(), vec![quiet()]);
    let i = t.app.join_channel("#Hiking").unwrap();
    assert_eq!((i, t.app.join_channel("hiking").unwrap()), (2, 2));
    assert_eq!(t.app.add_public_channel(), Ok(0));
    let p = t.app.create_private_channel("My friends").unwrap();
    let find = |i: u8| t.app.channels().unwrap().into_iter().find(|c| c.channel.index == i).map(|c| c.channel);
    let secret = find(p).unwrap().secret;
    assert_eq!((find(2).unwrap().secret, find(p).unwrap().name.as_str()), (channel_secret("#hiking"), "My friends"));
    t.app.remove_channel(p).unwrap();
    assert_eq!(find(p), None);
    assert_eq!(t.app.join_channel(&text::share_channel("My friends", &secret)), Ok(p));
    assert_eq!(find(p).unwrap().secret, secret);
    assert!(t.app.join_channel("not a name!").is_err());
    // The radio has them too.
    t.app.refresh().unwrap();
    assert_eq!(t.app.channels().unwrap().len(), 4);
}

#[test]
fn contacts_can_be_changed() {
    let t = start(Settings::default(), vec![quiet()]);
    let alice = t.person("Alice");
    assert_eq!((alice.contact.hops(), alice.contact.is_flood()), (Some(1), false));
    t.app.set_favorite(alice.id, true).unwrap();
    assert_eq!(t.person("Alice").contact.flags, flags::FAVORITE);
    t.app.set_favorite(alice.id, false).unwrap();
    assert_eq!(t.person("Alice").contact.flags, 0);
    t.app.reset_path(alice.id).unwrap();
    assert!(t.person("Alice").contact.is_flood());
    t.app.remove_contact(alice.id).unwrap();
    assert_eq!(t.app.contacts().unwrap().len(), 5);
    t.app.add_from_link(&text::share_contact("Alice", &alice.contact.key, ContactType::Chat)).unwrap();
    assert_eq!(t.person("Alice").id, alice.id, "the messages with her are still there");
    assert!(t.app.add_from_link("https://example.com").is_err());
}

#[test]
fn the_radio_can_be_set_up() {
    let t = start(Settings::default(), vec![quiet()]);
    t.app.rename_radio(" Field Radio ").unwrap();
    t.app.move_radio(12.5, -45.25).unwrap();
    t.app.set_radio(869.618, 62.5, 8, 8).unwrap();
    t.app.set_tx_power(10).unwrap();
    let i = t.app.radio().unwrap().info;
    assert_eq!((i.name.as_str(), i.lat, i.lon, i.tx_power), ("Field Radio", 12.5, -45.25, 10));
    assert_eq!((i.frequency_mhz, i.bandwidth_khz, i.spreading_factor, i.coding_rate), (869.618, 62.5, 8, 8));
    assert_eq!(t.app.radio_name().as_deref(), Some("Field Radio"));
    t.app.send_advert(true).unwrap();
    assert_eq!(t.app.stats().unwrap().len(), 3);
    for bad in [t.app.rename_radio(" "), t.app.move_radio(91.0, 0.0), t.app.set_radio(20.0, 62.5, 7, 5), t.app.set_radio(910.0, 62.5, 13, 5), t.app.set_radio(910.0, 62.5, 7, 9)] {
        assert!(matches!(bad, Err(Error::Other(_))));
    }
    // It comes back after a restart, by itself.
    t.app.restart_radio().unwrap();
    t.until("the loss", || matches!(t.app.state(), State::Retrying(_)));
    t.until("ready again", || t.app.state() == State::Ready);
}

#[test]
fn a_message_cut_off_by_the_connection_goes_out_later() {
    let first = demo::Options { drop_on: Some("Are you there"), ..quiet() };
    let t = start(Settings::default(), vec![first, quiet()]);
    let id = t.app.send(t.chat("Bob"), "Are you there").unwrap();
    t.until("the loss", || t.app.state() != State::Ready);
    t.until("waiting", || t.message(id).status == Status::Waiting);
    t.until("ready again", || t.app.state() == State::Ready);
    t.until("delivery", || t.message(id).status == Status::Delivered);
}

#[test]
fn a_message_nobody_answers_fails() {
    let settings = Settings { direct_attempts: 1, flood_attempts: 0, ..Default::default() };
    let t = start(settings, vec![quiet()]);
    let id = t.app.send(t.chat("Bob"), "Hello?").unwrap();
    t.until("the only try", || t.message(id).status == Status::Sent && t.app.out_is_empty());
    // Disconnecting ends the wait for a late answer.
    t.app.disconnect();
    assert_eq!(t.message(id).status, Status::Failed);
    t.app.connect(Target::Demo);
    t.until("ready", || t.app.state() == State::Ready);
    t.app.change_settings(|s| s.direct_attempts = 2);
    t.app.send_again(id).unwrap();
    t.until("delivery", || t.message(id).status == Status::Delivered);
}

#[test]
fn a_connection_that_fails_says_why() {
    let app = App::new(Store::in_memory().unwrap(), Settings::default(), None, |_| {}, Box::new(|_| Err("No radio there.".into()))).unwrap();
    app.connect(Target::Demo);
    let end = Instant::now() + Duration::from_secs(5);
    while app.state() == State::Connecting && Instant::now() < end {
        std::thread::sleep(Duration::from_millis(5));
    }
    assert_eq!(app.state(), State::Failed("No radio there.".into()));
}

#[test]
fn a_new_node_can_be_added() {
    let t = start(Settings::default(), vec![demo::Options { chatter: true, speed: 60, ..Default::default() }]);
    t.until("Carol", || !t.app.heard_nodes().unwrap().is_empty());
    let carol = t.app.heard_nodes().unwrap()[0].clone();
    assert_eq!(carol.contact.name, "Carol");
    t.app.add_heard(carol.id).unwrap();
    assert_eq!(t.person("Carol").id, carol.id);
    assert_eq!(t.app.heard_nodes().unwrap(), []);
    // Chatter: messages come with the path they took, and adverts tell how far away their sender is.
    t.until("a path", || t.app.messages(Chat::Channel(0), 100).unwrap().iter().any(|m| m.path.as_ref().is_some_and(|p| p.len() == 1)));
    t.until("hops", || t.app.contacts().unwrap().iter().any(|p| p.advert_hops.is_some()));
}
