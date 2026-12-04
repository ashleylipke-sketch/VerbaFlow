import { scrollIntoClearView } from './clearView';
import { reading } from './reading';

/**
 * Read aloud (reading support): the browser's own voices read text on the page, lighting up each word as it is said and
 * the sentence around it, so the reader can follow. Free and on the computer itself; nothing is sent anywhere.
 * Text is read in short pieces (a paragraph, or a sentence of a long one), because some voices stop after a long stretch.
 */

/** Where each stretch of a piece's text sits in the page, so a spoken word can be found again. */
type Span = { node: Text; from: number; to: number; at: number };
export type Piece = { text: string; spans: Span[] };

export type ReadState = { active: boolean; paused: boolean; index: number; count: number };
let state: ReadState = { active: false, paused: false, index: 0, count: 0 };
let pieces: Piece[] = [];
let run = 0; // each start or skip gets a new number, so a cancelled voice finishing late is ignored
let lang = 'en-GB';
const listeners = new Set<() => void>();
export const readState = () => state;
export function onRead(f: () => void) { listeners.add(f); return () => { listeners.delete(f); }; }
function setState(s: Partial<ReadState>) { state = { ...state, ...s }; listeners.forEach(f => f()); }

export const canReadAloud = () => typeof window !== 'undefined' && 'speechSynthesis' in window && 'SpeechSynthesisUtterance' in window;

/** Things on the page that are not read: times, buttons, removed words, small notes, saved-text tags, edit boxes. */
const SKIP = 'del, button, textarea, input, select, script, style, .t, .saved-tag, .note, .cmark, [data-noread], [aria-hidden="true"], .readbar, .read-pick, .changes-bar, .banner, .para-edit';
/** A new piece starts at each of these, so a voice pauses between boxes, paragraphs and list points. */
const BLOCK = '[data-seg], [data-segs], p, li, h1, h2, h3, h4, td, th, .who, .minutes, div';

/** Longest piece read in one go; longer paragraphs are cut at sentence ends. */
export const MAX = 260;

