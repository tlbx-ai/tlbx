using Ai.Tlbx.Ade.Server.Services.Git;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests;

public sealed class GitRemoteUrlTests
{
    [Theory]
    [InlineData("git@github.com:tlbx-ai/tlbx.git", "https://github.com/tlbx-ai/tlbx")]
    [InlineData("https://github.com/tlbx-ai/tlbx.git", "https://github.com/tlbx-ai/tlbx")]
    [InlineData("https://user:secret@github.com/tlbx-ai/tlbx.git/", "https://github.com/tlbx-ai/tlbx")]
    [InlineData("ssh://git@gitlab.com/org/sub/repo.git", "https://gitlab.com/org/sub/repo")]
    [InlineData("ssh://git@forgejo.example.org:2222/team/app.git", "https://forgejo.example.org/team/app")]
    [InlineData("git@codeberg.org:user/project.git", "https://codeberg.org/user/project")]
    [InlineData("https://git.internal:8443/team/service.git", "https://git.internal:8443/team/service")]
    [InlineData("http://git.local:3000/team/service.git", "http://git.local:3000/team/service")]
    [InlineData("git@ssh.dev.azure.com:v3/myorg/myproj/myrepo", "https://dev.azure.com/myorg/myproj/_git/myrepo")]
    [InlineData("ssh://git@ssh.dev.azure.com/v3/myorg/myproj/myrepo", "https://dev.azure.com/myorg/myproj/_git/myrepo")]
    public void TryNormalizeRemoteWebUrl_ConvertsSupportedRemotes(string raw, string expected)
    {
        Assert.Equal(expected, GitCommandRunner.TryNormalizeRemoteWebUrl(raw));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("/srv/git/repo.git")]
    [InlineData(@"C:\repos\Jpa")]
    [InlineData("file:///srv/git/repo.git")]
    [InlineData("javascript:alert(1)")]
    public void TryNormalizeRemoteWebUrl_RejectsLocalAndUnsafeRemotes(string raw)
    {
        Assert.Null(GitCommandRunner.TryNormalizeRemoteWebUrl(raw));
    }
}
