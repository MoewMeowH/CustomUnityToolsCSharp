using HB.Chat;

namespace HB.Chat.Tests;

/// <summary>있는 방을 하위 방으로 넣고 빼기: 저장 값 · 못 하는 까닭 · 이름 찾기 · 카드 · 목록 도구.</summary>
public sealed partial class RoomRelayTests
{
    private Room Plain(string? title, PermissionLevel level = PermissionLevel.Command) => _store.Create("ws", level, "opus", title);

    private bool IsSubOf(Room room, Room lead) => _store.Get(room.Id) is { IsSub: true } r && r.Lead == lead.Id;

    /// <summary>넣으면 관계 · 이름 · 묻기를 맞추고 앞 보고를 버리고, 빼면 보통 방으로 — 나머지 설정과 세션은 그대로.</summary>
    [Fact]
    public void Link_ThenUnlink_ChangesOnlyRelation()
    {
        var lead = Lead();
        var room = Plain(null);
        _store.Update(lead.Id, r => r with { AskRunMode = true });
        _store.Update(room.Id, r => r with { McpExtra = ["aimem"], Report = new("old", RoomReportKind.Done, "딴 때 보고", DateTimeOffset.Now) });
        Assert.Null(_hub.Link(lead.Id, room.Id));
        var linked = new RoomStore(RoomsFile).Get(room.Id)!;
        Assert.Equal((true, lead.Id, null, true, null), (linked.IsSub, linked.Lead, linked.Title, linked.AskRunMode, linked.Report)); // 말도 이름도 없는 방은 "새 방"으로 굳히지 않는다
        Assert.Equal((room.SessionId, "aimem"), (linked.SessionId, Assert.Single(linked.McpExtra!)));
        Assert.Contains("이미", _hub.Link(lead.Id, room.Id));

        Assert.Null(_hub.SaveReport(room.Id, RoomReportKind.Done, "전하지 않은 보고"));
        Assert.Null(_hub.Unlink(lead.Id, room.Id));
        var back = new RoomStore(RoomsFile).Get(room.Id)!;
        Assert.Equal((false, null, null, true, null), (back.IsSub, back.Lead, back.Report, back.AskRunMode, back.Title));
        Assert.NotNull(_hub.DeliverReports(lead.Id, force: true));
        Assert.Contains("딸린 하위 방이 아닙니다", _hub.Unlink(lead.Id, room.Id));
    }

    [Fact]
    public void Link_Refuses_WhatCannotBeSub()
    {
        var lead = Lead();
        var room = Plain("쓰던 방");
        string? Not(Room to) => _hub.Link(lead.Id, to.Id);
        Assert.Contains("자기 자신", Not(lead));
        Assert.Contains("높습니다", Not(Plain("앱 방", PermissionLevel.App)));
        Assert.Contains("Codex", Not(_store.Create("ws", PermissionLevel.Command, "", "코덱스", shape: r => r with { Engine = RoomEngines.Codex })));
        _store.Update(room.Id, r => r with { DeletedAt = DateTimeOffset.Now });
        Assert.Contains("휴지통", Not(room));
        _store.Update(room.Id, r => r with { DeletedAt = null });

        // 총괄이 될 수 없는 방: 하위 방 · Codex 방 · 휴지통
        var (otherLead, taken) = (Plain("다른 총괄"), Plain("남의 하위"));
        Assert.Null(_hub.Link(otherLead.Id, taken.Id));
        Assert.Contains("하위 방에는", _hub.Link(taken.Id, room.Id));
        Assert.Contains("하위 방을 둔 방", Not(otherLead));
        Assert.Contains("다른 총괄 방", Not(taken));

        // 하위 방이 휴지통에 있어도 총괄은 총괄 — 되살리면 하위의 하위가 된다
        _store.Update(taken.Id, r => r with { DeletedAt = DateTimeOffset.Now });
        Assert.Contains("하위 방을 둔 방", Not(otherLead));
        _store.Update(taken.Id, r => r with { DeletedAt = null });

        // 총괄이 휴지통에 있거나 지워졌으면 옮길 수 있다
        _store.Update(otherLead.Id, r => r with { DeletedAt = DateTimeOffset.Now });
        Assert.Contains("휴지통", _hub.Link(otherLead.Id, room.Id));
        Assert.Null(Not(taken));
        Assert.True(IsSubOf(taken, lead));
        Assert.Null(_hub.Link(lead.Id, room.Id));
        _store.RemoveWhere(r => r.Id == lead.Id);
        Assert.Null(_hub.Link(Lead().Id, room.Id));
    }

