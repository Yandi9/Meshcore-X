//! MeshCore-X: the window, and what its buttons do.

#![windows_subsystem = "windows"]

mod view;

slint::include_modules!();

use mc_core::link::usb_ports;
use mc_core::settings::Theme as Look;
use mc_core::store::Person;
use mc_core::{App, Change, Chat, Error, Result, State, Target, text};
use meshcore::{ContactType, SelfInfo, hex};
use slint::{CloseRequestResponse, Color, ComponentHandle, Model, ModelRc, SharedString, Timer, TimerMode, VecModel};
use std::cell::{Cell, RefCell};
use std::collections::{HashMap, HashSet};
use std::path::PathBuf;
use std::rc::Rc;
use std::sync::{Arc, Mutex};
use std::time::Duration;
use view::Clock;

/// How many messages show at first, and how many more each time.
const PAGE: usize = 60;
const EMOJI: [&str; 8] = ["👍", "❤️", "😂", "🎉", "👏", "🔥", "👋", "🙏"];

/// A list on screen. Only the rows that differ are drawn anew.
struct Rows<V, S: 'static> {
    shown: RefCell<Vec<V>>,
    model: Rc<VecModel<S>>,
    make: fn(&V) -> S,
}

impl<V: PartialEq, S: Clone + 'static> Rows<V, S> {
    fn new(make: fn(&V) -> S) -> Self {
        Self { shown: RefCell::default(), model: Rc::new(VecModel::default()), make }
    }

    fn model(&self) -> ModelRc<S> {
        self.model.clone().into()
    }

    fn set(&self, new: Vec<V>) {
        let mut shown = self.shown.borrow_mut();
        for (i, v) in new.iter().enumerate() {
            match shown.get(i) {
                Some(old) if old == v => {}
                Some(_) => self.model.set_row_data(i, (self.make)(v)),
                None => self.model.push((self.make)(v)),
            }
        }
        while self.model.row_count() > new.len() {
            self.model.remove(self.model.row_count() - 1);
        }
        *shown = new;
    }
}

struct Ui {
    app: Arc<App>,
    win: AppWindow,
    chats: Rows<view::ChatView, ChatItem>,
    messages: Rows<view::MessageView, MessageItem>,
    contacts: Rows<view::ContactView, ContactItem>,
    person_facts: Rows<(String, String), Fact>,
    radio_facts: Rows<(String, String), Fact>,
    radio_stats: Rows<(String, String), Fact>,
    ports: Rows<(String, String), Port>,
    chat: Cell<Option<Chat>>,
    limit: Cell<usize>,
    drafts: RefCell<HashMap<Chat, SharedString>>,
    /// The contact in the details.
    person: Cell<i64>,
    /// The settings the fields on the radio page were filled from.
    edited: RefCell<Option<SelfInfo>>,
    active: Cell<bool>,
    notice: Timer,
    clock: Timer,
}

thread_local! {
    /// The window's thread is the only one that has it.
    static UI: RefCell<Option<Rc<Ui>>> = const { RefCell::new(None) };
}

/// Runs on the window's thread, soon.
fn on_ui(f: impl FnOnce(&Rc<Ui>) + Send + 'static) {
    let _ = slint::invoke_from_event_loop(move || {
        let ui = UI.with_borrow(Clone::clone);
        if let Some(ui) = ui {
            f(&ui);
        }
    });
}

/// Collects what changed until the window has time for it.
#[derive(Default)]
struct Changes(Mutex<(HashSet<Kind>, Vec<String>)>);

#[derive(PartialEq, Eq, Hash)]
enum Kind {
    State,
    Radio,
    Contacts,
    Chats,
    Messages(Chat),
}

impl Changes {
    fn add(self: &Arc<Self>, c: Change) {
        let mut l = self.0.lock().unwrap();
        let first = l.0.is_empty() && l.1.is_empty();
        match c {
            Change::State => drop(l.0.insert(Kind::State)),
            Change::Radio => drop(l.0.insert(Kind::Radio)),
            Change::Contacts => drop(l.0.insert(Kind::Contacts)),
            Change::Chats => drop(l.0.insert(Kind::Chats)),
            Change::Messages(c) => drop(l.0.insert(Kind::Messages(c))),
            Change::Notice(n) => l.1.push(n),
        }
        drop(l);
        if first {
            let me = self.clone();
            on_ui(move |ui| me.show(ui));
        }
    }

