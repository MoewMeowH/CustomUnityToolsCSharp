using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace HB.Chat;

/// <summary>찾은 저장소 하나. Why는 고를 수 없는 까닭, Workspace는 이미 등록한 작업 폴더 이름, Target은 규칙 파일 대상 목록에 있는지.</summary>
public sealed record FoundRepoJson(string Path, string Name, string? Why, string? Workspace, bool Target);

/// <summary>More는 <see cref="RepoAdder.MaxRepos"/>에서 멈췄는지, NoRules는 규칙 파일까지 더할 수 없는 까닭 (작업 폴더만은 됨).</summary>
public sealed record ReposJson(IReadOnlyList<FoundRepoJson> Repos, bool More, string? NoRules);

/// <summary>
/// 저장소 하나를 더하면 바뀔 것. Stop이 있으면 더할 수 없다. 파일 이름은 저장소 기준 상대 경로.
/// </summary>
/// <param name="New">새로 생길 규칙 파일.</param>
/// <param name="Old">원본의 옛 판이라 갱신할 것 (프로젝트에서 고치지 않은 것).</param>
/// <param name="Removed">원본에서 지워 지울 것.</param>
/// <param name="Differ">원본과 다른 파일 — 하나라도 있으면 멈춘다.</param>
/// <param name="Settings">.claude/settings.json: new(만듦) · same · gaps(빠진 것 있음) · unreadable.</param>
/// <param name="Gaps">빠진 훅 · 허용 줄 이름.</param>
/// <param name="Mcp">.mcp.json: new(만듦) · same · none(서버 항목 없음) · placeholder(견본 그대로) · unreadable · missing(작업 폴더만 — 만들지 않음).</param>
/// <param name="McpDll">새로 만들 .mcp.json에 들어갈 서버 파일.</param>
/// <param name="NeedPublish">publish 폴더를 몰라 골라야 하는지.</param>
/// <param name="McpCommand">이미 있는 .mcp.json이 실행할 명령.</param>
/// <param name="HasHooks">이미 있는 설정에 프로젝트 훅이 있는지.</param>
/// <param name="Target">대상 목록에 이미 있는지.</param>
/// <param name="Workspace">이미 등록한 작업 폴더 이름.</param>
/// <param name="Git">.gitignore를 볼 수 있었는지: ok · none(git 저장소가 아님) · unknown(git이 실패함). 작업 폴더만이면 보지 않아 ok.</param>
/// <param name="Ignore">.gitignore에 빠진 줄 (알리기만).</param>
/// <param name="NoPushGuard">.claude/push_guard.local.txt가 없는지 (알리기만).</param>
/// <param name="Seen">이 미리 보기의 표지 — 하기 때 달라졌으면 멈추고 다시 보인다.</param>
public sealed record RepoPreviewJson(string? Stop, IReadOnlyList<string> New, IReadOnlyList<string> Old, IReadOnlyList<string> Removed, IReadOnlyList<string> Differ,
    string Settings, IReadOnlyList<string> Gaps, string Mcp, string? McpDll, bool NeedPublish, string? McpCommand, bool HasHooks, bool Target, string? Workspace,
    string Git, IReadOnlyList<string> Ignore, bool NoPushGuard, string Seen);

/// <param name="Step">rules · settings · mcp · target · workspace.</param>
/// <param name="State">done · skip(이미 됨 · 그대로 둠) · stop(멈춤 — 뒤 단계는 하지 않음).</param>
/// <param name="Note">멈춘 까닭.</param>
public sealed record RepoStepJson(string Step, string State, string? Note);

/// <param name="Changed">미리 본 것과 달라져 아무것도 하지 않았을 때의 새 미리 보기.</param>
public sealed record RepoAddedJson(bool Ok, IReadOnlyList<RepoStepJson> Steps, RepoPreviewJson? Changed);

