import { useEffect, useState, useSyncExternalStore } from 'react';
import { canReadAloud, nextPiece, onRead, pauseReading, piecesOfSelection, previousPiece, readElement, readPieces, readState, stopReading } from './readAloud';
import { onReading, reading } from './reading';

/** The person's reading support choices, kept up to date. */
export function useReading() {
  return useSyncExternalStore(onReading, reading);
}

function useRead() {
  return useSyncExternalStore(onRead, readState);
}

/** A "Read aloud" button for a part of the page; shown only when the person has read aloud switched on. */
export function ReadButton({ target, language, label = 'Read aloud', title }: {
  target: () => Element | null; language?: string; label?: string; title?: string;
}) {
  const r = useReading();
  if (!r.on || !r.readAloud || !canReadAloud()) return null;
  return <button type="button" className="read-btn" data-noread title={title ?? 'Read this out loud, lighting up each word as it is said'}
    onClick={() => readElement(target(), language)}>🔊 {label}</button>;
}

/** While something is being read: a bar at the bottom of the screen to pause, skip back or forward, and stop. */
export function ReadAloudBar() {
  const s = useRead();
  useEffect(() => {
    if (!s.active) return;
    const esc = (e: KeyboardEvent) => { if (e.key === 'Escape') stopReading(); };
    addEventListener('keydown', esc);
    return () => removeEventListener('keydown', esc);
  }, [s.active]);
  useEffect(() => () => stopReading(), []);
  // Reading stops when the person goes to another page.
  useEffect(() => {
    const away = () => stopReading();
    addEventListener('hashchange', away);
    return () => removeEventListener('hashchange', away);
  }, []);
  if (!s.active) return null;
  return (
    <div className="readbar" role="region" aria-label="Reading aloud">
      <span>🔊 Reading aloud <span className="note">({s.index + 1} of {s.count})</span></span>
      <button type="button" onClick={previousPiece} title="Go back a part" aria-label="Go back a part">⏮</button>
      <button type="button" onClick={pauseReading} className="primary">{s.paused ? '▶ Carry on' : '⏸ Pause'}</button>
      <button type="button" onClick={nextPiece} title="Skip to the next part" aria-label="Skip to the next part">⏭</button>
      <button type="button" onClick={stopReading}>■ Stop</button>
    </div>
  );
}

/** With read aloud on: selecting any text shows a small Read button above it. */
export function SelectionReader() {
  const r = useReading();
  const [pick, setPick] = useState<{ x: number; y: number; range: Range } | null>(null);
  const on = r.on && r.readAloud && canReadAloud();
  useEffect(() => {
    if (!on) { setPick(null); return; }
    let timer = 0;
    const look = () => {
      clearTimeout(timer);
      timer = window.setTimeout(() => {
        const sel = getSelection();
        if (!sel || sel.isCollapsed || sel.rangeCount === 0 || !sel.toString().trim()) { setPick(null); return; }
        const range = sel.getRangeAt(0);
        const start = range.startContainer.nodeType === Node.TEXT_NODE ? range.startContainer.parentElement : range.startContainer as Element;
        if (start?.closest('textarea, input, .readbar')) { setPick(null); return; }
        const box = range.getBoundingClientRect();
        const y = box.top - 44 > 8 ? box.top - 44 : box.bottom + 50;
        setPick({ x: Math.min(Math.max(8, box.left), window.innerWidth - 110), y: Math.min(y, window.innerHeight - 44), range: range.cloneRange() });
      }, 150);
    };
    document.addEventListener('selectionchange', look);
    const hide = () => setPick(null);
    addEventListener('scroll', hide, { passive: true });
    return () => { clearTimeout(timer); document.removeEventListener('selectionchange', look); removeEventListener('scroll', hide); };
  }, [on]);
  if (!on || !pick) return null;
  return <button type="button" className="read-pick" style={{ left: pick.x, top: pick.y }}
    onMouseDown={e => e.preventDefault()} // keep the selection
    onClick={() => { readPieces(piecesOfSelection(pick.range)); setPick(null); }}>🔊 Read</button>;
}

/** A reading ruler: a soft band that follows the pointer, to keep the eye on one line. Not on touch screens. */
export function ReadingRuler() {
  const r = useReading();
  const [y, setY] = useState(-100);
  const on = r.on && r.ruler && matchMedia('(pointer: fine)').matches;
  useEffect(() => {
    if (!on) return;
    const move = (e: PointerEvent) => setY(e.clientY);
    addEventListener('pointermove', move, { passive: true });
    return () => removeEventListener('pointermove', move);
  }, [on]);
  if (!on) return null;
  return <div className="ruler" aria-hidden="true" style={{ top: y }} />;
}
