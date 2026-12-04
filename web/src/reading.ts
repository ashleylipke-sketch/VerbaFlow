import { api } from './api';

/** One person's reading support (Reading support page). Kept on the server, so it follows them to any computer or phone. */
export type ReadingChoices = {
  on: boolean; display: boolean; font: string; size: number; spacing: string; background: string; ruler: boolean;
  readAloud: boolean; rate: number; simplerWording: boolean;
};

export const FONTS: [string, string, string][] = [
  ['lexend', 'Lexend', "'Lexend', system-ui, sans-serif"],
  ['atkinson', 'Atkinson Hyperlegible', "'Atkinson Hyperlegible', system-ui, sans-serif"],
  ['opendyslexic', 'OpenDyslexic', "'OpenDyslexic', system-ui, sans-serif"],
  ['verdana', 'Verdana', 'Verdana, Tahoma, "DejaVu Sans", sans-serif'],
  ['standard', 'VerbaFlow’s usual font', ''],
];
export const SIZES: [number, string][] = [[100, 'Usual'], [115, 'Larger'], [130, 'Large'], [150, 'Very large']];
export const SPACINGS: [string, string][] = [['normal', 'Usual'], ['wide', 'Wider'], ['wider', 'Widest']];
/** Soft background colours: pale tints are easier on many readers than bright white. [id, label, page, card]. */
export const BACKGROUNDS: [string, string, string, string][] = [
  ['none', 'Usual', '', ''],
  ['cream', 'Cream', '#f3ead3', '#fbf6e6'],
  ['blue', 'Pale blue', '#dfe9f3', '#eef4fa'],
  ['green', 'Pale green', '#e0eedf', '#eff7ee'],
  ['yellow', 'Pale yellow', '#f4efc4', '#fdfbe2'],
  ['peach', 'Peach', '#f6e2d4', '#fdf1e8'],
  ['grey', 'Soft grey', '#e6e6e6', '#f3f3f3'],
];

const off: ReadingChoices = { on: false, display: true, font: 'lexend', size: 115, spacing: 'wide', background: 'cream', ruler: false, readAloud: true, rate: 1, simplerWording: true };
let current: ReadingChoices = off;
const listeners = new Set<() => void>();

export const reading = () => current;
export const readAloudOn = () => current.on && current.readAloud;
export const simplerOn = () => current.on && current.simplerWording;
export function onReading(f: () => void) { listeners.add(f); return () => { listeners.delete(f); }; }

function set(c: ReadingChoices) {
  current = c;
  apply(c);
  listeners.forEach(f => f());
}

/** Fetches the signed-in person's choices; called once they are signed in. */
export async function loadReading() {
  try { set(await api.get<ReadingChoices>('/me/reading')); } catch { set(off); }
}

export async function saveReading(c: ReadingChoices) {
  set(c); // shown at once; the server's tidied copy follows
  await api.put('/me/reading', c);
}

/** Puts the easier-to-read display on the page: a class on <html> and a few CSS variables the stylesheet uses. */
export function apply(c: ReadingChoices) {
  const root = document.documentElement;
  const display = c.on && c.display;
  root.classList.toggle('easy', display);
  root.dataset.spacing = display ? c.spacing : '';
  const font = FONTS.find(f => f[0] === c.font)?.[2] ?? '';
  if (display && font) root.style.setProperty('--easy-font', font); else root.style.removeProperty('--easy-font');
  root.classList.toggle('easy-font', display && !!font);
  root.style.setProperty('--rs', String(display ? c.size / 100 : 1));
  const bg = BACKGROUNDS.find(b => b[0] === c.background);
  root.classList.toggle('tinted', display && !!bg && !!bg[2]);
  if (display && bg?.[2]) { root.style.setProperty('--tint-bg', bg[2]); root.style.setProperty('--tint-card', bg[3]); }
  root.classList.toggle('ruler-on', c.on && c.ruler);
}

export function forgetReading() { set(off); }
