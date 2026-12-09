import { AssignOptions } from '../assignOptions';
import DueDate, { todayIso } from '../DueDate';
import { scrollIntoClearView } from '../clearView';
import AttachmentsCard from '../AttachmentsCard';
import NotesCard from '../NotesCard';
import CommentsCard, { CommentPicker, commentMarks, type CommentList, type CommentMark, type CommentRow } from '../CommentsCard';
import RetentionLine from '../RetentionLine';
import type { RefObject } from 'react';
import { createContext, useCallback, useContext, useEffect, useMemo, useRef, useState } from 'react';
import LanguagePicker from '../LanguagePicker';
import { ExportMenu } from '../ExportMenu';
import GrammarCard from '../GrammarCard';
import TranslationCard from '../TranslationCard';
import { docLabel } from '../DocumentType';
import { paragraphMarkers, paragraphPieces, type Piece } from '../paragraphs';
import { api, describeAudit, fmtDate, fmtLen, type AuditEvent, type Detail, type Outputs, type Transcript, type UserView } from '../api';
import { activeSegmentIndex, activeWordIndex, wordsFor } from '../words';
import { diffWords } from '../diff';
import PlayerBar from '../PlayerBar';
import { countIn, swapsIn } from '../replace';
import { typingTarget, undoLabel } from '../undo';
import { ReadButton } from '../ReadAloud';
import SimplerSummary from '../SimplerSummary';

/** A textarea grows to show all its text, so nobody has to scroll inside it. */
function useFit(text: string) {
  const ref = useRef<HTMLTextAreaElement>(null);
  useEffect(() => { const el = ref.current; if (!el) return; el.style.height = 'auto'; el.style.height = `${el.scrollHeight + 2}px`; }, [text]);
  return ref;
}

/** Lets an Edit button pause the recording while the person types, and carry on playing once they save or cancel. */
const EditPause = createContext<{ pause: () => void; resume: () => void }>({ pause: () => undefined, resume: () => undefined });

