using HB.Chat;
using HB.Orchestration.Shared;

namespace HB.Chat.Tests;

/// <summary>세션 기록 자르기 — 줄 모양은 Claude Code 2.1.355 실측.</summary>
public sealed class TranscriptCutTests : IDisposable
{
    private const string Sid = "11111111-1111-1111-1111-111111111111";
    private const string NewSid = "22222222-2222-2222-2222-222222222222";
    private readonly string _dir = Directory.CreateTempSubdirectory("hbchat-cut-").FullName;
    private string Source => Path.Combine(_dir, Sid + ".jsonl");
    private string Target => Path.Combine(_dir, NewSid + ".jsonl");

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static string Row(string type, string rest = "") => $$"""{"type":"{{type}}","sessionId":"{{Sid}}","timestamp":"2026-12-26T01:00:00.000Z"{{rest}}}""";
    private static string Queue(string what) => Row("queue-operation", $$""","operation":"{{what}}" """);
    private static string Said(string text, string uuid, string rest = "") =>
        Row("user", $$""","uuid":"{{uuid}}"{{rest}},"message":{"role":"user","content":"{{text}}"}""");
    private static string Answer(string text) => Row("assistant", $$""","message":{"role":"assistant","content":[{"type":"text","text":"{{text}}"}]}""");

    private TranscriptCut.Point? Cut(params string[] lines)
    {
        File.WriteAllText(Source, string.Concat(lines.Select(l => l + "\n")));
        return TranscriptCut.Find(Source, new ChatTranscripts(() => Path.GetDirectoryName(_dir)!).Read(Sid)!.Entries);
    }

    /// <summary>잘라 옮긴 새 기록의 줄들.</summary>
    private string[] Kept(TranscriptCut.Point cut)
    {
        TranscriptCut.Copy(Source, cut.Offset, Sid, NewSid, Target);
        var lines = File.ReadAllLines(Target);
        Assert.Equal(cut.Kept, lines.Length);
        Assert.DoesNotContain(Sid, File.ReadAllText(Target));
        return lines;
    }

    [Fact]
    public void LastAnswer_IsCutFromItsQueueLines()
    {
        string[] first = [Queue("enqueue"), Queue("dequeue"), Said("하나", "u1"), Row("file-history-snapshot"), Answer("첫 답 가나다")];
        var cut = Cut([.. first, Row("last-prompt"), Queue("enqueue"), Queue("dequeue"), Row("mode"), Said("둘", "u2"), Row("attachment"), Answer("둘째 답")])!;
        Assert.Equal((10, "u2", 6, true), (cut.Line, cut.Uuid, cut.Kept, cut.HasTalk));
        Assert.Equal([.. first.Select(l => l.Replace(Sid, NewSid)), Row("last-prompt").Replace(Sid, NewSid)], Kept(cut));
    }

    [Fact]
    public void FirstAnswer_LeavesNoTalk()
    {
        var cut = Cut(Queue("enqueue"), Queue("dequeue"), Said("하나", "u1"), Answer("답"))!;
        Assert.Equal((3, 0, 0L, false), (cut.Line, cut.Kept, cut.Offset, cut.HasTalk));
    }

    /// <summary>명령은 앱이 붙인 줄(isMeta)이 명령 줄 앞에 온다. 도구 결과 줄도 type이 user다 — 되돌릴 말이 아니다.</summary>
    [Fact]
    public void Command_WithMetaLine_AndToolResults()
    {
        var cut = Cut(Said("하나", "u1"), Answer("답"), Queue("enqueue"), Queue("dequeue"),
            Said("<local-command-caveat>x</local-command-caveat>", "m", ""","isMeta":true"""), Said("<command-name>/review</command-name>", "u2"),
            Row("user", ""","uuid":"r","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"t","content":"ok"}]}"""), Answer("끝"))!;
        Assert.Equal((6, "u2", 2), (cut.Line, cut.Uuid, cut.Kept));
    }

    /// <summary>답 사이에 낀 작업 알림(앱이 넣은 user 줄)은 그 답에 딸린 것이라 사용자 말까지 간다.</summary>
    [Fact]
    public void TaskNotice_BelongsToTheAnswerBefore()
    {
        var cut = Cut(Said("하나", "u1"), Answer("답"), Queue("enqueue"), Queue("dequeue"), Said("둘", "u2"), Answer("띄웠어요"),
            Queue("enqueue"), Queue("dequeue"), Said("<task-notification>done</task-notification>", "n1", ""","origin":{"kind":"task-notification"}"""), Answer("끝났어요"))!;
        Assert.Equal(("u2", 2), (cut.Uuid, cut.Kept));
    }

