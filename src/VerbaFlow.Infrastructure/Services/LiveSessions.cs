using System.Collections.Concurrent;
using System.Security.Cryptography;
using VerbaFlow.Core.Domain;
using VerbaFlow.Core.Providers;
using VerbaFlow.Core.Transcripts;
using VerbaFlow.Infrastructure.Azure;

namespace VerbaFlow.Infrastructure.Services;

/// <summary>
/// Speech mode: the text heard live, kept with the item it was saved as. Used as the item's text when it covers the
/// whole recording and the live service finished cleanly; otherwise the text is worked out again from the recording.
/// </summary>
/// <param name="Phrases">The phrases as the speech service heard them (spoken commands not yet applied).</param>
/// <param name="Finished">The live service was told the recording had ended and finished its last phrase.</param>
/// <param name="CoveredMs">How much of the recording reached the live service.</param>
/// <param name="Reconnects">How often the connection was lost and made again while speaking.</param>
/// <param name="FailureReference">Set when the live service stopped working (the VF- reference of the report).</param>
/// <param name="EarlierGap">Set when an unfinished Speech item was carried on and the text saved before was already incomplete (why).</param>
/// <param name="Fixes">Corrections typed into the live text while speaking; put in as the speaker's own edit when converted.</param>
public sealed record LiveTranscript(Guid ItemId, string Engine, IReadOnlyList<Segment> Phrases, bool Finished, int CoveredMs,
    int Reconnects, string? FailureReference, string? EarlierGap = null, IReadOnlyList<LiveFix>? Fixes = null)
{
    /// <summary>Why the live text cannot stand as the item's text, in plain words, or null when it can.</summary>
    public string? Problem(int lengthMs) =>
        EarlierGap is not null ? $"the text saved earlier was incomplete ({EarlierGap})"
        : FailureReference is not null ? $"the live speech service stopped ({FailureReference})"
        : !Finished ? "the live text was not finished (the connection was lost at the end)"
        : CoveredMs < lengthMs - 1500 ? "part of the recording did not reach the live speech service"
        : Phrases.Count == 0 ? "no words were heard live"
        : null;
}

/// <summary>What a dictation's spoken commands need: the words to tell the speech service to expect, and the saved text for "insert".</summary>
public static class DictationContext
{
    /// <param name="space">Whose vocabulary and saved text: null for the organisation's, or a personal account's (User.Space / Item.Space).</param>
    public static async Task<(List<string> Phrases, IReadOnlyList<SavedText> Saved)> LoadAsync(Stores stores, Guid? space)
    {
        var phrases = (await VocabularyService.InAsync(stores, space)).Select(v => v.Text).ToList();
        // Saved text a dictation can drop in with "insert <code>"; its codes help the speech service hear them.
        var saved = await SavedTextService.InAsync(stores, space);
        phrases.AddRange(saved.Select(t => "insert " + t.Code).Distinct(StringComparer.OrdinalIgnoreCase).Take(Math.Max(0, VocabularyService.MaxTerms - phrases.Count)));
        // The list commands are easy to mishear ("end list" came back as "endless"), so the speech service is told to expect them.
        phrases.AddRange(new[] { "bullet point", "numbered point", "end list", "scratch that" }.Take(Math.Max(0, VocabularyService.MaxTerms - phrases.Count)));
        return (phrases, saved);
    }

    /// <summary>The phrases with the spoken commands applied, as they will be shown (live) and saved.</summary>
    public static IReadOnlyList<Segment> Apply(IEnumerable<Segment> phrases, IReadOnlyList<SavedText> saved, IReadOnlyList<string> names) =>
        DictationCommands.ApplyCounted(AzureSpeechService.MergeTurns(phrases), saved.Select(t => (t.Code, t.Text)).ToList(), names,
            spokenPunctuationOnly: true).Segments;
}

/// <summary>One person speaking in Speech mode. It lives across lost connections until the recording is saved.</summary>
public sealed class LiveSession
{
    private readonly object _gate = new();
    private readonly List<Segment> _phrases = [];
    private readonly List<LiveFix> _fixes = [];
    private int _generation, _fromMs, _reconnects, _connections;
    private long _bytes;
    private bool _finished;
    private string? _failure, _earlierGap;
    private CancellationTokenSource? _current;

