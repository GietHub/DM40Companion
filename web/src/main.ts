// The window: shows what the host reports and passes clicks back (port of
// MainWindow.xaml.cs). Rendering runs on requestAnimationFrame of the window
// the screen is in (the page, or the pop-out window).

import { ChartModel, ChartView, Cols, formatSi } from "./chart";
import { BrowserHost, type MeterHost } from "./host";
import { Cmd, aux1, aux2, modeForTab, type Fn, type Measurement, type Reading } from "./protocol";
import { SettingsStore, type Settings } from "./settings";
import type { StatusKind } from "./connection";

declare const __APP_VERSION__: string;

/** The pop-out window's document while the screen is in it. */
let pipDoc: Document | null = null;
/** An element by id: in the page, or in the pop-out window (the screen moves there). */
const $ = <T extends HTMLElement = HTMLElement>(id: string) =>
  (document.getElementById(id) ?? pipDoc?.getElementById(id)) as T;

const settings = new SettingsStore();
const host: MeterHost = new BrowserHost(settings);
const params = new URLSearchParams(location.search);
if (params.has("demo")) (host as BrowserHost).demo = true;

// ---- elements ------------------------------------------------------------------

const stage = $("stage"), fitBox = $("fit"), bezel = $("bezel"), screen = $("screen");
const digits = $("digits"), digitsBox = $("digitsBox");
const chartCanvas = $<HTMLCanvasElement>("chart");
const chartView = new ChartView(chartCanvas, 318, 94);
let chart = new ChartModel();

const Geo = {
  dc: "M1 2h18M1 8h4M8 8h4M15 8h4",
  ac: "M1 5c3-6 6-6 9 0s6 6 9 0",
  acdc: "M1 2h18M1 6h4M8 6h4M15 6h4M1 11c3-4 6-4 9 0s6 4 9 0",
  beep: "M2 7a4 4 0 0 1 0 6M6 4a8 8 0 0 1 0 12M10 1a12 12 0 0 1 0 18",
  diode: "M1 10h6M7 3v14l11-7zM18 3v14M18 10h4",
};

/** Set a symbol's path and fit its SVG viewBox around it. */
function setSymbol(path: SVGPathElement, d: string | null) {
  const svg = path.ownerSVGElement!;
  if (path.getAttribute("d") === (d ?? "")) return;
  path.setAttribute("d", d ?? "");
  svg.style.visibility = d ? "visible" : "hidden";
  if (!d) return;
  const b = path.getBBox();
  if (b.width > 0) svg.setAttribute("viewBox", `${b.x - 1.5} ${b.y - 1.5} ${b.width + 3} ${b.height + 3}`);
}

// ---- state ---------------------------------------------------------------------

let m: Measurement | null = null;
let connected = false;
let alarm = false;
let connectedAt = -1;
let everConnected = false;
let disconnectedAt = performance.now();
let lastReadingAt = -1;
let status: { kind: StatusKind; text: string } = { kind: "search", text: "Starting…" };
let dirty = true;
// After a drop the connection usually comes back within a second or two: wait that long before covering the screen.
const ReconnectPanelAfterMs = 2000;

// REL reference: the readings carry only the REL flag, so the reference is
// the main reading just before the flag came on.
let prev: Measurement | null = null;
let relRef: Reading | null = null;
let relText = "—";

/** What the meter shows after "REL:" while REL is off: a fixed zero per function (user, from the meter). */
function relZero(fn: Fn): string {
  switch (fn) {
    case "V": case "Diode": return "0.0000V";
    case "A": return "0.00mA";
    case "R": case "Cont": return "0.000MΩ";
    case "C": return "0.000nF";
    case "Hz": return "0.0000Hz";
    case "Temp": return "0.0°C";
    default: return "0";
  }
}

