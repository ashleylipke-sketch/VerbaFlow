import { useEffect, useRef, useState } from 'react';
import { api, saveFile, type ExportCheck, type Letterhead, type MinutesTemplates, type RecordingShares, type Translations } from './api';
import { letterheadNote } from './letterheadNote';
import { askOutlookPermission, gmailMailToken, NeedsPermission, outlookMailToken, prepareGoogle } from './auth';

/** The parts a person can tick. The title, Approved/Draft marker and details are always in the file. */
export const exportParts = [
  { key: 'summary', label: 'Summary' },
  { key: 'minutes', label: 'Minutes' },
  { key: 'actions', label: 'Action points' },
  { key: 'transcript', label: 'Transcript' },
  { key: 'tone', label: 'Tone' },
] as const;

type Format = 'docx' | 'pdf';

/** The Export button at the top of a meeting: opens a menu to pick what goes in, then download, preview or email it. */
export function ExportMenu({ id, approved, dictate = false, documentType = null, onDone, language: startLanguage = '', recording = false, video = false }:
  { id: string; approved: boolean; dictate?: boolean; documentType?: string | null; onDone: () => void; language?: string;
    /** The item has a sound or video recording, so an email may carry a link to watch or download it (if this person may send one). */
    recording?: boolean; video?: boolean }) {
  const [open, setOpen] = useState(false);
  const [parts, setParts] = useState<string[]>(exportParts.map(p => p.key));
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const [panel, setPanel] = useState<'' | 'email' | 'share' | 'check'>('');
  const [fromApp, setFromApp] = useState(false);
  const [format, setFormat] = useState<Format>('pdf');
  const [info, setInfo] = useState('');
  const [pending, setPending] = useState<File | null>(null);
  const [mailTo, setMailTo] = useState('');
  const [mailNote, setMailNote] = useState('');
  const [mailSent, setMailSent] = useState('');
  const [check, setCheck] = useState<ExportCheck | null>(null);
  const box = useRef<HTMLDivElement>(null);
  const [letterhead, setLetterhead] = useState<Letterhead | null>(null);
  const letter = dictate && documentType === 'letter';
  const [templates, setTemplates] = useState<MinutesTemplates | null>(null);
  const [template, setTemplate] = useState('');
  // Machine translations that match the text as it is now can be exported instead of the original.
  const [translations, setTranslations] = useState<Translations | null>(null);
  const [language, setLanguage] = useState(startLanguage);
  useEffect(() => {
    if (open) api.get<Translations>(`/items/${id}/translations`).then(setTranslations).catch(() => setTranslations(null));
  }, [open, id]);
  const ready = translations?.translations.filter(t => t.upToDate) ?? [];
  // A link in the email lets the people it goes to watch or download the recording without signing in.
  const [withLink, setWithLink] = useState(false);
  const [shares, setShares] = useState<RecordingShares | null>(null);
  const [shareProblem, setShareProblem] = useState('');
  const loadShares = () => api.shares(id).then(r => { setShares(r); setShareProblem(''); })
    .catch((e: any) => { setShares(null); setShareProblem(e?.message || 'VerbaFlow could not check this just now.'); });
  useEffect(() => { if (open && panel === 'email' && recording) loadShares(); }, [open, panel, recording, id]); // eslint-disable-line react-hooks/exhaustive-deps
  const link = recording && !!shares && withLink;
  const thing = video ? 'video' : 'recording';
  const linkTick = recording && !shares && shareProblem ? <p className="note share-link" data-testid="share-problem">
    A link to the {thing} cannot be added here: {shareProblem}</p> : recording && shares && <div className="share-link">
    <label className="check"><input type="checkbox" checked={withLink} onChange={e => setWithLink(e.target.checked)} />{' '}
      Include a link to watch or download the {thing}{` (works for ${shares.days} days)`}</label>
    {withLink && shares.onlyThisComputer && <p className="note warn">VerbaFlow is only running on this computer at the moment, so people you send
      the link to cannot open it yet. It works for them once VerbaFlow is online.</p>}
    {withLink && <p className="note">Anyone with the link can watch it, so send it only to the people who should see it. Each opening is recorded in the History.</p>}
    {shares.links.length > 0 && <details>
      <summary>Links sent so far ({shares.links.filter(l => l.works).length} working)</summary>
      <ul className="share-list">{shares.links.map(l => <li key={l.id}>
        {new Date(l.createdAt).toLocaleDateString()} by {l.by}{l.recipients > 0 ? `, to ${l.recipients} ${l.recipients === 1 ? 'person' : 'people'}` : ', in an email you wrote'}
        {l.works ? <> · works until {new Date(l.until).toLocaleDateString()}
          {l.canStop && <> <button className="link" disabled={busy} onClick={() => act(async () => { await api.stopShare(id, l.id); await loadShares(); })}>Stop this link</button></>}</>
          : <> · stopped</>}
      </li>)}</ul>
    </details>}
  </div>;
  // Outlook drafts: offered when the person signed in with Microsoft and VerbaFlow can reach their mailbox.
  // Outlook.com (personal Microsoft accounts) and Gmail: the browser asks for permission and VerbaFlow makes the draft once.
  const [outlook, setOutlook] = useState(false);
  const [outlookOwn, setOutlookOwn] = useState(false);
  const [gmail, setGmail] = useState(false);
  const [askOutlook, setAskOutlook] = useState(false);
  const [drafted, setDrafted] = useState<{ webLink: string | null; where: string } | null>(null);
  useEffect(() => {
    if (open) api.mailDrafts().then(r => { setOutlook(r.available); setOutlookOwn(!!r.outlookOwn); setGmail(!!r.gmail); if (r.gmail) prepareGoogle(); })
      .catch(() => { setOutlook(false); setOutlookOwn(false); setGmail(false); });
  }, [open]);
  const toOutlookCom = (token: Promise<string>) => act(async () => {
    setInfo(''); setDrafted(null);
    let t: string;
    try { t = await token; } catch (e) { if (e instanceof NeedsPermission) { setAskOutlook(true); throw e; } throw e; }
    setAskOutlook(false);
    setDrafted({ ...await api.ownDraft(id, 'outlook', t, format, parts, tid, tr, link), where: 'Outlook' });
  });
  const tr = ready.some(t => t.language === language) ? language : undefined;
  // Meetings: the minutes templates admins have made; the default one is chosen, with its ticked parts.
  useEffect(() => {
    if (!open || dictate || templates) return;
    api.minutesTemplates().then(t => {
      setTemplates(t);
      const chosen = t.templates.find(x => x.isDefault);
      if (chosen) { setTemplate(chosen.id); setParts(chosen.sections.filter(x => x.on).map(x => x.part)); }
    }).catch(() => {});
  }, [open, dictate, templates]);
  const current = templates ? (templates.templates.find(x => x.id === template) ?? templates.standard) : null;
  const pickTemplate = (id: string) => {
    setTemplate(id);
    const t = templates?.templates.find(x => x.id === id) ?? templates?.standard;
    if (t) setParts(t.sections.filter(x => x.on).map(x => x.part));
  };
  const tid = dictate ? undefined : (template || (templates && templates.templates.length ? 'standard' : undefined));
  const shown = current ? current.sections.map(x => ({ key: x.part, label: x.heading })) : exportParts.map(p => ({ key: p.key as string, label: p.label as string }));

  // A dictated letter goes out on the letterhead, so the menu says which letterheads are set up.
  useEffect(() => {
    if (open && letter) api.letterhead().then(setLetterhead).catch(() => setLetterhead(null));
  }, [open, letter]);

  // The menu never runs past the bottom of the window: it scrolls inside instead.
  useEffect(() => {
    if (!open) return;
    const fit = () => {
      const panel = box.current?.querySelector<HTMLElement>('.menu-panel');
      if (!panel) return;
      const top = box.current!.getBoundingClientRect().bottom + 6;
      panel.style.setProperty('--menu-room', `${Math.max(240, window.innerHeight - top - 16)}px`);
    };
    fit();
    window.addEventListener('resize', fit); window.addEventListener('scroll', fit, true);
    return () => { window.removeEventListener('resize', fit); window.removeEventListener('scroll', fit, true); };
  }, [open]);

  // A result or error appears at the bottom of the menu, which may be scrolled out of sight: bring it into view.
  useEffect(() => {
    if (!open) return;
    const el = box.current?.querySelector('.menu-panel [role="status"], .menu-panel [role="alert"]');
    el?.scrollIntoView({ block: 'nearest' });
  }, [open, info, error, mailSent, drafted, check, pending]);

  // Close when clicking elsewhere or pressing Escape.
  useEffect(() => {
    if (!open) return;
    const click = (e: MouseEvent) => { if (box.current && !box.current.contains(e.target as Node)) setOpen(false); };
    const key = (e: KeyboardEvent) => { if (e.key === 'Escape') setOpen(false); };
    document.addEventListener('mousedown', click); document.addEventListener('keydown', key);
    return () => { document.removeEventListener('mousedown', click); document.removeEventListener('keydown', key); };
  }, [open]);

  const none = parts.length === 0;
  const toggle = (k: string) => setParts(p => p.includes(k) ? p.filter(x => x !== k) : shown.map(x => x.key).filter(x => x === k || p.includes(x)));
  const act = async (fn: () => Promise<unknown>) => {
    setError(''); setBusy(true);
    try { await fn(); onDone(); if (link) loadShares(); } catch (e: any) { setError(e.message); } finally { setBusy(false); }
  };
  const preview = () => {
    // The tab is opened straight away (browsers block tabs opened later), then filled once the PDF arrives.
    const tab = window.open('', '_blank');
    act(async () => {
      try {
        const url = URL.createObjectURL(await api.previewMinutes(id, parts, tid, tr));
        if (tab) tab.location.href = url; else window.open(url, '_blank');
        setTimeout(() => URL.revokeObjectURL(url), 60_000);
      } catch (e) { tab?.close(); throw e; }
    });
  };

  // Hands the file to the computer's or phone's share panel (WhatsApp, Teams, Outlook and others, whichever are installed).
  // A share request needs a fresh click. If the file took a moment to fetch, the browser may refuse the first request,
  // so a "Share now" button offers a fresh click; if that is refused too, the file is downloaded instead.
  const share = async (file: File, retried: boolean) => {
    try { await navigator.share({ files: [file], title: file.name }); setPending(null); setInfo(''); }
    catch (e: any) {
      if (e?.name === 'AbortError') return; // the person closed the share panel
      if (e?.name === 'NotAllowedError' && !retried) { setPending(file); setInfo('The file is ready. Click Share now to choose an app.'); return; }
      setPending(null);
      saveFile(file);
      setInfo(`Your browser would not hand this ${file.name.endsWith('.docx') ? 'Word file' : 'file'} to other apps, so it has been downloaded instead. ` +
        `Attach it in WhatsApp from your Downloads folder${file.name.endsWith('.docx') ? ', or try again with As PDF' : ''}.`);
    }
  };
  const startShare = () => act(async () => {
    setInfo(''); setPending(null);
    const file = await api.exportFile(id, format, parts, 'share', tid, tr);
    if (!navigator.canShare?.({ files: [file] })) {
      saveFile(file);
      setInfo('This browser cannot pass files to other apps, so the file has been downloaded instead. Attach it in WhatsApp from your Downloads folder.');
      return;
    }
    await share(file, false);
  });
  const formatPicker = <select aria-label="Format" value={format} onChange={e => { setFormat(e.target.value as Format); setPending(null); setInfo(''); }}>
    <option value="pdf">As PDF</option><option value="docx">As Word</option></select>;

  return (
    <div className="menu" ref={box}>
      <button className="primary" aria-haspopup="true" aria-expanded={open} onClick={() => setOpen(o => !o)}>Export ▾</button>
      {open && <div className="menu-panel" role="dialog" aria-label="Export">
        {dictate ? <><p className="note">Exports the text of the dictation, with its details and {approved ? 'Approved' : 'Draft'} marker.</p>
          <p className="note" data-testid="letterhead-note">{letterheadNote(documentType, letterhead)}</p></> : <>
        {templates && templates.templates.length > 0 && <div className="field"><label>Template<br />
          <select aria-label="Template" value={template || 'standard'} onChange={e => pickTemplate(e.target.value === 'standard' ? '' : e.target.value)}>
            {templates.templates.map(t => <option key={t.id} value={t.id}>{t.name}{t.isDefault ? ' (default)' : ''}</option>)}
            <option value="standard">{templates.standard.name}</option>
          </select></label></div>}
        <fieldset>
          <legend>Include</legend>
          {shown.map(p => <label key={p.key} className="check">
            <input type="checkbox" checked={parts.includes(p.key)} onChange={() => toggle(p.key)} /> {p.label}</label>)}
        </fieldset>
        <p className="note">The title, details and {approved ? 'Approved' : 'Draft'} marker are always included. Each file's fingerprint is recorded, so a copy can be checked later.</p></>}
        {ready.length > 0 && <div className="field"><label>Language<br />
          <select aria-label="Language" value={tr ?? ''} onChange={e => setLanguage(e.target.value)}>
            <option value="">Original</option>
            {ready.map(t => <option key={t.language} value={t.language}>{t.name} (machine translation)</option>)}
          </select></label></div>}
        {none && <p className="error">Tick at least one part.</p>}
        <div className="menu-items">
          <button disabled={busy || none} onClick={() => act(() => api.exportMinutes(id, 'docx', parts, 'export', tid, tr))}>Download Word</button>
          <button disabled={busy || none} onClick={() => act(() => api.exportMinutes(id, 'pdf', parts, 'export', tid, tr))}>Download PDF</button>
          <button disabled={busy || none} onClick={preview}>Preview PDF</button>
          <button disabled={none} aria-expanded={panel === 'email'} onClick={() => { setInfo(''); setPanel(p => p === 'email' ? '' : 'email'); }}>Email…</button>
          <button disabled={none} aria-expanded={panel === 'share'} onClick={() => { setInfo(''); setPending(null); setPanel(p => p === 'share' ? '' : 'share'); }}>Share… (WhatsApp, Teams and more)</button>
          <button aria-expanded={panel === 'check'} onClick={() => setPanel(p => p === 'check' ? '' : 'check')}>Check an exported file…</button>
        </div>
        {panel === 'email' && !fromApp && <div className="menu-sub">
          <p className="note">{outlook || outlookOwn || gmail
            ? <>Puts a new email in your {outlook || outlookOwn ? 'Outlook' : 'Gmail'}{(outlook || outlookOwn) && gmail ? ' or Gmail' : ''} <strong>Drafts</strong> folder with the {dictate ? 'dictation' : 'minutes'} attached. Open it there, choose the people and send.</>
            : <>Opens a new email in your own email program, from your own account, with the {dictate ? 'dictation' : 'minutes'} attached. Choose the people there.</>}</p>
          {linkTick}
          <div className="actions">{formatPicker}
            {outlook && <button className="primary" disabled={busy || none} onClick={() => act(async () => {
              setInfo(''); setDrafted(null);
              setDrafted({ ...await api.outlookDraft(id, format, parts, tid, tr, link), where: 'Outlook' });
            })}>{busy ? 'Putting it in your drafts…' : 'Put it in my Outlook drafts'}</button>}
            {outlookOwn && !askOutlook && <button className="primary" disabled={busy || none} onClick={() => toOutlookCom(outlookMailToken())}>
              {busy ? 'Putting it in your drafts…' : 'Put it in my Outlook drafts'}</button>}
            {outlookOwn && askOutlook && <button className="primary" disabled={busy || none} onClick={() => toOutlookCom(askOutlookPermission())}>
              Allow VerbaFlow to make Outlook drafts…</button>}
            {gmail && <button className={outlook || outlookOwn ? '' : 'primary'} disabled={busy || none} onClick={() => {
              const token = gmailMailToken(); // straight from the click, so the browser lets Google's window open
              act(async () => {
                setInfo(''); setDrafted(null);
                setDrafted({ ...await api.ownDraft(id, 'gmail', await token, format, parts, tid, tr, link), where: 'Gmail' });
              });
            }}>{busy ? 'Putting it in your drafts…' : 'Put it in my Gmail drafts'}</button>}
            <button disabled={busy || none} onClick={() => act(async () => {
              setDrafted(null);
              saveFile(await api.exportFile(id, format, parts, 'draft', tid, tr, link));
              setInfo('An email file has been downloaded. Open it (click it in your browser\'s downloads) and it appears as a new email in Outlook.');
            })}>{outlook || outlookOwn || gmail ? 'Or download it as an email file' : 'Open a new email'}</button></div>
          {askOutlook && <p className="note">Microsoft asks you once to agree that VerbaFlow may put drafts in your mailbox. VerbaFlow uses it only to make the drafts you ask for.</p>}
          {drafted && <p className="ok" role="status">It is in your {drafted.where} Drafts folder.{' '}
            {drafted.webLink && <a href={drafted.webLink} target="_blank" rel="noopener noreferrer">Open it in {drafted.where}{drafted.where === 'Outlook' ? ' on the web' : ''}</a>}</p>}
          {info && <p className="ok" role="status">{info}</p>}
          <p className="note"><button className="link" onClick={() => { setInfo(''); setFromApp(true); }}>Or send it from VerbaFlow instead</button></p>
        </div>}
        {panel === 'email' && fromApp && <div className="menu-sub">
          <div className="field"><label>To (up to 10 addresses, separated by commas)<br />
            <input type="text" value={mailTo} onChange={e => { setMailTo(e.target.value); setMailSent(''); }} placeholder="name@example.com" /></label></div>
          <div className="field"><label>Message (optional)<br />
            <textarea rows={3} maxLength={2000} value={mailNote} onChange={e => setMailNote(e.target.value)} /></label></div>
          {linkTick}
          <div className="actions">{formatPicker}
            <button disabled={busy || none || !mailTo.trim()} onClick={() => act(async () => {
              setMailSent('');
              const r = await api.emailMinutes(id, format, mailTo, mailNote, parts, tid, tr, link);
              setMailSent(r.message); setMailTo(''); setMailNote('');
            })}>{busy ? 'Sending…' : 'Send email'}</button></div>
          <p className="note">Sent by VerbaFlow as an attachment; the history records who it went to. Replies go to you.</p>
          {mailSent && <p className="ok" role="status">{mailSent}</p>}
          <p className="note"><button className="link" onClick={() => setFromApp(false)}>Use my own email program instead</button></p>
        </div>}
        {panel === 'share' && <div className="menu-sub">
          <p className="note">Opens your computer's or phone's share panel. WhatsApp shows there if it is installed.</p>
          <div className="actions">{formatPicker}
            {pending
              ? <button className="primary" onClick={() => act(() => share(pending, true))}>Share now</button>
              : <button disabled={busy || none} onClick={startShare}>Share</button>}</div>
          {info && <p className="ok" role="status">{info}</p>}
        </div>}
        {panel === 'check' && <div className="menu-sub">
          <p className="note">Choose a Word or PDF file you were sent to see whether it is exactly as VerbaFlow exported it.</p>
          <input type="file" aria-label="File to check" accept=".pdf,.docx" onChange={e => {
            const f = e.target.files?.[0]; e.target.value = '';
            if (f) act(async () => setCheck(await api.checkExport(id, f)));
          }} />
          {check && <p className={check.matches ? 'ok' : 'error'} role="status">{check.message}</p>}
        </div>}
        {error && <p className="error" role="alert">{error}</p>}
      </div>}
    </div>
  );
}