    /// <summary>
    /// Carrying on with an unfinished Speech item: the text saved with it comes back, so new speech is added after it.
    /// </summary>
    public void Seed(LiveTranscript saved, int lengthMs)
    {
        lock (_gate)
        {
            _phrases.AddRange(saved.Phrases);
            _fixes.AddRange(saved.Fixes ?? []);
            _fromMs = saved.CoveredMs;
            _finished = saved.Finished;
            _reconnects = saved.Reconnects;
            _earlierGap = saved.EarlierGap ?? (saved.Problem(lengthMs) is { } why ? why : null);
            _connections = 1;
            _resuming = true; // the first connection now is a carry-on, not a lost one
        }
    }

    public Guid Id { get; } = Guid.NewGuid();
    public required Guid OwnerId { get; init; }
    public required string[] Languages { get; init; }
    public required string Engine { get; init; }
    public required List<string> Phrases { get; init; }
    public required IReadOnlyList<SavedText> Saved { get; init; }
    public DateTimeOffset LastUsed { get; set; }

    /// <summary>
    /// A connection starts (again) with audio from <paramref name="fromMs"/>. Phrases heard after that point are dropped,
    /// since the audio is sent again, and any earlier connection is told to stop.
    /// </summary>
    public (int Generation, CancellationToken Stop) Connect(int fromMs)
    {
        lock (_gate)
        {
            _current?.Cancel();
            _current = new CancellationTokenSource();
            if (_connections++ > 0 && !_resuming) _reconnects++;
            _resuming = false;
            _fromMs = Math.Max(0, fromMs);
            _bytes = 0;
            _finished = false;
            _phrases.RemoveAll(p => p.EndMs > _fromMs + 50);
            // Everything after the kept text is sent again, so a gap left in a carried-on item is filled now.
            if (_fromMs <= (_phrases.Count == 0 ? 0 : _phrases.Max(p => p.EndMs)) + 1500) _earlierGap = null;
            _failure = null;
            return (++_generation, _current.Token);
        }
    }

    /// <summary>Where the audio of the current connection starts, so its times can be put on the recording's clock.</summary>
    public int Offset(int generation) { lock (_gate) return generation == _generation ? _fromMs : -1; }

    public void Heard(int generation, int bytes) { lock (_gate) { _allBytes += bytes; if (generation == _generation) _bytes += bytes; } }

    private long _allBytes;
    /// <summary>All the audio sent to the speech service on every connection (16 kHz, 16-bit: 32 bytes a millisecond), for plans.</summary>
    public int HeardMs { get { lock (_gate) return (int)Math.Min(int.MaxValue, _allBytes / 32); } }
    /// <summary>What the minutes are counted as: "live" (Speech mode) or "widget".</summary>
    public string UsageKind { get; set; } = "live";
    /// <summary>Whose minutes this session's speech counts against (see BillingAccounts).</summary>
    public Guid Account { get; init; }

    public bool AddFinal(int generation, Segment phrase)
    {
        lock (_gate)
        {
            if (generation != _generation) return false;
            _phrases.Add(phrase);
            return true;
        }
    }

    public void Finish(int generation) { lock (_gate) if (generation == _generation) _finished = true; }
    public void Fail(int generation, string reference) { lock (_gate) if (generation == _generation) _failure = reference; }
    public bool Failed { get { lock (_gate) return _failure is not null; } }

    /// <summary>The finished phrases with spoken commands applied, and where the last one ends (to carry on from after a lost connection).</summary>
    public (IReadOnlyList<Segment> Text, int HeardToMs, HashSet<int> Fixed) Snapshot()
    {
        List<Segment> phrases;
        lock (_gate) phrases = [.. _phrases];
        var (text, fixd) = Show(phrases);
        return (text, phrases.Count == 0 ? 0 : phrases.Max(p => p.EndMs), fixd);
    }

