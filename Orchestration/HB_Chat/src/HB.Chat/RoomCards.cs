namespace HB.Chat;

/// <summary>카드가 방에 바라는 것 (<see cref="RoomHub"/>가 준다). <see cref="Timeout"/> · <see cref="Log"/> 밖은 방 잠금 안에서 부른다.</summary>
internal interface ICardHost
{
    void Show(LiveEvent ev);
    void SetFace(Face face);

    /// <summary>그 세대의 실행이 아직 이 방의 실행인지 (화면 턴이든 쉬는 실행이든).</summary>
    bool RunAlive(int generation);

    /// <summary>화면 턴 도중인지 — 쉬는 실행만 있으면 아니다.</summary>
    bool InTurn { get; }

    /// <summary>지금 방 단계. 방이 없어졌으면 null.</summary>
    PermissionLevel? Level { get; }

    /// <summary>쉬는 실행이 사는 최대 분.</summary>
    int RestMinutes { get; }

    /// <summary>새 방 카드 값의 문제 (새 방 화면과 같은 검사). 없으면 null.</summary>
    string? CheckRoomOpen(RoomOpenSpec pick);

    TimeSpan Timeout { get; }
    ApprovalLog? Log { get; }
}

/// <summary>
/// 한 방의 승인 · 질문 카드: 띄우고, 화면의 답 · 시간 초과 · 중지 가운데 먼저 온 것으로 끝낸다. "이 턴 동안 묻지 않기"도 여기 있다.
/// 방 잠금을 같이 쓴다 — 카드 · 표정 · 실행 상태가 화면에 한 차례로 나가야 한다.
/// </summary>
internal sealed class RoomCards(string roomId, Lock gate, ICardHost host)
{
    /// <summary>승인 기록에 남길 계획 글 길이 (글자).</summary>
    public const int PlanLogChars = 2_000;

    /// <summary>"이 턴 동안 묻지 않기"로 허용한 명령의 기록 문구.</summary>
    public const string TurnAllowLabel = "이 턴 허용";

    /// <summary>"이 폴더 늘 허용"으로 허용한 쓰기의 기록 문구.</summary>
    public const string AlwaysFolderLabel = "허용 + 폴더 늘 허용";

    private readonly Dictionary<string, PendingApproval> _approvals = [];
    private readonly Dictionary<string, PendingQuestion> _questions = [];

    /// <summary>
    /// "이 턴 동안 묻지 않기": 켜져 있으면 명령을 카드 없이 허용한다. 저장하지 않는다 — 턴이 끝날 때 · 중지 · 명령 아래로 내릴 때 · 화면의 끄기로 꺼진다.
    /// 바꿀 때는 <see cref="SetTrust"/>로 (화면 표시).
    /// </summary>
    public bool Trusted { get; private set; }

    /// <summary>답을 기다리는 카드 (잠금 안에서 읽는다).</summary>
    public IEnumerable<ApprovalView> OpenApprovals => _approvals.Values.Where(p => !p.Answer.Task.IsCompleted).Select(p => p.View);
    public IEnumerable<QuestionView> OpenQuestions => _questions.Values.Where(q => !q.Answer.Task.IsCompleted).Select(q => q.View);

    /// <summary>답을 기다리는 카드의 표정 — 승인이 먼저. 없으면 null.</summary>
    public Face? WaitingFace => OpenApprovals.Any() ? Face.Approval : OpenQuestions.Any() ? Face.Question : null;

    /// <summary>답을 기다리는 카드(승인 · 질문)가 있는지.</summary>
    public bool Waiting => WaitingFace is not null;

    /// <summary>떠 있던 승인마다 기록 · approval-done까지 끝나는 일 (잠금 안에서 모은다).</summary>
    public Task[] Settling => [.. _approvals.Values.Select(p => p.Settled.Task)];

