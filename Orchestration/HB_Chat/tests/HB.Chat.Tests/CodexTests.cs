using HB.Chat;

namespace HB.Chat.Tests;

/// <summary>Codex 모델 목록 · 켤 작업 폴더 설정 · 스레드 세션 기록 찾기.</summary>
public sealed class CodexTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hbchat-codex-" + Guid.NewGuid().ToString("N"));
    private readonly CodexSettings _settings;
    private readonly ChatOptions _options;

    public CodexTests()
    {
        Directory.CreateDirectory(_dir);
        _options = new ChatOptions { Workspaces = new(StringComparer.OrdinalIgnoreCase) { ["ws"] = Path.Combine(_dir, "ws") } };
        _settings = new CodexSettings(() => Path.Combine(_dir, "data"), _options.WorkspacePath); // 앱과 같이 경로에 묶음
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Theory]
    [InlineData("{ broken")]
    [InlineData("""{"workspaces":3}""")]
    public void Settings_UnreadableFile_IsNotOverwritten(string text)
    {
        Assert.Null(_settings.LoadError);
        _settings.Save(["ws"]);
        Assert.Null(_settings.LoadError);
        var file = Path.Combine(_dir, "data", "codex.json");
        File.WriteAllText(file, text);
        Assert.NotNull(_settings.LoadError);
        Assert.False(_settings.Allowed("ws"));
        Assert.Contains("codex.json", Assert.ThrowsAny<IOException>(() => _settings.Save([])).Message);
        Assert.Equal(text, File.ReadAllText(file));
    }

    [Fact]
    public void Models_ReadsVisibleListByPriority_Settings_SaveAndAllow()
    {
        var cache = Path.Combine(_dir, "models_cache.json");
        File.WriteAllText(cache, """
            {"models":[
              {"slug":"b","display_name":"B","priority":9,"visibility":"list","default_reasoning_level":"medium","supported_reasoning_levels":[{"effort":"low"},{"effort":"high"}]},
              {"slug":"hidden","priority":1,"visibility":"hide"},
              {"slug":"a","display_name":"A","priority":5,"visibility":"list"}]}
            """);
        var models = CodexModels.Available(cache);
        Assert.Equal(["a", "b"], models.Select(m => m.Slug));
        Assert.Equal(["low", "high"], models[1].Efforts);
        Assert.Empty(CodexModels.Available(Path.Combine(_dir, "none.json")));

        Assert.Empty(_settings.Workspaces());
        Assert.False(_settings.Allowed("ws"));
        _settings.Save(["WS", "ws"]);
        Assert.True(_settings.Allowed("ws"));
        Assert.Single(_settings.Workspaces());

        // 같은 이름이 다른 경로로 바뀌면 다시 고르기 전까지 꺼짐 (59063d4106 C5 · Codex 리뷰)
        _options.Workspaces["ws"] = Path.Combine(_dir, "ws2");
        Assert.False(_settings.Allowed("ws"));
        Assert.Empty(_settings.Workspaces());
        _settings.Save(["ws"]);
        Assert.True(_settings.Allowed("ws"));
    }

    [Theory]
    [InlineData("gpt-test", "low", null)]
    [InlineData("gpt-test", null, null)]
    [InlineData("gpt-test", "high", "gpt-test이 받지 않습니다")] // 값은 맞지만 이 모델은 low · medium만
    [InlineData("gpt-test", "huge", "추론 강도 'huge'")]
    [InlineData("", "high", null)] // 모델을 모르면 전체 강도
    [InlineData("", "huge", "Codex 기본 모델이 받지 않습니다")]
    [InlineData("nope", "low", "목록에 없습니다")]
    public void Models_Check_KnownModelAndItsEfforts(string model, string? effort, string? expected)
    {
        var error = CodexModels.Check(model, effort, [new("gpt-test", "GPT Test", "medium", ["low", "medium"])]);
        if (expected is null) Assert.Null(error);
        else Assert.Contains(expected, error);
    }

    [Theory]
    [InlineData("01a1872c-63ab-74e1-a6c9-d572c3ed738d", true, true)]
    [InlineData("01a1872c-0000-0000-0000-000000000000", true, false)]
    [InlineData("../x", true, null)]
    [InlineData("01a1872c-63ab-74e1-a6c9-d572c3ed738d", false, null)]
    public void RolloutExists_FindsThreadFileUnderSessions(string thread, bool withSessions, bool? expected)
    {
        var home = Path.Combine(_dir, "home-" + Guid.NewGuid().ToString("N")[..6]);
        if (withSessions)
        {
            var day = Directory.CreateDirectory(Path.Combine(home, "sessions", "2026", "10", "29")).FullName;
            File.WriteAllText(Path.Combine(day, "rollout-2026-10-29T18-40-33-01a1872c-63ab-74e1-a6c9-d572c3ed738d.jsonl"), "{}\n");
        }
        Assert.Equal(expected, CodexThreads.RolloutExists(home, thread));
    }
}
