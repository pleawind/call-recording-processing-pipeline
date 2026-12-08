using System.Text.RegularExpressions;

namespace CallPipeline.Core.Masking;

public sealed record MaskResult(string Text, IReadOnlyDictionary<string, int> Counts);

// Replaces personal data with tags. Numbers are masked only when their checksum is valid,
// so dates, times and order numbers stay readable.
public static partial class PiiMasker
{
    public static MaskResult Mask(string text)
    {
        var counts = new Dictionary<string, int>();
        text = Replace(text, EmailRegex(), "EMAIL", counts);
        text = Replace(text, IbanRegex(), "IBAN", counts, IsValidIban);
        text = Replace(text, CardRegex(), "CARD", counts, IsValidCard);
        text = Replace(text, TcknRegex(), "ID_NUMBER", counts, IsValidTckn);
        text = Replace(text, PhoneRegex(), "PHONE", counts);
        text = MaskNames(text, counts);
        return new MaskResult(text, counts);
    }

    public static bool IsValidTckn(string value)
    {
        var d = Digits(value).Select(c => c - '0').ToArray();
        if (d.Length != 11 || d[0] == 0)
            return false;
        var odd = d[0] + d[2] + d[4] + d[6] + d[8];
        var even = d[1] + d[3] + d[5] + d[7];
        return ((odd * 7 - even) % 10 + 10) % 10 == d[9] && d.Take(10).Sum() % 10 == d[10];
    }

    // Luhn checksum.
    public static bool IsValidCard(string value)
    {
        var digits = Digits(value);
        if (digits.Length is < 13 or > 19)
            return false;
        var sum = 0;
        for (var i = 0; i < digits.Length; i++)
        {
            var n = digits[^(i + 1)] - '0';
            if (i % 2 == 1)
                n = n * 2 > 9 ? n * 2 - 9 : n * 2;
            sum += n;
        }
        return sum % 10 == 0;
    }

    // ISO 13616 mod-97 check, Turkish IBANs only (TR + 24 digits).
    public static bool IsValidIban(string value)
    {
        var iban = string.Concat(value.Where(c => !char.IsWhiteSpace(c))).ToUpperInvariant();
        if (iban.Length != 26 || !iban.StartsWith("TR", StringComparison.Ordinal))
            return false;
        var remainder = 0;
        foreach (var c in iban[4..] + iban[..4])
            foreach (var digit in char.IsAsciiLetter(c) ? (c - 'A' + 10).ToString() : c.ToString())
                remainder = (remainder * 10 + (digit - '0')) % 97;
        return remainder == 1;
    }

    // Every known first name becomes [NAME]; up to two capitalised words after it are taken as
    // surnames ("Mert Can Yılmaz"), and any capitalised word before a title too ("Ata Bey").
    // Suffixes stay: "Kerem'e" -> "[NAME]'e".
    private static string MaskNames(string text, Dictionary<string, int> counts)
    {
        text = CapitalisedWordRegex().Replace(text, m =>
            TurkishFirstNames.All.Contains(m.Value) ? "[NAME]" : m.Value);
        text = SurnameRegex().Replace(text, "[NAME]");
        text = TitledNameRegex().Replace(text, m => $"[NAME] {m.Groups["title"].Value}");
        text = AdjacentNamesRegex().Replace(text, "[NAME]");

        var names = NameTagRegex().Count(text);
        if (names > 0)
            counts["NAME"] = names;
        return text;
    }

    private static string Replace(
        string text, Regex regex, string tag, Dictionary<string, int> counts, Func<string, bool>? isValid = null) =>
        regex.Replace(text, m =>
        {
            if (isValid is not null && !isValid(m.Value))
                return m.Value;
            counts[tag] = counts.GetValueOrDefault(tag) + 1;
            return $"[{tag}]";
        });

    private static string Digits(string value) => string.Concat(value.Where(char.IsAsciiDigit));

    [GeneratedRegex(@"[\p{L}\p{N}._%+-]+@[\p{L}\p{N}.-]+\.\p{L}{2,}")]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"\bTR\d{2}(?:\s?\d{4}){5}\s?\d{2}\b", RegexOptions.IgnoreCase)]
    private static partial Regex IbanRegex();

    [GeneratedRegex(@"\b(?:\d[ -]?){12,18}\d\b")]
    private static partial Regex CardRegex();

    [GeneratedRegex(@"\b[1-9]\d{10}\b")]
    private static partial Regex TcknRegex();

    [GeneratedRegex(@"(?<!\d)(?:\+90[\s-]?|0)?\(?[2-5]\d{2}\)?[\s-]?\d{3}[\s-]?\d{2}[\s-]?\d{2}(?!\d)")]
    private static partial Regex PhoneRegex();

    [GeneratedRegex(@"\b\p{Lu}\p{Ll}+")]
    private static partial Regex CapitalisedWordRegex();

    [GeneratedRegex(@"\[NAME\](?:\s+(?:\[NAME\]|(?!(?:Bey|Hanım|Bay|Bayan)\b)\p{Lu}\p{Ll}+)){1,2}")]
    private static partial Regex SurnameRegex();

    [GeneratedRegex(@"\b\p{Lu}\p{Ll}+\s+(?<title>Bey|Hanım|Bay|Bayan)\b")]
    private static partial Regex TitledNameRegex();

    [GeneratedRegex(@"\[NAME\](?:\s+\[NAME\])+")]
    private static partial Regex AdjacentNamesRegex();

    [GeneratedRegex(@"\[NAME\]")]
    private static partial Regex NameTagRegex();
}