    /// <summary>두 방이 동시에 서로를 넣어도 한쪽만 된다.</summary>
    [Fact]
    public async Task Link_BothWaysAtOnce_OnlyOneWins()
    {
        for (var i = 0; i < 20; i++)
        {
            var (a, b) = (Plain("가"), Plain("나"));
            var results = await Task.WhenAll(Task.Run(() => _hub.Link(a.Id, b.Id)), Task.Run(() => _hub.Link(b.Id, a.Id)));
            Assert.Single(results, r => r is null);
            Assert.NotEqual(IsSubOf(b, a), IsSubOf(a, b));
        }
    }

    /// <summary>이름 없이 쓰던 방은 목록에 보이던 제목(첫 말)으로 굳힌다.</summary>
    [Fact]
    public async Task Link_KeepsShownTitle()
    {
        var room = Plain(null);
        var folder = Directory.CreateDirectory(Path.Combine(_dir, "projects", "p")).FullName;
        await File.WriteAllTextAsync(Path.Combine(folder, room.SessionId + ".jsonl"),
            $$"""{"type":"user","uuid":"u1","sessionId":"{{room.SessionId}}","timestamp":"2026-12-25T00:00:00Z","message":{"role":"user","content":"첫 말 제목"} }""" + "\n");
        Assert.Null(_hub.Link(Lead().Id, room.Id));
        Assert.Equal("첫 말 제목", _store.Get(room.Id)!.Title);
    }

    /// <summary>새 하위 방을 저장하는 사이 그 총괄 방이 다른 방의 하위로 들어가지 못한다 (하위의 하위가 생기지 않게).</summary>
    [Fact]
    public async Task SaveSub_KeepsLeadFromBecomingSub()
    {
        var (lead, top) = (Lead(), Plain("위 총괄"));
        Task<string?>? link = null;
        var sub = _hub.SaveSub(lead.Id, () =>
        {
            link = Task.Run(() => _hub.Link(top.Id, lead.Id));
            Assert.False(link.Wait(300));
            return Sub(lead, "새 하위");
        });
        Assert.Contains("하위 방을 둔 방", await link!);
        Assert.True(IsSubOf(sub, lead));
        Assert.False(_store.Get(lead.Id)!.IsSub);
    }

    /// <summary>/clear로 새 방을 만든 바로 뒤, 관계를 옮기기 전에 넣거나 빼도 새 방이 옛 방의 지금 자리를 그대로 잇는다.</summary>
    [Fact]
    public void MoveRelation_TakesPlaceOfNow()
    {
        var (lead, old) = (Lead(), Plain("쓰던 방"));
        _store.Update(lead.Id, r => r with { AskRunMode = true });
        Room Clear(Room from) => _store.Create("ws", from.Level, "opus", null, shape: r => SlashCommands.CarryOver(r, from));

        var fresh = Clear(old);
        Assert.Null(_hub.Link(lead.Id, old.Id));
        _hub.MoveRelation(old.Id, fresh.Id);
        var moved = _store.Get(fresh.Id)!;
        Assert.Equal((RoomRole.Sub, lead.Id, true), (moved.Role, moved.Lead, moved.AskRunMode));
        Assert.Null(_store.Get(old.Id)!.Lead);

        var next = Clear(moved);
        Assert.Null(_hub.Unlink(lead.Id, moved.Id));
        _hub.MoveRelation(moved.Id, next.Id);
        Assert.Equal((false, null), (_store.Get(next.Id)!.IsSub, _store.Get(next.Id)!.Lead));
    }

    /// <summary>중지한 적 있는 보통 방도 첫 하위 방이 붙으면 보고에 깨어난다. 하위 방이 있는 채 중지한 것은 하나 더 붙어도 그대로.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FirstSub_ReleasesOldStop(bool link)
    {
        var lead = Lead();
        var ch = _hub.Subscribe(lead.Id);
        async Task StopTurn()
        {
            _hub.Send(lead.Id, "approve please");
            await Until(ch, e => e.Kind == "approval");
            _hub.Stop(lead.Id);
            await Until(ch, e => e.Kind == "idle");
        }
        Room Add(string title)
        {
            if (!link) return _hub.SaveSub(lead.Id, () => Sub(lead, title));
            var room = Plain(title);
            Assert.Null(_hub.Link(lead.Id, room.Id));
            return room;
        }

        await StopTurn();
        var first = Add("첫 하위");
        Assert.Null(_hub.SaveReport(first.Id, RoomReportKind.Done, "끝"));
        _hub.DeliverFor(first.Id);
        await Until(ch, e => e.Kind == "start");
        await Until(ch, e => e.Kind == "idle");

        await StopTurn();
        var second = Add("둘째 하위");
        Assert.Null(_hub.SaveReport(second.Id, RoomReportKind.Done, "끝"));
        _hub.DeliverFor(second.Id);
        await StaysIdle(lead.Id, ch);
    }

