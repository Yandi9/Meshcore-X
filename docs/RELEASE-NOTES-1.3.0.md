# MeshCore for Windows 1.3.0

Brings the Windows app up to date with **MeshCore One 1.9.0** (the previous release followed 1.7.1), so it covers MeshCore One 1.8.0 and 1.9.0.

## What's new

- **Pictures over the mesh**: open **+ ▸ Pixel Paint** to draw a small picture that fits in one packet, or paste an MCOimg picture's text. Channels carry them as data (this needs radio firmware 1.15 or later); direct messages and rooms carry them as text.
- **Tunes over the mesh**: meshseq tunes show as a small player in the chat. Paste a tune's text to listen to it and send it.
- **Live Map** (Tools ▸ Live Map): watch packets cross the mesh as your radio hears them, or replay them on a timeline. Pick a packet to see every way it came. Places the app isn't sure of are marked. Sounds are optional.
- **Watchlist**: add repeaters and companions to see their battery and firmware at the top of Contacts. Refresh them all, or only the ones that failed.
- **Search**: search all chats from the Chats page, or one chat with **Ctrl+F**.
- **Quick replies and quick messages** (Settings ▸ Chats ▸ Quick replies): ready-made texts that fill in the path, signal, time, battery, grid square and more.
- **Message actions**: right-click a message, or press and hold it, for reactions, quick replies and all its actions in one panel. You can now react to room posts too.
- **Sharing permissions** (Radio page): choose who can request your battery, location and sensor readings: nobody, the contacts you pick, or everyone.
- **RX Log**: search by text, channel, hash or node; filter by packet type; show each packet once; see its details beside the list. The list no longer scrolls away while you read.
- **Maidenhead grid** on the map.
- **Spruce**, a second colour theme (Settings ▸ General).
- **Low battery warning** at a level you choose, and again at 5% (Settings ▸ Notifications).
- **Mentions only** in a channel's right-click menu.
- **Message details** show when a message was sent without a region.
- **CLI** completion for firmware 1.19.

## Improvements and fixes

- **Much lower CPU use when idle** ([#1](https://github.com/Yandi9/Meshcore-X/issues/1)): after the first sync the app redrew its window all the time, even when disconnected.
- Sign-in to repeaters waits up to 40 seconds (was 20).
- Requests to remote nodes no longer get in each other's way, and a contact isn't left on flood routing when a request fails.
- The map ignores pins that are far away from all others when it frames everything.
- Current readings of sensors that measure both directions show as negative instead of about 65.5 A.
- Packets of channels you just added or changed are decrypted in the RX log right after connecting.
- Coordinates copied from Apple Maps get a map preview.
- MECP messages: numbers next to each other and all valid formats are read correctly (MECP 1.4.1).

## Your data

The database is updated once when you first start 1.3.0 (schema v4). Chats, contacts and settings are kept. Make a backup before updating if you might want to go back to 1.2.0.

## Not ported

Live Activities, VoiceOver, iPhone and iPad layouts, App Store purchases and iOS background behaviour have no Windows equivalent. In MeshCore One Spruce is one of several themes; the Windows app has MeshCore and Spruce, and *Chat looks* for everything else.
