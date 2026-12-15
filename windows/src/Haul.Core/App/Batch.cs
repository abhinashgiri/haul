using System.Globalization;
using System.Text;

namespace Haul.Core.App;

/// <summary>What <see cref="Batch.Expand"/> made of a pattern.</summary>
public sealed record BatchExpansion
{
    /// <summary>The links, in order (at most the limit asked for).</summary>
    public IReadOnlyList<string> Urls { get; init; } = [];
    /// <summary>How many links the whole pattern makes (may be more than <see cref="Urls"/>).</summary>
    public long Total { get; init; }
    /// <summary>The pattern makes more links than the limit; only the first ones are in <see cref="Urls"/>.</summary>
    public bool TooMany { get; init; }
    /// <summary>Why the pattern can't be used, in plain words; null when it's fine.</summary>
    public string? Error { get; init; }
    public bool Ok => Error is null && !TooMany && Urls.Count > 0;
}

/// <summary>
/// IDM's "Add batch download": one pattern → many links.
/// <list type="bullet">
/// <item><c>[1-100]</c> numbers; <c>[001-100]</c> keeps the zeros (001, 002 … 100); <c>[100-1]</c> counts down.</item>
/// <item><c>[0-100:5]</c> every 5th number (0, 5, 10 … 100).</item>
/// <item><c>[a-z]</c>, <c>[A-Z]</c> letters, also with a step (<c>[a-z:2]</c>).</item>
/// <item><c>{jpg,png,gif}</c> a list of choices.</item>
/// <item>Several of these in one link make every combination; the leftmost changes slowest
///   (<c>x[1-2]y[a-b]</c> → x1ya, x1yb, x2ya, x2yb).</item>
/// </list>
/// Square brackets that are not a range (like an IPv6 address <c>http://[::1]/</c>) are left as they are.
/// Pure: no network, no store.
/// </summary>
public static class Batch
{
    /// <summary>Most links one batch adds (IDM has no limit, but 10,000 rows is already far more than anyone checks).</summary>
    public const int DefaultLimit = 10_000;

    abstract record Part
    {
        public abstract long Count { get; }
        public abstract string At(long index);
    }

    sealed record Literal(string Text) : Part
    {
        public override long Count => 1;
        public override string At(long index) => Text;
    }

    sealed record NumberRange(long From, long To, long Step, int Width) : Part
    {
        public override long Count => Math.Abs(To - From) / Step + 1;
        public override string At(long index)
        {
            long v = From <= To ? From + index * Step : From - index * Step;
            string digits = Math.Abs(v).ToString(CultureInfo.InvariantCulture).PadLeft(Width, '0');
            return v < 0 ? "-" + digits : digits;
        }
    }

    sealed record LetterRange(char From, char To, int Step) : Part
    {
        public override long Count => Math.Abs(To - From) / Step + 1;
        public override string At(long index) => ((char)(From <= To ? From + index * Step : From - index * Step)).ToString();
    }

    sealed record Choices(string[] Items) : Part
    {
        public override long Count => Items.Length;
        public override string At(long index) => Items[index];
    }

    /// <summary>Number of links the pattern makes, or an error message.</summary>
    public static (long Total, string? Error) Count(string pattern)
    {
        var (parts, error) = Parse(pattern);
        return error is not null ? (0, error) : (Total(parts!), null);
    }

    /// <summary>Expands a pattern into links (see the class summary for the syntax).</summary>
    public static BatchExpansion Expand(string pattern, int limit = DefaultLimit)
    {
        if (string.IsNullOrWhiteSpace(pattern)) return new BatchExpansion { Error = "Type a link with a pattern, e.g. https://example.com/file[001-100].zip" };
        var (parts, error) = Parse(pattern.Trim());
        if (error is not null) return new BatchExpansion { Error = error };
        if (!parts!.Any(p => p is not Literal))
            return new BatchExpansion { Error = "The link has no pattern. Put a range in square brackets, e.g. file[1-20].zip or photo[a-z].jpg." };
        long total = Total(parts!);
        if (total <= 0) return new BatchExpansion { Error = "The pattern makes no links." };
        int take = (int)Math.Min(total, Math.Max(0, limit));
        var urls = new List<string>(take);
        var indexes = new long[parts!.Count];
        var sb = new StringBuilder();
        for (int n = 0; n < take; n++)
        {
            sb.Clear();
            for (int i = 0; i < parts.Count; i++) sb.Append(parts[i].At(indexes[i]));
            string candidate = sb.ToString();
            if (LinkDetection.AsWebLink(candidate) is not { } url)
                return new BatchExpansion { Total = total, Error = $"\"{Short(candidate)}\" is not a link Haul can download. Links must start with http://, https://, ftp:// or ftps:// and have no spaces." };
            urls.Add(url.AbsoluteUri);
            // Odometer: the rightmost pattern changes fastest.
            for (int i = parts.Count - 1; i >= 0; i--)
            {
                if (++indexes[i] < parts[i].Count) break;
                indexes[i] = 0;
            }
        }
        return new BatchExpansion { Urls = urls, Total = total, TooMany = total > limit };
    }

