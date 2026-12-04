using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using VerbaFlow.Core.Domain;
using VerbaFlow.Core.Providers;
using VerbaFlow.Core.Transcripts;

namespace VerbaFlow.Infrastructure.Azure;

/// <summary>Connection settings for an Azure AI Speech resource. The key is a secret: never commit it.</summary>
public sealed record AzureSpeechOptions(string Endpoint, string Key)
{
    public bool IsConfigured => !string.IsNullOrWhiteSpace(Endpoint) && !string.IsNullOrWhiteSpace(Key);
}

/// <summary>
/// Azure AI Speech "fast transcription": one request returns the whole transcript with speakers and language.
/// Diarization needs mono audio, which Azure handles by merging channels unless told otherwise.
/// </summary>
public sealed class AzureSpeechService(HttpClient http, AzureSpeechOptions options) : ISpeechService
{
    public const string EngineName = "azure-ai-speech-fast-transcription-2025-10-15";
    private const string ApiVersion = "2025-10-15";
    internal const double LowConfidenceBelow = 0.6;
    /// <summary>When Azure says "too many requests" the quota resets per minute, so wait longer. A Retry-After header, if sent, is obeyed (capped).</summary>
    private static readonly TimeSpan[] BusyDelays = [TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(90)];
    private static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan[] RetryDelays = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(16)];

    /// <summary>
    /// Makes a much smaller copy of the sound (compressed speech), used once when every try of the full-size upload dropped.
    /// Set when ffmpeg is there; null otherwise, or when no copy could be made.
    /// </summary>
    public Func<Stream, CancellationToken, Task<Stream?>>? Shrink { get; set; }

    private sealed class UploadDroppedException(string message) : Exception(message)
    {
        public ProviderException AsProviderException(UploadDroppedException? smaller) => new(FaultKind.Unavailable,
            Message + (smaller is null ? "" : " A smaller compressed copy failed too: " + smaller.Message));
    }

    /// <summary>Delay between retries. Tests set this to zero.</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = (t, ct) => Task.Delay(t, ct);

    public async Task<TranscriptionResult> TranscribeAsync(Stream audio, TranscribeOptions o, CancellationToken ct)
    {
        if (!options.IsConfigured) throw new ProviderException(FaultKind.Settings, "Azure AI Speech is not configured.");
        var seekable = audio.CanSeek ? audio : await BufferAsync(audio, ct);
        var start = seekable.CanSeek ? seekable.Position : 0;
        // Several languages here means Azure picks one for the whole audio. LanguagePerPieceSpeech sends short pieces
        // instead, so each piece gets its own language.
        string json; string? warning;
        try { (json, warning) = await SendAsync(seekable, start, o, ct); }
        catch (UploadDroppedException first) when (Shrink is not null)
        {
            // Every try of the full-size sound dropped: send a much smaller (compressed) copy instead.
            seekable.Position = start;
            var small = await Shrink(seekable, ct) ?? throw first.AsProviderException(null);
            await using var _ = small;
            try { (json, warning) = await SendAsync(small, 0, o, ct); }
            catch (UploadDroppedException again) { throw first.AsProviderException(again); }
            var note = "The sound was sent to the speech service as a smaller, compressed copy, because sending it at full size kept failing.";
            warning = warning is null ? note : warning + " " + note;
        }
        catch (UploadDroppedException dropped) { throw dropped.AsProviderException(null); }
        var parsed = Parse(json, o);
        return warning is null ? parsed : parsed with { Warning = warning };
    }

    /// <summary>Sends the audio once, retrying when Azure is busy, and without the vocabulary if Azure refuses it.</summary>
    private async Task<(string Json, string? Warning)> SendAsync(Stream seekable, long start, TranscribeOptions o, CancellationToken ct)
    {
        var url = $"{options.Endpoint.TrimEnd('/')}/speechtotext/transcriptions:transcribe?api-version={ApiVersion}";
        var definition = BuildDefinition(o);
        string? warning = null;

        for (var attempt = 0; ; attempt++)
        {
            seekable.Position = start;
            using var form = new MultipartFormDataContent();
            var file = new KeepOpenContent(seekable);
            file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            form.Add(file, "audio", "audio");
            form.Add(new StringContent(definition), "definition");
            using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = form };
            req.Headers.Add("Ocp-Apim-Subscription-Key", options.Key);

            HttpResponseMessage sent;
            var began = DateTimeOffset.UtcNow;
            try { sent = await http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct); }
            catch (HttpRequestException) when (!ct.IsCancellationRequested && attempt < RetryDelays.Length)
            {
                // The connection dropped while the audio was being sent (a home network blip, or Azure closing it):
                // send the same audio again rather than failing the recording.
                await Delay(RetryDelays[attempt], ct);
                continue;
            }
            catch (HttpRequestException ex) when (!ct.IsCancellationRequested)
            {
                // For support: how much audio, how long the last try ran and how often it was tried, to tell a size or
                // time limit from a network that keeps dropping.
                var mb = seekable.CanSeek ? (seekable.Length - start) / 1_048_576.0 : -1;
                throw new UploadDroppedException(
                    $"The connection dropped while sending {mb:0.0} MB of audio to Azure fast transcription, {attempt + 1} tries; " +
                    $"the last ran {(DateTimeOffset.UtcNow - began).TotalSeconds:0} s. {ex.Message} {ex.InnerException?.Message}");
            }
            using var res = sent;
            if (res.IsSuccessStatusCode) return (await res.Content.ReadAsStringAsync(ct), warning);

            var retriable = res.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout or HttpStatusCode.InternalServerError
                or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;
            var delays = res.StatusCode == HttpStatusCode.TooManyRequests ? BusyDelays : RetryDelays;
            if (retriable && attempt < delays.Length)
            {
                var wait = delays[attempt];
                if (res.Headers.RetryAfter?.Delta is { } ra && ra > TimeSpan.Zero) wait = ra < MaxRetryAfter ? ra : MaxRetryAfter;
                await Delay(wait, ct);
                continue;
            }
            // A bad request while a vocabulary was attached: transcribe without it rather than fail the whole recording.
            if (res.StatusCode == HttpStatusCode.BadRequest && warning is null && o.Phrases is { Count: > 0 })
            {
                warning = "Azure did not accept the custom vocabulary, so this recording was transcribed without it.";
                definition = BuildDefinition(o with { Phrases = null });
                continue;
            }
            var body = await res.Content.ReadAsStringAsync(ct);
            if (res.StatusCode == HttpStatusCode.UnprocessableEntity && body.Contains("MultipleLanguagesIdentified", StringComparison.Ordinal))
                throw new MixedLanguagesException(Describe(res.StatusCode, body) + Diagnostics(res, body, attempt + 1));
            throw new ProviderException(Services.FailureReporter.ForStatus(res.StatusCode), Describe(res.StatusCode, body) + Diagnostics(res, body, attempt + 1));
        }
    }

    public static string BuildDefinition(TranscribeOptions o)
    {
        var def = new JsonObject();
        var locales = o.CandidateLanguages.Select(ToLocale).Distinct().ToArray();
        if (locales.Length > 0) def["locales"] = new JsonArray(locales.Select(l => (JsonNode)l).ToArray());
        if (o.Diarize) def["diarization"] = new JsonObject { ["enabled"] = true, ["maxSpeakers"] = Math.Clamp(o.MaxSpeakers, 2, 35) };
        if (o.Phrases is { Count: > 0 })
            def["phraseList"] = new JsonObject { ["phrases"] = new JsonArray(o.Phrases.Distinct(StringComparer.OrdinalIgnoreCase).Take(2000).Select(x => (JsonNode)x).ToArray()) };
        def["profanityFilterMode"] = "None"; // a transcript must record what was said
        // Azure's newer model on the same endpoint ("LLM Speech"); it keeps speakers and word timings, but gives no confidence.
        if (o.Enhanced) def["enhancedMode"] = new JsonObject { ["enabled"] = true, ["task"] = "transcribe" };
        return def.ToJsonString();
    }

    /// <summary>"en" becomes en-GB, "fr" fr-FR and so on. Full locales such as en-US pass through.</summary>
    public static string ToLocale(string lang) => lang.Contains('-') ? lang : lang.ToLowerInvariant() switch
    {
        "en" => "en-GB", "fr" => "fr-FR", "es" => "es-ES", "de" => "de-DE", "it" => "it-IT", "pt" => "pt-PT", "nl" => "nl-NL",
        var other => other,
    };

    public static TranscriptionResult Parse(string json, TranscribeOptions o)
    {
        var (speakers, phrases) = ParsePhrases(json, o, []);
        return new TranscriptionResult(o.Enhanced ? EngineName + "+llm-speech" : EngineName, speakers, MergeTurns(phrases));
    }

    /// <summary>
    /// Reads Azure's phrases. Speaker numbers are Azure's own for this request; <paramref name="known"/> carries speakers
    /// from an earlier request on the same recording, so "Speaker 1" means the same label across runs (Azure's numbering
    /// usually, though not always, follows who speaks first).
    /// </summary>
    public static (List<Speaker> Speakers, List<Segment> Phrases) ParsePhrases(string json, TranscribeOptions o, IReadOnlyList<Speaker> known)
    {
        using var doc = JsonDocument.Parse(json);
        var all = known.ToList();
        var speakers = new Dictionary<int, Speaker>();
        var segments = new List<Segment>();
        if (doc.RootElement.TryGetProperty("phrases", out var phrases))
        {
            foreach (var p in phrases.EnumerateArray())
            {
                var said = p.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
                var text = said.Trim();
                // A dictation (no speakers asked for) keeps line breaks the service wrote, which may be how it writes "new paragraph".
                if (!o.Diarize && said.IndexOfAny(DictationCommands.LineBreakChars) >= 0)
                {
                    if (text.Length == 0) { if (segments.Count > 0) segments[^1] = segments[^1] with { Text = segments[^1].Text + "\n" }; continue; }
                    if (Array.IndexOf(DictationCommands.LineBreakChars, said.TrimStart(' ', '\t')[0]) >= 0) text = "\n" + text;
                    if (Array.IndexOf(DictationCommands.LineBreakChars, said.TrimEnd(' ', '\t')[^1]) >= 0) text += "\n";
                }
                if (text.Length == 0) continue;
                var no = p.TryGetProperty("speaker", out var s) && s.TryGetInt32(out var n) ? n : 1;
                if (!speakers.TryGetValue(no, out var speaker))
                {
                    var label = $"Speaker {speakers.Count + 1}";
                    speaker = all.FirstOrDefault(x => x.Label == label);
                    if (speaker is null) all.Add(speaker = new Speaker(Guid.NewGuid(), label));
                    speakers[no] = speaker;
                }
                var start = p.TryGetProperty("offsetMilliseconds", out var off) ? off.GetInt32() : 0;
                var len = p.TryGetProperty("durationMilliseconds", out var dur) ? dur.GetInt32() : 0;
                var locale = p.TryGetProperty("locale", out var loc) ? loc.GetString() : null;
                // The newer model always reports confidence 0, which says nothing, so it is not taken as "hard to hear".
                var conf = !o.Enhanced && p.TryGetProperty("confidence", out var c) && c.TryGetDouble(out var cd) ? cd : 1.0;
                var words = p.TryGetProperty("words", out var w) && w.ValueKind == JsonValueKind.Array
                    ? w.EnumerateArray().Select(x => new WordTiming(x.GetProperty("text").GetString() ?? "",
                        x.GetProperty("offsetMilliseconds").GetInt32(),
                        x.GetProperty("offsetMilliseconds").GetInt32() + x.GetProperty("durationMilliseconds").GetInt32()))
                        .Where(x => x.Text.Length > 0).ToList()
                    : null;
                segments.Add(new Segment(Guid.NewGuid(), speaker.Id, ShortLanguage(locale, o), start, start + len, text, conf,
                    conf < LowConfidenceBelow, words is { Count: > 0 } ? words : null));
            }
        }
        return (known.Count > 0 ? all : speakers.Values.ToList(), segments);
    }

    /// <summary>A new paragraph starts after this much silence from the same speaker.</summary>
    public const int MaxGapMs = 4000;
    /// <summary>...or when a paragraph would grow past this many characters, so long monologues stay editable.</summary>
    public const int MaxParagraphChars = 800;

    /// <summary>
    /// Azure returns one entry per phrase. Joins consecutive phrases from the same speaker, in the same language and
    /// without a long pause, into one paragraph. A paragraph is low confidence if any phrase in it was.
    /// </summary>
    public static IReadOnlyList<Segment> MergeTurns(IEnumerable<Segment> phrases)
    {
        var result = new List<Segment>();
        foreach (var p in phrases.OrderBy(x => x.StartMs))
        {
            var last = result.Count > 0 ? result[^1] : null;
            if (last is not null && last.SpeakerId == p.SpeakerId && last.Language == p.Language
                && p.StartMs - last.EndMs <= MaxGapMs && last.Text.Length + 1 + p.Text.Length <= MaxParagraphChars)
            {
                result[^1] = last with
                {
                    EndMs = Math.Max(last.EndMs, p.EndMs),
                    Text = last.Text + " " + p.Text,
                    Confidence = Math.Min(last.Confidence, p.Confidence),
                    LowConfidence = last.LowConfidence || p.LowConfidence,
                    Words = last.Words is not null && p.Words is not null ? [.. last.Words, .. p.Words] : null,
                };
            }
            else result.Add(p);
        }
        return result;
    }

    private static string ShortLanguage(string? locale, TranscribeOptions o) =>
        string.IsNullOrWhiteSpace(locale) ? (o.CandidateLanguages.FirstOrDefault() ?? "en") : locale.Split('-')[0].ToLowerInvariant();

    /// <summary>Support-only extra detail: how many tries were made, Azure's own headers and the start of its reply. Never contains our key.</summary>
    private static string Diagnostics(HttpResponseMessage res, string body, int tries)
    {
        var headers = string.Join("; ", res.Headers.Where(h => !h.Key.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase))
            .Select(h => $"{h.Key}={string.Join(",", h.Value)}"));
        var text = body.Length > 600 ? body[..600] : body;
        return $" [tries={tries}] [headers: {headers}] [body: {(text.Length == 0 ? "(empty)" : text)}]";
    }

    private static string Describe(HttpStatusCode code, string body)
    {
        string? detail = null;
        try { detail = JsonDocument.Parse(body).RootElement.GetProperty("error").GetProperty("message").GetString(); } catch { /* not JSON */ }
        var hint = code switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => " Check the Speech key and endpoint.",
            HttpStatusCode.NotFound => " Check the Speech endpoint address.",
            HttpStatusCode.TooManyRequests => " Azure is limiting how many requests this Speech resource accepts per minute (the free F0 tier allows very few). Move the resource to Standard S0, or retry later.",
            HttpStatusCode.RequestEntityTooLarge => " The file is too large for transcription (limit 500 MB or 5 hours).",
            _ => "",
        };
        return $"Azure AI Speech returned {(int)code} {code}.{hint}{(detail is null ? "" : " " + detail)}";
    }

    private static async Task<Stream> BufferAsync(Stream s, CancellationToken ct)
    {
        var ms = new MemoryStream();
        await s.CopyToAsync(ms, ct);
        ms.Position = 0;
        return ms;
    }

    /// <summary>Sends a stream without closing it afterwards, so a retry can send the same file again.</summary>
    private sealed class KeepOpenContent(Stream stream) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream target, TransportContext? context) => stream.CopyToAsync(target);
        protected override Task SerializeToStreamAsync(Stream target, TransportContext? context, CancellationToken ct) => stream.CopyToAsync(target, ct);
        protected override bool TryComputeLength(out long length)
        {
            length = stream.Length - stream.Position;
            return true;
        }
    }
}
