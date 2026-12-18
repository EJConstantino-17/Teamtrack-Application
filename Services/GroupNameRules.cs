using System.Text;

namespace TeamTrack.Services;

public static class GroupNameRules
{
    public const int MaximumLength = 150;

    // Preserve spelling, punctuation and accents. SQL's configured name-key
    // collation handles case-insensitive comparison for both checks and indexes.
    public static string Normalize(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        var result = new StringBuilder(name.Length);
        var pendingSpace = false;
        foreach (var character in name)
        {
            if (char.IsWhiteSpace(character))
            {
                pendingSpace = result.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                result.Append(' ');
                pendingSpace = false;
            }

            result.Append(character);
        }

        return result.ToString();
    }

    public static string? Validate(string? name)
    {
        var normalized = Normalize(name);
        if (normalized.Length == 0)
        {
            return "Enter a name for the new group.";
        }

        return normalized.Length > MaximumLength
            ? $"Use a group name with no more than {MaximumLength} characters."
            : null;
    }
}
