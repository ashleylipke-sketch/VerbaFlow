namespace VerbaFlow.Core.Domain;

/// <summary>
/// One person's reading support (owner chose it, 2026-12-04, for people with dyslexia and other learning difficulties):
/// an easier-to-read display, read aloud, and simpler wording of AI-written text. Each person switches it on for
/// themselves. It is a display choice, so it is never written to History and never shown to anyone else.
/// </summary>
/// <param name="On">The one switch: when off, VerbaFlow looks and behaves as usual whatever the other choices say.</param>
/// <param name="Display">Easier-to-read display: font, size, spacing and background below.</param>
/// <param name="Font">standard, lexend, atkinson, opendyslexic, verdana.</param>
/// <param name="Size">Text size in percent: 100, 115, 130 or 150.</param>
/// <param name="Spacing">normal, wide or wider (letters, words and lines).</param>
/// <param name="Background">none, cream, blue, green, yellow, peach or grey.</param>
/// <param name="Ruler">A reading ruler: a band that follows the pointer to keep the eye on one line.</param>
/// <param name="ReadAloud">Read aloud buttons on recordings, and a Read button for any selected text.</param>
/// <param name="Rate">Reading speed, 0.5 to 1.5 (1 = normal).</param>
/// <param name="SimplerWording">A Simpler wording button on a meeting's summary, action points and minutes.</param>
public sealed record ReadingSupport(Guid Id, bool On, bool Display, string Font, int Size, string Spacing, string Background, bool Ruler,
    bool ReadAloud, double Rate, bool SimplerWording)
{
    public static readonly string[] Fonts = ["standard", "lexend", "atkinson", "opendyslexic", "verdana"];
    public static readonly int[] Sizes = [100, 115, 130, 150];
    public static readonly string[] Spacings = ["normal", "wide", "wider"];
    public static readonly string[] Backgrounds = ["none", "cream", "blue", "green", "yellow", "peach", "grey"];

    /// <summary>What a person has before choosing anything: switched off, with the choices it starts with once switched on.</summary>
    public static ReadingSupport Default(Guid id) => new(id, false, true, "lexend", 115, "wide", "cream", false, true, 1.0, true);

    /// <summary>Unknown choices become the default ones, and the speed is kept within reach.</summary>
    public ReadingSupport Tidy(Guid id)
    {
        var d = Default(id);
        return this with
        {
            Id = id,
            Font = Fonts.Contains(Font) ? Font : d.Font,
            Size = Sizes.Contains(Size) ? Size : d.Size,
            Spacing = Spacings.Contains(Spacing) ? Spacing : d.Spacing,
            Background = Backgrounds.Contains(Background) ? Background : d.Background,
            Rate = double.IsFinite(Rate) ? Math.Round(Math.Clamp(Rate, 0.5, 1.5), 2) : 1.0,
        };
    }
}

/// <summary>
/// A meeting's summary, action points and minutes rewritten in plain, easy-to-read words (reading support). Made from one
/// version of the AI text (<paramref name="OutputsFingerprint"/>), so it is out of date once that text changes.
/// Kept by item id; deleted with the recording.
/// </summary>
public sealed record SimplerWording(Guid Id, string OutputsFingerprint, string Engine, DateTimeOffset MadeAt,
    string? Summary, IReadOnlyList<string> ActionPoints, string? Minutes);
