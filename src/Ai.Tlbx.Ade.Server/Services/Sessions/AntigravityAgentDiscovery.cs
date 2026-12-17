using System.Text.RegularExpressions;
using Ai.Tlbx.Ade.Server.Settings;

namespace Ai.Tlbx.Ade.Server.Services.Sessions;

public sealed class AntigravityCustomAgentDto
{
    public string Name { get; set; } = "";
    public string Scope { get; set; } = "workspace";
    public string? Description { get; set; }
    public string Path { get; set; } = "";
}

internal static partial class AntigravityAgentDiscovery
{
    [GeneratedRegex(@"^name\s*:\s*(.+)$", RegexOptions.Multiline | RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 500)]
    private static partial Regex FrontmatterNameRegex();

    [GeneratedRegex(@"^description\s*:\s*(.+)$", RegexOptions.Multiline | RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 500)]
    private static partial Regex FrontmatterDescriptionRegex();

    public static List<AntigravityCustomAgentDto> Discover(string? workingDirectory, MidTermSettings settings)
    {
        var results = new List<AntigravityCustomAgentDto>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            var localDir = Path.Combine(workingDirectory.Trim(), ".agents", "agents");
            ScanDirectory(localDir, "workspace", results, seen);
        }

        var profileDir = ProviderResumeCatalogService.ResolveProviderProfileDirectory(settings, "antigravity");
        if (!string.IsNullOrWhiteSpace(profileDir))
        {
            var globalDir = Path.Combine(profileDir, ".gemini", "config", "agents");
            ScanDirectory(globalDir, "global", results, seen);
        }

        results.Sort(static (a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        return results;
    }

    private static void ScanDirectory(
        string dir,
        string scope,
        List<AntigravityCustomAgentDto> results,
        HashSet<string> seen)
    {
        if (!Directory.Exists(dir)) return;
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*.md", SearchOption.TopDirectoryOnly))
            {
                var fallbackName = Path.GetFileNameWithoutExtension(file);
                if (string.IsNullOrWhiteSpace(fallbackName)) continue;

                var (name, description) = ReadFrontmatter(file, fallbackName);
                if (!seen.Add(name)) continue;

                results.Add(new AntigravityCustomAgentDto
                {
                    Name = name,
                    Scope = scope,
                    Description = description,
                    Path = file,
                });
            }
        }
        catch
        {
        }
    }

    private static (string Name, string? Description) ReadFrontmatter(string filePath, string fallbackName)
    {
        try
        {
            using var reader = new StreamReader(filePath);
            var buffer = new char[2048];
            var read = reader.Read(buffer, 0, buffer.Length);
            if (read <= 0) return (fallbackName, null);
            var head = new string(buffer, 0, read);
            if (!head.StartsWith("---", StringComparison.Ordinal)) return (fallbackName, null);

            var endIdx = head.IndexOf("\n---", 3, StringComparison.Ordinal);
            if (endIdx < 0) return (fallbackName, null);
            var fm = head[3..endIdx];

            var nameMatch = FrontmatterNameRegex().Match(fm);
            var name = nameMatch.Success ? Unquote(nameMatch.Groups[1].Value) : fallbackName;
            if (string.IsNullOrWhiteSpace(name)) name = fallbackName;

            var descMatch = FrontmatterDescriptionRegex().Match(fm);
            var description = descMatch.Success ? Unquote(descMatch.Groups[1].Value) : null;
            if (string.IsNullOrWhiteSpace(description)) description = null;

            return (name, description);
        }
        catch
        {
            return (fallbackName, null);
        }
    }

    private static string Unquote(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length >= 2 &&
            ((trimmed[0] == '"' && trimmed[^1] == '"') || (trimmed[0] == '\'' && trimmed[^1] == '\'')))
        {
            return trimmed[1..^1].Trim();
        }
        return trimmed;
    }
}
