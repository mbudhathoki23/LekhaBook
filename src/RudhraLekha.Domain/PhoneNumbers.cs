namespace RudhraLekha.Domain;

/// <summary>
/// Phone numbers used as a sign-in name. One canonical form is stored and compared, so
/// "+977 984-1234567", "00977 9841234567" and "9841234567" are the same account.
/// </summary>
public static class PhoneNumbers
{
    public const int MinDigits = 7;
    public const int MaxDigits = 15;
    private const string NepalCode = "977";

    /// <summary>
    /// Returns the digits only, without a "+", "00" or Nepal country code (977) prefix, or null when the
    /// text is not a phone number. Spaces, dashes, dots and brackets are ignored; any other character
    /// (a letter, or "@" of an email) makes it not a phone number. Nepali digits count as digits.
    /// </summary>
    public static string? Normalize(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return null;
        }

        var digits = new System.Text.StringBuilder(input.Length);
        foreach (var c in input.Trim())
        {
            if (char.IsAsciiDigit(c))
            {
                digits.Append(c);
            }
            else if (c is >= '०' and <= '९')
            {
                digits.Append((char)('0' + (c - '०')));
            }
            else if (c is ' ' or '-' or '.' or '(' or ')' || (c == '+' && digits.Length == 0))
            {
                continue;
            }
            else
            {
                return null;
            }
        }

        var text = digits.ToString();
        if (text.StartsWith("00", StringComparison.Ordinal))
        {
            text = text[2..];
        }

        // Nepal numbers are 10 digits (mobiles 98/97...). Keep other countries' full numbers as typed.
        if (text.Length == NepalCode.Length + 10 && text.StartsWith(NepalCode, StringComparison.Ordinal))
        {
            text = text[NepalCode.Length..];
        }

        return text.Length is >= MinDigits and <= MaxDigits ? text : null;
    }

    /// <summary>True when the sign-in text should be treated as an email, not a phone number.</summary>
    public static bool LooksLikeEmail(string? input) => input?.Contains('@') == true;
}
