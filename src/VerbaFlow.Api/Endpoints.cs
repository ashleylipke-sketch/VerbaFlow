using System.Text.Json;
using VerbaFlow.Core.Domain;
using VerbaFlow.Infrastructure.Export;
using VerbaFlow.Infrastructure.Services;

namespace VerbaFlow.Api;

public static class Endpoints
{
    public sealed record AssignBody(Guid? UserId, string? Reason, DateOnly? DueDate = null);
    public sealed record DueDateBody(DateOnly? DueDate);
    public sealed record BulkBody(string? Action, List<Guid>? Ids, Guid? UserId, string? Reason, DateOnly? DueDate = null);
    public sealed record ReasonBody(string Reason);
    public sealed record TextBody(string Text);
    public sealed record ReplaceBody(string? From, string? To);
    public sealed record GiveWordsBody(int FromWord, int ToWord, Guid? SpeakerId, string? NewSpeaker);
    /// <summary>"dictate", "speech" or "meeting" (the default when nothing is given).</summary>
    /// <summary>
    /// Speech mode: the text heard live so far, sent with a save. An unfinished save keeps the session going (the person may
    /// speak again); finishing ends it. Null when no live session was named.
    /// </summary>
    private static LiveUpload? LiveSoFar(HttpContext h, LiveSessions live, IFormCollection f, bool take)
    {
        if (!Guid.TryParse(f["liveSession"], out var sid)) return null;
        var text = take ? live.Take(h.Current(), sid, Guid.Empty) : live.Peek(h.Current(), sid, Guid.Empty);
        return new LiveUpload(text, int.TryParse(f["delayMedianMs"], out var dm) ? dm : null, int.TryParse(f["delayWorstMs"], out var dw) ? dw : null);
    }

    public sealed record WidgetStartBody(string? Site, string? Device, string? SpokenLanguages);
    public sealed record WidgetEndBody(string? Outcome, int? SpokenMs, int? Words, int? Reconnects);
    public sealed record WidgetTextBody(string? Text);
    public sealed record WidgetPolicyBody(List<string>? BlockedSites);
    public sealed record GrammarApplyBody(Guid SegmentId, string? Expected, string? Text);

    internal static ItemMode ModeOf(string? mode) => string.IsNullOrWhiteSpace(mode) ? ItemMode.Meeting
        : mode.Trim().ToLowerInvariant() switch { "dictate" => ItemMode.Dictate, "speech" => ItemMode.Speech, "meeting" => ItemMode.Meeting, _ => throw new DomainException("Unknown mode.") };

