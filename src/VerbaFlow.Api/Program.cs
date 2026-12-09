using Microsoft.AspNetCore.DataProtection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.Features;
using VerbaFlow.Core.Domain;
using VerbaFlow.Infrastructure.Persistence;
using VerbaFlow.Infrastructure.Services;
using VerbaFlow.Infrastructure.StandIns;
using VerbaFlow.Core.Providers;
using VerbaFlow.Api;

var builder = WebApplication.CreateBuilder(args);
var dataDir = builder.Configuration["VerbaFlow:DataDir"] ?? Path.Combine(builder.Environment.ContentRootPath, "data");
Directory.CreateDirectory(dataDir);
var policy = new PlatformPolicy(builder.Configuration.GetValue("VerbaFlow:MaxUploadBytes", 500L * 1024 * 1024),
    builder.Configuration.GetValue("VerbaFlow:BlockSelfApproval", false));

builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
});
builder.Services.Configure<FormOptions>(o => o.MultipartBodyLengthLimit = policy.MaxUploadBytes + 1024 * 1024);
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = policy.MaxUploadBytes + 1024 * 1024);

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(policy);
// Online: PostgreSQL (Database:ConnectionString). On one computer: a SQLite file in the data folder.
var pgConnection = builder.Configuration["Database:ConnectionString"];
Database database = string.IsNullOrWhiteSpace(pgConnection)
    ? new SqliteDatabase(Path.Combine(dataDir, "verbaflow.db"))
    : new PostgresDatabase(pgConnection);
