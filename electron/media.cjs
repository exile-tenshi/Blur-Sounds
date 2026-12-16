// Clips (rolling screen + audio buffer) and manual recording, built on ffmpeg + the audio helper.
const { spawn, execFile } = require('child_process');
const fs = require('fs');
const path = require('path');
const os = require('os');

function findFfmpeg(app) {
  const pf = process.env.ProgramFiles || 'C:\\Program Files';
  const c = [
    path.join(process.resourcesPath || '', 'ffmpeg', 'ffmpeg.exe'),
    path.join(app.getPath('userData'), 'bin', 'ffmpeg.exe'),
    path.join(pf, 'Blur Sounds', 'resources', 'app.asar.unpacked', 'node_modules', 'ffmpeg-static', 'ffmpeg.exe'),
  ];
  return c.find((p) => { try { return fs.statSync(p).isFile(); } catch { return false; } }) || null;
}

function run(bin, args, timeoutMs = 120000) {
  return new Promise((resolve) => {
    execFile(bin, args, { windowsHide: true, timeout: timeoutMs, maxBuffer: 16 * 1024 * 1024 }, (err, stdout, stderr) => resolve({ code: err ? (err.code ?? 1) : 0, stdout: String(stdout), stderr: String(stderr) }));
  });
}
function parseDuration(stderr) {
  const m = /Duration: (\d+):(\d+):(\d+\.\d+)/.exec(stderr);
  return m ? (+m[1]) * 3600 + (+m[2]) * 60 + parseFloat(m[3]) : 0;
}
const safeName = (s) => String(s).replace(/[<>:"/\\|?*\x00-\x1f]/g, '').replace(/\s+/g, ' ').trim().slice(0, 80) || 'clip';
const stamp = (d = new Date()) => `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')} ${String(d.getHours()).padStart(2, '0')}-${String(d.getMinutes()).padStart(2, '0')}-${String(d.getSeconds()).padStart(2, '0')}`;

const METHODS = [
  { cap: 'dda', enc: 'h264_amf' },
  { cap: 'dda', enc: 'libx264' },
  { cap: 'gdigrab', enc: 'h264_amf' },
  { cap: 'gdigrab', enc: 'libx264' },
];
const isEncoderErr = (err) => /amf|encoder|libx264|codec|invalid argument/i.test(err || '');
const isCaptureErr = (err) => /ddagrab|gdigrab|dxgi|duplicat|desktop|output_idx|access is denied|device (lost|removed)|can't grab|failed to (init|create|open)|no such device/i.test(err || '');

class MediaManager {
  constructor({ app, helper, getSettings, emit }) {
    this.app = app; this.helper = helper; this.S = getSettings; this.emit = emit;
    this.ffmpeg = findFfmpeg(app);
    this.ringDir = path.join(os.tmpdir(), 'BlurSoundsPro-ring');
    this.ring = null; this.ringStartedAt = 0; this.ringError = '';
    this.saving = false; this.lastClip = null;
    this.rec = null; this.methodIdx = 0;
    this.encoder = METHODS[0].enc;
    this.capture = METHODS[0].cap;
    this._restartTo = null; this._watch = null; this._failStreak = 0;
  }
  clipsDir() { const d = this.S().clips.folder || path.join(this.app.getPath('videos'), 'Blur Sounds Pro', 'Clips'); fs.mkdirSync(d, { recursive: true }); return d; }
  recDir() { const d = this.S().record.folder || path.join(this.app.getPath('videos'), 'Blur Sounds Pro', 'Recordings'); fs.mkdirSync(d, { recursive: true }); return d; }
  thumbsDir(dir) { const d = path.join(dir, '.thumbs'); fs.mkdirSync(d, { recursive: true }); return d; }
  log(msg) {
    try {
      const f = path.join(this.app.getPath('userData'), 'logs', 'clips.log');
      fs.mkdirSync(path.dirname(f), { recursive: true });
      fs.appendFileSync(f, `[${new Date().toISOString()}] ${msg}\n`);
    } catch {}
  }
  displays() {
    try {
      const { screen } = require('electron');
      const all = screen.getAllDisplays() || [];
      const primary = screen.getPrimaryDisplay();
      const rest = all.filter((d) => d.id !== primary.id).sort((a, b) => a.bounds.x - b.bounds.x || a.bounds.y - b.bounds.y);
      return [primary, ...rest].map((d, i) => {
        const b = d.bounds, sf = d.scaleFactor || 1;
        return { index: i, id: d.id, primary: d.id === primary.id, x: Math.round(b.x * sf), y: Math.round(b.y * sf), w: Math.round(b.width * sf), h: Math.round(b.height * sf), label: `Display ${i + 1} · ${Math.round(b.width * sf)}×${Math.round(b.height * sf)}${d.id === primary.id ? ' (main)' : ''}` };
      });
    } catch { return []; }
  }
  displayInfo(i) {
    const list = this.displays();
    const d = list[i] || list[0];
    return d || { index: i | 0, x: 0, y: 0, w: 1920, h: 1080, label: `Display ${(i | 0) + 1}` };
  }

  status() {
    return {
      ffmpeg: !!this.ffmpeg, ffmpegPath: this.ffmpeg, videoRing: !!this.ring, ringError: this.ringError,
      ringSeconds: this.ring ? Math.min(this.S().clips.seconds + 4, (Date.now() - this.ringStartedAt) / 1000) : 0,
      saving: this.saving, lastClip: this.lastClip,
      recording: this.rec ? { startedAt: this.rec.startedAt, video: !!this.rec.proc, path: this.rec.out } : null,
      clipsDir: this.clipsDir(), recDir: this.recDir(),
      capture: this.capture, encoder: this.encoder, displays: this.displays(), retrying: !this.ring && !!this._restartTo,
    };
  }

  videoArgs(fps, mbps, display, cap = this.capture, enc = this.encoder) {
    const mon = this.displayInfo(display | 0);
    const encArgs = enc === 'h264_amf'
      ? ['-c:v', 'h264_amf', '-usage', 'transcoding', '-quality', 'speed', '-rc', 'cbr']
      : ['-c:v', 'libx264', '-preset', 'veryfast', '-tune', 'zerolatency'];
    const tail = ['-pix_fmt', 'nv12', ...encArgs, '-b:v', `${mbps | 0}M`, '-g', String(fps | 0)];
    if (cap === 'gdigrab') {
      const w = mon.w - (mon.w % 2), h = mon.h - (mon.h % 2);
      return ['-f', 'gdigrab', '-framerate', String(fps | 0), '-offset_x', String(mon.x), '-offset_y', String(mon.y), '-video_size', `${w}x${h}`, '-i', 'desktop', ...tail];
    }
    return ['-f', 'lavfi', '-i', `ddagrab=output_idx=${display | 0}:framerate=${fps | 0},hwdownload,format=bgra`, ...tail];
  }
  methodLabel(idx = this.methodIdx) { const m = METHODS[idx] || METHODS[0]; return `${m.cap}/${m.enc}`; }

  // ---------- rolling video buffer ----------
  ensureWatch() {
    if (this._watch) return;
    this._watch = setInterval(() => {
      try { this.checkStale(); this.syncRing(); } catch {}
    }, 4000);
  }
  newestSegAge() {
    try {
      const files = fs.readdirSync(this.ringDir).filter((f) => f.endsWith('.ts'));
      if (!files.length) return Infinity;
      return Date.now() - Math.max(...files.map((f) => fs.statSync(path.join(this.ringDir, f)).mtimeMs));
    } catch { return Infinity; }
  }
  checkStale() {
    if (!this.ring) return;
    if (Date.now() - this.ringStartedAt < 10000) return;
    const age = this.newestSegAge();
    if (age > 8000) {
      this.log(`ring stale (${Math.round(age / 1000)}s since last segment) with ${this.methodLabel()}; restarting`);
      this.stopRing();
      this.ringError = `screen capture stalled (${this.methodLabel()})`;
      this.advanceMethod('stale buffer');
      this.scheduleRestart(1000);
      this.emit();
    } else if (this._failStreak) {
      this._failStreak = 0;
      this.log(`ring healthy with ${this.methodLabel()}`);
    }
    this.maybeProbePreferred();
  }
  // v2.6.9: gdigrab costs about a full CPU core at 2560x1080/60, ddagrab about 3%. While the ring runs on a
  // fallback method, test ddagrab + h264_amf in a side process every few minutes and switch back once it works.
  maybeProbePreferred() {
    if (this.methodIdx === 0 || !this.ring || this._probe || this.saving) return;
    if ((METHODS[this.methodIdx] || {}).cap === 'dda' && (METHODS[this.methodIdx] || {}).enc === 'h264_amf') return;
    const now = Date.now();
    if (now - this.ringStartedAt < 60000) return;
    if (!this._nextProbeAt) this._nextProbeAt = now;
    if (now < this._nextProbeAt) return;
    this._probeBackoff = Math.min((this._probeBackoff || 120000) * 2, 15 * 60000);
    this._nextProbeAt = now + this._probeBackoff;
    const c = this.S().clips;
    const dir = path.join(os.tmpdir(), 'BlurSoundsPro-probe');
    try { fs.rmSync(dir, { recursive: true, force: true }); } catch {}
    try { fs.mkdirSync(dir, { recursive: true }); } catch { return; }
    const args = ['-hide_banner', '-loglevel', 'error', '-y', ...this.videoArgs(c.video.fps, c.video.bitrateMbps, c.video.display, 'dda', 'h264_amf'),
      '-t', '8', '-f', 'segment', '-segment_time', '2', '-segment_wrap', '3', '-reset_timestamps', '1', path.join(dir, 'seg%03d.ts')];
    this.log(`probing dda/h264_amf while on ${this.methodLabel()}`);
    const p = spawn(this.ffmpeg, args, { windowsHide: true, stdio: ['pipe', 'ignore', 'pipe'] });
    this._probe = p;
    p.on('exit', (code) => {
      this._probe = null;
      let segs = 0;
      try { segs = fs.readdirSync(dir).filter((f) => f.endsWith('.ts') && fs.statSync(path.join(dir, f)).size > 0).length; } catch {}
      try { fs.rmSync(dir, { recursive: true, force: true }); } catch {}
      if (code === 0 && segs >= 2 && this.methodIdx !== 0 && this.ring && !this.saving) {
        this.log(`dda/h264_amf works again (${segs} segments); switching back from ${this.methodLabel()}`);
        this.stopRing();
        this.methodIdx = 0; this.capture = METHODS[0].cap; this.encoder = METHODS[0].enc;
        this._probeBackoff = 0;
        this.scheduleRestart(800);
        this.emit();
      } else {
        this.log(`dda/h264_amf still failing (exit ${code}, ${segs} segments); staying on ${this.methodLabel()}`);
      }
    });
    p.on('error', () => { this._probe = null; });
  }
  advanceMethod(why) {
    const cur = METHODS[this.methodIdx] || METHODS[0];
    if (isEncoderErr(why) && !isCaptureErr(why) && cur.enc === 'h264_amf') this.methodIdx = Math.min(this.methodIdx + 1, METHODS.length - 1);
    else if (cur.cap === 'dda') this.methodIdx = METHODS.findIndex((m) => m.cap === 'gdigrab') || 2;
    else this.methodIdx = (this.methodIdx + 1) % METHODS.length;
    const m = METHODS[this.methodIdx];
    this.capture = m.cap; this.encoder = m.enc;
    this.log(`next capture method: ${this.methodLabel()} (${String(why).slice(0, 240)})`);
  }
  scheduleRestart(delay) {
    if (this._restartTo) return;
    this._restartTo = setTimeout(() => { this._restartTo = null; this.syncRing(); }, delay);
  }
  syncRing() {
    this.ensureWatch();
    const c = this.S().clips;
    const want = c.enabled && c.video.enabled && !!this.ffmpeg;
    const sig = JSON.stringify([c.video, c.seconds]);
    if (this.ring && (!want || this.ring.sig !== sig)) this.stopRing();
    if (want && !this.ring && !this._restartTo) this.startRing(sig);
  }
  startRing(sig) {
    const c = this.S().clips;
    const m = METHODS[this.methodIdx] || METHODS[0];
    this.capture = m.cap; this.encoder = m.enc;
    try { fs.rmSync(this.ringDir, { recursive: true, force: true }); } catch {}
    fs.mkdirSync(this.ringDir, { recursive: true });
    const wrap = Math.ceil((c.seconds + 6) / 2) + 2;
    const args = ['-hide_banner', '-loglevel', 'error', '-y', ...this.videoArgs(c.video.fps, c.video.bitrateMbps, c.video.display, m.cap, m.enc),
      '-f', 'segment', '-segment_time', '2', '-segment_wrap', String(wrap), '-reset_timestamps', '1', path.join(this.ringDir, 'seg%03d.ts')];
    this.log(`start ring ${this.methodLabel()} display ${c.video.display} ${c.video.fps}fps`);
    const p = spawn(this.ffmpeg, args, { windowsHide: true, stdio: ['pipe', 'ignore', 'pipe'] });
    let err = '';
    p.stderr.on('data', (d) => { err += d; if (err.length > 4000) err = err.slice(-4000); });
    p.on('exit', (code) => {
      if (this.ring && this.ring.proc === p) {
        this.ring = null;
        const tail = (err.trim().split('\n').pop() || '').trim();
        this.ringError = `screen capture stopped (${code}) ${this.methodLabel()}${tail ? `: ${tail}` : ''}`;
        this.log(this.ringError);
        this._failStreak = (this._failStreak || 0) + 1;
        this.advanceMethod(tail || this.ringError);
        const delay = Math.min(30000, 2000 * Math.pow(1.6, Math.min(this._failStreak - 1, 8)));
        this.scheduleRestart(delay);
        this.emit();
      }
    });
    this.ring = { proc: p, sig }; this.ringStartedAt = Date.now(); this.ringError = '';
  }
  stopRing() { const r = this.ring; this.ring = null; if (r) { try { r.proc.stdin.write('q'); } catch {} setTimeout(() => { try { r.proc.kill(); } catch {} }, 1500); } }

  // ---------- clips ----------
  async saveClip(reason = 'hotkey') {
    if (this.saving) return { ok: false, error: 'already saving' };
    const c = this.S().clips;
    if (!c.enabled) return { ok: false, error: 'Clip buffer is off' };
    this.saving = true; this.emit();
    const T = Date.now(); const N = c.seconds;
    const dir = this.clipsDir(); const base = `Clip ${stamp(new Date(T))}`;
    const tmp = path.join(os.tmpdir(), `bsp-clip-${T}`); fs.mkdirSync(tmp, { recursive: true });
    try {
      const wav = path.join(tmp, 'audio.wav');
      const a = await this.helper.call('saveClip', { path: wav, seconds: N + 3 });
      const A = a.ok ? a.result.seconds : 0;
      // audio tracks: 1 = desktop + mic (what players play), 2 = desktop only, 3 = mic only
      const tracks = A > 0 ? [[wav, 'Desktop + mic'], [a.result.desk, 'Desktop audio'], ...(a.result.mic ? [[a.result.mic, 'Microphone']] : [])].filter(([f]) => f && fs.existsSync(f)) : [];
      const audioIn = (ss) => tracks.flatMap(([f]) => ['-ss', ss, '-i', f]);
      const audioMap = (first) => tracks.flatMap(([, title], i) => ['-map', `${first + i}:a`, `-metadata:s:a:${i}`, `title=${title}`, ...(i === 0 ? ['-disposition:a:0', 'default'] : [`-disposition:a:${i}`, '0'])]);
      let out;
      const segs = (this.ring && this.ffmpeg) ? fs.readdirSync(this.ringDir).filter((f) => f.endsWith('.ts')).map((f) => ({ f: path.join(this.ringDir, f), t: fs.statSync(path.join(this.ringDir, f)).mtimeMs }))
        .filter((x) => x.t > T - (N + 8) * 1000).sort((x, y) => x.t - y.t).map((x) => x.f) : [];
      if (segs.length && this.ffmpeg) {
        // Segments restart their timestamps (-reset_timestamps), so join them with the concat demuxer,
        // which re-times each file. Copy first: the newest segment is still being written.
        const list = segs.map((s, i) => { const d = path.join(tmp, `s${String(i).padStart(3, '0')}.ts`); fs.copyFileSync(s, d); return `file '${d.replace(/\\/g, '/').replace(/'/g, "'\\''")}'`; });
        fs.writeFileSync(path.join(tmp, 'list.txt'), list.join('\n'));
        const joined = path.join(tmp, 'joined.mp4');
        const jr = await run(this.ffmpeg, ['-hide_banner', '-y', '-f', 'concat', '-safe', '0', '-i', path.join(tmp, 'list.txt'), '-map', '0:v', '-c', 'copy', joined]);
        if (jr.code !== 0) throw new Error('could not join video buffer: ' + jr.stderr.split('\n').slice(-2).join(' '));
        const Dj = parseDuration((await run(this.ffmpeg, ['-hide_banner', '-i', joined])).stderr);
        const vt = path.join(tmp, 'v.mp4');
        await run(this.ffmpeg, ['-hide_banner', '-y', ...(Dj > N ? ['-ss', (Dj - N).toFixed(3)] : []), '-i', joined, '-c', 'copy', '-avoid_negative_ts', 'make_zero', vt]);
        const probe = await run(this.ffmpeg, ['-hide_banner', '-i', vt]);
        const Dv = parseDuration(probe.stderr) || N;
        out = path.join(dir, `${base}.mp4`);
        const args = ['-hide_banner', '-y', '-i', vt];
        if (tracks.length) args.push(...audioIn(Math.max(0, A - Dv).toFixed(3)), '-map', '0:v', ...audioMap(1), '-c:a', 'aac', '-b:a', '192k', '-shortest');
        args.push('-c:v', 'copy', '-movflags', '+faststart', out);
        const r = await run(this.ffmpeg, args);
        if (r.code !== 0) throw new Error('mux failed: ' + r.stderr.split('\n').slice(-3).join(' '));
      } else {
        if (c.video.enabled) {
          this.log(`saveClip audio-only: ring=${!!this.ring} segs=${segs.length} err=${this.ringError || 'none'}`);
          if (!this.ring) { this.syncRing(); }
        }
        if (!A) throw new Error(a.error || (c.video.enabled ? (this.ringError || 'video buffer is empty') : 'audio buffer empty'));
        out = path.join(dir, `${base}.m4a`);
        if (this.ffmpeg) {
          const r = await run(this.ffmpeg, ['-hide_banner', '-y', ...audioIn(Math.max(0, A - N).toFixed(3)), ...audioMap(0), '-c:a', 'aac', '-b:a', '192k', out]);
          if (r.code !== 0) throw new Error('encode failed');
        } else { out = path.join(dir, `${base}.wav`); fs.copyFileSync(wav, out); }
      }
      await this.thumb(out);
      const audio = a.ok ? { deskDb: a.result.deskDb, micDb: a.result.micDb, using: a.result.using } : null;
      const audioOnly = /\.(m4a|wav)$/i.test(out) && c.video.enabled;
      const note = audioOnly
        ? `Audio only — screen capture was down${this.ringError ? ` (${this.ringError})` : ''}. It will keep retrying (Desktop Duplication, then GDI).`
        : (audio && audio.deskDb < -70 ? 'desktop audio was silent — check Clips → Audio source' : undefined);
      this.lastClip = { path: out, at: T, reason, audio, audioOnly };
      return { ok: true, path: out, reason, audio, note, audioOnly };
    } catch (e) {
      return { ok: false, error: e.message };
    } finally {
      this.saving = false; try { fs.rmSync(tmp, { recursive: true, force: true }); } catch {}
      this.emit();
    }
  }

  async thumb(file) {
    if (!this.ffmpeg || !/\.(mp4|mkv|mov)$/i.test(file)) return null;
    const t = path.join(this.thumbsDir(path.dirname(file)), path.basename(file) + '.jpg');
    await run(this.ffmpeg, ['-hide_banner', '-y', '-ss', '1', '-i', file, '-frames:v', '1', '-vf', 'scale=480:-2', '-q:v', '4', t], 20000);
    return fs.existsSync(t) ? t : null;
  }

  async library(kind = 'clips') {
    const dir = kind === 'clips' ? this.clipsDir() : this.recDir();
    const items = [];
    for (const f of fs.readdirSync(dir)) {
      if (!/\.(mp4|m4a|wav|mkv)$/i.test(f)) continue;
      const p = path.join(dir, f); const st = fs.statSync(p);
      const th = path.join(dir, '.thumbs', f + '.jpg');
      items.push({ name: f.replace(/\.[^.]+$/, ''), file: p, ext: path.extname(f).slice(1).toLowerCase(), size: st.size, mtime: st.mtimeMs, thumb: fs.existsSync(th) ? th : null });
    }
    items.sort((a, b) => b.mtime - a.mtime);
    return { dir, items };
  }
  async duration(file) { if (!this.ffmpeg) return 0; return parseDuration((await run(this.ffmpeg, ['-hide_banner', '-i', file])).stderr); }

  async rename(file, name) {
    const dest = path.join(path.dirname(file), safeName(name) + path.extname(file));
    if (dest === file) return { ok: true, file };
    if (fs.existsSync(dest)) return { ok: false, error: 'A clip with that name already exists' };
    fs.renameSync(file, dest);
    const th = path.join(path.dirname(file), '.thumbs', path.basename(file) + '.jpg');
    if (fs.existsSync(th)) fs.renameSync(th, path.join(path.dirname(file), '.thumbs', path.basename(dest) + '.jpg'));
    return { ok: true, file: dest };
  }

  async trim(file, start, end) {
    if (!this.ffmpeg) return { ok: false, error: 'ffmpeg not found' };
    const ext = path.extname(file); const dest = path.join(path.dirname(file), `${path.basename(file, ext)} (trim ${stamp().slice(11)})${ext}`);
    const isVideo = /\.(mp4|mkv|mov)$/i.test(file);
    const v = isVideo ? (this.encoder === 'h264_amf' ? ['-c:v', 'h264_amf', '-quality', 'quality', '-rc', 'cqp', '-qp_i', '18', '-qp_p', '20'] : ['-c:v', 'libx264', '-preset', 'fast', '-crf', '18']) : [];
    let r = await run(this.ffmpeg, ['-hide_banner', '-y', '-ss', start.toFixed(3), '-i', file, '-t', Math.max(0.1, end - start).toFixed(3), ...v, '-c:a', 'aac', '-b:a', '192k', '-movflags', '+faststart', dest], 600000);
    if (r.code !== 0 && isVideo) r = await run(this.ffmpeg, ['-hide_banner', '-y', '-ss', start.toFixed(3), '-i', file, '-t', (end - start).toFixed(3), '-c:v', 'libx264', '-preset', 'fast', '-crf', '18', '-c:a', 'aac', dest], 600000);
    if (r.code !== 0) return { ok: false, error: r.stderr.split('\n').slice(-2).join(' ') };
    await this.thumb(dest);
    return { ok: true, file: dest };
  }

  // ---------- manual recording ----------
  async recStart() {
    if (this.rec) return { ok: false, error: 'already recording' };
    const r = this.S().record; const T = Date.now();
    const base = path.join(this.recDir(), `Recording ${stamp(new Date(T))}`);
    const tmp = path.join(os.tmpdir(), `bsp-rec-${T}`); fs.mkdirSync(tmp, { recursive: true });
    const wav = path.join(tmp, 'audio.wav');
    this.rec = { startedAt: T, wav, tmp, base, proc: null };
    this.emit('recConfig');
    const a = await this.helper.call('recStart', { path: wav });
    if (!a.ok) { this.rec = null; this.emit('recConfig'); return { ok: false, error: a.error }; }
    if (r.video && this.ffmpeg) {
      const c = this.S().clips.video; const vfile = path.join(tmp, 'video.mkv');
      this.startRecVideo(c, vfile, 0);
    }
    this.emit();
    return { ok: true };
  }
  startRecVideo(c, vfile, idx) {
    if (!this.rec) return;
    const m = METHODS[idx] || METHODS[0];
    const p = spawn(this.ffmpeg, ['-hide_banner', '-loglevel', 'error', '-y', ...this.videoArgs(c.fps, Math.max(c.bitrateMbps, 20), c.display, m.cap, m.enc), vfile], { windowsHide: true, stdio: ['pipe', 'ignore', 'pipe'] });
    let err = '';
    p.stderr.on('data', (d) => { err += d; if (err.length > 4000) err = err.slice(-4000); });
    p.on('exit', (code) => {
      if (!this.rec || this.rec.proc !== p) return;
      this.log(`rec video stopped (${code}) ${m.cap}/${m.enc} ${err.trim().split('\n').pop() || ''}`);
      this.rec.proc = null;
      if (idx + 1 < METHODS.length && this.rec && !this.rec.stopping) {
        this.startRecVideo(c, vfile, idx + 1);
      }
    });
    this.rec.proc = p; this.rec.vfile = vfile;
    this.capture = m.cap; this.encoder = m.enc;
    this.log(`rec video start ${m.cap}/${m.enc}`);
  }
  async recStop() {
    const rec = this.rec; if (!rec) return { ok: false, error: 'not recording' };
    rec.stopping = true;
    let vDone = Promise.resolve();
    if (rec.proc) { vDone = new Promise((res) => rec.proc.on('exit', res)); try { rec.proc.stdin.write('q'); } catch {} setTimeout(() => { try { rec.proc.kill(); } catch {} }, 8000); }
    const a = await this.helper.call('recStop');
    await vDone;
    this.rec = null; this.emit('recConfig');
    try {
      const A = a.ok ? a.result.seconds : 0; let out;
      if (rec.vfile && fs.existsSync(rec.vfile) && fs.statSync(rec.vfile).size > 0) {
        const Dv = parseDuration((await run(this.ffmpeg, ['-hide_banner', '-i', rec.vfile])).stderr);
        out = rec.base + '.mp4';
        const args = ['-hide_banner', '-y', '-i', rec.vfile];
        if (A > 0) args.push('-ss', Math.max(0, A - Dv).toFixed(3), '-i', rec.wav, '-map', '0:v', '-map', '1:a', '-c:a', 'aac', '-b:a', '256k');
        args.push('-c:v', 'copy', '-movflags', '+faststart', out);
        const r = await run(this.ffmpeg, args, 900000);
        if (r.code !== 0) throw new Error('mux failed');
      } else if (this.ffmpeg) {
        out = rec.base + '.m4a';
        await run(this.ffmpeg, ['-hide_banner', '-y', '-i', rec.wav, '-c:a', 'aac', '-b:a', '256k', out], 600000);
        return { ok: true, path: out, audioOnly: true, note: 'Saved audio only — screen capture failed during this recording.' };
      } else { out = rec.base + '.wav'; fs.copyFileSync(rec.wav, out); }
      await this.thumb(out);
      return { ok: true, path: out };
    } catch (e) { return { ok: false, error: e.message }; }
    finally { try { fs.rmSync(rec.tmp, { recursive: true, force: true }); } catch {} this.emit(); }
  }
  shutdown() {
    if (this._watch) { clearInterval(this._watch); this._watch = null; }
    if (this._restartTo) { clearTimeout(this._restartTo); this._restartTo = null; }
    this.stopRing(); if (this.rec && this.rec.proc) { try { this.rec.proc.kill(); } catch {} }
  }
}

module.exports = { MediaManager, findFfmpeg };
