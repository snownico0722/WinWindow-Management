using System.Text.RegularExpressions;

namespace NeatWin.Core;

// 只在有安装器目录结构依据时去掉版本。保留安装根、渠道、架构和可执行文件名。
public static partial class ExecutableIdentity
{
    [GeneratedRegex(@"\\APP-(?<version>\d+(?:\.\d+){1,3})\\", RegexOptions.CultureInvariant)]
    private static partial Regex SquirrelVersion();

    [GeneratedRegex(@"\\SCOOP\\APPS\\[^\\]+\\(?<version>CURRENT|\d+(?:\.\d+){1,3})\\", RegexOptions.CultureInvariant)]
    private static partial Regex ScoopVersion();

    [GeneratedRegex(@"\\MICROSOFT\\WINGET\\PACKAGES\\[^\\]+\\[^\\]*?(?<version>\d+(?:\.\d+){1,3})(?![.\d])[^\\]*\\", RegexOptions.CultureInvariant)]
    private static partial Regex WingetVersion();

    [GeneratedRegex(@"\\WINDOWSAPPS\\[A-Z0-9.\-]+_(?<version>\d+\.\d+\.\d+\.\d+)_[^\\]+\\", RegexOptions.CultureInvariant)]
    private static partial Regex MsixVersion();

    [GeneratedRegex(@"\\JETBRAINS\\TOOLBOX\\APPS\\[^\\]+\\CH-\d+\\(?<version>\d+(?:\.\d+){1,3})\\", RegexOptions.CultureInvariant)]
    private static partial Regex ToolboxVersion();

    private static Group VersionPart(string path)
    {
        foreach (var pattern in new[] { ScoopVersion(), WingetVersion(), MsixVersion(), ToolboxVersion(), SquirrelVersion() })
        {
            var match = pattern.Match(path);
            if (match.Success) return match.Groups["version"];
        }
        return Match.Empty.Groups["version"];
    }

    public static string CanonicalizePath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return string.Empty;
        var path = rawPath.Trim().Replace('/', '\\').ToUpperInvariant();
        var version = VersionPart(path);
        return version.Success ? path[..version.Index] + "*VERSION*" + path[(version.Index + version.Length)..] : path;
    }

    internal static string CanonicalIdentity(string rawPath, string windowClass) =>
        CanonicalizePath(rawPath) + "|" + SurfaceAutonomy.CanonicalRuleClass(windowClass);

    internal static string LegacyIdentity(string rawPath, string windowClass) =>
        rawPath.ToUpperInvariant() + "|" + SurfaceAutonomy.CanonicalRuleClass(windowClass);

    public static bool PathsReferToSameApp(string? first, string? second) =>
        !string.IsNullOrWhiteSpace(first) && !string.IsNullOrWhiteSpace(second) &&
        string.Equals(CanonicalizePath(first), CanonicalizePath(second), StringComparison.Ordinal);

    public static string? ResolveExistingExecutable(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase)) return null;
        if (File.Exists(path)) return path;
        var normalized = path.Replace('/', '\\').ToUpperInvariant();
        var version = VersionPart(normalized);
        if (!version.Success) return null;
        int start = normalized.LastIndexOf('\\', version.Index) + 1;
        int end = normalized.IndexOf('\\', version.Index + version.Length);
        if (start <= 0 || end < 0) return null;

        // 只在同一版本目录的同级寻找原文件名和相对路径。按版本排序，拒绝同一最高版本的歧义。
        var parent = path[..start];
        try
        {
            string? best = null;
            Version? bestVersion = null;
            bool ambiguous = false;
            foreach (var directory in Directory.EnumerateDirectories(parent))
            {
                var candidate = Path.Combine(directory, path[(end + 1)..]);
                if (!PathsReferToSameApp(path, candidate) || !File.Exists(candidate)) continue;
                var candidateVersion = VersionPart(candidate.Replace('/', '\\').ToUpperInvariant()).Value;
                if (candidateVersion == "CURRENT") return candidate;
                if (!Version.TryParse(candidateVersion, out var parsed)) continue;
                if (bestVersion != null && parsed < bestVersion) continue;
                if (parsed == bestVersion) { ambiguous = true; continue; }
                bestVersion = parsed;
                best = candidate;
                ambiguous = false;
            }
            return ambiguous ? null : best;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
