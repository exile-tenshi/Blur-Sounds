// v2.5.0 Voice changer page (+ v2.7.0 real-time autotune singing voice).
import React, { useEffect, useState } from 'react';
import { Icon } from '../components/Icons.jsx';
import { Toggle, Select, MiniMeter } from '../components/Controls.jsx';
import { keyToAccel } from './Soundboard.jsx';
import Calibrate from '../components/Calibrate.jsx';

const MB = (b) => `${Math.round(b / 1048576)} MB`;
const QUAL = [
  { id: 'fast', label: 'Fast', sub: 'About 240 ms on a fast GPU. Good for quick back-and-forth; a little less smooth.' },
  { id: 'balanced', label: 'Natural', sub: 'Recommended. About 310 ms on a fast GPU. Looks ahead a little so words never sound robotic.' },
  { id: 'quality', label: 'Studio', sub: 'Smoothest, about 410 ms. For recordings and slower conversation.' },
];

const SING_PRESETS = {
  natural: { label: 'Natural Studio', sub: 'Smooth, natural pitch correction with warm studio polish', strength: 0.78, retuneMs: 42, humanize: 0.38, reverb: 0.32, polish: 0.82 },
  pop: { label: 'Pop / Rap Autotune', sub: 'Fast, tight modern pitch lock with crisp vocal presence', strength: 0.95, retuneMs: 7, humanize: 0.05, reverb: 0.38, polish: 0.90 },
  ballad: { label: 'Lush Ballad', sub: 'Expressive tuning with silky EQ and rich studio reverb', strength: 0.76, retuneMs: 55, humanize: 0.44, reverb: 0.68, polish: 0.85 },
};
const SING_SCALES = [
  { value: 'chromatic', label: 'Chromatic (any song)' },
  { value: 'auto', label: 'Auto key (detects live)' },
  { value: 'major', label: 'Major' },
  { value: 'minor', label: 'Minor' },
  { value: 'majpent', label: 'Major pentatonic' },
  { value: 'minpent', label: 'Minor pentatonic' },
  { value: 'blues', label: 'Blues' },
  { value: 'harmminor', label: 'Harmonic minor' },
];
const SING_KEYS = ['C', 'C#', 'D', 'D#', 'E', 'F', 'F#', 'G', 'G#', 'A', 'A#', 'B'].map((k, i) => ({ value: String(i), label: k }));