    /// <summary>답하는 중이거나 백그라운드 작업이 도는 방은 넣지도 빼지도 않는다.</summary>
    [Fact]
    public async Task LinkAndUnlink_WaitForRunningWork()
    {
        var lead = Lead();
        var room = Plain("도는 방");
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "approve please");
        var card = (await Until(ch, e => e.Kind == "approval")).Approval!;
        Assert.Contains("답하는 중", _hub.Link(lead.Id, room.Id));
        _hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null);
        await Until(ch, e => e.Kind == "idle");
        Assert.Null(_hub.Link(lead.Id, room.Id));
        _hub.Send(room.Id, "bghang");
        await Until(ch, e => e.Kind == "idle");
        Assert.Contains("백그라운드", _hub.Unlink(lead.Id, room.Id));
        _hub.Stop(room.Id);
        await WaitUntil(() => !_hub.HasRestingTasks(room.Id));
        Assert.Null(_hub.Unlink(lead.Id, room.Id));
    }

    private static async Task WaitUntil(Func<bool> done)
    {
        for (var i = 0; i < 150 && !done(); i++) await Task.Delay(100);
        Assert.True(done());
    }

    /// <summary>이름은 똑같은 제목 → 제목에 든 것 차례로 하나일 때만. 뺄 때는 이 방의 하위 방에서만 찾는다.</summary>
    [Fact]
    public void FindLink_NeedsExactlyOne()
    {
        var lead = Lead();
        var (ui, uiTest, api) = (Plain("UI 방"), Plain("UI 방 시험"), Plain("서버 방"));
        string? Found(string name, bool add = true) => _hub.FindLink(lead.Id, name, add)?.Room.Id;
        Assert.Equal(ui.Id, Found(" ui 방 "));
        Assert.Equal(uiTest.Id, Found("시험"));
        Assert.Equal(api.Id, Found(api.Id));
        Assert.Null(Found("UI"));
        Assert.Null(Found("없는 방"));
        Assert.Null(Found(" "));
        Assert.Null(Found("총괄")); // 자기 자신
        Assert.Null(Found("서버", add: false));
        Assert.Null(_hub.Link(lead.Id, api.Id));
        Assert.Equal(api.Id, Found("서버", add: false));
        Assert.Contains("이미", _hub.FindLink(lead.Id, "서버", add: true)!.WhyNot);
        _store.Update(uiTest.Id, r => r with { DeletedAt = DateTimeOffset.Now });
        Assert.Equal(ui.Id, Found("UI"));
    }

    /// <summary>카드에 그 방이 보이고, 허용한 방 · 방향으로 한 번만. 거절 · 못 찾음에는 카드도 표도 없고 다른 방 이름이 글에 없다.</summary>
    [Fact]
    public async Task Link_Card_ThenOnceForThatRoom()
    {
        var lead = _store.Create("ws", PermissionLevel.App, "opus", "총괄");
        _store.Update(lead.Id, r => r with { AskRunMode = true });
        var room = Plain("비밀 계획 방");
        Plain("비밀 회의 방");
        _store.Update(room.Id, r => r with { McpExtra = ["aimem"] });
        var tools = Tools(_terminals.Tokens.Issue(lead.Id));
        var ch = _hub.Subscribe(lead.Id);
        async Task<ApprovalView> Ask(string prompt)
        {
            _hub.Send(lead.Id, prompt);
            return (await Until(ch, e => e.Kind == "approval")).Approval!;
        }

        _hub.Send(lead.Id, "roomlink add 비밀");
        var refused = (await Until(ch, e => e.Kind == "end")).Text!;
        Assert.Contains("하나로 찾지 못했습니다", refused);
        Assert.DoesNotContain("계획", refused);
        _hub.Send(lead.Id, "roomlink add 그런방없음");
        Assert.Equal(refused, (await Until(ch, e => e.Kind == "end")).Text);

        var card = await Ask("roomlink add 비밀 계획");
        Assert.Equal(ToolGate.RoomLinkCardTool, card.Tool);
        Assert.StartsWith($"비밀 계획 방 ({room.Id})\n작업 폴더 ws · 권한 ", card.Summary);
        Assert.Contains("외부 요청 전에 묻게 되고, 빼도 그대로입니다", card.Description);
        Assert.Contains("그 방에만 켜진 것: aimem", card.Description);
        Assert.False(card.TurnAllow);
        _hub.Decide(lead.Id, card.Id, ApprovalChoice.Deny, "나중에");
        Assert.Contains("나중에", (await Until(ch, e => e.Kind == "end")).Text);
        Assert.Contains("허용되지 않은", tools.Link("add", room.Id));

        card = await Ask("roomlink add 비밀 계획");
        _hub.Decide(lead.Id, card.Id, ApprovalChoice.Allow, null);
        await Until(ch, e => e.Kind == "end");
        Assert.Contains("허용되지 않은", tools.Link("remove", room.Id));
        Assert.StartsWith("넣었음", tools.Link("add", room.Id));
        Assert.True(IsSubOf(room, lead));
        Assert.Contains("허용되지 않은", tools.Link("add", room.Id));

        _hub.SaveReport(room.Id, RoomReportKind.Done, "보고");
        card = await Ask("roomlink remove 계획");
        Assert.Equal(ToolGate.RoomUnlinkCardTool, card.Tool);
        Assert.Contains("빼면 전해지지 않습니다", card.Description);
        _hub.Decide(lead.Id, card.Id, ApprovalChoice.Allow, null);
        await Until(ch, e => e.Kind == "end");
        // 답한 뒤 관계가 바뀌면 도구가 다시 보고 멈춘다
        Assert.Null(_hub.Unlink(lead.Id, room.Id));
        Assert.StartsWith("[실패]", tools.Link("remove", room.Id));
        await Until(ch, e => e.Kind == "idle");
    }

    /// <summary>제목 일부로 짚은 방을 넣을 수 없으면, 지휘자에게는 못 찾은 것과 같은 글을 주고 까닭은 사용자 화면 · 기록에만 남긴다. id나 전체 제목이면 까닭을 준다.</summary>
    [Fact]
    public async Task Link_PartOfName_DoesNotTellWhichRoom()
    {
        var lead = _store.Create("ws", PermissionLevel.App, "opus", "총괄");
        var taken = Sub(Plain("남의 총괄"), "비밀 계획 방");
        var ch = _hub.Subscribe(lead.Id);
        async Task<(string Answer, string? Shown)> Ask(string prompt)
        {
            string? shown = null;
            _hub.Send(lead.Id, prompt);
            var end = await Until(ch, e => { if (e.Kind == "denied") shown = e.Text; return e.Kind == "end"; });
            return (end.Text!, shown);
        }

        var none = await Ask("roomlink add 그런방없음");
        Assert.Null(none.Shown);
        var part = await Ask("roomlink add 비밀 계");
        Assert.Equal(none.Answer, part.Answer);
        Assert.Contains("비밀 계획 방", part.Shown);
        Assert.Contains("다른 총괄 방에 딸린", part.Shown);
        foreach (var exact in new[] { "비밀 계획 방", taken.Id })
        {
            var told = await Ask("roomlink add " + exact);
            Assert.Contains("다른 총괄 방에 딸린", told.Answer);
            Assert.Null(told.Shown);
        }
    }

    [Fact]
    public void LinkTool_RefusesOutsideRoom_AndUnknownAction()
    {
        Assert.StartsWith("[거절]", Tools("bad-token").Link("add", "x"));
        Assert.StartsWith("[거절]", Tools("bad-token").Subs());
        Assert.Contains("add · remove", Tools(_terminals.Tokens.Issue(Lead().Id)).Link("move", "x"));
    }

    /// <summary>목록 도구: 이 방의 하위 방만, 상태 · 브랜치 · 보고와 함께.</summary>
    [Fact]
    public void Subs_ListsOwnRoomsOnly()
    {
        var lead = Lead();
        var tools = Tools(_terminals.Tokens.Issue(lead.Id));
        Assert.Contains("하위 방이 없습니다", tools.Subs());
        var fresh = Sub(lead, "새 하위\n둘째 줄");
        var used = Sub(lead, "쓰던 하위");
        Sub(Lead(), "남의 하위");
        Plain("관계없는 방");
        _store.Update(used.Id, r => r with { LastRunAt = DateTimeOffset.Now, Worktree = new WorktreeRef("w", @"C:\wt", null, "hbchat/w", "c", @"C:\repo", @"C:\repo\.git") });
        _hub.SaveReport(used.Id, RoomReportKind.Blocked, "막힌 까닭 전문");
        var lines = tools.Subs().Split('\n');
        Assert.Equal(3, lines.Length);
        Assert.Contains("하위 방 2개", lines[0]);
        Assert.StartsWith($"- '새 하위 둘째 줄' (방 id {fresh.Id}) · 아직 첫 말을 받지 않음 · 작업 폴더 ws", lines[1]);
        Assert.EndsWith("보고 없음", lines[1]);
        Assert.Contains("쉬는 중", lines[2]);
        Assert.Contains("브랜치 hbchat/w · 마지막 보고 막힘", lines[2]);
        Assert.EndsWith("(아직 전하지 않음)", lines[2]);
        Assert.DoesNotContain("전문", lines[2]);
    }
}
