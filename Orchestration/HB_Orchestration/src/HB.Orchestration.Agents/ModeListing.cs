using System.Text;
using HB.Orchestration.Shared;

namespace HB.Orchestration.Agents;

/// <summary>list_modes · server_info가 돌려주는 글.</summary>
public sealed class ModeListing(ModeStore store, AgentCatalog catalog, SessionTracker sessions)
{
    /// <summary>list_modes용 요약. 짧게 유지할수록 Claude 쪽 토큰 절약.</summary>
    public string Describe()
    {
        ModeStore.Loaded loaded;
        try { loaded = store.Load(); }
        catch (ModeConfigException ex) { return $"[모드 설정 오류] {ex.Message}"; }

        var sb = new StringBuilder();
        if (catalog.ReloadError is { } reloadError)
            sb.AppendLine($"[주의] appsettings.json 다시 읽기 실패, 이전 설정으로 동작 중: {reloadError}");
        foreach (var (name, mode) in loaded.File.Modes)
        {
            // Graph는 단계를 ", "로 잇고, 요청만 보는 단계가 아니면 보는 것을 붙인다 (예: Judge@x←요청·1·2).
            var arrow = mode.Flow switch { ModeFlow.Concurrent => " | ", ModeFlow.Debate => " ⇄ ", ModeFlow.Graph => ", ", _ => " → " };
            var (nodes, graphError) = ModeGraph.Resolve(mode);
            var steps = string.Join(arrow, mode.Steps.Select((s, i) =>
                (catalog.TryGet(s.Agent, out _) ? $"{s.Role}@{s.Agent}" : $"{s.Role}@{s.Agent}(사용불가)")
                + (mode.Flow == ModeFlow.Graph && nodes is not null ? SeesSuffix(nodes[i]) : "")
                + (s.Second ? "(second=true일 때만)" : "")));
            var rounds = mode.Flow == ModeFlow.Debate ? $" 최대 {Math.Clamp(mode.MaxRounds ?? 2, 1, ModeDefinition.MaxRoundsHardCap)}회차" : "";
            var kinds = mode.Kinds is { Count: > 0 } k ? $" [kind: {string.Join(" · ", k.Keys)}]" : "";
            var ownReview = mode.RequireOwnReview ? " [ownReview 필수]" : "";
            var problem = graphError is null ? "" : $" (설정 오류: {graphError})";
            sb.AppendLine($"- {name}: {mode.Description} [{steps}]{rounds}{kinds}{ownReview}{problem}");
        }
        if (sb.Length == 0) return "정의된 모드가 없습니다.";

        if (ModePlanner.StaleModeKeys(loaded).ToList() is { Count: > 0 } stale)
            sb.AppendLine($"[주의] modes.json에 예전 모드 이름이 남아 있습니다: {string.Join(", ", stale.Select(k => $"{k}→{ModeNames.Normalize(k)}"))}. 키를 새 이름으로 바꾸세요 (기록은 새 이름으로 읽혀 followUp이 어긋남).");

        // run_mode의 agents 교체에 쓸 수 있는 이름 목록 (짧게)
        sb.AppendLine("에이전트: " + string.Join(", ", catalog.Agents.Select(a => $"{a.Name}({a.Model}{(a.Reasoning is { } e ? $", 추론 {AgentSettings.EffortName(e)}" : "")})")));

        // 모델별 덧붙임이 붙는 (역할, 에이전트) — 본문이 있는 것만, 어느 폴더에서 읽는지와 함께.
        // 설정 폴더 오류는 실행이 거절되므로 그 이유를, 설정이 비었는데 modes.json 옆 폴더도 없으면 원본을 못 읽고 있다는 것을 보인다
        // (원본은 저장소 project-files/prompts — 빈 설정이면 실수 목록을 적어도 조용히 반영되지 않는다, /self-review 2026-10-27 C2).
        var (appendRoot, appendRootError) = PromptAppendLoader.ResolveRoot(catalog.Options.PromptsPath, AppContext.BaseDirectory, loaded.Path);
        var besideModes = string.IsNullOrWhiteSpace(catalog.Options.PromptsPath);
        var appendSource = besideModes ? "modes.json 옆" : "설정 PromptsPath";
        if (appendRootError is not null)
            sb.AppendLine($"모델별 덧붙임: 폴더 오류 — {appendRootError}");
        else if (besideModes && !Directory.Exists(appendRoot))
            sb.AppendLine("모델별 덧붙임: 없음 — 설정 Orchestration:PromptsPath가 비어 있고 modes.json 옆 prompts 폴더도 없습니다 (원본은 HB_Orchestration project-files/prompts).");
        else if (PromptAppendLoader.List(appendRoot!) is { Count: > 0 } appends)
            sb.AppendLine($"모델별 덧붙임({appendSource}): " + string.Join(", ", appends));

        // context의 "@이름/…"에 쓸 추가 루트. 등록이 있을 때만, 경로 없이 이름만 (비어 있으면 출력이 이전과 같다).
        // 잘못된 항목은 경고로만 알리고, 그 루트를 참조한 호출만 거절된다.
        var roots = catalog.Options.Context.ExtraRoots;
        if (roots.Count > 0)
        {
            sb.AppendLine("추가 루트(context 읽기 전용): " + string.Join(", ", roots.Keys.Select(k => "@" + k)));
            foreach (var (name, path) in roots)
                if (ContextLoader.ExtraRootProblem(name, path) is { } problem)
                    sb.AppendLine($"[주의] ExtraRoots '{name}': {problem} 이 루트를 쓰는 context만 거절됩니다.");
        }

        // /work-order가 지시서를 남길 폴더. 값이 있을 때만 (비어 있으면 출력이 이전과 같다).
        // 서버는 이 폴더에 쓰지 않는다 — 지휘자가 직접 쓴다.
        var workOrders = catalog.Options.WorkOrders.Folder;
        if (!string.IsNullOrWhiteSpace(workOrders))
        {
            sb.AppendLine(WorkOrdersOptions.FolderProblem(workOrders) is { } folderProblem
                ? $"[주의] WorkOrders.Folder '{workOrders}': {folderProblem} /work-order는 기본 폴더를 씁니다."
                : $"지시서 폴더: {WorkOrdersOptions.Normalize(workOrders)}");
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>list_modes의 Graph 단계 꼬리: 보는 것이 요청뿐이면 빈 글, 아니면 "←요청·1·2".</summary>
    private static string SeesSuffix(GraphNode node) =>
        node.SeesInput && node.Sees.Count == 0 ? ""
        : "←" + string.Join("·", (node.SeesInput ? new[] { "요청" } : []).Concat(node.Sees.Select(s => s.ToString())));

    /// <summary>server_info용: publish 후 새 서버가 떴는지, 설정이 언제 읽혔는지 확인.</summary>
    public string ServerInfo()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"서버 빌드: {(sessions.ServerBuild?.ToString("yyyy-MM-dd HH:mm:ss") ?? "알 수 없음")}");
        sb.AppendLine($"PID: {sessions.Pid} (시작 {sessions.StartedAt:yyyy-MM-dd HH:mm:ss})");
        sb.AppendLine($"설정 읽은 시각: {catalog.LoadedAt:yyyy-MM-dd HH:mm:ss} · 사용 가능 에이전트 {catalog.Agents.Count}개");
        if (catalog.ReloadError is { } err) sb.AppendLine($"설정 재로드 실패: {err}");
        var modes = store.Resolve();
        sb.AppendLine(modes.Path is { } modesPath ? $"modes.json: {modesPath} ({ModesPathResolver.Label(modes.Source)})" : $"modes.json: 없음 — {modes.Error}");
        return sb.ToString().TrimEnd();
    }
}