    /// <summary>Phrases as they are shown: spoken commands applied, then the corrections typed so far.</summary>
    public (List<Segment> Segments, HashSet<int> Fixed) Show(IEnumerable<Segment> phrases)
    {
        List<LiveFix> fixes;
        lock (_gate) fixes = [.. _fixes];
        return LiveFixes.Apply(DictationContext.Apply(phrases, Saved, Phrases), fixes);
    }

    /// <summary>
    /// A correction typed into a finished passage. <paramref name="original"/> is the passage as the person saw it; the
    /// correction is refused when that passage is not (or no longer) there.
    /// </summary>
    public (List<Segment> Segments, HashSet<int> Fixed) AddFix(int startMs, string? original, string? text)
    {
        original ??= ""; text = (text ?? "").Replace("\r\n", "\n").Trim();
        if (text.Length > LiveFixes.MaxLength) throw new DomainException("That correction is too long.");
        var (shown, _) = Show(PhrasesSoFar());
        // The passage may have grown since the person started typing (they kept speaking): what they saw must still be its start.
        if (!shown.Any(s => Math.Abs(s.StartMs - startMs) <= 40 && LiveFixes.Fit(s.Text, new LiveFix(startMs, original, text)) is not null))
            throw new DomainException("That part of the text has changed since you started correcting it. Try again.");
        lock (_gate)
        {
            if (_fixes.Count >= LiveFixes.MaxFixes) throw new DomainException("That is as many corrections as can be made while speaking. Make the rest after saving.");
            if (text != original) _fixes.Add(new LiveFix(startMs, original, text));
        }
        return Show(PhrasesSoFar());
    }

    public int FixCount { get { lock (_gate) return _fixes.Count; } }

    /// <summary>The finished phrases as heard, commands not yet applied.</summary>
    public List<Segment> PhrasesSoFar() { lock (_gate) return [.. _phrases]; }

    public LiveTranscript ToTranscript(Guid itemId)
    {
        lock (_gate)
            return new LiveTranscript(itemId, Engine, [.. _phrases.OrderBy(p => p.StartMs)], _finished, _fromMs + (int)(_bytes / 32), _reconnects, _failure, _earlierGap,
                _fixes.Count == 0 ? null : [.. _fixes]);
    }

    public void Close() { lock (_gate) _current?.Cancel(); }

    private bool _resuming;
    /// <summary>The person is speaking again after Stop (or after carrying on): the next connection is not a lost one.</summary>
    public void Resume() { lock (_gate) _resuming = true; }
}

/// <summary>
/// Live sessions in memory. A browser opens one, then connects to it with a single-use ticket (a browser cannot send the
/// sign-in header on a live connection). Sessions not used for six hours are forgotten.
/// </summary>
public sealed class LiveSessions(Stores stores, ILiveSpeech live, TimeProvider clock, BillingService? billing = null)
{
    private readonly ConcurrentDictionary<Guid, LiveSession> _sessions = new();
    private readonly ConcurrentDictionary<string, (Guid Session, DateTimeOffset Until)> _tickets = new();

    public string EngineName => live.Name;