    private sealed class PendingApproval(ApprovalRequest request, DateTimeOffset expiresAt)
    {
        public readonly string Id = Guid.NewGuid().ToString("N")[..10];
        public readonly ApprovalRequest Request = request;
        public readonly DateTimeOffset ExpiresAt = expiresAt;
        public readonly TaskCompletionSource<ApprovalAnswer> Answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>카드에 남길 결정 (허용 · 이 턴 허용 · 거절 …). 답을 정한 쪽이 적는다.</summary>
        public string? Label;
        /// <summary>화면 턴 도중 뜬 카드인지 — 쉬는 동안(턴 없음) 뜬 카드는 "이 턴 동안 묻지 않기"를 받지 않는다(턴 경계가 없어 쉬는 시간 전체로 넓어짐, self C8).</summary>
        public bool InTurn;

        /// <summary>백그라운드가 사는 최대 분(상한) — 카드에 보인다 (self C3).</summary>
        public int RestMinutes;

        /// <summary>결정을 기록하고 approval-done을 알린 뒤 끝난다 — 실행 끝 알림(end)이 그 뒤에 나가게 기다린다.</summary>
        public readonly TaskCompletionSource Settled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ApprovalView View => new(Id, Request.Tool, Request.Summary, Request.Description, ExpiresAt, Request.Truncated)
        {
            Mode = Request.Mode,
            RoomOpen = Request.RoomOpen,
            Extra = Request.Extra,
            OutsideWrite = Request.OutsideWrite,
            Risky = Request.Risky,
            Plan = Request.IsPlan,
            FromAgent = Request.FromAgent,
            TurnAllow = Request.TurnAllowable && InTurn,
            AlwaysFolder = Request.DenyOnly ? null : Request.AlwaysFolder,
            BackgroundMinutes = Request.Background ? RestMinutes : null,
        };
    }

    /// <summary>질문 카드 하나 (3차 a). 답은 질문 글 → 답, null이면 답하지 않음(거절 — Label에 이유).</summary>
    private sealed class PendingQuestion(QuestionRequest request, DateTimeOffset expiresAt)
    {
        public readonly string Id = Guid.NewGuid().ToString("N")[..10];
        public readonly QuestionRequest Request = request;
        public readonly DateTimeOffset ExpiresAt = expiresAt;
        public readonly TaskCompletionSource<IReadOnlyDictionary<string, string>?> Answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? Label;

        public QuestionView View => new(Id, Request.Items, ExpiresAt);
    }