function updateRel(x: Measurement): string {
  const p = prev;
  prev = x;
  const sameMode = p != null && p.mode.mode === x.mode.mode;
  if (!x.rel || !sameMode) relRef = null;
  if (x.rel && sameMode && !p!.rel && !p!.main.none && !p!.main.ol) relRef = p!.main;
  if (x.rel) return relRef ? relRef.text + relRef.unit : "on"; // switched on before we connected
  return relZero(x.mode.fn);
}

// ---- host events -----------------------------------------------------------------

host.onMeasure = (x) => {
  lastReadingAt = performance.now();
  const { point, reset } = chart.add(x, lastReadingAt);
  if (reset) chartView.clear();
  if (point) chartView.add(point);
  chartView.time = chart.time;
  relText = updateRel(x);
  m = x;
  dirty = true;
};

host.onStatus = (kind, text) => {
  status = { kind, text };
  $("connText").textContent = text;
  $("connDot").className = `dot ${kind}`;
  dirty = true;
};

host.onLog = (text, err) => addLog(text, err);

host.onConnected = (on) => {
  if (connected && !on) disconnectedAt = performance.now();
  connected = on;
  everConnected ||= on;
  connectedAt = on ? performance.now() : -1;
  if (!on) m = null;
  dirty = true;
  renderConnTab();
};

host.onAlarm = (on) => {
  alarm = on;
  dirty = true;
};

host.onChanged = () => {
  dirty = true;
  renderConnTab();
};

/** Demo switched or a new port: a fresh chart and REL state. */
function resetScreen() {
  chart = new ChartModel();
  chartView.clear();
  prev = relRef = null;
  m = null;
  lastReadingAt = -1;
  everConnected = false;
  disconnectedAt = performance.now();
  dirty = true;
}

// ---- rendering -------------------------------------------------------------------

function render() {
  const x = m && connected ? m : null;
  screen.classList.toggle("alarm", alarm);

  // status bar
  $("sbAuto").textContent = x ? (x.mode.auto ? "AUTO" : "MAN") : "";
  $("sbRun").textContent = x ? (x.hold ? "HOLD" : "RUN") : "";
  const bars = x?.battery ?? 0;
  [...$("sbBatt").children].forEach((b, i) => (b.className = i < bars ? (bars <= 1 ? "low" : "ok") : ""));
  renderClock();

  // reading: "-----" only without readings; no value (e.g. °C without a probe) is 0L, like the meter
  const text = !x ? "-----" : x.main.none || x.main.ol ? "0L" : x.main.text;
  if (digits.textContent !== text) {
    digits.textContent = text;
    fitDigits();
  }
  digits.style.color = !x ? "var(--grey)" : "var(--orange)";
  $("unit").textContent = x?.main.unit ?? "";

  // Symbol above the unit: DC/AC for V and A, the beep or diode symbol for continuity / diode.
  const fn = x?.mode.fn;
  const geo = fn === "V" || fn === "A" ? (x!.mode.sub === 1 ? Geo.ac : x!.mode.sub === 2 ? Geo.acdc : Geo.dc)
    : fn === "Cont" ? Geo.beep : fn === "Diode" ? Geo.diode : null;
  const cp = $("couplingPath") as unknown as SVGPathElement;
  setSymbol(cp, geo);
  const unitColor = alarm ? "var(--green)" : "var(--orange)";
  cp.style.stroke = unitColor;
  cp.style.fill = fn === "Diode" ? unitColor : "none";
  // The V / A key shows the coupling it was last in, like the meter.
  if (geo && fn === "V") setSymbol($("tabVSym") as unknown as SVGPathElement, geo);
  if (geo && fn === "A") setSymbol($("tabASym") as unknown as SVGPathElement, geo);

  // Aux1 / Aux2 (AC+DC: the AC part ~ left, the DC part ⎓ right, like the meter)
  const acdc = (fn === "V" || fn === "A") && x!.mode.sub === 2;
  setAux($("aux1"), x ? aux1(x) : null, acdc ? "~" : "");
  setAux($("aux2"), x ? aux2(x) : null, acdc ? "⎓" : "");

  // keys
  for (const b of $("tabs").querySelectorAll<HTMLElement>("[data-tab]"))
    b.classList.toggle("active", x != null && Number(b.dataset.tab) === x.mode.tab);

  // statistics, REL (always a value, like the meter)
  const fmt = (r: Reading | null) => (r ? r.text + r.unit : "—");
  $("stMin").textContent = x ? fmt(chart.min) : "—";
  $("stMax").textContent = x ? fmt(chart.max) : "—";
  $("stRel").textContent = x ? relText : "—";

  // Screen-only icon like a video player: corners out to enter, corners in to leave.
  const so = screenOnly();
  const soPath = so ? "M9 4v5H4M15 4v5h5M20 15h-5v5M4 15h5v5" : "M4 9V4h5M15 4h5v5M20 15v5h-5M9 20H4v-5";
  if ($("screenOnlyPath").getAttribute("d") !== soPath) {
    $("screenOnlyPath").setAttribute("d", soPath);
    $("btnScreenOnly").title = so
      ? "Leave screen only (F, Esc, or double-click the screen)"
      : "Screen only: full screen (F, or double-click the screen). Right-click the screen for more.";
  }

  $("demoBadge").hidden = !host.demo;
  // Only once there is something to hear: before that, choosing the port is the click that starts the audio.
  $("audioNotice").hidden = host.audioReady || !(connected || host.demo);
  renderFlash();
  renderChart();
  renderNoMeter();
  renderLink();
}

