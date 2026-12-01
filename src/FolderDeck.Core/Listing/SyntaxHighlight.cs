using System.Text.RegularExpressions;

namespace FolderDeck.Core.Listing;

/// <summary>How the lines of a text preview are coloured (<see cref="SyntaxHighlight.LanguageOf"/>).</summary>
public enum SyntaxLanguage
{
    None,

    /// <summary>HTML, XML and the XML-based project and config files.</summary>
    Markup,
    Markdown,

    /// <summary>JSON, JSONC, JSON Lines (one value a line: the same rules).</summary>
    Json,
    Log,
    Toml,
    Yaml,

    /// <summary>INI, .env, .properties, .editorconfig, .gitignore: [section], key = value, ; / # comments.</summary>
    Ini,
    Csv,
    Tsv,

    /// <summary>C, C#, Java, JavaScript, TypeScript, Go, Rust, CSS…: // and /* */ comments.</summary>
    CLike,

    /// <summary>Python, shell, Ruby, Perl, R, make: # comments.</summary>
    Hash,
    PowerShell,
    Batch,
    Sql,
    Diff,
}

/// <summary>What a span of a line is (each has its own colour; <see cref="Plain"/> is the text's own).</summary>
public enum SyntaxKind
{
    Plain,
    Keyword,
    String,
    Number,
    Comment,
    Tag,
    Attribute,
    Key,
    Heading,
    Emphasis,
    Code,
    Link,
    Date,
    Error,
    Warning,
    Inserted,
    Deleted,
    Meta,
}

/// <summary>A coloured part of a line: characters <see cref="Start"/> to <see cref="Start"/> + <see cref="Length"/>.</summary>
public readonly record struct SyntaxSpan(int Start, int Length, SyntaxKind Kind);

/// <summary>What goes on from one line to the next (a block comment, a fenced block…).</summary>
public enum LexMode
{
    Normal,

    /// <summary>Inside a block comment that ends with <see cref="LexState.Delimiter"/>.</summary>
    Comment,

    /// <summary>Inside a multi-line string that ends with <see cref="LexState.Delimiter"/>.</summary>
    String,

    /// <summary>Markup: inside a start tag that goes on to the next line (attributes).</summary>
    InTag,

    /// <summary>Markdown: inside a fenced code block opened by <see cref="LexState.Delimiter"/>.</summary>
    Fence,

    /// <summary>YAML: inside a block scalar (| or &gt;) under a key indented by <see cref="LexState.Indent"/>.</summary>
    BlockScalar,
}

/// <summary>
/// The state carried from one line to the next by <see cref="SyntaxHighlight.Tokenize"/>; <c>default</c>
/// before the first line. Only constructs that span lines carry over: a line's own strings end with it.
/// </summary>
public readonly record struct LexState(LexMode Mode, string? Delimiter = null, int Indent = 0);

/// <summary>
/// Colours the lines of a text preview, one line at a time in order (the preview only appends lines).
/// A lexer, not a parser: keywords, strings, numbers, comments, keys, tags… so a wrong guess colours a
/// little wrong but never fails. Lines are as shown (cut at <see cref="TextPreview.MaxLineChars"/>), so a
/// construct cut off with its line may carry a wrong state; line-local ones (strings) end with the line.
/// </summary>
public static partial class SyntaxHighlight
{
    private static readonly Dictionary<string, SyntaxLanguage> Languages = Build();

    private static Dictionary<string, SyntaxLanguage> Build()
    {
        var map = new Dictionary<string, SyntaxLanguage>(StringComparer.OrdinalIgnoreCase);
        void Add(SyntaxLanguage language, params string[] extensions)
        {
            foreach (string ext in extensions)
            {
                map[ext] = language;
            }
        }

        Add(SyntaxLanguage.Markup, ".html", ".htm", ".xhtml", ".xml", ".xaml", ".svg", ".xsd", ".xsl", ".xslt", ".csproj", ".vbproj", ".fsproj",
            ".vcxproj", ".props", ".targets", ".resx", ".manifest", ".config", ".slnx", ".razor", ".cshtml", ".vue", ".svelte", ".nuspec", ".plist");
        Add(SyntaxLanguage.Markdown, ".md", ".markdown");
        Add(SyntaxLanguage.Json, ".json", ".jsonc", ".json5", ".jsonl", ".ndjson", ".geojson", ".webmanifest");
        Add(SyntaxLanguage.Log, ".log");
        Add(SyntaxLanguage.Toml, ".toml");
        Add(SyntaxLanguage.Yaml, ".yaml", ".yml");
        Add(SyntaxLanguage.Ini, ".ini", ".cfg", ".conf", ".properties", ".env", ".editorconfig", ".gitignore", ".gitattributes", ".inf", ".reg");
        Add(SyntaxLanguage.Csv, ".csv");
        Add(SyntaxLanguage.Tsv, ".tsv");
        Add(SyntaxLanguage.CLike, ".cs", ".csx", ".c", ".h", ".cpp", ".hpp", ".cc", ".cxx", ".hh", ".hxx", ".m", ".mm", ".js", ".mjs", ".cjs",
            ".ts", ".mts", ".cts", ".tsx", ".jsx", ".java", ".kt", ".kts", ".scala", ".groovy", ".gradle", ".go", ".rs", ".php", ".swift",
            ".dart", ".css", ".scss", ".sass", ".less", ".proto", ".fs", ".fsx");
        Add(SyntaxLanguage.Hash, ".py", ".pyw", ".rb", ".pl", ".pm", ".r", ".sh", ".bash", ".zsh", ".fish", ".cmake", ".make", ".mk",
            ".dockerfile", ".graphql", ".gql");
        Add(SyntaxLanguage.PowerShell, ".ps1", ".psm1", ".psd1");
        Add(SyntaxLanguage.Batch, ".bat", ".cmd");
        Add(SyntaxLanguage.Sql, ".sql");
        Add(SyntaxLanguage.Diff, ".diff", ".patch");
        return map;
    }

