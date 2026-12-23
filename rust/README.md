# MeshCore-X in Rust (preview)

A second MeshCore-X, written in Rust with [Slint](https://slint.dev) for the windows. It's a first version next to the
[C# app](../README.md), not a replacement for it yet. It keeps its data in its own folder (`%APPDATA%\MeshCore-X Rust`), so
both can be installed. Only one of them can use a radio at a time.

## What works

- Connections over USB and WiFi, and a built-in demo radio. A lost connection comes back by itself.
- Chats: channels and direct messages, delivery checks and retries, reactions (also those of MeshCore Open), replies,
  mentions, unread counts, drafts, how often repeaters passed your message on.
- Channels: join `#name` channels or a link, create private ones, share, mute, remove.
- Contacts: search, filters, favorites, path, distance, grid square, reset path, add, share, remove, and nodes your radio
  heard but hasn't added.
- Radio: name, location, adverts, presets, frequency, bandwidth, spreading factor, coding rate, power, reception numbers,
  restart.
- Light and dark.

## What the C# app has and this one doesn't

Bluetooth, notifications and sounds, the map and Live Map, rooms, repeater management and remote commands, telemetry, the
tools (RX log, trace path, line of sight, noise floor …), pictures and tunes, message search, channel regions, backup and
import, other languages, widgets.

## Build it

With [Rust](https://rustup.rs) 1.96 or newer, and on Windows the Visual Studio build tools:

```
cd rust
cargo run --release -p meshcore-x
cargo test
```

`--demo` starts with the demo radio, `--data FOLDER` keeps the data in another folder. `--no-default-features` builds a
version that draws without the graphics card and needs less memory.

## How it's made

| Folder | What's in it |
| --- | --- |
| `crates/meshcore` | The radio protocol: frames, packets, encryption, sensor data. No input or output. |
| `crates/core` | The app without windows: connections, sync, sending and receiving, storage (SQLite), demo radio. |
| `crates/app` | The windows (`ui/*.slint`) and what their buttons do. |
| `tools/golden` | Makes the reference results from the C# code that the protocol tests compare with. |

License: GPL-3.0, like the rest of this repository. Slint is used under its GPL-3.0 option.