/** Shrink the reading when it is wider than its box (like the Viewbox in the app). */
function fitDigits() {
  digits.style.transform = "";
  const w = digits.scrollWidth;
  if (w > 410) digits.style.transform = `scale(${410 / w})`;
}

/** A small readout: value, a gap, unit; after 0L a wide gap (0L stands where the digits would be). */
function setAux(el: HTMLElement, r: Reading | null, mark: string) {
  const html = r ? `${r.ol ? "0L" : esc(r.text)}<span class="gap" style="width:${r.ol ? 40 : 4}px"></span>${esc(r.unit + mark)}` : "";
  if (el.innerHTML !== html) el.innerHTML = html;
  el.style.color = alarm ? "var(--green)" : "var(--orange)";
}

const esc = (s: string) => s.replace(/[&<>"]/g, (c) => `&#${c.charCodeAt(0)};`);

function renderChart() {
  const perDiv = settings.current.chartDiv;
  $("axRate").textContent = `${perDiv}mS/div`;
  chartView.windowMs = perDiv * Cols;
  chartView.alarm = alarm;
  const sc = m && connected ? chartView.scale() : null;
  chartView.draw(sc);
  const unit = m?.mode.baseUnit ?? "";
  $("axMax").textContent = sc ? formatSi(sc.max, unit) : "—";
  $("axMid").textContent = sc ? formatSi((sc.max + sc.min) / 2, unit) : "—";
  $("axMin").textContent = sc ? formatSi(sc.min, unit) : "—";
}

function renderClock() {
  const s = connectedAt < 0 ? 0 : Math.floor((performance.now() - connectedAt) / 1000);
  const p = (n: number) => String(n).padStart(2, "0");
  const t = `${p(Math.floor(s / 3600))}:${p(Math.floor(s / 60) % 60)}:${p(s % 60)}`;
  if ($("sbTime").textContent !== t) $("sbTime").textContent = t;
}

/** Blue only while readings arrive (newest under 1.5 s old). */
function renderLink() {
  const live = connected && lastReadingAt >= 0 && performance.now() - lastReadingAt < 1500;
  $("sbLink").classList.toggle("on", live);
}

/** The window background flashes during a beep; in screen only the bezel too, and stronger. */
function renderFlash() {
  const s = settings.current;
  const flash = alarm && s.flash;
  const alpha = screenOnly() ? "b0" : "60";
  stage.style.backgroundColor = flash ? s.flashColor + alpha : "";
  bezel.style.backgroundColor = flash && screenOnly() ? s.flashColor + alpha : "";
}

/**
 * The panel over the reading and chart while there is no meter: connect
 * (no port yet), looking for the meter (from the start until it answers,
 * after a drop once it lasts 2 s), or no Web Serial. Not in the demo.
 */
function renderNoMeter() {
  const panel = $("noMeter");
  const serial = BrowserHost.serialSupported || host.kind === "desktop";
  let mode: "none" | "unsupported" | "choose" | "search" = "none";
  if (!host.demo && !connected) {
    if (!serial) mode = "unsupported";
    else if (host.picksPort && !host.hasPort) mode = "choose";
    else if (!everConnected || performance.now() - disconnectedAt >= ReconnectPanelAfterMs) mode = "search";
  }
  panel.hidden = mode === "none";
  if (mode === "none") return;
  const set = (id: string, t: string) => { if ($(id).textContent !== t) $(id).textContent = t; };
  set("noMeterTitle",
    mode === "unsupported" ? "This browser can't reach the meter"
    : mode === "choose" ? "Connect your meter"
    : everConnected ? "Reconnecting to the meter…" : "Looking for the meter…");
  $("noMeterProgress").hidden = mode !== "search";
  set("noMeterStatus", mode === "search" ? status.text : "");
  set("noMeterHint",
    mode === "unsupported" ? "Connecting needs Web Serial: use Chrome or Edge on a computer. The demo works in any browser."
    : mode === "choose" ? "Pair the meter (C-0-ATK-DM40-…), put it on its multimeter page and close the phone app. Then choose its port."
    : "Is the meter on its multimeter page, and the phone app closed? On Windows only the outgoing COM port answers.");
  $("nmChoose").hidden = mode === "unsupported";
  $("nmChoose").classList.toggle("nm-primary", mode === "choose");
}

// One loop for everything that changes on screen: redraw when something
// changed, the clock, the Bluetooth icon and the panel a few times a second.
let lastTick = 0;
let lastSize = "";
function frame(now: number) {
  if (dirty) {
    dirty = false;
    render();
  } else if (now - lastTick > 250) {
    lastTick = now;
    renderClock();
    renderLink();
    renderNoMeter();
  }
  fit();
}

/** Run frame() on the window the screen is in; moving the screen moves the loop. */
let loopWin: Window | null = null;
function startLoop() {
  const w = win();
  if (loopWin === w) return;
  loopWin = w;
  const tick = (t: number) => {
    if (loopWin !== w) return;
    w.requestAnimationFrame(tick); // first: an error in a frame must not stop the loop
    try {
      frame(t);
    } catch (e) {
      console.error(e);
    }
  };
  w.requestAnimationFrame(tick);
}

/** The window the screen is in: the page, or the pop-out. */
const win = () => (stage.ownerDocument.defaultView ?? window) as Window & typeof globalThis;

/** Scale the screen to the space it has. */
function fit() {
  const margin = screenOnly() ? 0 : 40;
  const w = stage.clientWidth - 2 * margin, h = stage.clientHeight - 2 * margin;
  const key = `${w}x${h}x${win().devicePixelRatio}`;
  if (key === lastSize || w <= 0 || h <= 0) return;
  lastSize = key;
  const s = Math.max(0.2, Math.min(w / 502, h / 342));
  fitBox.style.width = `${502 * s}px`;
  fitBox.style.height = `${342 * s}px`;
  bezel.style.transform = `scale(${s})`;
  chartView.pixelScale = s * win().devicePixelRatio;
  dirty = true;
}

// ---- data record (manual 2.2.5) ---------------------------------------------------
// Click the reading: store it in the next of 5 slots (the oldest is
// overwritten), the newest orange; hold 1 s: clear. Double-click: screen only
// (the value the first click stored is taken back). Not kept between visits.

const records = ["", "", "", "", ""];
let recordLast = -1;
let pressTimer = 0;
let pressing = false;
let undoRecord: { slot: number; old: string; last: number } | null = null;

function renderRecords() {
  [...$("records").children].forEach((el, i) => {
    el.textContent = records[i];
    el.classList.toggle("newest", i === recordLast);
  });
}

digitsBox.addEventListener("mousedown", (e) => {
  if (e.button !== 0) return;
  if (e.detail >= 2) {
    clearTimeout(pressTimer);
    pressing = false;
    if (undoRecord) {
      records[undoRecord.slot] = undoRecord.old;
      recordLast = undoRecord.last;
      undoRecord = null;
      renderRecords();
    }
    void toggleScreenOnly();
    return;
  }
  undoRecord = null;
  pressing = true;
  clearTimeout(pressTimer);
  pressTimer = win().setTimeout(() => {
    pressing = false;
    records.fill("");
    recordLast = -1;
    renderRecords();
  }, 1000);
});

digitsBox.addEventListener("mouseup", (e) => {
  if (!pressing || e.button !== 0) return; // a long press already cleared
  pressing = false;
  clearTimeout(pressTimer);
  const x = m;
  if (!x || !connected || x.main.none || x.main.ol) return; // like the meter: not in OL
  const slot = (recordLast + 1) % records.length;
  undoRecord = { slot, old: records[slot], last: recordLast };
  recordLast = slot;
  records[slot] = x.main.text + x.main.unit;
  renderRecords();
});

digitsBox.addEventListener("mouseleave", () => {
  pressing = false;
  clearTimeout(pressTimer);
});

// Double-click elsewhere on the stage: screen only too.
stage.addEventListener("dblclick", (e) => {
  if ((e.target as HTMLElement).closest("button, .digits-box, .menu, .audio-notice")) return;
  void toggleScreenOnly();
});

// ---- screen buttons ----------------------------------------------------------------

$("btnRun").onclick = () => host.send(Cmd.Hold, host.last?.hold ? 0 : 1);
$("btnRel").onclick = () => host.send(Cmd.Rel, host.last?.rel ? 0 : 1);
for (const b of $("tabs").querySelectorAll<HTMLElement>("[data-tab]"))
  b.onclick = () => host.send(Cmd.Mode, modeForTab(Number(b.dataset.tab), host.last?.mode ?? null));

const ChartDivs = [160, 320, 640];
$("btnDiv").onclick = () => {
  const i = ChartDivs.indexOf(settings.current.chartDiv);
  settings.update({ chartDiv: ChartDivs[(i + 1) % ChartDivs.length] });
  dirty = true;
};

function setMuted(on: boolean) {
  host.muted = on;
  $("btnMute").classList.toggle("muted", on);
  $("muteWaves").toggleAttribute("hidden", on);
  $("muteX").toggleAttribute("hidden", !on);
  $("btnMute").title = (on ? "App sound is OFF" : "App sound is on") + " (click or M)";
}
$("btnMute").onclick = () => setMuted(!host.muted);
$("btnScreenOnly").onclick = () => void toggleScreenOnly();
$("btnSettings").onclick = () => togglePane("settings");
$("btnHelp").onclick = () => togglePane("help");
$("btnLink").onclick = () => openConnection();
$("demoBadge").onclick = () => void setDemo(false);
$("audioNotice").onclick = () => host.userGesture();
$("nmChoose").onclick = () => void choosePort();
$("nmDemo").onclick = () => void setDemo(true);
$("nmConn").onclick = () => openConnection();

async function setDemo(on: boolean) {
  resetScreen();
  await host.setDemo(on);
  document.title = on ? "DM40 Companion (demo)" : "DM40 Companion";
  renderConnTab();
}

async function choosePort() {
  if (await host.choosePort()) {
    resetScreen();
    document.title = "DM40 Companion";
  }
  renderConnTab();
}

// ---- screen only (full screen) and always on top (pop-out) --------------------------

let pip: Window | null = null;

const screenOnly = () => pip != null || stage.ownerDocument.fullscreenElement === stage;

async function toggleScreenOnly() {
  if (pip) return pip.close();
  if (document.fullscreenElement) await document.exitFullscreen();
  else {
    showPane(false);
    await stage.requestFullscreen().catch((e) => addLog("Full screen refused: " + e, true));
  }
}

document.addEventListener("fullscreenchange", () => {
  stage.classList.toggle("screen-only", screenOnly());
  dirty = true;
});

const pipSupported = "documentPictureInPicture" in window;

/** Always on top: the screen in a small window that stays above other windows (Document Picture-in-Picture). */
async function togglePip() {
  if (pip) return pip.close();
  if (!pipSupported) {
    addLog("Always on top needs Chrome or Edge (Document Picture-in-Picture)", true);
    return;
  }
  if (document.fullscreenElement) await document.exitFullscreen();
  const dpip = (window as unknown as { documentPictureInPicture: { requestWindow(o: object): Promise<Window> } }).documentPictureInPicture;
  const w = await dpip.requestWindow({ width: 560, height: Math.round((560 * 342) / 502) });
  // The page's styles, copied into the pop-out.
  for (const sheet of document.styleSheets) {
    try {
      const style = w.document.createElement("style");
      style.textContent = [...sheet.cssRules].map((r) => r.cssText).join("\n");
      w.document.head.append(style);
    } catch {
      if (sheet.href) {
        const link = w.document.createElement("link");
        link.rel = "stylesheet";
        link.href = sheet.href;
        w.document.head.append(link);
      }
    }
  }
  w.document.title = "DM40 Companion";
  w.document.body.style.cssText = "margin:0;height:100vh;display:flex;background:#050506";
  w.document.body.append(stage);
  pip = w;
  pipDoc = w.document;
  stage.classList.add("screen-only");
  addKeyHandlers(w.document);
  lastSize = "";
  dirty = true;
  startLoop();
  w.addEventListener("pagehide", () => {
    document.getElementById("app")!.prepend(stage);
    pip = null;
    pipDoc = null;
    stage.classList.toggle("screen-only", screenOnly());
    lastSize = "";
    dirty = true;
    startLoop();
  });
}

// ---- right-click menu ------------------------------------------------------------

const menu = $("menu");
stage.addEventListener("contextmenu", (e) => {
  e.preventDefault();
  const on = (cmd: string, v: boolean) => menu.querySelector(`[data-cmd="${cmd}"]`)!.classList.toggle("on", v);
  on("screenOnly", stage.ownerDocument.fullscreenElement === stage);
  on("pip", pip != null);
  on("demo", host.demo);
  (menu.querySelector('[data-cmd="pip"]') as HTMLButtonElement).disabled = !pipSupported;
  menu.hidden = false;
  const vw = win().innerWidth, vh = win().innerHeight;
  menu.style.left = `${Math.min(e.clientX, vw - menu.offsetWidth - 4)}px`;
  menu.style.top = `${Math.min(e.clientY, vh - menu.offsetHeight - 4)}px`;
});
menu.addEventListener("click", (e) => {
  const cmd = (e.target as HTMLElement).closest<HTMLElement>("[data-cmd]")?.dataset.cmd;
  menu.hidden = true;
  if (cmd === "screenOnly") void toggleScreenOnly();
  else if (cmd === "pip") void togglePip();
  else if (cmd === "demo") void setDemo(!host.demo);
  else if (cmd === "settings") togglePane("settings");
  else if (cmd === "help") togglePane("help");
});

// ---- keys, and the first gesture that lets audio start -------------------------------

function addKeyHandlers(doc: Document) {
  doc.addEventListener("pointerdown", (e) => {
    host.userGesture();
    if (!menu.contains(e.target as Node)) menu.hidden = true;
  }, true);
  doc.addEventListener("keydown", (e) => {
    host.userGesture();
    const t = e.target as HTMLElement;
    const typing = t.closest("input, select, textarea") != null;
    if (e.ctrlKey || e.altKey || e.metaKey) return;
    if (e.key === "F1") {
      e.preventDefault();
      togglePane("help");
    } else if (e.key === "Escape") {
      if (!menu.hidden) menu.hidden = true;
      else if (paneOpen()) showPane(false);
    } else if (typing) return;
    else if (e.key === "m" || e.key === "M") setMuted(!host.muted);
    else if (e.key === "f" || e.key === "F") void toggleScreenOnly();
    else if (e.key === "p" || e.key === "P") void togglePip();
  });
}
addKeyHandlers(document);

// ---- side pane: settings or help ------------------------------------------------------

const pane = $("pane");
const paneOpen = () => !pane.hidden;
const helpShown = () => !$("helpContent").hidden;

function showPane(on: boolean) {
  pane.hidden = !on;
  lastSize = "";
}

function showPaneContent(help: boolean) {
  $("helpContent").hidden = !help;
  $("settingsContent").hidden = help;
}

/** Settings and help share the pane; the icon of the one already shown closes it. */
function togglePane(which: "settings" | "help") {
  const help = which === "help";
  if (paneOpen() && helpShown() === help) return showPane(false);
  if (document.fullscreenElement) void document.exitFullscreen();
  showPaneContent(help);
  showPane(true);
}

function openConnection() {
  if (document.fullscreenElement) void document.exitFullscreen();
  showPaneContent(false);
  selectPage("settings", "conn");
  showPane(true);
}

function selectPage(group: string, page: string) {
  const nav = pane.querySelector(`[data-tabs="${group}"]`)!;
  for (const b of nav.querySelectorAll<HTMLElement>("button")) b.classList.toggle("active", b.dataset.page === page);
  for (const body of nav.parentElement!.querySelectorAll<HTMLElement>(".pane-body")) body.hidden = body.dataset.page !== page;
}

for (const nav of pane.querySelectorAll<HTMLElement>("[data-tabs]"))
  nav.addEventListener("click", (e) => {
    const page = (e.target as HTMLElement).closest<HTMLElement>("[data-page]")?.dataset.page;
    if (page) selectPage(nav.dataset.tabs!, page);
  });
for (const b of pane.querySelectorAll<HTMLElement>("[data-close]")) b.onclick = () => showPane(false);

// ---- settings controls ------------------------------------------------------------

const inp = (id: string) => $<HTMLInputElement>(id);
const sel = (id: string) => $<HTMLSelectElement>(id);

function settingsToUi(s: Settings) {
  sel("beepIn").value = s.beepIn;
  inp("threshold").value = String(s.threshold);
  inp("freq").value = String(s.freq);
  inp("variable").checked = s.variable;
  sel("wave").value = s.wave;
  inp("vol").value = String(s.vol);
  inp("hold").value = String(s.hold);
  inp("flash").checked = s.flash;
  inp("flashColor").value = s.flashColor;
  inp("poll").value = String(s.poll);
  labels(s);
}

function labels(s: Settings) {
  $("thresholdV").textContent = `< ${s.threshold} Ω`;
  $("freqV").textContent = `${s.freq} Hz`;
  $("volV").textContent = `${s.vol} %`;
  $("holdV").textContent = `${s.hold} ms`;
  $("pollV").textContent = s.poll > 0 ? `${s.poll} ms` : "as fast as possible";
  // The colour only matters when the window flashes.
  $("flashColorRow").classList.toggle("disabled", !s.flash);
}

function uiToSettings() {
  settings.update({
    beepIn: sel("beepIn").value as Settings["beepIn"],
    threshold: Number(inp("threshold").value),
    freq: Number(inp("freq").value),
    variable: inp("variable").checked,
    wave: sel("wave").value as Settings["wave"],
    vol: Number(inp("vol").value),
    hold: Number(inp("hold").value),
    flash: inp("flash").checked,
    flashColor: inp("flashColor").value,
    poll: Number(inp("poll").value),
  });
}

for (const id of ["beepIn", "threshold", "freq", "variable", "wave", "vol", "hold", "flash", "flashColor", "poll"])
  $(id).addEventListener("input", uiToSettings);
settings.onChange((s) => {
  labels(s);
  dirty = true;
});
$("testTone").onclick = () => host.testBeep();

// ---- connection tab ---------------------------------------------------------------

function renderConnTab() {
  $("portText").textContent = host.demo ? "Demo: simulated meter"
    : !BrowserHost.serialSupported ? "This browser has no Web Serial"
    : host.hasPort ? "The port you chose (remembered)" : "No port chosen";
  $<HTMLButtonElement>("choosePort").disabled = !BrowserHost.serialSupported;
  $("choosePort").textContent = host.hasPort ? "Choose another…" : "Choose port…";
  $("reconnect").hidden = connected || host.demo || !host.hasPort;
  $("demoBtn").textContent = host.demo ? "Stop the demo" : "Try the demo (simulated meter)";
  $("audioInfo").textContent = host.audioInfo;
}

$("choosePort").onclick = () => void choosePort();
$("reconnect").onclick = () => host.reconnect();
$("demoBtn").onclick = () => void setDemo(!host.demo);

// ---- log --------------------------------------------------------------------------

const logEl = $("log");
function addLog(text: string, err = false) {
  const line = document.createElement("div");
  line.textContent = `${new Date().toLocaleTimeString([], { hour12: false })}  ${text}`;
  if (err) line.className = "err";
  const atEnd = logEl.scrollTop + logEl.clientHeight >= logEl.scrollHeight - 4;
  logEl.append(line);
  while (logEl.childElementCount > 300) logEl.firstElementChild!.remove();
  if (atEnd) logEl.scrollTop = logEl.scrollHeight;
}
$("copyLog").onclick = () =>
  void navigator.clipboard.writeText([...logEl.children].map((l) => l.textContent).join("\n"))
    .catch((e) => addLog("Copy failed: " + e, true));
$("clearLog").onclick = () => logEl.replaceChildren();

// ---- background check: did readings keep coming while the page was hidden? ----------

let hiddenAt = 0, hiddenReadings = 0;
const countHidden = host.onMeasure;
host.onMeasure = (x) => {
  if (hiddenAt) hiddenReadings++;
  countHidden(x);
};
document.addEventListener("visibilitychange", () => {
  if (document.hidden) {
    hiddenAt = performance.now();
    hiddenReadings = 0;
  } else if (hiddenAt) {
    const s = (performance.now() - hiddenAt) / 1000;
    if (s >= 5 && (connected || hiddenReadings > 0))
      addLog(`In the background for ${s.toFixed(0)} s: ${hiddenReadings} readings (${(hiddenReadings / s).toFixed(1)}/s)`);
    hiddenAt = 0;
  }
});

// ---- about ------------------------------------------------------------------------

$("aboutVersion").textContent = `Version ${__APP_VERSION__} (web)`;
$("aboutRuntime").textContent = navigator.userAgent;

// ---- start ------------------------------------------------------------------------

settingsToUi(settings.current);
setSymbol($("tabVSym") as unknown as SVGPathElement, Geo.dc);
setSymbol($("tabASym") as unknown as SVGPathElement, Geo.dc);
setMuted(false);
renderRecords();
renderConnTab();
if (host.demo) document.title = "DM40 Companion (demo)";
startLoop();
void host.start().then(renderConnTab);

if ("serviceWorker" in navigator && import.meta.env.PROD)
  navigator.serviceWorker.register("./sw.js").catch(() => { /* offline use only */ });
