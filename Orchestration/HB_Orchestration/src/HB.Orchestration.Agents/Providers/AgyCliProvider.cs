using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace HB.Orchestration.Agents.Providers;

/// <summary>
/// agy(Antigravity CLI) 헤드리스(<c>agy -p</c>)로 한 번 묻고 답을 받는다.
/// Antigravity 약관 6절(2026-12-01 개정)은 수정하지 않은 agy를 headless로 · 다른 하네스의 도구로 부르는 것을 허용하고,
/// agy 자격 증명을 런타임 밖에서 쓰거나 agy를 raw model proxy로 쓰는 것을 막는다 — 여기서는 agy 프로세스를 그대로 띄우고 최종 답만 받는다.
/// 샌드박스: HB_Chat이 만든 설정 파일(deny 경로 · 터미널 샌드박스)을 <c>--settings</c>로, <c>--sandbox</c>를 함께 준다.
/// headless는 권한을 물을 수 없어 허용 목록 밖 도구를 자동 거부하고, 셸 명령이 거부되면 응답이 비어 온다 (1.5.21 실측).
/// 프롬프트는 인자로만 받으므로(stdin 불가, 1.5.21) 긴 글은 작업 폴더의 파일에 쓰고 그 파일을 읽으라고 한다.
/// HB_Chat은 agy를 켜고 카나리를 통과한 방의 실행에만 설정 파일 · 작업 폴더 · 카나리로 확인한 실행 파일 · 판을 환경 변수로 넘긴다 —
/// 하나라도 없으면 실행하지 않고, 실행마다 그 실행 파일의 판이 확인한 판과 같은지 본다 (agy는 스스로 올라간다).
/// </summary>
public sealed class AgyCliProvider : IChatClientProvider
{
    public const string TypeName = "agy-cli";

    /// <summary>HB_Chat이 넘기는 환경 변수: agy --settings 파일 · 작업 폴더 · 카나리로 확인한 실행 파일 · 판.</summary>
    public const string SettingsVariable = "HB_AGY_SETTINGS", WorkDirVariable = "HB_AGY_WORKDIR", ExeVariable = "HB_AGY_EXE", VersionVariable = "HB_AGY_VERSION";

    public string Type => TypeName;

    public IChatClient Create(string providerName, ProviderOptions options, AgentOptions agent) =>
        new AgyCliChatClient(new AgyCliSettings(agent.Model,
                agent.TimeoutSeconds is > 0 || options.TimeoutSeconds is > 0 ? AgentSettings.ResolveTimeout(agent, options) : AgyCliSettings.DefaultTimeout),
            FromEnvironment, ClaudeCliProcess.RunAsync);

    public Task<string?> WhyNotNowAsync(CancellationToken ct) => AgyCliChatClient.WhyNotNowAsync(FromEnvironment(), ClaudeCliProcess.RunAsync, ct);

    private static AgySandbox FromEnvironment() =>
        new(Environment.GetEnvironmentVariable(SettingsVariable), Environment.GetEnvironmentVariable(WorkDirVariable),
            Environment.GetEnvironmentVariable(ExeVariable), Environment.GetEnvironmentVariable(VersionVariable));
}

/// <param name="Timeout">프로세스 전체 시간 상한 (기본 15분 — MCP 도구 호출 900초 안).</param>
public sealed record AgyCliSettings(string Model, TimeSpan Timeout)
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(15);

    /// <summary>agy에 인자로 주는 한 줄. 요청 본문은 같은 폴더의 파일에 있다.</summary>
    public static string ReadLine(string fileName) => $"{fileName}를 읽고 그대로 해줘";
}

/// <summary>HB_Chat이 넘긴 샌드박스 값 (환경 변수 그대로 — 검사는 공급자가).</summary>
public sealed record AgySandbox(string? Settings, string? WorkDir, string? Executable, string? Version);

public sealed partial class AgyCliChatClient(AgyCliSettings settings, Func<AgySandbox> sandbox, ClaudeCliRunner run) : IChatClient
{
    /// <summary>판 읽기 상한.</summary>
    private static readonly TimeSpan VersionTimeout = TimeSpan.FromSeconds(15);

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = messages.ToList();
        if (list.Any(m => m.Role == ChatRole.Assistant))
            throw new ClaudeCliException("[agy-cli] 앞 응답을 assistant 메시지로 받지 않습니다.", ErrorKind.Client, retryable: false);
        if (list.SelectMany(m => m.Contents).Any(c => c is DataContent))
            throw new ClaudeCliException("[agy-cli] 그림은 보내지 않습니다 (에이전트 Vision=false).", ErrorKind.Client, retryable: false);
        var box = sandbox();
        // 모드 시작 전에도 같은 검사를 하지만 실행마다 다시 본다 — 앞 단계가 도는 사이 agy가 스스로 올라갈 수 있다
        if (await WhyNotNowAsync(box, run, cancellationToken) is { } why)
            throw new ClaudeCliException(why, ErrorKind.Client, retryable: false);