    public sealed record OwnDraftBody(string? Service, string? MailToken, string? Format, string? Parts = null, string? Template = null, string? Translation = null, bool Recording = false);
    public sealed record EmailBody(string? Format, string? To, string? Note, string? Parts = null, string? Template = null, string? Translation = null, bool Recording = false);
    public sealed record TranslateBody(string? Language);
    public sealed record NameBody(string Name);
    public sealed record TermBody(string Text, string? Note);
    public sealed record SavedTextBody(string? Code, string? Text);
    public sealed record DepartmentBody(string? Name, string? GroupId);
    public sealed record DepartmentMemberBody(Guid UserId, bool Member);
    public sealed record DepartmentAdminBody(Guid UserId, bool Admin);
    public sealed record LetterSpaceBody(int TopFirstMm, int TopNextMm, int BottomMm, int SideMm, bool? RepeatFirstPage = null);
    public sealed record SignOffBody(bool On, string? Closing, string? Name, string? Title);
    /// <summary>The person's Microsoft sign-in token, when they signed in with Microsoft (checked already by SignIn.RequireUser).</summary>
    private static string? BearerToken(HttpContext h)
    {
        var header = h.Request.Headers.Authorization.ToString();
        return header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) && header.Length > 7 ? header[7..].Trim() : null;
    }

    private static object TemplateView(MinutesTemplate t) => new
    {
        id = t.Id, name = t.Name, isDefault = t.IsDefault, title = t.Title, font = t.Font, colour = t.Colour, hasLogo = t.LogoSha256 is not null,
        logoVersion = t.LogoSha256?[..12], logoPlace = t.LogoPlace, onLetterhead = t.OnLetterhead,
        sections = t.Sections.Select(s => new { part = s.Part, heading = s.Heading, on = s.On }), transcriptTimes = t.TranscriptTimes, footerText = t.FooterText,
    };
    /// <summary>Refuses someone with a personal account: this is part of the organisation's own settings.</summary>
    private static void OrganisationOnly(HttpContext h)
    {
        if (h.Current().Individual) throw new ForbiddenException("This belongs to an organisation's settings, which a personal account does not have.");
    }

    private static object SignOffView(SignOff s) =>
        new { s.On, s.Closing, s.Name, s.Title, hasPicture = s.PictureSha256 is not null, picture = s.PictureSha256?[..12] };
    public sealed record LinesBody(string Lines);

    /// <summary>The form of a save of an unfinished dictation: its audio file and fields.</summary>
    private static async Task<(IFormCollection Form, Stream Audio, IFormFile File)> DraftForm(HttpContext h, CancellationToken ct)
    {
        var f = await h.Request.ReadFormAsync(ct);
        var file = f.Files["audio"] ?? throw new DomainException("No audio was received.");
        return (f, file.OpenReadStream(), file);
    }

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web)
        { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };

    public static void MapMeetingEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/me", async (HttpContext h, OrganisationService orgs, SupportAccess support, BillingService billing) => h.Current() is var u ? new
        {
            SeesSupportErrors = support.SeesErrors(u),
            // The parts of VerbaFlow the person's plan includes (dictate, speech, meeting, meet, widget); the others are hidden.
            Services = u.IsSupport ? AppServices.All : await billing.ServicesOfAsync(u),
            u.Id, u.Name, u.Email, u.IsAdmin, u.Grants, u.Department, u.IsSupport, u.EntraObjectId, u.GroupIds, u.Individual,
            RunsDepartment = u.Leads.Count > 0, // a department admin: they see the Workload page for their departments
            // The organisation's name, shown in the header once there are several organisations.
            Organisation = u.Individual || u.IsSupport ? null : await orgs.NameAsync(u.OrganisationId),
            SeveralOrganisations = (await orgs.IdsAsync()).Count > 1,
        } : null);
        // The signed-in person's own account details (Your account page): email address, how they signed in, role, departments.
        api.MapGet("/me/account", async (HttpContext h, OrganisationService orgs, DepartmentService departments) =>
        {
            var u = h.Current();
            var overview = u.Individual ? null : await departments.OverviewAsync(u);
            return new
            {
                u.Name, u.Email,
                SignedInWith = SignInWays.Of(u),
                Role = u.IsSupport ? "VerbaFlow support" : u.Individual ? "Personal account (only you can see your recordings)"
                    : u.IsAdmin ? "Administrator" : u.Leads.Count > 0 ? "Department admin" : "Member",
                Organisation = u.Individual || u.IsSupport ? null : await orgs.NameAsync(u.OrganisationId),
                Departments = overview?.Mine ?? [],
                Runs = overview?.IAdminister ?? [],
                u.Individual,
            };
        });
        // Reading support: the person's own choices (easier display, read aloud, simpler wording). Never written to History.
        api.MapGet("/me/reading", (HttpContext h, ReadingSupportService r) => r.GetAsync(h.Current()));
        api.MapPut("/me/reading", (HttpContext h, ReadingSupportService r, ReadingSupport b) => r.SetAsync(h.Current(), b));
        // A Google language can only be chosen where Google speech is set up; "live" says whether Speech mode and the Widget can use it.
        api.MapGet("/languages", (VerbaFlow.Infrastructure.Services.SpeechLanguages speechLanguages) => new
        {
            max = SpokenLanguageCatalogue.MaxPerRecording,
            languages = SpokenLanguageCatalogue.All.Select(l => new
            {
                l.Code, l.Name, Supported = l.Supported && (l.Service != "google" || speechLanguages.GoogleOn), l.Live,
                OnlyLanguage = l.Service == "google",
                Why = !l.Supported ? "not yet supported" : l.Service == "google" && !speechLanguages.GoogleOn ? "needs Google speech set up" : null,
            }),
        });
        // Technical error detail for VerbaFlow support and developers only. Customers, including their administrators, are refused.
        api.MapGet("/support/errors", async (HttpContext h, Stores stores, SupportAccess support, string? reference) =>
        {
            if (!support.SeesErrors(h.Current())) throw new ForbiddenException("This is only available to VerbaFlow support.");
            var all = await stores.SupportErrors.ListAsync();
            return all.Where(e => reference is null || string.Equals(e.Reference, reference, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(e => e.At).Take(200).ToList();
        });
        api.MapGet("/users", (HttpContext h, MeetingService s) => s.ListUsersAsync(h.Current()));
        api.MapGet("/policy", (PlatformPolicy p) => p);

        // Custom vocabulary: anyone signed in can read it, administrators change it.
        api.MapGet("/vocabulary", (HttpContext h, VocabularyService v) => v.ListAsync(h.Current()));
        api.MapPost("/vocabulary", async (HttpContext h, VocabularyService v, TermBody b) => Results.Ok(await v.AddAsync(h.Current(), b.Text, b.Note)));
        api.MapPost("/vocabulary/import", async (HttpContext h, VocabularyService v, LinesBody b) => Results.Ok(await v.ImportAsync(h.Current(), b.Lines)));
        api.MapDelete("/vocabulary/{id:guid}", async (HttpContext h, VocabularyService v, Guid id) => { await v.RemoveAsync(h.Current(), id); return Results.NoContent(); });
        // Saved text for "insert <code>" in a dictation: anyone signed in can read it, administrators change it.
        // Widget (browser extension): live dictation into any website's text box. Nothing is kept but facts about each use.
        api.MapPost("/widget/start", async (HttpContext h, WidgetService w, WidgetStartBody b) =>
            Results.Ok(await w.StartAsync(h.Current(), b.Site, b.Device, b.SpokenLanguages)));
        api.MapPost("/widget/{id:guid}/listen-again", async (HttpContext h, WidgetService w, Guid id) => Results.Ok(await w.ListenAgainAsync(h.Current(), id)));
        api.MapPost("/widget/{id:guid}/end", async (HttpContext h, WidgetService w, Guid id, WidgetEndBody b) =>
        { await w.EndAsync(h.Current(), id, b.Outcome, b.SpokenMs, b.Words, b.Reconnects); return Results.NoContent(); });
        api.MapPost("/widget/{id:guid}/grammar", async (HttpContext h, WidgetService w, Guid id, WidgetTextBody b, CancellationToken ct) =>
            Results.Ok(await w.FixGrammarAsync(h.Current(), id, b.Text, ct)));
        api.MapGet("/widget/policy", (HttpContext h, WidgetService w) => w.GetPolicyAsync(h.Current()));
        api.MapPut("/widget/policy", (HttpContext h, WidgetService w, WidgetPolicyBody b) => w.SetBlockedSitesAsync(h.Current(), b.BlockedSites));
        api.MapGet("/widget/sessions", (HttpContext h, WidgetService w) => w.ListAsync(h.Current()));

        api.MapGet("/departments", (HttpContext h, DepartmentService d) => d.OverviewAsync(h.Current()));
        api.MapPost("/departments", async (HttpContext h, DepartmentService d, DepartmentBody b) => Results.Ok(await d.CreateAsync(h.Current(), b.Name, b.GroupId)));
        api.MapPut("/departments/{id:guid}", async (HttpContext h, DepartmentService d, Guid id, DepartmentBody b) => Results.Ok(await d.ChangeAsync(h.Current(), id, b.Name, b.GroupId)));
        api.MapDelete("/departments/{id:guid}", async (HttpContext h, DepartmentService d, Guid id) => { await d.RemoveAsync(h.Current(), id); return Results.NoContent(); });
        api.MapPost("/departments/{id:guid}/admins", async (HttpContext h, DepartmentService d, Guid id, DepartmentAdminBody b) =>
            Results.Ok(await d.SetAdminAsync(h.Current(), id, b.UserId, b.Admin)));
        api.MapPost("/departments/{id:guid}/members", async (HttpContext h, DepartmentService d, Guid id, DepartmentMemberBody b) =>
            Results.Ok(await d.SetHandMemberAsync(h.Current(), id, b.UserId, b.Member)));
        api.MapGet("/saved-text", (HttpContext h, SavedTextService t) => t.ListAsync(h.Current()));
        api.MapPost("/saved-text", async (HttpContext h, SavedTextService t, SavedTextBody b) => Results.Ok(await t.AddAsync(h.Current(), b.Code, b.Text)));
        api.MapPut("/saved-text/{id:guid}", async (HttpContext h, SavedTextService t, Guid id, SavedTextBody b) => Results.Ok(await t.ChangeAsync(h.Current(), id, b.Code, b.Text)));
        api.MapDelete("/saved-text/{id:guid}", async (HttpContext h, SavedTextService t, Guid id) => { await t.RemoveAsync(h.Current(), id); return Results.NoContent(); });
        // The letterhead belongs to the organisation: someone with a personal account has none (their letters go on a plain page).
        api.MapGet("/letterhead", async (HttpContext h, LetterheadService l) => h.Current().Individual ? Letterhead.Empty : await l.GetAsync(h.Current().Org));
        // An administrator looks at the stored file to check it; it is the organisation's own letterhead, not customer content.
        api.MapGet("/letterhead/sample", async (HttpContext h, LetterheadService l, string? format, bool? preview) =>
        {
            var word = format == "docx";
            OrganisationOnly(h);
            var bytes = await l.SampleAsync(word ? LetterheadService.Word : LetterheadService.Pdf, h.Current());
            return Results.File(bytes, word ? "application/vnd.openxmlformats-officedocument.wordprocessingml.document" : "application/pdf",
                preview == true ? null : word ? "sample letter.docx" : "sample letter.pdf");
        });
        api.MapGet("/letterhead/{kind}", async (HttpContext h, LetterheadService l, string kind) =>
        {
            if (!h.Current().IsAdmin) throw new ForbiddenException("Only administrators can open the letterhead file.");
            var k = kind == "pdf" ? LetterheadService.Pdf : LetterheadService.Word;
            var bytes = await l.ReadAsync(k, h.Current().Org) ?? throw new NotFoundException("There is no letterhead of that kind.");
            return Results.File(bytes, k == LetterheadService.Pdf ? "application/pdf" : "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
                k == LetterheadService.Pdf ? "letterhead.pdf" : "letterhead.docx");
        });
        api.MapPost("/letterhead/{kind}", async (HttpContext h, LetterheadService l, string kind, IFormFile file) =>
        {
            await using var s = file.OpenReadStream();
            return Results.Ok(await l.UploadAsync(h.Current(), kind, s, file.FileName));
        }).DisableAntiforgery();
        api.MapDelete("/letterhead/{kind}", async (HttpContext h, LetterheadService l, string kind) => Results.Ok(await l.RemoveAsync(h.Current(), kind)));
        // Minutes templates: everyone sees them (to pick one when exporting); only admins change them.
        api.MapGet("/minutes-templates", async (HttpContext h, MinutesTemplateService m, LetterheadService l) =>
        {
            // The templates are the organisation's: someone with a personal account exports with VerbaFlow's standard layout.
            var individual = h.Current().Individual;
            var lh = individual ? Letterhead.Empty : await l.GetAsync(h.Current().Org);
            return new { templates = individual ? [] : (await m.ListAsync(h.Current().Org)).Select(TemplateView), canChange = h.Current().IsAdmin,
                standard = TemplateView(MinutesTemplate.Standard), fonts = MinutesTemplate.Fonts,
                wordLetterhead = lh.Word is not null, pdfLetterhead = lh.Pdf is not null };
        });
        api.MapPost("/minutes-templates", async (HttpContext h, MinutesTemplateService m, MinutesTemplateInput b) => TemplateView(await m.CreateAsync(h.Current(), b)));
        api.MapPut("/minutes-templates/{id:guid}", async (HttpContext h, MinutesTemplateService m, Guid id, MinutesTemplateInput b) => TemplateView(await m.ChangeAsync(h.Current(), id, b)));
        api.MapDelete("/minutes-templates/{id:guid}", async (HttpContext h, MinutesTemplateService m, Guid id) => { await m.RemoveAsync(h.Current(), id); return Results.NoContent(); });
        api.MapPost("/minutes-templates/{id:guid}/logo", async (HttpContext h, MinutesTemplateService m, Guid id, IFormFile file) =>
        {
            await using var stream = file.OpenReadStream();
            return TemplateView(await m.SetLogoAsync(h.Current(), id, stream));
        }).DisableAntiforgery();
        api.MapDelete("/minutes-templates/{id:guid}/logo", async (HttpContext h, MinutesTemplateService m, Guid id) => TemplateView(await m.RemoveLogoAsync(h.Current(), id)));
        api.MapGet("/minutes-templates/{id:guid}/logo", async (HttpContext h, MinutesTemplateService m, Guid id) =>
        {
            OrganisationOnly(h);
            var t = await m.PickAsync(h.Current().Org, id);
            var bytes = await m.LogoAsync(t) ?? throw new NotFoundException("This template has no logo.");
            return Results.File(bytes, t.LogoType == "png" ? "image/png" : "image/jpeg");
        });
        // A made-up meeting laid out with the template (Guid.Empty = VerbaFlow standard); not recorded as an export.
        api.MapGet("/minutes-templates/{id:guid}/sample", async (HttpContext h, MinutesTemplateService m, Guid id, string? format, bool? download) =>
        {
            if (id != Guid.Empty) OrganisationOnly(h);
            var file = await m.SampleAsync(h.Current(), id, format ?? "pdf");
            return download == true ? Results.File(file.Content, file.ContentType, file.FileName) : Results.File(file.Content, file.ContentType);
        });

        // Each person's own saved voice (Your voice): saved, heard and removed only by them.
        api.MapGet("/voice", async (HttpContext h, VoiceService v) =>
        {
            var me = h.Current();
            var mine = await v.GetAsync(me);
            return Results.Ok(new
            {
                available = v.Available,
                saved = mine is null ? null : new { savedAt = mine.SavedAt, lengthMs = mine.LengthMs },
                peopleSaved = await v.CountInSpaceAsync(me),
                personal = me.Individual,
            });
        });
        api.MapPost("/voice", async (HttpContext h, VoiceService v, IFormFile audio, [Microsoft.AspNetCore.Mvc.FromForm] bool agreed) =>
        {
            await using var stream = audio.OpenReadStream();
            var saved = await v.SaveAsync(h.Current(), agreed, stream, h.RequestAborted);
            return Results.Ok(new { savedAt = saved.SavedAt, lengthMs = saved.LengthMs });
        }).DisableAntiforgery();
        api.MapDelete("/voice", async (HttpContext h, VoiceService v) => { await v.RemoveAsync(h.Current()); return Results.NoContent(); });
        api.MapGet("/voice/audio", async (HttpContext h, VoiceService v) => Results.File(await v.AudioAsync(h.Current()), "audio/wav"));

        // Each person's own letter sign-off; nobody else can see or change it.
        api.MapGet("/signoff", async (HttpContext h, SignOffService s) => SignOffView(await s.GetAsync(h.Current())));
        api.MapPut("/signoff", async (HttpContext h, SignOffService s, SignOffBody b) =>
            SignOffView(await s.SaveAsync(h.Current(), b.On, b.Closing, b.Name, b.Title)));
        api.MapPost("/signoff/picture", async (HttpContext h, SignOffService s, IFormFile file) =>
        {
            await using var stream = file.OpenReadStream();
            return SignOffView(await s.SetPictureAsync(h.Current(), stream));
        }).DisableAntiforgery();
        api.MapDelete("/signoff/picture", async (HttpContext h, SignOffService s) => SignOffView(await s.RemovePictureAsync(h.Current())));
        api.MapGet("/signoff/picture", async (HttpContext h, SignOffService s) =>
        {
            var mine = await s.GetAsync(h.Current());
            var bytes = await s.PictureAsync(mine) ?? throw new NotFoundException("There is no signature picture.");
            return Results.File(bytes, mine.PictureType == "png" ? "image/png" : "image/jpeg");
        });
        api.MapPut("/letterhead/space", async (HttpContext h, LetterheadService l, LetterSpaceBody b) =>
            Results.Ok(await l.SetPdfSpaceAsync(h.Current(), b.TopFirstMm, b.TopNextMm, b.BottomMm, b.SideMm, b.RepeatFirstPage)));

        api.MapGet("/search", (HttpContext h, SearchService s, string? q, string? mode) =>
            s.SearchAsync(h.Current(), q, string.IsNullOrWhiteSpace(mode) ? null : ModeOf(mode)));
        api.MapGet("/items", (HttpContext h, MeetingService s, string? statuses, bool? selfAssigned, string? search, string? mode) =>
        {
            HashSet<ItemStatus>? set = null;
            if (!string.IsNullOrWhiteSpace(statuses))
                set = statuses.Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Select(x => Enum.Parse<ItemStatus>(x, true)).ToHashSet();
            ItemMode? m = string.IsNullOrWhiteSpace(mode) ? null : ModeOf(mode);
            return s.ListAsync(h.Current(), new ListQuery(set, selfAssigned, search, m));
        });
        api.MapGet("/items/{id:guid}", (HttpContext h, MeetingService s, Guid id) => s.GetItemAsync(h.Current(), id));

        // Capture. Audio arrives as multipart so it can be streamed to quarantine rather than held in memory.
        api.MapPost("/items/recordings", async (HttpContext h, MeetingService s, LiveSessions live, BillingService billing, CancellationToken ct) =>
        {
            var f = await h.Request.ReadFormAsync(ct);
            await billing.EnsureServiceAsync(h.Current(), AppServices.Of(ModeOf(f["mode"])));
            // Speech mode: the text heard live goes with the recording; the session ends here.
            LiveUpload? heard = ModeOf(f["mode"]) != ItemMode.Speech ? null : new LiveUpload(
                Guid.TryParse(f["liveSession"], out var sid) ? live.Take(h.Current(), sid, Guid.Empty) : null,
                int.TryParse(f["delayMedianMs"], out var dm) ? dm : null, int.TryParse(f["delayWorstMs"], out var dw) ? dw : null);
            var file = f.Files["audio"] ?? throw new DomainException("No audio was received.");
            var markers = string.IsNullOrWhiteSpace(f["markers"]) ? [] :
                JsonSerializer.Deserialize<List<MarkerInput>>(f["markers"].ToString(), Web) ?? [];
            await using var stream = file.OpenReadStream();
            var id = await s.CreateRecordingAsync(h.Current(), new RecordingUpload(stream, file.FileName, file.ContentType,
                f["name"].ToString(), int.TryParse(f["lengthMs"], out var l) ? l : 0,
                string.IsNullOrEmpty(f["language"]) ? "en" : f["language"].ToString(),
                f["consentNoticeGiven"] == "true", markers, f["spokenLanguages"].ToString(), int.TryParse(f["numSpeakers"], out var ns1) ? ns1 : null,
                ModeOf(f["mode"]), f["clientReference"].ToString(), f["documentType"].ToString(), heard,
                string.IsNullOrWhiteSpace(f["introductions"]) ? null : JsonSerializer.Deserialize<List<Introduction>>(f["introductions"].ToString(), Web)), ct);
            return Results.Ok(new { id });
        }).DisableAntiforgery();

        // Unfinished dictations: save now, carry on later. Nothing is converted to text until finish.
        api.MapPost("/items/drafts", async (HttpContext h, MeetingService s, LiveSessions live, BillingService billing, CancellationToken ct) =>
        {
            var (f, stream, file) = await DraftForm(h, ct);
            await using var _ = stream;
            await billing.EnsureServiceAsync(h.Current(), ModeOf(f["mode"]) == ItemMode.Speech ? AppServices.Speech : AppServices.Dictate);
            var id = await s.SaveDraftAsync(h.Current(), null, new DraftUpload(stream, file.FileName, file.ContentType,
                int.TryParse(f["lengthMs"], out var l) ? l : 0, f["name"].ToString(),
                string.IsNullOrEmpty(f["language"]) ? "en" : f["language"].ToString(), f["spokenLanguages"].ToString(),
                f["clientReference"].ToString(), f["documentType"].ToString(), ModeOf(f["mode"]) == ItemMode.Speech ? ItemMode.Speech : ItemMode.Dictate,
                LiveSoFar(h, live, f, take: false)), ct);
            return Results.Ok(new { id });
        }).DisableAntiforgery();
        api.MapPost("/items/{id:guid}/draft", async (HttpContext h, MeetingService s, LiveSessions live, Guid id, CancellationToken ct) =>
        {
            var (f, stream, file) = await DraftForm(h, ct);
            await using var _ = stream;
            await s.SaveDraftAsync(h.Current(), id, new DraftUpload(stream, file.FileName, file.ContentType, int.TryParse(f["lengthMs"], out var l) ? l : 0,
                Live: LiveSoFar(h, live, f, take: false)), ct);
            return Results.Ok(new { id });
        }).DisableAntiforgery();
        api.MapPost("/items/{id:guid}/draft/finish", async (HttpContext h, MeetingService s, LiveSessions live, Guid id, CancellationToken ct) =>
        {
            var (f, stream, file) = await DraftForm(h, ct);
            await using var _ = stream;
            await s.FinishDraftAsync(h.Current(), id, new DraftUpload(stream, file.FileName, file.ContentType, int.TryParse(f["lengthMs"], out var l) ? l : 0,
                Live: LiveSoFar(h, live, f, take: true)), ct);
            return Results.Ok(new { id });
        }).DisableAntiforgery();

        // The author changes a finished dictation's recording before it is approved; it is converted again.
        api.MapPost("/items/{id:guid}/recording", async (HttpContext h, MeetingService s, Guid id, CancellationToken ct) =>
        {
            var (f, stream, file) = await DraftForm(h, ct);
            await using var _ = stream;
            await s.ChangeRecordingAsync(h.Current(), id, new DraftUpload(stream, file.FileName, file.ContentType, int.TryParse(f["lengthMs"], out var l) ? l : 0),
                f["discardEdits"] == "true", ct);
            return Results.Ok(new { id });
        }).DisableAntiforgery();

        api.MapPost("/items/imports", async (HttpContext h, MeetingService s, BillingService billing, CancellationToken ct) =>
        {
            var f = await h.Request.ReadFormAsync(ct);
            await billing.EnsureServiceAsync(h.Current(), AppServices.Of(ModeOf(f["mode"])));
            var file = f.Files["file"] ?? throw new DomainException("No file was received.");
            await using var stream = file.OpenReadStream();
            var id = await s.ImportAsync(h.Current(), new ImportUpload(stream, file.FileName, file.ContentType,
                string.IsNullOrWhiteSpace(f["name"]) ? null : f["name"].ToString(),
                int.TryParse(f["lengthMs"], out var l) ? l : 0,
                string.IsNullOrEmpty(f["language"]) ? "en" : f["language"].ToString(),
                f["rightsConfirmed"] == "true", f["sourceNote"].ToString(), f["spokenLanguages"].ToString(), int.TryParse(f["numSpeakers"], out var ns2) ? ns2 : null,
                ModeOf(f["mode"]), f["clientReference"].ToString(), f["documentType"].ToString()), ct);
            return Results.Ok(new { id });
        }).DisableAntiforgery();

        api.MapPost("/items/{id:guid}/rerun", async (HttpContext h, MeetingService s, Guid id, RerunRequest? body) => { await s.RerunAsync(h.Current(), id, body?.NumSpeakers, body?.SpokenLanguages, body?.DiscardEdits ?? false, body?.Method, body?.Audio, body?.DictationService, body?.SpeechModel); return Results.NoContent(); });
        api.MapPost("/items/{id:guid}/retry", async (HttpContext h, MeetingService s, Guid id, RetryRequest? body) => { await s.RetryAsync(h.Current(), id, body?.SpokenLanguages); return Results.NoContent(); });

        api.MapPut("/items/{id:guid}/details", async (HttpContext h, MeetingService s, Guid id, DetailsUpdate d) =>
        { await s.UpdateDetailsAsync(h.Current(), id, d); return Results.NoContent(); });
        api.MapPost("/items/{id:guid}/assign", async (HttpContext h, MeetingService s, Guid id, AssignBody b) =>
        { await s.AssignAsync(h.Current(), id, b.UserId, b.Reason, b.DueDate); return Results.NoContent(); });
        api.MapPut("/items/{id:guid}/due", async (HttpContext h, MeetingService s, Guid id, DueDateBody b) =>
        { await s.SetDueDateAsync(h.Current(), id, b.DueDate); return Results.NoContent(); });
        api.MapPost("/items/bulk", (HttpContext h, BulkActions b, BulkBody body) => b.RunAsync(h.Current(), body.Action, body.Ids, body.UserId, body.Reason, body.DueDate));
        api.MapPost("/items/{id:guid}/accept", async (HttpContext h, MeetingService s, Guid id) =>
        { await s.AcceptAsync(h.Current(), id); return Results.NoContent(); });
        api.MapPost("/items/{id:guid}/return", async (HttpContext h, MeetingService s, Guid id) =>
        { await s.ReturnAsync(h.Current(), id); return Results.NoContent(); });
        api.MapPost("/items/{id:guid}/approve", async (HttpContext h, MeetingService s, Guid id) =>
        { await s.ApproveAsync(h.Current(), id); return Results.NoContent(); });

        api.MapPost("/items/{id:guid}/reopen", async (HttpContext h, MeetingService s, Guid id, ReasonBody b) =>
            Results.Ok(new { id = await s.RequestReopenAsync(h.Current(), id, b.Reason) }));
        api.MapGet("/reopen", (HttpContext h, MeetingService s) => s.ListReopenRequestsAsync(h.Current()));
        api.MapPost("/items/{id:guid}/delete", async (HttpContext h, MeetingService s, Guid id, ReasonBody b) =>
        { await s.DeleteAsync(h.Current(), id, b.Reason); return Results.NoContent(); });
        api.MapPost("/items/{id:guid}/delete-request", async (HttpContext h, MeetingService s, Guid id, ReasonBody b) =>
            Results.Ok(new { id = await s.RequestDeleteAsync(h.Current(), id, b.Reason) }));
        api.MapGet("/delete-requests", (HttpContext h, MeetingService s) => s.ListDeleteRequestsAsync(h.Current()));
        api.MapPost("/delete-requests/{id:guid}/approve", async (HttpContext h, MeetingService s, Guid id) =>
            Results.Ok(new { deleted = await s.ApproveDeleteAsync(h.Current(), id) }));
        api.MapPost("/delete-requests/{id:guid}/reject", async (HttpContext h, MeetingService s, Guid id, ReasonBody b) =>
        { await s.RejectDeleteAsync(h.Current(), id, b.Reason); return Results.NoContent(); });
        api.MapPost("/reopen/{id:guid}/approve", async (HttpContext h, MeetingService s, Guid id) =>
            Results.Ok(new { newItemId = await s.ApproveReopenAsync(h.Current(), id) }));
        api.MapPost("/reopen/{id:guid}/reject", async (HttpContext h, MeetingService s, Guid id, ReasonBody b) =>
        { await s.RejectReopenAsync(h.Current(), id, b.Reason); return Results.NoContent(); });

        api.MapGet("/items/{id:guid}/transcript", (HttpContext h, MeetingService s, Guid id, int? version) =>
            s.GetTranscriptAsync(h.Current(), id, version));
        api.MapPost("/items/{id:guid}/segments/{segId:guid}/join", async (HttpContext h, MeetingService s, Guid id, Guid segId) =>
        { await s.JoinParagraphAsync(h.Current(), id, segId); return Results.NoContent(); });
        api.MapPost("/items/{id:guid}/segments/{segId:guid}/merge", async (HttpContext h, MeetingService s, Guid id, Guid segId) =>
        { await s.MergeSegmentAsync(h.Current(), id, segId); return Results.NoContent(); });
        api.MapPost("/items/{id:guid}/segments/{segId:guid}/speaker", async (HttpContext h, MeetingService s, Guid id, Guid segId, GiveWordsBody b) =>
            Results.Ok(new { boxes = await s.GiveToSpeakerAsync(h.Current(), id, segId, b.FromWord, b.ToWord, b.SpeakerId, b.NewSpeaker) }));
        api.MapPost("/items/{id:guid}/replace", async (HttpContext h, MeetingService s, Guid id, ReplaceBody b) =>
        {
            var (passages, changes) = await s.ReplaceEverywhereAsync(h.Current(), id, b.From ?? "", b.To ?? "");
            return Results.Ok(new { passages, changes });
        });
        api.MapPut("/items/{id:guid}/segments/{segId:guid}", async (HttpContext h, MeetingService s, Guid id, Guid segId, TextBody b) =>
        { await s.EditSegmentAsync(h.Current(), id, segId, b.Text); return Results.NoContent(); });
        // Check grammar: suggestions only; each accepted change is saved as a tracked edit.
        api.MapPost("/items/{id:guid}/grammar", (HttpContext h, GrammarService g, Guid id, CancellationToken ct) => g.CheckAsync(h.Current(), id, ct));
        api.MapPost("/items/{id:guid}/grammar/apply", async (HttpContext h, GrammarService g, Guid id, GrammarApplyBody b) =>
        {
            var (segmentId, text) = await g.ApplyAsync(h.Current(), id, b.SegmentId, b.Expected ?? "", b.Text ?? "");
            return Results.Ok(new { segmentId, text });
        });
        // Machine translations: a copy to read and export; the recording itself never changes.
        api.MapGet("/items/{id:guid}/simpler", (HttpContext h, ReadingSupportService r, Guid id) => r.SimplerAsync(h.Current(), id));
        api.MapPost("/items/{id:guid}/simpler", (HttpContext h, ReadingSupportService r, Guid id, CancellationToken ct) => r.MakeSimplerAsync(h.Current(), id, ct));
        api.MapGet("/items/{id:guid}/translations", (HttpContext h, TranslationService t, Guid id) => t.ListAsync(h.Current(), id));
        api.MapPost("/items/{id:guid}/translations", (HttpContext h, TranslationService t, Guid id, TranslateBody b, CancellationToken ct) =>
            t.TranslateAsync(h.Current(), id, b.Language, ct));
        api.MapGet("/items/{id:guid}/translations/{lang}", (HttpContext h, TranslationService t, Guid id, string lang) => t.GetAsync(h.Current(), id, lang));
        api.MapDelete("/items/{id:guid}/translations/{lang}", async (HttpContext h, TranslationService t, Guid id, string lang) =>
        { await t.RemoveAsync(h.Current(), id, lang); return Results.NoContent(); });
        api.MapPut("/items/{id:guid}/speakers/{spId:guid}", async (HttpContext h, MeetingService s, Guid id, Guid spId, NameBody b) =>
        { await s.RenameSpeakerAsync(h.Current(), id, spId, b.Name); return Results.NoContent(); });
        api.MapPost("/items/{id:guid}/versions/{no:int}/restore", async (HttpContext h, MeetingService s, Guid id, int no) =>
        { await s.RestoreVersionAsync(h.Current(), id, no); return Results.NoContent(); });
        api.MapPost("/items/{id:guid}/undo", async (HttpContext h, MeetingService s, Guid id) =>
        { await s.UndoAsync(h.Current(), id); return Results.NoContent(); });
        api.MapPost("/items/{id:guid}/redo", async (HttpContext h, MeetingService s, Guid id) =>
        { await s.RedoAsync(h.Current(), id); return Results.NoContent(); });
        api.MapGet("/items/{id:guid}/outputs", (HttpContext h, MeetingService s, Guid id) => s.GetOutputsAsync(h.Current(), id));
        api.MapPost("/items/{id:guid}/outputs/regenerate", async (HttpContext h, MeetingService s, Guid id, CancellationToken ct) =>
        { await s.RegenerateOutputsAsync(h.Current(), id, ct); return Results.NoContent(); });

        // Playback needs only Read; download is the separate ExportAudio right. Range requests let the player seek.
        api.MapGet("/items/{id:guid}/audio", async (HttpContext h, MeetingService s, Guid id, bool? download) =>
        {
            var audio = await s.OpenAudioAsync(h.Current(), id, download == true);
            h.Response.RegisterForDisposeAsync(audio);
            return Results.Stream(audio.Content, audio.ContentType, download == true ? audio.FileName : null, enableRangeProcessing: true);
        });

        // Minutes as Word or PDF. The file's fingerprint is recorded, so a copy can be checked later for changes.
        // preview=true shows the file in the browser instead of saving it; parts=summary,minutes,actions,transcript,tone picks what goes in.
        api.MapGet("/items/{id:guid}/export", async (HttpContext h, ExportService s, Guid id, string? format, bool? preview, string? parts, string? purpose, string? template, string? translation) =>
        {
            var why = preview == true ? "preview" : purpose == "share" ? "share" : "download";
            var file = await s.ExportAsync(h.Current(), id, format ?? "pdf", why, parts, template, translation);
            return preview == true ? Results.File(file.Content, file.ContentType) : Results.File(file.Content, file.ContentType, file.FileName);
        });
        // A new, unsent email (.eml) with the file attached, to open in the person's own email program.
        api.MapGet("/items/{id:guid}/export/draft", async (HttpContext h, ExportService s, Guid id, string? format, string? parts, string? template, string? translation, bool? recording) =>
        {
            var file = await s.DraftAsync(h.Current(), id, format ?? "pdf", parts, template, translation, recording == true);
            return Results.File(file.Content, file.ContentType, file.FileName);
        });
        api.MapPost("/items/{id:guid}/export/email", async (HttpContext h, ExportService s, Guid id, EmailBody b, CancellationToken ct) =>
            new { message = await s.EmailAsync(h.Current(), id, b.Format ?? "pdf", b.To ?? "", b.Note, ct, b.Parts, b.Template, b.Translation, b.Recording) });
        // Links that let people outside VerbaFlow watch or download the recording: the ones made so far, and stopping one.
        api.MapGet("/items/{id:guid}/shares", async (HttpContext h, RecordingShares r, Guid id) =>
            new { links = await r.ListAsync(h.Current(), id), days = r.Days, onlyThisComputer = r.OnlyThisComputer });
        api.MapPost("/items/{id:guid}/shares/{shareId:guid}/stop", async (HttpContext h, RecordingShares r, Guid id, Guid shareId) =>
        { await r.StopAsync(h.Current(), id, shareId); return Results.NoContent(); });
        // Outlook drafts: the file goes into the person's own Drafts folder, made as them through Microsoft Graph.
        api.MapGet("/mail-drafts", (HttpContext h, ExportService s) => s.OwnDrafts(h.Current()) is var own
            ? new { available = s.CanDraftInOutlook(h.Current(), BearerToken(h)), outlookOwn = own.Outlook, gmail = own.Gmail } : null);
        // Outlook.com and Gmail drafts: the person's own browser gets the mail permission and sends it here once.
        api.MapPost("/items/{id:guid}/export/own-draft", async (HttpContext h, ExportService s, Guid id, OwnDraftBody b, CancellationToken ct) =>
        {
            var d = await s.OwnDraftAsync(h.Current(), b.Service ?? "", b.MailToken, id, b.Format ?? "pdf", b.Parts, b.Template, b.Translation, ct, b.Recording);
            return new { webLink = d.WebLink };
        });
        api.MapPost("/items/{id:guid}/export/outlook", async (HttpContext h, ExportService s, Guid id, EmailBody b, CancellationToken ct) =>
        {
            var d = await s.OutlookDraftAsync(h.Current(), BearerToken(h), id, b.Format ?? "pdf", b.Parts, b.Template, b.Translation, ct, b.Recording);
            return new { webLink = d.WebLink };
        });
        api.MapPost("/items/{id:guid}/export/check", async (HttpContext h, ExportService s, Guid id, CancellationToken ct) =>
        {
            var f = await h.Request.ReadFormAsync(ct);
            var file = f.Files["file"] ?? throw new DomainException("No file was received.");
            await using var stream = file.OpenReadStream();
            return await s.CheckAsync(h.Current(), id, stream);
        }).DisableAntiforgery();

        api.MapGet("/items/{id:guid}/audit", (HttpContext h, MeetingService s, Guid id) => s.GetAuditAsync(h.Current(), id));
        api.MapGet("/audit/verify", (HttpContext h, MeetingService s) => s.VerifyAuditAsync(h.Current()));
    }
}
