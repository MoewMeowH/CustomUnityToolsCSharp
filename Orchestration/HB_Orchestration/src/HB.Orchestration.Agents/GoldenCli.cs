using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using HB.Orchestration.Shared;
using PlanStep = (string Role, string Agent, string Model, HB.Orchestration.Shared.GuidelinesProvenance Guidelines, string? Effort, string? AppendSha256);

namespace HB.Orchestration.Agents;

/// <summary>
/// 골든 세트 회귀 평가 (MCP dll의 --golden). 서버를 띄우지 않고 실행·채점 후 끝낸다.
///   --golden run [사례|all] [--mode 모드] [--kind 종류] [--agents from=to,...] [--dir 폴더] [--label 이름] [--no-guidelines] [--yes]
///   --golden score &lt;사례&gt; --from &lt;파일&gt; [--dir 폴더] [--label 이름]
/// run은 --yes가 없으면 사례·에이전트·입력 크기만 보여 주고 외부 호출 없이 멈춘다.
/// 지침을 쓰는 역할인데 지침 파일을 못 찾으면 실행 전 거절한다. --no-guidelines는 파일이 있어도 지침을 빼고 돈다 (지침 있음·없음 비교용).
/// 종료 코드: 0 성공 / 1 일부 사례 실패(호출 실패·지적을 못 읽음) / 2 사용법·사례 형식 오류(실행 전 거절) /
/// 3 한도 소진(Quota)으로 남은 사례를 멈춤 — 한도가 초기화된 뒤 다시 돈다.
/// </summary>
public static class GoldenCli
{
    public const string Flag = "--golden";

    /// <summary>호출 기록의 Tool 값 (대시보드·비용 집계에서 run_mode와 구분).</summary>
    public const string Tool = "golden";

    private const string Usage =
        "사용법: HB.Orchestration.Mcp.dll --golden run [사례|all] [--mode 모드] [--kind 종류] [--agents from=to,...] [--reasoning 에이전트=강도,...] [--dir 폴더] [--label 이름] [--no-guidelines] [--yes]\n" +
        "        HB.Orchestration.Mcp.dll --golden score <사례> --from <파일> [--dir 폴더] [--label 이름]\n" +
        "        HB.Orchestration.Mcp.dll --golden replay-build [runId|all] [--exclude 프로젝트글자 ...] [--dir 폴더] [--yes]";

    private static readonly JsonSerializerOptions ResultJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // 한국어를 그대로 (사람이 직접 연다)
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    internal sealed record Args(string Verb, string Which, string? Mode, IReadOnlyList<string>? Agents, string? Dir, string? Label, string? From, bool Yes,
        bool NoGuidelines = false, IReadOnlyList<string>? Reasoning = null, IReadOnlyList<string>? Exclude = null, string? Kind = null);

    /// <summary>사례를 돌릴 모드와 종류 (run_mode의 mode · kind).</summary>
    private sealed record ModePick(string Name, string? Kind)
    {
        public override string ToString() => Kind is null ? Name : $"{Name}({Kind})";
    }

    /// <summary>리플레이 사례 만들기.</summary>
    public const string ReplayBuildVerb = "replay-build";