builder.Services.AddSingleton(database);
builder.Services.AddSingleton(sp => new Stores(sp.GetRequiredService<Database>(), Path.Combine(dataDir, "media"), sp.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton<ProcessingQueue>();
// Stand-ins: swapped for Azure services behind these same interfaces.
var speech = new VerbaFlow.Infrastructure.Azure.AzureSpeechOptions(
    builder.Configuration["Speech:Endpoint"] ?? "", builder.Configuration["Speech:Key"] ?? "");
if (speech.IsConfigured)
{
    builder.Services.AddSingleton(speech);
    builder.Services.AddHttpClient<VerbaFlow.Infrastructure.Azure.AzureSpeechService>(c => c.Timeout = TimeSpan.FromMinutes(30));
}
else builder.Services.AddSingleton<StandInSpeechService>();
var openAi = new VerbaFlow.Infrastructure.Azure.AzureOpenAiOptions(builder.Configuration["OpenAI:Endpoint"] ?? "",
    builder.Configuration["OpenAI:Key"] ?? "", builder.Configuration["OpenAI:Deployment"] ?? "");
if (openAi.IsConfigured)
{
    builder.Services.AddSingleton(openAi);
    builder.Services.AddHttpClient<IAiOutputService, VerbaFlow.Infrastructure.Azure.AzureOpenAiOutputService>(c => c.Timeout = TimeSpan.FromMinutes(10));
}
else builder.Services.AddSingleton<IAiOutputService, StandInAiOutputService>();
if (openAi.IsConfigured) builder.Services.AddHttpClient<IGrammarChecker, VerbaFlow.Infrastructure.Azure.AzureOpenAiGrammarChecker>(c => c.Timeout = TimeSpan.FromMinutes(5));
else builder.Services.AddSingleton<IGrammarChecker, StandInGrammarChecker>();
builder.Services.AddSingleton<GrammarService>();
if (openAi.IsConfigured) builder.Services.AddHttpClient<ITranslator, VerbaFlow.Infrastructure.Azure.AzureOpenAiTranslator>(c => c.Timeout = TimeSpan.FromMinutes(10));
else builder.Services.AddSingleton<ITranslator, StandInTranslator>();
builder.Services.AddSingleton<TranslationService>();
if (openAi.IsConfigured) builder.Services.AddHttpClient<IEasyReader, VerbaFlow.Infrastructure.Azure.AzureOpenAiEasyReader>(c => c.Timeout = TimeSpan.FromMinutes(5));
else builder.Services.AddSingleton<IEasyReader, StandInEasyReader>();
builder.Services.AddSingleton<ReadingSupportService>();
builder.Services.AddSingleton<WidgetService>();
builder.Services.AddSingleton<IMalwareScanner, StandInMalwareScanner>();
var emailOptions = new VerbaFlow.Infrastructure.Azure.AzureEmailOptions(builder.Configuration["Email:ConnectionString"] ?? "", builder.Configuration["Email:Sender"] ?? "");
var outbox = Path.Combine(dataDir, "outbox");
if (emailOptions.IsConfigured) builder.Services.AddSingleton<IEmailSender>(new VerbaFlow.Infrastructure.Azure.AzureEmailSender(emailOptions));
else builder.Services.AddSingleton<IEmailSender>(new StandInEmailSender(outbox));
var ffmpegPath = builder.Configuration["Audio:FfmpegPath"];
var ffmpegFound = await VerbaFlow.Infrastructure.Services.FfmpegAudioEnhancer.IsAvailableAsync(ffmpegPath);
// Google Speech-to-Text for the South African languages Azure does not have. On when GoogleSpeech:Project is set, a
// Google credentials file is found (gcloud auth application-default login, or GoogleSpeech:CredentialsFile) and ffmpeg is there.
string? googleProblem = null;
VerbaFlow.Infrastructure.Google.GoogleSpeechOptions? googleSpeech = null;
var googleProject = builder.Configuration["GoogleSpeech:Project"];
if (!string.IsNullOrWhiteSpace(googleProject))
{
    var file = VerbaFlow.Infrastructure.Google.GoogleCredentials.FindFile(builder.Configuration["GoogleSpeech:CredentialsFile"]);
    if (!ffmpegFound) googleProblem = "ffmpeg is not installed";
    else if (file is null || !File.Exists(file)) googleProblem = "no Google credentials file was found (run gcloud auth application-default login)";
    else
    {
        try
        {
            googleSpeech = new(googleProject.Trim(), builder.Configuration["GoogleSpeech:Location"] is { Length: > 0 } loc ? loc.Trim() : "eu",
                VerbaFlow.Infrastructure.Google.GoogleCredentials.Load(file));
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException) { googleProblem = ex.Message; }
    }
}
if (googleSpeech is not null)
    builder.Services.AddHttpClient("google-speech", c => c.Timeout = TimeSpan.FromMinutes(5));
// Without Azure either (everything stand-in), the stand-in also stands in for Google, so the whole flow can be tried.
builder.Services.AddSingleton(new VerbaFlow.Infrastructure.Services.SpeechLanguages(googleSpeech is not null || !speech.IsConfigured));
// When every try of a full-size upload to Azure drops, a much smaller compressed copy is sent instead (needs ffmpeg).
VerbaFlow.Infrastructure.Azure.AzureSpeechService WithShrink(VerbaFlow.Infrastructure.Azure.AzureSpeechService s)
{
    if (ffmpegFound) s.Shrink = (a, ct) => VerbaFlow.Infrastructure.Services.FfmpegAudioEnhancer.CompressAsync(ffmpegPath, a, ct);
    return s;
}
// Recordings in several languages are sent in short pieces so each piece gets its own language (needs ffmpeg).
builder.Services.AddTransient<ISpeechService>(sp =>
{
    ISpeechService basic = speech.IsConfigured ? WithShrink(sp.GetRequiredService<VerbaFlow.Infrastructure.Azure.AzureSpeechService>()) : sp.GetRequiredService<StandInSpeechService>();
    ISpeechService azure = ffmpegFound ? new VerbaFlow.Infrastructure.Services.LanguagePerPieceSpeech(basic, ffmpegPath) : basic;
    ISpeechService? google = googleSpeech is not null
        ? new VerbaFlow.Infrastructure.Google.GoogleSpeechService(sp.GetRequiredService<IHttpClientFactory>().CreateClient("google-speech"), googleSpeech, ffmpegPath)
        : speech.IsConfigured ? null : basic;
    return new VerbaFlow.Infrastructure.Services.SpeechRouter(azure, google);
});
if (ffmpegFound) builder.Services.AddSingleton<IAudioEnhancer>(_ => new VerbaFlow.Infrastructure.Services.FfmpegAudioEnhancer(ffmpegPath));
else builder.Services.AddSingleton<IAudioEnhancer, StandInAudioEnhancer>();
// Local speaker separation needs ffmpeg to read audio. Models are downloaded once into the data folder.
var diarizationOn = ffmpegFound && !string.Equals(builder.Configuration["Diarization:Enabled"], "false", StringComparison.OrdinalIgnoreCase);
if (diarizationOn)
{
    var diar = new VerbaFlow.Infrastructure.Services.DiarizationOptions(Path.Combine(dataDir, "models"), ffmpegPath,
        float.TryParse(builder.Configuration["Diarization:Threshold"], System.Globalization.CultureInfo.InvariantCulture, out var th) ? th : 0.8f,
        int.TryParse(builder.Configuration["Diarization:NumSpeakers"], out var ns) ? ns : -1,
        builder.Configuration["Diarization:EmbeddingModel"] is { Length: > 0 } em ? em : "titanet-small",
        string.Equals(builder.Configuration["Diarization:Audio"], "original", StringComparison.OrdinalIgnoreCase),
        float.TryParse(builder.Configuration["Diarization:MinSpeakerSeconds"], System.Globalization.CultureInfo.InvariantCulture, out var minSec) ? minSec : 8f,
        string.Equals(builder.Configuration["Diarization:Method"], "windowed", StringComparison.OrdinalIgnoreCase) ? "windowed" : "standard");
    builder.Services.AddSingleton(diar);
    builder.Services.AddHttpClient<VerbaFlow.Infrastructure.Services.SherpaSpeakerDiarizer>(c => c.Timeout = TimeSpan.FromMinutes(15));
    builder.Services.AddSingleton<ISpeakerDiarizer>(sp => sp.GetRequiredService<VerbaFlow.Infrastructure.Services.SherpaSpeakerDiarizer>());
}
builder.Services.AddSingleton<VerbaFlow.Infrastructure.Services.FailureReporter>();
builder.Services.AddSingleton<MeetingService>();
builder.Services.AddSingleton(sp => new VoiceService(sp.GetRequiredService<Stores>(), sp.GetRequiredService<TimeProvider>(), sp.GetService<ISpeakerDiarizer>()));
builder.Services.AddSingleton<AccountService>();
// Exported PDFs are signed: with the organisation's certificate in Azure Key Vault (Signing:KeyVaultUrl and
// Signing:KeyVaultCertificate), in a .pfx file (Signing:CertificatePath and Signing:CertificatePassword) or, until there is
// one, a test certificate made in the data folder. Signing:ChainPath adds the seller's chain file. The signing time is
// confirmed by a timestamp service (Signing:TimestampUrl, DigiCert's free one unless set; empty = none). Signing:Enabled=false
// switches it off. See docs/signed-exports.md.
VerbaFlow.Infrastructure.Export.PdfSigner? pdfSigner = null;
string? signingProblem = null;
if (builder.Configuration.GetValue("Signing:Enabled", true))
{
    try
    {
        var stampAt = builder.Configuration["Signing:TimestampUrl"] ?? VerbaFlow.Infrastructure.Export.Timestamper.Default;
        var timestamps = string.IsNullOrWhiteSpace(stampAt) ? null
            : new VerbaFlow.Infrastructure.Export.Timestamper(new HttpClient(), new Uri(stampAt));
        var chainPath = builder.Configuration["Signing:ChainPath"];
        var others = string.IsNullOrWhiteSpace(chainPath) ? null : VerbaFlow.Infrastructure.Export.PdfSigner.LoadChainFile(chainPath);
        var vault = builder.Configuration["Signing:KeyVaultUrl"];
        if (!string.IsNullOrWhiteSpace(vault))
        {
            // Online: the app's managed identity. On a computer: the app registration's secret when set, else az login.
            Azure.Core.TokenCredential credential = !string.IsNullOrWhiteSpace(builder.Configuration["Entra:ClientSecret"])
                && !string.IsNullOrWhiteSpace(builder.Configuration["Entra:TenantId"]) && !string.IsNullOrWhiteSpace(builder.Configuration["Entra:ClientId"])
                ? new Azure.Identity.ClientSecretCredential(builder.Configuration["Entra:TenantId"], builder.Configuration["Entra:ClientId"],
                    builder.Configuration["Entra:ClientSecret"])
                : new Azure.Identity.DefaultAzureCredential();
            pdfSigner = VerbaFlow.Infrastructure.Export.KeyVaultRsa.Signer(new Uri(vault),
                builder.Configuration["Signing:KeyVaultCertificate"] ?? throw new InvalidOperationException("Set Signing:KeyVaultCertificate too."),
                credential, others, timestamps);
        }
        else pdfSigner = VerbaFlow.Infrastructure.Export.PdfSigner.Create(builder.Configuration["Signing:CertificatePath"],
            builder.Configuration["Signing:CertificatePassword"], Path.Combine(dataDir, "keys"), timestamps, others);
        // Long-term proof (PAdES B-LT): certificate checks stored in the PDF so it can be checked years later, offline.
        if (builder.Configuration.GetValue("Signing:LongTermProof", true))
            pdfSigner.LongTerm = new VerbaFlow.Infrastructure.Export.LongTermProof(new HttpClient());
        builder.Services.AddSingleton(pdfSigner);
    }
    catch (Exception ex) { signingProblem = ex.Message; }
}
builder.Services.AddSingleton<VerbaFlow.Infrastructure.Export.ExportService>();
builder.Services.AddSingleton<VocabularyService>();
builder.Services.AddSingleton<SavedTextService>();
builder.Services.AddSingleton<DepartmentService>();
builder.Services.AddSingleton<MinutesTemplateService>();
builder.Services.AddSingleton<SearchService>();
builder.Services.AddSingleton<LetterheadService>();
// The organisations using VerbaFlow: the first one (Organisation:Name, directory Entra:TenantId) and those support adds.
builder.Services.AddSingleton(sp => new OrganisationService(sp.GetRequiredService<Stores>(), sp.GetRequiredService<TimeProvider>(),
    builder.Configuration["Organisation:Name"]?.Trim() is { Length: > 0 } orgName ? orgName : "Your organisation", builder.Configuration["Entra:TenantId"]?.Trim()));
builder.Services.AddSingleton<SignOffService>();
// Dictations go word for word through the Speech SDK when Azure Speech and ffmpeg are both there.
if (speech.IsConfigured && ffmpegFound)
    builder.Services.AddSingleton<IDictationSpeech>(_ => new VerbaFlow.Infrastructure.Azure.AzureWordForWordSpeech(speech, ffmpegPath));
// Speech mode: live text as the person speaks, through Azure AI Speech real-time recognition when it is set up.
if (speech.IsConfigured) builder.Services.AddSingleton<ILiveSpeech>(_ => new VerbaFlow.Infrastructure.Azure.AzureLiveSpeech(speech));
else builder.Services.AddSingleton<ILiveSpeech, VerbaFlow.Infrastructure.StandIns.StandInLiveSpeech>();
// Billing: plans and fair use. Personal accounts pay by card through Stripe (Stripe:SecretKey, Stripe:WebhookSecret, each plan's
// Billing:Plans:<id>:StripePriceId), else a pretend payment page. The organisation is invoiced monthly: its plan is set in
// settings (Billing:OrganisationPlan, Billing:OrganisationCustomerId) or by VerbaFlow support, and its minutes are passed to
// Stripe's meter (Stripe:MeterEventName) for the next invoice. Billing:Enabled=false switches the limits and counting off.
var plans = Plans.With(k => builder.Configuration[k]);
var stripe = new VerbaFlow.Infrastructure.Billing.StripeOptions(builder.Configuration["Stripe:SecretKey"] ?? "", builder.Configuration["Stripe:WebhookSecret"] ?? "");
var meterEvent = (builder.Configuration["Stripe:MeterEventName"] ?? "").Trim();
var billingOn = builder.Configuration.GetValue("Billing:Enabled", true);
builder.Services.AddSingleton(plans);
if (stripe.IsConfigured)
{
    builder.Services.AddSingleton(stripe);
    builder.Services.AddHttpClient<IPayments, VerbaFlow.Infrastructure.Billing.StripePayments>(c => c.Timeout = TimeSpan.FromSeconds(30));
}
else builder.Services.AddSingleton<IPayments, StandInPayments>();
if (stripe.SecretKey.Length > 0 && meterEvent.Length > 0)
    builder.Services.AddHttpClient<IUsageMeter, VerbaFlow.Infrastructure.Billing.StripeUsageMeter>(c => c.Timeout = TimeSpan.FromSeconds(30))
        .AddTypedClient<IUsageMeter>(http => new VerbaFlow.Infrastructure.Billing.StripeUsageMeter(http, stripe.SecretKey, meterEvent));
else builder.Services.AddSingleton<IUsageMeter, VerbaFlow.Infrastructure.Billing.StandInUsageMeter>();
var orgPlan = new OrganisationPlanSetting(builder.Configuration["Billing:OrganisationPlan"]?.Trim(), builder.Configuration["Billing:OrganisationCustomerId"]?.Trim(),
    AppServices.Parse(builder.Configuration["Billing:OrganisationServices"]));
builder.Services.AddSingleton(sp => new BillingService(sp.GetRequiredService<Stores>(), plans, sp.GetRequiredService<IPayments>(),
    sp.GetRequiredService<TimeProvider>(), billingOn, sp.GetRequiredService<IUsageMeter>(), orgPlan,
    (builder.Configuration["Billing:StudentDomains"] ?? "").Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries)));
builder.Services.AddSingleton(sp => new StudentCodes(sp.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton<LiveSessions>();
builder.Services.AddSingleton<ProcessingService>(sp => new ProcessingService(sp.GetRequiredService<Stores>(), sp.GetRequiredService<ISpeechService>(),
    sp.GetRequiredService<IAiOutputService>(), sp.GetRequiredService<IAudioEnhancer>(), sp.GetRequiredService<TimeProvider>(),
    sp.GetRequiredService<VerbaFlow.Infrastructure.Services.FailureReporter>(), sp.GetService<ISpeakerDiarizer>(), sp.GetService<VerbaFlow.Infrastructure.Services.DiarizationOptions>(),
    sp.GetService<IDictationSpeech>(), sp.GetRequiredService<BillingService>(), sp.GetRequiredService<VoiceService>()));
builder.Services.AddHostedService<ProcessingWorker>();
if (billingOn && !string.Equals(builder.Configuration["Billing:Worker"], "false", StringComparison.OrdinalIgnoreCase)) builder.Services.AddHostedService<UsageWorker>();
// Meet: a note-taker joins online meetings (Zoom, Google Meet, Teams, Webex) through Recall.ai when it is set up.
var noteTaker = new VerbaFlow.Infrastructure.MeetingBots.RecallOptions(builder.Configuration["Meet:ApiKey"] ?? "",
    (builder.Configuration["Meet:Region"] ?? "").Trim().ToLowerInvariant(),
    builder.Configuration["Meet:NoteTakerName"] is { Length: > 0 } ntn ? ntn.Trim() : "VerbaFlow Notetaker");
if (noteTaker.IsConfigured)
{
    builder.Services.AddSingleton(noteTaker);
    builder.Services.AddHttpClient<INoteTakerService, VerbaFlow.Infrastructure.MeetingBots.RecallNoteTaker>(c => c.Timeout = TimeSpan.FromHours(2));
}
else builder.Services.AddSingleton<INoteTakerService>(sp => new StandInNoteTaker(sp.GetRequiredService<TimeProvider>(), ffmpegFound ? ffmpegPath : null));
builder.Services.AddSingleton(sp => new MeetService(sp.GetRequiredService<Stores>(), sp.GetRequiredService<INoteTakerService>(),
    sp.GetRequiredService<MeetingService>(), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<VerbaFlow.Infrastructure.Services.FailureReporter>(),
    noteTaker.DisplayName, sp.GetRequiredService<BillingService>()));
builder.Services.AddSingleton<PlaybackLinks>();
// Meet: the note-taker goes to the online meetings in people's calendars (Microsoft 365 through Graph when the app has a
// client secret; any calendar through its private iCal address; a sample calendar while Microsoft 365 is not set up).
var graph = new VerbaFlow.Infrastructure.Calendars.GraphOptions((builder.Configuration["Entra:TenantId"] ?? "").Trim(),
    (builder.Configuration["Entra:ClientId"] ?? "").Trim(), builder.Configuration["Entra:ClientSecret"] ?? "");
if (graph.IsConfigured)
{
    builder.Services.AddSingleton(graph);
    builder.Services.AddHttpClient<VerbaFlow.Infrastructure.Calendars.GraphCalendarReader>(c => c.Timeout = TimeSpan.FromSeconds(60));
    builder.Services.AddSingleton<ICalendarReader>(sp => sp.GetRequiredService<VerbaFlow.Infrastructure.Calendars.GraphCalendarReader>());
}
else builder.Services.AddSingleton<ICalendarReader, VerbaFlow.Infrastructure.StandIns.SampleCalendarReader>();
// Outlook drafts: through Graph, as the signed-in person, when the app has a client secret; a stand-in folder only on a
// computer without Microsoft sign-in, so the menu can be tried.
if (graph.IsConfigured) builder.Services.AddHttpClient<IMailDrafts, VerbaFlow.Infrastructure.Mail.GraphMailDrafts>(c => c.Timeout = TimeSpan.FromMinutes(5));
else if (string.IsNullOrWhiteSpace(builder.Configuration["Entra:TenantId"]))
    builder.Services.AddSingleton<IMailDrafts>(new VerbaFlow.Infrastructure.StandIns.StandInMailDrafts(Path.Combine(dataDir, "drafts")));
builder.Services.AddSingleton<ICalendarReader>(_ => new VerbaFlow.Infrastructure.Calendars.LinkCalendarReader());
builder.Services.AddSingleton<CalendarService>();
builder.Services.AddSingleton<RetentionService>();
builder.Services.AddSingleton<WorkloadService>();
builder.Services.AddSingleton<BulkActions>();
builder.Services.AddSingleton<AttachmentService>();
builder.Services.AddSingleton<NoteService>();
builder.Services.AddSingleton<CommentService>();
// Where VerbaFlow can be opened, for the link in notification emails.
var siteAddress = builder.Configuration["Notifications:SiteAddress"] is { Length: > 0 } site ? site : "http://localhost:5044";
// Links that let people outside VerbaFlow watch or download a recording (sent in an email with the minutes).
builder.Services.AddSingleton(sp => new RecordingShares(sp.GetRequiredService<Stores>(), sp.GetRequiredService<TimeProvider>(), siteAddress,
    int.TryParse(builder.Configuration["Sharing:LinkDays"], out var shareDays) ? shareDays : 30));
builder.Services.AddSingleton(sp => new NotificationService(sp.GetRequiredService<Stores>(), sp.GetRequiredService<IEmailSender>(),
    sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<FailureReporter>(), siteAddress));
if (!string.Equals(builder.Configuration["Notifications:Worker"], "false", StringComparison.OrdinalIgnoreCase)) builder.Services.AddHostedService<NotificationWorker>();
if (!string.Equals(builder.Configuration["Retention:Worker"], "false", StringComparison.OrdinalIgnoreCase)) builder.Services.AddHostedService<RetentionWorker>();
if (!string.Equals(builder.Configuration["Meet:Worker"], "false", StringComparison.OrdinalIgnoreCase)) { builder.Services.AddHostedService<MeetWorker>(); builder.Services.AddHostedService<CalendarWorker>(); }

// VerbaFlow's own sign-ins (Google accounts) are protected with keys kept in the data folder, so they survive a restart.
builder.Services.AddDataProtection().SetApplicationName("VerbaFlow")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dataDir, "keys", "sign-in")));
var signIn = SignInOptions.From(builder.Configuration, builder.Environment);
var supportAccess = SupportAccess.From(builder.Configuration);
builder.Services.AddSingleton(supportAccess);
signIn.AddTo(builder.Services);
builder.Services.AddSingleton<WidgetLinks>();
// Outlook.com and Gmail drafts, made with a mail permission the person's own browser gets (personal Microsoft accounts, Google).
if (signIn.PersonalAccounts || signIn.Google)
{
    builder.Services.AddHttpClient("own-mail", c => c.Timeout = TimeSpan.FromMinutes(5));
    builder.Services.AddSingleton<IOwnMailDrafts>(sp => new VerbaFlow.Infrastructure.Mail.OwnMailDrafts(
        sp.GetRequiredService<IHttpClientFactory>().CreateClient("own-mail")) { Gmail = signIn.Google });
}

