namespace FolderDeck.Core.Selection;

/// <summary>What text typed on an item list does (<see cref="TypeAhead.Decide"/>).</summary>
public enum TypeAheadAction
{
    /// <summary>Nothing: the text is not used (a control character, a Space alone).</summary>
    None,

    /// <summary>The cursor jumps to the next name starting with <see cref="TypeAheadStep.Text"/>.</summary>
    Jump,

    /// <summary>The search box opens with <see cref="TypeAheadStep.Text"/> (replacing the tab's search).</summary>
    Search,
}

/// <summary>The decision for one piece of typed text: the action and all the text typed so far.</summary>
public readonly record struct TypeAheadStep(TypeAheadAction Action, string Text);

/// <summary>
/// Typing on an item list (pure: the view keeps the buffer and the time of the last text). The
/// first character jumps to a name, as in Explorer; the same character again cycles through the
/// names starting with it. A different character within <see cref="BurstMs"/> of the last opens
/// the search box with everything typed, and committed Japanese (an IME's text) opens it at once,
/// even one character. A Space inside a burst stays part of the text. Characters compare ordinally,
/// as <see cref="GridNavigation.FindByPrefix"/>'s repeated-letter fallback does.
/// </summary>
public static class TypeAhead
{
    /// <summary>Text joins the buffer when it comes at most this long after the last (ms).</summary>
    public const int BurstMs = 1000;

    /// <summary>
    /// What <paramref name="text"/> does after <paramref name="buffer"/> (what the burst typed so
    /// far, empty when none), <paramref name="elapsedMs"/> after the last text. The step's text is
    /// the new buffer for a jump, or the search box's text for a search.
    /// </summary>
    public static TypeAheadStep Decide(string buffer, string text, long elapsedMs)
    {
        if (string.IsNullOrEmpty(text) || text.Any(char.IsControl)) // Enter, Backspace, Esc, Ctrl + letter
        {
            return default;
        }

        bool burst = buffer.Length > 0 && elapsedMs <= BurstMs;
        string typed = burst ? buffer + text : text.TrimStart();
        if (string.IsNullOrWhiteSpace(typed))
        {
            return default; // no name starts with a space: Space alone (also U+3000) is not a jump
        }

        if (IsImeText(text))
        {
            return new(TypeAheadAction.Search, typed); // committed Japanese: no names to cycle through
        }

        if (text.All(char.IsWhiteSpace))
        {
            return new(TypeAheadAction.Jump, typed); // a space inside the name
        }

        return typed.All(c => c == typed[0])
            ? new(TypeAheadAction.Jump, typed) // "s", "ss": the names starting with "s" in turn
            : new(TypeAheadAction.Search, typed);
    }

    /// <summary>
    /// The text holds what only an IME (or the emoji panel) commits: kana, CJK ideographs and
    /// punctuation, full-width and half-width forms, Hangul, or surrogate pairs. Whitespace never
    /// counts (U+3000 included); letters typed directly on a keyboard layout (é, ü) do not either.
    /// </summary>
    public static bool IsImeText(string text) => text.Any(c => !char.IsWhiteSpace(c) && IsImeChar(c));

    private static bool IsImeChar(char c) =>
        c is (>= '、' and <= 'ヿ')   // CJK punctuation, hiragana, katakana
            or (>= 'ㇰ' and <= 'ㇿ') // katakana phonetic extensions
            or (>= '㐀' and <= '䶿') // CJK extension A
            or (>= '一' and <= '鿿') // CJK ideographs
            or (>= '豈' and <= '﫿') // CJK compatibility ideographs
            or (>= '！' and <= '￯') // full-width and half-width forms
            or (>= '가' and <= '힯') // Hangul syllables
            or (>= 'ᄀ' and <= 'ᇿ') // Hangul jamo
            or (>= '㄰' and <= '㆏') // Hangul compatibility jamo
        || char.IsSurrogate(c);
}