/** Cuts text into pieces of at most MAX characters, at sentence ends where possible, else at spaces. Returns start offsets. */
export function cuts(text: string, max = MAX): number[] {
  const starts = [0];
  let from = 0;
  while (text.length - from > max) {
    const part = text.slice(from, from + max);
    let at = -1;
    for (const m of part.matchAll(/[.!?;:]["”’)]?\s+/g)) if (m.index! > max / 3) at = m.index! + m[0].length;
    if (at < 0) at = part.lastIndexOf(' ') + 1;
    if (at <= 0) at = max;
    from += at;
    starts.push(from);
  }
  return starts;
}

/** The word said at character <paramref name="i"/>: [start, end) in the piece's text. */
export function wordAt(text: string, i: number, length?: number): [number, number] {
  let s = Math.max(0, Math.min(i, text.length));
  while (s > 0 && !/\s/.test(text[s - 1])) s--;
  let e = length && length > 0 ? i + length : i;
  while (e < text.length && !/\s/.test(text[e])) e++;
  return [s, Math.max(e, s)];
}

function skipped(node: Node, root: Node) {
  const el = node.parentElement;
  if (!el) return true;
  const hit = el.closest(SKIP);
  if (hit && (root as Element).contains?.(hit) && hit !== root) return true;
  return el.getClientRects().length === 0; // hidden
}

/** Splits text nodes (with their place in the page) into pieces at block edges and line breaks. */
function build(nodes: { node: Text; from: number; to: number }[], root: Node): Piece[] {
  const out: Piece[] = [];
  let cur: Piece = { text: '', spans: [] };
  let block: Element | null = null;
  const flush = () => {
    if (cur.text.trim()) for (const p of split(cur)) out.push(p);
    cur = { text: '', spans: [] };
  };
  for (const n of nodes) {
    const b = n.node.parentElement?.closest(BLOCK) ?? null;
    if (b !== block && (root as Element).contains?.(b ?? root)) { flush(); block = b; }
    const value = n.node.data.slice(n.from, n.to);
    // A line break inside the text (minutes, typed breaks) also ends a piece.
    let pos = 0;
    for (const line of value.split('\n')) {
      if (pos > 0) flush();
      if (line) { cur.spans.push({ node: n.node, from: n.from + pos, to: n.from + pos + line.length, at: cur.text.length }); cur.text += line; }
      pos += line.length + 1;
    }
  }
  flush();
  return out;
}

/** A long piece cut into shorter ones, each keeping its place in the page. */
function split(p: Piece): Piece[] {
  // Spaces at either end are kept in the spans but the voice would only pause on them.
  const starts = cuts(p.text);
  return starts.map((s, k) => {
    const e = starts[k + 1] ?? p.text.length;
    return {
      text: p.text.slice(s, e),
      spans: p.spans.filter(x => x.at < e && x.at + (x.to - x.from) > s).map(x => {
        const a = Math.max(s, x.at), b = Math.min(e, x.at + (x.to - x.from));
        return { node: x.node, from: x.from + (a - x.at), to: x.from + (b - x.at), at: a - s };
      }),
    };
  }).filter(x => x.text.trim());
}

/** The readable text of an element, in pieces. */
export function piecesOf(root: Element): Piece[] {
  const walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT);
  const nodes: { node: Text; from: number; to: number }[] = [];
  for (let n = walker.nextNode(); n; n = walker.nextNode()) {
    const t = n as Text;
    if (t.data && !skipped(t, root)) nodes.push({ node: t, from: 0, to: t.data.length });
  }
  return build(nodes, root);
}

/** The selected text, in pieces. */
export function piecesOfSelection(range: Range): Piece[] {
  const root = range.commonAncestorContainer.nodeType === Node.TEXT_NODE ? range.commonAncestorContainer.parentElement! : range.commonAncestorContainer as Element;
  const walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT);
  const nodes: { node: Text; from: number; to: number }[] = [];
  for (let n: Node | null = root.nodeType === Node.TEXT_NODE ? root : walker.nextNode(); n; n = walker.nextNode()) {
    const t = n as Text;
    if (!range.intersectsNode(t) || !t.data) continue;
    const from = t === range.startContainer ? range.startOffset : 0;
    const to = t === range.endContainer ? range.endOffset : t.data.length;
    const el = t.parentElement;
    if (to > from && el && !el.closest('button, textarea, input, select, script, style, [aria-hidden="true"], del')) nodes.push({ node: t, from, to });
  }
  return build(nodes, document.body);
}

function rangeOf(p: Piece, a: number, b: number): Range | null {
  const first = p.spans.find(x => x.at + (x.to - x.from) > a);
  const last = [...p.spans].reverse().find(x => x.at < b);
  if (!first || !last) return null;
  const r = document.createRange();
  r.setStart(first.node, first.from + Math.max(0, a - first.at));
  r.setEnd(last.node, Math.min(last.to, last.from + (b - last.at)));
  return r;
}

type Highlights = { set(n: string, h: unknown): void; delete(n: string): void };
const highlights = (): Highlights | null => (globalThis as any).CSS?.highlights ?? null;
function mark(name: string, r: Range | null) {
  const h = highlights();
  const H = (globalThis as any).Highlight;
  if (!h || !H) return;
  if (r) h.set(name, new H(r)); else h.delete(name);
}

function clearMarks() { mark('vf-read-line', null); mark('vf-read-word', null); }

/** The voice for this language: the one chosen on this computer if it speaks it, else the best-sounding one that does. */
export function pickVoice(language: string): SpeechSynthesisVoice | null {
  const voices = speechSynthesis.getVoices();
  if (!voices.length) return null;
  const base = language.split('-')[0].toLowerCase();
  const of = (v: SpeechSynthesisVoice) => v.lang.replace('_', '-').toLowerCase();
  let chosen = '';
  try { chosen = localStorage.getItem('verbaflow.readVoice') ?? ''; } catch { /* private window */ }
  const mine = voices.find(v => v.name === chosen && of(v).startsWith(base));
  if (mine) return mine;
  const speaks = voices.filter(v => of(v).startsWith(base));
  const exact = speaks.filter(v => of(v) === language.toLowerCase());
  const pool = exact.length ? exact : speaks;
  return pool.find(v => /natural/i.test(v.name)) ?? pool.find(v => v.localService) ?? pool[0] ?? voices.find(v => v.default) ?? null;
}

/** The chosen voice and speed; a voice the browser will not take is skipped rather than stopping the reading. */
function useVoice(u: SpeechSynthesisUtterance) {
  try { const v = pickVoice(lang); if (v) u.voice = v; } catch { /* the browser's own choice */ }
  u.rate = reading().rate || 1;
}

function speak(i: number) {
  const me = ++run;
  speechSynthesis.cancel();
  if (i < 0 || i >= pieces.length) { stopReading(); return; }
  setState({ active: true, paused: false, index: i, count: pieces.length });
  const p = pieces[i];
  const lead = p.text.length - p.text.trimStart().length;
  mark('vf-read-line', rangeOf(p, lead, p.text.trimEnd().length));
  mark('vf-read-word', null);
  scrollIntoClearView(p.spans[0]?.node.parentElement ?? null, true);
  const u = new SpeechSynthesisUtterance(p.text);
  u.lang = lang;
  useVoice(u);
  u.onboundary = e => {
    if (me !== run || e.name !== 'word') return;
    const [a, b] = wordAt(p.text, e.charIndex, (e as any).charLength);
    const r = rangeOf(p, a, b);
    mark('vf-read-word', r);
    const el = r?.startContainer.parentElement;
    if (el) scrollIntoClearView(el, true);
  };
  u.onend = () => { if (me === run) speak(i + 1); };
  u.onerror = e => { if (me === run && e.error !== 'interrupted' && e.error !== 'canceled') speak(i + 1); };
  speechSynthesis.speak(u);
}

/** Starts reading these pieces from the first. <paramref name="language"/> is the text's language, such as "en-GB". */
export function readPieces(list: Piece[], language?: string) {
  if (!canReadAloud() || !list.length) return;
  pieces = list;
  lang = language && language !== 'auto' ? language : (document.documentElement.lang || navigator.language || 'en-GB');
  speak(0);
}

export const readElement = (el: Element | null, language?: string) => { if (el) readPieces(piecesOf(el), language); };

export function pauseReading() {
  if (!state.active) return;
  if (state.paused) { speechSynthesis.resume(); setState({ paused: false }); }
  else { speechSynthesis.pause(); setState({ paused: true }); }
}
export const nextPiece = () => state.active && speak(state.index + 1);
export const previousPiece = () => state.active && speak(Math.max(0, state.index - 1));
export function stopReading() {
  run++;
  if (canReadAloud()) speechSynthesis.cancel();
  clearMarks();
  pieces = [];
  setState({ active: false, paused: false, index: 0, count: 0 });
}

/** Reads a short sample, for trying a voice and speed. */
export function sample(text: string) {
  stopReading();
  const u = new SpeechSynthesisUtterance(text);
  lang = navigator.language || 'en-GB';
  u.lang = lang;
  useVoice(u);
  speechSynthesis.speak(u);
}