/// <summary>
/// 설정 화면의 "저장소 추가": 폴더 아래 git 저장소를 찾고, 바뀔 것을 보여 준 뒤, 규칙 파일 복사 · 훅 등록 · .mcp.json · 대상 목록 · 작업 폴더 등록을 차례로 한다.
/// 규칙 파일은 HB_Orchestration의 Sync-ProjectFiles.ps1 · add_hooks.py가 맞춘다 — 원본과 다른 파일이 있으면 아무것도 복사하지 않는 규칙도 그쪽 것이다.
/// 훅 등록은 복사가 성공한 뒤에만 한다 (막는 훅은 스크립트가 없으면 모든 도구 호출을 막는다). 단계마다 이미 된 것은 건너뛰므로 멈춘 뒤 다시 하면 이어진다.
/// </summary>
/// <param name="orchestration">HB_Orchestration 폴더 (tools · project-files).</param>
/// <param name="targetsFile">대상 목록 파일. 비우면 tools/sync-targets.local.txt.</param>
public sealed partial class RepoAdder(IOptions<ChatOptions> options, RoomStore rooms, string orchestration, string? targetsFile = null, CliTools.Runner? run = null)
{
    public const int MaxRepos = 200, MaxDepth = 4;
    public const string McpDllName = "HB.Orchestration.Mcp.dll", Placeholder = "<publish 폴더>",
        BusyError = "다른 저장소를 추가하는 중입니다 — 끝난 뒤 다시 하세요.";

    /// <summary>git에 올라가면 안 되는 것 (이 PC 경로 · 개인 값 · 임시 폴더) — 줄마다 무시되는지 볼 경로.</summary>
    private static readonly (string Line, string Probe)[] IgnoreLines =
    [
        (".mcp.json", ".mcp.json"), (".claude/push_guard.local.txt", ".claude/push_guard.local.txt"), (".claude/share_guard.local.txt", ".claude/share_guard.local.txt"),
        ("subagent_in/", "subagent_in/x"), ("review_tmp/", "review_tmp/x"), ("docs/image/", "docs/image/x"),
    ];

    /// <summary>저장소를 찾을 때 들어가지 않는 폴더 — 크고, 안에 있는 저장소는 받아 온 패키지다.</summary>
    private static readonly HashSet<string> SkipFolders = new(StringComparer.OrdinalIgnoreCase) { "node_modules", "Library", "Temp", "obj", "bin", "PackageCache" };

    private static readonly TimeSpan ToolTimeout = TimeSpan.FromMinutes(2);

    private readonly CliTools.Runner _run = run ?? CliTools.RunProcessAsync;
    private readonly SemaphoreSlim _one = new(1, 1);

    private string Script => Path.Combine(orchestration, "tools", "Sync-ProjectFiles.ps1");
    private string HookTool => Path.Combine(orchestration, "tools", "add_hooks.py");
    private string Example(string name) => Path.Combine(orchestration, "project-files", name);
    private string Targets => targetsFile ?? Path.Combine(orchestration, "tools", "sync-targets.local.txt");
    private WorkspaceStore Workspaces => options.Value.AppWorkspaces!;

    /// <summary>규칙 파일까지 더할 수 없는 까닭 (원본이 없는 곳에서 켠 앱).</summary>
    private string? WhyNoRules() => new[] { Script, HookTool, Example(".mcp.example.json"), Example(".claude/settings.example.json") }.FirstOrDefault(f => !File.Exists(f)) is { } missing
        ? $"규칙 파일 원본을 찾지 못했습니다: {missing}" : null;

    // ---- publish 폴더 ----