    internal static (Args? Parsed, string? Error) Parse(string[] args)
    {
        if (args.Length < 2 || args[0] != Flag || args[1] is not ("run" or "score" or ReplayBuildVerb)) return (null, null);
        string? which = null, mode = null, kind = null, dir = null, label = null, from = null;
        List<string>? agents = null, reasoning = null, exclude = null;
        bool yes = false, noGuidelines = false;

        for (var i = 2; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)
                ? args[++i]
                : throw new FormatException($"{args[i]} 뒤에 값이 없습니다.");
            try
            {
                switch (args[i])
                {
                    case "--mode": mode = Next(); break;
                    case "--kind": kind = Next(); break;
                    case "--agents": (agents ??= []).AddRange(Next().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)); break;
                    case "--reasoning": (reasoning ??= []).AddRange(Next().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)); break;
                    case "--dir": dir = Next(); break;
                    case "--label": label = Next(); break;
                    case "--from": from = Next(); break;
                    case "--exclude": (exclude ??= []).Add(Next()); break;
                    case "--yes": yes = true; break;
                    case "--no-guidelines": noGuidelines = true; break;
                    default:
                        if (args[i].StartsWith("--", StringComparison.Ordinal)) return (null, $"알 수 없는 옵션 {args[i]}");
                        if (which is not null) return (null, $"사례는 하나만 (또는 all): '{which}', '{args[i]}'");
                        which = args[i];
                        break;
                }
            }
            catch (FormatException ex) { return (null, ex.Message); }
        }

        var verb = args[1];
        if (verb is "run" or ReplayBuildVerb) which ??= "all";
        if (verb == ReplayBuildVerb && (agents is not null || reasoning is not null || mode is not null || kind is not null || noGuidelines || from is not null || label is not null))
            return (null, "replay-build는 [runId|all] · --exclude · --dir · --yes만 받습니다 (외부 호출 없음).");
        if (verb != ReplayBuildVerb && exclude is not null) return (null, "--exclude는 replay-build에서만 씁니다.");
        if (verb == "score" && (which is null or "all" || from is null)) return (null, "score는 사례 하나와 --from <파일>이 필요합니다.");
        if (verb == "score" && (yes || agents is not null || reasoning is not null || mode is not null || kind is not null || noGuidelines))
            return (null, "score는 --yes · --agents · --reasoning · --mode · --kind · --no-guidelines를 받지 않습니다 (외부 호출 없음).");
        if (label is not null && label.Any(c => !(char.IsLetterOrDigit(c) || c is '_' or '-' or '.'))) return (null, "--label은 글자·숫자·_-. 만 씁니다.");
        return (new Args(verb, which!, mode, agents, dir, label, from, yes, noGuidelines, reasoning, exclude, kind), null);
    }

    /// <param name="runnerFactory">run에서만 부른다 (score는 에이전트·설정이 필요 없음).</param>
    /// <param name="logPath">호출 기록 파일 (결과에 provenance를 붙일 때 읽음). null이면 기본 경로.</param>
    public static async Task<int> RunAsync(string[] args, OrchestrationOptions options, Func<ModeRunner> runnerFactory, string? logPath,
        TextWriter output, TextWriter error, CancellationToken ct)
    {
        var (a, parseError) = Parse(args);
        if (a is null)
        {
            if (parseError is not null) error.WriteLine($"[오류] {parseError}");
            error.WriteLine(Usage);
            return 2;
        }

        var root = a.Dir ?? options.Golden.Folder;
        if (string.IsNullOrWhiteSpace(root))
        {
            error.WriteLine("[오류] 골든 폴더가 없습니다. --dir를 주거나 appsettings.json의 Orchestration:Golden:Folder를 채우세요.");
            return 2;
        }

        if (a.Verb == ReplayBuildVerb) return ReplayBuild(a, root, logPath ?? runnerFactory().LogPath, output, error);

        var (cases, caseErrors) = GoldenCaseLoader.LoadMany(root, a.Which);
        if (caseErrors.Count > 0)
        {
            // 사례 하나라도 틀리면 아무것도 돌리지 않는다 (일부만 돌린 점수가 전체처럼 보이지 않게).
            foreach (var e in caseErrors) error.WriteLine($"[사례 형식 오류] {e}");
            return 2;
        }

        return a.Verb == "score"
            ? ScoreFile(a, root, cases[0], output, error)
            : await RunCasesAsync(a, root, cases, options, runnerFactory(), logPath, output, error, ct);
    }

    /// <summary>
    /// 보관된 검토형 결과에서 replay 사례를 만든다. --yes가 없으면 후보와 건너뛸 이유만 보인다. 외부 호출 없음.
    /// --exclude는 프로젝트 폴더 경로에 그 글자가 든 결과를 뺀다 (예: --exclude <회사 프로젝트 폴더 이름> — 회사 코드를 사례에 넣지 않을 때).
    /// </summary>
    private static int ReplayBuild(Args a, string root, string logPath, TextWriter output, TextWriter error)
    {
        var archive = SubagentArchive.FolderFor(logPath);
        var verdictPath = VerdictLog.PathFor(logPath);
        var exclude = a.Exclude ?? [];
        var candidates = ReplayCaseBuilder.FindCandidates(logPath, verdictPath, archive,
                r => exclude.Any(x => r.ProjectDir?.Contains(x, StringComparison.OrdinalIgnoreCase) ?? false))
            .Where(c => a.Which == "all" || c.RunId == a.Which).ToList();
        if (candidates.Count == 0)
        {
            error.WriteLine($"[오류] 후보가 없습니다 (보관 폴더 {archive}{(a.Which == "all" ? "" : $", runId {a.Which}")}).");
            return 2;
        }

        var ready = candidates.Where(c => c.Skip is null).ToList();
        output.WriteLine($"[리플레이 후보] 보관된 결과 {candidates.Count}개 · 만들 수 있는 후보 {ready.Count}개 · 폴더 {root}");
        foreach (var g in candidates.Where(c => c.Skip is not null).GroupBy(c => c.Skip!.Split(" (")[0]).OrderByDescending(g => g.Count()))
            output.WriteLine($"  건너뜀 {g.Count()}개: {g.Key}");
        foreach (var c in ready)
            output.WriteLine($"  {c.RunId} · {c.ReviewKind} · {c.Result.ReturnedAt?.ToLocalTime():yyyy-MM-dd} · {Path.GetFileName(c.Result.ProjectDir?.TrimEnd('/', '\\'))} · {Short(c.Result.Description ?? "")}");
        if (!a.Yes)
        {
            output.WriteLine("만들지 않고 멈췄습니다 (통째로 읽지 않은 파일이 있는 후보는 만들 때 건너뜀). 만들려면 같은 명령에 --yes를 붙이세요.");
            return 0;
        }

        Directory.CreateDirectory(root);
        int made = 0;
        foreach (var c in ready)
        {
            var (folder, skip, notes) = ReplayCaseBuilder.Build(c, root, verdictPath, exclude);
            output.WriteLine(folder is not null ? $"  만듦 {Path.GetFileName(folder)} ({c.ReviewKind})" : $"  건너뜀 {c.RunId}: {skip}");
            foreach (var n in notes) output.WriteLine($"      {n}");
            if (folder is not null) made++;
        }
        output.WriteLine($"사례 {made}개를 만들었습니다. 정답지(expected.json의 required)는 자동 추출이라 결과를 보고 보강하세요.");
        return 0;
    }

    private static int ScoreFile(Args a, string root, GoldenCase c, TextWriter output, TextWriter error)
    {
        string text;
        try { text = GuidelinesLoader.DecodeLikeReadAllText(File.ReadAllBytes(a.From!)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error.WriteLine($"[오류] {a.From}: {ex.Message}");
            return 2;
        }

        var (findings, readError) = GoldenScorer.ReadFindings(text);
        if (readError is not null)
        {
            error.WriteLine($"[{c.Info.Id}] {readError}");
            return 1;
        }

        var score = GoldenScorer.Score(c, findings);
        Print(output, c, score, findings);
        var line = ResultLine(c, score, findings) with { Source = $"file:{Path.GetFileName(a.From)}" };
        var path = AppendResults(root, a.Label ?? "score", [line], error);
        Summary(output, [(c, score)], path);
        return 0;
    }

    private static async Task<int> RunCasesAsync(Args a, string root, List<GoldenCase> cases, OrchestrationOptions options, ModeRunner runner,
        string? logPath, TextWriter output, TextWriter error, CancellationToken ct)
    {
        // 실행 전 확인: 모드·에이전트·구조화 출력·입력 상한 오류는 여기서 전부 거절한다 (토큰 0).
        logPath ??= runner.LogPath; // 실제로 기록하는 파일에서 provenance를 찾는다
        var plans = new List<(GoldenCase Case, ModePick Mode, IReadOnlyList<PlanStep> Steps)>();
        foreach (var c in cases)
        {
            // --mode로 모드를 바꾸면 사례에 적힌 종류는 그 모드의 것이 아니므로 쓰지 않는다.
            var mode = a.Mode is { } picked ? new ModePick(picked, a.Kind) : new ModePick(c.Info.Mode, a.Kind ?? c.Info.ModeKind);
            IReadOnlyList<PlanStep>? steps; string? previewError;
            if (c.Info.IsReplay && a.NoGuidelines)
            {
                error.WriteLine($"[{c.Info.Id}] replay 사례는 run_mode 경로로 돌아 --no-guidelines를 받지 않습니다.");
                return 2;
            }
            if (c.Info.IsReplay) (steps, previewError) = runner.Fixed.PreviewReplay(mode.Name, a.Agents, c.Input.Length, a.Reasoning, mode.Kind);
            else
            {
                var (step, e) = runner.Fixed.PreviewPrompt(mode.Name, a.Agents, c.Input.Length, a.NoGuidelines, a.Reasoning, mode.Kind);
                (steps, previewError) = (step is { } s ? [s] : null, e);
            }
            if (previewError is not null)
            {
                error.WriteLine($"[{c.Info.Id}] {previewError}");
                return 2;
            }
            plans.Add((c, mode, steps!));
        }

        output.WriteLine($"[골든 실행 계획] 사례 {plans.Count}개 · 폴더 {root}");
        foreach (var (c, mode, steps) in plans)
            output.WriteLine($"  {c.Info.Id} ({c.Info.Kind}) · {mode}: {string.Join(" → ", steps.Select(s => $"{s.Role}@{s.Agent}({s.Model}{(s.Effort is null ? "" : $", 추론 {s.Effort}")}) [{GuidelinesText(s.Guidelines)}{(s.AppendSha256 is { } ap ? $" · 모델별 덧붙임 {ap[..12]}" : "")}]"))} · 입력 {c.Input.Length:N0}자 · 기대 {c.Expected.Count} · 함정 {c.Traps.Count}");
        var chars = plans.Sum(p => p.Case.Input.Length);
        output.WriteLine($"  입력 합계 {chars:N0}자 (시스템 프롬프트 제외). 입력 토큰 추정 ≈ {chars / 3:N0} (글자 수 ÷ 3, 대략값)");
        foreach (var g in plans.SelectMany(p => p.Steps).GroupBy(s => s.Model))
            output.WriteLine($"  {g.Key}: 호출 {g.Count()}번 (구독 한도를 씁니다)");
        if (plans.Where(p => p.Case.Info.IsReplay).ToList() is { Count: > 0 } replays)
            output.WriteLine($"  replay 사례 {replays.Count}개 (작업 폴더 파일 {replays.Sum(p => p.Case.Context.Count)}개): 에이전트가 파일을 읽어 실제 입력은 위 추정보다 훨씬 크다.");

        // 지정한 지침 경로에 파일이 없는 경우는 서버(GuidelinesLoader)가 오류로 내고 위 미리보기에서 거절된다 (2026-10-22).
        // 지침을 쓰는 역할인데 파일을 못 찾았으면 실제 run_mode와 다른 조건이다 (2026-10-19: 셸 현재 폴더가 프로젝트 루트가 아니어서 5회가 지침 없이 돎).
        // 계획은 먼저 보인 뒤 거절한다 (미리보기에서도 사례·비용을 볼 수 있게). --no-guidelines면 파일이 있어도 빼므로 이 경우가 생기지 않는다.
        var missing = plans.Where(p => p.Steps.Any(s => s.Guidelines.Reason == GuidelinesProvenance.ReasonNoFile)).Select(p => p.Case.Info.Id).ToList();
        if (missing.Count > 0)
        {
            error.WriteLine($"[리뷰 지침 없음] 지침을 쓰는 역할인데 지침 파일을 찾지 못했습니다: {string.Join(", ", missing)}. " +
                            $"현재 폴더 {Environment.CurrentDirectory}에 REVIEW_GUIDELINES.md가 없고 REVIEW_GUIDELINES_PATH · Orchestration:GuidelinesPath도 없거나 파일이 없습니다. " +
                            $"프로젝트 루트에서 실행하거나 경로를 지정하세요. 일부러 지침 없이 비교할 때만 --no-guidelines (파일이 있어도 뺌).");
            return 2;
        }

        if (await runner.Fixed.WhyNotNowAsync(plans.SelectMany(p => p.Steps).Select(s => s.Agent), ct) is { } notNow)
        {
            error.WriteLine($"{notNow}\n어느 사례도 시작하지 않았습니다.");
            return 2;
        }

        if (!a.Yes)
        {
            output.WriteLine("외부 호출 없이 멈췄습니다. 실행하려면 같은 명령에 --yes를 붙이세요.");
            return 0;
        }

        using var running = runner.MarkRun(string.Join("+", plans.Select(p => p.Mode.ToString()).Distinct()), Tool);

        // 사례마다 결과 파일에 바로 붙인다 (중간에 실패·취소돼도 이미 비용을 쓴 사례의 점수는 남게).
        var label = a.Label ?? string.Join("+", plans.SelectMany(p => p.Steps).Select(s => s.Agent).Distinct());
        string? path = null;
        void Save(ResultRecord line) => path = AppendResults(root, label, [line], error) ?? path;

        var scores = new List<(GoldenCase, GoldenScore)>();
        var incomplete = new List<string>();
        var failed = false;
        var quota = false;
        string? ProviderOf(string agent) => options.Agents.FirstOrDefault(x => x.Name == agent)?.Provider;
        foreach (var (c, mode, steps) in plans)
        {
            if (ct.IsCancellationRequested) { error.WriteLine("[취소] 남은 사례는 돌리지 않았습니다."); failed = true; break; }

            if (c.Info.IsReplay)
            {
                var (replayScore, stop, replayQuota) = await RunReplayCaseAsync(a, c, mode, steps[0], runner, logPath, ProviderOf, Save, output, error, ct);
                if (replayScore is not null) scores.Add((c, replayScore));
                else failed = true;
                quota |= replayQuota;
                if (stop) break;
                continue;
            }

            var step = steps[0];
            string? runId; StepResult? result; ModeRunResult? refusal;
            try { (runId, result, refusal) = await runner.Fixed.RunAsync(mode.Name, c.Input, a.Agents, Tool, $"golden {c.Info.Id}", ct, a.NoGuidelines, step.Guidelines, a.Reasoning, step.AppendSha256, mode.Kind); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                error.WriteLine($"[취소] {c.Info.Id} 실행 중 취소. 남은 사례는 돌리지 않았습니다.");
                failed = true;
                break;
            }

            var baseLine = new ResultRecord { CaseId = c.Info.Id, Kind = c.Info.Kind, Mode = mode.Name, ModeKind = mode.Kind, RunId = runId, Agent = step.Agent, Model = step.Model,
                ReasoningEffort = step.Effort, InputSha256 = Sha(c.Input), KeySha256 = c.KeySha256,
                GuidelinesAttached = step.Guidelines.Attached, GuidelinesSha256 = step.Guidelines.Sha256, GuidelinesReason = step.Guidelines.Reason };
            if (result is not { Success: true })
            {
                var why = refusal?.Text ?? result?.Text ?? "결과 없음";
                error.WriteLine($"[{c.Info.Id}] 실행 실패: {Short(why)}");
                Save(baseLine with { Error = Short(why) });
                failed = true;
                if (result is { IsQuota: true }) { quota = true; QuotaStopNotice(error, ProviderOf(step.Agent) ?? step.Agent); break; }
                // 지침이 실행 전 확인과 달라졌으면 남은 사례도 다른 조건으로 돈다
                if (refusal?.Failure == ModeFailure.GuidelinesChanged) break;
                continue;
            }

            var structured = result.Structured;
            var record = FindRecord(runId!, logPath);
            if (structured is null || !structured.Parsed)
            {
                error.WriteLine($"[{c.Info.Id}] 구조화 출력이 없어 채점하지 못했습니다 (runId {runId}, {structured?.Error ?? "Output 없는 역할"}).");
                Save(baseLine with { Agent = result.Agent, Error = "구조화 출력 없음", Provenance = record?.Provenance });
                failed = true;
                continue;
            }

            var findings = structured.Findings.Select(GoldenFinding.From).ToList();
            var score = GoldenScorer.Score(c, findings);
            Print(output, c, score, findings);
            if (structured.State != OutputStates.Complete)
            {
                output.WriteLine($"  (출력 상태 {structured.State}{(structured.Error is null ? "" : $": {structured.Error}")})");
                incomplete.Add($"{c.Info.Id}({structured.State})");
            }
            scores.Add((c, score));
            Save(ResultLine(c, score, findings) with
            {
                Mode = mode.Name, ModeKind = mode.Kind, RunId = runId, Agent = result.Agent, Model = record?.Model ?? step.Model, ReasoningEffort = record is not null ? record.ReasoningEffort : step.Effort, // 기록이 있으면 "보내지 않음"(null)도 그대로
                OutputState = structured.State,
                InputTokens = result.InputTokens, OutputTokens = result.OutputTokens, ElapsedMs = result.ElapsedMs,
                Source = "run", Provenance = record?.Provenance,
                GuidelinesAttached = baseLine.GuidelinesAttached, GuidelinesSha256 = baseLine.GuidelinesSha256, GuidelinesReason = baseLine.GuidelinesReason,
            });
        }

        Summary(output, scores, path: null);
        if (path is not null) output.WriteLine($"결과: {path}");
        // 잘린 출력·자료 부족은 점수가 낮게 나올 수 있다 — 합계에 넣되 따로 알린다 (비교할 때 제외할지는 사람이 판단).
        if (incomplete.Count > 0) output.WriteLine($"출력 상태가 complete가 아닌 사례 {incomplete.Count}개 (합계에 포함): {string.Join(", ", incomplete)}");
        return quota ? 3 : failed ? 1 : 0;
    }

    /// <summary>멈춘 이유와 푸는 방법.</summary>
    private static void QuotaStopNotice(TextWriter error, string provider) =>
        error.WriteLine($"[Quota] 제공사 {provider} 한도 소진 — 남은 사례는 돌리지 않았습니다. " +
                        "한도가 초기화된 뒤 그 제공사로 가는 리뷰 사례 하나로 먼저 성공을 확인하고 다시 실행하세요. " +
                        $"codex-cli의 replay 사례는 소진 기록 뒤 {CliQuota.Hold.TotalHours:0}시간 동안 부르지 않으므로 확인용으로 쓰지 않습니다.");

    /// <summary>
    /// replay 사례 하나: run_mode와 같은 경로(ModeRunner.RunAsync)로 사례의 files/를 작업 폴더 원본 삼아 돌리고,
    /// 응답의 '## 지적'(self-reviewer 형식)을 읽어 채점한다. 기록 Tool은 golden. Quota(서버의 최근 Quota 빠른 실패 포함)면 남은 사례를 멈춘다.
    /// </summary>
    private static async Task<(GoldenScore? Score, bool Stop, bool Quota)> RunReplayCaseAsync(Args a, GoldenCase c, ModePick mode, PlanStep step, ModeRunner runner,
        string? logPath, Func<string, string?> providerOf, Action<ResultRecord> save, TextWriter output, TextWriter error, CancellationToken ct)
    {
        var baseLine = new ResultRecord { CaseId = c.Info.Id, Kind = c.Info.Kind, Mode = mode.Name, ModeKind = mode.Kind, Agent = step.Agent, Model = step.Model,
            ReasoningEffort = step.Effort, InputSha256 = InputHash(c), KeySha256 = c.KeySha256,
            GuidelinesAttached = step.Guidelines.Attached, GuidelinesSha256 = step.Guidelines.Sha256, GuidelinesReason = step.Guidelines.Reason };
        ModeRunResult run;
        try
        {
            run = await runner.RunAsync(mode.Name, c.Input, null, a.Agents, c.Context, null, $"golden {c.Info.Id}", null, ct, a.Reasoning,
                rootDir: c.FilesFolder, tool: Tool, kind: mode.Kind);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            error.WriteLine($"[취소] {c.Info.Id} 실행 중 취소. 남은 사례는 돌리지 않았습니다.");
            return (null, true, false);
        }

        var runId = run.RunId;
        var record = runId is null ? null : FindRecord(runId, logPath);
        if (record?.Response is not { } response)
        {
            var why = Short(run.Text);
            error.WriteLine($"[{c.Info.Id}] 실행 실패: {why}");
            save(baseLine with { RunId = runId, Error = why });
            if (run.Failure != ModeFailure.Quota) return (null, false, false);
            QuotaStopNotice(error, providerOf(step.Agent) ?? step.Agent);
            return (null, true, true);
        }

        var (findings, readError) = GoldenScorer.ReadFindings(response);
        if (readError is not null)
        {
            error.WriteLine($"[{c.Info.Id}] {readError} (runId {runId})");
            save(baseLine with { RunId = runId, Agent = record.Agent, Error = readError, Provenance = record.Provenance });
            return (null, false, false);
        }

        var score = GoldenScorer.Score(c, findings);
        Print(output, c, score, findings);
        save(ResultLine(c, score, findings) with
        {
            Mode = mode.Name, ModeKind = mode.Kind, RunId = runId, Agent = record.Agent, Model = record.Model ?? step.Model, ReasoningEffort = record.ReasoningEffort,
            InputTokens = record.InputTokens, OutputTokens = record.OutputTokens, ElapsedMs = record.ElapsedMs,
            Source = "run", Provenance = record.Provenance,
            GuidelinesAttached = baseLine.GuidelinesAttached, GuidelinesSha256 = baseLine.GuidelinesSha256, GuidelinesReason = baseLine.GuidelinesReason,
        });
        return (score, false, false);
    }

    // ── 출력 ─────────────────────────────────────────────────────────────

    private static void Print(TextWriter o, GoldenCase c, GoldenScore s, IReadOnlyList<GoldenFinding> findings)
    {
        var byId = findings.GroupBy(f => f.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        o.WriteLine();
        o.WriteLine($"[{c.Info.Id}] 찾음 {s.Found.Count}/{s.ExpectedCount} · 줄만 맞음 {s.Weak.Count} · 함정 걸림 {s.TrapHits.Count} · 짝 없는 지적 {s.Unmatched.Count} · 지적 {s.FindingCount}개");
        foreach (var e in c.Expected)
        {
            var pair = s.Found.FirstOrDefault(p => p.ItemId == e.Id);
            var weak = s.Weak.FirstOrDefault(p => p.ItemId == e.Id);
            o.WriteLine(pair is not null
                ? $"  찾음 {e.Id} ← {pair.FindingId} (강도 {pair.Strength}: {pair.Basis}) {Short(byId[pair.FindingId].Problem)}"
                : weak is not null
                ? $"  놓침(줄만 맞음 — 확인 필요) {e.Id} ← {weak.FindingId} ({weak.Basis}) {Short(byId[weak.FindingId].Problem)}"
                : $"  놓침 {e.Id}: {e.Summary}");
        }
        foreach (var t in s.TrapHits)
        {
            var trap = c.Traps.First(x => x.Id == t.ItemId);
            o.WriteLine($"  함정 걸림 — 검토 필요 {t.ItemId} ← {t.FindingId} (강도 {t.Strength}: {t.Basis}) {Short(byId[t.FindingId].Problem)}");
            if (trap.Why is not null) o.WriteLine($"      과거 기각 이유: {trap.Why}");
        }
        foreach (var id in s.Unmatched)
        {
            var f = byId[id];
            o.WriteLine($"  짝 없음 {id} [{f.Severity}] {f.Location} — {Short(f.Problem)}");
        }
    }

    private static void Summary(TextWriter o, IReadOnlyList<(GoldenCase Case, GoldenScore Score)> scores, string? path)
    {
        o.WriteLine();
        if (scores.Count > 0)
        {
            var expected = scores.Sum(s => s.Score.ExpectedCount);
            var found = scores.Sum(s => s.Score.Found.Count);
            o.WriteLine($"[합계] 찾음 {found}/{expected} ({(expected == 0 ? 0 : 100.0 * found / expected):0}%) · 줄만 맞음 {scores.Sum(s => s.Score.Weak.Count)} · 함정 걸림 {scores.Sum(s => s.Score.TrapHits.Count)} · 짝 없는 지적 {scores.Sum(s => s.Score.Unmatched.Count)}");
            foreach (var kind in scores.GroupBy(s => s.Case.Info.Kind))
                o.WriteLine($"  {kind.Key}: 찾음 {kind.Sum(s => s.Score.Found.Count)}/{kind.Sum(s => s.Score.ExpectedCount)}");
            o.WriteLine($"  정답지 묶음 해시 (채점한 사례 {scores.Count}개, expected+traps): {GoldenCaseLoader.SetKeyHash(scores.Select(s => s.Case))} · {GoldenScorer.Version}");
            o.WriteLine("자동 짝은 틀릴 수 있습니다. 근거(강도·파일·키워드)를 보고 확인하세요. 줄만 맞은 짝은 찾음에 세지 않습니다 (맞는 지적이면 정답지 키워드를 보강).");
        }
        if (path is not null) o.WriteLine($"결과: {path}");
    }

    private static string Short(string s)
    {
        var line = s.ReplaceLineEndings(" ").Trim();
        return line.Length <= 160 ? line : line[..160] + "…";
    }

    // ── 결과 파일 ─────────────────────────────────────────────────────────

    /// <summary>results/&lt;날짜&gt;_&lt;라벨&gt;.jsonl의 한 줄 (사례 하나).</summary>
    internal sealed record ResultRecord
    {
        public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.Now;
        public required string CaseId { get; init; }
        public required string Kind { get; init; }
        public string? Mode { get; init; }

        /// <summary>모드의 종류 (run_mode의 kind). 기본이면 null.</summary>
        public string? ModeKind { get; init; }
        public string? Source { get; init; }
        public string? RunId { get; init; }
        public string? Agent { get; init; }
        public string? Model { get; init; }

        /// <summary>보낸 추론 강도. 보내지 않았으면 null.</summary>
        public string? ReasoningEffort { get; init; }
        public string? OutputState { get; init; }
        public string? Error { get; init; }
        public int? Expected { get; init; }
        public int? Found { get; init; }
        public int? TrapHits { get; init; }
        public int? Unmatched { get; init; }
        public int? Findings { get; init; }
        public IReadOnlyList<GoldenPair>? Pairs { get; init; }

        /// <summary>줄만 맞은 짝 (찾음에 안 셈).</summary>
        public IReadOnlyList<GoldenPair>? Weak { get; init; }
        public IReadOnlyList<string>? Missed { get; init; }
        public IReadOnlyList<GoldenPair>? Traps { get; init; }

        /// <summary>이미 찾은 항목을 한 번 더 짚은 지적 (찾음 · 짝 없음 어디에도 안 셈, 채점기 판 2).</summary>
        public IReadOnlyList<GoldenPair>? Duplicates { get; init; }
        public IReadOnlyList<GoldenFinding>? UnmatchedFindings { get; init; }

        /// <summary>채점 방식 판 (<see cref="GoldenScorer.Version"/>). 정답지 해시와 함께 봐야 점수를 비교할 수 있다.</summary>
        public string? ScorerVersion { get; init; }
        public long? InputTokens { get; init; }
        public long? OutputTokens { get; init; }
        public long? ElapsedMs { get; init; }

        /// <summary>사례 입력 원문(input.md) 해시. 같은 사례인데 값이 다르면 입력이 바뀐 것이다 (점수 비교 불가).</summary>
        public string? InputSha256 { get; init; }

        /// <summary>정답지(expected.json + traps.json) 해시. 값이 다르면 정답지가 바뀐 것이다 (점수 차이가 모델·프롬프트 때문이 아닐 수 있음).</summary>
        public string? KeySha256 { get; init; }

        /// <summary>그 호출의 지침·시스템 프롬프트·modes.json 해시 (호출 기록에서 가져옴).</summary>
        public CallProvenance? Provenance { get; init; }

        /// <summary>
        /// 실행 전 확인 때의 지침 (붙음 여부·원본 해시·안 붙은 사유). Provenance는 호출 기록을 다시 읽어 붙이므로 실패 줄에는 없을 수 있어,
        /// 지침 있음·없음 실행을 결과 파일만으로 구분하려고 따로 남긴다.
        /// </summary>
        public bool? GuidelinesAttached { get; init; }
        public string? GuidelinesSha256 { get; init; }
        public string? GuidelinesReason { get; init; }
    }

    private static string GuidelinesText(GuidelinesProvenance g) => g.Attached ? $"지침 붙음: {g.Path}" : $"지침 없음 ({g.Reason})";
    private static ResultRecord ResultLine(GoldenCase c, GoldenScore s, IReadOnlyList<GoldenFinding> findings)
    {
        var unmatched = s.Unmatched.ToHashSet(StringComparer.Ordinal);
        return new ResultRecord
        {
            CaseId = c.Info.Id, Kind = c.Info.Kind, Mode = c.Info.Mode, ModeKind = c.Info.ModeKind, InputSha256 = InputHash(c), KeySha256 = c.KeySha256,
            Expected = s.ExpectedCount, Found = s.Found.Count, TrapHits = s.TrapHits.Count, Unmatched = s.Unmatched.Count, Findings = s.FindingCount,
            Pairs = s.Found, Weak = s.Weak.Count == 0 ? null : s.Weak, Missed = s.Missed, Traps = s.TrapHits,
            Duplicates = s.Duplicates.Count == 0 ? null : s.Duplicates,
            UnmatchedFindings = [.. findings.Where(f => unmatched.Contains(f.Id))],
            ScorerVersion = GoldenScorer.Version,
        };
    }

    private static string? AppendResults(string root, string label, IReadOnlyList<ResultRecord> lines, TextWriter error)
    {
        if (lines.Count == 0) return null;
        try
        {
            var dir = Path.Combine(root, GoldenCaseLoader.ResultsFolder);
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, $"{DateTime.Now:yyyy-MM-dd}_{label}.jsonl");
            var text = MaskUserName(string.Concat(lines.Select(l => JsonSerializer.Serialize(l, ResultJson) + "\n")));
            File.AppendAllText(path, text, new UTF8Encoding(false));
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error.WriteLine($"[경고] 결과 파일을 쓰지 못했습니다: {ex.Message} (점수는 위 출력과 호출 기록에 있음)");
            return null;
        }
    }

    /// <summary>
    /// 결과 줄의 "Users\&lt;사용자 이름&gt;"(provenance의 지침 · modes · 기록 경로)을 "Users\&lt;user&gt;"로 가린다. 골든 폴더를 별도 저장소로 push할 때
    /// 개인 값 검사(push 훅 H2)에 걸리지 않게 (2026-10-27, 사용자 결정 "가리고 앞으로도 가림"). 정답지 · 입력 해시와는 무관한 결과 파일만.
    /// JSON의 "\\\\" 이스케이프도 같이 맞도록 구분자는 \ · / 여러 개를 받는다.
    /// </summary>
    internal static string MaskUserName(string text, string? userName = null)
    {
        userName ??= Path.GetFileName(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\', '/'));
        if (string.IsNullOrEmpty(userName)) return text;
        return Regex.Replace(text, @"(?<=[Uu]sers[\\/]+)" + Regex.Escape(userName) + @"(?![A-Za-z0-9_.-])", "<user>");
    }

    private static CallRecord? FindRecord(string runId, string? logPath)
    {
        try
        {
            return CallLog.ReadSince(DateTimeOffset.Now.AddHours(-1), logPath).LastOrDefault(r => r.RunId == runId && r.Success);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null; // provenance는 부가 정보. 없으면 결과 줄에서 빠진다.
        }
    }

    private static string Sha(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>
    /// 사례 입력 해시. replay는 실제 입력이 복원한 코드라 input.md + context.json + files/(경로 순, "경로\n" + 바이트)를 함께 해시한다 —
    /// files를 보강해도 같은 입력으로 비교되지 않게 (sub_self 2f9f8ff874 C4). 그 밖의 사례는 input.md 원문만 (예전 결과와 같은 값).
    /// </summary>
    internal static string InputHash(GoldenCase c)
    {
        if (!c.Info.IsReplay) return Sha(c.Input);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(Encoding.UTF8.GetBytes(c.Input));
        var context = Path.Combine(c.Folder, GoldenCaseLoader.ContextFile);
        if (File.Exists(context)) sha.AppendData(File.ReadAllBytes(context));
        if (Directory.Exists(c.FilesFolder))
            foreach (var file in Directory.EnumerateFiles(c.FilesFolder, "*", SearchOption.AllDirectories)
                         .Select(f => (Full: f, Rel: Path.GetRelativePath(c.FilesFolder, f).Replace('\\', '/'))).OrderBy(f => f.Rel, StringComparer.Ordinal))
            {
                sha.AppendData(Encoding.UTF8.GetBytes(file.Rel + "\n"));
                sha.AppendData(File.ReadAllBytes(file.Full));
            }
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }
}