    fn show(&self, ui: &Rc<Ui>) {
        let (kinds, notices) = std::mem::take(&mut *self.0.lock().unwrap());
        if kinds.contains(&Kind::State) || kinds.contains(&Kind::Radio) {
            ui.show_state();
        }
        if kinds.contains(&Kind::Radio) {
            ui.show_radio();
        }
        if kinds.contains(&Kind::Contacts) {
            ui.show_contacts();
        }
        if kinds.contains(&Kind::Chats) {
            ui.show_chats();
        }
        if ui.chat.get().is_some_and(|c| kinds.contains(&Kind::Messages(c))) {
            ui.show_messages();
        }
        for n in notices {
            ui.say(&n);
        }
    }
}

fn colour(rgb: u32) -> Color {
    Color::from_argb_encoded(0xFF00_0000 | rgb)
}

fn fact(f: &(String, String)) -> Fact {
    Fact { label: (&f.0).into(), value: (&f.1).into() }
}

fn chat_item(c: &view::ChatView) -> ChatItem {
    ChatItem {
        chat: c.chat,
        name: (&c.name).into(),
        preview: (&c.preview).into(),
        time: (&c.time).into(),
        initials: (&c.initials).into(),
        icon: c.icon,
        colour: colour(c.colour),
        unread: (&c.unread).into(),
        mention: c.mention,
        muted: c.muted,
    }
}

fn message_item(m: &view::MessageView) -> MessageItem {
    let reactions: Vec<_> = m.reactions.iter().map(|(t, mine)| Reaction { text: t.into(), mine: *mine }).collect();
    MessageItem {
        id: m.id,
        day: (&m.day).into(),
        mine: m.mine,
        sender: (&m.sender).into(),
        colour: colour(m.colour),
        text: (&m.text).into(),
        info: (&m.info).into(),
        mark: m.mark,
        status: (&m.status).into(),
        repeats: m.repeats,
        mention: m.mention,
        link: (&m.link).into(),
        reactions: ModelRc::new(VecModel::from(reactions)),
    }
}

fn contact_item(c: &view::ContactView) -> ContactItem {
    ContactItem {
        id: c.id,
        name: (&c.name).into(),
        detail: (&c.detail).into(),
        when: (&c.when).into(),
        kind: c.kind,
        favorite: c.favorite,
    }
}

