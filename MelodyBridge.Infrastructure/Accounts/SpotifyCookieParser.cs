using System;

namespace MelodyBridge.Infrastructure.Accounts;

/// <summary>
/// Extracts only the <c>sp_dc</c> cookie value from user input: bare token,
/// <c>sp_dc=...</c> pair, full <c>Cookie</c> header, or Netscape <c>cookies.txt</c>.
/// Other session cookies (<c>sp_key</c>, <c>sp_t</c>, etc.) are intentionally discarded.
/// </summary>
public static class SpotifyCookieParser
{
    public static string ExtractSpDc(string? raw)
    {
        var value = (raw ?? string.Empty).Trim();
        if (value.Length == 0)
            return string.Empty;

        // 1. Netscape cookies.txt format (tab-delimited, 7 fields).
        if (value.Contains('\n') || value.Contains('\r') || value.Contains('\t'))
        {
            foreach (var rawLine in value.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var line = rawLine.Trim();
                if (line.Length == 0)
                    continue;
                if (line.StartsWith("#HttpOnly_", StringComparison.OrdinalIgnoreCase))
                    line = line["#HttpOnly_".Length..];
                else if (line.StartsWith('#'))
                    continue;

                var parts = line.Split('\t');
                if (parts.Length >= 7
                    && parts[5].Trim().Equals("sp_dc", StringComparison.OrdinalIgnoreCase))
                {
                    return parts[6].Trim().Trim('"');
                }
            }
        }

        // 2. Semicolon-separated Cookie header or "sp_dc=..." assignment.
        foreach (var part in value.Split(
            new[] { ';', '\r', '\n' },
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.StartsWith("sp_dc=", StringComparison.OrdinalIgnoreCase))
                return part["sp_dc=".Length..].Trim().Trim('"');
        }

        // 3. Fallback: bare cookie value (ignore Netscape comments without sp_dc).
        if (value.StartsWith('#') || value.Contains('\n'))
            return string.Empty;

        return value.Trim('"');
    }
}