var app = builder.Build();
app.Logger.LogInformation(speech.IsConfigured
    ? "Speech: using Azure AI Speech at {Endpoint}"
    : "Speech: STAND-IN (placeholder text). Set Speech:Endpoint and Speech:Key to use Azure AI Speech.", speech.Endpoint);
app.Logger.LogInformation(speech.IsConfigured
    ? "Speech mode: live text through Azure AI Speech real-time recognition"
    : "Speech mode: STAND-IN live text (placeholder words). Set Speech:Endpoint and Speech:Key to use Azure AI Speech.");
app.Logger.LogInformation(googleSpeech is not null
    ? "South African languages: isiXhosa, Sepedi, Setswana, siSwati, Xitsonga and Tshivenda through Google Speech-to-Text (project {Project}, {Location}, signed in with a {Kind} file)"
    : googleProblem is not null ? "South African languages: Google speech NOT used: {Problem}"
    : speech.IsConfigured ? "South African languages: off (set GoogleSpeech:Project to use Google, see docs/south-african-languages.md)"
    : "South African languages: STAND-IN text (like the rest of the speech)",
    googleSpeech?.Project ?? googleProblem, googleSpeech?.Location, googleSpeech?.Credentials?.IsUser == true ? "gcloud sign-in" : "service account key");
