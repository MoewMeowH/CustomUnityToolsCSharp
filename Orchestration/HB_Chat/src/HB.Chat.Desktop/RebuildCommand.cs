using System.Diagnostics;

namespace HB.Chat.Desktop;

/// <summary>
/// "다시 빌드하고 켜기": 새 콘솔에서 `HB_Chat_Desktop.bat --rebuild &lt;앱이 받은 인자&gt;`를 돌린다. 배치가 이 앱을 끄고(--exit) 빌드한 뒤 같은 인자로 다시 켠다.
/// </summary>
public static class RebuildCommand
{
    public const string BatchName = "HB_Chat_Desktop.bat";

    /// <summary>저장소의 배치. 못 찾으면 null (메뉴를 끈다).</summary>
    public static string? Batch(RepoLayout? layout) =>
        layout is not null && Path.Combine(layout.ChatRoot, BatchName) is var path && File.Exists(path) ? path : null;

    public static ProcessStartInfo Create(string batch, IReadOnlyList<string> args, DesktopSettings settings)
    {
        // 데이터 폴더는 푼 경로로 — 배치는 자기 폴더로 옮겨 가 상대 경로가 다른 곳이 되고, 그러면 --exit가 이 앱을 못 찾는다
        var forwarded = args.Where(a => !a.Equals("--rebuild", StringComparison.OrdinalIgnoreCase)) // 배치가 다시 켤 때 그대로 넘긴 것
            .Select(a => a.StartsWith("--data=", StringComparison.OrdinalIgnoreCase) ? "--data=" + settings.DataFolder : a);
        var line = string.Join(' ', new[] { Quote(batch), "--rebuild" }.Concat(forwarded.Select(Quote)));
        // 콘솔 없는 앱이 띄우므로 새 콘솔 창이 생긴다. /s: 바깥 따옴표 한 쌍만 벗기고 나머지는 그대로
        var info = new ProcessStartInfo("cmd.exe", $"/d /s /c \"{line}\"") { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(batch)! };
        info.Environment["CHAT_PORT"] = new Uri(settings.ChatUrl).Port.ToString();
        info.Environment["DASH_PORT"] = new Uri(settings.DashboardUrl).Port.ToString();
        return info;
    }

    /// <summary>따옴표로 감싼다. 끝의 \ 는 겹쳐 쓴다 — 하나면 닫는 따옴표가 글자가 된다.</summary>
    private static string Quote(string arg) => $"\"{arg}{new string('\\', arg.Length - arg.TrimEnd('\\').Length)}\"";
}