    [Fact]
    public void Compact_IsCutFromBeforeItsBoundary_AndSummaryStaysForLaterAnswers()
    {
        string[] before = [Said("하나", "u1"), Answer("답")];
        string[] compact =
        [
            Queue("enqueue"), Queue("dequeue"), Row("mode"), Row("system", ""","subtype":"compact_boundary" """), Said("요약", "s", ""","isCompactSummary":true"""),
            Said("<local-command-caveat>x</local-command-caveat>", "m", ""","isMeta":true"""),
            Said("<command-name>/compact</command-name>\\n<command-message>compact</command-message>", "c1"), Said("<local-command-stdout>Compacted</local-command-stdout>", "c2"),
        ];
        var cut = Cut([.. before, .. compact])!;
        Assert.Equal(("c1", before.Length), (cut.Uuid, cut.Kept));

        var later = Cut([.. before, .. compact, Queue("enqueue"), Queue("dequeue"), Said("둘", "u2"), Answer("둘째")])!;
        Assert.Equal(("u2", before.Length + compact.Length), (later.Uuid, later.Kept));
    }

    [Fact]
    public void UserLineWithoutUuid_IsNotUndone() => Assert.Null(Cut(ChatApp.User("하나", 0), ChatApp.Conductor("답", 1)));

    /// <summary>마지막 말의 모양을 모르면 그 앞 말로 넘어가지 않는다 — 두 답을 함께 걷어내게 된다. 도는 턴에 끼어든 말만 건너뛴다.</summary>
    [Fact]
    public void LastWordsOfAnUnknownShape_AreNotSkipped()
    {
        Assert.Null(Cut(Said("하나", "u1"), Answer("답"), ChatApp.User("둘", 2), Answer("둘째 답")));
        var steered = Row("attachment", ""","uuid":"a1","attachment":{"type":"queued_command","prompt":"끼어듦","commandMode":"prompt"}""");
        Assert.Equal("u2", Cut(Said("하나", "u1"), Answer("답"), Said("둘", "u2"), steered, Answer("둘째 답"))!.Uuid);
    }

    /// <summary>1MB씩 옮긴다 — 세션 ID가 덩어리 경계에 걸려도 바뀐다.</summary>
    [Fact]
    public void Copy_ReplacesIdsAcrossChunks()
    {
        var idAt = Answer("").IndexOf("\"sessionId\"", StringComparison.Ordinal);
        foreach (var shift in new[] { 1, 20, 40, 55 })
        {
            // 첫 줄 길이를 맞춰 둘째 줄의 "sessionId":"…"가 1MB 자리를 가로지르게 한다
            var pad = (1 << 20) - shift - idAt - Answer("").Length - 1;
            var text = Answer(new string('a', pad)) + "\n" + Answer("b") + "\n" + Answer(new string('c', 3 << 20)) + "\n";
            File.WriteAllText(Source, text);
            File.Delete(Target);
            TranscriptCut.Copy(Source, new FileInfo(Source).Length, Sid, NewSid, Target);
            Assert.True(text.Replace(Sid, NewSid) == File.ReadAllText(Target), $"shift {shift}");
        }
    }

    [Fact]
    public void Copy_WithoutSessionIds_FailsAndLeavesNothing()
    {
        File.WriteAllText(Source, ChatApp.User("하나", 0) + "\n");
        Assert.Throws<InvalidDataException>(() => TranscriptCut.Copy(Source, new FileInfo(Source).Length, Sid, NewSid, Target));
        Assert.False(File.Exists(Target));
    }

    [Fact]
    public void Copy_OntoAnExistingFile_LeavesItAlone()
    {
        File.WriteAllText(Source, Answer("a") + "\n");
        File.WriteAllText(Target, "남의 것");
        Assert.Throws<IOException>(() => TranscriptCut.Copy(Source, new FileInfo(Source).Length, Sid, NewSid, Target));
        Assert.Equal("남의 것", File.ReadAllText(Target));
    }
}