app.Logger.LogInformation(ffmpegFound
    ? "Audio: ffmpeg found, so recordings are made mono, 16 kHz and levelled before transcription"
    : "Audio: ffmpeg NOT found, so recordings are sent as they are. Install ffmpeg to improve speaker separation (see docs/audio-preparation.md).");
app.Logger.LogInformation(diarizationOn
    ? "Speakers: using the local speaker-separation model (downloaded once into the data folder)"
    : "Speakers: using Azure's own speaker labels. Local speaker separation needs ffmpeg (see docs/speaker-separation.md).");
app.Logger.LogInformation(diarizationOn
    ? "Saved voices: people can save their voice (Your voice) so in-room meetings name them"
    : "Saved voices: off (they need the local speaker-separation model)");
if (diarizationOn)
    _ = Task.Run(async () =>
    {
        try { await app.Services.GetRequiredService<VerbaFlow.Infrastructure.Services.SherpaSpeakerDiarizer>().EnsureModelsAsync(); app.Logger.LogInformation("Speakers: models are ready"); }
        catch (Exception ex) { app.Logger.LogWarning("Speakers: the models could not be downloaded yet ({Reason}). Azure's labels will be used until they can.", ex.Message); }
    });
app.Logger.LogInformation(emailOptions.IsConfigured
    ? "Email: sending through Azure Communication Services as {Sender}"
    : "Email: STAND-IN. Nothing is sent; emails are saved as .eml files in {Outbox}. Set Email:ConnectionString and Email:Sender to send for real.",
    emailOptions.IsConfigured ? emailOptions.Sender : outbox);