    /// <summary>The language of a file name (by its extension), or <see cref="SyntaxLanguage.None"/>.</summary>
    public static SyntaxLanguage LanguageOf(string name)
    {
        string ext = Path.GetExtension(name);
        if (ext.Length == 0)
        {
            string file = Path.GetFileName(name);
            return file.Equals("Dockerfile", StringComparison.OrdinalIgnoreCase) || file.Equals("Makefile", StringComparison.OrdinalIgnoreCase)
                ? SyntaxLanguage.Hash
                : SyntaxLanguage.None;
        }

        return Languages.TryGetValue(ext, out var language) ? language : SyntaxLanguage.None;
    }

    /// <summary>
    /// The coloured spans of <paramref name="line"/> (in order, not overlapping; what is not covered is
    /// plain), given the state the previous line left; <paramref name="state"/> becomes this line's.
    /// </summary>
    public static IReadOnlyList<SyntaxSpan> Tokenize(string line, SyntaxLanguage language, ref LexState state)
    {
        var spans = new List<SyntaxSpan>();
        switch (language)
        {
            case SyntaxLanguage.Markup:
                Markup(line, spans, ref state);
                break;
            case SyntaxLanguage.Markdown:
                Markdown(line, spans, ref state);
                break;
            case SyntaxLanguage.Json:
                state = default;
                Json(line, 0, spans);
                break;
            case SyntaxLanguage.Log:
                state = default;
                Log(line, spans);
                break;
            case SyntaxLanguage.Toml:
                Toml(line, spans, ref state);
                break;
            case SyntaxLanguage.Yaml:
                Yaml(line, spans, ref state);
                break;
            case SyntaxLanguage.Ini:
                state = default;
                Ini(line, spans);
                break;
            case SyntaxLanguage.Csv:
                state = default;
                Delimited(line, ',', spans);
                break;
            case SyntaxLanguage.Tsv:
                state = default;
                Delimited(line, '\t', spans);
                break;
            case SyntaxLanguage.CLike:
                Code(line, spans, ref state, CLikeRules);
                break;
            case SyntaxLanguage.Hash:
                Code(line, spans, ref state, HashRules);
                break;
            case SyntaxLanguage.PowerShell:
                Code(line, spans, ref state, PowerShellRules);
                break;
            case SyntaxLanguage.Sql:
                Code(line, spans, ref state, SqlRules);
                break;
            case SyntaxLanguage.Batch:
                state = default;
                Batch(line, spans);
                break;
            case SyntaxLanguage.Diff:
                state = default;
                Diff(line, spans);
                break;
            default:
                state = default;
                break;
        }

        return spans;
    }

    // ---- helpers

    private static void Add(List<SyntaxSpan> spans, int start, int end, SyntaxKind kind)
    {
        if (end > start)
        {
            spans.Add(new SyntaxSpan(start, end - start, kind));
        }
    }

    private static bool At(string s, int i, string what) =>
        i + what.Length <= s.Length && string.CompareOrdinal(s, i, what, 0, what.Length) == 0;

    private static bool AtIgnoreCase(string s, int i, string what) =>
        i + what.Length <= s.Length && string.Compare(s, i, what, 0, what.Length, StringComparison.OrdinalIgnoreCase) == 0;

    private static int SkipSpaces(string s, int i)
    {
        while (i < s.Length && (s[i] == ' ' || s[i] == '\t'))
        {
            i++;
        }

        return i;
    }

    private static bool IsIdentStart(char c) => char.IsLetter(c) || c == '_';

    private static bool IsIdentPart(char c) => char.IsLetterOrDigit(c) || c == '_';

    private static int ScanIdent(string s, int i)
    {
        while (i < s.Length && IsIdentPart(s[i]))
        {
            i++;
        }

        return i;
    }

    /// <summary>The end of the string that opens at <paramref name="i"/> with <paramref name="quote"/> (the line's end when unclosed).</summary>
    private static int ScanString(string s, int i, char quote, bool escapes)
    {
        for (int j = i + 1; j < s.Length; j++)
        {
            if (escapes && s[j] == '\\')
            {
                j++;
            }
            else if (s[j] == quote)
            {
                return j + 1;
            }
        }

        return s.Length;
    }

    private static bool StartsNumber(string s, int i) =>
        (char.IsAsciiDigit(s[i]) || (s[i] == '.' && i + 1 < s.Length && char.IsAsciiDigit(s[i + 1])))
        && (i == 0 || !IsIdentPart(s[i - 1]));

    /// <summary>The end of a number at <paramref name="i"/>: hex, digits with _, a fraction, an exponent, a type suffix.</summary>
    private static int ScanNumber(string s, int i)
    {
        int j = i;
        if (s[j] == '0' && j + 1 < s.Length && (s[j + 1] | 0x20) == 'x')
        {
            j += 2;
            while (j < s.Length && (char.IsAsciiHexDigit(s[j]) || s[j] == '_'))
            {
                j++;
            }
        }
        else
        {
            while (j < s.Length && (char.IsAsciiDigit(s[j]) || s[j] == '_'))
            {
                j++;
            }

            if (j + 1 < s.Length && s[j] == '.' && char.IsAsciiDigit(s[j + 1]))
            {
                j++;
                while (j < s.Length && (char.IsAsciiDigit(s[j]) || s[j] == '_'))
                {
                    j++;
                }
            }

            if (j < s.Length && (s[j] | 0x20) == 'e')
            {
                int k = j + 1;
                if (k < s.Length && (s[k] == '+' || s[k] == '-'))
                {
                    k++;
                }

                if (k < s.Length && char.IsAsciiDigit(s[k]))
                {
                    j = k;
                    while (j < s.Length && char.IsAsciiDigit(s[j]))
                    {
                        j++;
                    }
                }
            }
        }

        while (j < s.Length && char.IsAsciiLetter(s[j]))
        {
            j++;
        }

        return j;
    }