/** `at` and `seg`: a moment to open at (from Search): the player is moved there and the passage shown and lit up. */
export default function ItemPage({ id, at, seg }: { id: string; at?: number; seg?: string }) {
  const [d, setD] = useState<Detail | null>(null);
  const [t, setT] = useState<Transcript | null>(null);
  const [o, setO] = useState<Outputs | null>(null);
  const [audit, setAudit] = useState<AuditEvent[]>([]);
  const [users, setUsers] = useState<UserView[]>([]);
  const [audioUrl, setAudioUrl] = useState('');
  const [error, setError] = useState('');
  const [busy, setBusy] = useState(false);
  const [retryLang, setRetryLang] = useState('');
  const [rerunSpeakers, setRerunSpeakers] = useState('');
  const [rerunMethod, setRerunMethod] = useState('');
  const [rerunAudio, setRerunAudio] = useState('');
  const [rerunModel, setRerunModel] = useState('');
  const [rerunLang, setRerunLang] = useState('');
  const [rerunService, setRerunService] = useState('');
  const [assignTo, setAssignTo] = useState('');
  const [reason, setReason] = useState('');
  const [assignDue, setAssignDue] = useState('');
  const [reopenReason, setReopenReason] = useState('');
  const [deleteReason, setDeleteReason] = useState('');
  const [open, setOpen] = useState<'reopen' | 'delete' | null>(null);
  const [showAudit, setShowAudit] = useState(false);
  const player = useRef<HTMLMediaElement>(null);
  // The pinned player's height, so a box scrolled into view (a typed edit, Tab) is not left underneath it.
  const playerBox = useRef<HTMLDivElement>(null);
  useEffect(() => {
    const el = playerBox.current;
    const root = document.documentElement.style;
    if (!el || typeof ResizeObserver === 'undefined') return;
    const set = () => root.setProperty('--player-h', `${el.offsetHeight + 12}px`);
    set();
    const ro = new ResizeObserver(set); ro.observe(el);
    return () => { ro.disconnect(); root.removeProperty('--player-h'); };
  }, [audioUrl]);
  const [pos, setPos] = useState({ seg: -1, word: -1 });
  const [playing, setPlaying] = useState(false);
  // Tracked changes show while the transcript is a draft and are tucked away once it is approved. The reader can override either way.
  const [changesChoice, setChangesChoice] = useState<boolean | null>(null);
  // After a correction ("Rhys" to "Reiss"), the same words elsewhere in the transcript, offered for changing in one go.
  const [offers, setOffers] = useState<{ from: string; to: string; count: number }[]>([]);
  // Comments on words of the text, and the one to bring into view (from a bell notice, or a 💬 mark in the text).
  const [comments, setComments] = useState<CommentList | null>(null);
  const [commentFocus, setCommentFocus] = useState<string | null>(() => /[?&]comment=([0-9a-f-]{36})/.exec(location.hash)?.[1] ?? null);
  const marks = useMemo(() => commentMarks(comments), [comments]);
  const textArea = useRef<HTMLDivElement>(null);
  const summaryCard = useRef<HTMLDivElement>(null);

  const load = useCallback(async () => {
    try {
      const det = await api.item(id); setD(det);
      api.users().then(setUsers);
      api.transcript(id).then(setT).catch(() => setT(null));
      api.outputs(id).then(setO).catch(() => setO(null));
      api.audit(id).then(setAudit).catch(() => setAudit([]));
      api.get<CommentList>(`/items/${id}/comments`).then(setComments).catch(() => setComments(null));
    } catch (e: any) { setError(e.message); }
  }, [id]);
  useEffect(() => { load(); const i = setInterval(() => { if (d?.processingState === 'Processing') load(); }, 3000); return () => clearInterval(i); }, [load, d?.processingState]);
  // A meeting video is too big to load whole: it plays through a short-lived link that streams it. Audio loads whole.
  const isVideo = d === null ? null : d.video;
  const removed = !!d?.recordingRemoved;
  useEffect(() => {
    if (isVideo === null || removed) return;
    let url = '';
    if (isVideo) api.post(`/items/${id}/play`).then(r => setAudioUrl(r.url)).catch(() => setAudioUrl(''));
    else api.audio(id).then(b => { url = URL.createObjectURL(b); setAudioUrl(url); }).catch(() => setAudioUrl(''));
    return () => { if (url) URL.revokeObjectURL(url); };
  }, [id, isVideo, removed]);

  // Follow the audio: read its position about 60 times a second while it plays, and only re-render when the word changes.
  const segs = t?.segments ?? [];
  const timed = useMemo(() => segs.map(sg => wordsFor(sg)), [t]); // eslint-disable-line react-hooks/exhaustive-deps
  const track = useCallback(() => {
    const a = player.current;
    if (!a || !t) return;
    const ms = a.currentTime * 1000;
    const seg = activeSegmentIndex(t.segments, ms);
    const word = seg < 0 ? -1 : activeWordIndex(timed[seg], ms);
    setPos(p => (p.seg === seg && p.word === word ? p : { seg, word }));
  }, [t, timed]);
  useEffect(() => {
    const a = player.current;
    if (!a) return;
    let raf = 0;
    const loop = () => { track(); raf = requestAnimationFrame(loop); };
    const onPlay = () => { setPlaying(true); cancelAnimationFrame(raf); loop(); };
    const onStop = () => { setPlaying(false); cancelAnimationFrame(raf); track(); };
    a.addEventListener('play', onPlay); a.addEventListener('pause', onStop); a.addEventListener('ended', onStop); a.addEventListener('seeked', track);
    if (!a.paused) onPlay();
    return () => { cancelAnimationFrame(raf); a.removeEventListener('play', onPlay); a.removeEventListener('pause', onStop); a.removeEventListener('ended', onStop); a.removeEventListener('seeked', track); };
  }, [track, audioUrl]);
  // Recordings made in the browser have no length stored in the file, which stops seeking. Reading to the end once fixes it.
  // Where the player starts: the beginning, or the moment Search pointed at.
  const startAt = useRef(0);
  const fixDuration = () => {
    const a = player.current;
    if (!a || a.duration !== Infinity) return;
    const back = () => { a.removeEventListener('timeupdate', back); a.currentTime = startAt.current; };
    a.addEventListener('timeupdate', back);
    a.currentTime = 1e101;
  };
  const approved = d?.row.statusCode === 'Completed' || d?.row.statusCode === 'Purged';
  const showChanges = changesChoice ?? !approved;
  const editedCount = segs.filter(x => x.originalText !== null).length;
  // A person's saved corrections; the app's own versions (machine text, crossed-out restarts) do not count.
  const corrections = t ? t.versions.filter(v => v.kind !== 'MachineV1' && v.kind !== 'AutoTidy').length : 0;
  // Only playback that Edit stopped is started again; a recording that was not playing stays stopped.
  const pausedForEdit = useRef(false);
  const editPause = useMemo(() => ({
    pause: () => { const a = player.current; if (a && !a.paused) { a.pause(); pausedForEdit.current = true; } },
    resume: () => { if (!pausedForEdit.current) return; pausedForEdit.current = false; player.current?.play().catch(() => undefined); },
  }), []);
  // Undo takes back the last change and Redo brings it back; Ctrl + Z and Ctrl + Y (or Ctrl + Shift + Z) do the same
  // when the cursor is not in a text box (which has its own undo).
  const canStep = !!(d?.canEditTranscript && d.processingState !== 'Processing');
  const canUndo = canStep && !!t?.undo;
  const canRedo = canStep && !!t?.redo;
  const step = (which: 'undo' | 'redo') => { setOffers([]); return run(() => api.post(`/items/${id}/${which}`)); };
  const stepKey = useRef<{ undo: boolean; redo: boolean; step: typeof step }>({ undo: false, redo: false, step });
  stepKey.current = { undo: canUndo, redo: canRedo, step };
  // Shown in the pinned player bar, so they stay on screen while scrolling (in the heading when there is no player).
  const undoButtons = canStep && t ? <span className="undo">
    <button disabled={!canUndo} title={canUndo ? `Takes back: ${undoLabel(t.undo!)} (Ctrl + Z)` : 'Nothing to undo'} onClick={() => step('undo')}>↶ Undo</button>
    <button disabled={!canRedo} title={canRedo ? `Brings back: ${undoLabel(t.redo!)} (Ctrl + Y)` : 'Nothing to redo'} onClick={() => step('redo')}>↷ Redo</button></span> : null;
  useEffect(() => {
    const key = (e: KeyboardEvent) => {
      if (!(e.ctrlKey || e.metaKey) || e.altKey || typingTarget(e.target)) return;
      const k = e.key.toLowerCase();
      const which = k === 'z' && !e.shiftKey ? 'undo' : (k === 'y' && !e.shiftKey) || (k === 'z' && e.shiftKey) ? 'redo' : null;
      if (!which || !stepKey.current[which]) return;
      e.preventDefault();
      stepKey.current.step(which);
    };
    addEventListener('keydown', key);
    return () => removeEventListener('keydown', key);
  }, []);
  // Ctrl + Space plays or pauses from anywhere on the page, including while typing a correction.
  useEffect(() => {
    const key = (e: KeyboardEvent) => {
      if (!e.ctrlKey || e.code !== 'Space') return;
      const a = player.current; if (!a) return;
      e.preventDefault();
      if (a.paused) a.play().catch(() => undefined); else a.pause();
    };
    addEventListener('keydown', key);
    return () => removeEventListener('keydown', key);
  }, []);
  // Looks at what a saved correction swapped, and counts the same words in the other boxes.
  const offerSwaps = (edits: [string, string][]) => {
    if (!t) return;
    const found: { from: string; to: string; count: number }[] = [];
    for (const [sid, text] of edits) {
      const before = t.segments.find(x => x.id === sid)?.text ?? '';
      const others = t.segments.filter(x => !edits.some(([e]) => e === x.id)).map(x => x.text);
      for (const sw of swapsIn(before, text)) {
        const count = countIn(others, sw.from);
        if (count > 0 && !found.some(f => f.from === sw.from && f.to === sw.to)) found.push({ ...sw, count });
      }
    }
    setOffers(found.slice(0, 3));
  };
  const replaceAll = (from: string, to: string) => run(async () => {
    await api.post(`/items/${id}/replace`, { from, to });
    setOffers(v => v.filter(x => x.from !== from || x.to !== to));
  });
  const seek = (ms: number) => { const a = player.current; if (!a) return; a.currentTime = ms / 1000; a.play().catch(() => undefined); };
  // A comment's words in the text: scrolled into view and outlined; the player is put there without playing.
  const showComment = (c: CommentRow) => {
    const a = player.current;
    if (a) a.currentTime = c.atMs / 1000;
    const word = c.place && document.querySelector<HTMLElement>(`[data-cseg="${CSS.escape(c.place.segmentId)}"][data-ci="${c.place.from}"]`);
    const el = (word?.closest<HTMLElement>('.seg, .para')) ?? null;
    if (!el) return;
    scrollIntoClearView(el);
    // After the player has moved, which re-draws the passage being read.
    setTimeout(() => { el.classList.add('found'); setTimeout(() => el.classList.remove('found'), 4000); }, 300);
  };
  // Opened from Search: show the passage that matched (once), and put the player there without starting it.
  const jumped = useRef('');
  useEffect(() => {
    if (!seg || !t || jumped.current === `${id}/${seg}`) return;
    const el = document.querySelector<HTMLElement>(`[data-seg="${CSS.escape(seg)}"], [data-segs~="${CSS.escape(seg)}"]`);
    if (!el) return;
    jumped.current = `${id}/${seg}`;
    scrollIntoClearView(el);
    el.classList.add('found');
    setTimeout(() => el.classList.remove('found'), 4000);
  }, [id, seg, t]);
  useEffect(() => {
    const a = player.current;
    startAt.current = at !== undefined && at > 0 ? at / 1000 : 0;
    if (a && startAt.current > 0 && audioUrl) {
      // A recording made in the browser first has to be read to its end (fixDuration), which then comes back here.
      const go = () => { if (Number.isFinite(a.duration) && a.currentTime === 0) a.currentTime = startAt.current; };
      if (a.readyState >= 1) go(); else a.addEventListener('loadedmetadata', go, { once: true });
    }
  }, [at, audioUrl]);

  const run = async (fn: () => Promise<unknown>) => { setError(''); try { await fn(); await load(); } catch (e: any) { setError(e.message); } };
  const download = () => run(async () => { const b = await api.audio(id, true); const a = document.createElement('a'); a.href = URL.createObjectURL(b); a.download = d!.originalFileName ?? 'audio'; a.click(); });

  if (!d) return <div className="card">{error ? <span className="error">{error}</span> : 'Loading…'}</div>;
  const r = d.row, acts = new Set(r.actions);
  const assignee = users.filter(u => !u.isSupport);
  // A dictation is one person's text: no speakers to name, no summary, and Export gives the text alone.
  // Speech mode's items are dictations whose text was typed live: shown and handled the same way.
  const dictate = d.mode !== 'Meeting';
  // The voice reading aloud speaks the recording's first language (an automatic choice reads in the browser's language).
  const readLang = d.spokenLanguages && d.spokenLanguages !== 'auto' && d.spokenLanguages.split(',')[0].includes('-') ? d.spokenLanguages.split(',')[0].trim() : undefined;

  return (
    <EditPause.Provider value={editPause}>
      <p className="back">{d.mode === 'Speech' ? <a href="#/speech">← Back to Speech</a> : dictate ? <a href="#/dictate">← Back to Dictate</a> : <a href="#/">← Back to Meeting</a>}</p>
      <div className="card">
        <div className="item-head">
          <h2>{r.name} {r.tags.map(x => <span key={x} className="tag">{x}</span>)}</h2>
          <div className="item-head-side">
            <DueDate key={r.dueDate ?? ''} id={id} due={r.dueDate} done={r.statusCode === 'Completed' || r.statusCode === 'Purged'} canSet={!!d.canSetDueDate} onDone={load} />
            {d.canExport && t && <ExportMenu id={id} approved={approved} dictate={dictate} documentType={d.documentType} onDone={load}
            recording={!removed && !!audioUrl} video={d.video} />}
          </div>
        </div>
        <div className="note">
          <span className="pill">{r.status}</span> · {fmtLen(r.lengthMs)} · Owner {d.owner} · You are: {d.role} · Created {fmtDate(r.createdOn)}
          {r.assignedTo && <> · Assigned to {r.assignedTo}</>}
          {d.attendees && d.attendees.length > 0 && <> · Also for {d.attendees.join(', ')}</>}
          {d.introduced && <> · Introduced at the start: {d.introduced.join(', ')}</>}
          {d.approvedAt && <> · Approved by {d.approvedBy} on {fmtDate(d.approvedAt)}</>}
        </div>
        {d.deletedAt && <div className="banner">This recording was deleted by {d.deletedBy} on {fmtDate(d.deletedAt)}. Reason: {d.deleteReason}. Its audio, transcript and summary have been removed; the history below is kept.</div>}
        {d.recordingRemoved && <div className="banner">{d.recordingRemoved}</div>}
        {!d.deletedAt && <RetentionLine id={id} />}
        {acts.has('change-recording') && <p className="note">Need to add something or re-record part of it? <a className="btn primary" href={`#/dictate/record/${id}`}>Insert or Amend</a></p>}
        {r.statusCode === 'Draft' && <div className="banner">This {d.mode === 'Speech' ? 'item' : 'dictation'} is not finished yet, so it has not been converted to text.
          {acts.has('continue') ? <> <a className="btn primary" href={d.mode === 'Speech' ? `#/speech/live/${id}` : `#/dictate/record/${id}`}>{d.mode === 'Speech' ? 'Carry on speaking' : 'Carry on dictating'}</a></>
            : ` Only the person who ${d.mode === 'Speech' ? 'spoke' : 'dictated'} it can carry on with it.`}</div>}
        {d.processingState === 'Processing' && <div className="banner">Transcribing… this page updates itself when it is ready.</div>}
        {d.failureReason && <div className="banner">Conversion failed: {d.failureReason}
          {acts.has('retry') && <div className="actions" style={{ marginTop: 8 }}>
            <LanguagePicker value={retryLang || d.spokenLanguages} onChange={setRetryLang} />
            <button className="primary" onClick={() => run(() => api.post(`/items/${id}/retry`, { spokenLanguages: retryLang || d.spokenLanguages }))}>Retry conversion</button>
            <span className="note">The recording is safe. Retrying starts the conversion again from the original audio.</span></div>}</div>}
        {d.markers.length > 0 && <div className="note">Markers: {d.markers.map(m => `${fmtLen(m.offsetMs)} ${m.type}${m.note ? ` (${m.note})` : ''}`).join(' · ')}</div>}
        {d.chain.length > 1 && <div className="note">Versions: {d.chain.map(c => <span key={c.id}>{c.isCurrent ? <b>v{c.versionNo}</b> : <a href={`#/items/${c.id}`}>v{c.versionNo}</a>} ({c.status}){' '}</span>)}</div>}
        {error && <div className="error">{error}</div>}
        {/* Everything you can do with the recording, on one line; Reopen and Delete open their reason box only when clicked. */}
        <div className="actions item-actions">
          {acts.has('accept') && <button className="primary" onClick={() => run(() => api.post(`/items/${id}/accept`))}>Accept</button>}
          {acts.has('return') && <button onClick={() => run(() => api.post(`/items/${id}/return`))}>Return to owner</button>}
          {acts.has('approve') && <button className="primary" onClick={() => { if (confirm('Approving locks this item. Continue?')) run(() => api.post(`/items/${id}/approve`)); }}>Approve</button>}
          {(acts.has('assign') || acts.has('reassign')) && <span className="inline-group">
            <select aria-label={acts.has('reassign') ? 'Reassign to' : 'Assign to'} value={assignTo} onChange={e => setAssignTo(e.target.value)}>
              <option value="">{acts.has('reassign') ? 'Reassign to…' : 'Assign to…'}</option><option value="none">Nobody (take back)</option>
              <AssignOptions users={assignee} ownerIds={[d.row.ownerId]} />
            </select>
            {acts.has('reassign') && assignTo && <input placeholder="Reason (required)" value={reason} onChange={e => setReason(e.target.value)} />}
            {assignTo && assignTo !== 'none' && <label className="note">Due by <input type="date" aria-label="Due by (optional)" min={todayIso()} value={assignDue || r.dueDate || ''} onChange={e => setAssignDue(e.target.value)} /></label>}
            {assignTo && <button onClick={() => run(async () => {
              await api.post(`/items/${id}/assign`, { userId: assignTo === 'none' ? null : assignTo, reason: reason || null, dueDate: assignTo !== 'none' && assignDue ? assignDue : null });
              setAssignTo(''); setAssignDue(''); })}>Apply</button>}
          </span>}
          {audioUrl && d.canDownloadAudio && <button onClick={download}>{d.video ? 'Download video' : 'Download audio'}</button>}
          {acts.has('request-reopen') && open !== 'reopen' && <button onClick={() => setOpen('reopen')}>Reopen…</button>}
          {(acts.has('delete') || acts.has('request-delete')) && open !== 'delete' && <button className="danger" onClick={() => setOpen('delete')}>Delete…</button>}
        </div>
        {open === 'reopen' && acts.has('request-reopen') && <div className="inline-form">
          <div className="actions"><input autoFocus placeholder="Why does this need reopening?" value={reopenReason} onChange={e => setReopenReason(e.target.value)} style={{ minWidth: 280 }} />
            <button disabled={!reopenReason.trim()} onClick={() => run(async () => { await api.post(`/items/${id}/reopen`, { reason: reopenReason }); setReopenReason(''); setOpen(null); })}>Request reopen</button>
            <button onClick={() => setOpen(null)}>Cancel</button></div>
          <div className="note">Needs approval from two different administrators.</div></div>}
        {open === 'delete' && (acts.has('delete') || acts.has('request-delete')) && <div className="inline-form">
          <div className="actions"><input autoFocus placeholder="Why should this be deleted?" value={deleteReason} onChange={e => setDeleteReason(e.target.value)} style={{ minWidth: 280 }} />
            {acts.has('delete')
              ? <button className="danger" disabled={!deleteReason.trim()} onClick={() => {
                  if (confirm('This permanently removes the recording, its transcript and its summary. Only a record that it was deleted, by whom and why, is kept. Continue?'))
                    run(async () => { await api.post(`/items/${id}/delete`, { reason: deleteReason }); setDeleteReason(''); setAudioUrl(''); setOpen(null); });
                }}>Delete</button>
              : <button className="danger" disabled={!deleteReason.trim()} onClick={() => run(async () => { await api.post(`/items/${id}/delete-request`, { reason: deleteReason }); setDeleteReason(''); setOpen(null); })}>Ask to delete</button>}
            <button onClick={() => setOpen(null)}>Cancel</button></div>
          <div className="note">{acts.has('delete')
            ? 'Removes the recording, transcript and summary for good. The history keeps a record of the deletion.'
            : 'This recording was approved before, so two different administrators must agree (an administrator who asks counts as one). Every version, including the approved one, is then removed for good.'}</div></div>}
      </div>

      {!d.deletedAt && <AttachmentsCard id={id} onChange={() => api.audit(id).then(setAudit).catch(() => {})} />}
      {!d.deletedAt && <NotesCard id={id} onChange={() => api.audit(id).then(setAudit).catch(() => {})} />}

      <div className="withPlayer">
      {audioUrl && <div ref={playerBox} className={d.video ? 'player video' : 'player'}>{d.video
        ? <video ref={player as RefObject<HTMLVideoElement>} controls playsInline preload="metadata" src={audioUrl} />
        : <audio ref={player as RefObject<HTMLAudioElement>} controls src={audioUrl} onLoadedMetadata={fixDuration} style={{ width: '100%' }} />}
        <PlayerBar player={player} playing={playing}>{undoButtons}</PlayerBar></div>}
      <div className="split">
        <div className="card" ref={textArea}>
          <h2>{dictate ? docLabel(d.documentType) : 'Transcript'} {t && <span className="note">version {t.versionNo} · {t.engine}</span>}
            {t && <ReadButton target={() => textArea.current} language={readLang} />}
            {!audioUrl && undoButtons}</h2>
          {!t && <p className="note">{d.processingState === 'Processing' ? 'Not ready yet.' : 'No transcript.'}</p>}
          {t && !dictate && <p className="note">Speakers: {t.speakers.map(s => (
            <span key={s.id} style={{ marginRight: 10 }}>{s.name}{d.canEditTranscript && <> <button onClick={() => { const n = prompt('Rename speaker', s.name); if (n?.trim()) run(() => api.put(`/items/${id}/speakers/${s.id}`, { name: n.trim() })); }}>Rename</button></>}</span>))}</p>}
          {t && editedCount > 0 && <div className="changes-bar">
            <label><input type="checkbox" checked={showChanges} onChange={e => setChangesChoice(e.target.checked)} /> Show tracked changes</label>
            <span className="note">{editedCount} passage{editedCount === 1 ? '' : 's'} edited
              {showChanges ? <> · <ins>Added or changed text</ins> · <del>Original text</del></> : ' · hidden'}
              {approved && ' · approved version'}</span></div>}
          {audioUrl && t && <p className="note">Press play to follow along. Click any word to jump the audio to it.</p>}
          {offers.map(x => <div key={x.from + '|' + x.to} className="banner" role="status">
            You changed “{x.from}” to “{x.to}”. The same words appear {x.count} more time{x.count === 1 ? '' : 's'} in this transcript.
            <div className="actions" style={{ marginTop: 6 }}>
              <button className="primary" onClick={() => replaceAll(x.from, x.to)}>Change {x.count === 1 ? 'it' : `all ${x.count}`}</button>
              <button onClick={() => setOffers(v => v.filter(y => y !== x))}>Leave them</button>
              <span className="note">Tip: add “{x.to}” on the <a href="#/vocabulary">Vocabulary</a> page so it is heard right next time.</span></div></div>)}
          {comments?.canAdd && t && <CommentPicker id={id} area={textArea} onAdded={(l, nid) => { setComments(l); setCommentFocus(nid); api.audit(id).then(setAudit).catch(() => {}); }} />}
          {dictate && t && <DocumentView marks={marks} onMark={setCommentFocus} d={d} t={t} timed={timed} pos={pos} playing={playing} canSeek={!!audioUrl} onSeek={seek}
            editable={d.canEditTranscript} showChanges={showChanges}
            onSave={async edits => { for (const [sid, text] of edits) await api.put(`/items/${id}/segments/${sid}`, { text }); offerSwaps(edits); }} onSaved={load} onError={setError}
            onJoin={sid => run(() => api.post(`/items/${id}/segments/${sid}/join`))} />}
          {!dictate && t?.segments.map((s, i) => (s.text || (showChanges && s.originalText !== null)) && <SegmentRow
            canMerge={d.canEditTranscript && !!s.text && t.segments.slice(0, i).some(x => x.text)}
            onMerge={() => run(() => api.post(`/items/${id}/segments/${s.id}/merge`))} marks={marks.get(s.id)} onMark={setCommentFocus}
            speakers={t.speakers} onGive={g => run(() => api.post(`/items/${id}/segments/${s.id}/speaker`, g))} key={s.id} s={s} words={timed[i] ?? []} active={pos.seg === i} activeWord={pos.seg === i ? pos.word : -1}
            playing={playing} canSeek={!!audioUrl} onSeek={seek} editable={d.canEditTranscript} hideSpeaker={dictate}
            showChanges={showChanges}
            onSave={text => run(async () => { await api.put(`/items/${id}/segments/${s.id}`, { text }); offerSwaps([[s.id, text]]); })} />)}
          {!d.canEditTranscript && t && <p className="note">This transcript is read-only for you right now.</p>}
        </div>
        <div>
          {t && <CommentsCard id={id} list={comments} setList={setComments} focus={commentFocus} onShow={showComment}
            onChange={() => api.audit(id).then(setAudit).catch(() => {})} />}
          {t && d.canEditTranscript && d.processingState !== 'Processing' && <GrammarCard itemId={id} onSaved={load} />}
          {t && !d.deletedAt && <TranslationCard key={t.versionNo} id={id} onChange={() => api.audit(id).then(setAudit).catch(() => {})} />}
          {t && !dictate && (o || d.canEditTranscript) && <div className="card" ref={summaryCard}><h2>Summary{o && <ReadButton target={() => summaryCard.current} language={readLang} />}</h2>
            {!o && <p className="note">{d.processingState === 'Processing' ? 'Not ready yet.' : 'No summary yet.'}</p>}
            {o && <SimplerSummary id={id} o={o} />}
            {d.canEditTranscript && d.processingState !== 'Processing' && <div className="actions">
              <button disabled={busy} onClick={() => { setBusy(true); run(() => api.post(`/items/${id}/outputs/regenerate`)).finally(() => setBusy(false)); }}>
                {busy ? 'Writing…' : o ? 'Regenerate from current transcript' : 'Create summary'}</button></div>}
          </div>}
          {acts.has('rerun') && t && d.processingState !== 'Processing' && <div className="card"><h2>{dictate ? 'Language looks wrong?' : 'Speakers or language look wrong?'}</h2>
            {dictate ? <p className="note">Convert the dictation again on the same recording, for example with a different language.{corrections > 0 && <> <strong>The text has {corrections} saved correction{corrections > 1 ? 's' : ''}, and converting again replaces them.</strong></>} It is not possible once the dictation has been approved.</p>
            : <p className="note">Run the conversion again on the same recording, for example with a different language. If you know how many people spoke, say so and the app will group the voices into exactly that many. To compare, you can also have the speech service hear the original recording without the audio clean-up.{corrections > 0 && <> <strong>This transcript has {corrections} saved correction{corrections > 1 ? 's' : ''}, and running again replaces them with a fresh transcript.</strong></>} It is not possible once the item has been approved.</p>}
            <div className="actions">
              {!dictate && <><label className="note">Number of speakers{' '}
                <select value={rerunSpeakers} onChange={e => setRerunSpeakers(e.target.value)}>
                  <option value="">Work it out automatically</option>
                  {[2, 3, 4, 5, 6, 7, 8, 9, 10].map(n => <option key={n} value={n}>{n}</option>)}</select></label>
              <label className="note">Way of telling voices apart{' '}
                <select value={rerunMethod} onChange={e => setRerunMethod(e.target.value)}>
                  <option value="">Standard</option>
                  <option value="windowed">Short-window (try this if voices are mixed up)</option>
                  <option value="azure">Speech service only (uses the number of speakers you pick)</option></select></label>
              <label className="note">Speech model{' '}
                <select value={rerunModel} onChange={e => setRerunModel(e.target.value)}>
                  <option value="">Standard</option>
                  <option value="enhanced">Newer AI model (try this if voices or words are missed)</option></select></label></>}
              <LanguagePicker value={rerunLang || d.spokenLanguages} onChange={setRerunLang} />
              {dictate && <label className="note">Speech service{' '}
                <select value={rerunService} onChange={e => setRerunService(e.target.value)}>
                  <option value="">Word for word (hears your spoken commands; slower)</option>
                  <option value="fast">Fast (quicker; may drop "new paragraph" and other commands)</option></select></label>}
              <label className="note">Audio to use{' '}
                <select value={rerunAudio} onChange={e => setRerunAudio(e.target.value)}>
                  <option value="">Cleaned up (normal)</option>
                  <option value="less-noise">Cleaned up, less background noise</option>
                  <option value="much-less-noise">Cleaned up, much less background noise</option>
                  <option value="original">Original recording, no clean-up (to compare)</option></select></label>
              {rerunAudio === 'less-noise' && <p className="note">Takes away hum, fans and chatter, keeping a little of the original sound so quiet words are not lost.</p>}
              {rerunAudio === 'much-less-noise' && <p className="note">Takes away as much background noise as it can. Very quiet or distant voices may be lost too.</p>}
              <button disabled={busy} onClick={() => {
                const edited = corrections > 0;
                if (edited && !confirm(`This replaces your ${corrections} correction${corrections > 1 ? 's' : ''} with a fresh transcript. The history keeps a record that this happened. Continue?`)) return;
                setBusy(true);
                run(() => api.post(`/items/${id}/rerun`, { numSpeakers: rerunSpeakers ? Number(rerunSpeakers) : null, discardEdits: edited, method: rerunMethod || null, audio: rerunAudio || null, spokenLanguages: rerunLang || null, dictationService: dictate ? rerunService || null : null, speechModel: dictate ? null : rerunModel || null })).finally(() => setBusy(false));
              }}>Run again</button></div></div>}
          {t && <div className="card"><h2>Versions</h2>
            {[...t.versions].reverse().map(v => <div key={v.no} className="note" style={{ marginBottom: 6 }}>
              <b>v{v.no}</b> {v.kind === 'AutoTidy' ? 'Restarted sentences crossed out' : (v.kind === 'Undo' || v.kind === 'Redo') && v.note ? undoLabel(v.note) : v.kind} · {v.by ?? 'system'} · {new Date(v.at).toLocaleString('en-GB')}
              {d.canEditTranscript && v.no !== t.versionNo && <> <button onClick={() => run(() => api.post(`/items/${id}/versions/${v.no}/restore`))}>Restore</button></>}</div>)}</div>}
          <div className="card"><h2>History</h2>
            <button onClick={() => setShowAudit(!showAudit)}>{showAudit ? 'Hide' : 'Show'} audit trail ({audit.length})</button>
            {showAudit && <ul className="note">{audit.map(a => <li key={a.seq}>{new Date(a.at).toLocaleString('en-GB')} — {describeAudit(a)} · {users.find(u => u.id === a.actorId)?.name ?? 'system'}</li>)}</ul>}
            {d.originalSha256 && <p className="note">Original file fingerprint (SHA-256): {d.originalSha256.slice(0, 16)}…</p>}</div>
        </div>
      </div>
      </div>
    </EditPause.Provider>
  );
}

