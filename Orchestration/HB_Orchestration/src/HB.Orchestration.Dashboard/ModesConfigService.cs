using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using HB.Orchestration.Agents;
using HB.Orchestration.Agents.Providers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace HB.Orchestration.Dashboard;

public sealed record AgentInfo(string Name, string Provider, string Model, int? MaxOutputTokens, bool Enabled, int? TimeoutSeconds = null, bool Vision = true,
    string? ReasoningEffort = null);

/// <summary>디스크에서 읽은 MCP 설정(modes.json + appsettings.json) 한 시점의 상태.</summary>
public sealed class ModesSnapshot
{
    public required string ModesPath { get; init; }

    /// <summary>편집 대상을 정한 근거 (Dashboard:ModesPath · MCP appsettings · HB_MODES_PATH · 서버 폴더).</summary>
    public string ModesPathSource { get; init; } = "";

    /// <summary>읽은 modes.json 바이트의 SHA-256 (호출 기록의 provenance.modes.sha256과 비교).</summary>
    public string? ModesSha256 { get; init; }

    public required DateTime LastWriteLocal { get; init; }

    /// <summary>modes.json 동시 수정 감지용. 읽은 뒤 파일이 바뀌었으면 저장을 거부한다.</summary>
    public required string Stamp { get; init; }

    public required JsonObject Root { get; init; }
    public required ModesFile Typed { get; init; }
    public required bool HasComments { get; init; }

    // ── MCP appsettings.json ──
    public required string? McpSettingsPath { get; init; }
    public required string SettingsStamp { get; init; }
    public required JsonObject? SettingsRoot { get; init; }
    public required bool SettingsHasComments { get; init; }
    public required List<AgentInfo> Agents { get; init; }
    public required List<string> ProviderNames { get; init; }