    /// <summary>Goes on with a block comment or multi-line string from the previous line; the index after it, or -1 when it fills the line.</summary>
    private static int Resume(string s, List<SyntaxSpan> spans, ref LexState state)
    {
        if (state.Mode is not (LexMode.Comment or LexMode.String) || state.Delimiter is not { } close)
        {
            return 0;
        }

        var kind = state.Mode == LexMode.Comment ? SyntaxKind.Comment : SyntaxKind.String;
        int end = s.IndexOf(close, StringComparison.Ordinal);
        if (end < 0)
        {
            Add(spans, 0, s.Length, kind);
            return -1;
        }

        Add(spans, 0, end + close.Length, kind);
        state = default;
        return end + close.Length;
    }

    /// <summary>A block (comment or string) opening at <paramref name="i"/> with <paramref name="open"/>; returns the index after it.</summary>
    private static int Block(string s, int i, string open, string close, SyntaxKind kind, LexMode mode, List<SyntaxSpan> spans, ref LexState state)
    {
        int end = s.IndexOf(close, i + open.Length, StringComparison.Ordinal);
        if (end < 0)
        {
            Add(spans, i, s.Length, kind);
            state = new LexState(mode, close);
            return s.Length;
        }

        Add(spans, i, end + close.Length, kind);
        return end + close.Length;
    }

    // ---- code (C-like, # comments, PowerShell, SQL)

    private sealed record CodeRules(
        string[] LineComments,
        string? BlockOpen,
        string? BlockClose,
        string Quotes,
        bool Escapes,
        HashSet<string> Keywords,
        bool TripleQuotes = false,
        bool Preprocessor = false,
        bool Annotations = false,
        char Variable = '\0',
        bool DashParameters = false);

