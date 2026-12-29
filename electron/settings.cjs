const fs = require('fs');
const path = require('path');

const CHANNELS = ['game', 'chat', 'media', 'aux'];

const FLAT_BANDS = () => [
  { type: 'lowcut', f: 30, g: 0, q: 0.7, on: false },
  { type: 'lowshelf', f: 90, g: 0, q: 0.7, on: true },
  { type: 'peak', f: 250, g: 0, q: 1.0, on: true },
  { type: 'peak', f: 1000, g: 0, q: 1.0, on: true },
  { type: 'peak', f: 3000, g: 0, q: 1.0, on: true },
  { type: 'highshelf', f: 9000, g: 0, q: 0.7, on: true },
  { type: 'highcut', f: 20000, g: 0, q: 0.7, on: false },
];
const eqDefault = () => ({ enabled: false, preset: 'flat', preampDb: 0, bands: FLAT_BANDS() });
const chDefault = () => ({ volume: 1, muted: false, output: null, mode: 'direct', cableId: null, streamVolume: 1, streamMuted: false, inClip: true, inRec: true, eq: eqDefault() });

function defaults() {
  return {
    version: 1,
    ui: { page: 'mixer' },
    app: { startWithWindows: false, closeToTray: false, importedMagicChatbox: false, hifiPromptDismissed: false, setup: { done: false, auto: false } },
    mixer: {
      listen: { deviceId: null, name: '', presets: [], hotkey: '', autoReturn: true },
      channelList: [
        { id: 'game', label: 'Game', icon: 'game', builtin: true },
        { id: 'chat', label: 'Chat', icon: 'chat', builtin: true },
        { id: 'media', label: 'Media', icon: 'media', builtin: true },
        { id: 'aux', label: 'Aux', icon: 'aux', builtin: true },
      ],
      channels: { game: chDefault(), chat: chDefault(), media: chDefault(), aux: chDefault() },
      chatMix: 0,
      streamMode: false,
      personalOut: null,
      streamOut: null,
      master: { deviceId: null },
      mic: { deviceId: null, meter: true },
      assignments: {
        vrchat: 'game', vrserver: 'game', vrmonitor: 'game', vrwebhelper: 'game', steam: 'game',
        discord: 'chat', discordptb: 'chat', discordcanary: 'chat', teams: 'chat', 'ms-teams': 'chat', zoom: 'chat', ts3client_win64: 'chat', mumble: 'chat',
        spotify: 'media', nocturne: 'media', chrome: 'media', opera: 'media', msedge: 'media', firefox: 'media', brave: 'media', vlc: 'media', 'music.ui': 'media', applemusic: 'media', foobar2000: 'media', youtubemusic: 'media',
      },
      apps: {}, // process -> { volume, muted }
      hidden: ['audiodg'],
    },
    chatbox: {
      live: false,
      ip: '127.0.0.1',
      port: 9000,
      sendIntervalSec: 2,
      separator: 'newline',
      typingIndicator: true,
      notify: false,
      modules: {
        status: { enabled: true, rotateSec: 5, random: false, items: [{ text: 'Blur Sounds Pro ✦', enabled: true }] },
        time: { enabled: true, h24: false, prefix: '🕒 ', showSeconds: false },
        nowPlaying: { enabled: true, template: '🎵 {title} - {artist}', showPaused: false, pausedTemplate: '⏸ Paused', progress: false },
        focus: { enabled: false, template: 'ⁱⁿ {app}' },
        message: { durationSec: 12 },
      },
      order: ['status', 'message', 'nowPlaying', 'focus', 'time', 'weather'],
      history: [],
      opt: {},
      profiles: {},
      stopwatch: { running: false, startedAt: 0, acc: 0 },
    },
    soundboard: { outputLabel: '', monitor: true, volume: 0.8, stopHotkey: '', sounds: [] },
    micChain: {
      enabled: false, outId: null, gainDb: 0, clearcast: false, inStream: false, // v2.3.1: mic is NOT in the stream mix unless you turn "Mic on stream" on
      gate: { enabled: true, thresholdDb: -55, holdMs: 200, releaseMs: 150, attackMs: 2, rangeDb: -40 }, // gentle on a fresh setup: quiet mics still open it, closed = -40 dB, not silence
      ns: { enabled: true, amount: 0.9, engine: 'rnnoise' },
      hpf: { enabled: false, freq: 90 },
      aec: { enabled: false, refId: null, strength: 'strong' },
      bypass: false,
      monitor: { enabled: false, volume: 0.8 },
      comp: { enabled: true, thresholdDb: -20, ratio: 3, makeupDb: 4, attackMs: 5, releaseMs: 120 },
      eq: { ...eqDefault(), preset: 'flat' },
    },
    // v2.5.0 voice changer: OFF until you turn it on. AI voices download on first use.
    voiceChanger: {
      enabled: false, engine: 'ai', voice: 'lyra', preset: 'm2f', bypass: false, hotkey: '',
      pitch: 0, autoPitch: true, targetHz: 202, quality: 'balanced', device: 'gpu', f0: 'auto', expressive: 0.4, envMix: 0.7, blendWith: null, blend: 0, natural: true, natBlend: 0.75,
      dsp: { pitch: 11, formant: 11, targetHz: 191 },
      sing: { preset: 'snap', scale: 'auto', key: 0, strength: 1.0, retuneMs: 12, humanize: 0.0, reverb: 0.62, polish: 0.95 },
      custom: [],
      presets: [], personal: null, calibration: null, maturity: 0.5, // v2.6.4 voice age: 0 = younger, 1 = mature (always an adult range)
      // v2.5.3 calibrate from my voice
    },
    clips: {
      enabled: true, seconds: 30, hotkey: 'F8', includeMic: true, folder: null,
      voice: { enabled: true, phrase: 'clip it' },
      video: { enabled: true, display: 0, fps: 60, bitrateMbps: 16 },
      sound: true,
      audioSource: 'auto', systemDevice: null,
    },
    record: { video: true, includeMic: true, folder: null },
  };
}

