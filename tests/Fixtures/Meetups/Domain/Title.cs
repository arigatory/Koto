using Koto.Domain;

namespace Meetups.Domain;

public sealed record TitleIsBlank() : Error("meetups.title.blank", "A meetup needs a title.");

public sealed record TitleIsTooLong(int MaxLength) : Error("meetups.title.too-long", "The title is too long.");

/// <summary>What a meetup is called.</summary>
public sealed record Title
{
    /// <summary>A title is at most this long.</summary>
    public const int MaxLength = 60;

    private Title(string text) => Text = text;

    public string Text { get; }

    public static Result<Title> Create(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return new TitleIsBlank();
        if (text.Length > MaxLength) return new TitleIsTooLong(MaxLength);

        return new Title(text.Trim());
    }
}
