using System.Collections.Concurrent;
using VerbaFlow.Core.Audit;
using VerbaFlow.Core.Domain;
using VerbaFlow.Core.Providers;

namespace VerbaFlow.Infrastructure.Services;

public sealed record NoteTakerBooking(string? MeetingUrl, string? Name, DateTimeOffset? JoinAt, string? SpokenLanguages);

/// <param name="JoinedExisting">A colleague had already booked the note-taker for this meeting, so this person was added to that booking.</param>
public sealed record NoteTakerBooked(NoteTakerRow NoteTaker, bool JoinedExisting, bool AlreadyBooked);

public sealed record NoteTakerRow(Guid Id, string Name, string Platform, DateTimeOffset JoinAt, string State, string StateLabel,
    string? FailureReason, Guid? ItemId, string BookedBy, IReadOnlyList<string> AlsoFor, bool YouBookedFirst, bool YouAsked, bool CanCancel, DateTimeOffset CreatedAt,
    DateTimeOffset? CheckedAt = null, string? Waiting = null);

public sealed record MeetOverview(string Engine, bool Real, string NoteTakerName, IReadOnlyList<string> Platforms, IReadOnlyList<NoteTakerRow> NoteTakers);

/// <summary>
/// Meet: a note-taker joins an online meeting from its link (Zoom, Google Meet, Microsoft Teams, Webex), records it as a
/// visible participant, and its video comes back as a Meeting item. Only one note-taker joins a meeting: when a colleague
/// books the same meeting, they are added to the existing booking. The first person to book owns the item; the others
/// can read it (and export it once approved).
/// </summary>
public sealed class MeetService(Stores stores, INoteTakerService service, MeetingService meetings, TimeProvider clock,
    FailureReporter reporter, string noteTakerName = "VerbaFlow Notetaker", BillingService? billing = null)
{
    private const string Product = "meet";
    /// <summary>Two bookings of the same meeting link closer together than this are the same meeting (a weekly meeting can reuse its link).</summary>
    public static readonly TimeSpan SameMeetingWindow = TimeSpan.FromHours(3);
    /// <summary>A note-taker that has still not got into its meeting this long after the start is given up on.</summary>
    public static readonly TimeSpan GiveUpAfter = TimeSpan.FromHours(6);
    /// <summary>How long to wait after the meeting ends for each person's own audio before bringing back the meeting without it.</summary>
    public static readonly TimeSpan PersonAudioWait = TimeSpan.FromMinutes(30);
    /// <summary>After this many failed checks or downloads in a row, the note-taker is marked failed.</summary>
    public const int MaxFailuresInARow = 20;

    public string NoteTakerName => noteTakerName;
    private readonly SemaphoreSlim gate = new(1, 1);
    /// <summary>One check at a time (the every-minute check and Check now), so a finished recording is never brought back twice.</summary>
    private readonly SemaphoreSlim checking = new(1, 1);
    private readonly ConcurrentDictionary<Guid, int> failuresInARow = new();

    public const string PersonalAccounts = "The note-taker for online meetings is not available in a personal account. Record the meeting on this computer or phone, or import its recording, instead.";

    /// <summary>Whether the person's plan includes online meetings (a calendar books nothing otherwise).</summary>
    public async Task<bool> IncludedAsync(User actor) => billing is null || await billing.IncludesAsync(actor, AppServices.Meet);

    public async Task<MeetOverview> OverviewAsync(User actor) =>
        new(service.Name, service.Name != StandIns.StandInNoteTaker.EngineName, noteTakerName,
            [MeetingPlatforms.Zoom, MeetingPlatforms.GoogleMeet, MeetingPlatforms.Teams, MeetingPlatforms.Webex], await ListAsync(actor));

    /// <summary>Sends the note-taker to a meeting, or adds this person to a colleague's booking of the same meeting.</summary>
    /// <param name="via">"page" when the person booked it, "calendar" when their calendar did (recorded in History).</param>
    public async Task<NoteTakerBooked> BookAsync(User actor, NoteTakerBooking b, CancellationToken ct = default, string via = "page")
    {
        // Each meeting the note-taker joins is paid for by the organisation, so it is not offered to personal accounts.
        if (actor.Individual) throw new DomainException(PersonalAccounts);
        if (billing is not null) await billing.EnsureServiceAsync(actor, AppServices.Meet);
        var url = (b.MeetingUrl ?? "").Trim();
        var platform = MeetingPlatforms.Of(url)
            ?? throw new DomainException("Paste the meeting's join link (it starts with https://). The note-taker can join Zoom, Google Meet, Microsoft Teams and Webex meetings.");
        var key = MeetingPlatforms.Key(url)!;
        var now = clock.GetUtcNow();
        var joinAt = b.JoinAt ?? now;
        if (joinAt < now - TimeSpan.FromMinutes(5)) throw new DomainException("That time has already passed. Choose when the meeting starts, or send the note-taker now.");
        if (joinAt > now.AddDays(366)) throw new DomainException("The note-taker can be booked up to a year ahead.");
        if (joinAt < now) joinAt = now;
        var languages = NormaliseLanguages(b.SpokenLanguages);
        var name = string.IsNullOrWhiteSpace(b.Name) ? $"{platform} meeting {joinAt:d MMM yyyy}" : b.Name.Trim();
        if (name.Length > 200) throw new DomainException("The name is too long.");

        await gate.WaitAsync(ct);
        try
        {
            var same = (await stores.NoteTakers.ListAsync())
                .Where(n => n.IsActive && n.MeetingKey == key && n.OrganisationId == Organisations.Stored(actor.Org) && (n.JoinAt - joinAt).Duration() <= SameMeetingWindow)
                .OrderBy(n => n.CreatedAt).FirstOrDefault();
            if (same is not null)
            {
                if (same.Requesters.Contains(actor.Id)) return new(await RowAsync(actor, same), false, true);
                var joined = same with { Requesters = [.. same.Requesters, actor.Id] };
                await stores.NoteTakers.UpsertAsync(same.Id, joined);
                await Audit(actor, "user", "meet.joined_booking", ("noteTaker", same.Id), ("platform", platform), ("requesters", joined.Requesters.Count), ("via", via));
                return new(await RowAsync(actor, joined), true, false);
            }

            var id = Guid.NewGuid();
            var announcement = $"{noteTakerName} is recording this meeting for {actor.Name}, so that notes can be made. If you do not agree to being recorded, please tell the host.";
            string botId;
            try { botId = await service.ScheduleAsync(new NoteTakerRequest(url, noteTakerName, joinAt, announcement, id), ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var rep = await reporter.ReportAsync("note-taker", null, ex);
                await Audit(actor, "user", "meet.booking_failed", ("platform", platform), ("reference", rep.Reference), ("via", via));
                throw new DomainException($"The note-taker could not be booked. Try again in a few minutes, and contact support if it happens again. Reference: {rep.Reference}.");
            }
            var nt = new NoteTaker(id, [actor.Id], name, url, key, platform, joinAt, languages, now, NoteTakerState.Scheduled, botId, now) { OrganisationId = Organisations.Stored(actor.Org) };
            await stores.NoteTakers.UpsertAsync(id, nt);
            await Audit(actor, "user", "meet.booked", ("noteTaker", id), ("platform", platform), ("joinAt", joinAt), ("languages", languages), ("engine", service.Name), ("via", via));
            return new(await RowAsync(actor, nt), false, false);
        }
        finally { gate.Release(); }
    }

    /// <summary>
    /// "I don't need it": the person comes off the booking. The note-taker is called off only when nobody else asked for
    /// it; otherwise the next person who asked becomes the owner.
    /// </summary>
    public async Task<NoteTakerRow> CancelAsync(User actor, Guid id, CancellationToken ct = default, string via = "page")
    {
        await gate.WaitAsync(ct);
        try
        {
            var nt = await stores.NoteTakers.GetAsync(id) ?? throw new NotFoundException("That note-taker booking does not exist.");
            if (!nt.Requesters.Contains(actor.Id) && !AdminOver(actor, nt)) throw new ForbiddenException("Only someone who asked for this note-taker, or an administrator, can call it off.");
            if (!nt.IsActive) throw new DomainException("This note-taker has already finished.");
            if (nt.Requesters.Contains(actor.Id) && nt.Requesters.Count > 1)
            {
                var left = nt with { Requesters = nt.Requesters.Where(r => r != actor.Id).ToList() };
                await stores.NoteTakers.UpsertAsync(id, left);
                await Audit(actor, "user", "meet.left_booking", ("noteTaker", id), ("requesters", left.Requesters.Count), ("via", via));
                return await RowAsync(actor, left);
            }
            try { if (nt.BotId is not null) await service.CancelAsync(nt.BotId, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var rep = await reporter.ReportAsync("note-taker", null, ex);
                throw new DomainException($"The note-taker could not be called off. Try again in a few minutes, and contact support if it happens again. Reference: {rep.Reference}.");
            }
            var cancelled = nt with { State = NoteTakerState.Cancelled, StateAt = clock.GetUtcNow() };
            await stores.NoteTakers.UpsertAsync(id, cancelled);
            await Audit(actor, AdminOver(actor, nt) && !nt.Requesters.Contains(actor.Id) ? "admin" : "user", "meet.cancelled", ("noteTaker", id), ("platform", nt.Platform), ("via", via));
            return await RowAsync(actor, cancelled);
        }
        finally { gate.Release(); }
    }

    /// <summary>The note-takers this person asked for (administrators see everyone's), newest first.</summary>
    public async Task<IReadOnlyList<NoteTakerRow>> ListAsync(User actor)
    {
        var users = (await stores.Users.ListAsync()).ToDictionary(u => u.Id, u => u.Name);
        return (await stores.NoteTakers.ListAsync()).Where(n => AdminOver(actor, n) || n.Requesters.Contains(actor.Id))
            .OrderByDescending(n => n.JoinAt).Take(200).Select(n => Row(actor, n, users)).ToList();
    }

    /// <summary>
    /// Asks the note-taker service how each note-taker is getting on, and brings back the video of every meeting that has
    /// ended. Run every minute by the Meet worker, and by "Check now".
    /// </summary>
    public async Task<int> CheckAsync(CancellationToken ct = default)
    {
        await checking.WaitAsync(ct);
        try { return await CheckOnceAsync(ct); }
        finally { checking.Release(); }
    }

    private async Task<int> CheckOnceAsync(CancellationToken ct)
    {
        var fetched = 0;
        var now = clock.GetUtcNow();
        foreach (var nt in (await stores.NoteTakers.ListAsync()).Where(n => !n.IsFinished && n.BotId is not null))
        {
            ct.ThrowIfCancellationRequested();
            // Nothing to ask about a meeting that has not started yet.
            if (nt.State == NoteTakerState.Scheduled && nt.JoinAt - now > TimeSpan.FromMinutes(2)) continue;
            NoteTakerStatus status;
            try { status = await service.GetAsync(nt.BotId!, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { await FailedTryAsync(nt, ex, "The note-taker service could not be reached"); continue; }
            failuresInARow.TryRemove(nt.Id, out _);
            if (status.Phase != NoteTakerPhase.Ready)
                await NoteAsync(nt, status.Phase == NoteTakerPhase.MeetingEnded ? "The meeting has ended. The note-taker service is still preparing the video; this can take a few minutes." : null);

            if (status.Phase == NoteTakerPhase.Ready)
            {
                if (nt.State != NoteTakerState.MeetingEnded) await SetStateAsync(nt, NoteTakerState.MeetingEnded, null);
                if (await FetchAsync(nt, status, ct)) fetched++;
                continue;
            }
            if (status.Phase == NoteTakerPhase.Failed)
            {
                var rep = await reporter.ReportAsync("note-taker", null, new ProviderException(FaultKind.Other, $"Note-taker {nt.BotId} failed: {status.Detail}"));
                await SetStateAsync(nt, NoteTakerState.Failed, NotRecordedReason(status.Detail, rep.Reference));
                continue;
            }
            var state = status.Phase switch
            {
                NoteTakerPhase.Unknown => nt.State,
                NoteTakerPhase.Joining => NoteTakerState.Joining,
                NoteTakerPhase.WaitingToBeLetIn => NoteTakerState.WaitingToBeLetIn,
                NoteTakerPhase.Recording => NoteTakerState.Recording,
                NoteTakerPhase.MeetingEnded => NoteTakerState.MeetingEnded,
                _ => NoteTakerState.Scheduled,
            };
            if (state is NoteTakerState.Scheduled or NoteTakerState.Joining or NoteTakerState.WaitingToBeLetIn && now - nt.JoinAt > GiveUpAfter)
            {
                try { await service.CancelAsync(nt.BotId!, ct); } catch (Exception ex) when (ex is not OperationCanceledException) { await reporter.ReportAsync("note-taker", null, ex); }
                await SetStateAsync(nt, NoteTakerState.Failed, "The note-taker never got into the meeting. If the meeting has a lobby, the host needs to let it in.");
                continue;
            }
            if (state != nt.State) await SetStateAsync(nt, state, null);
        }
        return fetched;
    }

    /// <summary>
    /// A plain sentence for why a note-taker made no recording, from Recall.ai's status codes (code, sub_code and the step
    /// before "done"). Public so it can be checked against recorded answers.
    /// </summary>
    public static string NotRecordedReason(string? detail, string reference)
    {
        var d = detail ?? "";
        bool Has(params string[] codes) => codes.Any(c => d.Contains(c, StringComparison.OrdinalIgnoreCase));
        var why =
            Has("kicked_from_waiting_room") ? "Someone in the meeting refused to let the note-taker in from the lobby."
            : Has("waiting_room") ? "Nobody let the note-taker in from the lobby, so it gave up waiting."
            : Has("kicked_from_call", "removed_from_call") ? "Someone in the meeting removed the note-taker."
            : Has("permission_denied", "recording_permission") ? "The host did not allow the note-taker to record."
            : Has("noone_joined", "no_one_joined") ? "Nobody else joined the meeting, so the note-taker left."
            : Has("everyone_left", "only_bots") ? "Everyone else had left the meeting, so the note-taker left before recording."
            : Has("in_call_not_recording") ? "The note-taker was in the meeting but was never able to start recording."
            : Has("silence_detected") ? "The meeting was silent for too long, so the note-taker left."
            : Has("meeting_not_found", "meeting_link_invalid", "meeting_link_expired") ? "The meeting link did not work (the meeting may have been moved or cancelled)."
            : Has("meeting_not_started", "meeting_not_yet_started") ? "The meeting had not been started by the host, so the note-taker could not get in."
            : Has("meeting_ended", "call_ended_by_host") ? "The meeting had already ended when the note-taker got there."
            : Has("password", "passcode") ? "The meeting needs a passcode the note-taker did not have. Paste the full join link, including the passcode."
            : Has("registration", "sign_in", "signin", "authenticated", "login_required") ? "The meeting only lets in people who are signed in or registered, so the note-taker could not join."
            : Has("full", "capacity") ? "The meeting was full."
            : Has("received_leave_call") ? "The note-taker was called off before it recorded anything."
            : Has("no recording") ? "The note-taker did not record anything."
            : "The note-taker could not record this meeting.";
        return $"{why} Reference: {reference}.";
    }

    private async Task<bool> FetchAsync(NoteTaker nt, NoteTakerStatus status, CancellationToken ct)
    {
        // A recording already brought back (for example the app stopped just after) is not brought back twice.
        if ((await stores.NoteTakers.GetAsync(nt.Id))?.ItemId is { } already) nt = nt with { ItemId = already };
        if (nt.ItemId is not null) { await SetStateAsync(nt, NoteTakerState.Fetched, null); return false; }
        // Each person's own audio is prepared by the service after the video; wait a while for it, then go on without.
        var voices = new PersonAudio(true, []);
        try { voices = await service.ListPersonAudioAsync(nt.BotId!, status, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { await reporter.ReportAsync("note-taker", null, ex); }
        var current = await stores.NoteTakers.GetAsync(nt.Id) ?? nt;
        if (!voices.Ready && clock.GetUtcNow() - (current.StateAt ?? clock.GetUtcNow()) < PersonAudioWait)
        {
            await NoteAsync(nt, "The meeting has ended. The note-taker service is still preparing each person's own audio; this can take a few minutes.");
            return false;
        }
        IReadOnlyList<PlatformSpeech> speakers = [];
        if (status.SpeakersUrl is not null)
            try { speakers = await service.DownloadSpeakersAsync(status.SpeakersUrl, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { await reporter.ReportAsync("note-taker", null, ex); }
        Guid itemId;
        try
        {
            await using var video = await service.DownloadVideoAsync(status.VideoUrl!, ct);
            var sample = service is StandIns.StandInNoteTaker s && !s.MakesVideo;
            var (file, type) = sample ? ("meeting.wav", "audio/wav") : ("meeting.mp4", "video/mp4");
            itemId = await meetings.CreateFromOnlineMeetingAsync(new OnlineMeetingUpload(video, file, type, nt.Name, nt.Requesters, nt.Platform,
                noteTakerName, nt.Id, nt.SpokenLanguages, speakers,
                voices.Parts.Select(p => new PersonAudioUpload(p, c => service.DownloadPersonAudioAsync(p, c))).ToList()), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { await FailedTryAsync(nt, ex, "The recording could not be brought back from the note-taker"); return false; }
        failuresInARow.TryRemove(nt.Id, out _);
        var done = nt with { State = NoteTakerState.Fetched, StateAt = clock.GetUtcNow(), ItemId = itemId, FailureReason = null };
        await stores.NoteTakers.UpsertAsync(nt.Id, done);
        await stores.Audit.AppendAsync(null, "system", Product, itemId, "meet.recording_fetched",
            AuditChain.Details(("noteTaker", nt.Id), ("platform", nt.Platform), ("platformSpeakers", speakers.Select(x => x.Participant).Distinct().Count())));
        // VerbaFlow keeps the recording now; the copy at the note-taker service is removed.
        try { await service.ForgetAsync(nt.BotId!, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var rep = await reporter.ReportAsync("note-taker", itemId, ex);
            await stores.Audit.AppendAsync(null, "system", Product, itemId, "meet.service_copy_not_removed", AuditChain.Details(("reference", rep.Reference)));
        }
        return true;
    }

    private async Task FailedTryAsync(NoteTaker nt, Exception ex, string what)
    {
        var count = failuresInARow.AddOrUpdate(nt.Id, 1, (_, c) => c + 1);
        if (count < MaxFailuresInARow)
        {
            // The first failure is reported straight away (server log and Support: errors), so a problem is seen within a minute.
            if (count == 1)
            {
                var first = await reporter.ReportAsync("note-taker", null, ex);
                await NoteAsync(nt, $"{what} yet. VerbaFlow tries again every minute. Reference: {first.Reference}.");
            }
            else await NoteAsync(nt, null, keep: true);
            return;
        }
        failuresInARow.TryRemove(nt.Id, out _);
        var rep = await reporter.ReportAsync("note-taker", null, ex);
        await SetStateAsync(nt, NoteTakerState.Failed, $"{what}. Contact support. Reference: {rep.Reference}.");
    }

    /// <summary>Records when the service was last asked, and a plain sentence of what the booking is waiting for (null when nothing to say).</summary>
    private async Task NoteAsync(NoteTaker nt, string? waiting, bool keep = false)
    {
        var current = await stores.NoteTakers.GetAsync(nt.Id) ?? nt;
        if (current.IsFinished) return;
        await stores.NoteTakers.UpsertAsync(nt.Id, current with { CheckedAt = clock.GetUtcNow(), Waiting = keep ? current.Waiting : waiting });
    }

    private async Task SetStateAsync(NoteTaker nt, NoteTakerState state, string? reason)
    {
        var current = await stores.NoteTakers.GetAsync(nt.Id) ?? nt; // a colleague may have joined the booking meanwhile
        if (current.IsFinished) return;
        await stores.NoteTakers.UpsertAsync(nt.Id, current with { State = state, StateAt = clock.GetUtcNow(), FailureReason = reason });
        await stores.Audit.AppendAsync(null, "system", Product, null, "meet.state_changed",
            AuditChain.Details(("noteTaker", nt.Id), ("state", state.ToString()), ("reason", reason)));
    }

    public static string LabelOf(NoteTakerState s) => s switch
    {
        NoteTakerState.Scheduled => "Booked",
        NoteTakerState.Joining => "Joining the meeting",
        NoteTakerState.WaitingToBeLetIn => "Waiting to be let in",
        NoteTakerState.Recording => "Recording",
        NoteTakerState.MeetingEnded => "Meeting ended, bringing back the recording",
        NoteTakerState.Fetched => "Recording ready",
        NoteTakerState.Failed => "Not recorded",
        _ => "Called off",
    };

    /// <summary>Whether the person is an administrator of the organisation the booking was made in.</summary>
    private static bool AdminOver(User actor, NoteTaker n) => actor.IsAdmin && !actor.Individual && n.OrganisationId == Organisations.Stored(actor.Org);

    private async Task<NoteTakerRow> RowAsync(User actor, NoteTaker n) =>
        Row(actor, n, (await stores.Users.ListAsync()).ToDictionary(u => u.Id, u => u.Name));

    private static NoteTakerRow Row(User actor, NoteTaker n, Dictionary<Guid, string> users) =>
        new(n.Id, n.Name, n.Platform, n.JoinAt, n.State.ToString(), LabelOf(n.State), n.FailureReason, n.ItemId,
            users.GetValueOrDefault(n.OwnerId, "?"), n.Requesters.Skip(1).Select(r => users.GetValueOrDefault(r, "?")).ToList(),
            n.OwnerId == actor.Id, n.Requesters.Contains(actor.Id), n.IsActive && (n.Requesters.Contains(actor.Id) || AdminOver(actor, n)), n.CreatedAt,
            n.CheckedAt, n.IsFinished ? null : n.Waiting);

    /// <summary>Up to three known spoken languages, comma-separated, or "auto".</summary>
    public static string NormaliseLanguages(string? value)
    {
        var parts = (value ?? "").Split([',', '+'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(SpokenLanguageCatalogue.Normalise).Where(x => x is not null).Select(x => x!).Distinct()
            .Take(SpokenLanguageCatalogue.MaxPerRecording).ToList();
        if (!parts.Contains("auto")) SpokenLanguageCatalogue.CheckCombination(parts);
        return parts.Contains("auto") ? "auto" : parts.Count == 0 ? "auto" : string.Join(",", parts);
    }

    private Task Audit(User actor, string capacity, string type, params (string, object?)[] details) =>
        stores.Audit.AppendAsync(actor.Id, capacity, Product, null, type, AuditChain.Details(details));
}
