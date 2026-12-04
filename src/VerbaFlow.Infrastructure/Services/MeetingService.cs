using VerbaFlow.Core.Audit;
using VerbaFlow.Core.Domain;
using VerbaFlow.Core.Providers;
using VerbaFlow.Core.Security;
using VerbaFlow.Core.Transcripts;
using VerbaFlow.Infrastructure.Media;

namespace VerbaFlow.Infrastructure.Services;

/// <summary>
/// Meeting mode: recording, import, workflow, transcript editing, reopening and audit.
/// Every method checks permission first, changes state, and appends an audit entry.
/// </summary>
public sealed class MeetingService(Stores stores, IMalwareScanner scanner, ProcessingQueue queue, PlatformPolicy policy,
    TimeProvider clock, IAiOutputService ai, FailureReporter reporter)
{
    private const string Product = "speak";

    private static readonly HashSet<string> MediaExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mp3", ".wav", ".m4a", ".mp4", ".webm", ".ogg", ".opus", ".mov", ".aac", ".flac", ".mkv", ".wma" };

    // ---------- capture ----------

    public async Task<Guid> CreateRecordingAsync(User actor, RecordingUpload up, CancellationToken ct = default)
    {
        // A dictation is one person speaking, so there is nobody else to tell and no consent notice or markers.
        var dictation = up.Mode is ItemMode.Dictate or ItemMode.Speech;
        if (!dictation && !up.ConsentNoticeGiven)
            throw new DomainException("Confirm that everyone was told the meeting is being recorded before saving.");
        if (up.LengthMs <= 0) throw new DomainException("The recording has no length.");
        if (dictation) CheckDictation(up.Name, up.DocumentType);

        var staged = await StageAndScanAsync(actor, up.Audio, up.FileName, "recording", ct);
        var id = Guid.NewGuid();
        var now = clock.GetUtcNow();
        var item = Item.CreateRecorded(id, actor.Id, up.Name, up.LengthMs, up.OutputLanguage, now, up.Mode);
        item.BelongTo(actor);
        if (!string.IsNullOrWhiteSpace(up.ClientReference)) item.UpdateDetails(null, up.ClientReference, null, null, null, false);
        if (dictation) item.SetDocumentType(up.DocumentType);
        item.SetSpokenLanguages(up.SpokenLanguages ?? up.OutputLanguage);
        if (!dictation)
        {
            item.SetIntroductions(up.Introductions ?? []);
            // Introductions say how many people there are, unless the recorder gave a count as well.
            var people = item.IntroducedPeople.Count;
            ApplySpeakerCount(item, up.NumSpeakers ?? (people >= 2 ? Math.Min(people, 20) : null));
            item.AddMarker(new TimelineMarker { Type = MarkerType.ConsentNotice, OffsetMs = 0, Note = "Notice given before recording", ActorId = actor.Id, At = now });
            foreach (var m in up.Markers.OrderBy(m => m.OffsetMs))
                item.AddMarker(new TimelineMarker { Type = m.Type, OffsetMs = m.OffsetMs, Note = m.Note, ActorId = actor.Id, At = now });
        }

        var asset = await stores.Media.CommitOriginalAsync(staged, id, SafeName(up.FileName), up.ContentType, "Recorded in app");
        // Speech mode: the text heard live is kept with the item before it is queued, so the conversion can use it.
        var live = up.Mode == ItemMode.Speech ? up.Live?.Text is { } heard ? heard with { ItemId = id } : null : null;
        if (live is not null) await stores.LiveText.UpsertAsync(id, live);
        await stores.Items.UpsertAsync(id, item);
        await Audit(actor, "author", id, "item.created", ("source", "Recorded in app"), ("sha256", asset.Sha256),
            ("sizeBytes", asset.SizeBytes), ("lengthMs", up.LengthMs), ("mode", up.Mode.ToString()), ("consentNoticeConfirmed", dictation ? null : true),
            ("introductions", item.Introductions.Count == 0 ? null : item.Introductions.Count));
        if (up.Mode == ItemMode.Speech) await AuditLiveAsync(actor, id, live, up.Live, up.LengthMs);
        foreach (var m in item.Markers.Where(m => m.Type is MarkerType.Objection or MarkerType.Pause))
            await Audit(actor, "author", id, m.Type == MarkerType.Objection ? "recording.objection_logged" : "recording.paused",
                ("offsetMs", m.OffsetMs), ("note", m.Note));
        queue.Enqueue(id);
        return id;
    }

    // ---------- unfinished dictations ----------

    /// <summary>
    /// Saves a dictation unfinished, to carry on later. The first save creates it (with name, type and reference); later saves
    /// add a new audio file each time. Nothing is converted to text until the author finishes it. Only the author can save.
    /// </summary>
    public async Task<Guid> SaveDraftAsync(User actor, Guid? id, DraftUpload up, CancellationToken ct = default)
    {
        Item item;
        if (id is { } existing)
        {
            item = await stores.RequireItemAsync(existing);
            RequireDraftAuthor(actor, item);
        }
        else
        {
            CheckDictation(up.Name, up.DocumentType);
            if (up.LengthMs <= 0) throw new DomainException("The dictation has no length.");
            item = Item.CreateDraft(Guid.NewGuid(), actor.Id, up.Name!, up.LengthMs, up.OutputLanguage, clock.GetUtcNow(), up.Mode);
            item.BelongTo(actor);
            if (!string.IsNullOrWhiteSpace(up.ClientReference)) item.UpdateDetails(null, up.ClientReference, null, null, null, false);
            item.SetDocumentType(up.DocumentType);
            item.SetSpokenLanguages(up.SpokenLanguages ?? up.OutputLanguage);
        }
        var version = item.SaveDraft(up.LengthMs);
        var staged = await StageAndScanAsync(actor, up.Audio, up.FileName, "recording", ct);
        var asset = await stores.Media.CommitDraftAsync(staged, item.Id, version, SafeName(up.FileName), up.ContentType);
        await KeepLiveTextAsync(item, up.Live);
        await stores.Items.UpsertAsync(item.Id, item);
        if (id is null) await Audit(actor, "author", item.Id, "item.created", ("source", "Recorded in app"), ("mode", item.Mode.ToString()), ("unfinished", true));
        await Audit(actor, "author", item.Id, "draft.saved", ("save", version), ("sha256", asset.Sha256), ("sizeBytes", asset.SizeBytes), ("lengthMs", up.LengthMs));
        return item.Id;
    }

    /// <summary>The author has finished an unfinished dictation: its final audio becomes the recording and is converted to text.</summary>
    public async Task FinishDraftAsync(User actor, Guid id, DraftUpload up, CancellationToken ct = default)
    {
        var item = await stores.RequireItemAsync(id);
        RequireDraftAuthor(actor, item);
        item.FinishDraft(up.LengthMs);
        var staged = await StageAndScanAsync(actor, up.Audio, up.FileName, "recording", ct);
        var asset = await stores.Media.CommitOriginalAsync(staged, id, SafeName(up.FileName), up.ContentType, "Recorded in app");
        var live = await KeepLiveTextAsync(item, up.Live);
        await stores.Items.UpsertAsync(id, item);
        await Audit(actor, "author", id, "draft.finished", ("savesBefore", item.DraftVersion), ("sha256", asset.Sha256),
            ("sizeBytes", asset.SizeBytes), ("lengthMs", up.LengthMs));
        if (item.Mode == ItemMode.Speech) await AuditLiveAsync(actor, id, live, up.Live, up.LengthMs);
        queue.Enqueue(id);
    }

    /// <summary>
    /// The author changes the recording of a dictation that is with them and not yet approved (more put in, or part recorded
    /// over). The new recording is kept alongside the old ones and the dictation is converted to text again, replacing
    /// saved corrections only when the author agreed.
    /// </summary>
    public async Task ChangeRecordingAsync(User actor, Guid id, DraftUpload up, bool discardEdits, CancellationToken ct = default)
    {
        var item = await stores.RequireItemAsync(id);
        if (item.OwnerId != actor.Id) throw new ForbiddenException("Only the person who dictated this can change its recording.");
        if (await RecordingRemovedAsync(item) is { } removed) throw new DomainException(removed);
        if ((await stores.Items.ListAsync()).Any(i => i.SupersedesItemId == id)) throw new DomainException("A newer version of this dictation exists.");
        var transcript = await stores.Transcripts.GetAsync(id);
        var edits = transcript is null ? 0 : transcript.PersonVersions;
        if (edits > 0 && !discardEdits)
            throw new DomainException("This text has saved corrections, and converting the changed recording would replace them.");
        var previous = await stores.Media.FindCurrentAsync(item.MediaSourceItemId);
        var revision = item.ReplaceRecording(up.LengthMs);
        var staged = await StageAndScanAsync(actor, up.Audio, up.FileName, "recording", ct);
        var asset = await stores.Media.CommitRevisionAsync(staged, id, revision, SafeName(up.FileName), up.ContentType);
        await stores.Items.UpsertAsync(id, item);
        await Audit(actor, "author", id, "recording.changed", ("change", revision), ("sha256", asset.Sha256), ("previousSha256", previous?.Sha256),
            ("sizeBytes", asset.SizeBytes), ("lengthMs", up.LengthMs), ("replacedEdits", edits));
        queue.Enqueue(id);
    }

    /// <summary>
    /// Speech mode: keeps the text heard live with the item, so its conversion (and carrying on later) can use it. Without new
    /// live text (the session had ended) the text saved before stays; whether it covers the recording is checked on conversion.
    /// </summary>
    private async Task<LiveTranscript?> KeepLiveTextAsync(Item item, LiveUpload? live)
    {
        if (item.Mode != ItemMode.Speech) return null;
        if (live?.Text is { } heard)
        {
            var t = heard with { ItemId = item.Id };
            await stores.LiveText.UpsertAsync(item.Id, t);
            return t;
        }
        return await stores.LiveText.GetAsync(item.Id);
    }

    private Task AuditLiveAsync(User actor, Guid id, LiveTranscript? live, LiveUpload? up, int lengthMs) =>
        Audit(actor, "author", id, "speech.live", ("liveEngine", live?.Engine), ("livePhrases", live?.Phrases.Count),
            ("liveFinished", live?.Finished), ("liveCoveredMs", live?.CoveredMs), ("reconnects", live?.Reconnects), ("liveFailure", live?.FailureReference),
            ("liveText", live is null ? "none (the live session had ended)" : live.Problem(lengthMs) is { } why ? $"not usable: {why}" : "complete"),
            ("textDelayMedianMs", up?.DelayMedianMs), ("textDelayWorstMs", up?.DelayWorstMs));

    private static void RequireDraftAuthor(User actor, Item item)
    {
        if (item.OwnerId != actor.Id) throw new ForbiddenException("Only the person who dictated this can carry on with it.");
        if (item.Status != ItemStatus.Draft) throw new DomainException("This dictation has already been sent to be converted to text, so it can no longer be added to.");
    }

    public async Task<Guid> ImportAsync(User actor, ImportUpload up, CancellationToken ct = default)
    {
        if (!up.RightsConfirmed)
            throw new DomainException("Confirm that you have the right to process this file before importing.");
        var ext = Path.GetExtension(up.FileName);
        if (!MediaExtensions.Contains(ext) && !(up.ContentType.StartsWith("audio/") || up.ContentType.StartsWith("video/")))
            throw new DomainException("Only audio and video files can be imported. Attach documents to an existing item instead.");
        if (up.Mode == ItemMode.Speech) throw new DomainException("Speech mode is for speaking live. Import a recording as a dictation instead.");
        if (up.Mode == ItemMode.Dictate) CheckDictation(up.Name, up.DocumentType);

        var staged = await StageAndScanAsync(actor, up.File, up.FileName, "import", ct);
        var id = Guid.NewGuid();
        var name = string.IsNullOrWhiteSpace(up.Name) ? Path.GetFileNameWithoutExtension(up.FileName) : up.Name!;
        var item = Item.CreateImported(id, actor.Id, name, up.LengthMs, up.OutputLanguage, clock.GetUtcNow(), SafeName(up.FileName), up.SourceNote, up.Mode);
        item.BelongTo(actor);
        if (!string.IsNullOrWhiteSpace(up.ClientReference)) item.UpdateDetails(null, up.ClientReference, null, null, null, false);
        if (up.Mode == ItemMode.Dictate) item.SetDocumentType(up.DocumentType);
        item.SetSpokenLanguages(up.SpokenLanguages ?? up.OutputLanguage);
        if (up.Mode != ItemMode.Dictate) ApplySpeakerCount(item, up.NumSpeakers);
        var asset = await stores.Media.CommitOriginalAsync(staged, id, SafeName(up.FileName), up.ContentType, "Imported");
        await stores.Items.UpsertAsync(id, item);
        await Audit(actor, "importer", id, "item.imported", ("source", "Imported (external)"), ("originalFileName", SafeName(up.FileName)),
            ("claimedContentType", up.ContentType), ("mode", up.Mode.ToString()), ("sha256", asset.Sha256), ("sizeBytes", asset.SizeBytes),
            ("rightsConfirmed", true), ("sourceNote", up.SourceNote));
        queue.Enqueue(id);
        return id;
    }

    /// <summary>Longest online meeting video kept: a few hours of meeting video is far bigger than an upload.</summary>
    public const long MaxMeetingVideoBytes = 8L * 1024 * 1024 * 1024;

    /// <summary>
    /// Meet: the video Meet's note-taker recorded becomes a Meeting item for the person who booked it first; colleagues who
    /// asked for the same meeting can read it. Who the platform said was speaking is kept, so speakers get people's names.
    /// </summary>
    public async Task<Guid> CreateFromOnlineMeetingAsync(OnlineMeetingUpload up, CancellationToken ct = default)
    {
        var owner = await stores.RequireUserAsync(up.Requesters[0]);
        if (owner.Individual) throw new DomainException("Online meetings are not available in a personal account.");
        var staged = await StageAndScanAsync(owner, up.Video, up.FileName, "online-meeting", ct, MaxMeetingVideoBytes);
        var id = Guid.NewGuid();
        var now = clock.GetUtcNow();
        var note = $"{up.Platform} meeting, recorded by the note-taker {up.NoteTakerName}";
        var item = Item.CreateFromOnlineMeeting(id, owner.Id, up.Requesters.Skip(1), up.Name, now, note, SafeName(up.FileName));
        item.BelongTo(owner);
        item.SetSpokenLanguages(up.SpokenLanguages);
        item.AddMarker(new TimelineMarker { Type = MarkerType.ConsentNotice, OffsetMs = 0, ActorId = owner.Id, At = now,
            Note = $"The note-taker joined as a visible participant named {up.NoteTakerName} and announced the recording in the meeting chat" });
        var asset = await stores.Media.CommitOriginalAsync(staged, id, SafeName(up.FileName), up.ContentType, note);
        if (up.Speakers.Count > 0) await stores.MeetingSpeakers.UpsertAsync(id, new MeetingSpeakers(id, up.Speakers));
        // Each person's own audio, best effort: one that cannot be brought back or scanned is left out, and the meeting's
        // mixed sound is used for the words instead (processing does that when any part is missing).
        var voices = new List<PersonAudioPart>();
        int voicesFailed = 0;
        foreach (var v in up.Voices ?? [])
        {
            try
            {
                await using var stream = await v.Open(ct);
                var ext = v.Part.Format.ToLowerInvariant() switch { "wav" => "wav", _ => "mp3" };
                var file = $"person-{v.Part.Participant}-{voices.Count + 1}.{ext}";
                var voiceStaged = await StageAndScanAsync(owner, stream, file, "online-meeting-voice", ct, MaxMeetingVideoBytes);
                var voiceAsset = await stores.Media.CommitVoiceAsync(voiceStaged, id, voices.Count + 1, file, ext == "wav" ? "audio/wav" : "audio/mpeg",
                    $"{up.Platform} meeting, one person's own audio, recorded by the note-taker {up.NoteTakerName}");
                voices.Add(new PersonAudioPart(voiceAsset.Id, v.Part.Participant, v.Part.Name, v.Part.StartMs, v.Part.DurationMs));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                voicesFailed++;
                await reporter.ReportAsync("note-taker", id, ex);
            }
        }
        // All or nothing: words from some people's own audio and not others' would leave people out of the transcript.
        if (voices.Count > 0 && voicesFailed == 0) await stores.MeetingVoices.UpsertAsync(id, new MeetingVoices(id, voices));
        await stores.Items.UpsertAsync(id, item);
        await stores.Audit.AppendAsync(null, "system", Product, id, "item.created", AuditChain.Details(("source", "Online meeting (note-taker)"),
            ("platform", up.Platform), ("noteTaker", up.NoteTakerId), ("owner", owner.Id), ("attendees", item.Attendees.Count),
            ("sha256", asset.Sha256), ("sizeBytes", asset.SizeBytes), ("contentType", up.ContentType), ("platformSpeakerStretches", up.Speakers.Count),
            ("platformSpeakers", up.Speakers.Select(x => x.Participant).Distinct().Count()),
            ("personAudioParts", up.Voices is null ? null : voices.Count), ("personAudioPeople", up.Voices is null ? null : voices.Select(v => v.Participant).Distinct().Count()),
            ("personAudioNotStored", voicesFailed == 0 ? null : voicesFailed)));
        queue.Enqueue(id);
        return id;
    }

    public async Task RetryAsync(User actor, Guid id, string? spokenLanguages = null)
    {
        var item = await stores.RequireItemAsync(id);
        RequireOwnerOrAdmin(actor, item);
        item.Retry();
        if (!string.IsNullOrWhiteSpace(spokenLanguages)) item.SetSpokenLanguages(spokenLanguages);
        await stores.Items.UpsertAsync(id, item);
        await Audit(actor, CapacityOf(actor, item), id, "processing.retry_requested");
        queue.Enqueue(id);
    }

    /// <summary>A dictation needs a name (a client reference alone is not enough) and to say whether it is a letter, Word document or email.</summary>
    private static void CheckDictation(string? name, string? documentType)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new DomainException("Give the dictation a name before starting.");
        if (documentType is null || !Item.DocumentTypes.Contains(documentType.Trim().ToLowerInvariant()))
            throw new DomainException("Choose whether this is a letter, a Word document or an email.");
    }

    /// <summary>When the person says how many people spoke, that count goes to the speech service and its own speaker labels are used.</summary>
    private static void ApplySpeakerCount(Item item, int? count)
    {
        if (count is null) return;
        item.SetNumSpeakers(count);
        item.SetSpeakerMethod("azure");
    }

    /// <summary>Runs the conversion again on the same audio, optionally telling it how many people spoke. Only while the transcript has no human edits.</summary>
    public async Task RerunAsync(User actor, Guid id, int? numSpeakers, string? spokenLanguages = null, bool discardEdits = false, string? method = null, string? audio = null,
        string? dictationService = null, string? speechModel = null)
    {
        var item = await stores.RequireItemAsync(id);
        RequireOwnerOrAdmin(actor, item);
        if (await RecordingRemovedAsync(item) is { } removed) throw new DomainException(removed + " So it cannot be converted again.");
        var transcript = await stores.Transcripts.GetAsync(id);
        var edits = transcript is null ? 0 : transcript.PersonVersions;
        if (edits > 0 && !discardEdits)
            throw new DomainException("This transcript has been edited, and running the conversion again would replace those edits.");
        item.Reprocess();
        item.SetNumSpeakers(numSpeakers);
        item.SetSpeakerMethod(method);
        item.SetSpeechAudio(audio);
        if (item.IsDictation) item.SetDictationService(dictationService);
        else item.SetSpeechModel(speechModel);
        if (!string.IsNullOrWhiteSpace(spokenLanguages)) item.SetSpokenLanguages(spokenLanguages);
        await stores.Items.UpsertAsync(id, item);
        await Audit(actor, CapacityOf(actor, item), id, "processing.rerun_requested", ("numSpeakers", numSpeakers), ("method", item.SpeakerMethod), ("audio", item.SpeechAudio ?? "prepared"),
            ("speechService", item.IsDictation ? item.DictationService ?? "word for word" : null),
            ("speechModel", item.IsDictation ? null : item.SpeechModel ?? "standard"), ("replacedEdits", edits));
        queue.Enqueue(id);
    }

    // ---------- workflow ----------

    public async Task UpdateDetailsAsync(User actor, Guid id, DetailsUpdate d)
    {
        var item = await stores.RequireItemAsync(id);
        PermissionEvaluator.Require(actor, item, Capability.Write);
        RequireOwnerOrAdmin(actor, item);
        item.UpdateDetails(d.Name, d.ClientReference, d.Description, d.Priority, d.DueDate, d.ClearDueDate);
        await stores.Items.UpsertAsync(id, item);
        await Audit(actor, CapacityOf(actor, item), id, "item.details_updated", ("name", item.Name),
            ("clientReference", item.ClientReference), ("description", item.Description), ("priority", item.Priority),
            ("dueDate", item.DueDate?.ToString("yyyy-MM-dd")));
    }

    /// <summary>
    /// Who may set the due date: whoever may assign the recording (its owner, administrators, department admins), while it
    /// is not approved, deleted, an unfinished dictation or an older version.
    /// </summary>
    private static bool CanSetDueDate(User actor, Item item, bool superseded) =>
        !superseded && item.Status is not (ItemStatus.Completed or ItemStatus.Purged or ItemStatus.Draft)
        && PermissionEvaluator.Evaluate(actor, item, Capability.Reassign).Allowed;

    private DateOnly Today => DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);

    private void CheckDueDate(DateOnly? due)
    {
        if (due is { } d && d < Today.AddDays(-1)) throw new DomainException("The due date cannot be in the past.");
        if (due is { } far && far > Today.AddYears(5)) throw new DomainException("Choose a due date within the next five years.");
    }

    /// <summary>Sets or clears a recording's due date.</summary>
    public async Task SetDueDateAsync(User actor, Guid id, DateOnly? due)
    {
        var item = await stores.RequireItemAsync(id);
        PermissionEvaluator.Require(actor, item, Capability.Read);
        var superseded = (await stores.Items.ListAsync()).Any(x => x.SupersedesItemId == id);
        if (!CanSetDueDate(actor, item, superseded))
            throw new ForbiddenException(item.Status == ItemStatus.Completed ? "This recording is approved, so its due date can no longer change."
                : "You cannot change the due date of this recording.");
        CheckDueDate(due);
        if (item.DueDate == due) return;
        var previous = item.DueDate;
        item.SetDueDate(due);
        await stores.Items.UpsertAsync(id, item);
        await Audit(actor, CapacityOf(actor, item), id, "item.due_date_set", ("dueDate", due?.ToString("yyyy-MM-dd") ?? "none"),
            ("previous", previous?.ToString("yyyy-MM-dd")));
    }

    public async Task AssignAsync(User actor, Guid id, Guid? toUserId, string? reason, DateOnly? dueDate = null)
    {
        var item = await stores.RequireItemAsync(id);
        PermissionEvaluator.Require(actor, item, Capability.Reassign);
        if (dueDate is not null) CheckDueDate(dueDate);
        User? target = null;
        if (toUserId is { } t) target = await stores.RequireUserAsync(t);
        if (item.Individual && toUserId is not null && toUserId != item.OwnerId)
            throw new DomainException("A recording in a personal account cannot be given to someone else.");
        if (!item.Individual && target is { Individual: true })
            throw new DomainException("That person uses VerbaFlow with a personal account, so the organisation's recordings cannot be given to them.");
        if (!item.Individual && target is { Individual: false } && target.Org != item.Org)
            throw new DomainException("That person is in another organisation, so this recording cannot be given to them.");
        var previous = item.AssignedUserId;
        var isReassignment = previous is not null && previous != toUserId && previous != item.OwnerId;
        if (isReassignment && string.IsNullOrWhiteSpace(reason))
            throw new DomainException("Give a reason when re-assigning an item (for example sickness or leave).");
        item.Assign(toUserId);
        // A due date chosen with the assignment goes with it (taking it back leaves the date as it was).
        if (dueDate is not null && toUserId is not null) item.SetDueDate(dueDate);
        await stores.Items.UpsertAsync(id, item);
        await Audit(actor, CapacityOf(actor, item), id, "item.assigned", ("from", previous), ("to", toUserId),
            ("toName", target?.Name), ("selfAssigned", item.IsSelfAssigned), ("reason", reason),
            ("dueDate", dueDate is not null && toUserId is not null ? dueDate.Value.ToString("yyyy-MM-dd") : null));
    }

    public async Task AcceptAsync(User actor, Guid id)
    {
        var item = await stores.RequireItemAsync(id);
        item.OpenByAssignee(actor.Id);
        await stores.Items.UpsertAsync(id, item);
        await Audit(actor, "assignee", id, "item.opened_by_assignee");
    }

    public async Task ReturnAsync(User actor, Guid id)
    {
        var item = await stores.RequireItemAsync(id);
        item.ReturnToOwner(actor.Id);
        await stores.Items.UpsertAsync(id, item);
        await Audit(actor, "assignee", id, "item.returned_to_owner", ("returnedTo", item.Status));
    }

    public async Task ApproveAsync(User actor, Guid id)
    {
        var item = await stores.RequireItemAsync(id);
        PermissionEvaluator.Require(actor, item, Capability.Approve);
        var selfReview = item.IsSelfAssigned || item.AssignedUserId is null && item.OwnerId == actor.Id;
        // A department admin is someone other than the author, so they may approve a self-assigned item as an administrator can.
        item.Approve(actor.Id, PermissionEvaluator.AdminOf(actor, item) || PermissionEvaluator.Leads(actor, item), policy.BlockSelfApproval, clock.GetUtcNow());
        var asset = await stores.Media.FindCurrentAsync(item.MediaSourceItemId);
        var transcript = await stores.Transcripts.GetAsync(id);
        await stores.Items.UpsertAsync(id, item);
        await Audit(actor, CapacityOf(actor, item), id, "item.approved", ("selfReview", selfReview),
            ("audioSha256", asset?.Sha256), ("transcriptVersion", transcript?.Current.No));
    }

    // ---------- reopen ----------

    public async Task<Guid> RequestReopenAsync(User actor, Guid itemId, string reason)
    {
        var item = await stores.RequireItemAsync(itemId);
        RequireOwnerOrAdmin(actor, item);
        if (item.Status != ItemStatus.Completed) throw new DomainException("Only completed items can be reopened.");
        if ((await stores.Items.ListAsync()).Any(i => i.SupersedesItemId == itemId))
            throw new DomainException("This version has already been reopened. Open the newer version instead.");
        if ((await stores.Reopen.ListAsync()).Any(r => r.ItemId == itemId && r.IsOpen))
            throw new DomainException("A reopen request is already waiting for approval.");
        if (item.Individual)
        {
            // A personal account has no administrators: its owner reopens their own recording, and History says so.
            if (string.IsNullOrWhiteSpace(reason)) throw new DomainException("A reason is required to reopen a recording.");
            var next = await CreateReopenedVersionAsync(actor, item);
            await Audit(actor, CapacityOf(actor, next), next.Id, "item.reopened", ("reason", reason.Trim()), ("requestedBy", actor.Id),
                ("approvedBy", "the owner (personal account)"), ("supersedes", item.Id), ("versionNo", next.VersionNo));
            await Audit(actor, "system", item.Id, "item.reopened_version_created", ("newItemId", next.Id), ("versionNo", next.VersionNo));
            return next.Id;
        }
        var req = ReopenRequest.Create(Guid.NewGuid(), itemId, actor.Id, reason, clock.GetUtcNow());
        await stores.Reopen.UpsertAsync(req.Id, req);
        await Audit(actor, CapacityOf(actor, item), null, "reopen.requested", ("requestId", req.Id), ("originalItemId", itemId), ("reason", req.Reason));
        return req.Id;
    }

    /// <summary>Records one admin's approval. The second distinct approval creates the new linked version.</summary>
    public async Task<Guid?> ApproveReopenAsync(User admin, Guid requestId)
    {
        var req = await stores.Reopen.GetAsync(requestId) ?? throw new NotFoundException("That request does not exist.");
        await RequireSameOrganisationAsync(admin, req.ItemId);
        req.Approve(admin);
        await Audit(admin, "admin", null, "reopen.approved", ("requestId", requestId), ("originalItemId", req.ItemId));
        if (!req.IsApproved) { await stores.Reopen.UpsertAsync(requestId, req); return null; }

        var original = await stores.RequireItemAsync(req.ItemId);
        if (original.Individual) throw new ForbiddenException("This recording is in a personal account.");
        var next = await CreateReopenedVersionAsync(admin, original);
        req.NewItemId = next.Id;
        await stores.Reopen.UpsertAsync(requestId, req);

        var approvers = string.Join(",", req.Approvals);
        await Audit(admin, "admin", next.Id, "item.reopened", ("requestId", requestId), ("reason", req.Reason),
            ("requestedBy", req.RequestedBy), ("approvedBy", approvers), ("supersedes", original.Id), ("versionNo", next.VersionNo));
        await Audit(admin, "system", original.Id, "item.reopened_version_created", ("newItemId", next.Id), ("versionNo", next.VersionNo));
        return next.Id;
    }

    /// <summary>The next version of an approved recording, with its transcript and summary carried over.</summary>
    private async Task<Item> CreateReopenedVersionAsync(User actor, Item original)
    {
        var now = clock.GetUtcNow();
        var next = original.CreateReopenedVersion(Guid.NewGuid(), now);
        var transcript = await stores.Transcripts.GetAsync(original.Id);
        if (transcript is not null) await stores.Transcripts.UpsertAsync(next.Id, transcript.ForkFor(next.Id, actor.Id, now));
        var outputs = await stores.Outputs.GetAsync(original.Id);
        if (outputs is not null) await stores.Outputs.UpsertAsync(next.Id, outputs with { ItemId = next.Id });
        await stores.Items.UpsertAsync(next.Id, next);
        return next;
    }

    public async Task RejectReopenAsync(User admin, Guid requestId, string reason)
    {
        var req = await stores.Reopen.GetAsync(requestId) ?? throw new NotFoundException("That request does not exist.");
        await RequireSameOrganisationAsync(admin, req.ItemId);
        req.Reject(admin, reason);
        await stores.Reopen.UpsertAsync(requestId, req);
        await Audit(admin, "admin", null, "reopen.rejected", ("requestId", requestId), ("originalItemId", req.ItemId), ("reason", reason));
    }

    public async Task<IReadOnlyList<ReopenView>> ListReopenRequestsAsync(User actor)
    {
        if (!actor.IsAdmin) throw new ForbiddenException("Only administrators can see reopen requests.");
        var users = (await stores.Users.ListAsync()).ToDictionary(u => u.Id);
        var items = (await stores.Items.ListAsync()).ToDictionary(i => i.Id);
        return (await stores.Reopen.ListAsync()).Where(r => items.GetValueOrDefault(r.ItemId) is { } i && actor.SameOrganisation(i)).OrderByDescending(r => r.CreatedAt).Select(r => new ReopenView(
            r.Id, r.ItemId, items.GetValueOrDefault(r.ItemId)?.Name ?? "?", r.Reason,
            users.GetValueOrDefault(r.RequestedBy)?.Name ?? "?", r.Approvals.Count,
            r.Approvals.Select(a => users.GetValueOrDefault(a)?.Name ?? "?").ToList(), r.IsOpen,
            r.RejectedBy is not null ? $"Rejected: {r.RejectionReason}" : r.NewItemId is not null ? "Reopened" : null, r.NewItemId)).ToList();
    }

    // ---------- delete ----------

    /// <summary>
    /// Deletes a recording that has never been approved: the author, importer or an administrator can do it at once.
    /// Its audio, transcript and summary are removed; the item stays as a tombstone in the Deleted view and its history is kept.
    /// </summary>
    public async Task DeleteAsync(User actor, Guid id, string reason)
    {
        var item = await stores.RequireItemAsync(id);
        RequireOwnerOrAdmin(actor, item);
        if (string.IsNullOrWhiteSpace(reason)) throw new DomainException("A reason is required to delete a recording.");
        var chain = await RequireDeletableAsync(item);
        // A personal account has no administrators to agree: its owner deletes their own recording, approved before or not.
        if (!item.Individual && chain.Any(i => i.ApprovedAt is not null))
            throw new DomainException("This recording was approved before, so two administrators must agree to delete it. Use Ask to delete instead.");
        await PurgeChainAsync(actor, chain, reason.Trim(), null, [actor.Id]);
    }

    /// <summary>Asks to delete a recording that was approved before and has since been reopened. Two different administrators must agree.</summary>
    public async Task<Guid> RequestDeleteAsync(User actor, Guid id, string reason)
    {
        var item = await stores.RequireItemAsync(id);
        RequireOwnerOrAdmin(actor, item);
        if (item.Individual) throw new DomainException("A recording in a personal account can be deleted straight away. Use Delete instead.");
        var chain = await RequireDeletableAsync(item);
        if (chain.All(i => i.ApprovedAt is null))
            throw new DomainException("This recording has never been approved, so it can be deleted straight away.");
        var ids = chain.Select(i => i.Id).ToHashSet();
        if ((await stores.Deletes.ListAsync()).Any(r => ids.Contains(r.ItemId) && r.IsOpen))
            throw new DomainException("A request to delete this recording is already waiting for approval.");
        var req = DeleteRequest.Create(Guid.NewGuid(), id, actor, reason, clock.GetUtcNow());
        await stores.Deletes.UpsertAsync(req.Id, req);
        await Audit(actor, CapacityOf(actor, item), id, "delete.requested", ("requestId", req.Id), ("reason", req.Reason),
            ("approvals", req.Approvals.Count));
        return req.Id;
    }

    /// <summary>Records an administrator's agreement. The second different administrator's agreement deletes the recording.</summary>
    public async Task<bool> ApproveDeleteAsync(User admin, Guid requestId)
    {
        var req = await stores.Deletes.GetAsync(requestId) ?? throw new NotFoundException("That request does not exist.");
        if ((await stores.Items.GetAsync(req.ItemId))?.Individual == true) throw new ForbiddenException("This recording is in a personal account.");
        await RequireSameOrganisationAsync(admin, req.ItemId);
        req.Approve(admin);
        if (req.IsApproved)
        {
            var item = await stores.RequireItemAsync(req.ItemId);
            var chain = await RequireDeletableAsync(item); // still the newest version, not approved again, not processing
            await stores.Deletes.UpsertAsync(requestId, req);
            await Audit(admin, "admin", req.ItemId, "delete.approved", ("requestId", requestId));
            await PurgeChainAsync(admin, chain, req.Reason, requestId, req.Approvals);
            req.DeletedAt = clock.GetUtcNow();
            await stores.Deletes.UpsertAsync(requestId, req);
            return true;
        }
        await stores.Deletes.UpsertAsync(requestId, req);
        await Audit(admin, "admin", req.ItemId, "delete.approved", ("requestId", requestId));
        return false;
    }

    public async Task RejectDeleteAsync(User admin, Guid requestId, string reason)
    {
        var req = await stores.Deletes.GetAsync(requestId) ?? throw new NotFoundException("That request does not exist.");
        await RequireSameOrganisationAsync(admin, req.ItemId);
        req.Reject(admin, reason);
        await stores.Deletes.UpsertAsync(requestId, req);
        await Audit(admin, "admin", req.ItemId, "delete.rejected", ("requestId", requestId), ("reason", req.RejectionReason));
    }

    public async Task<IReadOnlyList<DeleteRequestView>> ListDeleteRequestsAsync(User actor)
    {
        if (!actor.IsAdmin) throw new ForbiddenException("Only administrators can see delete requests.");
        var users = (await stores.Users.ListAsync()).ToDictionary(u => u.Id);
        var items = (await stores.Items.ListAsync()).ToDictionary(i => i.Id);
        return (await stores.Deletes.ListAsync()).Where(r => items.GetValueOrDefault(r.ItemId) is { } i && actor.SameOrganisation(i)).OrderByDescending(r => r.CreatedAt).Select(r => new DeleteRequestView(
            r.Id, r.ItemId, items.GetValueOrDefault(r.ItemId)?.Name ?? "?", r.Reason,
            users.GetValueOrDefault(r.RequestedBy)?.Name ?? "?", r.Approvals.Count,
            r.Approvals.Select(a => users.GetValueOrDefault(a)?.Name ?? "?").ToList(), r.IsOpen,
            r.RejectedBy is not null ? $"Rejected: {r.RejectionReason}" : r.DeletedAt is not null ? "Deleted" : null)).ToList();
    }

    /// <summary>The checks every deletion makes. Returns every version of the recording, oldest first.</summary>
    private async Task<List<Item>> RequireDeletableAsync(Item item)
    {
        var all = await stores.Items.ListAsync();
        if (item.Status == ItemStatus.Purged) throw new DomainException("This recording has already been deleted.");
        if (all.Any(i => i.SupersedesItemId == item.Id)) throw new DomainException("A newer version of this recording exists. Delete it from the newest version.");
        if (item.Status == ItemStatus.Completed)
            throw new DomainException("This recording is approved and locked. Ask for it to be reopened first, then delete the reopened version.");
        if (item.Processing == ProcessingState.Running) throw new DomainException("The item is still being processed. Wait for it to finish, then delete it.");
        return all.Where(i => i.ChainId == item.ChainId).OrderBy(i => i.VersionNo).ToList();
    }

    /// <summary>Deletes the audio, transcripts and summaries of every version and marks each version deleted. The history is kept.</summary>
    /// <param name="actor">Null when the retention rules delete it (recorded in History as the system).</param>
    private async Task PurgeChainAsync(User? actor, List<Item> chain, string reason, Guid? requestId, IReadOnlyList<Guid> agreedBy)
    {
        var now = clock.GetUtcNow();
        var users = (await stores.Users.ListAsync()).ToDictionary(u => u.Id, u => u.Name);
        int removedFiles = 0, stuckFiles = 0;
        foreach (var source in chain.Select(i => i.MediaSourceItemId).Distinct())
        {
            var (removed, failed) = await stores.Media.DeleteContentAsync(source);
            removedFiles += removed;
            stuckFiles += failed;
        }
        var attachments = await AttachmentService.DeleteForChainAsync(stores, chain[0].ChainId);
        var notesRemoved = await NoteService.DeleteForChainAsync(stores, chain[0].ChainId);
        var commentsRemoved = await CommentService.DeleteForChainAsync(stores, chain[0].ChainId);
        var translationsRemoved = await TranslationService.DeleteForItemsAsync(stores, chain.Select(i => i.Id).ToList());
        await ReadingSupportService.DeleteForItemsAsync(stores, chain.Select(i => i.Id).ToList());
        foreach (var i in chain)
        {
            i.Purge(actor?.Id ?? RetentionActor, reason, now);
            await stores.Items.UpsertAsync(i.Id, i);
            await stores.Transcripts.DeleteAsync(i.Id);
            await stores.Outputs.DeleteAsync(i.Id);
            await stores.LiveText.DeleteAsync(i.Id);
            await stores.MeetingSpeakers.DeleteAsync(i.MediaSourceItemId);
            await stores.MeetingVoices.DeleteAsync(i.MediaSourceItemId);
            await stores.Audit.AppendAsync(actor?.Id, actor is null ? "system" : CapacityOf(actor, i), Product, i.Id, "item.deleted", AuditChain.Details(
                ("reason", reason), ("requestId", requestId),
                ("agreedBy", string.Join(", ", agreedBy.Select(a => users.GetValueOrDefault(a, "?")))), ("versions", chain.Count),
                ("audioFilesRemoved", removedFiles), ("audioFilesNotRemoved", stuckFiles == 0 ? null : stuckFiles),
                ("attachedFilesRemoved", attachments == 0 ? null : attachments), ("notesRemoved", notesRemoved == 0 ? null : notesRemoved),
                ("commentsRemoved", commentsRemoved == 0 ? null : commentsRemoved),
                ("translationsRemoved", translationsRemoved == 0 ? null : translationsRemoved),
                ("by", actor is null ? "retention rules" : null)));
        }
    }

    /// <summary>
    /// Deletes every recording a personal account owns, when VerbaFlow support removes the account (see AccountService). Returns
    /// how many recordings were deleted; one still being converted is refused so nothing is half removed.
    /// </summary>
    public async Task<int> DeleteAllOwnedByAsync(User support, Guid ownerId, string reason)
    {
        var chains = (await stores.Items.ListAsync()).Where(i => i.OwnerId == ownerId && i.Individual).GroupBy(i => i.ChainId)
            .Select(g => g.OrderBy(i => i.VersionNo).ToList()).Where(c => c.Any(i => i.Status != ItemStatus.Purged)).ToList();
        if (chains.Any(c => c.Any(i => i.Processing == ProcessingState.Running)))
            throw new DomainException("One of this account's recordings is being converted to text. Try again in a few minutes.");
        foreach (var chain in chains) await PurgeChainAsync(support, chain, reason, null, []);
        return chains.Count;
    }

    /// <summary>Who deleted an item that the retention rules deleted.</summary>
    public static readonly Guid RetentionActor = Guid.Empty;

    /// <summary>
    /// The retention rules delete every version of a recording, approved or not. The rules themselves were agreed by two
    /// administrators (see RetentionService), which stands in for the two-administrator delete of an approved recording.
    /// </summary>
    public async Task<bool> DeleteByRetentionAsync(Guid chainId, string reason, IReadOnlyList<Guid> agreedBy)
    {
        var chain = (await stores.Items.ListAsync()).Where(i => i.ChainId == chainId).OrderBy(i => i.VersionNo).ToList();
        if (chain.Count == 0 || chain.Any(i => i.Status == ItemStatus.Purged || i.Processing == ProcessingState.Running)) return false;
        await PurgeChainAsync(null, chain, reason, null, agreedBy);
        return true;
    }

    /// <summary>A plain sentence when the retention rules removed this item's recording (its text is kept); null otherwise.</summary>
    public async Task<string?> RecordingRemovedAsync(Item item) =>
        await stores.RecordingRemovals.GetAsync(item.MediaSourceItemId) is { } r
            ? $"The recording was removed on {r.At:d MMM yyyy} under the organisation's retention rules. The text is kept."
            : null;

    // ---------- transcript ----------

    public async Task<TranscriptView> GetTranscriptAsync(User actor, Guid id, int? versionNo = null)
    {
        var item = await stores.RequireItemAsync(id);
        PermissionEvaluator.Require(actor, item, Capability.Read);
        var t = await stores.Transcripts.GetAsync(id) ?? throw new NotFoundException("The transcript is not ready yet.");
        var users = (await stores.Users.ListAsync()).ToDictionary(u => u.Id, u => u.Name);
        var v = versionNo is null ? t.Current : t.Version(versionNo.Value);
        // The machine output (version 1) is the baseline for tracked changes, passage by passage; a box split in parts
        // carries its share of the original (Transcript.Baselines).
        var current = t.Render(v.No);
        var baselines = t.Baselines(v.No);
        string? OriginalOf(int i) => baselines[i] is { } b && b != current[i].Segment.Text ? b : null;
        // Saved text put in by "insert" is marked on the page. Older passages did not keep the inserted words, so the saved
        // text's wording now is looked for instead.
        var saved = current.Any(r => r.Segment.Inserted is not null && r.Segment.InsertedParts is null)
            ? await SavedTextService.InAsync(stores, item.Space) : null;
        IReadOnlyList<SavedTextMark>? MarksOf(Segment s) => SavedTextMarks.Find(s, saved) is { Count: > 0 } m ? m : null;
        return new TranscriptView(v.No,
            t.Versions.Select(x => new VersionView(x.No, x.Kind.ToString(), x.Capacity,
                x.CreatedBy is { } u ? users.GetValueOrDefault(u) : null, x.CreatedAt, x.Note)).ToList(),
            current.Select((r, i) => new SegmentView(r.Segment.Id, r.SpeakerName, r.Segment.SpeakerId, r.Segment.Language,
                r.Segment.StartMs, r.Segment.EndMs, r.Segment.Text, r.Segment.LowConfidence,
                r.Segment.Words?.Select(w => new WordView(w.Text, w.StartMs, w.EndMs)).ToList(), OriginalOf(i), r.Segment.NewParagraph, r.Segment.List, MarksOf(r.Segment))).ToList(),
            t.Speakers.Select(s => new SpeakerView(s.Id, s.Label, v.SpeakerNames.GetValueOrDefault(s.Id, s.Label))).ToList(), t.Engine,
            versionNo is null && t.UndoStep() is { } step ? step.Change.Note ?? step.Change.Kind.ToString() : null,
            versionNo is null && t.RedoStep() is { } redo ? redo.Note ?? redo.Kind.ToString() : null);
    }

    public async Task EditSegmentAsync(User actor, Guid id, Guid segmentId, string text)
    {
        var item = await stores.RequireItemAsync(id);
        PermissionEvaluator.Require(actor, item, Capability.Write);
        var t = await stores.Transcripts.GetAsync(id) ?? throw new NotFoundException("The transcript is not ready yet.");
        var v = t.EditSegment(segmentId, text, actor.Id, CapacityOf(actor, item), clock.GetUtcNow());
        await stores.Transcripts.UpsertAsync(id, t);
        await Audit(actor, v.Capacity, id, "transcript.edited", ("version", v.No), ("segmentId", segmentId));
    }

    public async Task JoinParagraphAsync(User actor, Guid id, Guid segmentId)
    {
        var item = await stores.RequireItemAsync(id);
        PermissionEvaluator.Require(actor, item, Capability.Write);
        var t = await stores.Transcripts.GetAsync(id) ?? throw new NotFoundException("The transcript is not ready yet.");
        var v = t.JoinWithPrevious(segmentId, actor.Id, CapacityOf(actor, item), clock.GetUtcNow());
        await stores.Transcripts.UpsertAsync(id, t);
        await Audit(actor, v.Capacity, id, "transcript.paragraphs_joined", ("version", v.No), ("segmentId", segmentId));
    }

    /// <summary>A meeting box's words move up into the box above (a few words given to the wrong person, say).</summary>
    public async Task MergeSegmentAsync(User actor, Guid id, Guid segmentId)
    {
        var item = await stores.RequireItemAsync(id);
        PermissionEvaluator.Require(actor, item, Capability.Write);
        var t = await stores.Transcripts.GetAsync(id) ?? throw new NotFoundException("The transcript is not ready yet.");
        var v = t.MergeWithPrevious(segmentId, actor.Id, CapacityOf(actor, item), clock.GetUtcNow());
        await stores.Transcripts.UpsertAsync(id, t);
        await Audit(actor, v.Capacity, id, "transcript.boxes_joined", ("version", v.No), ("segmentId", segmentId));
    }

    /// <summary>Some words of a meeting box were said by someone else: they become a box of their own with that speaker.</summary>
    public async Task<int> GiveToSpeakerAsync(User actor, Guid id, Guid segmentId, int fromWord, int toWord, Guid? speakerId, string? newSpeaker)
    {
        var item = await stores.RequireItemAsync(id);
        PermissionEvaluator.Require(actor, item, Capability.Write);
        if (item.IsDictation) throw new DomainException("A dictation has one speaker.");
        var t = await stores.Transcripts.GetAsync(id) ?? throw new NotFoundException("The transcript is not ready yet.");
        var r = t.GiveToSpeaker(segmentId, fromWord, toWord, speakerId, newSpeaker, actor.Id, CapacityOf(actor, item), clock.GetUtcNow());
        await stores.Transcripts.UpsertAsync(id, t);
        await Audit(actor, r.Version.Capacity, id, "transcript.words_given_to_speaker", ("version", r.Version.No), ("segmentId", segmentId),
            ("words", toWord - fromWord), ("speakerId", r.SpeakerId), ("speaker", r.SpeakerName), ("boxes", r.Boxes));
        return r.Boxes;
    }

    /// <summary>The same correction made in every box at once ("Rhys" to "Reiss"). Returns how many boxes and places changed.</summary>
    public async Task<(int Passages, int Changes)> ReplaceEverywhereAsync(User actor, Guid id, string from, string to)
    {
        var item = await stores.RequireItemAsync(id);
        PermissionEvaluator.Require(actor, item, Capability.Write);
        var t = await stores.Transcripts.GetAsync(id) ?? throw new NotFoundException("The transcript is not ready yet.");
        var r = t.ReplaceEverywhere(from ?? "", to ?? "", actor.Id, CapacityOf(actor, item), clock.GetUtcNow());
        if (r is null) return (0, 0);
        await stores.Transcripts.UpsertAsync(id, t);
        var inOutputs = await ReplaceInOutputsAsync(id, from ?? "", (to ?? "").Trim());
        await Audit(actor, r.Value.Version.Capacity, id, "transcript.replaced_everywhere", ("version", r.Value.Version.No),
            ("from", string.Join(' ', (from ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))), ("to", (to ?? "").Trim()),
            ("passages", r.Value.Passages), ("changes", r.Value.Changes), ("changedInSummaryAndMinutes", inOutputs));
        return (r.Value.Passages, r.Value.Changes);
    }

    public async Task RenameSpeakerAsync(User actor, Guid id, Guid speakerId, string name)
    {
        var item = await stores.RequireItemAsync(id);
        PermissionEvaluator.Require(actor, item, Capability.Write);
        var t = await stores.Transcripts.GetAsync(id) ?? throw new NotFoundException("The transcript is not ready yet.");
        var before = t.Current.SpeakerNames.GetValueOrDefault(speakerId) ?? t.Speakers.FirstOrDefault(sp => sp.Id == speakerId)?.Label;
        var v = t.RenameSpeaker(speakerId, name, actor.Id, CapacityOf(actor, item), clock.GetUtcNow());
        await stores.Transcripts.UpsertAsync(id, t);
        // The summary, action points, minutes and tone were written with the old name: it changes there too.
        var inOutputs = before is null ? 0 : await ReplaceInOutputsAsync(id, before, name.Trim());
        await Audit(actor, v.Capacity, id, "transcript.speaker_renamed", ("version", v.No), ("speakerId", speakerId), ("name", name.Trim()),
            ("changedInSummaryAndMinutes", inOutputs));
    }

    /// <summary>
    /// Changes whole-word mentions of <paramref name="from"/> to <paramref name="to"/> in the summary, action points,
    /// minutes and tone (any capitals). Returns how many were changed.
    /// </summary>
    private async Task<int> ReplaceInOutputsAsync(Guid id, string from, string to)
    {
        var words = from.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0 || from.Trim() == to) return 0;
        var stored = await stores.Outputs.GetAsync(id);
        if (stored is null) return 0;
        var pattern = new System.Text.RegularExpressions.Regex(@"(?<![\w])" + string.Join(@"\s+", words.Select(System.Text.RegularExpressions.Regex.Escape)) + @"(?![\w])",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        var count = 0;
        string Swap(string text) => pattern.Replace(text ?? "", _ => { count++; return to; });
        var o = stored.Outputs;
        var changed = o with { Summary = Swap(o.Summary), ActionPoints = o.ActionPoints.Select(Swap).ToList(), Minutes = Swap(o.Minutes), ToneOfMeeting = Swap(o.ToneOfMeeting) };
        if (count > 0) await stores.Outputs.UpsertAsync(id, stored with { Outputs = changed });
        return count;
    }

    public async Task RestoreVersionAsync(User actor, Guid id, int versionNo)
    {
        var item = await stores.RequireItemAsync(id);
        PermissionEvaluator.Require(actor, item, Capability.Write);
        var t = await stores.Transcripts.GetAsync(id) ?? throw new NotFoundException("The transcript is not ready yet.");
        var v = t.Restore(versionNo, actor.Id, CapacityOf(actor, item), clock.GetUtcNow());
        await stores.Transcripts.UpsertAsync(id, t);
        await Audit(actor, v.Capacity, id, "transcript.restored", ("restoredFrom", versionNo), ("version", v.No));
    }

    /// <summary>
    /// Takes back the last change to the transcript. A speaker name is put back in the summary, action points, minutes
    /// and tone too, as renaming changed it there.
    /// </summary>
    public Task UndoAsync(User actor, Guid id) => StepAsync(actor, id, redo: false);

    /// <summary>Brings back what the last Undo took away (a speaker name in the summary and minutes too).</summary>
    public Task RedoAsync(User actor, Guid id) => StepAsync(actor, id, redo: true);

    private async Task StepAsync(User actor, Guid id, bool redo)
    {
        var item = await stores.RequireItemAsync(id);
        PermissionEvaluator.Require(actor, item, Capability.Write);
        if (item.Processing == ProcessingState.Running) throw new DomainException("Wait for transcription to finish first.");
        var t = await stores.Transcripts.GetAsync(id) ?? throw new NotFoundException("The transcript is not ready yet.");
        var before = t.Current.SpeakerNames;
        var v = redo ? t.Redo(actor.Id, CapacityOf(actor, item), clock.GetUtcNow()) : t.Undo(actor.Id, CapacityOf(actor, item), clock.GetUtcNow());
        await stores.Transcripts.UpsertAsync(id, t);
        var inOutputs = 0;
        foreach (var s in t.Speakers)
        {
            var was = before.GetValueOrDefault(s.Id, s.Label);
            var now = v.SpeakerNames.GetValueOrDefault(s.Id, s.Label);
            if (was != now) inOutputs += await ReplaceInOutputsAsync(id, was, now);
        }
        await Audit(actor, v.Capacity, id, redo ? "transcript.redone" : "transcript.undone", ("version", v.No), (redo ? "forwardTo" : "backTo", v.UndoneTo),
            (redo ? "redid" : "undid", v.Note), ("changedInSummaryAndMinutes", inOutputs));
    }

    /// <summary>
    /// Writes the summary, minutes, actions and tone again from the transcript as it is now, with its speaker names.
    /// Use it after correcting the transcript or naming the speakers. Locked items cannot be changed.
    /// </summary>
    public async Task RegenerateOutputsAsync(User actor, Guid id, CancellationToken ct = default)
    {
        var item = await stores.RequireItemAsync(id);
        PermissionEvaluator.Require(actor, item, Capability.Write);
        if (item.Processing == ProcessingState.Running) throw new DomainException("Wait for transcription to finish first.");
        var t = await stores.Transcripts.GetAsync(id) ?? throw new NotFoundException("The transcript is not ready yet.");
        AiOutputs outputs;
        try { outputs = await ai.GenerateAsync(t.Render(), item.OutputLanguage, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var rep = await reporter.ReportAsync("summary", id, ex);
            await Audit(actor, CapacityOf(actor, item), id, "outputs.failed", ("kind", rep.Kind.ToString()), ("reference", rep.Reference));
            throw new DomainException(rep.UserMessage);
        }
        await stores.Outputs.UpsertAsync(id, new StoredOutputs(id, outputs));
        await Audit(actor, CapacityOf(actor, item), id, "outputs.regenerated", ("engine", outputs.Engine), ("transcriptVersion", t.Current.No));
    }

    public async Task<OutputsView?> GetOutputsAsync(User actor, Guid id)
    {
        var item = await stores.RequireItemAsync(id);
        PermissionEvaluator.Require(actor, item, Capability.Read);
        var o = await stores.Outputs.GetAsync(id);
        return o is null ? null : new OutputsView(o.Outputs.Engine, o.Outputs.Language, o.Outputs.Summary, o.Outputs.ActionPoints,
            o.Outputs.Minutes, o.Outputs.ToneOfMeeting);
    }

    // ---------- audio ----------

    /// <summary>Playback needs read access. Downloading the audio is a separate, tighter capability.</summary>
    public async Task<AudioHandle> OpenAudioAsync(User actor, Guid id, bool download)
    {
        var item = await stores.RequireItemAsync(id);
        PermissionEvaluator.Require(actor, item, download ? Capability.ExportAudio : Capability.Read);
        if (item.Status == ItemStatus.Purged) throw new NotFoundException("This recording has been deleted.");
        if (await RecordingRemovedAsync(item) is { } removed) throw new NotFoundException(removed);
        var asset = await PlayableAsync(item) ?? throw new NotFoundException("The recording is missing.");
        await Audit(actor, CapacityOf(actor, item), id, download ? "audio.downloaded" : "audio.played", ("sha256", asset.Sha256));
        return new AudioHandle(stores.Media.OpenRead(asset), asset.ContentType, asset.FileName);
    }

    /// <summary>
    /// Playing through a link (a meeting video is too big to load whole): the right to read is checked and the playing
    /// recorded once here; the link then streams the file (see OpenLinkedAsync).
    /// </summary>
    public async Task StartPlaybackAsync(User actor, Guid id)
    {
        var item = await stores.RequireItemAsync(id);
        PermissionEvaluator.Require(actor, item, Capability.Read);
        if (item.Status == ItemStatus.Purged) throw new NotFoundException("This recording has been deleted.");
        if (await RecordingRemovedAsync(item) is { } removed) throw new NotFoundException(removed);
        var asset = await PlayableAsync(item) ?? throw new NotFoundException("The recording is missing.");
        await Audit(actor, CapacityOf(actor, item), id, "audio.played", ("sha256", asset.Sha256), ("by", "link"));
    }

    /// <summary>The recording for a playback link already checked by StartPlaybackAsync. Refused once the item is deleted.</summary>
    public async Task<AudioHandle> OpenLinkedAsync(Guid id)
    {
        var item = await stores.RequireItemAsync(id);
        if (item.Status == ItemStatus.Purged) throw new NotFoundException("This recording has been deleted.");
        if (await RecordingRemovedAsync(item) is { } removed) throw new NotFoundException(removed);
        var asset = await PlayableAsync(item) ?? throw new NotFoundException("The recording is missing.");
        return new AudioHandle(stores.Media.OpenRead(asset), asset.ContentType, asset.FileName);
    }

    /// <summary>The recording, or for an unfinished dictation its newest save.</summary>
    private async Task<MediaAsset?> PlayableAsync(Item item) =>
        await stores.Media.FindCurrentAsync(item.MediaSourceItemId)
        ?? (item.Status == ItemStatus.Draft ? await stores.Media.FindLatestDraftAsync(item.Id) : null);

    // ---------- dashboard ----------

    public async Task<IReadOnlyList<ItemRow>> ListAsync(User actor, ListQuery q)
    {
        var all = await stores.Items.ListAsync();
        var users = (await stores.Users.ListAsync()).ToDictionary(u => u.Id);
        var superseded = all.Where(i => i.SupersedesItemId is not null).Select(i => i.SupersedesItemId!.Value).ToHashSet();
        var files = await AttachedCountsAsync();
        var notes = await NoteService.OpenCountsAsync(stores);
        var comments = await CommentService.OpenCountsAsync(stores);
        var rows = new List<ItemRow>();
        foreach (var i in all.Where(i => PermissionEvaluator.CanSee(actor, i)))
        {
            if (q.Mode is { } m && i.Mode != m) continue;
            if (q.Statuses is not null && !q.Statuses.Contains(i.Status)) continue;
            if (q.SelfAssigned is { } sa && i.IsSelfAssigned != sa) continue;
            if (!string.IsNullOrWhiteSpace(q.Search) &&
                !$"{i.Name} {i.ClientReference} {i.Description}".Contains(q.Search, StringComparison.OrdinalIgnoreCase)) continue;
            rows.Add(ToRow(actor, i, users, superseded.Contains(i.Id), files, notes, comments));
        }
        return rows.OrderByDescending(r => r.CreatedOn).ToList();
    }

    public async Task<ItemDetail> GetItemAsync(User actor, Guid id)
    {
        var item = await stores.RequireItemAsync(id);
        PermissionEvaluator.Require(actor, item, Capability.Read);
        var all = await stores.Items.ListAsync();
        var users = (await stores.Users.ListAsync()).ToDictionary(u => u.Id);
        var superseded = all.Any(i => i.SupersedesItemId == id);
        var asset = await PlayableAsync(item);
        var chain = all.Where(i => i.ChainId == item.ChainId).OrderBy(i => i.VersionNo).ToList();
        var role = PermissionEvaluator.RoleOn(actor, item);
        var ownerRole = item.Source == SourceKind.Imported ? "Importer" : "Author";
        var removed = await RecordingRemovedAsync(item);
        var row = ToRow(actor, item, users, superseded, await AttachedCountsAsync(), await NoteService.OpenCountsAsync(stores), await CommentService.OpenCountsAsync(stores));
        if (removed is not null) row = row with { Actions = row.Actions.Where(a => a is not ("rerun" or "change-recording" or "retry")).ToList() };
        return new ItemDetail(row, users.GetValueOrDefault(item.OwnerId)?.Name ?? "?", ownerRole,
            item.Processing == ProcessingState.Running ? "Processing" : null, item.FailureReason, item.OriginalFileName,
            item.ExternalSourceNote, asset?.Sha256,
            item.Markers.Select(m => new MarkerView(m.Type.ToString(), m.OffsetMs, m.Note, users.GetValueOrDefault(m.ActorId)?.Name ?? "?", m.At)).ToList(),
            PermissionEvaluator.Evaluate(actor, item, Capability.Write).Allowed,
            PermissionEvaluator.Evaluate(actor, item, Capability.Write).Allowed && (role == ItemRole.Owner || PermissionEvaluator.AdminOf(actor, item)),
            PermissionEvaluator.Evaluate(actor, item, Capability.ExportAudio).Allowed,
            PermissionEvaluator.AdminOf(actor, item) && role == ItemRole.None ? "Admin" : role == ItemRole.DepartmentAdmin ? "Department admin" : role.ToString(), item.OutputLanguage, item.ApprovedAt,
            item.ApprovedBy is { } a ? users.GetValueOrDefault(a)?.Name : null, item.ChainId,
            chain.Select(c => new ChainEntry(c.Id, c.VersionNo, StatusLabels.For(c.Mode, c.Status), !all.Any(x => x.SupersedesItemId == c.Id))).ToList(),
            item.Source switch { SourceKind.Imported => "Imported (external source)", SourceKind.OnlineMeeting => item.ExternalSourceNote ?? "Online meeting", _ => "Recorded in app" }, item.SpokenLanguages,
            item.DeletedAt, item.DeletedBy is { } db ? (db == RetentionActor ? "the retention rules" : users.GetValueOrDefault(db)?.Name) : null, item.DeleteReason,
            item.Status != ItemStatus.Purged && PermissionEvaluator.Evaluate(actor, item, Capability.Export).Allowed,
            item.Mode.ToString(), item.DocumentType, item.ClientReference, asset?.ContentType.StartsWith("video/") == true,
            item.Attendees.Select(a => users.GetValueOrDefault(a)?.Name ?? "?").ToList(), removed,
            item.IntroducedPeople.Count == 0 ? null : item.IntroducedPeople,
            CanSetDueDate(actor, item, superseded));
    }

    public async Task<IReadOnlyList<AuditEvent>> GetAuditAsync(User actor, Guid itemId)
    {
        var item = await stores.RequireItemAsync(itemId);
        PermissionEvaluator.Require(actor, item, Capability.Read);
        return await stores.Audit.ListAsync(itemId);
    }

    /// <summary>Requests about another organisation's recordings are answered as if they did not exist.</summary>
    private async Task RequireSameOrganisationAsync(User admin, Guid itemId)
    {
        var item = await stores.Items.GetAsync(itemId);
        if (item is null || !item.Individual && !admin.SameOrganisation(item)) throw new NotFoundException("That request does not exist.");
    }

    public async Task<AuditVerification> VerifyAuditAsync(User actor)
    {
        if (!actor.IsAdmin) throw new ForbiddenException("Only administrators can verify the audit trail.");
        return await stores.Audit.VerifyAsync();
    }

    /// <summary>
    /// The people the actor can pick (to assign to, for example). Someone with a personal account sees only themselves; the
    /// organisation's members never see people with personal accounts.
    /// </summary>
    public async Task<IReadOnlyList<UserView>> ListUsersAsync(User actor)
    {
        var departments = (await stores.Departments.ListAsync()).Where(d => d.InOrganisationOf(actor)).OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        return (await stores.Users.ListAsync()).Where(u => actor.Individual ? u.Id == actor.Id : actor.SameOrganisation(u)).Select(u => new UserView(u.Id, u.Name, u.Email, u.IsAdmin, u.IsSupport,
            u.IsSupport ? [] : departments.Where(d => d.Has(u)).Select(d => d.Name).ToList())).ToList();
    }

    // ---------- helpers ----------

    /// <summary>How many files are attached to each recording (by chain), for the paperclip in the lists.</summary>
    private async Task<Dictionary<Guid, int>> AttachedCountsAsync() =>
        (await stores.Attachments.ListAsync()).GroupBy(a => a.ChainId).ToDictionary(g => g.Key, g => g.Count());

    private ItemRow ToRow(User actor, Item i, Dictionary<Guid, User> users, bool superseded, Dictionary<Guid, int> files, Dictionary<Guid, int> notes, Dictionary<Guid, int> comments)
    {
        var tags = new List<string>();
        if (i.IsSelfAssigned && i.Status == i.Home) tags.Add("Self-assigned");
        if (i.Source == SourceKind.Imported) tags.Add("Imported");
        if (i.ObjectionFlag) tags.Add("Objection logged");
        if (i.Processing == ProcessingState.Running) tags.Add("Processing");
        if (superseded) tags.Add("Superseded");
        if (i.VersionNo > 1) tags.Add($"v{i.VersionNo}");
        var overdue = i.DueDate is { } d && i.Status != ItemStatus.Completed && d < DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        return new ItemRow(i.Id, i.Name, i.Priority.ToString(), StatusLabels.For(i.Mode, i.Status), i.Status, i.LengthMs,
            i.ClientReference, i.Description, i.AssignedUserId is { } a ? users.GetValueOrDefault(a)?.Name : null,
            users.GetValueOrDefault(i.OwnerId)?.Name, i.CreatedAt,
            i.DueDate, overdue, tags, ActionsFor(actor, i, superseded), i.VersionNo, i.FailureReason, IsOutstanding(actor, i, superseded),
            i.Status == ItemStatus.Purged ? 0 : files.GetValueOrDefault(i.ChainId), PermissionEvaluator.RoleOn(actor, i) is ItemRole.Colleague or ItemRole.DepartmentAdmin, i.OwnerId,
            i.Status is ItemStatus.Purged or ItemStatus.Completed || superseded ? 0 : notes.GetValueOrDefault(i.ChainId),
            i.Status is ItemStatus.Purged or ItemStatus.Completed || superseded ? 0 : comments.GetValueOrDefault(i.ChainId));
    }

    /// <summary>
    /// Speech mode's Outstanding Tasks: what needs this person's attention now. Their own items that are unfinished, with
    /// them (Speech to Text) or failed, and items assigned to them that they have not finished. Never Completed or Deleted.
    /// </summary>
    private static bool IsOutstanding(User u, Item i, bool superseded)
    {
        if (superseded || i.Status is ItemStatus.Completed or ItemStatus.Purged) return false;
        if (i.AssignedUserId == u.Id && i.Status is ItemStatus.AwaitingAssignee or ItemStatus.WithAssignee) return true;
        return i.OwnerId == u.Id && i.Status is ItemStatus.Draft or ItemStatus.WithAuthor or ItemStatus.WithImporter or ItemStatus.ConversionFailed;
    }

    private static IReadOnlyList<string> ActionsFor(User u, Item i, bool superseded)
    {
        var a = new List<string> { "open" };
        var role = PermissionEvaluator.RoleOn(u, i);
        var ownerOrAdmin = role == ItemRole.Owner || PermissionEvaluator.AdminOf(u, i);
        var idle = i.Processing == ProcessingState.Idle;
        if (i.Status == ItemStatus.ConversionFailed && ownerOrAdmin) a.Add("retry");
        if (i.Status == ItemStatus.Draft && role == ItemRole.Owner) a.Add("continue"); // an unfinished dictation: only its author carries on
        if (i.IsDictation && i.Status == ItemStatus.WithAuthor && idle && !superseded && role == ItemRole.Owner) a.Add("change-recording");
        if (idle && ownerOrAdmin && i.Status is not (ItemStatus.ConversionFailed or ItemStatus.Completed or ItemStatus.Draft)) a.Add("rerun");
        if (idle && i.Status == i.Home && PermissionEvaluator.Evaluate(u, i, Capability.Approve).Allowed) a.Add("approve");
        if (idle && !i.Individual && i.Status is ItemStatus.WithAuthor or ItemStatus.WithImporter or ItemStatus.AwaitingAssignee or ItemStatus.WithAssignee
            && PermissionEvaluator.Evaluate(u, i, Capability.Reassign).Allowed) a.Add(i.AssignedUserId is null ? "assign" : "reassign");
        if (i.Status == ItemStatus.AwaitingAssignee && i.AssignedUserId == u.Id) a.Add("accept");
        if (i.Status == ItemStatus.WithAssignee && i.AssignedUserId == u.Id) a.Add("return");
        if (i.Status == ItemStatus.Completed && !superseded && ownerOrAdmin) a.Add("request-reopen");
        if (idle && !superseded && ownerOrAdmin && i.Status is not (ItemStatus.Completed or ItemStatus.Purged))
            a.Add(i.VersionNo > 1 && !i.Individual ? "request-delete" : "delete");
        return a;
    }

    private async Task<StagedFile> StageAndScanAsync(User actor, Stream content, string fileName, string kind, CancellationToken ct, long? maxBytes = null)
    {
        StagedFile staged;
        try { staged = await stores.Media.StageAsync(content, maxBytes ?? policy.MaxUploadBytes, ct); }
        catch (Domain_SizeException ex)
        {
            await Audit(actor, "user", null, "upload.rejected", ("kind", kind), ("fileName", SafeName(fileName)), ("reason", "too large"));
            throw new DomainException(ex.Message);
        }
        await using (var s = stores.Media.OpenStaged(staged))
        {
            var scan = await scanner.ScanAsync(s, ct);
            if (scan.Outcome != ScanOutcome.Clean)
            {
                stores.Media.Discard(staged);
                await Audit(actor, "user", null, "upload.rejected", ("kind", kind), ("fileName", SafeName(fileName)),
                    ("scan", scan.Outcome), ("detail", scan.Detail));
                throw new DomainException(scan.Outcome == ScanOutcome.Rejected
                    ? "The file was rejected by the virus scan and has not been stored."
                    : $"The file could not be scanned and has not been stored. {scan.Detail}");
            }
        }
        return staged;
    }

    private static void RequireOwnerOrAdmin(User actor, Item item)
    {
        if (PermissionEvaluator.RoleOn(actor, item) != ItemRole.Owner && !PermissionEvaluator.AdminOf(actor, item))
            throw new ForbiddenException("Only the author, importer or an administrator can do this.");
    }

    internal static string CapacityOf(User actor, Item item) => PermissionEvaluator.RoleOn(actor, item) switch
    {
        ItemRole.Owner => item.Source == SourceKind.Imported ? "importer" : "author",
        ItemRole.Assignee => "assignee",
        ItemRole.Attendee => "attendee",
        ItemRole.Colleague => "colleague",
        ItemRole.DepartmentAdmin => "department admin",
        _ => PermissionEvaluator.AdminOf(actor, item) ? "admin" : "user"
    };

    private static string SafeName(string fileName) => Path.GetFileName(fileName).Replace('\\', '_');

    private Task Audit(User actor, string capacity, Guid? itemId, string type, params (string, object?)[] details) =>
        stores.Audit.AppendAsync(actor.Id, capacity, Product, itemId, type, AuditChain.Details(details));
}
