using System.Security.Cryptography;
using System.Text;
using VerbaFlow.Core.Providers;
using VerbaFlow.Core.Transcripts;

namespace VerbaFlow.Infrastructure.StandIns;

/// <summary>
/// STAND-IN speech service. Produces a deterministic, clearly labelled placeholder transcript so the whole
/// workflow can be exercised without a speech provider. Replace with Azure AI Speech (batch) in production.
/// </summary>
public sealed class StandInSpeechService : ISpeechService
{
    public const string EngineName = "stand-in-speech-v0";

    public async Task<TranscriptionResult> TranscribeAsync(Stream audio, TranscribeOptions options, CancellationToken ct)
    {
        var hash = await SHA256.HashDataAsync(audio, ct);
        var speakerCount = Math.Clamp(2 + hash[0] % 2, 1, Math.Max(1, options.MaxSpeakers));
        var passages = 4 + hash[1] % 5;
        var speakers = Enumerable.Range(1, speakerCount).Select(i => new Speaker(StableGuid(hash, i), $"Speaker {i}")).ToList();
        var langs = options.CandidateLanguages.Length > 0 ? options.CandidateLanguages : ["en"];
        var segments = new List<Segment>();
        for (var i = 0; i < passages; i++)
        {
            var speaker = speakers[i % speakerCount];
            var lang = langs[(i / 2) % langs.Length];
            var text = lang.StartsWith("fr")
                ? $"[Transcription factice] {speaker.Label}, passage {i + 1}."
                : $"[Stand-in transcript] {speaker.Label}, passage {i + 1}.";
            var start = i * 4000;
            var tokens = text.Split(' ');
            var per = 3800 / tokens.Length;
            var words = tokens.Select((t, k) => new WordTiming(t, start + k * per, start + (k + 1) * per)).ToList();
            segments.Add(new Segment(StableGuid(hash, 100 + i), speaker.Id, lang, start, start + 3800, text,
                0.9 - (i % 5 == 4 ? 0.4 : 0), LowConfidence: i % 5 == 4, Words: words));
        }
        return new TranscriptionResult(EngineName, speakers, segments);
    }

    private static Guid StableGuid(byte[] hash, int salt)
    {
        var bytes = SHA256.HashData([.. hash, (byte)salt, (byte)(salt >> 8)]);
        return new Guid(bytes.AsSpan(0, 16));
    }
}

/// <summary>STAND-IN AI outputs. Placeholders only: no real summary, minutes or tone analysis are produced.</summary>
public sealed class StandInAiOutputService : IAiOutputService
{
    public Task<AiOutputs> GenerateAsync(IReadOnlyList<RenderedSegment> transcript, string outputLanguage, CancellationToken ct)
    {
        var speakers = transcript.Select(t => t.SpeakerName).Distinct().Count();
        var languages = string.Join(", ", transcript.Select(t => t.Segment.Language).Distinct());
        return Task.FromResult(new AiOutputs("stand-in-ai-v0", outputLanguage,
            $"[Stand-in summary] {transcript.Count} passages from {speakers} speaker(s) in: {languages}. A real summary needs the AI service connected.",
            ["[Stand-in] No action points are generated until the AI service is connected. Add them manually."],
            "[Stand-in minutes] Not generated until the AI service is connected.",
            "[Stand-in] Tone analysis is not available until the AI service is connected."));
    }
}

/// <summary>STAND-IN malware scanner: rejects the EICAR test string and unscannable (empty) files.</summary>
public sealed class StandInMalwareScanner : IMalwareScanner
{
    private static readonly byte[] Eicar = Encoding.ASCII.GetBytes(@"X5O!P%@AP[4\PZX54(P^)7CC)7}$EICAR-STANDARD-ANTIVIRUS-TEST-FILE!$H+H*");

    public async Task<ScanResult> ScanAsync(Stream content, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        long total = 0;
        int n;
        var tail = new List<byte>();
        while ((n = await content.ReadAsync(buffer, ct)) > 0)
        {
            total += n;
            tail.AddRange(buffer.AsSpan(0, n).ToArray());
            if (tail.Count > Eicar.Length * 2 + 81920) tail.RemoveRange(0, tail.Count - (Eicar.Length * 2 + 81920));
            if (tail.ToArray().AsSpan().IndexOf(Eicar) >= 0) return new ScanResult(ScanOutcome.Rejected, "Test virus signature found.");
        }
        return total == 0 ? new ScanResult(ScanOutcome.Unscannable, "The file is empty.") : new ScanResult(ScanOutcome.Clean, null);
    }
}

/// <summary>STAND-IN enhancer: passes audio through unchanged. Production applies noise suppression to the copy only.</summary>
public sealed class StandInAudioEnhancer : IAudioEnhancer
{
    public string Name => "stand-in:none";
    public Task<EnhancedAudio> EnhanceAsync(Stream original, NoiseReduction noise, CancellationToken ct) => Task.FromResult(new EnhancedAudio(original, "none"));
}

/// <summary>
/// STAND-IN grammar check, for trying the page without Azure OpenAI: a capital at the start of each passage and for a
/// lone "i", and one space between words. Real grammar needs the AI service connected.
/// </summary>
public sealed class StandInGrammarChecker : IGrammarChecker
{
    public string Name => "stand-in-grammar-v0";

    public Task<IReadOnlyList<GrammarFix>> CheckAsync(IReadOnlyList<GrammarPassage> passages, string language, CancellationToken ct)
    {
        var fixes = new List<GrammarFix>();
        foreach (var p in passages)
        {
            var words = p.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0) continue;
            var reasons = new List<string>();
            if (char.IsLower(words[0][0])) { words[0] = char.ToUpperInvariant(words[0][0]) + words[0][1..]; reasons.Add("capital at the start"); }
            for (var i = 0; i < words.Length; i++)
                if (words[i] is "i" or "i'm" or "i've" or "i'll" or "i'd") { words[i] = "I" + words[i][1..]; if (!reasons.Contains("capital I")) reasons.Add("capital I"); }
            var text = string.Join(' ', words);
            if (text != p.Text && reasons.Count == 0) reasons.Add("one space between words");
            if (text != p.Text) fixes.Add(new GrammarFix(p.Id, text, "[Stand-in] " + string.Join(", ", reasons)));
        }
        return Task.FromResult<IReadOnlyList<GrammarFix>>(fixes);
    }
}

/// <summary>
/// STAND-IN translator, for trying the page without Azure OpenAI: each piece comes back with the language code in front
/// ("[fr] Hello"), line breaks kept. Real translation needs the AI service connected.
/// </summary>
/// <summary>Stand-in simpler wording: each line gets "[simpler]" in front, so it is plain to see where it came from.</summary>
public sealed class StandInEasyReader : IEasyReader
{
    public string Name => "stand-in-simpler-wording-v0";

    public Task<IReadOnlyList<TextPiece>> SimplifyAsync(IReadOnlyList<TextPiece> pieces, string language, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<TextPiece>>(pieces
            .Select(p => new TextPiece(p.Id, string.Join("\n", p.Text.Split('\n').Select(l => l.Length == 0 ? l : $"[simpler] {l}"))))
            .ToList());
}

public sealed class StandInTranslator : ITranslator
{
    public string Name => "stand-in-translation-v0";

    public Task<IReadOnlyList<TextPiece>> TranslateAsync(IReadOnlyList<TextPiece> pieces, string language, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<TextPiece>>(pieces
            .Select(p => new TextPiece(p.Id, string.Join("\n", p.Text.Split('\n').Select(l => l.Length == 0 ? l : $"[{language}] {l}"))))
            .ToList());
}