type WordT = { text: string; startMs: number; endMs: number };

function SegmentRow({ s, words, active, activeWord, playing, canSeek, onSeek, editable, onSave, showChanges, hideSpeaker, canMerge, onMerge, speakers, onGive, marks, onMark }: {
  s: Transcript['segments'][number]; words: WordT[]; active: boolean; activeWord: number;
  playing: boolean; canSeek: boolean; onSeek: (ms: number) => void; editable: boolean; onSave: (t: string) => void;
  showChanges: boolean; hideSpeaker?: boolean; canMerge?: boolean; onMerge?: () => void;
  speakers?: Transcript['speakers']; onGive?: (g: GiveWords) => void;
  marks?: CommentMark[]; onMark?: (commentId: string) => void;
}) {
  const [editing, setEditing] = useState(false);
  const [giving, setGiving] = useState(false);
  const edit = useContext(EditPause);
  const [text, setText] = useState(s.text);
  const fit = useFit(editing ? text : '');
  const row = useRef<HTMLDivElement>(null);
  useEffect(() => setText(s.text), [s.text]);
  // Keep the passage being read in view while playing, without fighting the reader once they pause.
  // The pinned header and player cover the top of the screen, so the box is placed in the part below them.
  useEffect(() => { if (active && playing) scrollIntoClearView(row.current); }, [active, playing]);
  // In a long box, follow the word being read once it goes under the player or off the bottom.
  useEffect(() => {
    if (active && playing && activeWord >= 0) scrollIntoClearView(row.current?.querySelector<HTMLElement>('.w.now') ?? null, true);
  }, [active, playing, activeWord]);

  const word = (i: number) => {
    const w = words[i];
    if (!w) return null;
    return <>
      <span className={'w' + (i === activeWord ? ' now' : '') + (inComment(marks, i) ? ' commented' : '')} data-cseg={s.id} data-ci={i}
        role={canSeek ? 'button' : undefined} tabIndex={canSeek ? 0 : undefined}
        onClick={canSeek ? () => onSeek(w.startMs) : undefined}
        onKeyDown={canSeek ? e => { if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); onSeek(w.startMs); } } : undefined}>{w.text}</span>
      <CommentEnds marks={marks} i={i} onMark={onMark} /></>;
  };
  const marked = showChanges && s.originalText !== null;
  const ops = marked ? diffWords(s.originalText!, s.text) : null;

  return (
    <div ref={row} data-seg={s.id} className={'seg' + (s.lowConfidence ? ' low' : '') + (active ? ' reading' : '') + (marked ? ' changed' : '')} aria-current={active ? 'true' : undefined}>
      <div className="who">{!hideSpeaker && s.speaker}
        <div className="t">{canSeek ? <button className="link" onClick={() => onSeek(s.startMs)} title="Play from here">{fmtLen(s.startMs)}</button> : fmtLen(s.startMs)} · {s.language}
          {marked && <> · <span className="tag">Edited</span></>}</div></div>
      <div>
        {editing ? <>
          <textarea ref={fit} className="fit" rows={3} value={text} autoFocus onChange={e => setText(e.target.value)} />
          <div className="actions"><button className="primary" disabled={text.trim() === s.text}
            onClick={() => { onSave(text); setEditing(false); edit.resume(); }}>Save</button>
            <button onClick={() => { setText(s.text); setEditing(false); edit.resume(); }}>Cancel</button></div>
        </> : <>
          <p className="words">{ops
            ? ops.map((o, i) => o.kind === 'del' ? <span key={i}><del>{o.text}</del>{' '}</span>
              : o.kind === 'ins' ? <span key={i}><ins>{word(o.cur!)}</ins>{' '}</span>
              : <span key={i}>{word(o.cur!)}{' '}</span>)
            : words.map((_, i) => <span key={i}>{word(i)}{' '}</span>)}</p>
          {editable && !giving && <div className="actions"><button onClick={() => { edit.pause(); setEditing(true); }}>Edit</button>
            {canMerge && onMerge && <button onClick={onMerge} title="These words move into the box above, with that box's speaker">Join to box above</button>}
            {speakers && onGive && s.text && <button onClick={() => { edit.pause(); setGiving(true); }}
              title="Some or all of these words were said by someone else">Change speaker…</button>}</div>}
          {giving && speakers && onGive && <GiveToSpeaker s={s} speakers={speakers}
            onGive={g => { onGive(g); setGiving(false); edit.resume(); }} onCancel={() => { setGiving(false); edit.resume(); }} />}
        </>}
        {s.lowConfidence && <div className="note">Low confidence — please check.</div>}
      </div>
    </div>
  );
}

