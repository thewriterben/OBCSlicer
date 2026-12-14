using System.Globalization;

namespace ObcSlice;

/// <summary>One G-code line, read in the strict subset of docs/specs/GCODE-CHECK.md.
/// Names are upper case. A traditional parameter's name is its letter and its value
/// the rest of the token (empty when the letter stands alone).</summary>
public sealed record GcodeLine(
    string StrName, bool BTraditional, IReadOnlyList<KeyValuePair<string, string>> AParams);

/// <summary>
/// Reads G-code the way the check needs it read: in a subset narrow enough that this
/// reader and Klipper's own (klippy/gcode.py, `_process_commands`) cannot disagree
/// about what a line says. Anything outside the subset is an error, never a guess.
/// The reasons for each rule are in docs/specs/GCODE-CHECK.md, section "Syntax".
/// </summary>
public static class GcodeSyntax
{
    public const int NMaxCodeChars = 4096;
    public const int NMaxNumberChars = 32;

    /// <summary>Null with a null error for a blank or comment-only line; null with
    /// an error for a line outside the subset. <paramref name="strKind"/> is the
    /// finding kind the error belongs to.</summary>
    public static GcodeLine? Parse(string strRaw, out string? strKind, out string? strError)
    {
        strKind = null;
        strError = null;
        string str = strRaw.EndsWith('\r') ? strRaw[..^1] : strRaw;
        // A control character anywhere, in a comment too: a reader that ended lines
        // at a lone CR would see a command where Klipper sees the rest of a comment.
        foreach (char c in str)
            if (c != '\t' && (c < ' ' || c == '\u007f'))
                return Fail("unreadable_line", "a control character other than a tab", out strKind, out strError);
        int nComment = str.IndexOf(';');
        if (nComment >= 0)
            str = str[..nComment];
        if (str.Length > NMaxCodeChars)
            return Fail("unreadable_line", $"more than {NMaxCodeChars} characters before any comment", out strKind, out strError);
        foreach (char c in str)
        {
            if (c != '\t' && (c < ' ' || c > '~'))
                return Fail("unreadable_line", "a character outside printable ASCII before any comment", out strKind, out strError);
            if (c is '"' or '\'' or '#' or '\\' or '*')
                return Fail("unreadable_line", "a quote, '#', backslash or '*' before any comment", out strKind, out strError);
        }
        string[] astr = str.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (astr.Length == 0)
            return null;

        string strName = astr[0].ToUpperInvariant();
        bool bTraditional = BIsTraditionalName(strName);
        if (!bTraditional && !BIsExtendedName(strName))
            return Fail("unreadable_line", "a command name that is not letters followed by digits", out strKind, out strError);

        List<KeyValuePair<string, string>> aParams = new();
        HashSet<string> oSeen = new(StringComparer.Ordinal);
        for (int i = 1; i < astr.Length; i++)
        {
            string strKey, strValue;
            if (bTraditional)
            {
                string strToken = astr[i].ToUpperInvariant();
                if (strToken[0] is < 'A' or > 'Z')
                    return Fail("unreadable_line", $"parameter {i} of {strName} does not start with a letter", out strKind, out strError);
                strKey = strToken[..1];
                strValue = strToken[1..];
                if (strValue.Length > 0 && !BTryNumber(strValue, out _))
                    return Fail("bad_number", $"parameter {strKey} of {strName} is not a letter followed by a plain decimal number", out strKind, out strError);
            }
            else
            {
                int nEq = astr[i].IndexOf('=');
                if (nEq <= 0 || astr[i].IndexOf('=', nEq + 1) >= 0)
                    return Fail("unreadable_line", $"parameter {i} of {strName} is not of the form NAME=VALUE", out strKind, out strError);
                strKey = astr[i][..nEq].ToUpperInvariant();
                strValue = astr[i][(nEq + 1)..];
                if (!BIsExtendedParamName(strKey))
                    return Fail("unreadable_line", $"parameter {i} of {strName} has a name that is not letters, digits and '_'", out strKind, out strError);
            }
            if (!oSeen.Add(strKey))
                return Fail("duplicate_parameter", $"parameter {strKey} of {strName} is given twice", out strKind, out strError);
            aParams.Add(new(strKey, strValue));
        }
        return new GcodeLine(strName, bTraditional, aParams);
    }

    private static GcodeLine? Fail(string strKindIn, string strErrorIn, out string? strKind, out string? strError)
    {
        strKind = strKindIn;
        strError = strErrorIn;
        return null;
    }

    /// <summary>One letter, then digits, then at most one '.' and more digits: `G1`,
    /// `M104`, `T0`, `G92.1`. Klipper's `is_traditional_gcode` accepts these.</summary>
    public static bool BIsTraditionalName(string str)
    {
        if (str.Length < 2 || str[0] is < 'A' or > 'Z' || !char.IsAsciiDigit(str[1]))
            return false;
        int i = 1;
        while (i < str.Length && char.IsAsciiDigit(str[i])) i++;
        if (i == str.Length) return true;
        if (str[i] != '.' || i + 1 == str.Length) return false;
        for (i++; i < str.Length; i++)
            if (!char.IsAsciiDigit(str[i])) return false;
        return true;
    }

    /// <summary>Letters and '_', then digits only at the end: `START_PRINT`,
    /// `SAVE_CONFIG`, `SET_NOTE2`. Klipper builds the name from the first run of
    /// letters and the digits after it, so a name with digits in the middle
    /// (`T0_LOAD`) would be dispatched as something else (`T0`); it is not a name here.</summary>
    public static bool BIsExtendedName(string str)
    {
        int i = 0;
        while (i < str.Length && (str[i] is >= 'A' and <= 'Z' || str[i] == '_')) i++;
        if (i == 0) return false;
        for (; i < str.Length; i++)
            if (!char.IsAsciiDigit(str[i])) return false;
        return true;
    }

    public static bool BIsExtendedParamName(string str)
    {
        if (str.Length == 0 || !(str[0] is >= 'A' and <= 'Z' || str[0] == '_'))
            return false;
        foreach (char c in str)
            if (!(c is >= 'A' and <= 'Z' || c == '_' || char.IsAsciiDigit(c))) return false;
        return true;
    }

    /// <summary>A plain decimal: optional sign, digits with at most one '.', at least
    /// one digit. No exponent (Klipper would split `1E3` at the E), no hex, no
    /// `nan` or `inf`, no group separators.</summary>
    public static bool BTryNumber(string str, out decimal dValue)
    {
        dValue = 0;
        if (str.Length == 0 || str.Length > NMaxNumberChars)
            return false;
        int i = str[0] is '+' or '-' ? 1 : 0;
        int nDigits = 0, nDots = 0;
        for (; i < str.Length; i++)
        {
            if (char.IsAsciiDigit(str[i])) nDigits++;
            else if (str[i] == '.') nDots++;
            else return false;
        }
        if (nDigits == 0 || nDots > 1)
            return false;
        return decimal.TryParse(
            str, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out dValue);
    }

    /// <summary>The shortest plain text of a decimal: no trailing zeros, no exponent.</summary>
    public static string StrNumber(decimal d)
    {
        string str = d.ToString("0.############################", CultureInfo.InvariantCulture);
        return str == "-0" ? "0" : str;
    }
}