    /// <summary>
    /// 승인 카드를 띄우고 답 · 시간 초과 · 실행 쪽 끊김(aborted) · 중지 중 먼저 오는 것으로 끝낸다. 답은 기록에도 남긴다.
    /// 그 세대의 실행이 아니면(이미 끝남 · 중지) null.
    /// </summary>
    public async Task<ApprovalAnswer?> RequestApprovalAsync(int generation, ApprovalRequest request, CancellationToken aborted)
    {
        var timeout = host.Timeout;
        PendingApproval? waiting = null;
        lock (gate)
        {
            if (!host.RunAlive(generation)) return null;
            // "이 턴 동안 묻지 않기": 켜기와 같은 잠금에서 보아 일괄 허용을 비껴간 요청이 카드로 남지 않게.
            // 단계도 Decide처럼 잠금 안에서 다시 본다 — 그사이 내렸으면 카드로 간다
            if (!(Trusted && request.TurnAllowable && host.Level is PermissionLevel.Command or PermissionLevel.App))
            {
                waiting = new PendingApproval(request, DateTimeOffset.Now + timeout)
                {
                    InTurn = host.InTurn,
                    RestMinutes = host.RestMinutes,
                };
                _approvals[waiting.Id] = waiting;
                host.Show(new LiveEvent("approval") { Approval = waiting.View });
                host.SetFace(Face.Approval);
            }
        }
        if (waiting is not { } pending)
        {
            host.Log?.Write(roomId, request, TurnAllowLabel);
            return new ApprovalAnswer(true, null);
        }

        using var wait = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        wait.CancelAfter(timeout);
        try
        {
            await pending.Answer.Task.WaitAsync(wait.Token);
        }
        catch (OperationCanceledException)
        {
            // 실행이 먼저 끝났으면(프로세스 종료 · 취소) 답을 돌려줘도 버려진다. 아니면 시간 초과 — 둘 다 거절.
            var (label, message) = aborted.IsCancellationRequested
                ? ("끊김", "승인 요청이 claude 쪽에서 먼저 끊겼습니다.")
                : ("시간 초과", "사용자가 시간 안에 답하지 않아 거절했습니다. 필요하면 다시 요청하세요.");
            lock (gate)
            {
                if (pending.Answer.TrySetResult(new ApprovalAnswer(false, message))) pending.Label = label;
            }
        }

        var answer = await pending.Answer.Task;
        // 답을 정한 쪽(End 등)은 TrySetResult 뒤 잠금 안에서 Label을 적는다 — 잠금으로 기다려 읽는다
        string decision;
        lock (gate) decision = pending.Label ?? (answer.Allow ? "허용" : "거절");
        // 기록을 approval-done보다 먼저 — 화면이 턴 끝에 기록을 다시 받을 때 방 기록 줄이 이미 있게
        // 계획 글은 앞 2,000자만 기록한다 — 승인 기록이 계획 전문으로 커지지 않게 (지휘자 검토 S4)
        var logged = request.IsPlan && request.Summary.Length > PlanLogChars ? request with { Summary = request.Summary[..PlanLogChars] + "…" } : request;
        host.Log?.Write(roomId, logged, decision);
        lock (gate)
        {
            _approvals.Remove(pending.Id);
            host.Show(new LiveEvent("approval-done") { Approval = pending.View, Text = pending.Label });
            // 다른 카드가 남았으면 그대로 승인 기다림, 아니면 도구 단계로 (허용이면 명령이 돈다, 거절이면 곧 다음 글).
            // Busy가 아니라 Cts로 본다: 실행이 끝나는 잠금에서 Cts를 먼저 비우므로 end 뒤에 face가 나가지 않는다.
            if (host.InTurn && _approvals.Count == 0) host.SetFace(_questions.Count > 0 ? Face.Question : Face.Tool);
        }
        pending.Settled.TrySetResult();
        return answer;
    }

    /// <summary>
    /// 질문 카드를 띄우고 답 · 답하지 않기 · 시간 초과 · 실행 쪽 끊김 · 중지 중 먼저 오는 것으로 끝낸다 (3차 a). Answers가 null이면 답 없음(Label = 이유).
    /// 기록(approvals.jsonl)에도 질문 → 답을 남긴다.
    /// </summary>
    public async Task<(IReadOnlyDictionary<string, string>? Answers, string Label)> RequestQuestionAsync(
        int generation, QuestionRequest request, CancellationToken aborted)
    {
        var timeout = host.Timeout;
        PendingQuestion pending;
        lock (gate)
        {
            if (!host.RunAlive(generation)) return (null, "실행 끝남");
            pending = new PendingQuestion(request, DateTimeOffset.Now + timeout);
            _questions[pending.Id] = pending;
            host.Show(new LiveEvent("question") { Question = pending.View });
            if (_approvals.Count == 0) host.SetFace(Face.Question);
        }

        using var wait = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        wait.CancelAfter(timeout);
        try
        {
            await pending.Answer.Task.WaitAsync(wait.Token);
        }
        catch (OperationCanceledException)
        {
            lock (gate)
            {
                if (pending.Answer.TrySetResult(null)) pending.Label = aborted.IsCancellationRequested ? "끊김" : "시간 초과";
            }
        }

        var answers = await pending.Answer.Task;
        string label;
        lock (gate)
        {
            label = answers is null ? pending.Label ?? "답 없음" : "답함";
            _questions.Remove(pending.Id);
            host.Show(new LiveEvent("question-done")
            {
                Question = pending.View,
                Text = answers is null ? label : QuestionRequest.Summary(request.Items, answers),
                Ok = answers is not null, // 화면이 글 모양으로 가르지 않게 (지휘자 검토 C5)
                Answers = answers, // 화면이 바로 '나' 말풍선으로 그린다 (4차 D1 — 턴이 끝나면 세션 기록의 답으로 바뀜)
            });
            if (host.InTurn && !Waiting) host.SetFace(Face.Thinking); // 답을 받으면 지휘자가 이어 생각한다
        }
        host.Log?.Write(roomId, new ApprovalRequest(ClaudeArgs.AskTool, QuestionRequest.Summary(request.Items, null), null),
            answers is null ? label : "답: " + QuestionRequest.Summary(request.Items, answers));
        return (answers, label);
    }

