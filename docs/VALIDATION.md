# Version 1.3.0 validation

Prepared 2026-12-22 with .NET SDK 10.0.405 / .NET 10.0.16. This release updates the app from MeshCore One 1.7.1 to 1.9.0 (upstream commit afbd9d9a) and so covers MeshCore One 1.8.0 and 1.9.0.

## Results

- **Builds** (self-contained Release, single-file, ReadyToRun), cross-built on Linux:
  - Windows x64: succeeded.
  - Windows ARM64: succeeded.
  - Cross-platform `net10.0` build: succeeded.
  - An unpacked x64 build without the Windows-only services was started under Wine 9: it started and opened its window and tray icon. The packaged Windows executables were not started on Windows.
  - One existing compiler warning remains (MVVMTK0034 in the welcome guide); it has no effect.
- **Protocol tests** (`tests/MeshCore.Tests`): 185 passed, 0 failed (176 from 1.2.0, 9 new: one remote request at a time with yours first, sign-in timeouts, signed current readings, reading channel data).
- **Application tests** (`tests/MC1.Core.Tests`): 363 passed, 0 failed (286 from 1.2.0, 77 new). They run end to end against the simulated radio. The new tests cover:
  - MCOimg pictures (v3 and v4) and their text against the upstream fixtures;
  - meshseq tunes against upstream's test vectors and its reference sound measurements;
  - pictures and tunes sent and received as channel data and as text, repeats, damaged packets, and radios with older firmware;
  - room reactions, search, quick replies and their variables, the Watchlist, telemetry sharing, battery warnings, grid squares, map framing, RX log search and filters, Live Map routes and replay;
  - MECP against the protocol's own test suite, coordinates as map apps write them, CLI completion for firmware 1.19;
  - moving a 1.2.0 database to schema v4, and backups with the Watchlist and quick replies.
- **Headless screenshot harness** (`tests/MC1.Windows.Screens`): all 101 screens in English (dark) with the text-overflow check, and the new screens also in light and in German. No exceptions. The only text that doesn't fit is the RX log's packet details, which scroll. The screens were reviewed by eye.
- **Idle CPU use** (issue #1), measured on a virtual screen with software drawing, as a share of one CPU core. After the sync bar was shown for 3 seconds, 1.2.0 stayed at about 42% (about 60% in a bigger window, 23% in a smaller one, 2-4% minimised) and 1.3.0 is at 0-1%. The x64 Windows build under Wine went from about 47 drawn frames a second to none. Not measured on a Windows PC.
- **Translations**: 252 new strings in each of German, Spanish, French, Italian, Dutch, Polish and Portuguese; many come from MeshCore One's own translations, the rest were written for this release. No keys are missing.
- **Data and privacy**:
  - 1.2.0 databases are updated in place to schema v4; existing data is kept. Going back to 1.2.0 with an updated database wasn't tested, so make a backup first if you might want to.
  - Link previews don't fetch addresses in private networks.

## Not covered here — check before calling it stable

Everything new was tested against the simulated radio only. Check on real hardware:

- a picture and a tune sent to and from MeshCore One in a channel (firmware 1.15 or later) and in a direct message;
- playing a tune, and the Live Map's sounds, on a Windows PC: sound output was tested with a silent stand-in;
- the Watchlist, sign-in and remote commands over several hops;
- the Live Map and RX log on a busy mesh for some hours;
- reactions in a real room server, together with MeshCore One;
- sharing permissions set in the app and read back in MeshCore One;
- restoring a backup from MeshCore One 1.9.0;
- Bluetooth, USB and WiFi connections, and the x64 build on Intel/AMD hardware;
- the widget alongside 1.3.0.

The widget MSIX packages are the same signed version 1.2.0.0 packages as in 1.0.0 to 1.2.0, with their matching public certificate and Microsoft Windows App Runtime 2.5.1.0. No signing private key is distributed.
