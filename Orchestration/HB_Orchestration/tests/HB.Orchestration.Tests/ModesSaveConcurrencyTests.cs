using System.Collections;
using HB.Orchestration.Dashboard;
using Microsoft.Extensions.Options;

namespace HB.Orchestration.Tests;

public sealed class ModesSaveConcurrencyTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("hb-modes-save-").FullName;
    private ModesConfigService Service() => new(Options.Create(new DashboardOptions { McpConfigDir = _dir }), _ => null);

    public ModesSaveConcurrencyTests()
    {
        File.WriteAllText(Path.Combine(_dir, "modes.json"), """
            {"Roles":{"r":{"Prompt":"review"}},"Modes":{"m":{"Steps":[{"Role":"r","Agent":"a"}],"Return":"Last"}}}
            """);
        File.WriteAllText(Path.Combine(_dir, "appsettings.json"), """
            {"Orchestration":{"Providers":{"p":{"Type":"openai-compatible"}},"Agents":[{"Name":"a","Provider":"p","Model":"model"}],"Pricing":{"KrwPerUsd":1400}}}
            """);
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private sealed class BlockingList<T>(T item, ManualResetEventSlim entered, ManualResetEventSlim release) : IReadOnlyList<T>
    {
        public int Count => 1;
        public T this[int i] => i == 0 ? item : throw new IndexOutOfRangeException();
        public IEnumerator<T> GetEnumerator()
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("저장 테스트 대기 초과");
            yield return item;
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Concurrent_mode_or_agent_saves_reject_the_stale_request(bool agents)
    {
        var first = Service();
        var second = Service(); // 다른 서비스 인스턴스도 같은 파일을 보호한다.
        var snap = first.Load();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var secondStarted = new ManualResetEventSlim();
        // 첫 저장은 늘 에이전트 저장(줄 목록을 읽다 멈출 수 있는 진입점). 둘째도 에이전트 저장(true) 또는 편집기의 모드 저장(false).
        var firstTask = Task.Factory.StartNew(() =>
            first.SaveAgents(snap.SettingsStamp, snap.Stamp, new BlockingList<AgentEdit>(
                new("a", "renamed", "p", "model", "", true, false), entered, release)),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Task<SaveResult>? secondTask = null;
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            secondTask = Task.Factory.StartNew(() =>
            {
                secondStarted.Set();
                return agents
                    ? second.SaveAgents(snap.SettingsStamp, snap.Stamp, [new("a", "other", "p", "model", "", true, false)])
                    : second.SaveMode(snap.Stamp, "m", "m", """{"Steps":[{"Role":"r","Agent":"a"}],"Return":"All"}""");
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Assert.True(secondStarted.Wait(TimeSpan.FromSeconds(5)));
            // 첫 저장이 스냅샷 검사를 끝낸 채 멈췄다. 다른 진입점이 먼저 저장하면 안 된다.
            Assert.NotSame(secondTask, await Task.WhenAny(secondTask, Task.Delay(200)));
        }
        finally
        {
            release.Set();
            await firstTask;
            if (secondTask is not null) await secondTask;
        }
        Assert.True((await firstTask).Ok);
        Assert.False((await secondTask!).Ok);
        // 백업은 쓸 때마다 하나: 이름 변경(첫 저장)이 두 파일에 한 번씩 썼고 둘째는 쓰지 않았다.
        Assert.Single(Directory.GetFiles(Path.Combine(_dir, "settings-backup")));
        Assert.Single(Directory.GetFiles(Path.Combine(_dir, "modes-backup")));
        var final = first.Load();
        Assert.Equal("renamed", final.Typed.Modes["m"].Steps[0].Agent);
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Content_change_with_same_size_and_timestamp_is_rejected(bool settings)
    {
        var service = Service();
        var before = service.Load();
        var path = Path.Combine(_dir, settings ? "appsettings.json" : "modes.json");
        var timestamp = File.GetLastWriteTimeUtc(path);
        var original = File.ReadAllText(path);
        var changed = settings ? original.Replace("1400", "1500") : original.Replace("review", "Review");
        Assert.Equal(original.Length, changed.Length);
        File.WriteAllText(path, changed);
        File.SetLastWriteTimeUtc(path, timestamp);
        var result = settings
            ? service.SaveAgents(before.SettingsStamp, before.Stamp, [new("a", "a", "p", "model2", "", true, false)])
            : service.SaveMode(before.Stamp, "m", "m", """{"Steps":[{"Role":"r","Agent":"a"}]}""");
        Assert.False(result.Ok);
        Assert.Equal(changed, File.ReadAllText(path));
    }

    [Fact]
    public void Max_effort_on_api_provider_is_rejected_on_save()
    {
        var service = Service();
        var snap = service.Load();
        var original = File.ReadAllText(Path.Combine(_dir, "appsettings.json"));

        var result = service.SaveAgents(snap.SettingsStamp, snap.Stamp, [new("a", "a", "p", "model", "", true, false, ReasoningEffort: "max")]);

        Assert.False(result.Ok);
        Assert.Contains(result.Errors, e => e.Contains("max는 codex-cli 에이전트만"));
        Assert.Equal(original, File.ReadAllText(Path.Combine(_dir, "appsettings.json")));
    }

    [Fact]
    public void Rapid_saves_keep_distinct_backups()
    {
        var service = Service();
        SaveResult SaveModel(string model)
        {
            var snap = service.Load();
            return service.SaveAgents(snap.SettingsStamp, snap.Stamp, [new("a", "a", "p", model, "", true, false)]);
        }
        var original = File.ReadAllText(Path.Combine(_dir, "appsettings.json"));
        Assert.True(SaveModel("model2").Ok);
        var intermediate = File.ReadAllText(Path.Combine(_dir, "appsettings.json"));
        Assert.True(SaveModel("model3").Ok);
        var backups = Directory.GetFiles(Path.Combine(_dir, "settings-backup"), "*.json");
        Assert.Equal(2, backups.Length);
        var texts = backups.Select(File.ReadAllText).ToArray();
        Assert.Contains(original, texts);
        Assert.Contains(intermediate, texts);
    }
}
