using System.Text.RegularExpressions;

namespace NuvemDisk.Security;

public static partial class LogSanitizer
{
    public static string Sanitize(string? input)
    {
        if (string.IsNullOrEmpty(input))
            return string.Empty;

        var result = input;
        result = LoginTokenRegex().Replace(result, "token=[REDACTED]");
        result = ApiHashRegex().Replace(result, "$1[REDACTED]");
        result = BotTokenRegex().Replace(result, "[BOT_TOKEN_REDACTED]");
        result = Hex32Regex().Replace(result, "[HEX32_REDACTED]");
        result = PhoneRegex().Replace(result, "+**[PHONE_REDACTED]");
        return result;
    }

    [GeneratedRegex(@"token=[A-Za-z0-9_\-+/=]+", RegexOptions.IgnoreCase)]
    private static partial Regex LoginTokenRegex();

    [GeneratedRegex(@"(api_hash|password|secret|authorization|session_key)\s*[:=]\s*[^\s,;""']+", RegexOptions.IgnoreCase)]
    private static partial Regex ApiHashRegex();

    [GeneratedRegex(@"\b\d{8,12}:[A-Za-z0-9_-]{30,}\b")]
    private static partial Regex BotTokenRegex();

    [GeneratedRegex(@"\b[0-9a-f]{32}\b", RegexOptions.IgnoreCase)]
    private static partial Regex Hex32Regex();

    [GeneratedRegex(@"\+\d{7,15}\b")]
    private static partial Regex PhoneRegex();
}