app.Logger.LogInformation(openAi.IsConfigured
    ? "Summaries and Check grammar: using Azure OpenAI deployment {Deployment}"
    : "Summaries and Check grammar: STAND-IN (placeholder text). Set OpenAI:Endpoint, OpenAI:Key and OpenAI:Deployment to use Azure OpenAI.", openAi.Deployment);

app.Logger.LogInformation(noteTaker.IsConfigured
    ? "Meet: the note-taker joins meetings through Recall.ai ({Region}) as \"{Name}\""
    : "Meet: STAND-IN note-taker (nobody joins; a sample recording comes back). Set Meet:ApiKey and Meet:Region to use Recall.ai (see docs/meet-setup.md).",
    noteTaker.Region, noteTaker.DisplayName);
app.Logger.LogInformation(graph.IsConfigured
    ? "Meet calendars: Microsoft 365 calendars read through Microsoft Graph, and calendar addresses"
    : "Meet calendars: calendar addresses, and a STAND-IN sample calendar. Set Entra:ClientSecret to read Microsoft 365 calendars (see docs/meet-setup.md).");
app.Logger.LogInformation(graph.IsConfigured
    ? "Outlook drafts: Email… can put the file in the person's own Outlook drafts (Microsoft Graph, Mail.ReadWrite on their behalf)"
    : string.IsNullOrWhiteSpace(builder.Configuration["Entra:TenantId"])
        ? "Outlook drafts: STAND-IN (drafts are saved in data/drafts)"
        : "Outlook drafts: off. Set Entra:ClientSecret and grant Mail.ReadWrite to offer them (see docs/outlook-drafts.md).");
