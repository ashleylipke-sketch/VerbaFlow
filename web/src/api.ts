import { authHeaders, switchToOrganisation } from './auth';
export type Row = {
  id: string; name: string; priority: string; status: string; statusCode: string; lengthMs: number;
  clientReference: string | null; description: string | null; assignedTo: string | null; author: string | null; createdOn: string;
  dueDate: string | null; overdue: boolean; tags: string[]; actions: string[]; versionNo: number;
  failureReason?: string | null; outstanding?: boolean; attachments?: number; openNotes?: number; openComments?: number; fromDepartment?: boolean; ownerId?: string | null;
};
export type Detail = {
  row: Row; owner: string; ownerRole: string; processingState: string | null; failureReason: string | null;
  originalFileName: string | null; externalSourceNote: string | null; originalSha256: string | null;
  markers: { type: string; offsetMs: number; note: string | null; by: string; at: string }[];
  canEditTranscript: boolean; canEditDetails: boolean; canDownloadAudio: boolean; role: string; outputLanguage: string;
  approvedAt: string | null; approvedBy: string | null; chainId: string;
  chain: { id: string; versionNo: number; status: string; isCurrent: boolean }[]; provenance: string; spokenLanguages: string;
  deletedAt: string | null; deletedBy: string | null; deleteReason: string | null; canExport: boolean;
  mode: 'Dictate' | 'Speech' | 'Meeting'; documentType: string | null; clientReference: string | null;
  /** The recording is a video (an online meeting brought back by Meet's note-taker). */
  video: boolean; attendees: string[] | null;
  /** Set when the retention rules removed the sound or video (the text is kept): a plain sentence saying when. */
  recordingRemoved: string | null;
  /** In-room meetings: the people who said their name at the start, in order. */
  introduced: string[] | null;
  /** Whether this person may set or change the due date. */
  canSetDueDate?: boolean;
};
export type NoteTakerRow = { id: string; name: string; platform: string; joinAt: string; state: string; stateLabel: string; failureReason: string | null;
  itemId: string | null; bookedBy: string; alsoFor: string[]; youBookedFirst: boolean; youAsked: boolean; canCancel: boolean; createdAt: string;
  /** When VerbaFlow last asked the note-taker service, and a plain sentence of what it is waiting for. */
  checkedAt: string | null; waiting: string | null };
export type CalendarMeetingRow = { eventKey: string; subject: string; start: string; end: string; platform: string | null; send: boolean;
  choice: boolean | null; why: string | null; noteTakerId: string | null; noteTakerState: string | null; noteTakerLabel: string | null };
export type CalendarOverview = { sources: { id: string; label: string }[];
  connected: { source: string; sourceLabel: string; shown: string | null; autoSend: boolean; spokenLanguages: string; connectedAt: string; lastReadAt: string | null; problem: string | null } | null;
  meetings: CalendarMeetingRow[]; otherMeetings: number; bookAheadMinutes: number };
export type MeetOverview = { engine: string; real: boolean; noteTakerName: string; platforms: string[]; noteTakers: NoteTakerRow[] };
export type Segment = { id: string; speaker: string; speakerId: string; language: string; startMs: number; endMs: number; text: string; lowConfidence: boolean; words: { text: string; startMs: number; endMs: number }[] | null; originalText: string | null; newParagraph: boolean | null; list?: 'bullet' | 'number' | null; savedText?: { code: string; from: number; to: number }[] | null };
export type Transcript = {
  versionNo: number; engine: string; segments: Segment[]; speakers: { id: string; label: string; name: string }[];
  versions: { no: number; kind: string; capacity: string; by: string | null; at: string; note: string | null }[];
  /** The last change Undo would take back, or null when there is nothing to undo. */
  undo?: string | null;
  /** The change Redo would bring back, or null. */
  redo?: string | null;
};
export type Outputs = { engine: string; language: string; summary: string; actionPoints: string[]; minutes: string; toneOfMeeting: string };
export type LetterheadFile = { sha256: string; fileName: string; sizeBytes: number; uploadedBy: string; uploadedAt: string };
export type SignOff = { on: boolean; closing: string; name: string; title: string | null; hasPicture: boolean; picture: string | null };
export type Letterhead = { word: LetterheadFile | null; pdf: LetterheadFile | null; pdfTopFirstMm: number; pdfTopNextMm: number; pdfBottomMm: number; pdfSideMm: number; pdfRepeatFirstPage: boolean };
export type TemplateSection = { part: string; heading: string; on: boolean };
export type MinutesTemplate = { id: string; name: string; isDefault: boolean; title: string; font: string; colour: string; hasLogo: boolean; logoVersion: string | null;
  logoPlace: 'left' | 'right'; onLetterhead: boolean; sections: TemplateSection[]; transcriptTimes: boolean; footerText: string };