        RemoveStale(box.WorkDir!, settings.Timeout);
        // 요청마다 다른 파일 이름: 여러 방 · 병렬 단계가 같은 작업 폴더를 써도 섞이지 않게 (폴더는 하나로 둔다 — agy가 폴더마다 trustedWorkspaces를 쌓는다).
        var fileName = $"request-{Guid.NewGuid():N}.md";
        var requestPath = Path.Combine(box.WorkDir!, fileName);
        try
        {
            await File.WriteAllTextAsync(requestPath, Prompt(options, list) + Footer, new UTF8Encoding(false), cancellationToken);
            var args = new List<string>
            {
                "-p", AgyCliSettings.ReadLine(fileName),
                "--output-format", "json",
                "--disable-slash-commands",
                "--sandbox",
                "--settings", box.Settings!,
                "--print-timeout", $"{(int)settings.Timeout.TotalSeconds}s",
                // 모델은 늘 고정 — agy 기본 모델(사용자가 /model로 바꾼 값, Claude일 수도 있음)을 따르지 않게. 모르는 이름이면 agy가 실패한다 (1.5.21 실측)
                "--model", settings.Model,
            };

            ClaudeCliProcessResult result;
            try
            {
                // 프로세스 상한은 agy 자체 제한보다 조금 길게 — agy가 먼저 끝내며 남기는 출력을 받는다.
                result = await run(new ClaudeCliInvocation(box.Executable!, args, box.WorkDir!, ChildEnvironment(), ""),
                    settings.Timeout + TimeSpan.FromSeconds(30), cancellationToken);
            }
            catch (TimeoutException)
            {
                throw new ClaudeCliException($"[agy-cli] {settings.Timeout.TotalMinutes:0}분 안에 agy가 끝나지 않았습니다.", ErrorKind.Timeout, retryable: false);
            }
            catch (ClaudeCliException ex) when (ex.Kind is null) // 공용 실행기의 "띄우지 못함" — claude 문구가 아니라 agy 문구로
            {
                throw new ClaudeCliException($"[agy-cli] '{box.Executable}'를 띄우지 못했습니다.", ErrorKind.Client, retryable: false);
            }
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, Parse(result))) { ModelId = settings.Model };
        }
        finally
        {
            try { File.Delete(requestPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>agy를 부를 수 없는 이유. 부를 수 있으면 null (이때 <paramref name="box"/>의 값은 모두 차 있다).</summary>
    internal static async Task<string?> WhyNotNowAsync(AgySandbox box, ClaudeCliRunner run, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(box.Settings) || string.IsNullOrWhiteSpace(box.WorkDir) || string.IsNullOrWhiteSpace(box.Executable) || string.IsNullOrWhiteSpace(box.Version))
            return "[agy-cli] HB_Chat 방에서 agy를 켜고 카나리를 통과했을 때만 씁니다 (설정 → 연결 → agy) — 다른 에이전트를 고르세요.";
        if (!File.Exists(box.Settings) || !Directory.Exists(box.WorkDir) || !Path.IsPathFullyQualified(box.Executable) || !File.Exists(box.Executable))
            return "[agy-cli] agy 설정 파일 · 작업 폴더 · 실행 파일이 없습니다 — HB_Chat 설정 → 연결 → agy에서 확인하세요.";

        // 턴 시작 뒤 agy가 스스로 올라갔으면 카나리를 안 거친 판이다
        var now = await VersionAsync(box.Executable, run, ct);
        return now == box.Version ? null
            : $"[agy-cli] agy 판 {now ?? "(읽지 못함)"}이 카나리를 통과한 판 {box.Version}과 다릅니다 — HB_Chat 설정 → 연결 → agy에서 카나리를 다시 돌리세요.";
    }

    /// <summary>agy --version → 판 (HB_Chat CliVersions.Clean과 같은 모양). 읽지 못하면 null.</summary>
    private static async Task<string?> VersionAsync(string exe, ClaudeCliRunner run, CancellationToken ct)
    {
        try
        {
            var result = await run(new ClaudeCliInvocation(exe, ["--version"], Path.GetDirectoryName(exe)!, ChildEnvironment(), ""), VersionTimeout, ct);
            return VersionShape().Match(result.Stdout) is { Success: true } m ? m.Value : null;
        }
        catch (TimeoutException) { return null; }
        catch (ClaudeCliException) { return null; } // 띄우지 못함
    }

    [GeneratedRegex(@"\d+\.\d+\.\d+(?:[-.][0-9A-Za-z.]+)?")]
    private static partial Regex VersionShape();

    /// <summary>
    /// 앞 실행이 남긴 요청 파일을 지운다 — 턴을 멈추면 서버째 끝나 finally가 돌지 않는다 (첨부 코드가 다음 agy에 보이지 않게).
    /// 지금 도는 다른 요청을 지우지 않게 제한 시간보다 오래된 것만.
    /// </summary>
    internal static void RemoveStale(string workDir, TimeSpan timeout, DateTime? nowUtc = null)
    {
        var cutoff = (nowUtc ?? DateTime.UtcNow) - timeout - TimeSpan.FromMinutes(5);
        foreach (var file in Directory.EnumerateFiles(workDir, "request-*.md"))
            try
            {
                if (File.GetLastWriteTimeUtc(file) < cutoff) File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>이 이름 끝을 가진 변수를 지운다 — 다른 제공사 키 · 토큰을 자식에게 넘기지 않는다.</summary>
    internal static readonly IReadOnlyList<string> RemovedSuffixes = ["_API_KEY", "_ADMIN_KEY", "_TOKEN", "_SECRET"];

    /// <summary>
    /// 자식 환경에서 지우는 변수: 다른 제공사 키 · 토큰 · Google 서비스 계정 —
    /// agy가 키를 보고 구독 대신 API 인증으로 넘어가거나, 도구 · 셸이 키를 읽어 문맥으로 보내지 않게. agy 로그인은 자기 파일에 있다.
    /// </summary>
    internal static Dictionary<string, string?> ChildEnvironment(IEnumerable<string>? currentNames = null)
    {
        var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["GOOGLE_APPLICATION_CREDENTIALS"] = null };
        foreach (var name in currentNames ?? Environment.GetEnvironmentVariables().Keys.Cast<string>())
            if (RemovedSuffixes.Any(s => name.EndsWith(s, StringComparison.OrdinalIgnoreCase)) || name.StartsWith("HB_AGY_", StringComparison.OrdinalIgnoreCase))
                env[name] = null;
        return env;
    }

    /// <summary>agy에 넘길 글: 시스템 지시 + 사용자 글 (첨부 코드 · input).</summary>
    internal static string Prompt(ChatOptions? options, IReadOnlyList<ChatMessage> list)
    {
        var system = string.Join("\n\n", new[] { options?.Instructions }
            .Concat(list.Where(m => m.Role == ChatRole.System).Select(m => m.Text))
            .Where(t => !string.IsNullOrWhiteSpace(t)));
        var user = string.Join("\n\n", list.Where(m => m.Role == ChatRole.User).Select(m => m.Text).Where(t => !string.IsNullOrWhiteSpace(t)));
        return new StringBuilder().Append("# 지시\n\n").Append(system).Append("\n\n# 요청\n\n").Append(user).ToString();
    }

    /// <summary>셸이 거부되면 답 전체가 비므로 셸을 쓰지 말라고 하고, 답은 파일이 아니라 마지막 응답으로 달라고 한다.</summary>
    internal const string Footer = "\n\n---\n셸 · 터미널 명령은 쓰지 않는다 (이 실행에서는 막혀 있고, 쓰면 답 전체가 사라진다). 파일을 만들지 말고, 위 지시가 정한 형식 그대로 마지막 응답에 답한다.\n";

    /// <summary>agy --output-format json 결과에서 최종 답만. 실패 · 빈 답은 이유를 붙여 실패로.</summary>
    internal static string Parse(ClaudeCliProcessResult result)
    {
        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(LastJsonLine(result.Stdout));
            root = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new ClaudeCliException($"[agy-cli] agy 출력을 읽지 못했습니다 (종료 코드 {result.ExitCode}): {Head(result.Stderr + " " + result.Stdout)}",
                ErrorKind.Client, retryable: false);
        }
        var status = Str(root, "status");
        var response = Str(root, "response") ?? "";
        if (!string.Equals(status, "SUCCESS", StringComparison.OrdinalIgnoreCase))
            throw new ClaudeCliException($"[agy-cli] agy가 실패했습니다 ({status ?? "상태 없음"}): {Head(result.Stderr)}", ErrorKind.Client, retryable: false);
        if (string.IsNullOrWhiteSpace(response))
        {
            var denied = root.TryGetProperty("denied_actions", out var d) && d.ValueKind == JsonValueKind.Array
                ? string.Join(", ", d.EnumerateArray().Select(a => Str(a, "display_name") ?? Str(a, "action")).Where(s => s is not null))
                : "";
            throw new ClaudeCliException("[agy-cli] agy 답이 비었습니다" + (denied.Length > 0 ? $" — 거부된 도구: {denied}" : "") + ".", ErrorKind.Client, retryable: false);
        }
        return response;
    }

    /// <summary>json 결과는 마지막 줄 — 앞에 경고 글이 섞여도 결과 줄만 읽는다.</summary>
    private static string LastJsonLine(string stdout) =>
        stdout.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith('{')) ?? stdout;

    private static string Head(string text) => text.Trim() is var t && t.Length <= 300 ? t : t[..300] + "…";

    private static string? Str(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await GetResponseAsync(messages, options, cancellationToken);
        foreach (var update in response.ToChatResponseUpdates()) yield return update;
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose() { }
}
