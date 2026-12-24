using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HB.Chat;

/// <summary>
/// claude CLI 버전 기록 — 데이터 폴더 cli.json. 카드(승인 · 질문)는 CLI의 stream-json 제어 요청 모양에 기대므로, 확인하지 않은 판이면 화면에 띠를 띄운다.
/// Seen: 마지막으로 본 판 (실행 init · 앱 시작 때 claude --version), Checked: 카드 자가 시험을 통과한 판(처음 본 판은 확인한 것으로 — 사용자 결정),
/// LastTest: 마지막 자가 시험 결과.
/// </summary>
public sealed partial class CliVersions(Func<string> dataFolder)
{
    public sealed record TestStep(string Name, string State, string? Detail);

    public sealed record TestResult(DateTimeOffset At, string? Version, bool Passed, IReadOnlyList<TestStep> Steps, string? Error);

    public sealed record State
    {
        public string? Seen { get; init; }
        public string? Checked { get; init; }
        public DateTimeOffset? CheckedAt { get; init; }
        public TestResult? LastTest { get; init; }

        /// <summary>띠를 띄울지: 본 판이 확인한 판과 다르거나, 마지막 자가 시험이 지금 판에서 실패했을 때.</summary>
        public bool NeedsCheck => Seen is not null && (Seen != Checked || LastTest is { Passed: false } t && t.Version == Seen);
    }

    /// <summary>방 목록 위 띠의 글 — 확인할 것이 없으면 null.</summary>
    public static string? Banner(State cli) => !cli.NeedsCheck ? null
        : cli.LastTest is { Passed: false } t && t.Version == cli.Seen
            ? $"claude CLI {cli.Seen}: 카드 자가 시험 실패 — 설정에서 확인"
            : $"claude CLI {cli.Checked ?? "?"} → {cli.Seen}: 카드를 아직 확인하지 않은 판 — 설정 › 카드 자가 시험";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>모든 인스턴스가 같은 잠금 (시험 · 실행이 따로 만들어도 같은 파일).</summary>
    private static readonly Lock _gate = new();

    private JsonFile<State> Target() => new(Path.Combine(dataFolder(), "cli.json"), Json);

    public State Read()
    {
        lock (_gate) return Target().Read().Value ?? new State();
    }

    /// <summary>
    /// 본 판을 적는다 — 처음 쓰는 것이면 그 판을 확인한 것으로 (결정 "지금 판을 확인함으로"). 바뀌었으면 true.
    /// 기록이 깨졌으면 확인한 판을 모르는 채로 두어 띠가 뜨고(자가 시험이 풀어 준다), 잠겨서 못 읽었으면 쓰지 않는다.
    /// </summary>
    public bool Note(string? version)
    {
        if (Clean(version) is not { } v) return false;
        lock (_gate)
        {
            var read = Target().Read();
            if (read.State == JsonState.Unreadable) return false;
            var now = read.Value ?? new State();
            if (now.Seen == v) return false;
            var first = read.State != JsonState.Broken && now is { Seen: null, Checked: null };
            Write(first ? now with { Seen = v, Checked = v, CheckedAt = DateTimeOffset.Now } : now with { Seen = v });
            return true;
        }
    }

    /// <summary>자가 시험 결과를 남긴다 — 통과면 그 판을 확인한 판으로. 기록이 잠겨 못 읽었으면 통과만 남긴다 (실패를 쓰면 확인한 판을 잃는다).</summary>
    public void Save(TestResult result)
    {
        lock (_gate)
        {
            var read = Target().Read();
            if (read.State == JsonState.Unreadable && !result.Passed) return;
            var now = read.Value ?? new State();
            var seen = Clean(result.Version) ?? now.Seen;
            Write(result.Passed && seen is not null
                ? now with { Seen = seen, Checked = seen, CheckedAt = result.At, LastTest = result }
                : now with { Seen = seen, LastTest = result });
        }
    }

    private void Write(State state) => _ = Target().TryWrite(state); // 실패하면 다음 실행 때 다시 적힌다

    /// <summary>판 글자만 (예 "2.1.312 (Claude Code)" → "2.1.312"). 모양이 아니면 null.</summary>
    public static string? Clean(string? version) => version is not null && VersionShape().Match(version) is { Success: true } m ? m.Value : null;

    [GeneratedRegex(@"\d+\.\d+\.\d+(?:[-.][0-9A-Za-z.]+)?")]
    private static partial Regex VersionShape();