type GiveWords = { fromWord: number; toWord: number; speakerId: string | null; newSpeaker: string | null };

/**
 * Pick the words someone else said (click the first, then the last; or keep the whole box) and who said them.
 * Words before and after stay with this box's speaker, each in a box of its own.
 */
function GiveToSpeaker({ s, speakers, onGive, onCancel }: {
  s: Transcript['segments'][number]; speakers: Transcript['speakers']; onGive: (g: GiveWords) => void; onCancel: () => void;
}) {
  const tokens = useMemo(() => s.text.split(/\s+/).filter(Boolean), [s.text]);
  const [range, setRange] = useState<[number, number]>([0, tokens.length - 1]);
  const [anchor, setAnchor] = useState<number | null>(null);
  const others = speakers.filter(x => x.id !== s.speakerId);
  const [who, setWho] = useState(others[0]?.id ?? 'new');
  const [name, setName] = useState('');
  const pick = (i: number) => {
    if (anchor === null) { setRange([i, i]); setAnchor(i); }
    else { setRange([Math.min(anchor, i), Math.max(anchor, i)]); setAnchor(null); }
  };
  const [from, to] = range;
  const whole = from === 0 && to === tokens.length - 1;
  const chosen = tokens.slice(from, to + 1);
  const whoName = who === 'new' ? name.trim() : speakers.find(x => x.id === who)?.name ?? '';
  const boxes = (from > 0 ? 1 : 0) + 1 + (to < tokens.length - 1 ? 1 : 0);
  const quoted = chosen.length <= 4 ? `“${chosen.join(' ')}”` : `${chosen.length} words`;
  return (
    <div className="give" role="group" aria-label="Change speaker">
      <p className="note">Click the word the other person said. For several words, click the first and then the last.
        {' '}<button className="link" onClick={() => { setRange([0, tokens.length - 1]); setAnchor(null); }}>Whole box</button></p>
      <p className="words give-words">{tokens.map((w, i) => <span key={i}>
        <button className={'gw' + (i >= from && i <= to ? ' on' : '')} aria-pressed={i >= from && i <= to} onClick={() => pick(i)}>{w}</button>{' '}</span>)}</p>
      <div className="actions">
        <label>Said by{' '}<select value={who} onChange={e => setWho(e.target.value)}>
          {others.map(x => <option key={x.id} value={x.id}>{x.name}</option>)}
          <option value="new">Someone else…</option></select></label>
        {who === 'new' && <input aria-label="Their name" placeholder="Their name" value={name} maxLength={100} onChange={e => setName(e.target.value)} />}
      </div>
      <p className="note">{whole ? `The whole box goes to ${whoName || 'them'}.`
        : `${quoted} goes to ${whoName || 'them'} in a box of its own; the rest stays with ${s.speaker}. This box becomes ${boxes} boxes.`}
        {anchor !== null && ' To take more words, click the last one too.'}</p>
      <div className="actions">
        <button className="primary" disabled={!whoName}
          onClick={() => onGive({ fromWord: from, toWord: to + 1, speakerId: who === 'new' ? null : who, newSpeaker: who === 'new' ? name.trim() : null })}>
          Give {whole ? "the whole box" : quoted} to {whoName || "…"}</button>
        <button onClick={onCancel}>Cancel</button></div>
    </div>
  );
}

