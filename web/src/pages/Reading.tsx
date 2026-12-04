import { useEffect, useRef, useState } from 'react';
import { ReadButton, useReading } from '../ReadAloud';
import { canReadAloud, sample } from '../speakText';
import { BACKGROUNDS, FONTS, ReadingChoices, SIZES, SPACINGS, saveReading } from '../reading';

const SAMPLE = 'We agreed the budget for next year. Sam will send the report to everyone by Friday. Priya will book the room for the next meeting.';

/** Reading support (owner chose it, 2026-12-04): help for people with dyslexia and other learning difficulties. Each person's own. */
export default function ReadingPage() {
  const r = useReading();
  const [error, setError] = useState('');
  const [voices, setVoices] = useState<SpeechSynthesisVoice[]>([]);
  const [voice, setVoice] = useState(() => { try { return localStorage.getItem('verbaflow.readVoice') ?? ''; } catch { return ''; } });
  const preview = useRef<HTMLDivElement>(null);
  useEffect(() => {
    if (!canReadAloud()) return;
    const base = (navigator.language || 'en').split('-')[0];
    const load = () => setVoices(speechSynthesis.getVoices().filter(v => v.lang.toLowerCase().startsWith(base)));
    load();
    speechSynthesis.addEventListener('voiceschanged', load);
    return () => speechSynthesis.removeEventListener('voiceschanged', load);
  }, []);
  const change = (c: Partial<ReadingChoices>) => { setError(''); saveReading({ ...r, ...c }).catch(e => setError(e.message)); };
  const chooseVoice = (v: string) => { setVoice(v); try { if (v) localStorage.setItem('verbaflow.readVoice', v); else localStorage.removeItem('verbaflow.readVoice'); } catch { /* private window */ } };
  const choice = <T extends string | number>(name: string, value: T, list: [T, string, ...unknown[]][], set: (v: T) => void) =>
    <div className="choices" role="radiogroup" aria-label={name}>{list.map(([v, label]) =>
      <button type="button" key={String(v)} role="radio" aria-checked={value === v} className={value === v ? 'on' : ''} onClick={() => set(v)}>{label}</button>)}</div>;

  return (
    <div className="card reading-page" style={{ maxWidth: 760 }}>
      <h2>Reading support</h2>
      <p>Help for people with dyslexia and other learning difficulties: text that is easier to read, text read out loud, and simpler wording of the AI summaries.
        Only you see these choices. They follow you to any computer or phone you sign in on.</p>
      <label className="row big-switch"><input type="checkbox" checked={r.on} onChange={e => change({ on: e.target.checked })} />
        <span><strong>Turn on reading support</strong><br /><span className="note">Uses the choices below. Turn it off to go back to VerbaFlow’s usual look.</span></span></label>
      {error && <div className="error">{error}</div>}

      <fieldset className="reading-part" disabled={!r.on}>
        <legend><label><input type="checkbox" checked={r.display} onChange={e => change({ display: e.target.checked })} /> Easier to read</label></legend>
        <div className="field"><span>Font</span>{choice('Font', r.font, FONTS, v => change({ font: v }))}
          <span className="note">Lexend and Atkinson Hyperlegible were designed to be easy to read; OpenDyslexic gives each letter a heavier base.</span></div>
        <div className="field"><span>Text size</span>{choice('Text size', r.size, SIZES, v => change({ size: v }))}</div>
        <div className="field"><span>Space between letters, words and lines</span>{choice('Spacing', r.spacing, SPACINGS, v => change({ spacing: v }))}</div>
        <div className="field"><span>Background colour</span>
          <div className="choices" role="radiogroup" aria-label="Background colour">{BACKGROUNDS.map(([v, label, , card]) =>
            <button type="button" key={v} role="radio" aria-checked={r.background === v} className={r.background === v ? 'on' : ''} onClick={() => change({ background: v })}>
              {card && <span className="swatch" style={{ background: card }} />}{label}</button>)}</div></div>
        <label className="row"><input type="checkbox" checked={r.ruler} onChange={e => change({ ruler: e.target.checked })} />
          <span>Reading ruler: a coloured band follows the mouse pointer, to help keep your place on a line (not on touch screens)</span></label>
      </fieldset>

      <fieldset className="reading-part" disabled={!r.on}>
        <legend><label><input type="checkbox" checked={r.readAloud} onChange={e => change({ readAloud: e.target.checked })} /> Read aloud</label></legend>
        <p className="note">Recordings get a 🔊 Read aloud button, and selecting any text shows a 🔊 Read button. Each word lights up as it is said.
          The voices are your computer’s or phone’s own, so nothing is sent anywhere and it costs nothing.</p>
        {!canReadAloud() && <p className="error">This browser cannot read aloud. Try Microsoft Edge or Google Chrome.</p>}
        <div className="field"><span>Speed: {r.rate === 1 ? 'normal' : `${Math.round(r.rate * 100)}%`}</span>
          <input type="range" min={0.5} max={1.5} step={0.05} value={r.rate} onChange={e => change({ rate: Number(e.target.value) })} aria-label="Reading speed" style={{ width: 260 }} /></div>
        {voices.length > 0 && <div className="field"><span>Voice on this computer</span>
          <select value={voice} onChange={e => chooseVoice(e.target.value)}>
            <option value="">Choose for me</option>
            {voices.map(v => <option key={v.name} value={v.name}>{v.name}</option>)}
          </select>
          <span className="note">Voices differ between computers, so this one is remembered here only. In Microsoft Edge, voices with “Natural” in their name sound most like a person.</span></div>}
        <div className="actions"><button type="button" disabled={!r.on || !r.readAloud || !canReadAloud()} onClick={() => sample(SAMPLE)}>🔊 Try it</button></div>
      </fieldset>

      <fieldset className="reading-part" disabled={!r.on}>
        <legend><label><input type="checkbox" checked={r.simplerWording} onChange={e => change({ simplerWording: e.target.checked })} /> Simpler wording</label></legend>
        <p className="note">A meeting’s Summary card gets a Simpler wording button. AI rewrites the summary, action points and minutes in short sentences and everyday words,
          keeping every name, date and decision. The original stays as it is; you can switch between them.</p>
      </fieldset>

      <h3>How it looks</h3>
      <div className="page reading-sample" ref={preview}>
        <p>{SAMPLE}</p>
        <ReadButton target={() => preview.current} />
      </div>
      <p className="note">Also helpful: Dictate and Speech let you speak instead of type, and Check grammar on a recording suggests spelling and punctuation fixes for you to accept.</p>
    </div>
  );
}
