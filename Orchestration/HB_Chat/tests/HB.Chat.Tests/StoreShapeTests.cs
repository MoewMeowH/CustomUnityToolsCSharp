using System.Text.Json.Nodes;
using HB.Chat;

namespace HB.Chat.Tests;

/// <summary>
/// 저장 파일의 모양 지키기: 지금까지 쓰던 모양의 파일을 읽어 같은 내용을 다시 저장하면 글자까지 같아야 한다 — 옛 앱으로 돌아가도 읽히게.
/// 자료는 지어낸 값이다.
/// </summary>
public sealed class StoreShapeTests : IDisposable
{
    private const string RoomId = "0123456789ab";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hbchat-shape-" + Guid.NewGuid().ToString("N"));

    public StoreShapeTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    /// <summary>옛 파일을 두고 act로 다시 저장하게 한 뒤 글자가 같은지 (다시 저장됐는지도 본다).</summary>
    private void SameAfterSave(string name, string old, Action<string> act, string? expected = null)
    {
        var path = Path.Combine(_dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        old = old.ReplaceLineEndings();
        File.WriteAllText(path, old);
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        act(path);
        Assert.True(File.GetLastWriteTimeUtc(path).Year > 2025 && File.GetLastWriteTimeUtc(path) > new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc), "다시 저장되지 않음");
        Assert.Equal(expected ?? old, File.ReadAllText(path));
        Assert.NotEqual(0xEF, File.ReadAllBytes(path)[0]); // BOM 없음
    }

    [Fact]
    public void Rooms() => SameAfterSave("rooms.json", """
        {
          "version": 1,
          "rooms": [
            {
              "id": "0123456789ab",
              "sessionId": "11111111-2222-3333-4444-555555555555",
              "workspace": "ws",
              "level": "Command",
              "model": "opus",
              "createdAt": "2026-10-01T09:00:00+09:00",
              "title": "\uBC29 \uC81C\uBAA9",
              "lastRunAt": "2026-10-01T09:05:00+09:00",
              "lastError": null,
              "totalCostUsd": 0.25,
              "knownSize": 1234,
              "runStartedAt": null,
              "readUpTo": 7,
              "deletedAt": null,
              "forkOf": null,
              "forkSourceSize": null,
              "contextTokens": 1000,
              "contextWindow": 200000,
              "status": {
                "category": "completed",
                "detail": "done",
                "needsAction": null
              },
              "stickerPack": null,
              "effort": "high",
              "planNext": false,
              "askRunMode": true,
              "chrome": false,
              "peers": false,
              "mcpExtra": [
                "memory"
              ],
              "mcpOff": [],
              "unityProject": null,
              "mcpStatus": [
                {
                  "name": "hb-orchestration",
                  "status": "connected"
                }
              ],
              "mcpTools": [],
              "mcpStatusAt": null,
              "rulesHash": "abc",
              "attachFrom": [
                "ba9876543210"
              ],
              "engine": null,
              "codexThread": null,
              "codexInputTokens": 0,
              "codexOutputTokens": 0,
              "housePets": {
                "main": "cat"
              },
              "worktree": {
                "id": "0123456789ab",
                "root": "Z:\\wt\\a",
                "subPath": null,
                "branch": "hbchat/0123456789ab",
                "baseCommit": "abc",
                "repoRoot": "Z:\\repo",
                "repoCommonDir": "Z:\\repo\\.git"
              }
            }
          ]
        }
        """, path => Assert.NotNull(new RoomStore(path).Update(RoomId, r => r)));

    [Fact]
    public void Workspaces()
    {
        // 없는 폴더라 쓰지는 않지만 파일에는 남긴다 — 실측 전용 표시도 그대로
        var real = Directory.CreateDirectory(Path.Combine(_dir, "real")).FullName;
        SameAfterSave("unity-projects.json", """
            {
              "version": 1,
              "workspaces": {
                "gone": "Z:\\none\\a"
              },
              "measure": {
                "gone": "Z:\\none\\a"
              }
            }
            """, path =>
        {
            var store = new WorkspaceStore(path, new Dictionary<string, string>(), []);
            Assert.Null(store.Add("real", real, []));
            Assert.Null(store.Remove("real", []));
        });
    }

