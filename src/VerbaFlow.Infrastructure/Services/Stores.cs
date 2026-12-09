using VerbaFlow.Core.Domain;
using VerbaFlow.Core.Providers;
using VerbaFlow.Core.Transcripts;
using VerbaFlow.Infrastructure.Media;
using VerbaFlow.Infrastructure.Persistence;

namespace VerbaFlow.Infrastructure.Services;

public sealed record StoredOutputs(Guid ItemId, AiOutputs Outputs);

/// <summary>All the stores the application services use, built once.</summary>
public sealed class Stores
{
    public DocTable<User> Users { get; }
    public DocTable<Item> Items { get; }
    public DocTable<Transcript> Transcripts { get; }
    public DocTable<StoredOutputs> Outputs { get; }
    public DocTable<ReopenRequest> Reopen { get; }
    public DocTable<DeleteRequest> Deletes { get; }
    public DocTable<MediaAsset> MediaAssets { get; }
    public DocTable<VocabularyTerm> Vocabulary { get; }
    public DocTable<SavedText> SavedText { get; }
    public DocTable<Letterhead> Letterhead { get; }
    /// <summary>Uploaded letterhead files, each kept under its fingerprint.</summary>
    public string LetterheadRoot { get; }
    /// <summary>Each person's letter sign-off (closing, name, title, signature picture), by user id.</summary>
    public DocTable<SignOff> SignOffs { get; }
    /// <summary>Signature pictures, each kept under its fingerprint.</summary>
    public string SignatureRoot { get; }
    public DocTable<SupportError> SupportErrors { get; }
    public DocTable<Export.ExportRecord> Exports { get; }
    /// <summary>Speech mode: the text heard live while the person spoke, kept with the item it was saved as.</summary>
    public DocTable<LiveTranscript> LiveText { get; }
    /// <summary>Widget: facts about each use (site, times, outcome), never text or audio.</summary>
    public DocTable<WidgetSession> WidgetSessions { get; }
    public DocTable<WidgetPolicy> WidgetPolicy { get; }
    /// <summary>Meet: the note-takers booked for online meetings.</summary>
    public DocTable<NoteTaker> NoteTakers { get; }
    /// <summary>Meet: who the meeting platform said was speaking when, by the item whose recording it is.</summary>
    public DocTable<MeetingSpeakers> MeetingSpeakers { get; }
    /// <summary>Meet: each person's own audio of an online meeting (stored files), by the item whose recording it is.</summary>
    public DocTable<MeetingVoices> MeetingVoices { get; }
    /// <summary>Meet: each person's connected calendar, by their user id.</summary>
    public DocTable<CalendarSettings> CalendarSettings { get; }
    /// <summary>Meet: each person's on/off choice and booking for a meeting in their calendar.</summary>
    public DocTable<CalendarChoice> CalendarChoices { get; }
    /// <summary>The organisation's retention rules (one record, RetentionPolicy.Id).</summary>
    /// <summary>Departments (teams), whose members can open each other's recordings.</summary>
    public DocTable<Department> Departments { get; }