function deepMerge(base, over) {
  if (Array.isArray(base) || Array.isArray(over)) return over === undefined ? base : over;
  if (base && typeof base === 'object' && over && typeof over === 'object') {
    const out = { ...base };
    for (const k of Object.keys(over)) out[k] = deepMerge(base[k], over[k]);
    return out;
  }
  return over === undefined ? base : over;
}

class Store {
  constructor(dir) {
    this.dir = dir;
    this.file = path.join(dir, 'settings.json');
    fs.mkdirSync(dir, { recursive: true });
    let saved = {};
    try { saved = JSON.parse(fs.readFileSync(this.file, 'utf8').replace(/^\uFEFF/, '')); } catch {} // tolerate a BOM (settings saved by Notepad / PowerShell)
    // v2.4.0: no saved settings = a new PC / new profile -> first-run auto-setup + setup wizard.
    this.fresh = !saved || typeof saved !== 'object' || !saved.mixer;
    this.data = deepMerge(defaults(), saved);
    // Settings from before v2.4.0 are an existing, working setup: never show the wizard or auto-configure over them.
    if (!this.fresh && !(saved.app && saved.app.setup)) this.data.app.setup = { done: true, auto: true, migrated: true, at: Date.now() };
    // v2 migration: every channel gets the new fields
    const m = this.data.mixer;
    for (const c of m.channelList) m.channels[c.id] = deepMerge(chDefault(), m.channels[c.id] || {});
    // v2.2 broadcast guard: an app channel may never be routed straight into the stream cable or the
    // virtual-mic cable; that would put the app into the broadcast no matter what its stream toggle says.
    if (m.guard === undefined) m.guard = true;
    for (const c of m.channelList) {
      const ch = m.channels[c.id];
      if (ch.mode === 'cable' && ch.cableId && (ch.cableId === m.streamOut || ch.cableId === this.data.micChain.outId)) { ch.mode = 'direct'; ch.cableId = null; m.guardFixed = (m.guardFixed || 0) + 1; }
      if (ch.output && (ch.output === m.streamOut || ch.output === this.data.micChain.outId)) { ch.output = null; m.guardFixed = (m.guardFixed || 0) + 1; }
    }
    if (!this.data.micChain.aec.strength) this.data.micChain.aec.strength = 'strong';
    if (!this.data.micChain.ns.engine) this.data.micChain.ns.engine = 'rnnoise'; // DeepFilterNet3 is opt-in in the Mic chain drawer
    // v2.7.1 singing preset migration: upgrade unchanged v2.7.0 defaults to tighter v2.7.1 defaults while preserving custom sliders
    const sg = this.data.voiceChanger && this.data.voiceChanger.sing;
    if (sg && !sg.mig271) {
      sg.mig271 = true;
      const eq = (a, b) => Math.abs((a ?? -1) - b) < 1e-3;
      const v270 = {
        natural: { strength: 0.78, retuneMs: 42, humanize: 0.38, reverb: 0.32, polish: 0.82 },
        pop:     { strength: 0.95, retuneMs: 7,  humanize: 0.05, reverb: 0.38, polish: 0.90 },
        ballad:  { strength: 0.76, retuneMs: 55, humanize: 0.44, reverb: 0.68, polish: 0.85 },
      };
      const v271 = {
        natural: { strength: 0.90, retuneMs: 18, humanize: 0.28, reverb: 0.28, polish: 0.85 },
        pop:     { strength: 0.98, retuneMs: 4,  humanize: 0.03, reverb: 0.34, polish: 0.92 },
        ballad:  { strength: 0.86, retuneMs: 26, humanize: 0.36, reverb: 0.58, polish: 0.85 },
      };
      const pr = sg.preset || 'natural';
      const oldD = v270[pr], newD = v271[pr];
      if (oldD && newD && eq(sg.strength, oldD.strength) && eq(sg.retuneMs, oldD.retuneMs) && eq(sg.humanize, oldD.humanize) && eq(sg.reverb, oldD.reverb) && eq(sg.polish, oldD.polish)) {
        Object.assign(sg, newD);
      }
    }
    // v2.7.2 migration: switch existing singing settings once to the new Studio Snap preset (keep all other settings)
    if (sg && !sg.mig272) {
      sg.mig272 = true;
      Object.assign(sg, { preset: 'snap', scale: 'auto', strength: 1.0, retuneMs: 12, humanize: 0.0, reverb: 0.62, polish: 0.95 });
    }
    // v2.1 chatbox migration: keep the user's order, add weather right after time, then any new modules
    const cb = this.data.chatbox; cb.order = Array.isArray(cb.order) ? cb.order : [];
    if (!cb.order.includes('weather')) { const i = cb.order.indexOf('time'); cb.order.splice(i >= 0 ? i + 1 : cb.order.length, 0, 'weather'); }
    try { for (const m of require('./cbschema.json').modules) if (!cb.order.includes(m.id)) cb.order.push(m.id); } catch {}
    this.timer = null;
  }
  get() { return this.data; }
  set(next) { this.data = next; this.saveSoon(); }
  patch(fn) { fn(this.data); this.saveSoon(); return this.data; }
  saveSoon() {
    clearTimeout(this.timer);
    this.timer = setTimeout(() => this.saveNow(), 400);
  }
  saveNow() {
    clearTimeout(this.timer);
    const tmp = this.file + '.tmp';
    fs.writeFileSync(tmp, JSON.stringify(this.data, null, 2));
    fs.renameSync(tmp, this.file);
  }
}

module.exports = { Store, defaults, CHANNELS, chDefault, eqDefault, FLAT_BANDS };