    /// <summary>
    /// IDM's wildcard form: every <c>*</c> in <paramref name="address"/> is replaced by the values from
    /// <paramref name="from"/> to <paramref name="to"/> (both numbers, or both single letters), numbers padded with
    /// zeros to <paramref name="zeroPad"/> digits (0 or 1 = no padding).
    /// </summary>
    public static BatchExpansion ExpandWildcard(string address, string from, string to, int zeroPad = 0, int step = 1, int limit = DefaultLimit)
    {
        address = (address ?? "").Trim();
        if (!address.Contains('*')) return new BatchExpansion { Error = "Put a * in the address where the number or letter goes, e.g. https://example.com/photo*.jpg" };
        if (step < 1) return new BatchExpansion { Error = "The step must be 1 or more." };
        from = (from ?? "").Trim();
        to = (to ?? "").Trim();
        Part part;
        if (IsNumber(from) && IsNumber(to))
        {
            if (!TryNumber(from, out long a) || !TryNumber(to, out long b))
                return new BatchExpansion { Error = $"\"From\" and \"to\" can have at most {MaxDigits} digits." };
            if (zeroPad is < 0 or > 18) return new BatchExpansion { Error = "Zero padding must be between 0 and 18 digits." };
            part = new NumberRange(a, b, step, Math.Max(1, zeroPad));
        }
        else if (from.Length == 1 && to.Length == 1 && char.IsAsciiLetter(from[0]) && char.IsAsciiLetter(to[0]) &&
                 char.IsUpper(from[0]) == char.IsUpper(to[0]))
            part = new LetterRange(from[0], to[0], step);
        else
            return new BatchExpansion { Error = "\"From\" and \"to\" must both be numbers (like 1 and 100) or both single letters of the same case (like a and z)." };

        // The address itself may contain brackets (IPv6): treat everything but * literally.
        var parts = new List<Part>();
        string[] pieces = address.Split('*');
        for (int i = 0; i < pieces.Length; i++)
        {
            if (pieces[i].Length > 0) parts.Add(new Literal(pieces[i]));
            if (i < pieces.Length - 1) parts.Add(new Linked(part));
        }
        return ExpandParts(parts, limit);
    }

    /// <summary>The same value in every place (all * of the wildcard form show the same number).</summary>
    sealed record Linked(Part Inner) : Part
    {
        public override long Count => Inner.Count;
        public override string At(long index) => Inner.At(index);
    }

    static BatchExpansion ExpandParts(List<Part> parts, int limit)
    {
        var first = parts.OfType<Linked>().First();
        long total = first.Count;
        int take = (int)Math.Min(total, Math.Max(0, limit));
        var urls = new List<string>(take);
        var sb = new StringBuilder();
        for (long n = 0; n < take; n++)
        {
            sb.Clear();
            foreach (var p in parts) sb.Append(p.At(p is Literal ? 0 : n));
            string candidate = sb.ToString();
            if (LinkDetection.AsWebLink(candidate) is not { } url)
                return new BatchExpansion { Total = total, Error = $"\"{Short(candidate)}\" is not a link Haul can download. Links must start with http://, https://, ftp:// or ftps:// and have no spaces." };
            urls.Add(url.AbsoluteUri);
        }
        return new BatchExpansion { Urls = urls, Total = total, TooMany = total > limit };
    }

    static long Total(List<Part> parts)
    {
        long total = 1;
        foreach (var p in parts)
        {
            try { total = checked(total * p.Count); }
            catch (OverflowException) { return long.MaxValue; }
        }
        return total;
    }

    static (List<Part>? Parts, string? Error) Parse(string pattern)
    {
        var parts = new List<Part>();
        var literal = new StringBuilder();
        int i = 0;
        while (i < pattern.Length)
        {
            char c = pattern[i];
            if (c is '[' or '{')
            {
                char close = c == '[' ? ']' : '}';
                int end = pattern.IndexOf(close, i + 1);
                if (end > i)
                {
                    string inside = pattern[(i + 1)..end];
                    var (part, error) = c == '[' ? ParseRange(inside) : ParseChoices(inside);
                    if (error is not null) return (null, error);
                    if (part is not null)
                    {
                        if (literal.Length > 0) { parts.Add(new Literal(literal.ToString())); literal.Clear(); }
                        parts.Add(part);
                        i = end + 1;
                        continue;
                    }
                }
            }
            literal.Append(c);
            i++;
        }
        if (literal.Length > 0) parts.Add(new Literal(literal.ToString()));
        return (parts, null);
    }