    /// <summary>이미 끝난 카드에 답했을 때의 문구 — 처리기가 이 값이면 409로 답해 화면이 오류 창 없이 카드를 닫는다.</summary>
    public const string QuestionDone = "이미 끝난 질문입니다.";
    public const string ApprovalDone = "이미 끝난 승인 요청입니다.";

    /// <summary>"이 턴 동안 묻지 않기"를 켠다 · 끈다 (잠금 안에서 부른다). 바뀔 때만 화면에 알린다.</summary>
    public void SetTrust(bool on)
    {
        if (Trusted == on) return;
        Trusted = on;
        host.Show(new LiveEvent("trust") { Trust = on });
    }

    /// <summary>
    /// 질문 카드의 답 (화면). answers가 null이면 "답하지 않기". 오류 문구(null이면 받음).
    /// </summary>
    public string? Answer(string questionId, IReadOnlyDictionary<string, string>? answers)
    {
        lock (gate)
        {
            if (!_questions.TryGetValue(questionId, out var pending) || pending.Answer.Task.IsCompleted)
                return QuestionDone;
            if (answers is not null && pending.Request.Validate(answers) is { } error) return error;
            if (!pending.Answer.TrySetResult(answers)) return QuestionDone;
            if (answers is null) pending.Label = "답하지 않음";
        }
        return null;
    }