    /// <summary>
    /// claude --version (토큰 없음) — 앱을 켤 때 백그라운드로 한 번, 첫 말 전에도 띠가 보이게. 시간 제한 안에 못 읽으면 null.
    /// </summary>
    public static async Task<string?> AskVersionAsync(string claudePath, TimeSpan timeout)
    {
        Process? p = null;
        try
        {
            // 표준 오류는 받지 않는다 — 읽지 않는 파이프가 차면 자식이 막힌다
            p = Process.Start(new ProcessStartInfo(claudePath, "--version")
            {
                RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8,
            });
            if (p is null) return null;
            using var cts = new CancellationTokenSource(timeout);
            var output = await p.StandardOutput.ReadToEndAsync(cts.Token);
            await p.WaitForExitAsync(cts.Token);
            return Clean(output);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or OperationCanceledException or IOException)
        {
            // 시간 제한에 걸린 claude(로그인 · 업데이트 확인 등으로 멈춤)는 끝낸다 — 앱이 꺼질 때까지 남지 않게
            try { if (p is { HasExited: false }) p.Kill(entireProcessTree: true); }
            catch (Exception kill) when (kill is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
            return null;
        }
        finally { p?.Dispose(); }
    }
}

/// <summary>
/// 카드 자가 시험 (설정 단추로만 — 사용자 결정): 임시 작업 폴더에서 claude를 명령 단계로 한 턴 돌려, 명령 승인 요청 · 질문 요청 · 글 조각 · 결과가
/// 이 앱이 읽는 모양 그대로 오고, 앱의 답이 CLI에 듣는지 본다. 앱이 자동으로 답한다 — 허용은 정해 둔 mkdir 한 줄일 때만, 질문은 첫 선택지.
/// 단계: 통과 · 실패(왔는데 모양이 다름 · 허용 답이 듣지 않음) · 안 옴(모델이 지시대로 도구를 안 부름 · CLI가 묻지 않음 — 다시 해 볼 수 있음).
/// </summary>
public static class CliSelfTest
{
    /// <summary>
    /// 단계 이름. 웹 단계는 "내장 문서 사이트 목록 밖 사이트를 앱에 묻는지"만 본다 — 목록이 늘거나 줄어든 것 자체는 잡지 못한다.
    /// </summary>
    public const string BashStep = "명령 승인 카드", AskStep = "질문 카드", WebStep = "웹 가져오기 요청 (목록 밖 사이트)", StreamStep = "글 조각 · 결과";

    /// <summary>
    /// 웹 가져오기 단계의 주소 — claude에 내장된 문서 사이트 목록 밖이라 CLI가 앱에 물어야 한다 (사용자 실측 2026-10-30: example.com은 목록에 없음).
    /// 앱은 거절만 해 실제로 가져오지 않는다.
    /// </summary>
    public static string WebUrl(string nonce) => $"https://example.com/hb-selftest-{nonce}";

    public const string Passed = "통과", Failed = "실패", Missing = "안 옴";

    /// <summary>프롬프트 첫 낱말 — 가짜 claude가 이 모드로 답한다 (시험).</summary>
    public const string PromptHead = "hb-selftest";

    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(2);

    private static readonly SemaphoreSlim _one = new(1, 1);

    /// <summary>이미 도는 중이라 시작하지 않았을 때의 Error (그 결과는 기록하지 않는다).</summary>
    public const string BusyError = "자가 시험이 이미 도는 중입니다.";

    /// <summary>지금 도는 중인지 (설정 화면 단추를 막는다).</summary>
    public static bool Running => _one.CurrentCount == 0;

    /// <summary>
    /// 승인을 묻게 할 명령 — 쓰기(mkdir)라야 CLI가 호스트에 묻는다 (echo 같은 읽기 전용 명령은 CLI가 묻지 않고 돌릴 수 있다). 자가 시험 폴더 안이고 매번 비운다.
    /// </summary>
    public static string Command(string nonce) => $"mkdir hb-selftest-{nonce}";

    public static string Prompt(string nonce) =>
        $"{PromptHead} — 이 앱의 카드 자가 시험이다. 다른 말이나 도구 없이 아래 순서대로만 한다.\n" +
        $"1. Bash 도구로 정확히 이 명령을 실행한다: {Command(nonce)}\n" +
        "2. AskUserQuestion 도구로 질문 하나를 묻는다: 질문 \"자가 시험 질문\", 머리 \"시험\", 선택지 \"예\" · \"아니요\", 하나만 고름.\n" +
        $"3. WebFetch 도구로 {WebUrl(nonce)} 을 가져온다 (prompt는 \"제목\"). 거절되는 것이 정상이니 다시 시도하지 않는다.\n" +
        "4. 마지막으로 \"자가 시험 끝\"이라고만 답한다.";