if (pdfSigner is not null)
    app.Logger.LogInformation("Signing: PDF exports are signed by {Signer}, key in {Place}{Test}; {Chain} more certificates sent with it; time {Time}; long-term proof {LongTerm}",
        pdfSigner.Signature.SignedBy, pdfSigner.KeyPlace,
        pdfSigner.Signature.TestCertificate ? " (set Signing:KeyVaultUrl or Signing:CertificatePath for the organisation's own)" : "",
        pdfSigner.ChainLength, pdfSigner.TimestampService is { } ts ? $"confirmed by {ts}" : "from this computer's clock (Signing:TimestampUrl is empty)",
        pdfSigner.LongTerm is null ? "off (Signing:LongTermProof=false)" : "on");
else if (signingProblem is not null)
    app.Logger.LogWarning("Signing: off, the certificate could not be loaded: {Problem}", signingProblem);
else app.Logger.LogInformation("Signing: off (Signing:Enabled=false)");
app.Logger.LogInformation("Support errors page: VerbaFlow support users{More}", supportAccess.Count == 0 ? "" : $", and {supportAccess.Count} named people of this organisation (Support:ErrorViewers)");
if (signIn.PersonalAccounts || signIn.Google)
    app.Logger.LogInformation("Own drafts: Email… can put the file in " + (signIn.PersonalAccounts ? "Outlook.com drafts (personal Microsoft accounts)" : "")
        + (signIn.PersonalAccounts && signIn.Google ? " and " : "") + (signIn.Google ? "Gmail drafts (anyone with Gmail)" : ""));
