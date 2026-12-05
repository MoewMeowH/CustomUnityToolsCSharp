using System.ComponentModel;
using System.Text.Json.Nodes;
using HB.Orchestration.Shared;

namespace HB.Orchestration.Agents.Work;

/// <summary>run_mode의 work 인자 (work_main 전용). 생략하면 빈 서버 목록 · 방 루트 (확정 P4 이후 3). MCP 스키마에 그대로 나간다.</summary>
public sealed record WorkRequest(
    [property: Description("붙일 MCP 서버 이름 (방에서 켠 서버 중, unity · hb-orchestration · hb-chat 제외). 비우면 서버 없이 셸 · 파일 편집만")] IReadOnlyList<string>? McpServers = null,
    [property: Description("작업 폴더 — 방 작업 폴더 기준 상대 경로. 비우면 방 루트")] string? Workdir = null);

/// <summary>CodexCliChatClient에 넘기는 작업 실행 묶음 (ChatOptions.AdditionalProperties[CodexCliChatClient.WorkSpecKey]).</summary>
public sealed record WorkExecSpec(string Workdir, IReadOnlyList<WorkServer> Servers, CodexEventCollector Events);

/// <summary>실행 폴더의 meta.json. 되돌리기 · 만료 정리 · 대시보드가 읽는다.</summary>
public sealed record WorkMeta(string RunId, string RoomId, string RoomRoot, string Workdir, string LockTarget,
    bool IsGit, string? GitTop, string? Scope, string? BeforeCommit, string? AfterCommit,
    bool AfterIncomplete, bool DiffIncomplete, bool GitTampered, string? TamperDetail,
    IReadOnlyList<string> McpServers,
    IReadOnlyDictionary<string, string>? AfterRawSha256,
    IReadOnlyDictionary<string, DateTimeOffset>? AddedCreatedUtc,
    long UntrackedBytesAdded,
    DateTimeOffset CreatedAtUtc, string State)
{
    public const string Running = "running", Completed = "completed", Failed = "failed", Cancelled = "cancelled", Timeout = "timeout",
        Reverted = "reverted", PartiallyReverted = "partially-reverted";

    /// <summary>work_revert를 받는 상태 (running · reverted는 거절).</summary>
    public static readonly IReadOnlySet<string> RevertableStates = new HashSet<string>(StringComparer.Ordinal) { Completed, Failed, Cancelled, Timeout, PartiallyReverted };

    /// <summary>AfterIncomplete 사유 (결과 글 · 기록용). 없으면 null.</summary>
    public string? IncompleteReason { get; init; }

    /// <summary>before 때 git 설정 · 훅 지문 (<see cref="WorkSnapshot.ConfigFingerprintAsync"/>). 되돌리기 전에 다시 비교한다.</summary>
    public string? GitConfigSha256 { get; init; }
}

/// <summary>Codex 실행의 호출 기록 요약 (<see cref="CodexEventCollector.Snapshot"/>).</summary>
public sealed record WorkCalls
{
    public string? ThreadId { get; init; }
    public string? Answer { get; init; }
    public bool AnswerTruncated { get; init; }
    public JsonObject? Usage { get; init; }
    public string? TurnFailed { get; init; }
    public string? LastError { get; init; }
    public string? ItemWarning { get; init; }
    public bool WorkStarted { get; init; }
    public int CommandCount { get; init; }
    public int CommandFailures { get; init; }
    public int StartedCommands { get; init; }
    public IReadOnlyList<WorkCommand> Commands { get; init; } = [];
    public int McpCallCount { get; init; }
    public IReadOnlyList<WorkMcpCall> McpCalls { get; init; } = [];
    public int FileChangeCount { get; init; }
    public IReadOnlyList<WorkFileChange> FileChanges { get; init; } = [];
    public int OversizedLines { get; init; }
    public int UnparsedLines { get; init; }
    public bool? ProcessTreeEnded { get; init; }

    /// <summary>기록 상한으로 잘린 것이 있는지.</summary>
    public bool Truncated => Commands.Count < CommandCount || McpCalls.Count < McpCallCount || FileChanges.Count < FileChangeCount || AnswerTruncated || OversizedLines > 0;
}

public sealed record WorkCommand(string Command, int? ExitCode, string? Status);

public sealed record WorkMcpCall(string Server, string Tool, string Status);

public sealed record WorkFileChange(string Path, string Kind);