export type TemplateInput = Omit<MinutesTemplate, 'id' | 'hasLogo' | 'logoVersion'>;
export type MinutesTemplates = { templates: MinutesTemplate[]; canChange: boolean; standard: MinutesTemplate; fonts: string[]; wordLetterhead: boolean; pdfLetterhead: boolean };
export type NotificationRow = { id: string; text: string; group: string; itemId: string | null; link: string; at: string; read: boolean };
export type NotificationList = { unread: number; items: NotificationRow[] };
export type NotificationSettings = { hasEmail: boolean; email: string | null; emailReal: boolean; groups: { key: string; label: string; email: boolean }[] };
export type BulkResult = { id: string; name: string; done: boolean; problem: string | null };
export type UserView = { id: string; name: string; email: string; isAdmin: boolean; isSupport: boolean; runsDepartment?: boolean; departments?: string[]; individual?: boolean;
  organisation?: string | null; severalOrganisations?: boolean; seesSupportErrors?: boolean; services?: string[] };
export type OrganisationRow = { id: string; name: string; tenantId: string | null; first: boolean; people: number; admins: number; plan: string; createdAt: string | null };
export type SupportError = { id: string; reference: string; area: string; kind: string; itemId: string | null; detail: string; at: string };
export type AuditEvent = { seq: number; at: string; actorId: string | null; capacity: string; type: string; details: string; hash: string };

/** One readable line for the History list: what happened, then the recorded facts (empty ones left out). */
export function describeAudit(a: AuditEvent): string {
  let facts = '';
  try {
    const o = JSON.parse(a.details) as Record<string, unknown>;
    facts = Object.entries(o).filter(([, v]) => v !== null && v !== '' && v !== undefined)
      .map(([k, v]) => `${k}: ${v}`).join(', ');
  } catch { facts = a.details ?? ''; }
  if (facts.length > 900) facts = facts.slice(0, 900) + '…';
  return facts ? `${a.type} (${facts})` : a.type;
}
export type DeleteRequest = { id: string; itemId: string; itemName: string; reason: string; requestedBy: string; approvals: number; approvedBy: string[]; open: boolean; outcome: string | null };
/** live: can be used for live text (Speech mode, Widget). onlyLanguage: must be the only language of a recording (South African languages sent to Google). */
export type Lang = { code: string; name: string; supported: boolean; live?: boolean; onlyLanguage?: boolean; why?: string | null };
export type WidgetPolicy = { blockedSites: string[]; canChange: boolean; changedBy: string | null; changedAt: string | null };
export type WidgetUse = { id: string; user: string | null; site: string; device: string; languages: string; startedAt: string; endedAt: string | null;
  outcome: string; listens: number; spokenMs: number | null; words: number | null };
export type SavedText = { id: string; code: string; text: string; addedBy: string; addedAt: string; changedBy: string | null; changedAt: string | null };
export type Term = { id: string; text: string; note: string | null; addedBy: string; addedAt: string };
export type Reopen = { id: string; itemId: string; itemName: string; reason: string; requestedBy: string; approvals: number; approvedBy: string[]; open: boolean; outcome: string | null; newItemId: string | null };

/** Speak's modes that are built so far. */
export type Mode = 'dictate' | 'speech' | 'meeting';


