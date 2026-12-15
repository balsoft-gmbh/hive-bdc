using System.Globalization;
using System.Text;

namespace Balsoft.Hive.BDC.P2Plus;

/// <summary>
/// A company's number range for the invoices made in Hive BDC: literal text, parts of the invoice date ({yyyy}, {yy},
/// {MM}) and one counter whose width is the number of n ({nn} gives 06). "B{yy}{MM}/{nn}" gives B2611/06. The counter
/// counts per period: it starts at 1 whenever the text around it changes, so a monthly pattern counts per month.
/// </summary>
public static class NumberRange
{
    public const int MaxLength = 30;

    private abstract record Token;
    private sealed record Literal(char Value) : Token;
    private sealed record DatePart(string Format) : Token;
    private sealed record Counter(int Width) : Token;

    /// <summary>Why the pattern cannot be used; null when it can. An empty pattern is no range at all, which is allowed.</summary>
    public static string? Problem(string pattern)
    {
        if (pattern.Trim().Length == 0) return null;
        if (Parse(pattern, out var problem) is not { } tokens) return problem;
        if (tokens.Count(t => t is Counter) != 1) return $"The number pattern {pattern} needs exactly one counter such as {{nnnn}}.";
        if (tokens.Sum(t => t switch { Literal => 1, DatePart d => d.Format.Length, Counter c => c.Width, _ => 0 }) > MaxLength)
            return $"The number pattern {pattern} gives numbers longer than {MaxLength} characters.";
        return null;
    }

    /// <summary>The counter's period: the pattern with the date filled in and the counter left as {n}.</summary>
    public static string Period(string pattern, DateOnly date) => Build(pattern, date, null);

    public static string Format(string pattern, DateOnly date, long counter) => Build(pattern, date, counter);

    /// <summary>The highest counter the pattern can print.</summary>
    public static long Last(string pattern)
        => Parse(pattern, out _)?.OfType<Counter>().FirstOrDefault() is { } c ? (long)Math.Pow(10, c.Width) - 1 : 0;

    /// <summary>The counter inside a number that fits the pattern on that date ("B2611/10" is 10); null when it does not fit.</summary>
    public static long? CounterOf(string pattern, DateOnly date, string number)
    {
        if (pattern.Trim().Length == 0 || Problem(pattern) is not null) return null;
        var around = Period(pattern, date).Split("{n}");
        string text = number.Trim();
        if (text.Length <= around[0].Length + around[1].Length || !text.StartsWith(around[0], StringComparison.OrdinalIgnoreCase)
            || !text.EndsWith(around[1], StringComparison.OrdinalIgnoreCase)) return null;
        string digits = text[around[0].Length..^around[1].Length];
        return digits.All(char.IsAsciiDigit) && long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out long counter)
               && counter <= Last(pattern) && string.Equals(Format(pattern, date, counter), text, StringComparison.OrdinalIgnoreCase) ? counter : null;
    }

    private static string Build(string pattern, DateOnly date, long? counter)
    {
        var tokens = Parse(pattern, out var problem) ?? throw new ArgumentException(problem, nameof(pattern));
        var sb = new StringBuilder();
        foreach (var t in tokens)
            switch (t)
            {
                case Literal l: sb.Append(l.Value); break;
                case DatePart d: sb.Append(date.ToString(d.Format, CultureInfo.InvariantCulture)); break;
                case Counter c: sb.Append(counter is { } n ? n.ToString(new string('0', c.Width), CultureInfo.InvariantCulture) : "{n}"); break;
            }
        return sb.ToString();
    }

    private static List<Token>? Parse(string pattern, out string? problem)
    {
        problem = null;
        var tokens = new List<Token>();
        string p = pattern.Trim();
        for (int i = 0; i < p.Length; i++)
        {
            char ch = p[i];
            if (ch == '{')
            {
                int end = p.IndexOf('}', i + 1);
                if (end < 0)
                {
                    problem = $"The number pattern {pattern} has a {{ without }}.";
                    return null;
                }
                string name = p[(i + 1)..end];
                if (name is "yyyy" or "yy" or "MM") tokens.Add(new DatePart(name));
                else if (name.Length is > 0 and <= 9 && name.All(c => c == 'n')) tokens.Add(new Counter(name.Length));
                else
                {
                    problem = $"The number pattern {pattern} has the unknown part {{{name}}}; use {{yyyy}}, {{yy}}, {{MM}} and one {{nnnn}}.";
                    return null;
                }
                i = end;
            }
            else if (char.IsAsciiLetterOrDigit(ch) || ch is '-' or '/' or '.' or '_')
                tokens.Add(new Literal(ch));
            else
            {
                problem = $"The number pattern {pattern} has the character '{ch}'; use letters, digits, - / . and _.";
                return null;
            }
        }
        return tokens;
    }
}