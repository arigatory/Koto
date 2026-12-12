using Koto.Domain;

namespace Koto.Api.AspNetCore;

/// <summary>The request could not be read: malformed JSON, a value of the wrong type (HTTP 400).</summary>
/// <param name="Message">What the reader reported.</param>
public sealed record RequestIsMalformed(string Message) : Error("general.request.malformed", Message);
