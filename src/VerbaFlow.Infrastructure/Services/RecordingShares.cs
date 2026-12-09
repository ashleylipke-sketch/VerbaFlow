using System.Security.Cryptography;
using System.Text;
using VerbaFlow.Core.Audit;
using VerbaFlow.Core.Domain;
using VerbaFlow.Core.Security;
using VerbaFlow.Infrastructure.Media;

namespace VerbaFlow.Infrastructure.Services;

/// <summary>A link to the recording, as put in an email: the address to open and until when it works.</summary>
public sealed record SharedLink(Guid Id, string Url, DateTimeOffset Until);

/// <summary>What the watch page shows: the recording's name, whether it is a video, and until when the link works.</summary>
public sealed record SharedRecording(RecordingShare Share, Item Item, string ContentType, string FileName)
{
    public bool Video => ContentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase);
}

/// <summary>One link on the item page: who made it, for how many people, and whether it still works.</summary>
public sealed record ShareRow(Guid Id, string By, DateTimeOffset CreatedAt, DateTimeOffset Until, string Via, int Recipients, bool Works, bool CanStop);

/// <summary>
/// Links that let people outside VerbaFlow watch or download a recording without signing in (owner asked 2026-12-09).
/// Making one needs the right to download the recording. The link is "token = share id + secret"; only a SHA-256 of the
/// secret is kept. Each opening is written to History (never who opened it: VerbaFlow cannot know).
/// </summary>
public sealed class RecordingShares(Stores stores, TimeProvider clock, string siteAddress, int days = 30)
{
    public const int MaxDays = 90;
    public int Days { get; } = Math.Clamp(days, 1, MaxDays);
    public string SiteAddress { get; } = siteAddress.TrimEnd('/');

    /// <summary>Whether the address people outside would open is this computer only (VerbaFlow not online yet).</summary>
    public bool OnlyThisComputer => Uri.TryCreate(SiteAddress, UriKind.Absolute, out var u) && (u.IsLoopback || u.Host == "localhost");

    /// <summary>
    /// Who may send a link: the recording's owner (author or importer), administrators and department admins who may export it,
    /// and anyone granted the audio download right. Typists, attendees and department colleagues may not pass the recording on.
    /// </summary>
    public static bool MayShare(User actor, Item item) =>
        PermissionEvaluator.Evaluate(actor, item, Capability.ExportAudio).Allowed
        || (PermissionEvaluator.Evaluate(actor, item, Capability.Export).Allowed
            && (PermissionEvaluator.RoleOn(actor, item) == ItemRole.Owner || PermissionEvaluator.AdminOf(actor, item) || PermissionEvaluator.Leads(actor, item)));

    private static void RequireMayShare(User actor, Item item)
    {
        if (!MayShare(actor, item)) throw new ForbiddenException("You do not have permission to send links to this recording.");
    }