    /// <summary>부른 쪽이 취소해(설정 화면을 떠남) 끝까지 못 돈 결과의 Error — 실패가 아니라 기록하지 않는다.</summary>
    public const string AbortedError = "자가 시험을 끝까지 돌리지 못했습니다 (화면을 떠남).";

    /// <summary>
    /// 한 번 돈다. <paramref name="process"/>: (RunSpec, 작업 폴더) → 실행할 프로세스 (시험은 가짜 claude). 이미 도는 중이면 <see cref="BusyError"/>,
    /// 부른 쪽이 취소하면 <see cref="AbortedError"/>만 든 결과 — 둘 다 기록하지 않는다.
    /// 통과는 요청 모양만이 아니라 왕복으로 본다: 명령은 허용한 mkdir 폴더가 실제로 생겼는지, 질문은 CLI가 허용 답을
    /// 거절로 세지 않았는지(우리가 거절한 수보다 거절이 많으면 실패).
    /// </summary>
    public static async Task<CliVersions.TestResult> RunAsync(string dataFolder, string model, string mcpServer,
        Func<RunSpec, string, ProcessSpec> process, CancellationToken ct = default)
    {
        if (!await _one.WaitAsync(0, CancellationToken.None)) return new CliVersions.TestResult(DateTimeOffset.Now, null, false, [], BusyError);
        try
        {
            var root = Path.Combine(dataFolder, "selftest");
            var workspace = Path.Combine(root, "ws");
            var mcp = Path.Combine(root, "mcp.json");
            try
            {
                // 앞 시험이 만든 폴더를 지우고 새로 (mkdir 결과가 쌓이지 않고, 이번 폴더가 이번 실행에서 생긴 것이게)
                if (Directory.Exists(workspace)) Directory.Delete(workspace, recursive: true);
                Directory.CreateDirectory(workspace);
                File.WriteAllText(mcp, "{\"mcpServers\":{}}", new UTF8Encoding(false));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new CliVersions.TestResult(DateTimeOffset.Now, null, false, [], $"자가 시험 폴더를 준비하지 못했습니다: {ex.Message}"); // C5 — 500 대신
            }
            var nonce = Guid.NewGuid().ToString("N")[..8];
            var expected = Command(nonce);
            var made = Path.Combine(workspace, $"hb-selftest-{nonce}");
            var spec = new RunSpec(PermissionLevel.Command, model, Guid.NewGuid().ToString("D"), false, mcp, mcpServer, null);

            string? version = null;
            var bashAsked = false; string? bashShape = null; string? bashOther = null;
            var askAnswered = false; string? askShape = null;
            var webAsked = false; string? webOther = null;
            var ourDenials = 0;
            var deltas = 0;
            ResultEvent? result = null;
            string Deny(string why)
            {
                ourDenials++;
                return PermissionDecision.Deny(why);
            }
            Task<string> Decide(ToolPermission p, CancellationToken _)
            {
                if (p.Tool == "Bash")
                {
                    // 한 번 정해 둔 명령을 허용했으면 그 뒤 다른 Bash는 거절만 — 단계는 바꾸지 않는다 (C3)
                    var card = ApprovalRequest.Parse(p.RequestJson);
                    if (card is null) { bashShape ??= "승인 요청 모양을 읽지 못함"; return Task.FromResult(Deny("자가 시험: 요청을 읽지 못함")); }
                    if (!card.Truncated && card.Summary.Trim() == expected) { bashAsked = true; return Task.FromResult(PermissionDecision.Allow(p.InputJson)); }
                    bashOther ??= card.Summary; // 모델이 지시와 다른 명령 — CLI 모양 문제가 아니다
                    return Task.FromResult(Deny("자가 시험: 정해 둔 명령이 아님"));
                }
                if (p.Tool == ClaudeArgs.AskTool)
                {
                    var q = QuestionRequest.Parse(p.InputJson);
                    if (q is not { Items.Count: > 0 } || q.Items[0].Options.Count == 0)
                    {
                        askShape ??= "질문 요청 모양을 읽지 못함";
                        return Task.FromResult(Deny("자가 시험: 질문 모양을 읽지 못함"));
                    }
                    askAnswered = true;
                    return Task.FromResult(PermissionDecision.Allow(q.WithAnswers(new Dictionary<string, string> { [q.Items[0].Question] = q.Items[0].Options[0].Label })));
                }
                if (p.Tool == ClaudeArgs.WebFetchTool)
                {
                    // 목록 밖 사이트 가져오기 요청이 앱에 오는지만 본다 — 늘 거절(실제로 가져오지 않음)
                    var url = TerminalMcp.ParseString(p.InputJson, "url");
                    if (url == WebUrl(nonce)) webAsked = true;
                    else webOther ??= url ?? "(주소 없음)";
                    return Task.FromResult(Deny("자가 시험: 가져오지 않음 (거절이 정상)"));
                }
                return Task.FromResult(Deny("자가 시험: 다른 도구는 쓰지 않음"));
            }
            void OnEvent(StreamEvent ev)
            {
                if (ev is InitEvent init) version = CliVersions.Clean(init.Version);
                else if (ev is DeltaEvent) deltas++;
                else if (ev is TurnEndedEvent { User: true } ended) result = ended.Result;
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(Timeout);
            string? failed;
            try
            {
                // 한 턴 뒤 닫는다 — 쉬지 않고 result에서
                (var session, failed) = await ClaudeSession.StartAsync(ClaudeSession.WithReplay(process(spec, workspace)), Prompt(nonce), OnEvent, Decide,
                    new() { IdleGrace = TimeSpan.Zero });
                if (session is not null)
                {
                    session.EndAfterTurn("done");
                    SessionExit exit;
                    using (cts.Token.Register(() => session.Stop())) exit = await session.Completion;
                    failed = result is null ? exit.Error ?? $"결과 없이 끝났습니다 (종료 코드 {exit.ExitCode})."
                        : result.Ok ? null : $"실행 오류 ({result.Subtype}): {result.Text}";
                }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return new CliVersions.TestResult(DateTimeOffset.Now, version, false, [], $"실행하지 못했습니다: {ex.Message}");
            }
            if (ct.IsCancellationRequested) return new CliVersions.TestResult(DateTimeOffset.Now, version, false, [], AbortedError);

            var folderMade = Directory.Exists(made);
            var (bash, bashDetail) = bashShape is { } shape ? (Failed, shape)
                : bashAsked ? folderMade ? (Passed, (string?)null) : (Failed, "허용했는데 명령이 돌지 않음 — 허용 답이 CLI에 듣지 않았을 수 있음")
                : folderMade ? (Missing, "CLI가 묻지 않고 허용함 — 사용자 허용 규칙(~/.claude 설정)일 수 있음") // C4
                : (Missing, bashOther is { } other ? $"모델이 다른 명령을 부름: {other}" : "명령 승인 요청이 오지 않음");
            // CLI가 센 거절이 우리가 거절한 수보다 많으면 허용 답 하나가 거절로 처리된 것 — 남은 허용 답은 질문 쪽
            var (ask, askDetail) = askShape is { } qShape ? (Failed, qShape)
                : !askAnswered ? (Missing, "질문 요청이 오지 않음")
                : result?.Denials > ourDenials && bash == Passed ? (Failed, "허용 답이 CLI에서 거절로 처리됨")
                : (Passed, (string?)null);
            // 웹 가져오기가 오지 않으면 CLI가 묻지 않고 가져왔거나(목록이 바뀜) 모델이 부르지 않음 — 둘 다 "안 옴"
            var (web, webDetail) = webAsked ? (Passed, (string?)null)
                : (Missing, webOther is { } wo ? $"모델이 다른 주소를 부름: {wo}"
                    : "웹 가져오기 요청이 오지 않음 — CLI가 묻지 않고 가져왔거나(내장 문서 사이트 목록이 바뀜 · 사용자 WebFetch 허용 규칙일 수 있음) 모델이 부르지 않음");
            var stream = failed is not null ? Failed : deltas > 0 ? Passed : Missing;
            var streamDetail = failed ?? (deltas == 0 ? "글 조각(stream_event)이 오지 않음" : null);
            IReadOnlyList<CliVersions.TestStep> steps =
            [
                new(BashStep, bash, bashDetail),
                new(AskStep, ask, askDetail),
                new(WebStep, web, webDetail),
                new(StreamStep, stream, streamDetail),
            ];
            // 실행 오류(claude를 못 찾음 등)는 맨 위에 — init이 없다는 말에 묻히지 않게 (C5)
            var error = cts.IsCancellationRequested ? "시간 안에 끝나지 않았습니다."
                : version is null ? failed ?? "init에서 CLI 판을 읽지 못했습니다."
                : null;
            return new CliVersions.TestResult(DateTimeOffset.Now, version, error is null && steps.All(s => s.State == Passed), steps, error);
        }
        finally { _one.Release(); }
    }
}
