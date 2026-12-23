using HB.Orchestration.Agents;
using HB.Orchestration.Agents.Work;

namespace HB.Orchestration.Tests.Fakes;

public static class ModeRunnerText
{
    /// <summary>지휘자에게 보일 글만 보는 시험용.</summary>
    public static async Task<string> RunText(this ModeRunner runner,
        string modeName, string input, IReadOnlyList<string>? files, IReadOnlyList<string>? agentOverrides,
        IReadOnlyList<ContextRange>? context, IReadOnlyList<string>? images, string? reason, string? ownReview, CancellationToken ct,
        IReadOnlyList<string>? reasoningOverrides = null, string? rootDir = null, string? tool = null, WorkRequest? work = null,
        string? kind = null, bool second = false) =>
        (await runner.RunAsync(modeName, input, files, agentOverrides, context, images, reason, ownReview, ct, reasoningOverrides, rootDir, tool, work: work, kind: kind, second: second)).Text;
}