impl Ui {
    fn data(&self) -> Data<'_> {
        self.win.global::<Data>()
    }

    /// Shows a line for a while.
    fn say(self: &Rc<Self>, text: &str) {
        self.data().set_notice(text.into());
        let me = Rc::downgrade(self);
        self.notice.start(TimerMode::SingleShot, Duration::from_secs(6), move || {
            if let Some(me) = me.upgrade() {
                me.data().set_notice("".into());
            }
        });
    }

    /// Does something that may take a while, such as asking the radio, without holding up the window.
    fn work<T: Send + 'static>(
        self: &Rc<Self>,
        work: impl FnOnce(&Arc<App>) -> Result<T> + Send + 'static,
        done: impl FnOnce(&Rc<Self>, T) + Send + 'static,
    ) {
        self.data().set_working(true);
        let app = self.app.clone();
        std::thread::spawn(move || {
            let result = work(&app);
            on_ui(move |ui| {
                ui.data().set_working(false);
                match result {
                    Ok(v) => done(ui, v),
                    Err(e) => ui.say(&e.to_string()),
                }
            });
        });
    }

    fn check<T: Default>(self: &Rc<Self>, r: Result<T>) -> T {
        r.unwrap_or_else(|e| {
            self.say(&e.to_string());
            T::default()
        })
    }

    fn show_state(self: &Rc<Self>) {
        let (d, state, radio) = (self.data(), self.app.state(), self.app.radio());
        d.set_phase(match state {
            State::Offline => Phase::Offline,
            State::Connecting | State::Syncing(..) => Phase::Busy,
            State::Ready => Phase::Ready,
            State::Retrying(_) => Phase::Waiting,
            State::Failed(_) => Phase::Failed,
        });
        d.set_can_write(state == State::Ready);
        d.set_state(view::state(&state, self.app.target().as_ref()).into());
        d.set_radio_name(self.app.radio_name().unwrap_or_default().into());
        d.set_battery(
            radio
                .as_ref()
                .and_then(|r| r.battery_percent().map(|p| format!("{p}% · {:.2} V", f64::from(r.battery.map_or(0, |b| b.millivolts)) / 1000.0)))
                .unwrap_or_default()
                .into(),
        );
        let recent: Vec<SharedString> = self.app.settings().recent.iter().map(|t| t.describe().into()).collect();
        d.set_recent(ModelRc::new(VecModel::from(recent)));
    }

    fn show_radio(self: &Rc<Self>) {
        let (d, radio) = (self.data(), self.app.radio());
        d.set_has_radio(radio.is_some());
        let Some(r) = radio else {
            self.radio_stats.set(vec![]);
            return *self.edited.borrow_mut() = None;
        };
        d.set_max_power(r.info.max_tx_power.into());
        self.radio_facts.set(view::radio_facts(&r));
        // Only new settings go into the fields: what the user is typing stays.
        let before = self.edited.replace(Some(r.info.clone()));
        let new = |f: fn(&SelfInfo) -> String| before.as_ref().map(f) != Some(f(&r.info));
        let i = &r.info;
        if new(|i| i.name.clone()) {
            d.set_edit_name((&i.name).into());
        }
        if new(|i| format!("{} {}", i.lat, i.lon)) {
            d.set_edit_lat(format!("{}", i.lat).into());
            d.set_edit_lon(format!("{}", i.lon).into());
        }
        if new(|i| i.tx_power.to_string()) {
            d.set_edit_power(i.tx_power.to_string().into());
        }
        if new(|i| format!("{} {} {} {}", i.frequency_mhz, i.bandwidth_khz, i.spreading_factor, i.coding_rate)) {
            self.fill_radio(i.frequency_mhz, i.bandwidth_khz, i.spreading_factor, i.coding_rate);
            d.set_preset(view::preset_of(i));
        }
    }

    fn fill_radio(&self, mhz: f64, khz: f64, sf: u8, cr: u8) {
        let d = self.data();
        d.set_edit_mhz(format!("{mhz}").into());
        let nearest = |b: &(usize, &f64)| ((b.1 - khz).abs() * 1000.0) as u64;
        d.set_edit_bandwidth(view::BANDWIDTHS.iter().enumerate().min_by_key(nearest).map_or(0, |b| b.0 as i32));
        d.set_edit_spreading(i32::from(sf) - 5);
        d.set_edit_coding(i32::from(cr) - 5);
    }

    // Chats

    fn show_chats(self: &Rc<Self>) {
        let (d, clock) = (self.data(), Clock::now());
        let all = self.check(self.app.chats());
        d.set_unread(all.iter().filter(|c| !c.muted).map(|c| c.unread as i32).sum());
        let search = d.get_chat_search().trim().to_lowercase();
        let filter = d.get_chat_filter();
        let fits = |c: &&mc_core::ChatRow| {
            c.name.to_lowercase().contains(&search)
                && match filter {
                    1 => c.unread > 0,
                    2 => matches!(c.chat, Chat::Contact(_)),
                    3 => matches!(c.chat, Chat::Channel(_)),
                    _ => true,
                }
        };
        self.chats.set(all.iter().filter(fits).map(|c| view::chat(c, clock)).collect());
        // A channel that's gone (or another radio's) can't stay open.
        if let Some(c) = self.chat.get() {
            match (c, all.iter().find(|a| a.chat == c)) {
                (_, Some(a)) => d.set_chat_muted(a.muted),
                (Chat::Channel(_), None) => self.close_chat(),
                (Chat::Contact(id), None) => {
                    if !self.check(self.app.contacts()).iter().any(|p| p.id == id) {
                        self.close_chat();
                    }
                }
            }
        }
    }

    fn close_chat(self: &Rc<Self>) {
        self.keep_draft();
        self.chat.set(None);
        self.data().set_chat_open(false);
        self.on_screen();
    }

    /// Tells the app which chat the user is looking at.
    fn on_screen(self: &Rc<Self>) {
        let seen = self.chat.get().filter(|_| self.active.get() && self.data().get_page() == 0);
        self.check(self.app.show_chat(seen));
    }

    fn keep_draft(&self) {
        if let Some(c) = self.chat.get() {
            self.drafts.borrow_mut().insert(c, self.data().get_draft());
        }
    }

    /// Fills the text field and puts the cursor at the end.
    fn put_draft(&self, text: SharedString) {
        let d = self.data();
        d.set_draft_bytes(text.len() as i32);
        d.set_draft(text);
        d.set_draft_put(d.get_draft_put().wrapping_add(1));
    }

    fn open_chat(self: &Rc<Self>, chat: Chat) {
        let d = self.data();
        if self.chat.get() == Some(chat) {
            return;
        }
        let (name, detail, public) = match chat {
            Chat::Contact(id) => {
                let Some(p) = self.check(self.app.contact(id)) else { return };
                (view::name_of(&p.contact), view::contact(&p, Clock::now()).detail, false)
            }
            Chat::Channel(i) => {
                let Some(c) = self.check(self.app.channels()).into_iter().find(|c| c.channel.index == i) else { return };
                let public = c.channel.secret == meshcore::PUBLIC_CHANNEL_SECRET;
                let kind = if public { "Public channel" } else if c.channel.name.starts_with('#') { "Open to all who know its name" } else { "Private channel" };
                (if c.channel.name.is_empty() { format!("Channel {i}") } else { c.channel.name }, format!("{kind} · slot {i}"), public)
            }
        };
        self.keep_draft();
        self.chat.set(Some(chat));
        self.limit.set(PAGE);
        let (initials, icon, rgb) = view::picture(chat, &name, public);
        d.set_chat_name(name.into());
        d.set_chat_detail(detail.into());
        d.set_chat_initials(initials.into());
        d.set_chat_icon(icon);
        d.set_chat_colour(colour(rgb));
        d.set_chat_is_channel(matches!(chat, Chat::Channel(_)));
        let draft = self.drafts.borrow().get(&chat).cloned().unwrap_or_default();
        self.put_draft(draft);
        self.show_messages();
        d.set_chat(view::chat_number(chat));
        d.set_chat_open(true);
        self.on_screen();
    }

    fn show_messages(self: &Rc<Self>) {
        let Some(chat) = self.chat.get() else { return };
        let limit = self.limit.get();
        // One more tells whether there are earlier ones.
        let mut list = self.check(self.app.messages(chat, limit + 1));
        self.data().set_has_earlier(list.len() > limit);
        if list.len() > limit {
            list.remove(0);
        }
        self.messages.set(view::messages(&list, Clock::now()));
    }

    // Contacts

    fn show_contacts(self: &Rc<Self>) {
        let (d, clock) = (self.data(), Clock::now());
        let known = self.check(self.app.contacts());
        let filter = d.get_contact_filter();
        let search = d.get_contact_search().trim().to_lowercase();
        let heard = self.check(self.app.heard_nodes());
        let fits = |p: &&Person| {
            let kind = p.contact.kind();
            let kind_fits = match filter {
                1 => kind == ContactType::Chat,
                2 => kind == ContactType::Repeater,
                3 => matches!(kind, ContactType::Room | ContactType::Sensor),
                4 => p.contact.flags & meshcore::flags::FAVORITE != 0,
                _ => true,
            };
            kind_fits && (p.contact.name.to_lowercase().contains(&search) || hex(&p.contact.key).starts_with(&search))
        };
        let mut list: Vec<&Person> = if filter == 5 { &heard } else { &known }.iter().filter(fits).collect();
        list.sort_by_key(|p| (std::cmp::Reverse(view::last_heard(p, clock)), p.id));
        self.contacts.set(list.into_iter().map(|p| view::contact(p, clock)).collect());
        let room = self.app.radio().map_or(0, |r| r.device.max_contacts);
        d.set_contacts_count(
            match room {
                0 => format!("{} contacts", known.len()),
                n => format!("{} of {n} on the radio", known.len()),
            }
            .into(),
        );
        let id = self.person.get();
        let person = known.iter().find(|p| p.id == id).map(|p| (p, false)).or_else(|| heard.iter().find(|p| p.id == id).map(|p| (p, true)));
        match person {
            Some((p, only_heard)) => {
                let me = self.app.radio().map(|r| r.info);
                d.set_person(contact_item(&view::contact(p, clock)));
                d.set_person_heard_only(only_heard);
                self.person_facts.set(view::contact_facts(p, &known, me.as_ref(), clock));
                d.set_contact(id as i32);
            }
            None => {
                self.person.set(0);
                d.set_contact(0);
            }
        }
    }

    fn copy(self: &Rc<Self>, text: &str, said: &str) {
        self.win.invoke_copy(text.into());
        self.say(said);
    }

    fn settings_to_screen(&self) {
        let (d, s) = (self.data(), self.app.settings());
        d.set_theme(match s.theme {
            Look::System => 0,
            Look::Light => 1,
            Look::Dark => 2,
        });
        d.set_connect_at_start(s.connect_at_start);
        d.set_reconnect(s.reconnect);
        d.set_direct_attempts(s.direct_attempts.into());
        d.set_flood_attempts(s.flood_attempts.into());
        self.apply_look(s.theme);
    }

    fn apply_look(&self, l: Look) {
        use slint::language::ColorScheme;
        self.win.global::<Palette>().set_color_scheme(match l {
            Look::System => ColorScheme::Unknown,
            Look::Light => ColorScheme::Light,
            Look::Dark => ColorScheme::Dark,
        });
    }

    fn connect(self: &Rc<Self>, t: Target) {
        self.app.connect(t);
    }

    /// Fills everything once.
    fn show_all(self: &Rc<Self>) {
        self.show_state();
        self.show_radio();
        self.show_contacts();
        self.show_chats();
    }
}

