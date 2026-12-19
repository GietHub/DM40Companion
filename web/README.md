# DM40 Companion – web

The browser version of DM40 Companion: a live copy of the Alientek DM40
screen with a clearly audible, configurable beep in continuity mode. Same
screen and functions as the Windows app, running in Chrome or Edge over Web
Serial. TypeScript, no framework, built with Vite (~13 kB of script, gzipped).

## Run

```sh
npm install
npm run dev      # http://localhost:5173 (add ?demo to start in the demo)
npm test         # vitest
npm run build    # static site in dist/
```

Web Serial needs Chrome or Edge on a computer and a secure context
(`localhost` or https). The demo works in any browser.

On Windows, run the tests from a path with an upper-case drive letter
(`C:\…`): from `c:\…` vitest loads itself twice and every suite fails with
"failed to find the current suite".

## Connecting the meter

Pair the meter in the system's Bluetooth settings (`C-0-ATK-DM40-…`), put it
on its multimeter page, then click **Choose port…** and pick its port.
Windows makes two COM ports for it; only the outgoing one answers. The port
is remembered: on the next visit the page connects by itself.

Browsers only play sound after a click or key press on the page; until then
the screen shows a yellow "Sound is off" notice.

## Compared with the Windows app

| Windows app | Web |
| --- | --- |
| Finds the port by its Bluetooth name | The user picks the port once; it is remembered |
| Screen only (no title bar) | Screen only = full screen (F, double-click) |
| Always on top | Pop-out window that stays on top (P, Document Picture-in-Picture) |
| WASAPI beep on the connection thread | Web Audio, switched on the audio clock |
| Settings in `%LOCALAPPDATA%` | Settings in the browser (localStorage) |
| Windows colour dialog | The browser's colour picker |

Readings and beeps continue while the tab is in the background: the next
request goes out as soon as an answer arrives (no timers), and the beep is
scheduled on the audio clock. The log notes how many readings arrived while
the page was hidden.

The page is installable (manifest + service worker), so it can run in its
own window and offline.

## Layout

- `src/host.ts` – `MeterHost`: what the screen needs from the meter side.
  `BrowserHost` uses Web Serial and Web Audio. The Windows app can later show
  this same UI in WebView2 with a host that forwards its C# connection and
  WASAPI beep (auto port, lowest latency).
- `src/main.ts` – the window: screen, records, chart, side pane, keys, menu,
  full screen and pop-out.
- `src/protocol.ts`, `chart.ts`, `beep.ts`, `connection.ts`, `fakemeter.ts`,
  `settings.ts` – ports of `Dm40Protocol.cs`, `ChartModel.cs` + `ChartView.cs`,
  `BeepEngine.cs`, `MeterConnection.cs`, `FakeMeter.cs`, `AppSettings.cs`.
  Keep them in step; the tests use the same frames as the C# tests.
- `src/transport.ts` – Web Serial.
- `public/` – manifest, service worker, icon.