const ageHz = (r, g, m) => { const [y, o] = (r && r.adult) || (g === 'male' ? [130, 100] : [215, 170]); return Math.round(y * Math.pow(o / y, Math.max(0, Math.min(1, m ?? 0.5)))); };
// v2.6.4 "Voice age": a point inside an adult speaking-pitch range (never a child's)
function VoiceAge({ value, hz, onChange }) {
  const m = value ?? 0.5; const word = m < 0.25 ? 'Younger adult' : m < 0.45 ? 'Young adult' : m <= 0.6 ? 'Adult' : m < 0.8 ? 'Mature' : 'Mature, deeper';
  return <label>Voice age <span>{word} · {hz} Hz</span><input type="range" min={0} max={100} value={Math.round(m * 100)} onChange={(e) => onChange(Number(e.target.value) / 100)} />
    <span className="range-ends"><i>Younger</i><i>Mature</i></span></label>;
}
export default function Voice() {
  const [vs, setVs] = useState(null);
  const [prog, setProg] = useState({});
  const [eng, setEng] = useState({});
  const [mc, setMc] = useState(null);
  const [binding, setBinding] = useState(false);
  const [msg, setMsg] = useState('');
  useEffect(() => {
    window.bsp.invoke('vc:get').then(setVs);
    const offs = [window.bsp.onVc(setVs), window.bsp.onVcProgress((p) => setProg((o) => ({ ...o, [p.key]: p }))),
      window.bsp.onEngine((d) => setEng((d && d.engine) || {})), window.bsp.onMixer((s) => s && s.micChain && setMc(s.micChain))];
    return () => offs.forEach((f) => f && f());
  }, []);
  useEffect(() => {
    if (!binding) return;
    const h = (e) => { e.preventDefault(); const acc = keyToAccel(e); if (acc === null) return; set({ hotkey: acc }); setBinding(false); };
    window.addEventListener('keydown', h, true); return () => window.removeEventListener('keydown', h, true);
  }, [binding]);
  if (!vs) return <div className="page"><div className="empty-state panel"><Icon.vchange size={36} /><h2>Loading…</h2></div></div>;
  const v = vs.settings; const models = vs.models;
  const sing = { preset: 'natural', scale: 'chromatic', key: 0, strength: 0.78, retuneMs: 42, humanize: 0.38, reverb: 0.32, polish: 0.82, ...(v.sing || {}) };
  const set = async (p) => {
    setVs({
      ...vs,
      settings: {
        ...v, ...p,
        dsp: p.dsp ? { ...v.dsp, ...p.dsp } : v.dsp,
        sing: p.sing ? { ...sing, ...p.sing } : v.sing,
      },
    });
    setVs(await window.bsp.invoke('vc:set', p));
  };
  const setSingPreset = (id) => {
    const pr = SING_PRESETS[id] || SING_PRESETS.natural;
    set({ engine: 'sing', sing: { preset: id, strength: pr.strength, retuneMs: pr.retuneMs, humanize: pr.humanize, reverb: pr.reverb, polish: pr.polish } });
  };
  const ch = eng.changer || {};
  const voice = models.voices.find((x) => x.id === v.voice) || models.voices[0];
  const downloading = Object.values(prog).some((p) => p.state === 'downloading');
  const need = Object.entries(models.files).filter(([k, f]) => !f.present && (['contentvec', 'rmvpe'].includes(k) || (voice && voice.files && voice.files.includes(k))));
  const needBytes = need.reduce((a, [, f]) => a + f.size, 0);
  const dlErr = Object.values(prog).find((p) => p.state === 'error');
  const download = async (id) => { setMsg(''); const r = await window.bsp.invoke('vc:download', id || v.voice); setVs(r); };
  const preset = (p) => {
    if (v.engine === 'dsp') return set({ preset: p, dsp: p === 'm2f' ? { pitch: 11, formant: 11, targetHz: 191 } : { pitch: -11, formant: -12, targetHz: 114 } });
    const pick = models.voices.find((x) => x.gender === (p === 'm2f' ? 'female' : 'male') && x.ready) || models.voices.find((x) => x.id === (p === 'm2f' ? 'lyra' : 'rowan'));
    set({ preset: p, voice: pick.id, pitch: 0, autoPitch: true });
  };
  const hearOn = !!(mc && mc.monitor && mc.monitor.enabled);
  const isSing = v.engine === 'sing';
  const isDsp = v.engine === 'dsp';
  const stateText = !v.enabled ? 'Off'
    : isSing ? `Running · ${(SING_PRESETS[sing.preset] || SING_PRESETS.natural).label}`
    : isDsp ? 'Running · pitch & formant (no model)'
    : ch.state === 'running' ? `Running on ${ch.provider || '…'}` : ch.state === 'loading' ? 'Loading the voice…' : ch.state === 'error' ? 'Error' : (!voice || !voice.ready) ? 'Waiting for the voice download' : 'Starting…';
  return (
    <div className="page voice-page">
      <section className="panel vc-hero">
        <div className="row-between">
          <div><h3>Voice changer</h3><p className="muted-text small">Changes or tunes your mic voice live for Discord, VRChat, your stream and clips. Runs in your mic path before the virtual mic.</p></div>
          <div className="row-gap">
            <span className={`pill ${v.enabled && (ch.state === 'running' || isDsp || isSing) ? 'live' : v.enabled ? 'warn' : ''}`}><i />{stateText}</span>
            <Toggle on={v.enabled} onChange={(on) => set({ enabled: on, bypass: false })} label={v.enabled ? 'On' : 'Off'} />
          </div>
        </div>
        {v.enabled && <div className="ab-bar">
          <div className="seg ab">
            <button className={!v.bypass ? 'on' : ''} onClick={() => set({ bypass: false })}><b>{isSing ? 'Autotune singing' : 'Changed voice'}</b><span>{isSing ? 'Everyone hears your tuned studio vocal' : 'Everyone hears the new voice'}</span></button>
            <button className={v.bypass ? 'on' : ''} onClick={() => set({ bypass: true })}><b>My real voice</b><span>Instant A/B, no reload</span></button>
          </div>
          <div className="ab-side">
            <Toggle small on={hearOn} onChange={(on) => window.bsp.invoke('mic:chain', { monitor: { ...(mc?.monitor || { volume: 0.8 }), enabled: on } }).then((r) => r && setMc(r))} label="Hear myself" />
            <div className="chain-meters"><span>in</span><MiniMeter level={eng.micPre || 0} /><span>out</span><MiniMeter level={eng.micPost || 0} /></div>
          </div>
        </div>}
        {v.enabled && ch.state === 'error' && <p className="warn-box">The voice couldn't start: {ch.error}. Your normal mic keeps working. Try “CPU” under Performance, or re-download the voice.</p>}
        {v.enabled && hearOn && <p className="hint">“Hear myself” plays your {isSing ? 'tuned singing voice' : 'changed voice'} into your headphones (use headphones, not speakers).</p>}
        {v.enabled && <div className="vc-stats">
          <div><span>Delay</span><b>{isSing ? (ch.latencyMs || '27') : isDsp ? '≈ 47' : ch.latencyMs || '—'} ms</b></div>
          <div><span>Your pitch</span><b>{ch.inHz ? `${ch.inHz} Hz` : '—'}</b></div>
          <div><span>New pitch</span><b>{ch.outHz ? `${ch.outHz} Hz` : '—'}</b></div>
          {isSing && <div><span>Note</span><b>{ch.note || '—'}</b></div>}
          <div><span>Shift</span><b>{ch.shift != null ? `${ch.shift > 0 ? '+' : ''}${ch.shift} st` : '—'}</b></div>
          {isSing && sing.scale === 'auto' && <div><span>Key</span><b>{ch.detectedKey || 'Listening…'}</b></div>}
          {!isDsp && <div><span>{isSing ? 'CPU time' : (ch.provider || '').startsWith('DirectML') ? 'GPU time' : 'CPU time'}</span><b>{ch.inferMs != null ? `${ch.inferMs} ms` : '—'}</b></div>}
          {!isDsp && !isSing && <div><span>Dropouts</span><b className={ch.dropouts ? 'bad-text' : ''}>{ch.dropouts ?? 0}</b></div>}
        </div>}
      </section>

      <section className="panel">
        <div className="seg">
          <button className={!isDsp && !isSing ? 'on' : ''} onClick={() => set({ engine: 'ai' })}><b>AI voice</b><span>Replaces your voice with a real recorded voice (RVC). One-time download, runs on your GPU.</span></button>
          <button className={isSing ? 'on' : ''} onClick={() => set({ engine: 'sing', enabled: true, bypass: false })}><b>Autotune singing</b><span>Keeps your own voice, tunes pitch live + studio EQ, compression & reverb (~27 ms, no download).</span></button>
          <button className={isDsp ? 'on' : ''} onClick={() => set({ engine: 'dsp' })}><b>Pitch & formant</b><span>Classic shifter, no download, ~47 ms. Keeps it your voice, just higher or lower.</span></button>
        </div>
        {!isSing && <div className="row-gap wrap vc-presets">
          <span className="muted-text small">Preset</span>
          <button className={`chip${v.preset === 'm2f' ? ' on' : ''}`} onClick={() => preset('m2f')}>Male → Female</button>
          <button className={`chip${v.preset === 'f2m' ? ' on' : ''}`} onClick={() => preset('f2m')}>Female → Male</button>
        </div>}
        {isSing && <div className="row-gap wrap vc-presets">
          <span className="muted-text small">Singing preset</span>
          {Object.entries(SING_PRESETS).map(([id, pr]) => (
            <button key={id} className={`chip${sing.preset === id ? ' on' : ''}`} onClick={() => setSingPreset(id)} title={pr.sub}>{pr.label}</button>
          ))}
        </div>}
      </section>

      {!isSing && models.baseReady && <Calibrate eng={eng} voices={models.voices} current={v.voice} onApplied={() => window.bsp.invoke('vc:get').then(setVs)} />}

      {isSing ? <>
        <section className="panel vc-grid">
          <div className="fx">
            <div className="fx-head"><b>Key & scale</b><span className="fx-tag">{sing.scale === 'chromatic' ? 'works on any song' : sing.scale === 'auto' ? (ch.detectedKey || 'listening') : `${SING_KEYS[sing.key]?.label || 'C'} ${sing.scale}`}</span></div>
            <label>Scale <Select value={sing.scale} options={SING_SCALES} onChange={(val) => set({ sing: { scale: val } })} /></label>
            {sing.scale !== 'chromatic' && sing.scale !== 'auto' && (
              <label>Key <Select value={String(sing.key ?? 0)} options={SING_KEYS} onChange={(val) => set({ sing: { key: Number(val) } })} /></label>
            )}
            <p className="hint">Chromatic tunes to the nearest semitone so it works on any song without knowing the key. Pick Auto key or a specific key & scale for tighter lock.</p>
          </div>
          <div className="fx">
            <div className="fx-head"><b>Pitch correction</b><span className="fx-tag">{sing.retuneMs <= 12 ? 'hard pop' : sing.retuneMs <= 48 ? 'natural' : 'gentle'}</span></div>
            <label>Correction strength <span>{Math.round(sing.strength * 100)}%</span><input type="range" min={0} max={100} value={Math.round(sing.strength * 100)} onChange={(e) => set({ sing: { strength: Number(e.target.value) / 100 } })} /></label>
            <label>Retune speed <span>{Math.round(sing.retuneMs)} ms</span><input type="range" min={1} max={120} value={Math.round(sing.retuneMs)} onChange={(e) => set({ sing: { retuneMs: Number(e.target.value) } })} />
              <span className="range-ends"><i>Instant (Pop)</i><i>Smooth (Natural)</i></span></label>
            <label>Keep natural vibrato <span>{Math.round(sing.humanize * 100)}%</span><input type="range" min={0} max={100} value={Math.round(sing.humanize * 100)} onChange={(e) => set({ sing: { humanize: Number(e.target.value) / 100 } })} /></label>
          </div>
          <div className="fx">
            <div className="fx-head"><b>Studio vocal polish</b><span className="fx-tag">EQ · de-ess · comp · limiter</span></div>
            <label>Studio polish <span>{Math.round(sing.polish * 100)}%</span><input type="range" min={0} max={100} value={Math.round(sing.polish * 100)} onChange={(e) => set({ sing: { polish: Number(e.target.value) / 100 } })} /></label>
            <p className="hint">Cuts low-mid mud, adds vocal presence and silky air, tames harsh “s” sounds, evens out quiet and loud notes, and keeps peaks cleanly below clipping.</p>
          </div>
          <div className="fx">
            <div className="fx-head"><b>Reverb & space</b><span className="fx-tag">studio plate + subtle delay</span></div>
            <label>Reverb <span>{Math.round(sing.reverb * 100)}%</span><input type="range" min={0} max={100} value={Math.round(sing.reverb * 100)} onChange={(e) => set({ sing: { reverb: Number(e.target.value) / 100 } })} /></label>
            <p className="hint">Speech noise suppression, echo cancel, gate, and mic EQ/comp automatically pause while singing mode is active so sustained notes stay full and clean, and restore as soon as you switch it off.</p>
          </div>
        </section>
      </> : !isDsp ? <>
        <section className="panel">
          <div className="row-between"><h4 className="drawer-sub">Voice</h4>
            <div className="row-gap"><button className="ghost-btn" onClick={async () => { const r = await window.bsp.invoke('vc:import', {}); if (r && !r.ok && !r.cancelled) setMsg(r.error); else if (r && r.ok) { setVs(r.state); setMsg(''); } }}><Icon.plus size={14} />Import voice…</button>
              <button className="ghost-btn" onClick={() => window.bsp.invoke('vc:openFolder')}><Icon.folder size={14} />Models folder</button></div></div>
          <div className="vc-voices">
            <button className="vc-voice vc-sing-card" onClick={() => set({ enabled: true, engine: 'sing', bypass: false })} title="Keep your own voice with real-time pitch correction and studio vocal polish">
              <span className="vc-g sing">♪</span>
              <b>Autotune Singing</b><span>Your own voice, pitch-corrected + studio EQ, compression & reverb. Instant, no download.</span>
            </button>
            {models.voices.map((x) => (
              <button key={x.id} className={`vc-voice${v.voice === x.id ? ' on' : ''}${x.ready ? '' : ' dl'}`} onClick={() => set({ voice: x.id })} title={x.source}>
                <span className={`vc-g ${x.gender}`}>{x.gender === 'male' ? '♂' : '♀'}</span>
                <b>{x.name}</b><span>{x.desc}</span>
                {!x.ready && <em>Download needed</em>}
                {x.custom && <i className="vc-x" onClick={(e) => { e.stopPropagation(); window.bsp.invoke('vc:removeCustom', x.id).then(setVs); }}>remove</i>}
              </button>
            ))}
          </div>
          {msg && <p className="warn-box">{msg}</p>}
          {voice && !voice.ready && <div className="vc-dl">
            <div><b>{voice.name}</b> needs a one-time download of {MB(needBytes)} ({need.map(([, f]) => f.label).join(', ')}). Files come from the official RVC project and this app's GitHub release, and each one is checked against its SHA-256 before it's used.</div>
            {downloading ? <button className="ghost-btn" onClick={() => window.bsp.invoke('vc:cancel')}>Cancel</button> : <button className="primary-btn" onClick={() => download(voice.id)}>Download {MB(needBytes)}</button>}
          </div>}
          {Object.entries(prog).filter(([, p]) => p.state === 'downloading').map(([k, p]) => (
            <div key={k} className="vc-prog"><span>{models.files[k]?.label}</span><div className="upd-bar"><i style={{ width: `${Math.round((p.got / p.total) * 100)}%` }} /></div><span>{MB(p.got)} / {MB(p.total)}</span></div>))}
          {dlErr && !downloading && <p className="warn-box">{dlErr.error}</p>}
          {voice && <p className="hint">{voice.source}</p>}
        </section>

        <section className="panel vc-grid">
          <div className="fx">
            <div className="fx-head"><Toggle small on={v.autoPitch} onChange={(on) => set({ autoPitch: on })} /><b>Auto pitch</b><span className="fx-tag">recommended</span></div>
            <p className="hint">Measures your real speaking pitch and shifts it to match the chosen voice automatically.</p>
            {v.autoPitch && <VoiceAge value={v.maturity} hz={ageHz(voice, voice && voice.gender, v.maturity)} onChange={(m) => set({ maturity: m })} />}
            <label>{v.autoPitch ? 'Fine-tune' : 'Pitch shift'} <span>{v.pitch > 0 ? '+' : ''}{v.pitch} semitones</span><input type="range" min={v.autoPitch ? -6 : -18} max={v.autoPitch ? 6 : 18} step={0.5} value={v.pitch} onChange={(e) => set({ pitch: Number(e.target.value) })} /></label>
          </div>
          <div className="fx">
            <div className="fx-head"><b>Naturalness</b><span className="fx-tag">tune how it reads</span></div>
            <label>Expressiveness <span>{Math.round((v.expressive ?? 0.5) * 100)}%</span><input type="range" min={0} max={100} value={Math.round((v.expressive ?? 0.5) * 100)} onChange={(e) => set({ expressive: Number(e.target.value) / 100 })} /></label>
            <label>Keep my loudness <span>{Math.round((v.envMix ?? 0.7) * 100)}%</span><input type="range" min={0} max={100} value={Math.round((v.envMix ?? 0.7) * 100)} onChange={(e) => set({ envMix: Number(e.target.value) / 100 })} /></label>
            <div className="fx-head"><Toggle small on={v.natural !== false} onChange={(on) => set({ natural: on })} /><span className="muted-text small">Keep breaths, laughs & sighs natural</span></div>
            {v.natural !== false && <label>Natural sound blend <span>{Math.round((v.natBlend ?? 0.75) * 100)}%</span><input type="range" min={0} max={100} value={Math.round((v.natBlend ?? 0.75) * 100)} onChange={(e) => set({ natBlend: Number(e.target.value) / 100 })} /></label>}
            {models.voices.filter((x) => x.ready && x.id !== v.voice && voice && x.files && voice.files && x.files[0] === voice.files[0]).length > 0 && <>
              <label>Blend with another voice <Select value={v.blendWith || ''} options={[{ value: '', label: 'None' }, ...models.voices.filter((x) => x.ready && x.id !== v.voice && x.files[0] === voice.files[0]).map((x) => ({ value: x.id, label: x.name }))]} onChange={(val) => set({ blendWith: val || null, blend: val ? (v.blend || 0.35) : 0 })} /></label>
              {v.blendWith && <label>Mix <span>{Math.round((v.blend || 0) * 100)}%</span><input type="range" min={0} max={100} value={Math.round((v.blend || 0) * 100)} onChange={(e) => set({ blend: Number(e.target.value) / 100 })} /></label>}
            </>}
          </div>
          <div className="fx">
            <div className="fx-head"><b>Quality & delay</b><span className="fx-tag">{QUAL.find((q) => q.id === v.quality)?.label}</span></div>
            <div className="row-gap wrap">{QUAL.map((q) => <button key={q.id} className={`chip${v.quality === q.id ? ' on' : ''}`} onClick={() => set({ quality: q.id })}>{q.label}</button>)}</div>
            <p className="hint">{QUAL.find((q) => q.id === v.quality)?.sub}</p>
          </div>
          <div className="fx">
            <div className="fx-head"><b>Performance</b><span className="fx-tag">{ch.provider || (v.device === 'gpu' ? 'GPU' : 'CPU')}</span></div>
            <div className="row-gap wrap">
              <button className={`chip${v.device !== 'cpu' ? ' on' : ''}`} onClick={() => set({ device: 'gpu' })}>GPU (DirectML)</button>
              <button className={`chip${v.device === 'cpu' ? ' on' : ''}`} onClick={() => set({ device: 'cpu' })}>CPU only</button>
            </div>
            <p className="hint">GPU works on AMD, NVIDIA and Intel cards via DirectML. Switch to CPU if a heavy game needs every bit of your graphics card.</p>
          </div>
        </section>
      </> : (
        <section className="panel vc-grid">
          <div className="fx">
            <div className="fx-head"><b>Pitch</b></div>
            <div className="fx-head"><Toggle small on={v.autoPitch} onChange={(on) => set({ autoPitch: on })} /><span className="muted-text small">Auto pitch (aim for a target)</span></div>
            {v.autoPitch && <VoiceAge value={v.maturity} hz={ageHz(null, v.preset === 'f2m' ? 'male' : 'female', v.maturity)} onChange={(m) => set({ maturity: m })} />}
            {v.autoPitch
              ? <label>Fine-tune <span>{v.pitch > 0 ? '+' : ''}{v.pitch || 0} semitones</span><input type="range" min={-6} max={6} step={0.5} value={v.pitch || 0} onChange={(e) => set({ pitch: Number(e.target.value) })} /></label>
              : <label>Pitch <span>{v.dsp.pitch > 0 ? '+' : ''}{v.dsp.pitch} semitones</span><input type="range" min={-24} max={24} step={0.5} value={v.dsp.pitch} onChange={(e) => set({ dsp: { pitch: Number(e.target.value) } })} /></label>}
          </div>
          <div className="fx">
            <div className="fx-head"><b>Formant</b><span className="fx-tag">vocal-tract size</span></div>
            <label>Formant shift <span>{v.dsp.formant > 0 ? '+' : ''}{v.dsp.formant}%</span><input type="range" min={-18} max={v.preset === 'f2m' ? 10 : 14} value={v.dsp.formant} onChange={(e) => set({ dsp: { formant: Number(e.target.value) } })} /></label>
            <p className="hint">Moves the resonances separately from the pitch: about +8 to +14% sounds like an adult woman, −8 to −15% an adult man. More than that sounds like a child or a cartoon, so it's capped.</p>
          </div>
        </section>
      )}

      <section className="panel">
        <div className="row-between">
          <div><h4 className="drawer-sub">Hotkey</h4><p className="hint">Switches between your changed and your real voice from any game. Turns the changer on if it's off.</p></div>
          <button className={`hotkey${binding ? ' binding' : ''}`} onClick={() => setBinding(true)}>{binding ? 'Press keys… (Esc clears)' : v.hotkey || 'Set hotkey'}</button>
        </div>
        {vs.hotkeyError && <p className="hint warn-text">{vs.hotkeyError} is in use by another app. Pick a different one.</p>}
      </section>

      <p className="hint pad">How natural it sounds depends on your mic and room: a clean, close mic gives the best result. Autotune singing keeps your own voice; AI voices change who you sound like. Only use voices you have the right to use.</p>
    </div>
  );
}