const longDate = (iso: string) => new Date(iso).toLocaleDateString('en-GB', { day: 'numeric', month: 'long', year: 'numeric' });

/** A dictation shown as the letter, Word document or email the person said it was. */
function DocumentView({ d, t, timed, pos, playing, canSeek, onSeek, editable, showChanges, onSave, onSaved, onError, onJoin, marks, onMark }: {
  marks: Map<string, CommentMark[]>; onMark: (commentId: string) => void;
  d: Detail; t: Transcript; timed: WordT[][]; pos: { seg: number; word: number }; playing: boolean; canSeek: boolean;
  onSeek: (ms: number) => void; editable: boolean; showChanges: boolean;
  onSave: (edits: [string, string][]) => Promise<void>; onSaved: () => void; onError: (m: string) => void; onJoin: (segmentId: string) => void;
}) {
  const paras = useMemo(() => paragraphPieces(t.segments), [t]);
  const markers = useMemo(() => paragraphMarkers(t.segments, paras), [t, paras]);
  const type = d.documentType ?? 'document';
  const anyLow = t.segments.some(s => s.lowConfidence);
  return (
    <>
      {anyLow && <p className="note"><span className="low-c-key">Shaded</span> text was hard to hear. Please check it.</p>}
      {t.segments.some(s => s.savedText?.length) && <p className="note"><span className="saved-text">Text marked like this</span> was put in from <a href="#/saved-text">Saved text</a>; its code is shown where it starts.</p>}
      <article className="page" aria-label={docLabel(d.documentType)}>
        {type === 'letter' && <>
          <div className="page-date">{longDate(d.row.createdOn)}</div>
          <div className="page-ref">{d.clientReference ? <>Our ref: {d.clientReference}</> : null}</div></>}
        {type === 'email' && <div className="mail-head">
          <div><b>Subject</b> {d.row.name}</div>
          {d.clientReference && <div><b>Reference</b> {d.clientReference}</div>}</div>}
        {type === 'document' && <h1 className="page-title">{d.row.name}</h1>}
        {paras.map((pieces, k) => <Paragraph marks={marks} onMark={onMark} key={`${t.segments[pieces[0].seg].id}-${pieces[0].from}`} pieces={pieces} marker={markers[k]} t={t} timed={timed} pos={pos} playing={playing}
          canSeek={canSeek} onSeek={onSeek} editable={editable} showChanges={showChanges} onSave={onSave} onSaved={onSaved} onError={onError}
          onJoin={k > 0 && pieces[0].from === 0 ? () => onJoin(t.segments[pieces[0].seg].id) : undefined} />)}
      </article>
    </>
  );
}

