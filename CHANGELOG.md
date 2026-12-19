# What's new

## 1.1.0 – 2026-12-19

**New: the web version.** DM40 Companion now also runs in the browser:
<https://giethub.github.io/DM40Companion/>. No installation; the demo works
without a meter, in any browser.

- Same screen and functions as the Windows app: main reading, small readouts,
  chart with MIN/MAX/REL, data record slots, function keys, RUN/HOLD and REL,
  sound and flash settings, help, demo tour.
- Connects to the meter over Web Serial (Chrome or Edge on a computer). Choose
  the meter's port once; the page remembers it and connects by itself next
  time.
- Readings and beeps keep going while the tab is in the background (tested:
  15 readings/s with the tab hidden for 3 minutes).
- Screen only is full screen (**F** or a double-click); always on top is a
  small pop-out window (**P**).
- Can be installed as an app from the browser and then also works offline.
- Settings are kept in the browser.

The Windows app itself is unchanged in this release.

## 1.0.0 – 2026-12-19

First release of the Windows app.

- Live copy of the DM40 screen over Bluetooth, scaling with the window.
- Clearly audible continuity beep (WASAPI, about 20 ms): pitch, waveform,
  volume, threshold and hold time; optionally rising pitch and a beep on a
  short in diode mode.
- Visual signal on a beep: green digits, a SHORT band, optionally a flashing
  window in a colour of your choice.
- Control the meter from the screen: function keys, RUN/HOLD, REL, chart time
  scale.
- Finds the meter's Bluetooth COM port by itself and reconnects quickly.
- Screen only (no title bar), always on top, demo with a simulated meter,
  built-in help.