async function call<T>(method: string, path: string, body?: unknown): Promise<T> {
  const init: RequestInit = { method, headers: await authHeaders() };
  if (body instanceof FormData) init.body = body;
  else if (body !== undefined) { (init.headers as Record<string, string>)['Content-Type'] = 'application/json'; init.body = JSON.stringify(body); }
  let res: Response;
  try { res = await fetch('/api' + path, init); }
  catch { throw new Error('VerbaFlow could not be reached. Check your connection and try again.'); }
  if (!res.ok) {
    let msg = res.statusText;
    let signInAt = '';
    try { const b = await res.json(); msg = b.error ?? msg; signInAt = b.signInAt ?? ''; } catch { /* keep status text */ }
    if (res.status === 403 && signInAt) await switchToOrganisation(signInAt);
    throw new Error(msg);
  }
  return res.status === 204 ? (undefined as T) : res.json();
}

/** Hands a file to the browser's download. */
export function saveFile(f: File) {
  const a = document.createElement('a');
  a.href = URL.createObjectURL(f);
  a.download = f.name;
  a.click();
  setTimeout(() => URL.revokeObjectURL(a.href), 60_000);
}

const tpl = (t?: string, translation?: string) => (t ? `&template=${encodeURIComponent(t)}` : '') +
  (translation ? `&translation=${encodeURIComponent(translation)}` : '');

export type WorkloadPerson = {
  userId: string; name: string; asAuthor: number; toAccept: number; beingTyped: number; overdue: number; dueToday: number;
  assignedToThem: number; returned: number; approved: number; hoursToAccept: number | null; hoursTyping: number | null; hoursToApprove: number | null;
};
export type WorkloadItem = { itemId: string; name: string; mode: string; holder: string; stage: string; due: string | null; daysLate: number | null; since: string };
export type Workload = {
  days: number; mode: string; open: number; overdue: number; dueToday: number; approvedInPeriod: number; daysToApprove: number | null;
  people: WorkloadPerson[]; overdueItems: WorkloadItem[]; waitingLongest: WorkloadItem[];
  department: string | null; departments: { id: string; name: string }[]; canSeeAll: boolean;
};

export type PlanOption = { id: string; name: string; minutesPerMonth: number; price: string; people: number | null; extra: string | null; current: boolean;
  switch: 'now' | 'renewal' | null; studentCheckNeeded: boolean; next: boolean; services: string[] };
export type PlanView = {
  organisation: boolean; planId: string; planName: string; price: string; minutesPerMonth: number; people: number | null; extra: string | null;
  minutesUsed: number; minutesLeft: number; extraMinutes: number; extraCharge: string | null; resetsOn: string; status: string; warning: string | null;
  canBuy: boolean; canManage: boolean; canSetPlan: boolean; customerId: string | null; setInSettings: boolean; pretend: boolean;
  plans: PlanOption[]; recent: { at: string; what: string; who: string | null; seconds: number; itemId: string | null }[]; peopleThisMonth: number | null;
  canChange: boolean; nextPlanName: string | null; nextPlanFrom: string | null;
  student: { domain: string; until: string; askAgain: boolean; runOut: boolean } | null;
  services: string[]; ownServices: string[] | null;
};

