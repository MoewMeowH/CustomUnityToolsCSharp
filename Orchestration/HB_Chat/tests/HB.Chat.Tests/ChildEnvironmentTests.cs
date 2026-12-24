using System.Text.Json.Nodes;
using HB.Chat;

namespace HB.Chat.Tests;

public sealed class ChildEnvironmentTests
{
    [Theory]
    [InlineData("OPENAI_API_KEY", true), InlineData("anthropic_api_key", true), InlineData("CODEX_API_KEY", true), InlineData("OPENAI_ADMIN_KEY", true)]
    [InlineData("ANTHROPIC_AUTH_TOKEN", true), InlineData("CLAUDE_CODE_OAUTH_TOKEN", false), InlineData("GITHUB_TOKEN", false), InlineData("PATH", false)]
    public void Removed_KeysOnly(string name, bool removed) => Assert.Equal(removed, ChildEnvironment.Removed(name));

    /// <summary>claude 자식: 키는 빠지고, 그 실행에 앱이 정한 값은 남는다.</summary>
    [Fact]
    public void ClaudeStartInfo_DropsKeys()
    {
        const string key = "HBCHAT_TEST_API_KEY", other = "HBCHAT_TEST_OTHER";
        Environment.SetEnvironmentVariable(key, "x");
        Environment.SetEnvironmentVariable(other, "y");
        try
        {
            var env = ClaudeRunner.StartInfo(new ProcessSpec("claude", [], Path.GetTempPath())).Environment;
            Assert.False(env.ContainsKey(key));
            Assert.Equal("y", env[other]);
            Assert.Null(ChildEnvironment.Inherited(key));
            Assert.Equal("y", ChildEnvironment.Inherited(other));
        }
        finally
        {
            Environment.SetEnvironmentVariable(key, null);
            Environment.SetEnvironmentVariable(other, null);
        }
    }

    [Fact]
    public void UnfilledIn_OnlyRemovedNamesWithoutDefault() =>
        Assert.Equal(["MY_API_KEY"], ChildEnvironment.UnfilledIn("""{"env":{"A":"${MY_API_KEY}","B":"${OTHER_API_KEY:-}","C":"${HOME}","D":"${MY_API_KEY}"}}"""));

    /// <summary>Codex: 지운 이름을 기본값 없이 부르는 서버가 있으면 까닭을 알린다 (서버는 붙인다).</summary>
    [Fact]
    public void Codex_WarnsAboutUnfilledKey()
    {
        var entry = JsonNode.Parse("""{"command":"srv","env":{"MY_API_KEY":"${MY_API_KEY}"}}""")!.AsObject();
        var set = CodexMcp.Build(PermissionLevel.Command, null, false, null, [("srv", entry)], ChildEnvironment.Inherited);
        Assert.Contains("MY_API_KEY", Assert.Single(set.Warnings));
        Assert.True(set.Servers.ContainsKey("srv"));
    }
}