    /// <param name="service">The part of VerbaFlow the live text is for (Speech mode or the Widget); the plan must include it.</param>
    public async Task<(LiveSession Session, string Ticket)> StartAsync(User user, string? spokenLanguages, LiveTranscript? carryOn = null, int carryOnLengthMs = 0,
        string service = AppServices.Speech)
    {
        Tidy();
        var languages = (spokenLanguages ?? "").Split(new[] { ',', '+' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(SpokenLanguageCatalogue.Normalise).Where(x => x is not null).Select(x => x!).Distinct().ToArray();
        if (languages.Contains("auto") || languages.Length == 0)
            throw new DomainException("Choose the language you will speak. Speech mode cannot detect it automatically.");
        if (languages.Select(SpokenLanguageCatalogue.Find).FirstOrDefault(l => l is { Live: false }) is { } notLive)
            throw new DomainException($"{notLive.Name} has no live text yet. Use Dictate instead: record, then it is converted to text.");
        if (languages.Length > SpokenLanguageCatalogue.MaxPerRecording)
            throw new DomainException($"Choose at most {SpokenLanguageCatalogue.MaxPerRecording} languages.");
        // A plan whose minutes are used up starts no new live speech (speech already under way is never cut off).
        if (billing is not null)
        {
            await billing.EnsureServiceAsync(user, service);
            await billing.EnsureMinutesLeftAsync(user);
        }
        var (phrases, saved) = await DictationContext.LoadAsync(stores, user.Space);
        var s = new LiveSession { OwnerId = user.Id, Account = BillingAccounts.Of(user), Languages = languages, Engine = live.Name, Phrases = phrases, Saved = saved, LastUsed = clock.GetUtcNow() };
        if (carryOn is not null) s.Seed(carryOn, carryOnLengthMs);
        _sessions[s.Id] = s;
        return (s, Ticket(s));
    }

    public string NewTicket(User user, Guid id) => Ticket(Require(user, id));

    /// <summary>The session a ticket is for, or null. A ticket works once and only for a minute.</summary>
    public LiveSession? Redeem(Guid id, string? ticket)
    {
        if (string.IsNullOrEmpty(ticket) || !_tickets.TryRemove(ticket, out var t)) return null;
        if (t.Session != id || t.Until < clock.GetUtcNow() || !_sessions.TryGetValue(id, out var s)) return null;
        s.LastUsed = clock.GetUtcNow();
        return s;
    }

    /// <summary>The session's text for saving with the recording; the session is closed and forgotten.</summary>
    public LiveTranscript? Take(User user, Guid id, Guid itemId)
    {
        if (!_sessions.TryGetValue(id, out var s) || s.OwnerId != user.Id) return null;
        _sessions.TryRemove(id, out _);
        s.Close();
        Count(s);
        return s.ToTranscript(itemId);
    }

    /// <summary>The session's text so far, for saving an unfinished Speech item; the session carries on.</summary>
    public LiveTranscript? Peek(User user, Guid id, Guid itemId) =>
        _sessions.TryGetValue(id, out var s) && s.OwnerId == user.Id ? s.ToTranscript(itemId) : null;

    public void Resume(User user, Guid id) => Require(user, id).Resume();

    public (List<Segment> Segments, HashSet<int> Fixed) Fix(User user, Guid id, int startMs, string? original, string? text) =>
        Require(user, id).AddFix(startMs, original, text);

    public void Discard(User user, Guid id)
    {
        if (_sessions.TryGetValue(id, out var s) && s.OwnerId == user.Id && _sessions.TryRemove(id, out _)) { s.Close(); Count(s); }
    }

    /// <summary>The last counting of a finished session's minutes (tests wait for it).</summary>
    public Task LastCount { get; private set; } = Task.CompletedTask;

    /// <summary>A session that has ended: the audio its speech service heard counts against the plan.</summary>
    private void Count(LiveSession s)
    {
        if (billing is null || s.HeardMs <= 0) return;
        LastCount = Task.Run(async () =>
        {
            try { await billing.RecordAsync(s.Account, s.OwnerId, s.UsageKind, s.HeardMs); }
            catch { /* counting must never break speech; a missed count is the account's gain */ }
        });
    }

    public Task<ILiveRecognition> RecogniseAsync(LiveSession s, int fromMs, CancellationToken ct) => live.StartAsync(new LiveOptions(s.Languages, s.Phrases, fromMs), ct);

    private LiveSession Require(User user, Guid id)
    {
        if (!_sessions.TryGetValue(id, out var s)) throw new NotFoundException("That live session has ended.");
        if (s.OwnerId != user.Id) throw new ForbiddenException("This live session belongs to someone else.");
        s.LastUsed = clock.GetUtcNow();
        return s;
    }

    private string Ticket(LiveSession s)
    {
        var ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        _tickets[ticket] = (s.Id, clock.GetUtcNow().AddMinutes(1));
        return ticket;
    }

    private void Tidy()
    {
        var now = clock.GetUtcNow();
        foreach (var (k, t) in _tickets) if (t.Until < now) _tickets.TryRemove(k, out _);
        foreach (var (k, s) in _sessions) if (s.LastUsed < now.AddHours(-6) && _sessions.TryRemove(k, out _)) { s.Close(); Count(s); }
    }
}
