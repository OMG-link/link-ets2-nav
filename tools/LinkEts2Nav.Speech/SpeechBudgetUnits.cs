using System.Globalization;
using System.Text;

namespace LinkEts2Nav.Speech;

internal static class SpeechBudgetUnits
{
    internal static int Count(string input)
    {
        var text = input.EnumerateRunes().ToArray();
        int units = 0;
        for (int i = 0; i < text.Length;)
        {
            Rune current = text[i++];
            if (IsHan(current))
            {
                units++;
            }
            else if (IsDigit(current))
            {
                units++;
                while (i < text.Length && IsDigit(text[i])) i++;
                while (i + 3 < text.Length && text[i].Value is ',' or '٬' &&
                    IsDigit(text[i + 1]) && IsDigit(text[i + 2]) && IsDigit(text[i + 3]) &&
                    (i + 4 == text.Length || !IsDigit(text[i + 4])))
                    i += 4;
                if (i + 1 < text.Length && text[i].Value is '.' or '．' or '٫' && IsDigit(text[i + 1]))
                {
                    i += 2;
                    while (i < text.Length && IsDigit(text[i])) i++;
                }
            }
            else if (IsWordLetter(current))
            {
                units++;
                while (i < text.Length)
                {
                    if (IsWordLetter(text[i]) || Rune.GetUnicodeCategory(text[i]) is
                        UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
                        i++;
                    else if (i + 1 < text.Length && text[i].Value is '\'' or '’' or 'ʼ' && IsWordLetter(text[i + 1]))
                        i += 2;
                    else break;
                }
            }
        }
        return units;
    }

    private static bool IsDigit(Rune value) => Rune.GetUnicodeCategory(value) == UnicodeCategory.DecimalDigitNumber;
    private static bool IsWordLetter(Rune value) => Rune.IsLetter(value) && value.Value != 'ʼ' && !IsHan(value);

    private static bool IsHan(Rune value) => value.Value == '〇' || (Rune.IsLetter(value) && value.Value is
        >= 0x3400 and <= 0x4DBF or >= 0x4E00 and <= 0x9FFF or >= 0xF900 and <= 0xFAFF or
        >= 0x20000 and <= 0x2FA1F or >= 0x30000 and <= 0x33FFF);
}