app.Logger.LogInformation(!billingOn ? "Billing: off (Billing:Enabled=false), no limits"
    : "Billing: on; personal plans paid " + (stripe.IsConfigured ? "by card through Stripe" : "on a pretend payment page (Stripe not set up, nothing is charged)")
    + "; organisation plan " + (orgPlan.PlanId is { Length: > 0 } op ? op + " (from settings)" : "set by VerbaFlow support")
    + "; extra minutes " + (stripe.SecretKey.Length > 0 && meterEvent.Length > 0 ? "sent to Stripe's meter " + meterEvent : "kept here only (no Stripe meter set up)"));
app.Logger.LogInformation("Database: {Database}; files in {DataDir}", database.Describe, dataDir);
app.Logger.LogInformation(signIn.Microsoft
    ? "Sign-in: Microsoft work accounts (Entra ID, directory {Tenant})" + (signIn.PersonalAccounts ? ", personal and other organisations' Microsoft accounts as personal accounts" : "")
        + (signIn.Google ? ", Google accounts as personal accounts" : "") + (signIn.TestUsers ? ", and the test users while in Development" : "")
    : signIn.Google ? "Sign-in: Google accounts as personal accounts" + (signIn.TestUsers ? ", and the test users while in Development" : "") + ". Microsoft sign-in is not set up (see docs/entra-sign-in-setup.md)."
    : signIn.TestUsers ? "Sign-in: TEST USERS only (alice, bob, carol...). Set Entra:TenantId and Entra:ClientId to sign in with Microsoft (see docs/entra-sign-in-setup.md)."
    : "Sign-in: NOT SET UP. Nobody can sign in until Entra:TenantId and Entra:ClientId are set (see docs/entra-sign-in-setup.md).", signIn.TenantId);
if (signIn.EmailCodes)
    app.Logger.LogInformation("Email sign-in: on for personal accounts; codes are " + (emailOptions.IsConfigured ? "emailed through Azure" : "written to {Outbox} (stand-in email, nothing is really sent)"), outbox);
