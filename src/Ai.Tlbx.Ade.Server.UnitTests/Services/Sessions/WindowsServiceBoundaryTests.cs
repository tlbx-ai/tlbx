using System.Text.RegularExpressions;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests.Services.Sessions;

public sealed class WindowsServiceBoundaryTests
{
    private static readonly HashSet<string> AllowedUserProfileFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "AppServerControlHostEnvironmentResolver.cs",
        "LauncherPathResolver.cs",
        "AiCliCommandLocator.cs",
        "FileService.cs",
        "SingleInstanceGuard.cs",
        "TlbxMcpStdioCommand.cs",
        "CodexCliIdentityService.cs"
    };

    private static readonly HashSet<string> AllowedSessionProcessStartFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "TtyHostSpawner.cs",
        "AiCliCapabilityService.cs"
    };

    private static string ResolveMidTermSourceRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Ai.Tlbx.Ade.Server");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate src/Ai.Tlbx.Ade.Server from test base directory.");
    }

    [Fact]
    public void FeatureServices_MustNotCallSpecialFolderUserProfileDirectly()
    {
        var sourceRoot = ResolveMidTermSourceRoot();
        var violations = new List<string>();

        foreach (var file in Directory.EnumerateFiles(sourceRoot, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
                file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var fileName = Path.GetFileName(file);
            if (AllowedUserProfileFiles.Contains(fileName))
            {
                continue;
            }

            var content = File.ReadAllText(file);
            if (content.Contains("SpecialFolder.UserProfile", StringComparison.Ordinal))
            {
                violations.Add(Path.GetRelativePath(sourceRoot, file));
            }
        }

        Assert.True(
            violations.Count == 0,
            "Direct SpecialFolder.UserProfile breaks under Windows LocalSystem service. " +
            "Use ProviderResumeCatalogService.ResolveProviderProfileDirectory(settings, provider) or " +
            "AppServerControlHostEnvironmentResolver.ResolvePreferredWindowsProfileDirectory instead. Violations: " +
            string.Join(", ", violations));
    }

    [Fact]
    public void SessionServices_MustNotCallProcessStartDirectly()
    {
        var sessionsDir = Path.Combine(ResolveMidTermSourceRoot(), "Services", "Sessions");
        var violations = new List<string>();

        foreach (var file in Directory.EnumerateFiles(sessionsDir, "*.cs", SearchOption.TopDirectoryOnly))
        {
            var fileName = Path.GetFileName(file);
            if (AllowedSessionProcessStartFiles.Contains(fileName))
            {
                continue;
            }

            var content = File.ReadAllText(file);
            if (Regex.IsMatch(content, @"\bProcess\.Start\s*\(", RegexOptions.None, TimeSpan.FromSeconds(1)) ||
                (content.Contains("new Process", StringComparison.Ordinal) &&
                 Regex.IsMatch(content, @"\.\s*Start\s*\(\s*\)", RegexOptions.None, TimeSpan.FromSeconds(1))))
            {
                violations.Add(fileName);
            }
        }

        Assert.True(
            violations.Count == 0,
            "Direct Process.Start in Services/Sessions bypasses Windows RunAsUser impersonation under LocalSystem. " +
            "Use TtyHostSpawner.TryStartRedirectedProcess instead. Violations: " +
            string.Join(", ", violations));
    }
}