    private static HashSet<string> Words(bool ignoreCase, string words) =>
        new(words.Split(' ', StringSplitOptions.RemoveEmptyEntries), ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private static readonly CodeRules CLikeRules = new(["//"], "/*", "*/", "\"'`", Escapes: true, Words(false,
        "abstract as async await base bool break byte case catch char class const continue default delegate do double else enum event " +
        "explicit export extends extern false final finally fixed float fn for foreach from func function get go goto if impl implements " +
        "import in init int interface internal is let lock long match mod module mut namespace new nil null object of operator out " +
        "override package params partial private protected pub public readonly record ref return sealed self set short sizeof static " +
        "string struct super switch this throw throws true try type typeof uint ulong unsafe use using val var virtual void volatile " +
        "when where while with yield defer chan map range select fun suspend lateinit typealias instanceof undefined declare keyof " +
        "satisfies required global unchecked checked stackalloc nameof dynamic decimal sbyte ushort nint nuint auto register union " +
        "unsigned signed template typename constexpr nullptr noexcept inline friend"),
        Preprocessor: true, Annotations: true);

    private static readonly CodeRules HashRules = new(["#"], null, null, "\"'`", Escapes: true, Words(false,
        "and as assert async await break class continue def del elif else except False finally for from global if import in is lambda " +
        "None nonlocal not or pass raise return True try while with yield match case self then fi do done esac function local export " +
        "echo exit source alias unset readonly declare begin end ensure rescue unless until elsif module require nil true false next " +
        "redo retry super defined my our sub use print printf return FROM RUN CMD COPY ADD ENV ARG WORKDIR EXPOSE ENTRYPOINT USER VOLUME LABEL"),
        TripleQuotes: true, Variable: '$');

    private static readonly CodeRules PowerShellRules = new(["#"], "<#", "#>", "\"'", Escapes: false, Words(true,
        "begin break catch class continue data default do dynamicparam else elseif end enum exit filter finally for foreach function " +
        "if in param process return switch throw trap try until using while workflow -eq -ne -gt -ge -lt -le -like -notlike -match " +
        "-notmatch -contains -notcontains -in -notin -and -or -not -xor -is -isnot -as -replace -split -join $true $false $null"),
        Variable: '$', DashParameters: true);

    private static readonly CodeRules SqlRules = new(["--"], "/*", "*/", "'\"", Escapes: false, Words(true,
        "add all alter and any as asc begin between by case cast check column commit constraint create cross database declare default " +
        "delete desc distinct drop else end exec execute exists foreign from full function group having if in index inner insert into " +
        "is join key left like limit merge not null offset on or order outer over partition primary procedure references return " +
        "returns right rollback select set table then top transaction trigger truncate union unique update values view when where " +
        "while with int integer bigint smallint varchar nvarchar char text date datetime timestamp decimal numeric float real bit boolean true false"));

    private static void Code(string s, List<SyntaxSpan> spans, ref LexState state, CodeRules rules)
    {
        int i = Resume(s, spans, ref state);
        if (i < 0)
        {
            return;
        }

        if (rules.Preprocessor && i == 0)
        {
            int first = SkipSpaces(s, 0);
            if (first < s.Length && s[first] == '#')
            {
                Add(spans, first, s.Length, SyntaxKind.Meta);
                return;
            }
        }

        while (i < s.Length)
        {
            char c = s[i];
            if (c == ' ' || c == '\t')
            {
                i++;
                continue;
            }

            if (rules.BlockOpen is { } open && At(s, i, open))
            {
                i = Block(s, i, open, rules.BlockClose!, SyntaxKind.Comment, LexMode.Comment, spans, ref state);
                continue;
            }

            if (rules.LineComments.Any(prefix => At(s, i, prefix)) && !(c == '#' && i > 0 && rules.Variable == '$' && s[i - 1] == '$'))
            {
                Add(spans, i, s.Length, SyntaxKind.Comment);
                return;
            }

            if (rules.TripleQuotes && (c == '"' || c == '\'') && i + 2 < s.Length && s[i + 1] == c && s[i + 2] == c)
            {
                string delimiter = new(c, 3);
                i = Block(s, i, delimiter, delimiter, SyntaxKind.String, LexMode.String, spans, ref state);
                continue;
            }

            if (rules.Quotes.Contains(c))
            {
                int end = ScanString(s, i, c, rules.Escapes);
                if (c == '\'' && end == s.Length && (end == i + 1 || s[end - 1] != '\''))
                {
                    i++; // not a string: an apostrophe, a Rust lifetime
                    continue;
                }

                Add(spans, i, end, SyntaxKind.String);
                i = end;
                continue;
            }

            if (rules.Variable != '\0' && c == rules.Variable && i + 1 < s.Length && (IsIdentStart(s[i + 1]) || s[i + 1] == '{' || char.IsAsciiDigit(s[i + 1])))
            {
                int end = i + 1;
                if (s[end] == '{')
                {
                    int close = s.IndexOf('}', end);
                    end = close < 0 ? s.Length : close + 1;
                }
                else
                {
                    while (end < s.Length && (IsIdentPart(s[end]) || s[end] == ':'))
                    {
                        end++;
                    }
                }

                string word = s[i..end];
                Add(spans, i, end, rules.Keywords.Contains(word) ? SyntaxKind.Keyword : SyntaxKind.Attribute);
                i = end;
                continue;
            }

            if (rules.Annotations && c == '@' && i + 1 < s.Length && IsIdentStart(s[i + 1]))
            {
                int end = ScanIdent(s, i + 1);
                Add(spans, i, end, SyntaxKind.Meta);
                i = end;
                continue;
            }

            if (rules.DashParameters && c == '-' && i + 1 < s.Length && IsIdentStart(s[i + 1]) && (i == 0 || s[i - 1] == ' ' || s[i - 1] == '\t' || s[i - 1] == '('))
            {
                int end = ScanIdent(s, i + 1);
                Add(spans, i, end, rules.Keywords.Contains(s[i..end]) ? SyntaxKind.Keyword : SyntaxKind.Meta);
                i = end;
                continue;
            }

            if (StartsNumber(s, i))
            {
                int end = ScanNumber(s, i);
                Add(spans, i, end, SyntaxKind.Number);
                i = end;
                continue;
            }

            if (IsIdentStart(c))
            {
                int end = ScanIdent(s, i);
                if (rules.DashParameters && end + 1 < s.Length && s[end] == '-' && IsIdentStart(s[end + 1]))
                {
                    // a cmdlet: Verb-Noun
                    end = ScanIdent(s, end + 1);
                    Add(spans, i, end, SyntaxKind.Key);
                }
                else if (rules.Keywords.Contains(s[i..end]))
                {
                    Add(spans, i, end, SyntaxKind.Keyword);
                }

                i = end;
                continue;
            }

            i++;
        }
    }

    // ---- batch

    private static readonly HashSet<string> BatchKeywords = Words(true,
        "echo set if else goto call exit for in do not exist defined errorlevel equ neq lss leq gtr geq setlocal endlocal pushd popd " +
        "cd chdir start shift pause cls title copy move del erase mkdir md rmdir rd type ren rename choice timeout enabledelayedexpansion off on nul");

    private static void Batch(string s, List<SyntaxSpan> spans)
    {
        int i = SkipSpaces(s, 0);
        if (i < s.Length && s[i] == '@')
        {
            i++;
        }

        if (At(s, i, "::") || (AtIgnoreCase(s, i, "rem") && (i + 3 == s.Length || s[i + 3] == ' ' || s[i + 3] == '\t')))
        {
            Add(spans, i, s.Length, SyntaxKind.Comment);
            return;
        }

        if (i < s.Length && s[i] == ':')
        {
            Add(spans, i, s.Length, SyntaxKind.Tag);
            return;
        }

        while (i < s.Length)
        {
            char c = s[i];
            if (c == '"')
            {
                int end = ScanString(s, i, '"', escapes: false);
                Add(spans, i, end, SyntaxKind.String);
                i = end;
            }
            else if (c == '%' || c == '!')
            {
                int end = BatchVariable(s, i);
                Add(spans, i, end, SyntaxKind.Attribute);
                i = Math.Max(end, i + 1);
            }
            else if (IsIdentStart(c))
            {
                int end = ScanIdent(s, i);
                if (BatchKeywords.Contains(s[i..end]))
                {
                    Add(spans, i, end, SyntaxKind.Keyword);
                }

                i = end;
            }
            else
            {
                i++;
            }
        }
    }

    /// <summary>%1, %~dp0, %%i, %NAME%, !NAME!: the end, or <paramref name="i"/> when it is none.</summary>
    private static int BatchVariable(string s, int i)
    {
        char c = s[i];
        if (c == '%' && i + 2 < s.Length && s[i + 1] == '%' && char.IsLetter(s[i + 2]))
        {
            return i + 3;
        }

        if (c == '%' && i + 1 < s.Length && (char.IsAsciiDigit(s[i + 1]) || s[i + 1] == '~' || s[i + 1] == '*'))
        {
            int j = i + 1;
            if (s[j] == '~')
            {
                j++;
                while (j < s.Length && char.IsAsciiLetter(s[j]))
                {
                    j++;
                }
            }

            return j < s.Length && (char.IsAsciiDigit(s[j]) || s[j] == '*') ? j + 1 : i;
        }

        int close = s.IndexOf(c, i + 1);
        return close > i + 1 && s.AsSpan(i + 1, close - i - 1).IndexOfAny(' ', '\t', '"') < 0 ? close + 1 : i;
    }

    // ---- markup

    private static void Markup(string s, List<SyntaxSpan> spans, ref LexState state)
    {
        int i = Resume(s, spans, ref state);
        if (i < 0)
        {
            return;
        }

        if (state.Mode == LexMode.InTag)
        {
            i = Attributes(s, i, spans, ref state);
        }

        while (i < s.Length)
        {
            char c = s[i];
            if (c == '<')
            {
                if (At(s, i, "<!--"))
                {
                    i = Block(s, i, "<!--", "-->", SyntaxKind.Comment, LexMode.Comment, spans, ref state);
                    continue;
                }

                if (At(s, i, "<?") || At(s, i, "<!"))
                {
                    int close = s.IndexOf('>', i);
                    int end = close < 0 ? s.Length : close + 1;
                    Add(spans, i, end, SyntaxKind.Meta);
                    i = end;
                    continue;
                }

                int name = i + 1;
                if (name < s.Length && s[name] == '/')
                {
                    name++;
                }

                if (name < s.Length && IsIdentStart(s[name]))
                {
                    int end = name;
                    while (end < s.Length && (IsIdentPart(s[end]) || s[end] is ':' or '.' or '-'))
                    {
                        end++;
                    }

                    Add(spans, i, end, SyntaxKind.Tag);
                    i = Attributes(s, end, spans, ref state);
                    continue;
                }
            }
            else if (c == '&')
            {
                int semi = s.IndexOf(';', i);
                if (semi > i + 1 && semi - i <= 10 && s.AsSpan(i + 1, semi - i - 1).ContainsAnyExcept(" \t") && !s.AsSpan(i + 1, semi - i - 1).ContainsAny(" \t<&"))
                {
                    Add(spans, i, semi + 1, SyntaxKind.Meta);
                    i = semi + 1;
                    continue;
                }
            }

            i++;
        }
    }

    /// <summary>The attributes of a start tag from <paramref name="i"/> to its &gt; (or the line's end: the tag goes on).</summary>
    private static int Attributes(string s, int i, List<SyntaxSpan> spans, ref LexState state)
    {
        state = new LexState(LexMode.InTag);
        while (i < s.Length)
        {
            char c = s[i];
            if (c == '>')
            {
                Add(spans, i, i + 1, SyntaxKind.Tag);
                state = default;
                return i + 1;
            }

            if ((c == '/' || c == '?') && i + 1 < s.Length && s[i + 1] == '>')
            {
                Add(spans, i, i + 2, SyntaxKind.Tag);
                state = default;
                return i + 2;
            }

            if (c == '"' || c == '\'')
            {
                int end = ScanString(s, i, c, escapes: false);
                Add(spans, i, end, SyntaxKind.String);
                i = end;
                continue;
            }

            if (IsIdentStart(c) || c == '@' || c == ':')
            {
                int end = i + 1;
                while (end < s.Length && (IsIdentPart(s[end]) || s[end] is ':' or '.' or '-' or '@'))
                {
                    end++;
                }

                Add(spans, i, end, SyntaxKind.Attribute);
                i = end;
                continue;
            }

            i++;
        }

        return i;
    }

    // ---- markdown

    private static void Markdown(string s, List<SyntaxSpan> spans, ref LexState state)
    {
        int first = SkipSpaces(s, 0);
        if (state.Mode == LexMode.Fence)
        {
            Add(spans, 0, s.Length, SyntaxKind.Code);
            if (state.Delimiter is { } fence && At(s, first, fence) && s.AsSpan(first).TrimEnd().Trim(fence[0]).IsEmpty)
            {
                state = default;
            }

            return;
        }

        int i = Resume(s, spans, ref state);
        if (i < 0)
        {
            return;
        }

        if (i == 0)
        {
            if (At(s, first, "```") || At(s, first, "~~~"))
            {
                int run = first;
                while (run < s.Length && s[run] == s[first])
                {
                    run++;
                }

                Add(spans, 0, s.Length, SyntaxKind.Code);
                state = new LexState(LexMode.Fence, s[first..run]);
                return;
            }

            if (first < s.Length && s[first] == '#')
            {
                int hashes = first;
                while (hashes < s.Length && s[hashes] == '#')
                {
                    hashes++;
                }

                if (hashes - first <= 6 && (hashes == s.Length || s[hashes] == ' ' || s[hashes] == '\t'))
                {
                    Add(spans, first, s.Length, SyntaxKind.Heading);
                    return;
                }
            }

            if (first < s.Length && s[first] == '>')
            {
                Add(spans, first, s.Length, SyntaxKind.Comment);
                return;
            }

            var rest = s.AsSpan(first).TrimEnd();
            if (rest.Length >= 3 && (rest[0] is '-' or '*' or '_') && !rest.ContainsAnyExcept([rest[0], ' ']))
            {
                Add(spans, first, s.Length, SyntaxKind.Meta);
                return;
            }

            i = ListMarker(s, first, spans);
        }

        Inline(s, i, spans, ref state);
    }

    /// <summary>A list item's marker (- * + or 1. 1)) and task box at <paramref name="i"/>; the index after it.</summary>
    private static int ListMarker(string s, int i, List<SyntaxSpan> spans)
    {
        int end = i;
        if (i < s.Length && s[i] is '-' or '*' or '+')
        {
            end = i + 1;
        }
        else
        {
            while (end < s.Length && char.IsAsciiDigit(s[end]))
            {
                end++;
            }

            end = end > i && end - i <= 9 && end < s.Length && s[end] is '.' or ')' ? end + 1 : i;
        }

        if (end == i || end >= s.Length || s[end] != ' ')
        {
            return i;
        }

        int box = end + 1;
        if (box + 2 < s.Length && s[box] == '[' && s[box + 2] == ']' && s[box + 1] is ' ' or 'x' or 'X')
        {
            end = box + 3;
        }

        Add(spans, i, end, SyntaxKind.Keyword);
        return end;
    }

    private static void Inline(string s, int i, List<SyntaxSpan> spans, ref LexState state)
    {
        while (i < s.Length)
        {
            char c = s[i];
            if (c == '`')
            {
                int run = i;
                while (run < s.Length && s[run] == '`')
                {
                    run++;
                }

                int close = s.IndexOf(s[i..run], run, StringComparison.Ordinal);
                int end = close < 0 ? run : close + (run - i);
                Add(spans, i, end, SyntaxKind.Code);
                i = end;
                continue;
            }

            if (At(s, i, "<!--"))
            {
                i = Block(s, i, "<!--", "-->", SyntaxKind.Comment, LexMode.Comment, spans, ref state);
                continue;
            }

            if ((c == '*' || c == '_') && i + 1 < s.Length && !(c == '_' && i > 0 && IsIdentPart(s[i - 1])))
            {
                string marker = i + 1 < s.Length && s[i + 1] == c ? new string(c, 2) : c.ToString();
                int body = i + marker.Length;
                if (body < s.Length && s[body] != ' ')
                {
                    int close = s.IndexOf(marker, body + 1, StringComparison.Ordinal);
                    if (close > body && s[close - 1] != ' ')
                    {
                        Add(spans, i, close + marker.Length, SyntaxKind.Emphasis);
                        i = close + marker.Length;
                        continue;
                    }
                }
            }

            if (c == '[' || (c == '!' && i + 1 < s.Length && s[i + 1] == '['))
            {
                int text = c == '!' ? i + 1 : i;
                int middle = s.IndexOf("](", text, StringComparison.Ordinal);
                int close = middle < 0 ? -1 : s.IndexOf(')', middle + 2);
                if (close > 0)
                {
                    Add(spans, i, close + 1, SyntaxKind.Link);
                    i = close + 1;
                    continue;
                }
            }

            if (c == '|')
            {
                Add(spans, i, i + 1, SyntaxKind.Meta);
            }

            i++;
        }
    }

    // ---- JSON

    private static void Json(string s, int i, List<SyntaxSpan> spans)
    {
        while (i < s.Length)
        {
            char c = s[i];
            if (c == '"' || c == '\'')
            {
                int end = ScanString(s, i, c, escapes: true);
                int after = SkipSpaces(s, end);
                Add(spans, i, end, after < s.Length && s[after] == ':' ? SyntaxKind.Key : SyntaxKind.String);
                i = end;
                continue;
            }

            if (At(s, i, "//"))
            {
                Add(spans, i, s.Length, SyntaxKind.Comment);
                return;
            }

            if ((c == '-' || c == '+') && i + 1 < s.Length && char.IsAsciiDigit(s[i + 1]))
            {
                int end = ScanNumber(s, i + 1);
                Add(spans, i, end, SyntaxKind.Number);
                i = end;
                continue;
            }

            if (StartsNumber(s, i))
            {
                int end = ScanNumber(s, i);
                Add(spans, i, end, SyntaxKind.Number);
                i = end;
                continue;
            }

            if (IsIdentStart(c))
            {
                int end = ScanIdent(s, i);
                string word = s[i..end];
                int after = SkipSpaces(s, end);
                if (after < s.Length && s[after] == ':')
                {
                    Add(spans, i, end, SyntaxKind.Key); // JSON5 / YAML flow: an unquoted key
                }
                else if (word is "true" or "false" or "null" or "NaN" or "Infinity" or "undefined")
                {
                    Add(spans, i, end, SyntaxKind.Keyword);
                }

                i = end;
                continue;
            }

            i++;
        }
    }

    // ---- log

    [GeneratedRegex(@"(?<!\d)(?:\d{4}[-/.](?:0?[1-9]|1[0-2])[-/.](?:0?[1-9]|[12]\d|3[01])|(?:19|20)\d{2}(?:0[1-9]|1[0-2])(?:0[1-9]|[12]\d|3[01])(?:[T_\- ]?\d{6})?)(?!\d)" +
        @"|(?<![\d:])\d{1,2}:\d{2}:\d{2}(?:[.,]\d{1,7})?(?:Z|[+-]\d{2}:?\d{2})?(?![\d:])")]
    private static partial Regex LogDate();

    [GeneratedRegex(@"\b(?:ERROR|ERR|FATAL|CRITICAL|CRIT|FAIL|FAILED|FAILURE|PANIC|SEVERE|EMERG|ALERT)\b|\b\w*Exception\b", RegexOptions.IgnoreCase)]
    private static partial Regex LogError();

    [GeneratedRegex(@"\b(?:WARN|WARNING)\b", RegexOptions.IgnoreCase)]
    private static partial Regex LogWarning();

    [GeneratedRegex(@"\b(?:INFO|DEBUG|DBG|TRACE|VERBOSE|NOTICE)\b", RegexOptions.IgnoreCase)]
    private static partial Regex LogInfo();

    private static void Log(string s, List<SyntaxSpan> spans)
    {
        var found = new List<SyntaxSpan>();
        void Collect(Regex regex, SyntaxKind kind)
        {
            foreach (Match match in regex.Matches(s))
            {
                found.Add(new SyntaxSpan(match.Index, match.Length, kind));
            }
        }

        Collect(LogDate(), SyntaxKind.Date);
        Collect(LogError(), SyntaxKind.Error);
        Collect(LogWarning(), SyntaxKind.Warning);
        Collect(LogInfo(), SyntaxKind.Meta);
        int taken = 0;
        foreach (var span in found.OrderBy(span => span.Start))
        {
            if (span.Start >= taken)
            {
                spans.Add(span);
                taken = span.Start + span.Length;
            }
        }
    }

    /// <summary>A date or time at <paramref name="i"/> (TOML, YAML): its end, or <paramref name="i"/>.</summary>
    private static int DateAt(string s, int i)
    {
        var match = LogDate().Match(s, i);
        if (!match.Success || match.Index != i)
        {
            return i;
        }

        int end = match.Index + match.Length;
        if (end < s.Length && (s[end] == 'T' || s[end] == ' '))
        {
            var time = LogDate().Match(s, end + 1);
            if (time.Success && time.Index == end + 1)
            {
                end = time.Index + time.Length;
            }
        }

        return end;
    }

    // ---- TOML

    private static void Toml(string s, List<SyntaxSpan> spans, ref LexState state)
    {
        int i = Resume(s, spans, ref state);
        if (i < 0)
        {
            return;
        }

        if (i == 0)
        {
            i = SkipSpaces(s, 0);
            if (i < s.Length && s[i] == '[')
            {
                int close = s.IndexOf(']', i);
                int end = close < 0 ? s.Length : close + 1;
                if (end < s.Length && s[end] == ']')
                {
                    end++;
                }

                Add(spans, i, end, SyntaxKind.Heading);
                i = end;
            }
            else if (KeyEnd(s, i, '=') is int key and > 0)
            {
                Add(spans, i, key, SyntaxKind.Key);
                i = s.IndexOf('=', key) + 1;
            }
        }

        TomlValue(s, i, spans, ref state);
    }

    /// <summary>The end of a key (bare, quoted or dotted) before <paramref name="separator"/>, or -1.</summary>
    private static int KeyEnd(string s, int i, char separator)
    {
        int j = i;
        while (j < s.Length && s[j] != separator)
        {
            if (s[j] == '"' || s[j] == '\'')
            {
                j = ScanString(s, j, s[j], escapes: s[j] == '"');
                continue;
            }

            if (s[j] == '#')
            {
                return -1;
            }

            j++;
        }

        if (j >= s.Length || j == i)
        {
            return -1;
        }

        while (j > i && (s[j - 1] == ' ' || s[j - 1] == '\t'))
        {
            j--;
        }

        return j;
    }

    private static void TomlValue(string s, int i, List<SyntaxSpan> spans, ref LexState state)
    {
        while (i < s.Length)
        {
            char c = s[i];
            if (c == '#')
            {
                Add(spans, i, s.Length, SyntaxKind.Comment);
                return;
            }

            if ((c == '"' || c == '\'') && i + 2 < s.Length && s[i + 1] == c && s[i + 2] == c)
            {
                string delimiter = new(c, 3);
                i = Block(s, i, delimiter, delimiter, SyntaxKind.String, LexMode.String, spans, ref state);
                continue;
            }

            if (c == '"' || c == '\'')
            {
                int end = ScanString(s, i, c, escapes: c == '"');
                Add(spans, i, end, SyntaxKind.String);
                i = end;
                continue;
            }

            if (char.IsAsciiDigit(c) && (i == 0 || !IsIdentPart(s[i - 1])) && DateAt(s, i) is int date && date > i)
            {
                Add(spans, i, date, SyntaxKind.Date);
                i = date;
                continue;
            }

            if ((c == '-' || c == '+') && i + 1 < s.Length && char.IsAsciiDigit(s[i + 1]))
            {
                int end = ScanNumber(s, i + 1);
                Add(spans, i, end, SyntaxKind.Number);
                i = end;
                continue;
            }

            if (StartsNumber(s, i))
            {
                int end = ScanNumber(s, i);
                Add(spans, i, end, SyntaxKind.Number);
                i = end;
                continue;
            }

            if (IsIdentStart(c))
            {
                int end = ScanIdent(s, i);
                string word = s[i..end];
                if (word is "true" or "false" or "inf" or "nan")
                {
                    Add(spans, i, end, SyntaxKind.Keyword);
                }
                else if (SkipSpaces(s, end) is int after && after < s.Length && s[after] == '=')
                {
                    Add(spans, i, end, SyntaxKind.Key); // inline table
                }

                i = end;
                continue;
            }

            i++;
        }
    }

    // ---- YAML

    private static void Yaml(string s, List<SyntaxSpan> spans, ref LexState state)
    {
        int first = SkipSpaces(s, 0);
        if (state.Mode == LexMode.BlockScalar)
        {
            if (first >= s.Length || first > state.Indent)
            {
                Add(spans, first, s.Length, SyntaxKind.String);
                return;
            }

            state = default;
        }

        int i = Resume(s, spans, ref state);
        if (i < 0)
        {
            return;
        }

        if (first == 0 && (At(s, 0, "---") || At(s, 0, "...")))
        {
            Add(spans, 0, s.Length, SyntaxKind.Meta);
            return;
        }

        i = first;
        int indent = first;
        while (i + 1 < s.Length && s[i] == '-' && s[i + 1] == ' ')
        {
            Add(spans, i, i + 1, SyntaxKind.Keyword);
            i = SkipSpaces(s, i + 1);
        }

        if (i < s.Length && s[i] == '#')
        {
            Add(spans, i, s.Length, SyntaxKind.Comment);
            return;
        }

        if (YamlKeyEnd(s, i) is int key and > 0)
        {
            Add(spans, i, key, SyntaxKind.Key);
            i = SkipSpaces(s, key + 1);
        }

        if (i < s.Length && s[i] is '|' or '>')
        {
            int end = i + 1;
            while (end < s.Length && (s[end] is '-' or '+' || char.IsAsciiDigit(s[end])))
            {
                end++;
            }

            int after = SkipSpaces(s, end);
            if (after >= s.Length || s[after] == '#')
            {
                Add(spans, i, end, SyntaxKind.Meta);
                Add(spans, after, s.Length, SyntaxKind.Comment);
                state = new LexState(LexMode.BlockScalar, Indent: indent);
                return;
            }
        }

        YamlValue(s, i, spans);
    }

    /// <summary>The end of a mapping key at <paramref name="i"/> (before ": " or a colon at the end), or -1.</summary>
    private static int YamlKeyEnd(string s, int i)
    {
        if (i >= s.Length)
        {
            return -1;
        }

        int j = i;
        if (s[i] == '"' || s[i] == '\'')
        {
            j = ScanString(s, i, s[i], escapes: s[i] == '"');
            return j < s.Length && s[j] == ':' && (j + 1 == s.Length || s[j + 1] is ' ' or '\t') ? j : -1;
        }

        if (s[i] is '[' or '{' or '&' or '*' or '!' or '|' or '>' or '%' or '@' or '`')
        {
            return -1;
        }

        for (; j < s.Length; j++)
        {
            if (s[j] == ':' && (j + 1 == s.Length || s[j + 1] is ' ' or '\t'))
            {
                return j > i ? j : -1;
            }

            if (s[j] == '#' && j > i && s[j - 1] == ' ')
            {
                return -1;
            }
        }

        return -1;
    }

    private static void YamlValue(string s, int i, List<SyntaxSpan> spans)
    {
        i = SkipSpaces(s, i);
        if (i >= s.Length)
        {
            return;
        }

        while (i < s.Length && s[i] is '&' or '*' or '!')
        {
            int end = i + 1;
            while (end < s.Length && s[end] != ' ')
            {
                end++;
            }

            Add(spans, i, end, SyntaxKind.Meta);
            i = SkipSpaces(s, end);
        }

        if (i >= s.Length)
        {
            return;
        }

        if (s[i] is '[' or '{')
        {
            int comment = s.IndexOf(" #", i, StringComparison.Ordinal);
            Json(comment < 0 ? s : s[..comment], i, spans);
            Add(spans, comment < 0 ? s.Length : comment + 1, s.Length, SyntaxKind.Comment);
            return;
        }

        if (s[i] == '#')
        {
            Add(spans, i, s.Length, SyntaxKind.Comment);
            return;
        }

        int valueEnd;
        if (s[i] == '"' || s[i] == '\'')
        {
            valueEnd = ScanString(s, i, s[i], escapes: s[i] == '"');
            Add(spans, i, valueEnd, SyntaxKind.String);
        }
        else
        {
            int hash = s.IndexOf(" #", i, StringComparison.Ordinal);
            valueEnd = hash < 0 ? s.Length : hash;
            int trimmed = valueEnd;
            while (trimmed > i && s[trimmed - 1] is ' ' or '\t')
            {
                trimmed--;
            }

            string word = s[i..trimmed];
            var kind = word.ToLowerInvariant() switch
            {
                "true" or "false" or "yes" or "no" or "on" or "off" or "null" or "~" => SyntaxKind.Keyword,
                _ when DateAt(s, i) == trimmed => SyntaxKind.Date,
                _ when (StartsNumber(s, i) && ScanNumber(s, i) == trimmed)
                    || (s[i] is '-' or '+' && i + 1 < trimmed && char.IsAsciiDigit(s[i + 1]) && ScanNumber(s, i + 1) == trimmed) => SyntaxKind.Number,
                _ => SyntaxKind.String,
            };
            Add(spans, i, trimmed, kind);
        }

        int rest = SkipSpaces(s, valueEnd);
        if (rest < s.Length && s[rest] == '#')
        {
            Add(spans, rest, s.Length, SyntaxKind.Comment);
        }
    }

    // ---- INI

    private static void Ini(string s, List<SyntaxSpan> spans)
    {
        int i = SkipSpaces(s, 0);
        if (i >= s.Length)
        {
            return;
        }

        if (s[i] is ';' or '#' || At(s, i, "//"))
        {
            Add(spans, i, s.Length, SyntaxKind.Comment);
            return;
        }

        if (s[i] == '[')
        {
            int close = s.IndexOf(']', i);
            Add(spans, i, close < 0 ? s.Length : close + 1, SyntaxKind.Heading);
            return;
        }

        int separator = s.IndexOfAny(['=', ':'], i);
        if (separator > i)
        {
            int key = separator;
            while (key > i && s[key - 1] is ' ' or '\t')
            {
                key--;
            }

            Add(spans, i, key, SyntaxKind.Key);
            Add(spans, SkipSpaces(s, separator + 1), s.Length, SyntaxKind.String);
        }
    }

    // ---- CSV / TSV

    private static readonly SyntaxKind[] ColumnKinds =
        [SyntaxKind.Key, SyntaxKind.String, SyntaxKind.Number, SyntaxKind.Attribute, SyntaxKind.Keyword, SyntaxKind.Tag];

    /// <summary>Each column in its own colour (in turn), so the columns of a row can be told apart.</summary>
    private static void Delimited(string s, char separator, List<SyntaxSpan> spans)
    {
        int column = 0;
        int i = 0;
        while (i <= s.Length)
        {
            int end = i;
            if (end < s.Length && s[end] == '"')
            {
                end++;
                while (end < s.Length)
                {
                    if (s[end] == '"')
                    {
                        if (end + 1 < s.Length && s[end + 1] == '"')
                        {
                            end += 2;
                            continue;
                        }

                        end++;
                        break;
                    }

                    end++;
                }
            }

            int next = s.IndexOf(separator, end);
            end = next < 0 ? s.Length : next;
            Add(spans, i, end, ColumnKinds[column % ColumnKinds.Length]);
            if (next < 0)
            {
                return;
            }

            column++;
            i = next + 1;
        }
    }

    // ---- diff

    private static void Diff(string s, List<SyntaxSpan> spans)
    {
        if (At(s, 0, "+++") || At(s, 0, "---") || At(s, 0, "diff ") || At(s, 0, "index ") || At(s, 0, "new file") || At(s, 0, "deleted file"))
        {
            Add(spans, 0, s.Length, SyntaxKind.Heading);
        }
        else if (At(s, 0, "@@"))
        {
            Add(spans, 0, s.Length, SyntaxKind.Meta);
        }
        else if (At(s, 0, "+"))
        {
            Add(spans, 0, s.Length, SyntaxKind.Inserted);
        }
        else if (At(s, 0, "-"))
        {
            Add(spans, 0, s.Length, SyntaxKind.Deleted);
        }
        else if (At(s, 0, "\\"))
        {
            Add(spans, 0, s.Length, SyntaxKind.Comment);
        }
    }
}