/// Connects every callback of the screens.
fn wire(ui: &Rc<Ui>) {
    let d = ui.data();
    /// `on!(name |ui, args| body)`: the callback `name`, with the window at hand.
    macro_rules! on {
        ($name:ident |$u:ident $(, $a:pat_param)*| $body:expr) => {{
            let weak = Rc::downgrade(ui);
            d.$name(move |$($a),*| {
                let $u = weak.upgrade().expect("the window is open while its buttons work");
                $body
            });
        }};
    }

    on!(on_connect_usb |u, port| u.connect(Target::Usb(port.into())));
    on!(on_connect_wifi |u, address| Target::wifi(&address).map(|t| u.connect(t)).is_some());
    on!(on_connect_demo |u| u.connect(Target::Demo));
    on!(on_connect_recent |u, i| {
        if let Some(t) = u.app.settings().recent.get(i as usize) {
            u.connect(t.clone());
        }
    });
    on!(on_disconnect |u| u.app.disconnect());
    on!(on_look_for_ports |_u| {
        // Windows can take a moment to list them.
        std::thread::spawn(|| {
            let ports = usb_ports();
            on_ui(move |ui| ui.ports.set(ports));
        });
    });

    on!(on_filter_chats |u| u.show_chats());
    on!(on_open_chat |u, c| u.open_chat(view::chat_from(c)));
    on!(on_close_chat |u| u.close_chat());
    on!(on_send |u, text| {
        let Some(chat) = u.chat.get() else { return };
        match u.app.send(chat, &text) {
            Ok(_) => u.data().set_draft("".into()),
            Err(e) => u.say(&e.to_string()),
        }
    });
    on!(on_room_left |u, text, _chat| u.chat.get().map_or(0, |c| u.app.max_bytes(c) as i32 - text.trim().len() as i32));
    on!(on_show_earlier |u| {
        u.limit.set(u.limit.get() + PAGE);
        u.show_messages();
    });
    on!(on_react |u, id, emoji| u.work(move |a| a.react(id.into(), &emoji), |_, ()| {}));
    on!(on_reply |u, id| {
        let Some(m) = u.check(u.app.message(id.into())) else { return };
        let to = match (&m.sender, m.outgoing, m.chat) {
            (_, true, _) => u.app.radio_name(),
            (Some(s), ..) => Some(s.clone()),
            (None, _, Chat::Contact(id)) => u.check(u.app.contact(id)).map(|p| p.contact.name),
            _ => None,
        };
        let start = text::reply_prefix(&to.unwrap_or_default(), &m.text);
        let draft = format!("{start}{}", u.data().get_draft());
        u.put_draft(draft.into());
    });
    on!(on_send_again |u, id| u.check(u.app.send_again(id.into())));
    on!(on_delete_message |u, id| u.check(u.app.delete_message(id.into())));
    on!(on_copy_message |u, id| {
        if let Some(m) = u.check(u.app.message(id.into())) {
            u.copy(&text::readable(&m.text), "Message copied.");
        }
    });
    on!(on_open_link |u, url| {
        // Links come from strangers: nothing but web pages is opened.
        if (url.starts_with("https://") || url.starts_with("http://")) && open::that_detached(url.as_str()).is_err() {
            u.say("The link couldn't be opened.");
        }
    });
    on!(on_mute_chat |u, muted| {
        if let Some(c) = u.chat.get() {
            u.check(u.app.set_muted(c, muted));
        }
    });
    on!(on_share_chat |u| match u.chat.get() {
        Some(Chat::Channel(i)) => {
            if let Some(c) = u.check(u.app.channels()).into_iter().find(|c| c.channel.index == i) {
                u.copy(&text::share_channel(&c.channel.name, &c.channel.secret), "Link copied. Whoever has it can read and write on this channel.");
            }
        }
        Some(Chat::Contact(id)) => share_contact(&u, id),
        None => {}
    });
    on!(on_remove_channel |u| {
        if let Some(Chat::Channel(i)) = u.chat.get() {
            u.work(move |a| a.remove_channel(i), |_, ()| {});
        }
    });
    on!(on_add_channel |u, kind, input| u.work(
        move |a| match kind {
            0 => a.join_channel(&input),
            1 => a.create_private_channel(&input),
            _ => a.add_public_channel(),
        },
        |u, index| u.open_chat(Chat::Channel(index)),
    ));

    on!(on_filter_contacts |u| u.show_contacts());
    on!(on_show_contact |u, id| {
        u.person.set(id.into());
        u.show_contacts();
    });
    on!(on_message_contact |u| {
        let id = u.person.get();
        u.data().set_page(0);
        u.open_chat(Chat::Contact(id));
    });
    on!(on_favorite_contact |u, on| {
        let id = u.person.get();
        u.work(move |a| a.set_favorite(id, on), |_, ()| {});
    });
    on!(on_reset_path |u| {
        let id = u.person.get();
        u.work(move |a| a.reset_path(id), |u, ()| u.say("The next message finds a new path."));
    });
    on!(on_share_contact |u| share_contact(&u, u.person.get()));
    on!(on_remove_contact |u| {
        let id = u.person.get();
        u.work(move |a| a.remove_contact(id), |_, ()| {});
    });
    on!(on_add_contact |u| {
        let id = u.person.get();
        u.work(move |a| a.add_heard(id), |u, ()| u.say("Added to your contacts."));
    });
    on!(on_add_contact_link |u, link| u.work(move |a| a.add_from_link(&link), |u, ()| u.say("Added to your contacts.")));
    on!(on_refresh_contacts |u| u.work(|a| a.refresh(), |u, ()| u.say("Contacts and channels are up to date.")));

    on!(on_save_name |u| {
        let name = u.data().get_edit_name();
        u.work(move |a| a.rename_radio(&name), |u, ()| u.say("Name saved."));
    });
    on!(on_save_place |u| {
        let (lat, lon) = (number(&u.data().get_edit_lat()), number(&u.data().get_edit_lon()));
        let (Some(lat), Some(lon)) = (lat, lon) else { return u.say("Latitude and longitude are numbers, such as 40.7128 and -74.006.") };
        u.work(move |a| a.move_radio(lat, lon), |u, ()| u.say("Location saved."));
    });
    on!(on_pick_preset |u, i| {
        if let Some(p) = (i as usize).checked_sub(1).and_then(|i| view::PRESETS.get(i)) {
            u.fill_radio(p.mhz, p.khz, p.sf, p.cr);
        }
    });
    on!(on_save_radio |u| {
        let d = u.data();
        let Some(mhz) = number(&d.get_edit_mhz()) else { return u.say("The frequency is a number in MHz, such as 910.525.") };
        let Ok(dbm) = d.get_edit_power().trim().parse::<i8>() else { return u.say("The transmit power is a whole number.") };
        if i32::from(dbm) > d.get_max_power() {
            return u.say(&format!("This radio can send with {} dBm at most.", d.get_max_power()));
        }
        let khz = view::BANDWIDTHS[(d.get_edit_bandwidth() as usize).min(view::BANDWIDTHS.len() - 1)];
        let (sf, cr) = (d.get_edit_spreading() as u8 + 5, d.get_edit_coding() as u8 + 5);
        let before = u.app.radio().map(|r| r.info);
        u.work(
            move |a| {
                let Some(b) = before else { return Err(Error::NotConnected) };
                // The radio's own bandwidth may be a little off the rounded one in the list.
                let khz = if (b.bandwidth_khz - khz).abs() < 0.1 { b.bandwidth_khz } else { khz };
                if (b.frequency_mhz, b.bandwidth_khz, b.spreading_factor, b.coding_rate) != (mhz, khz, sf, cr) {
                    a.set_radio(mhz, khz, sf, cr)?;
                }
                if b.tx_power != dbm {
                    a.set_tx_power(dbm)?;
                }
                Ok(a.radio().map(|r| r.info))
            },
            |u, now| {
                u.data().set_preset(now.as_ref().map_or(0, view::preset_of));
                u.say("The radio has the new settings.");
            },
        );
    });
    on!(on_send_advert |u, everyone| u.work(move |a| a.send_advert(everyone), |u, ()| u.say("Advert sent.")));
    on!(on_read_stats |u| u.work(|a| a.stats(), |u, s| u.radio_stats.set(view::stats(&s))));
    on!(on_restart_radio |u| u.work(|a| a.restart_radio(), |_, ()| {}));
    on!(on_copy_key |u| {
        if let Some(r) = u.app.radio() {
            u.copy(&hex(&r.info.key).to_uppercase(), "Public key copied.");
        }
    });

    on!(on_settings_changed |u| {
        let d = u.data();
        let theme = [Look::System, Look::Light, Look::Dark][d.get_theme().clamp(0, 2) as usize];
        u.app.change_settings(|s| {
            s.theme = theme;
            s.connect_at_start = d.get_connect_at_start();
            s.reconnect = d.get_reconnect();
            s.direct_attempts = d.get_direct_attempts().clamp(1, 4) as u8;
            s.flood_attempts = d.get_flood_attempts().clamp(0, 4) as u8;
        });
        u.apply_look(theme);
    });
    on!(on_page_changed |u| u.on_screen());
}

