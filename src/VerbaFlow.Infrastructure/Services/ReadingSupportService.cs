using VerbaFlow.Core.Domain;
using VerbaFlow.Core.Providers;
using VerbaFlow.Core.Security;

namespace VerbaFlow.Infrastructure.Services;

/// <summary>A meeting's AI text in simpler words, or why there is none to show.</summary>
/// <param name="UpToDate">False when the summary was written again after this was made.</param>
public sealed record SimplerWordingView(bool Made, bool UpToDate, string? Summary, IReadOnlyList<string> ActionPoints, string? Minutes,
    string? Engine, DateTimeOffset? MadeAt);

/// <summary>
/// Reading support (owner chose it, 2026-12-04): each person's own choices, and simpler wording of a meeting's summary,
/// action points and minutes. Nothing here is written to History: choosing reading support can say something about a
/// person's health, so it stays between them and VerbaFlow. Failures still go to support with a reference.
/// </summary>
public sealed class ReadingSupportService(Stores stores, IEasyReader easy, TimeProvider clock, FailureReporter reporter)
{
    public async Task<ReadingSupport> GetAsync(User user) =>
        await stores.ReadingSupport.GetAsync(user.Id) ?? ReadingSupport.Default(user.Id);

    public async Task<ReadingSupport> SetAsync(User user, ReadingSupport choices)
    {
        var tidy = choices.Tidy(user.Id);
        await stores.ReadingSupport.UpsertAsync(user.Id, tidy);
        return tidy;
    }

    /// <summary>Forgets a person's choices (when their account is removed).</summary>
    public static Task RemoveForAsync(Stores stores, Guid userId) => stores.ReadingSupport.DeleteAsync(userId);

    /// <summary>The simpler wording of this meeting's AI text, if it has been made. Anyone who can open the recording can read it.</summary>
    public async Task<SimplerWordingView> SimplerAsync(User actor, Guid id)
    {
        var item = await stores.RequireItemAsync(id);
        PermissionEvaluator.Require(actor, item, Capability.Read);
        var x = await stores.SimplerWording.GetAsync(id);
        if (x is null || item.Status == ItemStatus.Purged) return new(false, false, null, [], null, null, null);
        var outputs = (await stores.Outputs.GetAsync(id))?.Outputs;
        return new(true, x.OutputsFingerprint == TranslationService.Fingerprint(outputs, false), x.Summary, x.ActionPoints, x.Minutes, x.Engine, x.MadeAt);
    }

    /// <summary>
    /// Makes (or makes again) the simpler wording. Anyone who can open the meeting may ask: it only re-words what they can
    /// already read, and one is kept per meeting, so it is made again only when the summary has changed.
    /// </summary>
    public async Task<SimplerWordingView> MakeSimplerAsync(User actor, Guid id, CancellationToken ct = default)
    {
        var item = await stores.RequireItemAsync(id);
        PermissionEvaluator.Require(actor, item, Capability.Read);
        if (item.Status == ItemStatus.Purged) throw new DomainException("This recording has been deleted.");
        if (item.IsDictation) throw new DomainException("Simpler wording is for a meeting's summary, action points and minutes.");
        var outputs = (await stores.Outputs.GetAsync(id))?.Outputs ?? throw new DomainException("There is no summary to put in simpler words yet.");
        var fp = TranslationService.Fingerprint(outputs, false)!;
        var old = await stores.SimplerWording.GetAsync(id);
        if (old is not null && old.OutputsFingerprint == fp) return await SimplerAsync(actor, id);

        var pieces = new List<TextPiece>();
        if (!string.IsNullOrWhiteSpace(outputs.Summary)) pieces.Add(new("summary", outputs.Summary));
        pieces.AddRange(outputs.ActionPoints.Select((a, i) => new TextPiece($"a{i + 1}", a)).Where(p => p.Text.Trim().Length > 0));
        if (!string.IsNullOrWhiteSpace(outputs.Minutes)) pieces.Add(new("minutes", outputs.Minutes));
        if (pieces.Count == 0) throw new DomainException("There is no summary to put in simpler words yet.");

        IReadOnlyList<TextPiece> done;
        try { done = await easy.SimplifyAsync(pieces, (item.OutputLanguage ?? "en").Split('-')[0], ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var rep = await reporter.ReportAsync("simpler-wording", id, ex);
            throw new DomainException(rep.UserMessage);
        }
        var got = done.Where(p => !string.IsNullOrWhiteSpace(p.Text)).GroupBy(p => p.Id).ToDictionary(g => g.Key, g => g.First().Text.Trim());
        string Of(string key, string original) => got.GetValueOrDefault(key, original);
        var x = new SimplerWording(id, fp, easy.Name, clock.GetUtcNow(),
            string.IsNullOrWhiteSpace(outputs.Summary) ? null : Of("summary", outputs.Summary),
            outputs.ActionPoints.Select((a, i) => Of($"a{i + 1}", a)).ToList(),
            string.IsNullOrWhiteSpace(outputs.Minutes) ? null : Of("minutes", outputs.Minutes));
        await stores.SimplerWording.UpsertAsync(id, x);
        return await SimplerAsync(actor, id);
    }

    /// <summary>Deletes the simpler wording of every version of a recording (when it is deleted); returns how many.</summary>
    public static async Task<int> DeleteForItemsAsync(Stores stores, IReadOnlyCollection<Guid> itemIds)
    {
        var n = 0;
        foreach (var id in itemIds)
            if (await stores.SimplerWording.GetAsync(id) is not null) { await stores.SimplerWording.DeleteAsync(id); n++; }
        return n;
    }
}