    /// <summary>
    /// 카드 단추. 오류 문구(null이면 받음). 잘린 명령은 허용을 받지 않는다 (사용자가 다 보지 못함).
    /// </summary>
    /// <param name="picks">모델 선택 카드에서 고른 값 (원래 에이전트 → 고른 에이전트 · 강도). 다른 카드는 null.</param>
    /// <param name="call">모델 선택 카드에서 고른 kind · second. 고를 칸이 없으면 null.</param>
    public string? Decide(string approvalId, ApprovalChoice choice, string? reason, IReadOnlyDictionary<string, ModeRowPick>? picks = null,
        RoomOpenSpec? roomPick = null, ModeCall? call = null)
    {
        lock (gate)
        {
            if (!_approvals.TryGetValue(approvalId, out var pending) || pending.Answer.Task.IsCompleted)
                return ApprovalDone;
            // 카드가 뜬 뒤 곁칸에서 권한을 내렸으면 허용을 받지 않는다 —
            // 명령 · 계획 카드는 명령 단계가 아니면. 단계는 이 잠금 안에서 읽는다
            var level = host.Level;
            if (pending.Request.Mode is { } card)
                return DecideModeCard(pending, card, level, choice, reason, picks, call);
            if (pending.Request.RoomOpen is { } roomCard)
                return DecideRoomOpenCard(pending, roomCard, level, choice, reason, roomPick);
            if (choice != ApprovalChoice.Deny && !(pending.Request.AppAction && level is not null) && (pending.Request.IsPlan ? level is not { } l || ClaudeArgs.PlanMode(l) is null
                    : level is not (PermissionLevel.Command or PermissionLevel.App)))
                return pending.Request.IsPlan
                    ? "이 방 권한을 명령 단계 아래로 내려 계획을 진행할 수 없습니다 — 거절만 됩니다."
                    : "이 방 권한을 명령 단계 아래로 내려 허용할 수 없습니다 — 거절만 됩니다.";
            if (choice != ApprovalChoice.Deny && pending.Request.DenyOnly)
                return pending.Request.Risky
                    ? "위험한 입력(dangerously · bypass)이 있어 거절만 할 수 있습니다."
                    : "명령이나 입력이 너무 길어 다 보이지 않습니다 — 거절만 할 수 있습니다.";
            if (choice == ApprovalChoice.AllowTurn && (!pending.Request.TurnAllowable || !pending.InTurn))
                return "이 요청에는 '이 턴 동안 묻지 않기'를 쓸 수 없습니다.";
            // 늘 허용은 앱 단계 폴더 밖 쓰기 카드만 — 카드가 뜬 뒤 앱 아래로 내렸으면 받지 않는다 (명령 단계에는 그 목록이 걸리지 않음)
            if (choice == ApprovalChoice.AllowFolder && (pending.Request.AlwaysFolder is null || level != PermissionLevel.App))
                return "이 요청에는 '이 폴더 늘 허용'을 쓸 수 없습니다.";
            var label = choice switch
            {
                ApprovalChoice.Allow => "허용",
                ApprovalChoice.AllowTurn => TurnAllowLabel,
                ApprovalChoice.AllowFolder => AlwaysFolderLabel,
                _ => "거절",
            };
            var message = string.IsNullOrWhiteSpace(reason) ? "사용자가 거절했습니다." : $"사용자가 거절했습니다: {reason.Trim()}";
            if (!pending.Answer.TrySetResult(new ApprovalAnswer(choice != ApprovalChoice.Deny, choice == ApprovalChoice.Deny ? message : null)
                { RememberFolder = choice == ApprovalChoice.AllowFolder }))
                return ApprovalDone;
            pending.Label = label;
            if (choice == ApprovalChoice.AllowTurn)
            {
                SetTrust(true);
                // 같은 턴에 떠 있는 다른 명령 카드도 같이 — 거절만 받는 카드 · 꼭 묻는 명령은 그대로
                foreach (var other in _approvals.Values.Where(p => p != pending && p.Request.TurnAllowable && p.InTurn))
                    if (other.Answer.TrySetResult(new ApprovalAnswer(true, null))) other.Label = TurnAllowLabel;
            }
        }
        return null;
    }

    /// <summary>모델 선택 카드의 답 (잠금 안에서 부른다). 허용 기록에는 바꾼 줄을 적는다.</summary>
    private static string? DecideModeCard(PendingApproval pending, ModeCard card, PermissionLevel? level, ApprovalChoice choice, string? reason,
        IReadOnlyDictionary<string, ModeRowPick>? picks, ModeCall? call)
    {
        if (choice is ApprovalChoice.AllowTurn or ApprovalChoice.AllowFolder) return "이 요청에는 그 단추를 쓸 수 없습니다.";
        if (choice == ApprovalChoice.Allow && level is null) return "이 방이 없어져 허가할 수 없습니다 — 거절만 됩니다.";
        if (choice == ApprovalChoice.Allow && card.Check(picks, call) is { } bad) return bad;
        var message = string.IsNullOrWhiteSpace(reason) ? "사용자가 거절했습니다." : $"사용자가 거절했습니다: {reason.Trim()}";
        if (!pending.Answer.TrySetResult(new ApprovalAnswer(choice == ApprovalChoice.Allow, choice == ApprovalChoice.Deny ? message : null) { Picks = picks, Call = call }))
            return ApprovalDone;
        pending.Label = choice == ApprovalChoice.Deny ? "거절" : ModeLabel(card, picks, call);
        return null;
    }

