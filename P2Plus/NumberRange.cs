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

    /// <summary>
    /// True when the two patterns can give the same number. Every part has a fixed width, so they overlap exactly when
    /// they are equally long and agree at each place: a digit part matches any digit, a letter only the same letter.
    /// </summary>
    public static bool Overlaps(string a, string b)
    {
        var x = Shape(a);
        var y = Shape(b);
        if (x is null || y is null || x.Count != y.Count) return false;
        for (int i = 0; i < x.Count; i++)
        {
            char p = x[i], q = y[i];
            bool fits = p == '\0' ? q == '\0' || char.IsAsciiDigit(q) : q == '\0' ? char.IsAsciiDigit(p) : p == q;
            if (!fits) return false;
        }
        return true;
    }

    private static List<char>? Shape(string pattern)
    {
        var tokens = Parse(pattern, out _);
        if (tokens is null) return null;
        var shape = new List<char>();
        foreach (var t in tokens)
            switch (t)
            {
                case Literal l: shape.Add(char.ToUpperInvariant(l.Value)); break;
                case DatePart d: shape.AddRange(Enumerable.Repeat('\0', d.Format.Length)); break;
                case Counter c: shape.AddRange(Enumerable.Repeat('\0', c.Width)); break;
            }
        return shape;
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