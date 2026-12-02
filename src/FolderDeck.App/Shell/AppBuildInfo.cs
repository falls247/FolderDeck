using System.Reflection;
using System.Runtime.InteropServices;

namespace FolderDeck.Shell;

/// <summary>
/// What このアプリについて shows and copies: the release version and which of the three published exes this is
/// (FolderDeck.Distribution in the runtimeconfig, set by FolderDeck.App.csproj at publish time).
/// </summary>
public static class AppBuildInfo
{
    /// <summary>Major.Minor.Build of the assembly (Directory.Build.props &lt;Version&gt;), e.g. 0.8.7.</summary>
    public static string Version => typeof(AppBuildInfo).Assembly.GetName().Version?.ToString(3) ?? "?";

    /// <summary>The commit the exe was built from (the part after + in the informational version), or null.</summary>
    public static string? Commit
    {
        get
        {
            string? info = typeof(AppBuildInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            int plus = info?.IndexOf('+') ?? -1;
            if (info is null || plus < 0 || plus == info.Length - 1)
            {
                return null;
            }

            string commit = info[(plus + 1)..];
            return commit.Length > 7 ? commit[..7] : commit;
        }
    }

    /// <summary>The kind of exe in words: 圧縮版 / 無圧縮版 / 依存版 (or a dotnet build / run).</summary>
    public static string Distribution => (AppContext.GetData("FolderDeck.Distribution") as string) switch
    {
        "self-contained-compressed" => "圧縮版（.NET 同梱・圧縮）",
        "self-contained-uncompressed" => "無圧縮版（.NET 同梱・圧縮なし）",
        "framework-dependent" => "依存版（.NET 10 デスクトップ ランタイムが必要）",
        null => "開発ビルド（dotnet build / run）",
        string other => other,
    };

    /// <summary>The lines the dialog shows and コピー puts on the clipboard (no paths: it may be pasted into an issue).</summary>
    public static IReadOnlyList<(string Label, string Value)> Lines()
    {
        string? commit = Commit;
        return
        [
            ("バージョン", commit is null ? Version : $"{Version} ({commit})"),
            ("配布の種類", Distribution),
            (".NET", RuntimeInformation.FrameworkDescription),
            ("OS", $"{RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})"),
        ];
    }

    public static string ClipboardText() =>
        "FolderDeck\r\n" + string.Join("\r\n", Lines().Select(line => $"{line.Label}: {line.Value}"));
}