    /// <summary>제공사별 TimeoutSeconds. 에이전트 칸이 비었을 때 실제로 적용되는 값을 안내하는 데 쓴다.</summary>
    public Dictionary<string, int?> ProviderTimeouts { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>제공사별 Type (codex-cli · agy-cli). 추론 강도 max를 받는지 볼 때 쓴다.</summary>
    public Dictionary<string, string> ProviderTypes { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Orchestration:Images (run_mode images 상한). 표시 전용.</summary>
    public ImageOptions Images { get; init; } = new();

    /// <summary>서버가 모델별 덧붙임을 읽는 폴더 (설정 PromptsPath → modes.json 옆). 설정 폴더가 없으면 까닭(Error)만 — 그때 서버는 실행을 거절한다.</summary>
    public (string? Root, string? Error) AppendFolder { get; init; }

    /// <summary>modes.json이 참조하지만 appsettings에 없는 에이전트 이름.</summary>
    public IEnumerable<string> MissingAgents =>
        Typed.Modes.Values.SelectMany(m => m.Steps).Select(s => s.Agent)
            .Where(a => !Agents.Any(x => string.Equals(x.Name, a, StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase);
}

/// <summary>에이전트 표의 한 줄. OriginalName이 비어 있으면 새 에이전트.</summary>
public sealed record AgentEdit(string? OriginalName, string Name, string Provider, string Model, string MaxOutputTokens, bool Enabled, bool Delete, string TimeoutSeconds = "",
    string ReasoningEffort = "");

public sealed record SaveResult(List<string> Errors, List<string> Warnings)
{
    public bool Ok => Errors.Count == 0;

    /// <summary>저장 결과 안내 (예: 이름 변경을 모드에 반영한 개수).</summary>
    public List<string> Notes { get; init; } = [];

    public static SaveResult Fail(string error) => new([error], []);
}

public sealed class ModesConfigException(string message) : Exception(message);

/// <summary>
/// 대시보드 설정 화면용: MCP 서버의 modes.json · appsettings.json을 읽고, 검증하고, 안전하게 저장한다.
/// 알지 못하는 필드(Roles 프롬프트, Sees, Providers 등)를 잃지 않도록 JsonNode를 직접 고친다.
/// MCP 서버는 두 파일이 바뀌면 다음 호출 때 스스로 다시 읽으므로 재시작이 필요 없다.
/// </summary>
/// <param name="getEnvironment">환경 변수 읽기 (테스트에서 바꾼다). null이면 이 프로세스의 환경 변수.</param>
public sealed partial class ModesConfigService(IOptions<DashboardOptions> options, Func<string, string?>? getEnvironment = null)
{
    private readonly Func<string, string?> environment = getEnvironment ?? Environment.GetEnvironmentVariable;
    private const int BackupKeep = 10;

    private static readonly JsonDocumentOptions DocOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly JsonSerializerOptions TypedOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        // 한글 프롬프트가 \uXXXX로 바뀌지 않도록
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex AgentNameRegex();

    // ── 경로 ────────────────────────────────────────────────────────────────

    public string? McpConfigDir =>
        string.IsNullOrWhiteSpace(options.Value.McpConfigDir) ? null : Path.GetFullPath(options.Value.McpConfigDir);

    /// <summary>publish 폴더의 서버 dll 수정 시각. 세션의 서버가 최신 빌드인지 비교할 때 쓴다.</summary>
    public DateTimeOffset? CurrentServerBuild
    {
        get
        {
            var dir = McpConfigDir;
            if (dir is null) return null;
            var dll = Path.Combine(dir, "HB.Orchestration.Mcp.dll");
            return File.Exists(dll) ? new DateTimeOffset(File.GetLastWriteTime(dll)) : null;
        }
    }

    /// <summary>편집 대상 modes.json을 정한 근거 (화면 머리에 보인다).</summary>
    public const string SourceDashboardOption = "Dashboard:ModesPath";

    /// <summary>MCP appsettings.json 경로 (없으면 null).</summary>
    private string? SettingsPath()
    {
        var dir = McpConfigDir;
        var settings = dir is null ? null : Path.Combine(dir, "appsettings.json");
        return settings is not null && File.Exists(settings) ? settings : null;
    }

    /// <param name="mcpOptions">Load가 한 번 읽어 푼 appsettings — 경로 결정도 같은 시점의 내용으로 (따로 다시 읽지 않는다).</param>
    private (string ModesPath, string ModesSource) ResolvePaths(OrchestrationOptions? mcpOptions)
    {
        var dir = McpConfigDir;

        // 직접 지정이 있으면 그 파일만 (없으면 오류 — 다른 파일로 조용히 넘어가지 않는다).
        if (!string.IsNullOrWhiteSpace(options.Value.ModesPath))
        {
            var direct = Path.GetFullPath(options.Value.ModesPath);
            if (!File.Exists(direct)) throw new ModesConfigException($"modes.json이 없습니다: {direct}");
            return (direct, SourceDashboardOption);
        }

        // 그 밖에는 MCP 서버와 같은 찾는 순서 (ModesPathResolver). 대시보드에는 세션 폴더가 없어 hb-modes.json은 보지 않는다.
        // 설정 ModesPath의 상대 경로는 공용 함수가 서버 폴더(= McpConfigDir) 기준으로 푼다 (서버와 같음).
        var configured = mcpOptions?.ModesPath;

        // 지정 경로(appsettings ModesPath · HB_MODES_PATH)에 파일이 없으면 서버처럼 오류다 (다음 후보로 넘어가지 않음).
        var found = ModesPathResolver.Resolve(configured, environment(ModesPathResolver.EnvVar), cwd: null, serverDir: dir);
        if (found.Path is { } path) return (path, ModesPathResolver.Label(found.Source));

        throw new ModesConfigException(found.Source == ModesPathResolver.Source.ServerFolder
            ? dir is null
                ? "편집할 modes.json 위치를 모릅니다. 대시보드 appsettings.json의 Dashboard:McpConfigDir에 MCP publish 폴더를 지정하세요."
                : $"modes.json이 없습니다: {Path.Combine(dir, ModesPathResolver.DefaultFileName)}"
            : found.Error!);
    }

    /// <summary>
    /// MCP appsettings의 Orchestration 섹션. 첨부 보기의 전송 금지 패턴·이미지 상한에 쓴다 (modes.json이 없어도 동작).
    /// 설정을 찾지 못하거나 읽지 못하면 기본값 (내장 금지 패턴은 항상 적용됨).
    /// </summary>
    public OrchestrationOptions McpOptionsOrDefault()
    {
        try
        {
            var dir = McpConfigDir;
            var settings = dir is null ? null : Path.Combine(dir, "appsettings.json");
            return settings is not null && File.Exists(settings) ? ReadMcpOptions(settings) ?? new() : new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or FormatException or InvalidOperationException)
        {
            return new();
        }
    }

    private static OrchestrationOptions? ReadMcpOptions(string settingsPath)
    {
        // Microsoft.Extensions.Configuration의 JSON 공급자는 주석을 허용하므로 MCP appsettings를 그대로 읽을 수 있다.
        var config = new ConfigurationBuilder()
            .AddJsonFile(settingsPath, optional: true, reloadOnChange: false)
            .Build();
        return config.GetSection("Orchestration").Get<OrchestrationOptions>();
    }

    /// <summary>
    /// 이미 읽은 바이트에서 — 해시 · 편집용 트리와 같은 시점의 내용으로 에이전트 목록을 만든다.
    /// 깨진 JSON은 화면이 받는 ModesConfigException으로 (그대로 두면 처리 안 된 예외 = 500, 556a41088d C6).
    /// </summary>
    private static OrchestrationOptions? ReadMcpOptions(byte[] settingsBytes)
    {
        try
        {
            using var stream = new MemoryStream(settingsBytes, writable: false);
            var config = new ConfigurationBuilder().AddJsonStream(stream).Build();
            return config.GetSection("Orchestration").Get<OrchestrationOptions>();
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException or InvalidOperationException)
        {
            throw new ModesConfigException($"MCP appsettings.json을 읽지 못했습니다: {ex.Message}");
        }
    }

    // ── 읽기 ────────────────────────────────────────────────────────────────

    public ModesSnapshot Load()
    {
        // appsettings는 한 번만 읽어 modes 경로 결정 · 해시 · 편집 트리 · 에이전트 목록이 모두 같은 시점의 내용이 되게 한다
        var settingsPath = SettingsPath();
        var settingsBytes = settingsPath is null ? null : File.ReadAllBytes(settingsPath);
        var mcpOptions = settingsBytes is null ? null : ReadMcpOptions(settingsBytes);
        var (modesPath, modesSource) = ResolvePaths(mcpOptions);
        var bytes = File.ReadAllBytes(modesPath);
        // File.ReadAllText와 같은 디코딩 (UTF-8 기본, BOM 따름). 해시와 내용이 같은 시점의 파일이 되도록 한 번만 읽는다.
        string text;
        using (var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
            text = reader.ReadToEnd();

        JsonObject root;
        ModesFile typed;
        try
        {
            root = JsonNode.Parse(text, nodeOptions: null, documentOptions: DocOptions) as JsonObject
                   ?? throw new ModesConfigException("modes.json 최상위가 객체가 아닙니다.");
            typed = JsonSerializer.Deserialize<ModesFile>(text, TypedOptions) ?? new ModesFile();
        }
        catch (JsonException ex)
        {
            throw new ModesConfigException($"modes.json 파싱 실패 (줄 {(ex.LineNumber ?? 0) + 1}): {ex.Message}");
        }

        var agents = new List<AgentInfo>();
        var providers = new List<string>();
        var providerTimeouts = new Dictionary<string, int?>(StringComparer.OrdinalIgnoreCase);
        var providerTypes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var images = new ImageOptions();
        JsonObject? settingsRoot = null;
        var settingsStamp = "";
        var settingsHasComments = false;

        if (settingsBytes is not null)
        {
            string settingsText;
            using (var reader = new StreamReader(new MemoryStream(settingsBytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
                settingsText = reader.ReadToEnd();
            try
            {
                settingsRoot = JsonNode.Parse(settingsText, nodeOptions: null, documentOptions: DocOptions) as JsonObject;
            }
            catch (JsonException ex)
            {
                throw new ModesConfigException($"MCP appsettings.json 파싱 실패 (줄 {(ex.LineNumber ?? 0) + 1}): {ex.Message}");
            }

            settingsStamp = HB.Orchestration.Shared.BlobStore.Sha256Hex(settingsBytes);
            settingsHasComments = ContainsComments(settingsText);

            if (mcpOptions is { } mcp)
            {
                foreach (var a in mcp.Agents)
                    agents.Add(new AgentInfo(a.Name, a.Provider, a.Model, a.MaxOutputTokens, a.Enabled, a.TimeoutSeconds, a.Vision, a.ReasoningEffort));
                providers.AddRange(mcp.Providers.Keys.Order(StringComparer.OrdinalIgnoreCase));
                foreach (var (name, p) in mcp.Providers)
                {
                    providerTimeouts[name] = p.TimeoutSeconds;
                    providerTypes[name] = p.Type;
                }
                images = mcp.Images;
            }
        }

        return new ModesSnapshot
        {
            ModesPath = modesPath,
            ModesPathSource = modesSource,
            ModesSha256 = HB.Orchestration.Shared.BlobStore.Sha256Hex(bytes),
            LastWriteLocal = new FileInfo(modesPath).LastWriteTime,
            Stamp = HB.Orchestration.Shared.BlobStore.Sha256Hex(bytes),
            Root = root,
            Typed = typed,
            HasComments = ContainsComments(text),
            McpSettingsPath = settingsPath,
            SettingsStamp = settingsStamp,
            SettingsRoot = settingsRoot,
            SettingsHasComments = settingsHasComments,
            Agents = agents,
            ProviderNames = providers,
            ProviderTimeouts = providerTimeouts,
            ProviderTypes = providerTypes,
            Images = images,
            AppendFolder = PromptAppendLoader.ResolveRoot(mcpOptions?.PromptsPath, McpConfigDir, modesPath),
        };
    }

    private static bool ContainsComments(string text)
    {
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(text), new JsonReaderOptions
        {
            CommentHandling = JsonCommentHandling.Allow,
            AllowTrailingCommas = true,
        });
        try
        {
            while (reader.Read())
                if (reader.TokenType == JsonTokenType.Comment) return true;
        }
        catch (JsonException)
        {
            // 파싱 오류는 Load에서 따로 보고한다.
        }
        return false;
    }

    // ── 모드 저장 (모드 · 역할 하나씩 저장하는 편집기 쪽은 ModesConfigService.Editor.cs) ──

    /// <summary>modes.json에서 from 에이전트를 쓰는 모든 단계를 to로 바꾼다. 모드 저장처럼 git 원본에도 적용한다.</summary>
    public SaveResult ReplaceAgent(string expectedStamp, string from, string to)
    {
        if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to)) return SaveResult.Fail("바꿀 이름을 고르세요.");
        if (!Load().Agents.Any(a => string.Equals(a.Name, to, StringComparison.OrdinalIgnoreCase)))
            return SaveResult.Fail($"'{to}'은(는) appsettings.json에 없는 에이전트입니다.");

        var renames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [from] = to };
        var count = 0;
        var result = ApplyEdit(expectedStamp, (root, strict) =>
        {
            var changed = RenameInModes(root, renames);
            if (!strict) return null; // 원본에는 그 에이전트를 쓰는 단계가 없을 수 있다
            count = changed;
            return count == 0 ? $"'{from}'을(를) 쓰는 단계가 없습니다." : null;
        });
        return result.Ok ? result with { Notes = [$"'{from}' → '{to}' : {count}개 단계를 바꿨습니다.", .. result.Notes] } : result;
    }

    // ── 에이전트 저장 (appsettings.json) ────────────────────────────────────────

    /// <summary>
    /// appsettings.json의 Agents를 표 내용으로 바꾼다. 이름을 바꾼 에이전트는 modes.json의 단계도 같이 바꾼다.
    /// 모드가 쓰고 있는 에이전트는 삭제할 수 없다.
    /// </summary>
    public SaveResult SaveAgents(string expectedSettingsStamp, string expectedModesStamp, IReadOnlyList<AgentEdit> rows) =>
        WithSaveLock(() => SaveAgentsCore(expectedSettingsStamp, expectedModesStamp, rows));

    private SaveResult SaveAgentsCore(string expectedSettingsStamp, string expectedModesStamp, IReadOnlyList<AgentEdit> rows)
    {
        var snap = Load();
        if (snap.McpSettingsPath is null || snap.SettingsRoot is null)
            return SaveResult.Fail("MCP appsettings.json을 찾지 못했습니다. Dashboard:McpConfigDir를 확인하세요.");
        if (snap.SettingsStamp != expectedSettingsStamp || snap.Stamp != expectedModesStamp)
            return SaveResult.Fail(ChangedElsewhere);

        var orch = Child(snap.SettingsRoot, "Orchestration") as JsonObject;
        if (orch is null) return SaveResult.Fail("appsettings.json에 Orchestration 섹션이 없습니다.");

        // 원래 항목을 이름으로 찾아 두면, 표에 없는 필드도 그대로 보존할 수 있다.
        var originals = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        if (Child(orch, "Agents") is JsonArray oldArray)
        {
            foreach (var node in oldArray)
                if (node is JsonObject o && Child(o, "Name")?.ToString() is { Length: > 0 } n)
                    originals.TryAdd(n, o);
        }

        var errors = new List<string>();
        var newArray = new JsonArray();
        var finalAgents = new List<AgentInfo>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var renames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var deleted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var row in rows)
        {
            var original = row.OriginalName?.Trim() ?? "";
            var name = row.Name.Trim();
            var label = original.Length > 0 ? original : (name.Length > 0 ? name : "새 에이전트");

            if (original.Length == 0 && name.Length == 0) continue; // 비워 둔 새 줄
            if (row.Delete)
            {
                if (original.Length > 0) deleted.Add(original);
                continue;
            }

            if (!AgentNameRegex().IsMatch(name))
                errors.Add($"[{label}] 이름은 영문·숫자·_·- 만, 64자 이내로 쓸 수 있습니다.");
            else if (!names.Add(name))
                errors.Add($"[{label}] 이름 '{name}'이(가) 중복됩니다.");

            if (!snap.ProviderNames.Contains(row.Provider, StringComparer.OrdinalIgnoreCase))
                errors.Add($"[{label}] 제공사 '{row.Provider}'이(가) Providers에 없습니다.");

            var model = row.Model.Trim();
            if (model.Length == 0)
                errors.Add($"[{label}] 모델 ID를 입력하세요.");

            int? max = null;
            if (!string.IsNullOrWhiteSpace(row.MaxOutputTokens))
            {
                if (int.TryParse(row.MaxOutputTokens.Trim(), out var m) && m > 0) max = m;
                else errors.Add($"[{label}] 출력 상한은 1 이상의 숫자이거나 비워야 합니다.");
            }

            int? timeout = null;
            if (!string.IsNullOrWhiteSpace(row.TimeoutSeconds))
            {
                if (int.TryParse(row.TimeoutSeconds.Trim(), out var t) && t > 0) timeout = t;
                else errors.Add($"[{label}] 타임아웃은 1 이상의 초이거나 비워야 합니다.");
            }

            var (effort, effortError) = AgentSettings.ParseEffort(row.ReasoningEffort);
            if ((effortError ?? AgentSettings.EffortProviderError(snap.ProviderTypes.GetValueOrDefault(row.Provider), effort)) is { } effortProblem)
                errors.Add($"[{label}] {effortProblem}");
            var effortName = effort is { } e ? AgentSettings.EffortName(e) : null;

            var obj = original.Length > 0 && originals.TryGetValue(original, out var source)
                ? (JsonObject)source.DeepClone()
                : new JsonObject();

            obj[KeyOf(obj, "Name")] = JsonValue.Create(name);
            obj[KeyOf(obj, "Provider")] = JsonValue.Create(row.Provider);
            obj[KeyOf(obj, "Model")] = JsonValue.Create(model);
            if (max is { } maxValue) obj[KeyOf(obj, "MaxOutputTokens")] = JsonValue.Create(maxValue);
            else obj.Remove(KeyOf(obj, "MaxOutputTokens"));
            if (timeout is { } timeoutValue) obj[KeyOf(obj, "TimeoutSeconds")] = JsonValue.Create(timeoutValue);
            else obj.Remove(KeyOf(obj, "TimeoutSeconds"));    // 비우면 제공사 값 → 기본값
            if (effortName is not null) obj[KeyOf(obj, "ReasoningEffort")] = JsonValue.Create(effortName);
            else obj.Remove(KeyOf(obj, "ReasoningEffort"));   // 비우면 보내지 않음 (제공사·모델 기본값)
            if (row.Enabled) obj.Remove(KeyOf(obj, "Enabled"));      // 기본값 true는 적지 않는다
            else obj[KeyOf(obj, "Enabled")] = JsonValue.Create(false);

            newArray.Add(obj);
            finalAgents.Add(new AgentInfo(name, row.Provider, model, max, row.Enabled, timeout, ReasoningEffort: effortName));

            if (original.Length > 0 && !string.Equals(original, name, StringComparison.Ordinal))
                renames[original] = name;
        }

        // 삭제하려는 에이전트를 모드가 쓰고 있으면 막는다 (먼저 다른 에이전트로 바꾸게).
        foreach (var (modeName, mode) in snap.Typed.Modes)
            foreach (var step in mode.Steps.Where(s => deleted.Contains(s.Agent)))
                errors.Add($"[{modeName}] '{step.Agent}'을(를) 쓰고 있어 삭제할 수 없습니다. 모드의 에이전트를 먼저 바꾸세요.");

        if (errors.Count > 0) return new SaveResult(errors.Distinct().ToList(), []);

        // 이름 변경을 modes.json에 반영
        var renamedSteps = renames.Count > 0 ? RenameInModes(snap.Root, renames) : 0;
        var modesJson = Serialize(snap.Root);
        var result = Validate(modesJson, finalAgents);
        if (!result.Ok) return result;

        orch[KeyOf(orch, "Agents")] = newArray;
        var settingsJson = Serialize(snap.SettingsRoot);

        // appsettings를 먼저 쓴다. 이름 변경이 있으면 modes.json도 바로 이어서 쓴다.
        var oldSettings = File.ReadAllBytes(snap.McpSettingsPath);
        var backup = WriteSafely(snap.McpSettingsPath, settingsJson, "settings-backup");
        if (renamedSteps > 0)
        {
            try
            {
                WriteSafely(snap.ModesPath, modesJson, "modes-backup");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 새 이름이 한 파일에만 남으면 그 에이전트를 쓰는 모드가 모두 거절된다
                try
                {
                    WriteSafely(snap.McpSettingsPath, oldSettings, "settings-backup");
                }
                catch (Exception undo) when (undo is IOException or UnauthorizedAccessException)
                {
                    return SaveResult.Fail($"modes.json에 새 이름을 쓰지 못했고 ({ex.GetType().Name}: {ex.Message}), appsettings.json을 되돌리지도 못했습니다 ({undo.GetType().Name}: {undo.Message}). "
                        + $"지금 appsettings.json에는 새 이름, modes.json에는 옛 이름이 있어 그 에이전트를 쓰는 모드가 거절됩니다. 저장 전 appsettings.json: {backup}");
                }
                return SaveResult.Fail($"modes.json에 새 이름을 쓰지 못해 appsettings.json도 원래대로 되돌렸습니다 ({ex.GetType().Name}: {ex.Message}).");
            }
        }

        var notes = new List<string>();
        foreach (var (from, to) in renames)
            notes.Add($"이름 변경 '{from}' → '{to}'");
        if (renamedSteps > 0) notes.Add($"modes.json의 {renamedSteps}개 단계에도 새 이름을 반영했습니다.");
        if (WritesSource(snap)) notes.Add("에이전트 표는 사용 중 설정만 고칩니다. git 원본에는 반영하지 않습니다.");
        return result with { Notes = notes };
    }

    /// <summary>모든 모드의 단계에서 에이전트 이름을 바꾼다. 바꾼 단계 수를 돌려준다.</summary>
    private static int RenameInModes(JsonObject root, IReadOnlyDictionary<string, string> renames)
    {
        if (Child(root, "Modes") is not JsonObject modes) return 0;

        var count = 0;
        foreach (var (_, modeNode) in modes)
        {
            if (modeNode is not JsonObject mode || Child(mode, "Steps") is not JsonArray steps) continue;
            foreach (var stepNode in steps)
            {
                if (stepNode is not JsonObject step) continue;
                var key = KeyOf(step, "Agent");
                var current = step[key]?.ToString();
                if (current is not null && renames.TryGetValue(current, out var to))
                {
                    step[key] = JsonValue.Create(to);
                    count++;
                }
            }
        }
        return count;
    }

    // ── 검증 ────────────────────────────────────────────────────────────────

    private const string ChangedElsewhere =
        "이 화면을 연 뒤에 설정 파일이 다른 곳에서 바뀌었습니다. '다시 불러오기' 후 다시 수정하세요.";

    /// <summary>MCP 서버가 실행 시 거부할 설정을 저장 전에 걸러낸다.</summary>
    public static SaveResult Validate(string json, IReadOnlyList<AgentInfo> agents)
    {
        var errors = new List<string>();
        var warnings = new List<string>();

        ModesFile file;
        try
        {
            file = JsonSerializer.Deserialize<ModesFile>(json, TypedOptions) ?? new ModesFile();
        }
        catch (JsonException ex)
        {
            return SaveResult.Fail($"JSON 형식 오류: {ex.Message}");
        }

        var known = new Dictionary<string, AgentInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in agents) known.TryAdd(a.Name, a);

        var roles = new HashSet<string>(file.Roles.Keys, StringComparer.OrdinalIgnoreCase);
        roles.UnionWith(Prompts.BuiltInRoles.Keys);

        foreach (var (name, mode) in file.Modes)
        {
            if (mode.Steps.Count == 0)
                errors.Add($"[{name}] Steps가 비어 있습니다.");

            if (mode.Flow == ModeFlow.Debate && mode.Steps.Count is not (2 or 3))
                errors.Add($"[{name}] Debate는 Steps가 2개 또는 3개여야 합니다.");
            else if (mode.Flow == ModeFlow.Debate && mode.Steps.Count(s => !s.Second) < 2)
                errors.Add($"[{name}] Debate는 늘 도는 단계(Second 아님)가 2개 이상이어야 합니다.");

            if (mode.MaxRounds is { } r && (r < 1 || r > ModeDefinition.MaxRoundsHardCap))
                errors.Add($"[{name}] MaxRounds는 1~{ModeDefinition.MaxRoundsHardCap} 사이여야 합니다.");

            if (ModeGraph.Resolve(mode).Error is { } graphError)
                errors.Add($"[{name}] {graphError}");

            foreach (var (kind, role) in mode.Kinds ?? [])
                if (!roles.Contains(role ?? ""))
                    errors.Add($"[{name}] 종류 '{kind}'의 역할 '{role}'이(가) 정의되지 않았습니다.");

            foreach (var step in mode.Steps)
            {
                if (!roles.Contains(step.Role))
                    errors.Add($"[{name}] 역할 '{step.Role}'이(가) 정의되지 않았습니다.");

                if (agents.Count == 0) continue; // MCP appsettings를 못 읽었으면 에이전트 검사는 건너뜀

                if (!known.TryGetValue(step.Agent, out var agent))
                    errors.Add($"[{name}] 에이전트 '{step.Agent}'이(가) appsettings.json에 없습니다.");
                else if (!agent.Enabled)
                    warnings.Add($"[{name}] 에이전트 '{step.Agent}'은(는) 꺼져 있어 이 모드는 실행 시 거부됩니다.");
            }
        }

        if (agents.Count == 0)
            warnings.Add("MCP appsettings.json을 읽지 못해 에이전트 이름 검사를 건너뛰었습니다.");

        return new SaveResult(errors, warnings);
    }

    // ── 파일 쓰기 ────────────────────────────────────────────────────────────

    // 저장은 동기 처리다. 여러 대시보드 프로세스도 같은 Mutex로 읽기부터 교체까지 직렬화한다.
    private static SaveResult WithSaveLock(Func<SaveResult> save)
    {
        using var mutex = new Mutex(false, "HB.Orchestration.Dashboard.ConfigSave");
        var acquired = false;
        try
        {
            try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(10)); }
            catch (AbandonedMutexException) { acquired = true; } // 이전 소유자가 종료됐어도 다시 읽고 버전을 검사한다.
            return acquired ? save() : SaveResult.Fail("다른 설정 저장이 진행 중입니다. 잠시 뒤 다시 저장하세요.");
        }
        finally
        {
            if (acquired) mutex.ReleaseMutex();
        }
    }