function Paragraph({ pieces, marker, t, timed, pos, playing, canSeek, onSeek, editable, showChanges, onSave, onSaved, onError, onJoin, marks, onMark }: {
  marks: Map<string, CommentMark[]>; onMark: (commentId: string) => void;
  pieces: Piece[]; marker: string | null; t: Transcript; timed: WordT[][]; pos: { seg: number; word: number }; playing: boolean; canSeek: boolean;
  onSeek: (ms: number) => void; editable: boolean; showChanges: boolean;
  onSave: (edits: [string, string][]) => Promise<void>; onSaved: () => void; onError: (m: string) => void;
  /** Present when this paragraph starts at a passage that can carry on the paragraph above instead. */
  onJoin?: () => void;
}) {
  // Editing works on whole passages: a passage split across paragraphs shows all of its text, line breaks included.
  const idx = [...new Set(pieces.map(p => p.seg))];
  const segs = idx.map(i => t.segments[i]);
  const [editing, setEditing] = useState(false);
  const edit = useContext(EditPause);
  const [texts, setTexts] = useState(segs.map(s => s.text));
  const [saving, setSaving] = useState(false);
  const el = useRef<HTMLDivElement>(null);
  const reading = pieces.some(p => p.seg === pos.seg && (pos.word < 0 ? p.from === 0 : pos.word >= p.from && pos.word < p.to));
  useEffect(() => { if (!editing) setTexts(segs.map(s => s.text)); }, [t]); // eslint-disable-line react-hooks/exhaustive-deps
  useEffect(() => {
    if (reading && playing) scrollIntoClearView(el.current);
  }, [reading, playing]);
  useEffect(() => {
    if (reading && playing) scrollIntoClearView(el.current?.querySelector<HTMLElement>('.w.now') ?? null, true);
  }, [reading, playing, pos.word]);
  // A line break typed at the end of a box belongs to the start of the next passage, so that passage begins a new paragraph.
  const outgoing = () => {
    const v = texts.map(x => x.replace(/\r\n?/g, '\n'));
    for (let k = 0; k < v.length - 1; k++) if (/\n\s*$/.test(v[k]) && v[k].trim()) { v[k] = v[k].replace(/\s+$/, ''); v[k + 1] = '\n' + v[k + 1].replace(/^\s+/, ''); }
    return segs.map((s, k) => [s.id, v[k]] as [string, string])
      // An emptied box is sent too: its words are taken out (they show struck through, and Restore brings them back).
      .filter(([, x], k) => x.trim() !== segs[k].text || (x.trim() !== '' && /^\s*\n/.test(x) && k > 0 && segs[k].newParagraph === false));
  };

  if (editing) return (
    <div className="para" ref={el}>
      <p className="note">Press Enter where a new paragraph should start. Empty a box to take its words out.</p>
      {segs.map((s, k) => <FitArea key={s.id} value={texts[k]}
        label={`Sentence ${k + 1} of this paragraph`} onChange={x => setTexts(v => v.map((y, j) => j === k ? x : y))} />)}
      <div className="actions para-tools"><button className="primary" disabled={saving || outgoing().length === 0}
        onClick={async () => { setSaving(true); try { await onSave(outgoing()); setEditing(false); onSaved(); edit.resume(); } catch (e: any) { onError(e.message); } finally { setSaving(false); } }}>
        {saving ? 'Saving…' : 'Save'}</button>
        <button onClick={() => { setTexts(segs.map(s => s.text)); setEditing(false); edit.resume(); }}>Cancel</button></div>
    </div>);

  return (
    <div className={'para' + (reading ? ' reading' : '') + (marker ? ' list-point' : '')} ref={el} data-segs={segs.map(x => x.id).join(' ')}>
      {marker && <span className="list-marker" aria-hidden="true">{marker}</span>}
      {pieces.map(p => {
        const s = t.segments[p.seg];
        return <span key={`${s.id}-${p.from}`} className={s.lowConfidence ? 'low-c' : undefined} title={s.lowConfidence ? 'Hard to hear. Please check.' : undefined}>
          <Words s={s} words={timed[p.seg] ?? []} from={p.from} to={p.to} activeWord={pos.seg === p.seg ? pos.word : -1} canSeek={canSeek} onSeek={onSeek} showChanges={showChanges} marks={marks.get(s.id)} onMark={onMark} />{' '}</span>;
      })}
      {editable && <button className="link para-edit" onClick={() => { edit.pause(); setEditing(true); }}>Edit</button>}
      {editable && onJoin && <button className="link para-edit" onClick={onJoin} title="This paragraph carries on the one above, with no break between them">Join to paragraph above</button>}
    </div>);
}

