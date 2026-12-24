using HB.Orchestration.Agents;
using HB.Orchestration.Tests.Fakes;

namespace HB.Orchestration.Tests;

/// <summary>프롬프트 순서: 첨부 자료가 요청보다 앞에 온다.</summary>
public sealed class PromptOrderTests
{
    [Fact]
    public async Task Prompt_PutsAttachmentBeforeRequest()
    {
        using var h = new ModeRunnerHarness();
        File.WriteAllLines(Path.Combine(h.Root, "big.cs"), ["// 하나", "// 둘", "// 셋"]);
        h.Options.Context.ExtraRoots["tc"] = h.Root;

        await h.Runner.RunText("seq", "질문", null, null, [new ContextRange("@tc/big.cs", 1, 3)], null, ModeRunnerHarness.DefaultReason, null, CancellationToken.None);

        var prompt = Assert.Single(h.Records()).Prompt;
        Assert.StartsWith("## 첨부 코드", prompt);
        Assert.True(prompt.IndexOf("## 첨부 코드", StringComparison.Ordinal) < prompt.IndexOf("## 요청", StringComparison.Ordinal));
        Assert.EndsWith("## 요청\n질문".ReplaceLineEndings(), prompt);
    }
}