    /// <summary>허가 기록 문구: 바뀐 줄만 "허용 (종류 · 둘째 검토자 · 원래→새것 · 강도)", 없으면 "허용".</summary>
    public static string ModeLabel(ModeCard card, IReadOnlyDictionary<string, ModeRowPick>? picks, ModeCall? call = null)
    {
        var changes = new List<string>();
        if ((call ?? card.Call).Kind is { } kind) changes.Add($"종류 {kind}");
        if ((call ?? card.Call).Second) changes.Add("둘째 검토자");
        foreach (var row in card.Running(call))
        {
            var pick = card.Final(row, picks);
            var swapped = !string.Equals(pick.Agent, row.Agent, StringComparison.OrdinalIgnoreCase);
            if (swapped || !string.IsNullOrEmpty(pick.Effort))
                changes.Add((swapped ? $"{row.Agent}→{pick.Agent}" : row.Agent) + (string.IsNullOrEmpty(pick.Effort) ? "" : $" · {pick.Effort}"));
        }
        return changes.Count == 0 ? "허용" : $"허용 ({string.Join(", ", changes)})";
    }

    /// <summary>새 방 카드의 답 (잠금 안에서). 허용은 고른 값이 있어야 하고 새 방 화면과 같은 검사를 지나야 한다.</summary>
    private string? DecideRoomOpenCard(PendingApproval pending, RoomOpenCard card, PermissionLevel? level, ApprovalChoice choice, string? reason,
        RoomOpenSpec? pick)
    {
        if (choice is ApprovalChoice.AllowTurn or ApprovalChoice.AllowFolder) return "이 요청에는 그 단추를 쓸 수 없습니다.";
        if (choice == ApprovalChoice.Allow)
        {
            if (level is null) return "이 방이 없어져 허용할 수 없습니다 — 거절만 됩니다.";
            if (pick is null) return "카드 값을 읽지 못했습니다.";
            if (host.CheckRoomOpen(pick) is { } bad) return bad;
        }
        var message = string.IsNullOrWhiteSpace(reason) ? "사용자가 거절했습니다." : $"사용자가 거절했습니다: {reason.Trim()}";
        if (!pending.Answer.TrySetResult(new ApprovalAnswer(choice == ApprovalChoice.Allow, choice == ApprovalChoice.Deny ? message : null)
            { RoomPick = choice == ApprovalChoice.Allow ? pick : null }))
            return ApprovalDone;
        pending.Label = choice == ApprovalChoice.Deny ? "거절" : RoomOpenLabel(card, pick!);
        return null;
    }

    /// <summary>허용 기록 문구: 고친 것이 있으면 "허용 (고침: …)".</summary>
    public static string RoomOpenLabel(RoomOpenCard card, RoomOpenSpec pick)
    {
        var changes = new List<string>();
        if (pick.Workspace != card.Workspace) changes.Add("폴더 " + pick.Workspace);
        if (RoomOpen.LevelName(pick.Level) != card.Level) changes.Add("단계 " + RoomOpen.LevelName(pick.Level));
        if (pick.Model != card.Model) changes.Add("모델 " + pick.Model);
        if (pick.Title != card.Title) changes.Add("제목");
        if (pick.Prompt != card.Prompt) changes.Add("첫 말");
        if (pick.Sub != card.Sub) changes.Add(pick.Sub ? "하위 방으로" : "하위 방 아님");
        if (pick.Worktree != card.Worktree) changes.Add(pick.Worktree ? "워크트리에서" : "워크트리 없이");
        if ((pick.Effort ?? "") != card.Effort) changes.Add("강도 " + (pick.Effort ?? "기본"));
        return changes.Count == 0 ? "허용" : $"허용 (고침: {string.Join(", ", changes)})";
    }

    /// <summary>실행이 끝나거나 중지될 때: 기다리던 승인 · 질문을 모두 거절(답 없음)로 끝낸다 (잠금 안에서 부른다).</summary>
    public void End(string label, bool keepAgents = false)
    {
        foreach (var p in _approvals.Values)
            if (!(keepAgents && p.Request.FromAgent) && p.Answer.TrySetResult(new ApprovalAnswer(false, $"{label} — 승인 요청을 거절했습니다."))) p.Label = label;
        foreach (var q in _questions.Values)
            if (q.Answer.TrySetResult(null)) q.Label = label;
    }
}
