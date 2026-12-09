namespace VerbaFlow.Core.Domain;

/// <summary>
/// A link that lets someone outside VerbaFlow watch or download a recording (owner asked 2026-12-09 to send a meeting's video
/// with its transcript and summary). The link is the permission, so only a SHA-256 of its secret is kept. It works until
/// <see cref="Until"/>, and stops at once when the recording is deleted, its sound or video is removed, or someone stops it.
/// </summary>
public sealed record RecordingShare(Guid Id, Guid ItemId, string SecretHash, Guid CreatedBy, DateTimeOffset CreatedAt, DateTimeOffset Until,
    string Via, int Recipients, DateTimeOffset? StoppedAt = null, Guid? StoppedBy = null)
{
    public bool Works(DateTimeOffset now) => StoppedAt is null && Until > now;
}
