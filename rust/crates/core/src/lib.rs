//! The app without its windows: the connection to a radio, sync, messages and storage.

mod app;
pub mod battery;
pub mod demo;
mod error;
pub mod link;
mod messages;
pub mod reactions;
pub mod session;
pub mod settings;
pub mod store;
pub mod text;

pub use app::{App, Change, Radio, State};
pub use error::{Error, Result};
pub use link::Target;
pub use messages::{MAX_DIRECT_BYTES, max_channel_bytes};
pub use store::{Chat, ChatRow, Message, Person, Room, Status};
