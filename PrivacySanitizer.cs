using System.Text.RegularExpressions;

namespace EnglishLeadBot;

public static partial class PrivacySanitizer
{
    public static string SanitizeLeadText(string rawText)
    {
        var sanitized = Url().Replace(rawText, "[url-removed]");
        sanitized = EmailAddress().Replace(sanitized, "[email-removed]");
        sanitized = TelegramUsername().Replace(sanitized, "[telegram-username-removed]");
        return PhoneNumber().Replace(sanitized, "[phone-removed]");
    }

    [GeneratedRegex("(?<![\\p{L}\\p{N}_])@[\\p{L}\\p{N}_]{3,}", RegexOptions.CultureInvariant)]
    private static partial Regex TelegramUsername();

    [GeneratedRegex("[A-Z0-9._%+-]+@[A-Z0-9.-]+\\.[A-Z]{2,}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EmailAddress();

    [GeneratedRegex("(?<!\\d)(?:\\+?\\d[\\d\\s()\\-]{7,}\\d)(?!\\d)", RegexOptions.CultureInvariant)]
    private static partial Regex PhoneNumber();

    [GeneratedRegex("https?://\\S+|www\\.\\S+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Url();
}