    /// <summary>
    /// "001-100", "0-100:5", "a-z", "Z-A:2". Returns (null, null) when the text isn't meant as a range (e.g. "::1"),
    /// so it stays as typed; an error when it clearly is one but is wrong.
    /// </summary>
    static (Part?, string?) ParseRange(string inside)
    {
        string body = inside.Trim();
        if (body.Length < 3) return (null, null);
        int step = 1;
        int colon = body.LastIndexOf(':');
        if (colon > 0 && body.IndexOf('-', 1) is > 0 and var dashBeforeColon && dashBeforeColon < colon)
        {
            string stepText = body[(colon + 1)..].Trim();
            if (!int.TryParse(stepText, NumberStyles.None, CultureInfo.InvariantCulture, out step))
                return LooksLikeRange(body[..colon]) ? (null, $"The step in [{inside}] must be a whole number, like [0-100:5].") : (null, null);
            if (step < 1) return (null, $"The step in [{inside}] must be 1 or more.");
            body = body[..colon].Trim();
        }
        int dash = body.IndexOf('-', 1);   // skip a leading minus sign
        if (dash <= 0) return (null, null);
        string a = body[..dash].Trim(), b = body[(dash + 1)..].Trim();
        if (a.Length == 0 || b.Length == 0) return (null, null);

        if (IsNumber(a) && IsNumber(b))
        {
            if (!TryNumber(a, out long from) || !TryNumber(b, out long to))
                return (null, $"The numbers in [{inside}] are too big (at most {MaxDigits} digits).");
            // Leading zeros on either side mean "keep this many digits": [001-100] → 001 … 100, [1-010] → 001 … 010.
            int width = HasLeadingZero(a) || HasLeadingZero(b) ? Math.Max(a.TrimStart('-').Length, b.TrimStart('-').Length) : 1;
            return (new NumberRange(from, to, step, width), null);
        }
        if (a.Length == 1 && b.Length == 1 && char.IsAsciiLetter(a[0]) && char.IsAsciiLetter(b[0]))
        {
            if (char.IsUpper(a[0]) != char.IsUpper(b[0])) return (null, $"[{inside}]: use both small letters ([a-z]) or both capitals ([A-Z]).");
            return (new LetterRange(a[0], b[0], step), null);
        }
        if (LooksLikeRange(body)) return (null, $"[{inside}] is not a range Haul understands. Use numbers like [1-100] or [001-100], or letters like [a-z].");
        return (null, null);
    }

    static bool LooksLikeRange(string s)
    {
        if (s.Length < 3) return false;
        int dash = s.IndexOf('-', 1);
        if (dash <= 0) return false;
        string a = s[..dash].Trim(), b = s[(dash + 1)..].Trim();
        return (IsNumber(a) || a.Length == 1 && char.IsAsciiLetter(a[0])) && (IsNumber(b) || b.Length == 1 && char.IsAsciiLetter(b[0]));
    }

    static (Part?, string?) ParseChoices(string inside)
    {
        if (!inside.Contains(',')) return (null, null);   // "{id}" in a link is probably literal
        string[] items = inside.Split(',');
        return (new Choices(items), null);
    }

    static bool IsNumber(string s)
    {
        int start = s.Length > 1 && s[0] == '-' ? 1 : 0;
        if (start >= s.Length) return false;
        for (int i = start; i < s.Length; i++) if (!char.IsAsciiDigit(s[i])) return false;
        return true;
    }

    /// <summary>
    /// Numbers are limited to 18 digits, so every difference, count and value stays far inside a long
    /// (no overflow anywhere, even for "[-9223372036854775808-0]").
    /// </summary>
    const int MaxDigits = 18;

    static bool TryNumber(string s, out long value)
    {
        value = 0;
        string digits = s.TrimStart('-');
        if (digits.Length == 0 || digits.Length > MaxDigits) return false;
        return long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
    }

    static bool HasLeadingZero(string s)
    {
        string digits = s.TrimStart('-');
        return digits.Length > 1 && digits[0] == '0';
    }

    static string Short(string s) => s.Length <= 120 ? s : s[..117] + "…";
}