if (signIn.TestUsers) await DevUsers.SeedAsync(app.Services.GetRequiredService<Stores>(), app.Services.GetRequiredService<OrganisationService>());

app.UseExceptionHandler(new ExceptionHandlerOptions
{
    // Expected answers ("not ready yet", "not allowed", a plain refusal) are not errors, so they are not printed in the server window.
    SuppressDiagnosticsCallback = c => c.Exception is DomainException or ForbiddenException or NotFoundException or PlanLimitException,
    ExceptionHandler = async ctx =>
{
    var ex = ctx.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>()?.Error;
    ctx.Response.StatusCode = ex switch
    {
        ForbiddenException => 403, NotFoundException => 404, DomainException or PlanLimitException => 400, _ => 500
    };
    ctx.Response.ContentType = "application/json";
    string message;
    if (ex is DomainException or ForbiddenException or NotFoundException or PlanLimitException) message = ex.Message;
    else
    {
        // Anything unexpected: the customer gets a plain message and a reference. Support gets the detail under the same reference.
        var rep = await ctx.RequestServices.GetRequiredService<VerbaFlow.Infrastructure.Services.FailureReporter>()
            .ReportAsync("request", null, ex ?? new InvalidOperationException("Unknown error"));
        message = CustomerMessages.For(FaultKind.Other, "VerbaFlow", rep.Reference);
    }
    await ctx.Response.WriteAsJsonAsync(new { error = message });
},
});

app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(15) });
app.UseDefaultFiles();
app.UseStaticFiles();

// What the web app and the Widget need to know to sign in; public, so it sits outside the signed-in group.
app.MapGet("/api/sign-in", (SignInOptions o) => o.Describe());
// The test users to pick from, of every organisation; only while test users are on (Development on the owner's computer).
app.MapGet("/api/sign-in/test-users", async (SignInOptions o, OrganisationService orgs) => o.TestUsers
    ? Results.Ok(await Task.WhenAll(DevUsers.Seed.Select(async u => new { id = u.Id, name = u.Name, email = u.Email, isAdmin = u.IsAdmin, isSupport = u.IsSupport,
        organisation = u.IsSupport ? null : await orgs.NameAsync(u.OrganisationId) })))
    : Results.NotFound());
// A Microsoft sign-in that failed in the browser: the reason goes to the support record, the person gets a reference.
// Public (the person is not signed in); short text only, and a few a minute at most.
var signInProblems = new SignInProblemLimit();
app.MapPost("/api/sign-in/problem", async (VerbaFlow.Infrastructure.Services.FailureReporter reporter, SignInProblemBody b) =>
{
    if (!signInProblems.Allow()) return Results.StatusCode(429);
    static string Cut(string? s, int n) => (s ?? "").Length > n ? s![..n] : s ?? "";
    var rep = await reporter.ReportAsync("sign-in", null, new InvalidOperationException($"Microsoft sign-in failed in the browser: {Cut(b.Code, 100)}: {Cut(b.Detail, 1000)}"));
    return Results.Ok(new { reference = rep.Reference });
});
// For Azure's health probe: answers only once the database can be reached. Public, says nothing else.
app.MapGet("/api/health", (Database db) =>
{
    try { using var c = db.Open(); return Results.Ok(new { ok = true }); }
    catch { return Results.Json(new { ok = false }, statusCode: 503); }
});
var api = app.MapGroup("/api");
api.AddEndpointFilter(SignIn.RequireUser);
app.MapPersonalSignIn(api);
app.MapWidgetLinks(api);
app.MapEmailSignIn();
api.MapMeetingEndpoints();
api.MapLiveEndpoints();
api.MapMeetEndpoints();
api.MapRetentionEndpoints();
api.MapNotificationEndpoints();
api.MapEmailEndpoints();
api.MapWorkloadEndpoints();
api.MapAttachmentEndpoints();
api.MapNoteEndpoints();
api.MapCommentEndpoints();
app.MapBillingEndpoints(api);
app.MapLiveSocket();
app.MapPlayback();
app.MapSharedRecordings();
app.MapFallbackToFile("index.html");

app.Run();

public partial class Program;

public sealed record SignInProblemBody(string? Code, string? Detail);

/// <summary>At most 20 sign-in problem reports a minute, so the public endpoint cannot fill the support record.</summary>
public sealed class SignInProblemLimit
{
    private readonly Queue<DateTime> recent = new();
    public bool Allow()
    {
        lock (recent)
        {
            var now = DateTime.UtcNow;
            while (recent.Count > 0 && now - recent.Peek() > TimeSpan.FromMinutes(1)) recent.Dequeue();
            if (recent.Count >= 20) return false;
            recent.Enqueue(now);
            return true;
        }
    }
}