export const api = {
  plan: (organisation?: string) => call<PlanView>('GET', '/plan' + (organisation ? `?organisation=${encodeURIComponent(organisation)}` : '')),
  planCheckout: (plan: string) => call<{ url: string }>('POST', '/plan/checkout', { plan }),
  planManage: () => call<{ url: string }>('POST', '/plan/manage'),
  planChange: (plan: string) => call<PlanView>('POST', '/plan/change', { plan }),
  studentStart: (email: string) => call<{ sent: boolean }>('POST', '/plan/student/start', { email }),
  studentFinish: (email: string, code: string) => call<PlanView>('POST', '/plan/student/finish', { email, code }),
  setOrganisationPlan: (plan: string, customerId: string, organisation?: string, services?: string[] | null) => call<PlanView>('POST', '/plan/organisation', { plan, customerId, organisation, services }),
  organisations: () => call<OrganisationRow[]>('GET', '/organisations'),
  addOrganisation: (name: string, tenantId: string) => call<unknown>('POST', '/organisations', { name, tenantId }),
  changeOrganisation: (id: string, name: string, tenantId: string) => call<unknown>('PUT', `/organisations/${id}`, { name, tenantId }),
  pretendPay: (reference: string) => call<PlanView>('POST', `/plan/pretend/${encodeURIComponent(reference)}/pay`),
  pretendCancel: (how: 'end' | 'keep' | 'now') => call<PlanView>('POST', '/plan/pretend/cancel', { how }),
  users: () => call<UserView[]>('GET', '/users'),
  languages: () => call<{ max: number; languages: Lang[] }>('GET', '/languages'),
  me: () => call<UserView>('GET', '/me'),
  supportErrors: (reference?: string) => call<SupportError[]>('GET', `/support/errors${reference ? `?reference=${encodeURIComponent(reference)}` : ''}`),
  items: (mode: Mode = 'meeting') => call<Row[]>('GET', `/items?mode=${mode}`),
  item: (id: string) => call<Detail>('GET', `/items/${id}`),
  transcript: (id: string, v?: number) => call<Transcript>('GET', `/items/${id}/transcript${v ? `?version=${v}` : ''}`),
  outputs: (id: string) => call<Outputs | null>('GET', `/items/${id}/outputs`),
  audit: (id: string) => call<AuditEvent[]>('GET', `/items/${id}/audit`),
  verify: () => call<{ ok: boolean; count: number; problem: string | null }>('GET', '/audit/verify'),
  get: <T,>(path: string) => call<T>('GET', path),
  del: (path: string) => call<void>('DELETE', path),
  bulk: (action: string, ids: string[], userId?: string | null, reason?: string | null, dueDate?: string | null) =>
    call<BulkResult[]>('POST', '/items/bulk', { action, ids, userId: userId ?? null, reason: reason || null, dueDate: dueDate || null }),
  post: (path: string, body?: unknown) => call<any>('POST', path, body ?? {}),
  put: (path: string, body: unknown) => call<void>('PUT', path, body),
  form: (path: string, f: FormData) => call<{ id: string }>('POST', path, f),
  vocabulary: () => call<Term[]>('GET', '/vocabulary'),
  addTerm: (text: string, note: string) => call<Term>('POST', '/vocabulary', { text, note: note || null }),
  importTerms: (lines: string) => call<{ added: number; skipped: string[] }>('POST', '/vocabulary/import', { lines }),
  removeTerm: (id: string) => call<void>('DELETE', `/vocabulary/${id}`),
  widgetPolicy: () => call<WidgetPolicy>('GET', '/widget/policy'),
  setWidgetBlocked: (blockedSites: string[]) => call<WidgetPolicy>('PUT', '/widget/policy', { blockedSites }),
  widgetUses: () => call<WidgetUse[]>('GET', '/widget/sessions'),
  savedText: () => call<SavedText[]>('GET', '/saved-text'),
  addSavedText: (code: string, text: string) => call<SavedText>('POST', '/saved-text', { code, text }),
  changeSavedText: (id: string, code: string, text: string) => call<SavedText>('PUT', `/saved-text/${id}`, { code, text }),
  removeSavedText: (id: string) => call<void>('DELETE', `/saved-text/${id}`),
  letterhead: () => call<Letterhead>('GET', '/letterhead'),
  attachments: (id: string) => call<AttachmentList>('GET', `/items/${id}/attachments`),
  addAttachments: (id: string, files: File[]) => { const f = new FormData(); files.forEach(x => f.append('files', x)); return call<AttachmentList>('POST', `/items/${id}/attachments`, f); },
  removeAttachment: (id: string, aid: string) => call<AttachmentList>('DELETE', `/items/${id}/attachments/${aid}`),
  async attachmentFile(id: string, aid: string): Promise<Blob> {
    const res = await fetch(`/api/items/${id}/attachments/${aid}`, { headers: await authHeaders() });
    if (!res.ok) throw new Error((await res.json().catch(() => ({}))).error ?? res.statusText);
    return res.blob();
  },
  retention: () => call<Retention>('GET', '/retention'),
  proposeRetention: (meetings: RetentionRules, dictations: RetentionRules, note: string) =>
    call<Retention>('POST', '/retention/propose', { meetings, dictations, note: note.trim() || null }),
  agreeRetention: () => call<Retention>('POST', '/retention/agree'),
  dropRetention: () => call<Retention>('POST', '/retention/drop'),
  itemRetention: (id: string) => call<ItemRetention>('GET', `/items/${id}/retention`),
  holdItem: (id: string, reason: string) => call<ItemRetention>('POST', `/items/${id}/retention/hold`, { reason }),
  releaseItem: (id: string) => call<ItemRetention>('POST', `/items/${id}/retention/release`),
  uploadLetterhead: (kind: 'word' | 'pdf', file: File) => { const f = new FormData(); f.append('file', file); return call<Letterhead>('POST', `/letterhead/${kind}`, f); },
  removeLetterhead: (kind: 'word' | 'pdf') => call<Letterhead>('DELETE', `/letterhead/${kind}`),
  signOff: () => call<SignOff>('GET', '/signoff'),
  saveSignOff: (s: { on: boolean; closing: string; name: string; title: string }) => call<SignOff>('PUT', '/signoff', s),
  uploadSignature: (file: File) => { const f = new FormData(); f.append('file', file); return call<SignOff>('POST', '/signoff/picture', f); },
  removeSignature: () => call<SignOff>('DELETE', '/signoff/picture'),
  async signaturePicture(): Promise<Blob> {
    const res = await fetch('/api/signoff/picture', { headers: await authHeaders() });
    if (!res.ok) throw new Error('The signature picture could not be loaded.');
    return res.blob();
  },
  letterheadSpace: (s: { topFirstMm: number; topNextMm: number; bottomMm: number; sideMm: number; repeatFirstPage: boolean }) => call<Letterhead>('PUT', '/letterhead/space', s),
  /** A file from the letterhead area (the stored letterhead, or a sample letter on it). */
  async letterheadFile(path: string): Promise<Blob> {
    const res = await fetch(`/api/letterhead/${path}`, { headers: await authHeaders() });
    if (!res.ok) throw new Error((await res.json().catch(() => ({}))).error ?? res.statusText);
    return res.blob();
  },
  meet: () => call<MeetOverview>('GET', '/meet'),
  bookNoteTaker: (b: { meetingUrl: string; name: string | null; joinAt: string | null; spokenLanguages: string }) =>
    call<{ noteTaker: NoteTakerRow; joinedExisting: boolean; alreadyBooked: boolean }>('POST', '/meet', b),
  cancelNoteTaker: (id: string) => call<NoteTakerRow>('POST', `/meet/${id}/cancel`, {}),
  checkNoteTakers: () => call<MeetOverview>('POST', '/meet/check', {}),
  calendar: () => call<CalendarOverview>('GET', '/meet/calendar'),
  connectCalendar: (b: { source?: string; link?: string | null; autoSend?: boolean; spokenLanguages?: string }) => call<CalendarOverview>('PUT', '/meet/calendar', b),
  disconnectCalendar: () => call<CalendarOverview>('DELETE', '/meet/calendar'),
  switchCalendarMeeting: (eventKey: string, send: boolean) => call<CalendarOverview>('POST', '/meet/calendar/switch', { eventKey, send }),
  reopenRequests: () => call<Reopen[]>('GET', '/reopen'),
  deleteRequests: () => call<DeleteRequest[]>('GET', '/delete-requests'),
  checkExport: (id: string, file: File) => { const f = new FormData(); f.append('file', file); return call<ExportCheck>('POST', `/items/${id}/export/check`, f); },
  /** Downloads the minutes as Word or PDF and saves them under the name the server gives. */
  /** Fetches an export (the file itself, or an unsent email with it attached) with the name the server gives. */
  async exportFile(id: string, format: 'docx' | 'pdf', parts: string[], kind: 'export' | 'draft' | 'share' = 'export', template?: string, translation?: string, recording = false): Promise<File> {
    const path = kind === 'draft' ? 'export/draft' : 'export';
    const res = await fetch(`/api/items/${id}/${path}?format=${format}&parts=${parts.join(',')}${kind === 'share' ? '&purpose=share' : ''}${tpl(template, translation)}${kind === 'draft' && recording ? '&recording=true' : ''}`, { headers: await authHeaders() });
    if (!res.ok) throw new Error((await res.json().catch(() => ({}))).error ?? res.statusText);
    const cd = res.headers.get('Content-Disposition') ?? '';
    const name = /filename\*=UTF-8''([^;]+)/i.exec(cd)?.[1] ?? /filename="?([^";]+)"?/i.exec(cd)?.[1] ?? `meeting.${format}`;
    const blob = await res.blob();
    return new File([blob], decodeURIComponent(name), { type: blob.type });
  },
  /** Downloads the minutes as Word or PDF and saves them under the name the server gives. */
  async exportMinutes(id: string, format: 'docx' | 'pdf', parts: string[], kind: 'export' | 'draft' = 'export', template?: string, translation?: string): Promise<void> {
    saveFile(await api.exportFile(id, format, parts, kind, template, translation));
  },
  /** The PDF as the person would download it, for showing in a browser tab. */
  async previewMinutes(id: string, parts: string[], template?: string, translation?: string): Promise<Blob> {
    const res = await fetch(`/api/items/${id}/export?format=pdf&preview=true&parts=${parts.join(',')}${tpl(template, translation)}`, { headers: await authHeaders() });
    if (!res.ok) throw new Error((await res.json().catch(() => ({}))).error ?? res.statusText);
    return res.blob();
  },
  emailMinutes: (id: string, format: 'docx' | 'pdf', to: string, note: string, parts: string[], template?: string, translation?: string, recording = false) =>
    call<{ message: string }>('POST', `/items/${id}/export/email`, { format, to, note: note.trim() || null, parts: parts.join(','), template: template || null,
      translation: translation || null, recording }),
  mailDrafts: () => call<{ available: boolean; outlookOwn: boolean; gmail: boolean }>('GET', '/mail-drafts'),
  ownDraft: (id: string, service: 'outlook' | 'gmail', mailToken: string, format: 'docx' | 'pdf', parts: string[], template?: string, translation?: string, recording = false) =>
    call<{ webLink: string | null }>('POST', `/items/${id}/export/own-draft`, { service, mailToken, format, parts: parts.join(','), template: template || null,
      translation: translation || null, recording }),
  outlookDraft: (id: string, format: 'docx' | 'pdf', parts: string[], template?: string, translation?: string, recording = false) =>
    call<{ webLink: string | null }>('POST', `/items/${id}/export/outlook`, { format, parts: parts.join(','), template: template || null,
      translation: translation || null, recording }),
  /** Links sent so far that let people outside VerbaFlow watch or download this recording. */
  shares: (id: string) => call<RecordingShares>('GET', `/items/${id}/shares`),
  stopShare: (id: string, shareId: string) => call<void>('POST', `/items/${id}/shares/${shareId}/stop`),
  workload: (mode: string, days: number, department: string) =>
    call<Workload>('GET', `/workload?mode=${mode}&days=${days}${department ? `&department=${encodeURIComponent(department)}` : ''}`),
  emailService: () => call<{ real: boolean; sender: string | null; yourEmail: string | null }>('GET', '/email-service'),
  testEmail: (to: string) => call<{ to: string; outcome: 'Saved' | 'HandedOver' | 'StillWaiting' }>('POST', '/email-service/test', { to: to || null }),
  notifications: () => call<NotificationList>('GET', '/notifications'),
  markRead: (id?: string) => call<NotificationList>('POST', '/notifications/read', { id: id ?? null }),
  notificationSettings: () => call<NotificationSettings>('GET', '/notifications/settings'),
  setNotificationEmail: (emailOn: string[]) => call<NotificationSettings>('PUT', '/notifications/settings', { emailOn }),
  minutesTemplates: () => call<MinutesTemplates>('GET', '/minutes-templates'),
  addTemplate: (t: TemplateInput) => call<MinutesTemplate>('POST', '/minutes-templates', t),
  changeTemplate: (id: string, t: TemplateInput) => call<MinutesTemplate>('PUT', `/minutes-templates/${id}`, t),
  removeTemplate: (id: string) => call<void>('DELETE', `/minutes-templates/${id}`),
  uploadTemplateLogo: (id: string, file: File) => { const f = new FormData(); f.append('file', file); return call<MinutesTemplate>('POST', `/minutes-templates/${id}/logo`, f); },
  removeTemplateLogo: (id: string) => call<MinutesTemplate>('DELETE', `/minutes-templates/${id}/logo`),
  /** A file from a template (its logo, or a sample of minutes laid out with it). */
  async templateFile(id: string, path: string): Promise<Blob> {
    const res = await fetch(`/api/minutes-templates/${id}/${path}`, { headers: await authHeaders() });
    if (!res.ok) throw new Error((await res.json().catch(() => ({}))).error ?? res.statusText);
    return res.blob();
  },
  async audio(id: string, download = false): Promise<Blob> {
    const res = await fetch(`/api/items/${id}/audio${download ? '?download=true' : ''}`, { headers: await authHeaders() });
    if (!res.ok) throw new Error((await res.json().catch(() => ({}))).error ?? res.statusText);
    return res.blob();
  },
};

