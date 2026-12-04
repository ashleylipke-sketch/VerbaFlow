import { describe, expect, it } from 'vitest';
import { cuts, MAX, wordAt } from './speakText';

describe('read aloud', () => {
  it('reads a short paragraph in one go', () => {
    expect(cuts('Hello there. How are you?')).toEqual([0]);
  });
  it('cuts a long paragraph at sentence ends, never longer than the limit', () => {
    const sentence = 'We agreed the budget for next year and the report goes out on Friday. ';
    const text = sentence.repeat(10);
    const starts = cuts(text);
    expect(starts.length).toBeGreaterThan(1);
    starts.forEach((s, i) => {
      const end = starts[i + 1] ?? text.length;
      expect(end - s).toBeLessThanOrEqual(MAX);
      if (i > 0) expect(text.slice(s - 2, s)).toBe('. ');
    });
  });
  it('cuts at a space when there is no sentence end', () => {
    const text = 'word '.repeat(100);
    const starts = cuts(text);
    starts.slice(1).forEach(s => expect(text[s - 1]).toBe(' '));
  });
  it('finds the whole word being said', () => {
    const text = 'Sam will send the report.';
    expect(wordAt(text, 4)).toEqual([4, 8]);
    expect(wordAt(text, 6)).toEqual([4, 8]);
    expect(wordAt(text, 18, 6)).toEqual([18, 25]);
    expect(text.slice(...wordAt(text, 0))).toBe('Sam');
  });
});