    [Fact]
    public void AppWrites() => SameAfterSave("app-writes.json", """
        {
          "version": 1,
          "ask": false,
          "folders": [
            "Z:\\none\\a"
          ]
        }
        """, path => Assert.Null(new AppWriteStore(path, _ => null).SetAsk(false)));

    [Fact]
    public void McpServers() => SameAfterSave("mcp-servers.json", """
        {
          "version": 1,
          "servers": {
            "memory": {
              "command": "npx",
              "args": [
                "-y",
                "한글 & <값>"
              ]
            }
          },
          "alwaysOn": [
            "memory"
          ]
        }
        """, path =>
    {
        var store = new AppMcpStore(path, []);
        Assert.Null(store.Add("extra", new JsonObject { ["command"] = "x" }));
        Assert.Null(store.Remove("extra"));
    });

    [Fact]
    public void Profiles() => SameAfterSave("profiles.json", """
        {
          "version": 1,
          "profiles": {
            "user": {
              "name": "\uB098",
              "color": "#112233",
              "image": null
            }
          },
          "stickerPack": null,
          "theme": "light",
          "notifyBody": true,
          "chromeBrowser": null,
          "faces": {}
        }
        """, _ => Assert.Null(new ProfileStore(_dir).SetTheme("light")));

    [Fact]
    public void WorktreeState() => SameAfterSave(Path.Combine("worktrees", "state.json"), """
        {
          "version": 1,
          "creates": [],
          "deletes": [
            {
              "worktree": {
                "id": "0123456789ab",
                "root": "Z:\\wt\\a",
                "subPath": null,
                "branch": "hbchat/0123456789ab",
                "baseCommit": "abc",
                "repoRoot": "Z:\\repo",
                "repoCommonDir": "Z:\\repo\\.git"
              },
              "at": "2026-10-01T09:00:00+09:00"
            }
          ],
          "notices": [
            {
              "id": "aaaaaaaaaaaa",
              "worktreeId": "0123456789ab",
              "path": "Z:\\wt\\a",
              "text": "left",
              "at": "2026-10-01T09:00:00+09:00"
            }
          ]
        }
        """, _ => new WorktreeStateStore(_dir).RemoveCreate("none"));

    [Fact]
    public void Snippets() => SameAfterSave("snippets.json", """
        [
          {
            "name": "a",
            "text": "one\ntwo"
          }
        ]
        """, _ => Assert.Null(new Snippets(() => _dir).Save("a", "a", "one\ntwo")));

    [Fact]
    public void DiffCommentFile() => SameAfterSave(Path.Combine("diff-comments", RoomId + ".json"),
        """[{"id":"aaaaaaaaaaaa","path":"a.cs","token":"t","row":3,"oldLine":null,"newLine":2,"kind":"Add","line":"\u002Bx","text":"why","at":"2026-10-01T09:00:00+09:00"}]""",
        path =>
        {
            var comments = new DiffComments(() => _dir);
            const string diff = "@@ -1 +1 @@\n-a\n+b\n";
            var (error, added) = comments.Add(RoomId, "b.cs", diff, false, DiffLines.Token(diff), 2, "tmp");
            Assert.Null(error);
            Assert.Null(comments.Remove(RoomId, added!.Id));
        });

    [Fact]
    public void Codex() => SameAfterSave("codex.json", """{"workspaces":[{"name":"ws","path":"Z:\\ws"}]}""",
        _ => new CodexSettings(() => _dir, _ => "Z:\\ws").Save(["ws"]));

    [Fact]
    public void RoomEditFile() => SameAfterSave(Path.Combine("room-edits", RoomId + ".json"),
        """[{"path":"Z:\\ws\\a.cs","at":"2026-10-01T09:00:00+09:00","tool":"Edit"}]""",
        _ => new RoomEdits(() => _dir).Add(RoomId, "Z:\\ws\\a.cs", "Edit", new DateTimeOffset(2026, 10, 1, 9, 2, 0, TimeSpan.FromHours(9))),
        """[{"path":"Z:\\ws\\a.cs","at":"2026-10-01T09:02:00+09:00","tool":"Edit"}]"""); // 같은 파일은 시각만 바뀐다
}