export interface RetentionRules { deleteApprovedAfterDays: number | null; removeRecordingAfterDays: number | null; deleteUnapprovedAfterDays: number | null }
export interface Retention {
  meetings: RetentionRules; dictations: RetentionRules; agreedAt: string | null; agreedBy: string[]; appliesFrom: string | null;
  proposal: { meetings: RetentionRules; dictations: RetentionRules; proposedBy: string; at: string; note: string | null; youProposed: boolean } | null;
  isAdmin: boolean;
  due: { itemId: string; name: string; mode: string; status: string; action: 'delete' | 'remove-recording'; dueAt: string }[];
  holds: { itemId: string; name: string; by: string; at: string; reason: string }[];
}
export interface AttachmentRow { id: string; fileName: string; contentType: string; sizeBytes: number; addedBy: string; addedAt: string; canRemove: boolean }
export interface AttachmentList { files: AttachmentRow[]; canAdd: boolean; why: string | null }
export interface ItemRetention { note: string | null; held: boolean; holdReason: string | null; canHold: boolean }

export interface ExportCheck { matches: boolean; message: string; sha256: string }

export const fmtLen = (ms: number) => {
  const s = Math.round(ms / 1000), h = Math.floor(s / 3600), m = Math.floor((s % 3600) / 60), x = s % 60;
  const p = (n: number) => String(n).padStart(2, '0');
  return h ? `${h}:${p(m)}:${p(x)}` : `${m}:${p(x)}`;
};
export const fmtDate = (iso: string) => new Date(iso).toLocaleDateString('en-GB', { day: '2-digit', month: 'short', year: 'numeric' });

export type TranslationLanguage = { code: string; name: string };
export type TranslationRow = { language: string; name: string; madeBy: string; madeAt: string; upToDate: boolean; untranslated: number };
export type Translations = { canTranslate: boolean; languages: TranslationLanguage[]; translations: TranslationRow[]; whyNot: string | null };
export type TranslatedLine = { time: string | null; speaker: string | null; original: string; translated: string; marker: string | null };
export type TranslationPage = {
  itemName: string; dictation: boolean; row: TranslationRow; canTranslate: boolean; engine: string;
  summary: string | null; summaryTranslated: string | null; actions: string[]; actionsTranslated: string[];
  minutes: string | null; minutesTranslated: string | null; tone: string | null; toneTranslated: string | null; lines: TranslatedLine[];
};

/** A link sent by email that lets someone outside VerbaFlow watch or download the recording. */
export type ShareLink = { id: string; by: string; createdAt: string; until: string; via: string; recipients: number; works: boolean; canStop: boolean };
export type RecordingShares = { links: ShareLink[]; days: number; onlyThisComputer: boolean };
