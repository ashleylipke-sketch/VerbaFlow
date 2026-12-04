using VerbaFlow.Core.Domain;

namespace VerbaFlow.Api;

/// <summary>
/// Who may read the Support: errors page. VerbaFlow support users always may. Named people of the organisation that runs
/// VerbaFlow (setting <c>Support:ErrorViewers</c>, a comma list of email addresses) may too, while keeping their own role,
/// so the owner need not switch to a support user. Personal accounts never may, and nobody else's administrators either.
/// </summary>
public sealed class SupportAccess(IEnumerable<string> viewers)
{
    private readonly HashSet<string> _viewers = viewers.Select(v => v.Trim()).Where(v => v.Contains('@'))
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public int Count => _viewers.Count;

    public static SupportAccess From(IConfiguration config) =>
        new((config["Support:ErrorViewers"] ?? "").Split([',', ';'], StringSplitOptions.RemoveEmptyEntries));

    public bool SeesErrors(User u) => u.IsSupport
        || (!u.Individual && u.OrganisationId is null && u.Email is { Length: > 0 } e && _viewers.Contains(e.Trim()));
}
