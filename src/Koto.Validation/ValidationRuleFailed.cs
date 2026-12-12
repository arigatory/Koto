using System.Text;
using Koto.Domain;

namespace Koto.Validation;

/// <summary>
/// A FluentValidation rule that is not backed by a domain factory failed (e.g. <c>NotEmpty()</c>,
/// <c>Length()</c>, <c>MustAsync()</c>). The code names the rule, because the code carries the meaning:
/// <c>NotEmpty()</c> fails with <c>validation.not-empty.failed</c>, <c>MaximumLength()</c> with
/// <c>validation.maximum-length.failed</c>, <c>.WithErrorCode("ORDER_TOO_BIG")</c> with
/// <c>validation.order-too-big.failed</c>; a rule that names a full code of its own
/// (<c>.WithErrorCode("shop.order.too-big")</c>) keeps it. <see cref="Rule"/> travels as the <c>rule</c> detail.
/// </summary>
public sealed record ValidationRuleFailed : Error
{
    /// <summary>Creates the error for <paramref name="rule"/> with the rule's own <paramref name="message"/>.</summary>
    public ValidationRuleFailed(string rule, string message)
        : base(CodeFor(rule), message)
    {
        Rule = rule;
    }

    /// <summary>The failed rule's code, e.g. <c>NotEmptyValidator</c> or a custom <c>WithErrorCode</c> value.</summary>
    public string Rule { get; }

    private static string CodeFor(string rule)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rule);
        if (ErrorCode.IsValid(rule))
            return rule;

        var name = rule.EndsWith("Validator", StringComparison.Ordinal) && rule.Length > "Validator".Length
            ? rule[..^"Validator".Length]
            : rule;
        return $"validation.{Kebab(name)}.failed";
    }

    // NotEmpty → not-empty, ORDER_TOO_BIG → order-too-big, "binding" → binding.
    private static string Kebab(string name)
    {
        var kebab = new StringBuilder(name.Length + 8);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsAsciiLetterOrDigit(c))
            {
                var wordStarts = char.IsAsciiLetterUpper(c) && i > 0
                    && (char.IsAsciiLetterLower(name[i - 1]) || char.IsAsciiDigit(name[i - 1])
                        || (i + 1 < name.Length && char.IsAsciiLetterLower(name[i + 1]) && char.IsAsciiLetterUpper(name[i - 1])));
                if (wordStarts && kebab.Length > 0 && kebab[^1] != '-')
                    kebab.Append('-');
                kebab.Append(char.ToLowerInvariant(c));
            }
            else if (kebab.Length > 0 && kebab[^1] != '-')
            {
                kebab.Append('-');
            }
        }

        var code = kebab.ToString().Trim('-');
        return code.Length == 0 ? "rule" : code;
    }
}
