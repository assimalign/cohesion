using System;
using System.Globalization;
using System.Text;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>The fixed POSIX character predicates used by the SQL regex alphabet.</summary>
internal static class SqlRegexCharacters
{
    // A scalar's first symbol represents its POSIX class membership. Its second
    // represents its identity among the explicit literals in this pattern.
    internal const int KindBase = 64;
    internal const int LiteralBase = 256;
    internal const int Count = (int)Kind.Other + 1;
    internal const ulong All = (1UL << Count) - 1;

    [Flags]
    private enum Member
    {
        None = 0, Alnum = 1, Alpha = 2, Ascii = 4, Blank = 8, Control = 16, Digit = 32,
        Graph = 64, Lower = 128, Print = 256, Punct = 512, Space = 1024, Upper = 2048, Word = 4096, Hex = 8192
    }

    internal enum Kind
    {
        AsciiControl, Tab, LineFeed, AsciiWhiteControl, Space, AsciiDigit, HexUpper, HexLower,
        AsciiUpper, AsciiLower, Underscore, AsciiPunct, Upper, Lower, Alpha, Punct, UnicodeSpace,
        LineSeparator, Control, Other
    }

    private const Member Graphic = Member.Graph | Member.Print;
    private const Member Alpha = Graphic | Member.Alpha | Member.Alnum | Member.Word;
    private static readonly Member[] _members =
    [
        Member.Ascii | Member.Control,
        Member.Ascii | Member.Control | Member.Blank | Member.Space,
        Member.Ascii | Member.Control | Member.Space,
        Member.Ascii | Member.Control | Member.Space,
        Member.Ascii | Member.Print | Member.Blank | Member.Space,
        Member.Ascii | Graphic | Member.Alnum | Member.Word | Member.Digit | Member.Hex,
        Member.Ascii | Alpha | Member.Upper | Member.Hex,
        Member.Ascii | Alpha | Member.Lower | Member.Hex,
        Member.Ascii | Alpha | Member.Upper,
        Member.Ascii | Alpha | Member.Lower,
        Member.Ascii | Graphic | Member.Punct | Member.Word,
        Member.Ascii | Graphic | Member.Punct,
        Alpha | Member.Upper, Alpha | Member.Lower, Alpha, Graphic | Member.Punct,
        Member.Print | Member.Space, Member.Space, Member.Control, Member.None
    ];

    internal static Kind Classify(Rune rune)
    {
        if (rune.IsAscii)
        {
            return rune.Value switch
            {
                '\t' => Kind.Tab,
                '\n' => Kind.LineFeed,
                >= 11 and <= 13 => Kind.AsciiWhiteControl,
                < 32 or 127 => Kind.AsciiControl,
                ' ' => Kind.Space,
                >= '0' and <= '9' => Kind.AsciiDigit,
                >= 'a' and <= 'f' => Kind.HexLower,
                >= 'A' and <= 'F' => Kind.HexUpper,
                >= 'a' and <= 'z' => Kind.AsciiLower,
                >= 'A' and <= 'Z' => Kind.AsciiUpper,
                '_' => Kind.Underscore,
                _ => Kind.AsciiPunct
            };
        }
        return Rune.GetUnicodeCategory(rune) switch
        {
            UnicodeCategory.UppercaseLetter => Kind.Upper,
            UnicodeCategory.LowercaseLetter => Kind.Lower,
            UnicodeCategory.TitlecaseLetter or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter or
                UnicodeCategory.DecimalDigitNumber or UnicodeCategory.LetterNumber => Kind.Alpha,
            UnicodeCategory.SpaceSeparator when rune.Value is not (0xA0 or 0x2007 or 0x202F) => Kind.UnicodeSpace,
            UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator => Kind.LineSeparator,
            UnicodeCategory.Control => Kind.Control,
            UnicodeCategory.OtherNotAssigned => Kind.Other,
            _ => Kind.Punct
        };
    }

    internal static bool IsWord(Kind kind) => (_members[(int)kind] & Member.Word) != 0;

    internal static bool IsSpace(Kind kind) => (_members[(int)kind] & Member.Space) != 0;

    internal static ulong FromName(string name, bool ignoreCase)
    {
        var member = name switch
        {
            "alnum" => Member.Alnum, "alpha" => Member.Alpha, "ascii" => Member.Ascii,
            "blank" => Member.Blank, "cntrl" => Member.Control, "digit" => Member.Digit,
            "graph" => Member.Graph, "lower" => ignoreCase ? Member.Alpha : Member.Lower,
            "print" => Member.Print, "punct" => Member.Punct, "space" => Member.Space,
            "upper" => ignoreCase ? Member.Alpha : Member.Upper, "word" => Member.Word,
            "xdigit" => Member.Hex, _ => throw SqlRegexPattern.Invalid()
        };
        ulong kinds = 0;
        for (int index = 0; index < _members.Length; index++)
        {
            if ((_members[index] & member) != 0) { kinds |= 1UL << index; }
        }
        return kinds;
    }
}
