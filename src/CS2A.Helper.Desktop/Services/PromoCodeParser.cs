using System.Text.RegularExpressions;

namespace CS2A.Helper.Desktop.Services;

public static class PromoCodeParser
{
    private static readonly HashSet<string> Ignored = new(StringComparer.OrdinalIgnoreCase)
    {
        "ПРОМО", "ПРОМОКОД", "ПРОМОЧАТ", "ПРОМОИЗПОСТА", "ИЗ", "ПОСТА", "ФРИБЕТ", "ФРИБЕТЫ",
        "FREEBET", "FREEBETS", "КЕЙС", "CASE", "АКЦИЯ", "КУПИТЬ", "ПОДПИСКУ", "ПОДПИСКА",
        "БОНУС", "ДЕПОЗИТ", "ПОПОЛНЕНИЕ", "TELEGRAM", "БОТ", "BOT", "HTTP", "HTTPS", "COPY", "ЦЕНА"
    };
    private static readonly Regex Token = new(@"(?<![\p{L}\p{N}])[\p{L}\p{N}]{3,40}(?![\p{L}\p{N}])", RegexOptions.Compiled);
    private static readonly Regex Price = new(@"(?iu)(?:\d+(?:[.,]\d+)?\s*(?:\$|€|₽|руб(?:\.|лей)?|usd)|(?:\$|€|₽)\s*\d+(?:[.,]\d+)?)", RegexOptions.Compiled);
    private static readonly Regex Case = new(@"(?iu)\b(?:КЕЙС|CASE)\b", RegexOptions.Compiled);
    private static readonly Regex Url = new(@"(?iu)(?:https?://|www\.)[^\s]+|\bt\.me/[^\s]+", RegexOptions.Compiled);
    private static readonly Regex Deposit = new(@"(?iu)(?:\+\s*)?\d{1,3}\s*%\s*(?:к\s*)?(?:депозит\w*|deposit\w*)|(?:депозит\w*|deposit\w*)[^\n]{0,40}(?:\+\s*)?\d{1,3}\s*%", RegexOptions.Compiled);

    public static string? Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var value = raw.Trim();
        var start = 0;
        var end = value.Length;
        while (start < end && !char.IsLetterOrDigit(value[start])) start++;
        while (end > start && !char.IsLetterOrDigit(value[end - 1])) end--;
        if (end - start is < 3 or > 40) return null;
        var code = value[start..end].ToUpperInvariant();
        if (code.Any(char.IsWhiteSpace) || !code.All(char.IsLetterOrDigit) || Ignored.Contains(code) ||
            code.StartsWith("ПРОМО", StringComparison.Ordinal) || code.Contains("PROMO")) return null;
        if (!code.Any(char.IsLetter) && !Regex.IsMatch(code, @"^\d{8,32}$")) return null;
        return code;
    }

    public static IReadOnlyList<string> Extract(string message, IEnumerable<string>? entities = null)
    {
        if (string.IsNullOrWhiteSpace(message) || Deposit.IsMatch(message)) return [];
        var explicitCodes = (entities ?? []).Select(Normalize).Where(x => x is not null).Cast<string>().Distinct().ToArray();
        if (explicitCodes.Length > 0) return explicitCodes;
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match quoted in Regex.Matches(message, @"\x60([^\x60\n]{1,80})\x60"))
        {
            if (Url.IsMatch(quoted.Groups[1].Value)) continue;
            if (Normalize(quoted.Groups[1].Value) is { } code) found.Add(code);
        }
        if (found.Count > 0) return found.ToArray();
        foreach (var rawLine in message.Split('\n'))
        {
            var line = Url.Replace(rawLine.Trim(), " ");
            if (line.Length == 0) continue;
            var separatorMatches = Regex.Matches(line, "[—–:-]");
            var sep = separatorMatches.Count == 0 ? -1 : separatorMatches[separatorMatches.Count - 1].Index;
            var marked = Price.IsMatch(line) || Case.IsMatch(line);
            var numericPrefix = sep >= 0 && line[..sep].Any(char.IsDigit);
            if (marked || numericPrefix)
            {
                if (sep >= 0)
                    foreach (Match match in Token.Matches(line[(sep + 1)..]))
                        if (Normalize(match.Value) is { } suffixCode) found.Add(suffixCode);
                continue;
            }
            if (line.Length <= 40 && !line.Any(char.IsWhiteSpace) &&
                (line.Any(char.IsDigit) || line.Any(char.IsUpper)) &&
                Normalize(line) is { } candidate) found.Add(candidate);
        }
        return found.ToArray();
    }
}
