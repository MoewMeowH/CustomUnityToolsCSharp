using System.Runtime.CompilerServices;
using System.Text;
using HB.Orchestration.Agents.Work;
using Microsoft.Extensions.AI;

namespace HB.Orchestration.Agents.Providers;

/// <summary>
/// OpenAI Codex CLI(<c>codex exec --json -s read-only</c>)를 읽기 전용 리뷰 에이전트로 띄운다.
/// 과금은 API 키가 아니라 ChatGPT 구독 로그인(CODEX_HOME의 auth.json)이다 — 키 변수는 자식 환경에서 지운다.
/// 에이전트는 작업 폴더(<see cref="ReviewWorkFolder"/>, 저장소 추적 파일 사본)에서 셸 명령(rg)으로 직접 찾아 읽는다.
/// 읽기 전용 샌드박스는 쓰기만 막는다 — 디스크 전체를 읽을 수는 있다 (HB_Chat 실측). 그래서 웹 검색 · 앱 · 플러그인 · 브라우저를 끄고, 사용자 설정을 읽지 않는다.
/// 실패 종류 · 쓴 토큰 · 기록 원문은 CLI 제공사 공용 형(<see cref="CliException"/> · <see cref="CliRawResponse"/>)으로 넘겨
/// AgentRunner · RetryClassifier · UsageExtractor 경로를 그대로 쓴다.
/// </summary>
public sealed class CodexCliProvider : IChatClientProvider
{
    public const string TypeName = "codex-cli";

    public string Type => TypeName;

    public IChatClient Create(string providerName, ProviderOptions options, AgentOptions agent)
    {
        // 키로 돌리면 구독을 쓰려는 목적과 어긋나고, 자식 환경의 키 변수는 어차피 지운다.
        if (!string.IsNullOrWhiteSpace(options.ApiKeyEnv))
            throw new ProviderConfigurationException($"제공사 '{providerName}': codex-cli는 ChatGPT 로그인으로만 돈다 — ApiKeyEnv를 비우세요 (로그인은 'codex login').");

        var settings = new CodexCliSettings(
            Executable: ResolveExecutable(providerName, options.ExecutablePath),
            Model: agent.Model,
            Timeout: AgentSettings.ResolveTimeout(agent, options),
            EvidenceTools: options.CodexEvidenceTools, EvidenceOriginalRoot: options.CodexEvidenceOriginalRoot, Work: agent.Work);
        return new CodexCliChatClient(settings, CodexCliProcess.RunAsync, CodexCliProcess.VersionAsync, CodexCliProcess.RunWorkAsync);
    }

    /// <summary>
    /// 실행 파일을 절대 경로로 정한다: 설정(절대 경로) → npm 전역 설치의 네이티브 codex.exe → PATH의 절대 경로 폴더.
    /// npm이 PATH에 두는 codex.cmd는 cmd를 거쳐야 해 UseShellExecute=false로 직접 실행할 수 없다 (HB_Chat ChatOptions.ResolveCodex와 같은 규칙).
    /// 상대 PATH 항목은 건너뛴다 — 서버의 현재 폴더(프로젝트 루트)의 codex.exe가 실행되지 않게.
    /// </summary>
    public static string ResolveExecutable(string providerName, string? configured, string? pathVariable = null, string? appData = null)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (!Path.IsPathFullyQualified(configured) || !File.Exists(configured))
                throw new ProviderConfigurationException($"제공사 '{providerName}': ExecutablePath '{configured}'는 있는 파일의 절대 경로여야 합니다.");
            return configured;
        }

        if (OperatingSystem.IsWindows())
        {
            var npmRoot = Path.Combine(appData ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm", "node_modules", "@openai", "codex", "node_modules", "@openai");
            foreach (var (package, triple) in new[] { ("codex-win32-x64", "x86_64-pc-windows-msvc"), ("codex-win32-arm64", "aarch64-pc-windows-msvc") })
            {
                var npm = Path.Combine(npmRoot, package, "vendor", triple, "bin", "codex.exe");
                if (File.Exists(npm)) return npm;
            }
        }

        var name = OperatingSystem.IsWindows() ? "codex.exe" : "codex";
        foreach (var dir in (pathVariable ?? Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var d = dir.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(d)) continue;
            var candidate = Path.Combine(d, name);
            if (File.Exists(candidate)) return candidate;
        }
        throw new ProviderConfigurationException($"제공사 '{providerName}': Codex CLI 실행 파일을 찾지 못했습니다. 'npm i -g @openai/codex'로 설치하거나 ExecutablePath에 codex.exe 절대 경로를 넣으세요.");
    }
}