    /// <summary>자동 값: HB_Orchestration.config의 PUBLISH_DIR (그 폴더 기준), 없으면 ..\Publish_Output — 배치 · 데스크톱 앱과 같은 규칙.</summary>
    public string AutoPublishDir()
    {
        var value = @"..\Publish_Output";
        try
        {
            foreach (var line in File.ReadAllLines(Path.Combine(orchestration, "HB_Orchestration.config")))
                if (!line.StartsWith('#') && line.IndexOf('=') is > 0 and var eq && line[..eq].Trim().Equals("PUBLISH_DIR", StringComparison.OrdinalIgnoreCase)
                    && line[(eq + 1)..].Trim() is { Length: > 0 } set) value = set;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(orchestration, value)));
    }

    /// <summary>그 폴더를 publish 폴더로 쓸 수 없는 까닭.</summary>
    public static string? WhyNotPublish(string? folder) =>
        WorkspaceStore.WhyNotLocal(folder, out var full) is { } why ? why
        : File.Exists(Path.Combine(full, McpDllName)) ? null : $"{McpDllName}이 없는 폴더입니다 — 오케스트레이션을 publish한 폴더를 고르세요.";

    /// <summary>화면에서 고른 publish 폴더, 없으면 자동.</summary>
    public string PublishDir() => options.Value.AppPaths?.Get(PathStore.Publish) ?? AutoPublishDir();

    private string? PublishDll()
    {
        var folder = PublishDir();
        return WhyNotPublish(folder) is null ? Path.Combine(WorkspaceStore.Full(folder)!, McpDllName).Replace('\\', '/') : null;
    }

    // ---- 찾기 ----

    /// <summary>폴더 하나(below=false) 또는 그 아래 git 저장소들. 찾은 저장소 안과 워크트리 · 서브모듈(.git이 파일)에는 들어가지 않는다.</summary>
    public (ReposJson? Repos, string? Error) Find(string? path, bool below, CancellationToken ct = default)
    {
        if (WorkspaceStore.WhyNotLocal(path, out var root) is { } error) return (null, error);
        var found = new List<string>();
        var more = false;
        if (!below) found.Add(root);
        else
        {
            var level = new List<string> { root };
            for (var depth = 0; depth <= MaxDepth && level.Count > 0 && !more; depth++)
            {
                var next = new List<string>();
                foreach (var folder in level)
                {
                    ct.ThrowIfCancellationRequested();
                    var git = Path.Combine(folder, ".git");
                    if (File.Exists(git)) continue;
                    if (Directory.Exists(git))
                    {
                        if (more = found.Count == MaxRepos) break;
                        found.Add(folder);
                        continue;
                    }
                    if (depth == MaxDepth) continue;
                    try
                    {
                        next.AddRange(new DirectoryInfo(folder).EnumerateDirectories("*", new EnumerationOptions
                        {
                            IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
                        }).Where(d => !SkipFolders.Contains(d.Name)).Select(d => d.FullName).Order(StringComparer.CurrentCultureIgnoreCase));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // 찾는 사이 지워진 폴더 등 — 그 아래만 건너뛴다
                }
                level = next;
            }
        }
        var taken = Workspaces.All().Select(w => w.Name).Concat(rooms.All().Select(r => r.Workspace)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var targets = ReadTargets();
        return (new([.. found.Select(f => new FoundRepoJson(f, FreeName(f, taken), Workspaces.WhyUnusable(f), Workspaces.NameOf(f), targets.Contains(f)))], more, WhyNoRules()), null);
    }

    /// <summary>폴더 이름에서 만든, 아직 안 쓰는 작업 폴더 이름 (겹치면 뒤에 숫자).</summary>
    private static string FreeName(string folder, HashSet<string> taken)
    {
        var name = WorkspaceStore.SuggestName(folder) is { Length: > 0 } suggested ? suggested : "저장소";
        var free = name;
        for (var n = 2; !taken.Add(free); n++) free = (name.Length > 36 ? name[..36].TrimEnd() : name) + " " + n;
        return free;
    }

    // ---- 미리 보기 ----

    /// <param name="rules">규칙 파일까지. 아니면 작업 폴더 등록만.</param>
    public async Task<RepoPreviewJson> PreviewAsync(string? path, string? name, bool rules, CancellationToken ct = default)
    {
        var none = new RepoPreviewJson(null, [], [], [], [], "same", [], "missing", null, false, null, false, false, null, "ok", [], false, "");
        if (Workspaces.WhyUnusable(path ?? "") is { } unsafePath) return Seal(none with { Stop = unsafePath });
        var folder = WorkspaceStore.Resolve(path!.Trim())!;
        var registered = Workspaces.NameOf(folder);
        var preview = none with
        {
            Workspace = registered, Stop = registered is null ? Workspaces.WhyNotAdd(name, folder, rooms.All()) : rules ? null : $"이미 '{registered}'(으)로 등록한 폴더입니다.",
            Mcp = McpState(folder, options.Value.McpServer), McpCommand = WorkspaceStore.McpCommand(folder, options.Value.McpServer), HasHooks = WorkspaceStore.HasProjectHooks(folder),
        };
        if (preview.Stop is not null || !rules) return Seal(preview);
        if (WhyNoRules() is { } noRules) return Seal(preview with { Stop = noRules });
        if (RuleFolders.FirstOrDefault(d => new DirectoryInfo(Path.Combine(folder, d)) is { Exists: true, LinkTarget: not null }) is { } linkFolder) return Seal(preview with { Stop = ThroughLink(linkFolder) });

        var compared = CompareAsync(folder, apply: false, ct);
        var ignored = MissingIgnoreAsync(folder, ct);
        var (exit, lines, output) = await compared;
        var (git, ignore) = await ignored;
        var pending = lines.Where(l => l.Kind == "pending").ToList();
        // 0 = 모두 같음, 1 = 맞출 것이 있음 — PowerShell이 스크립트를 돌리지 못해도(실행 정책 · 백신) 1이라, 맞출 것이 같이 와야 비교한 것이다
        if (exit is not (0 or 1) || (exit == 1) != (pending.Count > 0)) return Seal(preview with { Stop = "규칙 파일을 비교하지 못했습니다: " + LastLine(output) });
        if (pending.Select(l => l.Name).Append(".claude/settings.json").Append(".mcp.json").FirstOrDefault(f => new FileInfo(Path.Combine(folder, f)).LinkTarget is not null) is { } linkFile)
            return Seal(preview with { Stop = ThroughLink(linkFile) });
        IReadOnlyList<string> Of(string kind, params string[] codes) => [.. lines.Where(l => l.Kind == kind && codes.Contains(l.Code)).Select(l => l.Name)];
        var differ = Of("pending", "differ");
        var folders = Of("pending", "folder");
        var gaps = lines.Where(l => l.Kind == "settings").ToList();
        var settingsFile = Path.Combine(folder, ".claude", "settings.json");
        var dll = PublishDll();
        return Seal(preview with
        {
            Stop = folders.Count > 0 ? $"파일이어야 할 자리에 폴더가 있습니다: {string.Join(", ", folders)}"
                : differ.Count > 0 ? "원본과 다른 파일이 있어 덮지 않습니다." : null,
            New = Of("pending", "missing"), Old = Of("pending", "old", "old-default"), Removed = Of("pending", "removed"), Differ = differ,
            Settings = !File.Exists(settingsFile) ? "new" : gaps.Any(g => g.Code == "unreadable") ? "unreadable" : gaps.Count > 0 ? "gaps" : "same",
            Gaps = [.. gaps.Where(g => g.Code != "unreadable").Select(g => $"{GapLabel(g.Code)} {g.Name}")],
            Mcp = preview.Mcp == "missing" ? "new" : preview.Mcp, McpDll = preview.Mcp == "missing" ? dll : null, NeedPublish = preview.Mcp == "missing" && dll is null,
            Target = ReadTargets().Contains(folder), Git = git, Ignore = ignore, NoPushGuard = !File.Exists(Path.Combine(folder, ".claude", "push_guard.local.txt")),
        });
    }

    private static string GapLabel(string code) => code switch { "missing-hook" => "빠진 훅", "changed-hook" => "바뀐 훅", "stale-hook" => "남은 훅", _ => "빠진 허용" };

    private static RepoPreviewJson Seal(RepoPreviewJson preview) => preview with
    {
        Seen = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(preview with { Seen = "" })))[..16],
    };

    /// <summary>그 폴더 .mcp.json에 있는 서버 항목의 상태 (<see cref="RepoPreviewJson"/>의 Mcp — 새로 만들지는 보지 않아 없으면 missing).</summary>
    public static string McpState(string folder, string server)
    {
        var file = Path.Combine(folder, ".mcp.json");
        if (!File.Exists(file)) return "missing";
        try
        {
            var text = File.ReadAllText(file);
            return JsonNode.Parse(text)?["mcpServers"]?[server] is not JsonObject ? "none" : text.Contains(Placeholder, StringComparison.Ordinal) ? "placeholder" : "same";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException) { return "unreadable"; } // ArgumentException = 겹친 키
    }

    /// <summary>규칙 파일이 들어가는 폴더. 여기나 쓸 파일이 링크(정션 · 심볼릭 링크)면 저장소 밖에 쓰게 된다.</summary>
    private static readonly string[] RuleFolders = [".claude", ".claude/commands", ".claude/scripts", ".claude/agents", ".claude/mistakes"];

    private static string ThroughLink(string name) => $"쓸 자리가 링크를 거칩니다 — 다른 폴더에 쓰게 되어 하지 않습니다: {name}";

    /// <summary>무시되지 않는 줄과, git이 답했는지 (<see cref="RepoPreviewJson"/>의 Git — 답하지 못했으면 줄은 비어 있다).</summary>
    private async Task<(string Git, IReadOnlyList<string> Lines)> MissingIgnoreAsync(string folder, CancellationToken ct)
    {
        var (exit, output) = await _run(new("git", ["-c", "core.fsmonitor=false", "-c", "core.quotepath=false", "-C", folder, "check-ignore", "--no-index", .. IgnoreLines.Select(l => l.Probe)]), ToolTimeout, ct);
        if (exit is not (0 or 1)) // 1 = 무시되는 것이 하나도 없음
        {
            for (var dir = new DirectoryInfo(folder); dir is not null; dir = dir.Parent)
                if (Path.Exists(Path.Combine(dir.FullName, ".git"))) return ("unknown", []);
            return ("none", []);
        }
        var ignored = output.Split('\n').Select(l => l.Trim()).ToHashSet(StringComparer.Ordinal);
        return ("ok", [.. IgnoreLines.Where(l => !ignored.Contains(l.Probe)).Select(l => l.Line)]);
    }

    private async Task<(int? Exit, IReadOnlyList<(string Kind, string Code, string Name)> Lines, string Output)> CompareAsync(string folder, bool apply, CancellationToken ct)
    {
        var powerShell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
        // SYNC_PROJECTFILES_MACHINE: '##SYNC|갈래|부호|이름' 줄과 UTF-8 출력
        var (exit, output) = await _run(new(powerShell, ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", Path.GetFullPath(Script), "-UnityProject", folder, .. apply ? ["-Apply"] : Array.Empty<string>()],
            new Dictionary<string, string> { ["SYNC_PROJECTFILES_MACHINE"] = "1" }), ToolTimeout, ct);
        var lines = output.Split('\n').Select(l => l.TrimEnd('\r').Split('|', 4)).Where(f => f is ["##SYNC", _, _, _]).Select(f => (f[1], f[2], f[3])).ToList();
        return (exit, lines, output);
    }

    /// <summary>스크립트가 끝에 말한 까닭 ('[오류] …' · '멈춤: …'), 없으면 마지막 줄.</summary>
    private static string LastLine(string output)
    {
        var lines = output.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("##SYNC|", StringComparison.Ordinal)).ToList();
        return lines.LastOrDefault(l => l.StartsWith("[오류]", StringComparison.Ordinal) || l.StartsWith("멈춤:", StringComparison.Ordinal)) ?? lines.LastOrDefault() ?? "출력이 없습니다";
    }

    // ---- 하기 ----

    /// <summary>
    /// 저장소 하나를 더한다. 한 번에 하나만 돌고, 시작하면 화면을 닫아도 끝까지 한다. 미리 본 것(seen)과 달라졌으면 아무것도 하지 않고 새 미리 보기를 돌려준다.
    /// </summary>
    /// <param name="hooks">이미 있는 settings.json에 빠진 훅 · 허용 줄을 더할지.</param>
    public async Task<(RepoAddedJson? Added, string? Error)> AddAsync(string? path, string? name, bool rules, bool hooks, string? seen)
    {
        if (!_one.Wait(0)) return (null, BusyError);
        try
        {
            var now = await PreviewAsync(path, name, rules);
            if (now.Stop is not null || now.NeedPublish || now.Seen != seen) return (new(false, [], now), null);
            var folder = WorkspaceStore.Resolve(path!.Trim())!;
            var steps = new List<RepoStepJson>();
            bool Did(string step, string state, string? note = null)
            {
                steps.Add(new(step, state, note));
                return state != "stop";
            }
            async Task<bool> RulesAsync()
            {
                if (now.New.Count + now.Old.Count + now.Removed.Count == 0) return Did("rules", "skip");
                var (exit, _, output) = await CompareAsync(folder, apply: true, CancellationToken.None);
                return exit == 0 ? Did("rules", "done") : Did("rules", "stop", LastLine(output));
            }
            async Task<bool> SettingsAsync()
            {
                if (now.Settings == "new") return Write("settings", Path.Combine(folder, ".claude", "settings.json"), () =>
                {
                    var example = File.ReadAllBytes(Example(".claude/settings.example.json"));
                    var missing = HookScript().Matches(Encoding.UTF8.GetString(example)).Select(m => m.Value).Distinct().Where(f => !File.Exists(Path.Combine(folder, f))).ToList();
                    return missing.Count == 0 ? example : throw new FileNotFoundException("훅이 부르는 스크립트가 없습니다 — " + string.Join(", ", missing));
                });
                if (now.Settings != "gaps" || !hooks) return Did("settings", "skip");
                var (exit, output) = await _run(new("python", ["-I", Path.GetFullPath(HookTool), folder]), ToolTimeout, CancellationToken.None);
                return exit == 0 && (output.Contains("[맞춤]", StringComparison.Ordinal) || output.Contains("[같음]", StringComparison.Ordinal))
                    ? Did("settings", "done") : Did("settings", "stop", LastLine(output));
            }
            bool Mcp() => now.McpDll is null ? Did("mcp", "skip") : Write("mcp", Path.Combine(folder, ".mcp.json"),
                () => Encoding.UTF8.GetBytes(File.ReadAllText(Example(".mcp.example.json")).Replace(Placeholder + "/" + McpDllName, now.McpDll, StringComparison.Ordinal)));
            bool Write(string step, string file, Func<byte[]> content)
            {
                try { WriteNew(file, content()); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Did(step, "stop", $"{Path.GetFileName(file)}을 만들지 못했습니다: {ex.Message}"); }
                return Did(step, "done");
            }
            bool Target() => now.Target ? Did("target", "skip") : AddTarget(folder) is { } error ? Did("target", "stop", error) : Did("target", "done");
            bool Workspace() => now.Workspace is not null ? Did("workspace", "skip")
                : Workspaces.Add(name, folder, rooms.All()) is { } error ? Did("workspace", "stop", error) : Did("workspace", "done");

            var ok = (!rules || await RulesAsync() && await SettingsAsync() && Mcp() && Target()) && Workspace();
            return (new(ok, steps, null), null);
        }
        finally { _one.Release(); }
    }

    /// <summary>훅 등록이 부르는 규칙 스크립트 (add_hooks.py와 같은 모양).</summary>
    [GeneratedRegex(@"\.claude/scripts/[A-Za-z0-9_]+\.py")]
    private static partial Regex HookScript();

    /// <summary>없을 때만 만든다 — 그 사이 생긴 파일은 덮지 않고 예외. 쓰다 끊겨도 반쯤 쓴 파일이 그 자리에 남지 않는다.</summary>
    private static void WriteNew(string path, byte[] content)
    {
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(temp, content);
            File.Move(temp, path);
        }
        finally { File.Delete(temp); }
    }

    // ---- 대상 목록 ----

    /// <summary>대상 목록의 폴더들. 파일이 없거나 못 읽으면 빈 모음 (못 읽으면 쓸 때 멈춘다).</summary>
    private HashSet<string> ReadTargets()
    {
        try { return ParseTargets(AtomicFile.ReadAllText(Targets) ?? ""); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>한 줄에 폴더 하나 — # 주석, 상대 경로는 목록 파일의 폴더 기준 (Sync-ProjectFiles.ps1 -All과 같은 규칙).</summary>
    private HashSet<string> ParseTargets(string text) =>
        text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#'))
            .Select(l => Path.TrimEndingDirectorySeparator(Path.GetFullPath(l, Path.GetDirectoryName(Path.GetFullPath(Targets))!)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private string? AddTarget(string folder)
    {
        try
        {
            var text = AtomicFile.ReadAllText(Targets) ?? "# Sync-ProjectFiles.ps1 -All 대상 (한 줄에 프로젝트 폴더 하나, # 주석)\n";
            if (ParseTargets(text).Contains(folder)) return null;
            var newLine = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            AtomicFile.WriteAllText(Targets, text + (text.Length == 0 || text.EndsWith('\n') ? "" : newLine) + folder + newLine);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return $"대상 목록({Targets})에 쓰지 못했습니다: {ex.Message}"; }
    }
}