    private static string Serialize(JsonObject root) => root.ToJsonString(WriteOptions) + Environment.NewLine;

    /// <summary>백업을 남기고, 임시 파일에 쓴 뒤 한 번에 교체한다 (MCP 서버가 읽는 도중이어도 반쯤 쓴 파일을 보지 않게).</summary>
    /// <param name="backupFolderName">백업 폴더 이름. null이면 백업하지 않는다 (git 원본 — 이력은 git이 가진다).</param>
    /// <returns>쓰기 전 내용을 담은 백업 파일. backupFolderName이 null이면 null.</returns>
    private static string? WriteSafely(string path, string json, string? backupFolderName) =>
        WriteSafely(path, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(json), backupFolderName);

    private static string? WriteSafely(string path, byte[] content, string? backupFolderName)
    {
        var dir = Path.GetDirectoryName(path)!;
        string? backup = null;
        if (backupFolderName is not null)
        {
            var backupDir = Path.Combine(dir, backupFolderName);
            Directory.CreateDirectory(backupDir);
            backup = Path.Combine(backupDir, $"{Path.GetFileNameWithoutExtension(path)}-{DateTime.Now:yyyyMMdd-HHmmss-fffffff}-{Guid.NewGuid():N}.json");
            File.Copy(path, backup, overwrite: false);

            foreach (var old in new DirectoryInfo(backupDir).GetFiles("*.json")
                         .OrderByDescending(f => f.LastWriteTimeUtc).Skip(BackupKeep))
            {
                try { old.Delete(); } catch (IOException) { /* 다음 저장 때 다시 시도 */ }
            }
        }

        var tmp = Path.Combine(dir, $".{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(tmp, content);
            // MCP 서버가 마침 읽고 있으면 교체가 잠깐 실패할 수 있어 짧게 재시도한다.
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Replace(tmp, path, destinationBackupFileName: null);
                    return backup;
                }
                catch (IOException) when (attempt < 5)
                {
                    Thread.Sleep(100 * (attempt + 1));
                }
            }
        }
        finally
        {
            try { File.Delete(tmp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* 정리 실패는 원래 오류를 가리지 않는다. */ }
        }
    }

    // ── JsonNode 도우미 ──────────────────────────────────────────────────────

    private static string KeyOf(JsonObject obj, string name) =>
        obj.Select(p => p.Key).FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase)) ?? name;

    internal static JsonNode? Child(JsonObject obj, string name) => obj[KeyOf(obj, name)];
}