    /// <summary>Minutes templates (how exported meeting minutes look) and the folder their logos are kept in.</summary>
    public DocTable<MinutesTemplate> MinutesTemplates { get; }
    public DocTable<Notification> Notifications { get; }
    public DocTable<NotificationSettings> NotificationSettings { get; }
    public DocTable<NotificationState> NotificationState { get; }
    public string TemplateLogoRoot { get; }
    public DocTable<RetentionPolicy> Retention { get; }
    /// <summary>Recordings administrators have put on hold, by chain id: the retention rules never delete them.</summary>
    public DocTable<RetentionHold> RetentionHolds { get; }
    /// <summary>Recordings whose sound or video the retention rules removed (text kept), by the item whose media it was.</summary>
    public DocTable<RecordingRemoval> RecordingRemovals { get; }
    /// <summary>Files attached to recordings (agenda, papers), by attachment id.</summary>
    public DocTable<Attachment> Attachments { get; }
    /// <summary>Notes left on recordings for the people working on them, by note id.</summary>
    public DocTable<ItemNote> Notes { get; }
    /// <summary>Comments on words of a transcript or dictation, by comment id.</summary>
    public DocTable<TextComment> Comments { get; }
    /// <summary>Machine translations of a recording's text, by translation id.</summary>
    public DocTable<Translation> Translations { get; }
    /// <summary>Personal accounts' plans (free or paid), by user id.</summary>
    public DocTable<PlanRecord> Plans { get; }
    /// <summary>Minutes of speech turned into text, one record per person per month.</summary>
    public DocTable<UsageMonth> Usage { get; }
    public DocTable<Organisation> Organisations { get; }
    public DocTable<StudentCheck> StudentChecks { get; }
    /// <summary>People's saved voices (Your voice), by user id, and the folder their samples are kept in.</summary>
    public DocTable<VoiceProfile> VoiceProfiles { get; }
    public DocTable<ReadingSupport> ReadingSupport { get; }
    public DocTable<SimplerWording> SimplerWording { get; }
    /// <summary>Links to watch or download a recording, sent to people outside VerbaFlow.</summary>
    public DocTable<RecordingShare> RecordingShares { get; }
    public string VoiceRoot { get; }
    public AuditLog Audit { get; }
    public FileMediaStore Media { get; }

    public Stores(Database db, string mediaRoot, TimeProvider clock)
    {
        Users = new(db, "doc_users");
        Items = new(db, "doc_items");
        Transcripts = new(db, "doc_transcripts");
        Outputs = new(db, "doc_outputs");
        Reopen = new(db, "doc_reopen");
        Deletes = new(db, "doc_delete_requests");
        MediaAssets = new(db, "doc_media");
        Vocabulary = new(db, "doc_vocabulary");
        SavedText = new(db, "doc_saved_text");
        Letterhead = new(db, "doc_letterhead");
        LetterheadRoot = Path.Combine(mediaRoot, "letterhead");
        SignOffs = new(db, "doc_signoffs");
        SignatureRoot = Path.Combine(mediaRoot, "signatures");
        SupportErrors = new(db, "doc_support_errors");
        Exports = new(db, "doc_exports");
        LiveText = new(db, "doc_live_text");
        WidgetSessions = new(db, "doc_widget_sessions");
        WidgetPolicy = new(db, "doc_widget_policy");
        NoteTakers = new(db, "doc_note_takers");
        MeetingSpeakers = new(db, "doc_meeting_speakers");
        MeetingVoices = new(db, "doc_meeting_voices");
        CalendarSettings = new(db, "doc_calendar_settings");
        CalendarChoices = new(db, "doc_calendar_choices");
        Departments = new(db, "doc_departments");
        MinutesTemplates = new(db, "doc_minutes_templates");
        Notifications = new(db, "doc_notifications");
        NotificationSettings = new(db, "doc_notification_settings");
        NotificationState = new(db, "doc_notification_state");
        TemplateLogoRoot = Path.Combine(mediaRoot, "template-logos");
        Retention = new(db, "doc_retention");
        RetentionHolds = new(db, "doc_retention_holds");
        RecordingRemovals = new(db, "doc_recording_removals");
        Attachments = new(db, "doc_attachments");
        Notes = new(db, "doc_item_notes");
        Comments = new(db, "doc_text_comments");
        Translations = new(db, "doc_translations");
        Plans = new(db, "doc_plans");
        Usage = new(db, "doc_usage");
        Organisations = new(db, "doc_organisations");
        StudentChecks = new(db, "doc_student_checks");
        VoiceProfiles = new(db, "doc_voice_profiles");
        ReadingSupport = new(db, "doc_reading_support");
        SimplerWording = new(db, "doc_simpler_wording");
        RecordingShares = new(db, "doc_recording_shares");
        VoiceRoot = Path.Combine(mediaRoot, "voices");
        Audit = new(db, clock);
        Media = new(mediaRoot, MediaAssets, clock);
    }

    public async Task<Item> RequireItemAsync(Guid id) =>
        await Items.GetAsync(id) ?? throw new NotFoundException("That item does not exist.");

    public async Task<User> RequireUserAsync(Guid id) =>
        await Users.GetAsync(id) ?? throw new NotFoundException("That user does not exist.");
}
