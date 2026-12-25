using HB.Chat;
using HB.Chat.Pages;
using Microsoft.Extensions.DependencyInjection;

namespace HB.Chat.Tests;

/// <summary>
/// claude CLI 판 띠 (결정 "사이드바 + 설정"): 확인한 판과 다른 판을 보면 방 목록 위에 띠, 설정에 "확인 필요". 같으면 띠 없음.
/// </summary>
public sealed class CliBannerTests(ChatApp app) : IClassFixture<ChatApp>
{
    [Fact]
    public async Task Banner_OnlyWhenUnchecked()
    {
        var cli = app.Services.GetRequiredService<CliVersions>();
        cli.Note("1.0.0");
        using var client = new AppClient(app);
        async Task<string?> Banner() => (await client.GetAsync<SideJson>("/?handler=SideJson")).CliBanner;
        async Task<CliJson> Settings() => (await client.GetAsync<ConnectJson>("/Settings?handler=ConnectJson")).Cli;
        Assert.Null(await Banner());
        Assert.False((await Settings()).NeedsCheck);

        cli.Note("1.0.1");
        Assert.Contains("claude CLI 1.0.0 → 1.0.1", await Banner());
        Assert.True((await Settings()).NeedsCheck);

        cli.Save(new CliVersions.TestResult(DateTimeOffset.Now, "1.0.1", true, [new(CliSelfTest.BashStep, CliSelfTest.Passed, null)], null));
        Assert.Null(await Banner());
        var after = await Settings();
        Assert.False(after.NeedsCheck);
        Assert.Equal(new CliStepJson(CliSelfTest.BashStep, CliSelfTest.Passed, null), Assert.Single(after.LastTest!.Steps));
    }
}