/** Words [from, to) of a passage, with tracked changes when shown. Removed words appear with the word that follows them. */
function Words({ s, words, from, to, activeWord, canSeek, onSeek, showChanges, marks: cmarks, onMark }: {
  s: Transcript['segments'][number]; words: WordT[]; from: number; to: number; activeWord: number; canSeek: boolean; onSeek: (ms: number) => void; showChanges: boolean;
  marks?: CommentMark[]; onMark?: (commentId: string) => void;
}) {
  const word = (i: number) => {
    const w = words[i];
    if (!w) return null;
    return <><span className={'w' + (i === activeWord ? ' now' : '') + (inComment(cmarks, i) ? ' commented' : '')} data-cseg={s.id} data-ci={i}
      role={canSeek ? 'button' : undefined} tabIndex={canSeek ? 0 : undefined}
      onClick={canSeek ? () => onSeek(w.startMs) : undefined}
      onKeyDown={canSeek ? e => { if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); onSeek(w.startMs); } } : undefined}>{w.text}</span>
      <CommentEnds marks={cmarks} i={i} onMark={onMark} /></>;
  };
  // Saved text put in by "insert" is shaded, with its code shown where it starts.
  const marks = s.savedText ?? [];
  const markOf = (i: number | undefined) => i === undefined ? undefined : marks.find(m => i >= m.from && i < m.to);
  const cls = (i: number | undefined) => markOf(i) ? 'saved-text' : undefined;
  const tag = (i: number | undefined) => {
    const m = markOf(i);
    return m && m.from === i ? <span className="saved-tag" title="Saved text put in by &quot;insert&quot;">{m.code}</span> : null;
  };
  const all = showChanges && s.originalText !== null ? diffWords(s.originalText, s.text) : null;
  if (!all) return <>{words.slice(from, to).map((_, k) => <span key={k}>{tag(from + k)}<span className={cls(from + k)}
    title={markOf(from + k) ? `Saved text: ${markOf(from + k)!.code}` : undefined}>{word(from + k)}{from + k < to - 1 ? ' ' : ''}</span></span>)}</>;
  // Where each removed word is shown: with the next word that is still there (or at the very end).
  const ops = all.filter((o, i) => {
    if (o.cur !== undefined) return o.cur >= from && o.cur < to;
    const next = all.slice(i + 1).find(x => x.cur !== undefined)?.cur;
    return next === undefined ? to === words.length : next >= from && next < to;
  });
  return <>{ops.map((o, i) => o.kind === 'del' ? <span key={i}><del>{o.text}</del>{' '}</span>
    : o.kind === 'ins' ? <span key={i}>{tag(o.cur)}<span className={cls(o.cur)}><ins>{word(o.cur!)}</ins>{i < ops.length - 1 ? ' ' : ''}</span></span>
    : <span key={i}>{tag(o.cur)}<span className={cls(o.cur)}>{word(o.cur!)}{i < ops.length - 1 ? ' ' : ''}</span></span>)}</>;
}

/** A dictation passage's edit box, grown to show all its text. */
function FitArea({ value, label, onChange }: { value: string; label: string; onChange: (v: string) => void }) {
  const ref = useFit(value);
  return <textarea ref={ref} className="fit" rows={2} value={value} aria-label={label} onChange={e => onChange(e.target.value)} />;
}

/** Whether word i of a passage is inside an open comment. */
const inComment = (marks: CommentMark[] | undefined, i: number) => !!marks?.some(m => i >= m.from && i < m.to);

/** A small 💬 after the last word of each open comment, which brings that comment into view. */
function CommentEnds({ marks, i, onMark }: { marks?: CommentMark[]; i: number; onMark?: (commentId: string) => void }) {
  const ending = marks?.filter(m => m.to - 1 === i) ?? [];
  return <>{ending.map(m => <button key={m.id} className="commented-mark" title="Show the comment" aria-label="Show the comment"
    onClick={e => { e.stopPropagation(); onMark?.(m.id); }}>💬</button>)}</>;
}