    private static string Hash(string secret) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("share:" + secret)));

    public async Task<SharedLink> CreateAsync(User actor, Guid itemId, string via, int recipients)
    {
        var item = await stores.RequireItemAsync(itemId);
        RequireMayShare(actor, item);
        await RequirePlayableAsync(item);
        var now = clock.GetUtcNow();
        var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        var share = new RecordingShare(Guid.NewGuid(), item.Id, Hash(secret), actor.Id, now, now.AddDays(Days), via, recipients);
        await stores.RecordingShares.UpsertAsync(share.Id, share);
        await stores.Audit.AppendAsync(actor.Id, actor.IsAdmin ? "admin" : "user", "speak", item.Id, "recording.shared",
            AuditChain.Details(("share", share.Id), ("via", via), ("recipients", recipients), ("until", share.Until.ToString("yyyy-MM-dd"))));
        return new SharedLink(share.Id, $"{SiteAddress}/watch/{share.Id:N}.{secret}", share.Until);
    }

    private async Task<MediaAsset> RequirePlayableAsync(Item item)
    {
        if (item.Status is ItemStatus.Purged) throw new NotFoundException("This recording has been deleted.");
        if (item.Status is ItemStatus.Draft) throw new DomainException("An unfinished dictation cannot be shared.");
        if (await stores.RecordingRemovals.GetAsync(item.MediaSourceItemId) is not null)
            throw new DomainException("The sound and video of this recording were removed under the retention rules, so there is nothing to share.");
        return await stores.Media.FindCurrentAsync(item.MediaSourceItemId) ?? throw new NotFoundException("The recording is missing.");
    }

    /// <summary>The recording a link opens, or null when the link is wrong, has run out or was stopped, or the recording is gone.</summary>
    public async Task<SharedRecording?> ResolveAsync(string? token)
    {
        var dot = token?.IndexOf('.') ?? -1;
        if (dot != 32 || !Guid.TryParseExact(token![..dot], "N", out var id)) return null;
        var share = await stores.RecordingShares.GetAsync(id);
        if (share is null || !share.Works(clock.GetUtcNow())) return null;
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Hash(token[(dot + 1)..])), Encoding.ASCII.GetBytes(share.SecretHash))) return null;
        var item = await stores.Items.GetAsync(share.ItemId);
        if (item is null) return null;
        try { var asset = await RequirePlayableAsync(item); return new SharedRecording(share, item, asset.ContentType, asset.FileName); }
        catch (Exception e) when (e is NotFoundException or DomainException) { return null; }
    }

    public async Task<Stream> OpenAsync(SharedRecording r) =>
        stores.Media.OpenRead(await stores.Media.FindCurrentAsync(r.Item.MediaSourceItemId) ?? throw new NotFoundException("The recording is missing."));

    /// <summary>History: the link was opened ("page") or the file downloaded ("download").</summary>
    public Task OpenedAsync(SharedRecording r, string how) =>
        stores.Audit.AppendAsync(null, "link", "speak", r.Item.Id, "recording.share_opened", AuditChain.Details(("share", r.Share.Id), ("how", how)));

    /// <summary>The links made for this recording (every version of it), newest first. Seen by those who may send links (MayShare).</summary>
    public async Task<IReadOnlyList<ShareRow>> ListAsync(User actor, Guid itemId)
    {
        var item = await stores.RequireItemAsync(itemId);
        RequireMayShare(actor, item);
        var now = clock.GetUtcNow();
        var shares = new List<RecordingShare>();
        foreach (var s in await stores.RecordingShares.ListAsync())
            if (s.ItemId == itemId || (await stores.Items.GetAsync(s.ItemId))?.MediaSourceItemId == item.MediaSourceItemId) shares.Add(s);
        shares = [.. shares.OrderByDescending(s => s.CreatedAt)];
        var names = new Dictionary<Guid, string>();
        foreach (var by in shares.Select(s => s.CreatedBy).Distinct()) names[by] = (await stores.Users.GetAsync(by))?.Name ?? "Someone";
        return [.. shares.Select(s => new ShareRow(s.Id, names[s.CreatedBy], s.CreatedAt, s.Until, s.Via, s.Recipients, s.Works(now), s.Works(now)))];
    }

    /// <summary>A link made for an email that could not be sent: stopped, so it never works.</summary>
    public async Task ForgetAsync(Guid shareId)
    {
        if (await stores.RecordingShares.GetAsync(shareId) is { } s) await stores.RecordingShares.UpsertAsync(s.Id, s with { StoppedAt = clock.GetUtcNow() });
    }

    /// <summary>The words put in an email: what the link opens and until when.</summary>
    public async Task<string> EmailLinesAsync(Item item, SharedLink link)
    {
        var video = (await stores.Media.FindCurrentAsync(item.MediaSourceItemId))?.ContentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true;
        return $"\r\nWatch or download the {(video ? "video" : "recording")} here (the link works until {link.Until:d MMMM yyyy}):\r\n{link.Url}\r\n";
    }

    /// <summary>Stops a link at once (anyone who may download the recording).</summary>
    public async Task StopAsync(User actor, Guid itemId, Guid shareId)
    {
        var item = await stores.RequireItemAsync(itemId);
        RequireMayShare(actor, item);
        var share = await stores.RecordingShares.GetAsync(shareId);
        if (share is null || (share.ItemId != itemId && (await stores.Items.GetAsync(share.ItemId))?.MediaSourceItemId != item.MediaSourceItemId))
            throw new NotFoundException("That link does not exist.");
        if (share.StoppedAt is not null) return;
        await stores.RecordingShares.UpsertAsync(share.Id, share with { StoppedAt = clock.GetUtcNow(), StoppedBy = actor.Id });
        await stores.Audit.AppendAsync(actor.Id, actor.IsAdmin ? "admin" : "user", "speak", itemId, "recording.share_stopped", AuditChain.Details(("share", share.Id)));
    }
}