/// <param name="Timeout">프로세스 전체 시간 상한 (에이전트 → 제공사 TimeoutSeconds).</param>
/// <param name="Work">작업 에이전트 (AgentOptions.Work) — 실제 작업 폴더에 workspace-write 샌드박스로 쓴다. WorkSpecKey 없이는 돌지 않는다.</param>
public sealed record CodexCliSettings(string Executable, string Model, TimeSpan Timeout, bool EvidenceTools = false, bool EvidenceOriginalRoot = false, bool Work = false);

/// <summary>작업 실행 (테스트에서 바꿔 끼운다): stdout을 모으지 않고 줄마다 수집기로 넘기고, 끝나면 Job 종료를 확인해 수집기에 적는다. 결과의 Stdout은 비어 있다.</summary>
public delegate Task<CliProcessResult> CodexWorkRunner(CliInvocation invocation, CodexEventCollector events, TimeSpan timeout, CancellationToken ct);

public sealed class CodexCliChatClient(CodexCliSettings settings, CliRunner run, Func<string, Task<string?>>? version = null, CodexWorkRunner? workRun = null,
    Func<string?, IReadOnlyList<string>>? skills = null) : IChatClient
{
    /// <summary>스킬을 끄는 규칙 (인자는 작업 폴더, 리뷰면 null). 실행마다 다시 찾는다 — 서버를 켠 뒤 깐 스킬도 끄게. 테스트에서 바꿔 끼운다.</summary>
    private readonly Func<string?, IReadOnlyList<string>> _skills = skills ?? CodexSkills.Installed;

    /// <summary>ChatOptions.AdditionalProperties 키: 구조화 출력 스키마 JSON (AgentRunner가 Schema 모드일 때 넣는다 → --output-schema).</summary>
    public const string OutputSchemaKey = "hb.outputSchema";

    /// <summary>ChatOptions.AdditionalProperties 키: 작업 폴더 (ModeRunner → AgentRunner가 넣는다).</summary>
    public const string WorkFolderKey = "hb.workFolder";
    public const string EvidenceSourceKey = "hb.evidenceSource";

    /// <summary>ChatOptions.AdditionalProperties 키: 작업 실행 묶음 (<see cref="WorkExecSpec"/>). 작업 에이전트에만, 작업 에이전트에는 늘.</summary>
    public const string WorkSpecKey = "hb.workSpec";

    /// <summary>ChatOptions.AdditionalProperties 키: true면 작업 폴더가 빈 폴더다 (원본 자료 정책을 쓰지 않고, 도구를 부르지 말라고 안내한다).</summary>
    public const string EmptyWorkFolderKey = "hb.emptyWorkFolder";

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = messages.ToList();
        if (list.Any(m => m.Role == ChatRole.Assistant))
            throw new CliException("[codex-cli] 앞 응답을 assistant 메시지로 받지 않습니다 — 앞 응답은 user 글에 합쳐 보냅니다 (ModeRunner followUp · 토론).", ErrorKind.Client, retryable: false);
        string? folder = null;
        if (options?.AdditionalProperties?.TryGetValue(WorkFolderKey, out var f) == true)
        {
            if (f is not string s || !Directory.Exists(s))
                throw new CliException("[codex-cli] 작업 폴더가 없습니다.", ErrorKind.Client, retryable: false);
            folder = s;
        }
        if (options?.Reasoning?.Effort == ReasoningEffort.None)
            throw new CliException("[codex-cli] 추론 강도 none은 쓸 수 없습니다 (low · medium · high · xhigh · max).", ErrorKind.Client, retryable: false);

        var system = string.Join("\n\n", new[] { options?.Instructions }
            .Concat(list.Where(m => m.Role == ChatRole.System).Select(m => m.Text))
            .Where(t => !string.IsNullOrWhiteSpace(t)));
        var (user, images) = UserContent(list.Where(m => m.Role == ChatRole.User));

        // 작업 에이전트는 작업 묶음이 있을 때만, 작업 묶음은 작업 에이전트에만 — 작업 에이전트가 사본 경로로, 일반 에이전트가 실제 폴더 경로로 돌지 않게.
        var spec = options?.AdditionalProperties?.TryGetValue(WorkSpecKey, out var w) == true ? w as WorkExecSpec : null;
        if (settings.Work != spec is not null)
            throw new CliException(settings.Work
                ? "[codex-cli] 작업 에이전트(Work)는 work_main 작업 실행으로만 돕니다."
                : "[codex-cli] 작업 실행은 작업 에이전트(Work=true)로만 돕니다.", ErrorKind.Client, retryable: false);
        if (spec is not null) return await WorkResponseAsync(spec, system, user, images, options?.Reasoning?.Effort, cancellationToken);

        if (CodexArguments.CommandLineLength(CodexArguments.TomlString(system)) > CodexArguments.MaxInstructionsChars)
            throw new CliException($"[codex-cli] 시스템 프롬프트가 {CodexArguments.MaxInstructionsChars:N0}자(명령줄로 넘기는 상한)를 넘습니다 — 리뷰 지침 · 모델별 덧붙임을 줄이세요.",
                ErrorKind.Client, retryable: false);
        // 빈 폴더 = ModeRunner가 만든 빈 작업 폴더 또는 작업 폴더 없이 부른 호출(골든 고정 프롬프트 — 코드가 프롬프트에 들어 있음).
        // 빈 폴더 실행은 자료 도구를 붙여 셸을 끈 실행만 — 셸이 켜진 채 임시 폴더에서 돌면 디스크 어디든 읽을 수 있다 (ModeRunner도 실행 전에 막는다).
        var emptyFolder = folder is null || options?.AdditionalProperties?.TryGetValue(EmptyWorkFolderKey, out var e) == true && e is true;
        if (emptyFolder && !settings.EvidenceTools)
            throw new CliException("[codex-cli] 빈 작업 폴더 실행은 제공사 CodexEvidenceTools=true가 필요합니다 (셸을 끈 실행만 허용).", ErrorKind.Client, retryable: false);

        var temp = Directory.CreateTempSubdirectory("hb-codex-cli-").FullName;
        try
        {
            // 작업 폴더가 없으면 호출마다의 임시 빈 폴더에서 돌린다 (자료 도구는 그 폴더를 읽는다).
            var workspace = folder ?? Directory.CreateDirectory(Path.Combine(temp, "empty")).FullName;
            string? evidenceHost = null;
            ReviewEvidenceSource? evidenceSource = null;
            if (settings.EvidenceTools)
            {
                if (!emptyFolder && settings.EvidenceOriginalRoot && options?.AdditionalProperties?.TryGetValue(EvidenceSourceKey, out var source) == true)
                    evidenceSource = source as ReviewEvidenceSource ?? throw new CliException("[codex-cli] 원본 자료 정책 형식이 잘못됐습니다.", ErrorKind.Client, retryable: false);
                evidenceHost = CodexEvidence.FindHost();
                user = (emptyFolder ? CodexEvidence.EmptyFolderGuidance : CodexEvidence.Guidance(original: evidenceSource is not null)) + user;
            }
            else if (folder is not null)
            {
                user = "## 셸 읽기 안내\n작업 사본 밖은 읽지 않는다. 파이프 없이 `rg -n '^' 경로` 또는 `rg -n -A 40 '찾을말' 경로`로 읽는다. Get-Content와 파이프는 한글이 깨질 수 있어 쓰지 않는다. " +
                    "읽기 명령마다 exec 코드 첫 줄에 `// @exec: {\"max_output_tokens\": 60000}`을 쓰고 tools.exec_command에도 max_output_tokens: 60000을 준다.\n\n" + user;
            }
            string? schemaFile = null;
            if (options?.AdditionalProperties?.TryGetValue(OutputSchemaKey, out var sc) == true && sc is string schema)
            {
                schemaFile = Path.Combine(temp, "schema.json");
                await File.WriteAllTextAsync(schemaFile, schema, new UTF8Encoding(false), cancellationToken);
            }
            // 그림은 호출마다의 임시 폴더에 (작업 폴더 밖 — 동시 단계가 같은 작업 폴더를 써도 부딪치지 않고 자료 도구 목록에 섞이지 않는다).
            // -i는 작업 폴더 밖 파일도 읽는다 (codex-cli 0.170.0 실측).
            var imageFiles = new List<string>(images.Count);
            for (var i = 0; i < images.Count; i++)
            {
                var path = Path.Combine(temp, $"image_{i + 1:D2}{ImageExtension(images[i].MediaType)}");
                await File.WriteAllBytesAsync(path, images[i].Data, cancellationToken);
                imageFiles.Add(path);
            }

            var args = CodexArguments.Review(settings, options?.Reasoning?.Effort, system, workspace, schemaFile, evidenceHost, evidenceSource, imageFiles, _skills(null));
            CheckCommandLine(args, "리뷰 지침 · 설치한 스킬");
            var invocation = new CliInvocation(settings.Executable, args, workspace, CodexArguments.ChildEnvironment(), user);
            var result = await run(invocation, settings.Timeout, cancellationToken);
            var codexVersion = version is null ? null : await version(settings.Executable);
            return CodexResult.Parse(result, settings.Model, codexVersion, shellDisabled: evidenceHost is not null);
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch (Exception) { /* 임시 파일 정리 실패는 무시 */ }
        }
    }

    /// <summary>
    /// 작업 실행: 실제 작업 폴더(spec.Workdir)에서 workspace-write 샌드박스 셸 + 붙인 MCP 서버로 돈다. 사본 · 빈 폴더 · 자료 도구 · 셸 읽기 안내 없음.
    /// stdout은 줄마다 spec.Events로 가고(전체를 모으지 않는다), 결과 해석도 그 수집기로 한다 — 예외로 끝나도 부분 기록이 수집기에 남는다.
    /// </summary>
    private async Task<ChatResponse> WorkResponseAsync(WorkExecSpec spec, string system, string user, List<DataContent> images, ReasoningEffort? effort, CancellationToken ct)
    {
        if (workRun is null) throw new CliException("[codex-cli] 작업 실행기가 없습니다.", ErrorKind.Client, retryable: false);
        if (!Directory.Exists(spec.Workdir)) throw new CliException("[codex-cli] 작업 폴더가 없습니다.", ErrorKind.Client, retryable: false);
        var temp = Directory.CreateTempSubdirectory("hb-codex-work-").FullName;
        try
        {
            var imageFiles = new List<string>(images.Count);
            for (var i = 0; i < images.Count; i++)
            {
                var path = Path.Combine(temp, $"image_{i + 1:D2}{ImageExtension(images[i].MediaType)}");
                await File.WriteAllBytesAsync(path, images[i].Data, ct);
                imageFiles.Add(path);
            }
            var args = CodexArguments.Work(settings, effort, system, spec, imageFiles, _skills(spec.Workdir));
            CheckCommandLine(args, "붙일 서버 · 시스템 프롬프트 · 설치한 스킬");
            var invocation = new CliInvocation(settings.Executable, args, spec.Workdir, CodexArguments.WorkEnvironment(spec), user);
            var result = await workRun(invocation, spec.Events, settings.Timeout, ct);
            var codexVersion = version is null ? null : await version(settings.Executable);
            return CodexResult.ParseWork(spec.Events.Snapshot(), result, settings.Model, codexVersion);
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch (Exception) { /* 임시 파일 정리 실패는 무시 */ }
        }
    }

    private void CheckCommandLine(List<string> args, string reduce)
    {
        var length = CodexArguments.TotalCommandLineLength(settings.Executable, args);
        if (length > CodexArguments.MaxCommandLineChars)
            throw new CliException($"[codex-cli] 명령줄이 {length:N0}자로 상한 {CodexArguments.MaxCommandLineChars:N0}자를 넘습니다 — {reduce}을 줄이세요.",
                ErrorKind.Client, retryable: false);
    }

    /// <summary>
    /// user 메시지의 글과 그림. 글 조각은 경계가 붙지 않게 줄을 바꿔 잇는다 (AgentRunner.WithImages의 "[이미지 N] 경로" 이름표 뒤에 다음 글이 바로 붙지 않게).
    /// 글 · 그림 밖의 내용은 조용히 버리지 않고 거절한다.
    /// </summary>
    internal static (string Text, List<DataContent> Images) UserContent(IEnumerable<ChatMessage> userMessages)
    {
        var images = new List<DataContent>();
        var messages = new List<string>();
        foreach (var m in userMessages)
        {
            // 글 하나뿐인 메시지(그림 없는 보통 호출)는 다시 이어 붙이지 않는다.
            if (m.Contents is [TextContent only])
            {
                messages.Add(only.Text);
                continue;
            }
            var sb = new StringBuilder();
            foreach (var content in m.Contents)
            {
                switch (content)
                {
                    case TextContent t:
                        if (sb.Length > 0 && sb[^1] != '\n') sb.Append('\n');
                        sb.Append(t.Text);
                        break;
                    case DataContent d when d.MediaType is "image/png" or "image/jpeg":
                        images.Add(d);
                        break;
                    default:
                        throw new CliException($"[codex-cli] 보낼 수 없는 내용입니다 ({content.GetType().Name}{(content is DataContent dc ? $" {dc.MediaType}" : "")}) — 글과 png · jpeg 그림만 받습니다.",
                            ErrorKind.Client, retryable: false);
                }
            }
            messages.Add(sb.ToString());
        }
        return (string.Join("\n\n", messages), images);
    }

    private static string ImageExtension(string mediaType) => mediaType == "image/png" ? ".png" : ".jpg";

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
