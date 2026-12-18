using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.WebUtilities;

namespace TeamTrack.Services;

/// <summary>Reads an invitation code without following or redirecting to pasted URLs.</summary>
public static class InvitationCodeParser
{
    public const int MaximumInputLength = 2048;
    public const int CodeLength = 43;

    public static bool IsCode([NotNullWhen(true)] string? value)
    {
        if (value is not { Length: CodeLength })
        {
            return false;
        }

        foreach (var character in value)
        {
            if (character is not (>= 'A' and <= 'Z' or >= 'a' and <= 'z'
                or >= '0' and <= '9' or '-' or '_'))
            {
                return false;
            }
        }

        return true;
    }

    public static bool TryParse(string? input, [NotNullWhen(true)] out string? code)
    {
        code = null;
        if (string.IsNullOrWhiteSpace(input) || input.Length > MaximumInputLength)
        {
            return false;
        }

        var value = input.Trim();
        if (IsCode(value))
        {
            code = value;
            return true;
        }

        Uri? link;
        if (value.StartsWith("/", StringComparison.Ordinal))
        {
            if (value.StartsWith("//", StringComparison.Ordinal)
                || !Uri.TryCreate(new Uri("https://teamtrack.invalid"), value, out link))
            {
                return false;
            }
        }
        else if (!Uri.TryCreate(value, UriKind.Absolute, out link))
        {
            return false;
        }

        if (link.Scheme is not ("https" or "http") || !string.IsNullOrEmpty(link.UserInfo)
            || !link.AbsolutePath.TrimEnd('/').EndsWith("/Projects/Join", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var query = QueryHelpers.ParseQuery(link.Query);
        if (!query.TryGetValue("code", out var values) || values.Count != 1 || !IsCode(values[0]))
        {
            return false;
        }

        code = values[0]!;
        return true;
    }
}