fn number(s: &str) -> Option<f64> {
    s.trim().replace(',', ".").parse().ok().filter(|n: &f64| n.is_finite())
}

fn share_contact(u: &Rc<Ui>, id: i64) {
    if let Some(p) = u.check(u.app.contact(id)) {
        u.copy(&text::share_contact(&p.contact.name, &p.contact.key, p.contact.kind()), "Contact link copied.");
    }
}

/// Its own folder, apart from the C# app's.
fn data_folder() -> PathBuf {
    let base = if cfg!(windows) { std::env::var_os("APPDATA").map(PathBuf::from) } else { std::env::var_os("HOME").map(|h| PathBuf::from(h).join(".local/share")) };
    base.unwrap_or_default().join("MeshCore-X Rust")
}

/// Leaves a note about a crash, which a window app can't print anywhere.
fn note_crashes(folder: PathBuf) {
    let usual = std::panic::take_hook();
    std::panic::set_hook(Box::new(move |p| {
        let _ = std::fs::write(folder.join("crash.txt"), format!("MeshCore-X {} (Rust)\n{p}\n", env!("CARGO_PKG_VERSION")));
        usual(p);
    }));
}

fn main() -> std::result::Result<(), Box<dyn std::error::Error>> {
    let mut args = std::env::args().skip(1);
    let (mut folder, mut demo) = (data_folder(), false);
    while let Some(a) = args.next() {
        match a.as_str() {
            // For trying things without touching what's saved.
            "--data" => folder = args.next().ok_or("--data needs a folder")?.into(),
            "--demo" => demo = true,
            _ => return Err(format!("Unknown option {a}. There are --data FOLDER and --demo.").into()),
        }
    }
    let changes = Arc::new(Changes::default());
    let c = changes.clone();
    let app = App::open(&folder, move |change| c.add(change))?;
    note_crashes(folder);

    let ui = Rc::new(Ui {
        app: app.clone(),
        win: AppWindow::new()?,
        chats: Rows::new(chat_item),
        messages: Rows::new(message_item),
        contacts: Rows::new(contact_item),
        person_facts: Rows::new(fact),
        radio_facts: Rows::new(fact),
        radio_stats: Rows::new(fact),
        ports: Rows::new(|p| Port { name: (&p.0).into(), detail: (&p.1).into() }),
        chat: Cell::new(None),
        limit: Cell::new(PAGE),
        drafts: RefCell::default(),
        person: Cell::new(0),
        edited: RefCell::new(None),
        active: Cell::new(true),
        notice: Timer::default(),
        clock: Timer::default(),
    });
    UI.set(Some(ui.clone()));
    let d = ui.data();
    d.set_chats(ui.chats.model());
    d.set_messages(ui.messages.model());
    d.set_contacts(ui.contacts.model());
    d.set_person_facts(ui.person_facts.model());
    d.set_radio_facts(ui.radio_facts.model());
    d.set_radio_stats(ui.radio_stats.model());
    d.set_ports(ui.ports.model());
    let names = |n: Vec<SharedString>| ModelRc::new(VecModel::from(n));
    d.set_emoji(names(EMOJI.iter().map(|e| (*e).into()).collect()));
    d.set_presets(names(std::iter::once("Own settings").chain(view::PRESETS.iter().map(|p| p.name)).map(Into::into).collect()));
    d.set_bandwidths(names(view::BANDWIDTHS.iter().map(|b| b.to_string().into()).collect()));
    d.set_version(format!("{} (Rust)", env!("CARGO_PKG_VERSION")).into());
    wire(&ui);
    ui.settings_to_screen();
    ui.show_all();

    // Messages that come while the window is in the background stay unread.
    {
        use slint::winit_030::{EventResult, WinitWindowAccessor, winit::event::WindowEvent};
        let weak = Rc::downgrade(&ui);
        ui.win.window().on_winit_window_event(move |_, e| {
            if let (WindowEvent::Focused(active), Some(u)) = (e, weak.upgrade()) {
                u.active.set(*active);
                u.on_screen();
            }
            EventResult::Propagate
        });
    }
    // "5 min ago" gets older by itself.
    let weak = Rc::downgrade(&ui);
    ui.clock.start(TimerMode::Repeated, Duration::from_secs(60), move || {
        if let Some(u) = weak.upgrade() {
            u.show_contacts();
            u.show_chats();
        }
    });
    let a = app.clone();
    ui.win.window().on_close_requested(move || {
        a.disconnect();
        CloseRequestResponse::HideWindow
    });

    let s = app.settings();
    if demo {
        app.connect(Target::Demo);
    } else if let Some(t) = s.recent.first().filter(|t| s.connect_at_start && **t != Target::Demo) {
        app.connect(t.clone());
    }
    ui.win.run()?;
    UI.set(None);
    Ok(())
}
