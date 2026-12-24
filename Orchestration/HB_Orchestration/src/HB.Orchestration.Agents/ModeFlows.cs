namespace HB.Orchestration.Agents;

/// <summary>한 단계가 받는 입력과 호출 정보 (섞인 모드에서 단계마다 다르다 — agy 단계에는 작업 폴더를 싣지 않는다).</summary>
public sealed record StepMaterial(PromptInput Input, CallMeta Meta);

/// <summary>계획된 단계들을 차례 · 동시 · 토론으로 부른다. 검증과 결과 글은 <see cref="ModeRunner"/>가 한다.</summary>
public sealed class ModeFlows(ModePlanner planner, AgentRunner runner)
{
    /// <summary>
    /// 순차 · 동시 · Graph 모드의 실행. 단계마다 작업 하나를 만들고, 기다릴 단계(<see cref="GraphNode.WaitFor"/>)가 끝난 뒤 호출한다 —
    /// 서로 기다리지 않는 단계는 동시에 돈다. WaitFor는 앞 번호만 가리키므로 차례로 만들면 기다릴 작업이 이미 있다.
    /// 기다린 단계가 실패했거나 실행되지 않았으면 그 단계도 호출하지 않는다 (앞 결과 없이는 의미가 없으므로 토큰을 쓰지 않는다).
    /// </summary>
    /// <param name="tool">호출 기록의 Tool (골든 replay 실행이면 "golden"). null이면 run_mode.</param>
    /// <param name="materials">단계(plan 차례)마다의 입력 · 호출 정보.</param>
    /// <returns>실행한 단계의 결과(단계 번호 차례)와 실행하지 않은 단계 번호.</returns>
    public async Task<(List<StepResult> Results, List<int> Skipped)> RunGraphAsync(
        string runId, string mode, List<PlannedStep> plan, IReadOnlyList<GraphNode> nodes,
        IReadOnlyList<StepMaterial> materials, CancellationToken ct, string? tool = null)
    {
        var tasks = new Task<StepResult?>[plan.Count];
        for (var i = 0; i < plan.Count; i++) tasks[i] = RunNodeAsync(i);
        var done = await Task.WhenAll(tasks);

        return ([.. done.OfType<StepResult>()], [.. nodes.Where(n => done[n.Step - 1] is null).Select(n => n.Step)]);

        async Task<StepResult?> RunNodeAsync(int index)
        {
            var node = nodes[index];
            var waited = await Task.WhenAll(node.WaitFor.Select(s => tasks[s - 1]));
            if (waited.Any(r => r is not { Success: true })) return null;

            // Sees는 WaitFor 안에 있으므로 그 작업은 이미 끝났다.
            var p = plan[index];
            var (input, meta) = materials[index];
            var prompt = ModePrompt.ForStep(input, [.. node.Sees.Select(s => tasks[s - 1].Result!)], node.SeesInput);
            return await runner.RunStepAsync(planner.NewCall(runId, mode, node.Step, p, p.Instructions, prompt, meta) with { Tool = tool }, ct);
        }
    }

    /// <summary>토론: 두 토론자가 번갈아 답하고(합의하면 일찍 끝), 셋째 단계가 있으면 전체를 보고 판정한다.</summary>
    /// <param name="materials">단계(plan 차례)마다의 입력 · 호출 정보.</param>
    public async Task<(List<StepResult> Results, string? Note)> RunDebateAsync(
        string runId, string mode, ModeDefinition def,
        List<PlannedStep> plan,
        IReadOnlyList<StepMaterial> materials, CancellationToken ct)
    {
        var rounds = Math.Clamp(def.MaxRounds ?? 2, 1, ModeDefinition.MaxRoundsHardCap);
        var window = Math.Max(1, def.HistoryWindow);
        var turns = new List<StepResult>();
        var step = 0;
        string? note = null;

        for (var round = 1; round <= rounds && note is null; round++)
        {
            for (var i = 0; i < 2; i++)
            {
                var (p, (input, meta)) = (plan[i], materials[i]);
                var prompt = ModePrompt.ForDebate(input, turns.TakeLast(window), round, rounds);
                var result = await runner.RunStepAsync(planner.NewCall(runId, mode, ++step, p, p.Instructions + Prompts.DebateRules, prompt, meta), ct);
                turns.Add(result);

                if (!result.Success) return (turns, $"(턴 {step}에서 실패해 토론 중단)");
                if (ModePrompt.EndsWithAgreement(result.Text))
                {
                    note = $"({round}/{rounds}회차 {p.Def.Role}의 [합의]로 조기 종료)";
                    break;
                }
            }
        }

        if (plan.Count == 3)
        {
            // 판정자는 토론 전체를 본다 (회차 상한이 있으므로 분량도 상한이 있다).
            var (judge, (input, meta)) = (plan[2], materials[2]);
            var judgePrompt = ModePrompt.ForDebate(input, turns, round: 0, rounds: rounds);
            var verdict = await runner.RunStepAsync(planner.NewCall(runId, mode, ++step, judge, judge.Instructions, judgePrompt, meta), ct);
            turns.Add(verdict);
        }

        return (turns, note);
    }
}
