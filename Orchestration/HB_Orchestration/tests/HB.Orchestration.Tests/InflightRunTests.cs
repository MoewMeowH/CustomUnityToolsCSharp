using HB.Orchestration.Agents;
using HB.Orchestration.Agents.Work;
using HB.Orchestration.Shared;
using HB.Orchestration.Tests.Fakes;

namespace HB.Orchestration.Tests;

/// <summary>모델을 부르고 있지 않은 사이(재시도 대기 · 작업 준비와 마무리)에도 배포 확인(--inflight)이 도는 실행을 본다.</summary>
public sealed class InflightRunTests
{
    private const string RetryModes = """
        {
          "Roles": { "R": { "Prompt": "역할 R", "UseGuidelines": false } },
          "Modes": {
            "seq":  { "Steps": [ { "Role": "R", "Agent": "a1" } ] },
            "work": { "Work": true, "Steps": [ { "Role": "R", "Agent": "w1" } ] }
          }
        }
        """;

    private static int Report(ModeRunnerHarness h, TextWriter? output = null) =>
        InflightReport.Run([InflightReport.Flag, h.LogPath], output ?? TextWriter.Null, TextWriter.Null);

    [Fact]
    public async Task Run_is_visible_while_waiting_to_retry_and_gone_after()
    {
        using var h = new ModeRunnerHarness(RetryModes);
        h.Options.Agents[0].MaxAttempts = 2;
        h.Client.Script = [ScriptedChatClient.Throw(FakeError.Status(503)), ScriptedChatClient.Reply("응답")];
        var output = new StringWriter();
        int? waiting = null;
        h.OnRetryWait = () => waiting = Report(h, output);

        await h.Run("seq");

        Assert.Equal(3, waiting);
        Assert.Contains("[도는 실행] seq", output.ToString());
        Assert.Equal(0, Report(h));
        Assert.Empty(Directory.GetFiles(InflightLog.FolderFor(h.LogPath)));
        Assert.DoesNotContain(h.Records(), r => r.ErrorKind == InflightLog.LostKind);
    }

    [Fact]
    public async Task Work_run_is_visible_before_its_call_starts()
    {
        ModeRunnerHarness? h = null;
        int? preparing = null;
        using var made = h = new ModeRunnerHarness(RetryModes, withWorkAgent: true, work: new WorkRun(Path.GetTempPath(), () => { preparing = Report(h!); return null; }));

        await h.Run("work");

        Assert.Equal(3, preparing);
        Assert.Equal(0, Report(h));
    }

    [Fact]
    public async Task Marker_of_a_dead_run_is_ignored_and_swept_without_a_lost_record()
    {
        using var h = new ModeRunnerHarness(RetryModes);
        InflightLog.BeginRun("seq", "run_mode", h.LogPath, out var error);
        Assert.Null(error);
        Assert.Equal(3, Report(h));
        Assert.Equal(0, InflightReport.Run([InflightReport.Flag, h.LogPath], TextWriter.Null, TextWriter.Null, (_, _) => false));

        Assert.Equal(0, await InflightLog.SweepAsync(h.LogPath, (_, _) => false));

        Assert.Empty(Directory.GetFiles(InflightLog.FolderFor(h.LogPath)));
        Assert.Empty(h.Records());
    }
}
