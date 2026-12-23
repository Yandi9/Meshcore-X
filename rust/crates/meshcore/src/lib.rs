//! The MeshCore companion radio protocol.
//!
//! A port of `src/MeshCore` (C#), which is itself a port of the Swift MeshCore library. Nothing here does I/O: bytes go
//! in, commands and events come out.

pub mod build;
pub mod bytes;
pub mod codes;
pub mod crypto;
pub mod event;
pub mod frame;
pub mod lpp;
pub mod model;
pub mod parse;
pub mod path;
pub mod rxlog;

pub use codes::*;
pub use event::Event;
pub use model::*;
pub use bytes::{from_hex, hex, utf8_prefix};
pub use parse::parse;
pub use path::{FLOOD, PathLen};
pub use rxlog::Packet;
