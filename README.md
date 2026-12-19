# DM40 Companion

Shows a live copy of the **Alientek DM40** multimeter screen over Bluetooth,
with a clearly audible, configurable continuity beep (pitch, waveform and
volume) and a visual signal. Available as a Windows app and as a web app.

**[Try the web version in your browser](https://giethub.github.io/DM40Companion/)**:
no installation, the demo works without a meter.

What's new in each version: [CHANGELOG.md](CHANGELOG.md).

![The app in screen-only mode (demo), stepping through volts, amps, ohms, capacitance, continuity (beeping on a short) and frequency](docs/demo.gif)

## Web version

Open **<https://giethub.github.io/DM40Companion/>** in Chrome or Edge on a
computer. It has the same screen and functions as the Windows app and talks to
the meter over Web Serial. Add `?demo` to the address to start in the demo
(that works in any browser).

- Pair the meter first (see [Use](#use)), then click **Choose port…** and pick
  the meter's port. On Windows the meter has two COM ports; only the outgoing
  one answers. The page remembers the port and connects by itself next time.
- Browsers play sound only after a click or key press on the page: click the
  screen once (a yellow notice says so).
- Readings and beeps continue while the tab is in the background.
- Screen only is full screen (**F** or a double-click), always on top is a
  small pop-out window (**P**). The page can be installed as an app from the
  browser's address bar and then also works offline.
- Settings are kept in the browser.

Compared with the Windows app, the web version cannot find the meter's port
by its Bluetooth name (you pick it once) and the beep goes through the
browser's audio. Details and how to build it: [web/README.md](web/README.md).

## Windows app

### Download

Get `DM40Companion-<version>-win-x64.zip` from the
[latest release](https://github.com/GietHub/DM40Companion/releases/latest),
unzip it and run `DM40Companion.exe`. No installation and no .NET needed.

The exe is not code-signed, so on the first start Windows SmartScreen may
say *Windows protected your PC*: click **More info**, then **Run anyway**.

### Features

- Live meter screen: main reading, small readouts, chart, MIN/MAX, REL,
  battery and Bluetooth status. It scales with the window.
- Continuity beep generated on the PC (WASAPI, about 20 ms buffer). You can set
  the pitch (default 1000 Hz), waveform, volume, threshold (default < 67 Ω)
  and how long the beep lasts after contact ends. Optionally the pitch rises as the resistance falls, and the
  app can also beep on a short in diode mode.
- Visual signal on a beep: green digits, a SHORT band and, optionally, a
  flashing window in a colour of your choice.
- Control the meter from the screen: the function keys, RUN/HOLD, REL and the
  chart time scale.
- Finds the meter's Bluetooth COM port by itself and reconnects quickly when
  the meter comes back to the multimeter page.
- Screen only: a small window with just the meter screen, no title bar,
  optionally always on top.
- Demo with a simulated meter, to try the app without a DM40.
- Built-in help (**F1**) with short notes on the screen, the keys and
  connecting, and an About tab with the version and credits.

### Requirements

- Windows 10 or 11.
- An Alientek DM40 with Bluetooth, on the **original Alientek firmware** (tested
  with V2.6). Firmware with the same phone-app protocol (for example
  [opendm40](https://github.com/opendm40/opendm40)) should also work.
- To build it yourself: the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

### Use

1. Pair the meter in Windows: **Settings > Bluetooth & devices > Add device**,
   and pick **C-0-ATK-DM40-…** (the classic Bluetooth name). The name
   *DM40A* is the BLE name for the phone app; it does not work here.
2. Put the meter on its multimeter page and close the phone app. The meter
   accepts only one Bluetooth connection at a time.
3. Start the app. It shows *Looking for the meter…* until the meter answers,
   which can take a few seconds, and remembers the port that worked. From
   there you can also open the connection settings or try the demo.

On the screen:

- **Function keys** (bottom): switch the meter's function. Press again to switch
  between DC and AC, diode and continuity, or Hz and °C.
- **RUN/HOLD** and **REL**: switch HOLD and REL on the meter.
- **Time scale** (left of the chart): 160 / 320 / 640 mS per division.
- **Main reading**: click to store the value in one of the 5 slots below it. Hold
  for 1 second to clear the slots.
- **Bluetooth icon**: blue while readings arrive. Click it for the connection
  status, the port and the log.
- **Speaker icon** or **M**: switches the app's sound on or off.
- **Gear icon**: opens the settings (Sound, Connection). **Question mark** or
  **F1**: opens the help. **Esc** closes the pane.
- **Arrows icon**, **F11** or a double-click on the screen: switches between the
  normal window and *screen only* (no title bar). In screen only you drag the
  window by the screen and resize it at the edges.
- **Right-click** the screen: screen only, always on top, demo, settings, help
  and close.

### Try it without a meter

Click **Try the demo** while the app is looking for the meter, use
**Settings > Connection > Try the demo**, the right-click menu, or start the
app with `--demo`. A
simulated meter tours the functions, starting with continuity so you hear the
beep. Press a function key to take over. The yellow **DEMO** label
on the chart stops the demo.

Settings are stored in `%LOCALAPPDATA%\DM40Companion\settings.json`.

## Build

Windows app:

- Visual Studio 2026: open `DM40Companion.slnx` and press **F5**.
- VS Code with C# Dev Kit: open the folder and press **F5**.
- Command line: `dotnet build DM40Companion.slnx`, then run
  `src/DM40Companion/bin/Debug/net10.0-windows/DM40Companion.exe`.
- Without a meter: start with `--demo` to begin in the demo (launch profile
  **DM40Companion (demo, no meter)**).
- Release exe (one self-contained file):
  `dotnet publish src/DM40Companion/DM40Companion.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -o publish`
- Tests: `dotnet test DM40Companion.slnx`. One test plays a short tone and needs an
  audio device.

Web version (in `web/`, needs [Node.js](https://nodejs.org/)): `npm install`,
then `npm run dev`, `npm test` or `npm run build`. Pushing to `main` publishes
it to GitHub Pages ([workflow](.github/workflows/pages.yml)).

The protocol notes and design decisions are in [CLAUDE.md](CLAUDE.md).

## Credits

The Bluetooth protocol is documented by the
[opendm40](https://github.com/opendm40/opendm40) project.
Audio output in the Windows app uses [NAudio](https://github.com/naudio/NAudio);
the web version is built with [Vite](https://vite.dev/).

Written together with [Claude Code](https://claude.com/claude-code), Anthropic's
AI coding assistant.

This project is not affiliated with or endorsed by Alientek.

## License

[MIT](LICENSE)
