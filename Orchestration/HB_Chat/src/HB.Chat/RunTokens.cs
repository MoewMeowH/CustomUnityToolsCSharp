using System.Security.Cryptography;

namespace HB.Chat;

/// <summary>
/// 실행마다 내주는 토큰과 터미널 시작 승인 표. 앱 MCP는 이 토큰으로 어느 방 실행의 호출인지 가린다(없거나 지난 토큰은 거절).
/// 표는 토큰과 같은 수명 — 실행이 끝나면 쓰지 않은 것도 버린다.
/// </summary>
public sealed class RunTokens
{
    internal static readonly TimeSpan ApprovalLife = TimeSpan.FromMinutes(5);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, string> _tokens = new(StringComparer.Ordinal);
    private readonly List<(string Room, string Name, string Command, DateTimeOffset At)> _approved = [];

    /// <summary>표 시각 (시험이 바꾼다).</summary>
    internal Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.Now;

    /// <summary>실행 토큰을 거둠 (방 id, 잠금 밖) — 그 방에 쓰지 않은 다른 승인 표(새 방 열기)도 버리게.</summary>
    public event Action<string>? Revoked;

    /// <summary>그 방 실행 하나의 토큰을 낸다 — 실행이 끝나면 <see cref="Revoke"/>.</summary>
    public string Issue(string roomId)
    {
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
        lock (_gate) _tokens[token] = roomId;
        return token;
    }

    /// <summary>토큰을 거두고, 그 방에 쓰지 않은 승인 표도 버린다 — 카드를 허용한 뒤 실행이 끝나면 다음 실행이 카드 없이 띄우지 못하게.</summary>
    public void Revoke(string token)
    {
        string? revoked;
        lock (_gate)
        {
            if (!_tokens.Remove(token, out var room)) return;
            _approved.RemoveAll(a => a.Room == room);
            revoked = room;
        }
        Revoked?.Invoke(revoked);
    }

    /// <summary>토큰의 방 (없거나 지난 토큰이면 null). 길이가 다른 값은 바로 거절.</summary>
    public string? RoomFor(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length != 48) return null;
        lock (_gate) return _tokens.TryGetValue(token, out var room) ? room : null;
    }

    /// <summary>
    /// 승인 카드에서 허용한 터미널 시작 하나를 적어 둔다 — terminal_start는 같은 방 · 이름 · 명령의 표를 하나 써야 띄운다.
    /// 토큰이 새어도 카드 없이는 띄울 수 없게 (카드는 CLI 승인 요청 → 앱 호스트에서만 뜬다). 5분 · 그 실행이 끝나면 버린다.
    /// </summary>
    public void Approve(string roomId, string name, string command)
    {
        lock (_gate)
        {
            _approved.RemoveAll(a => Clock() - a.At > ApprovalLife);
            _approved.Add((roomId, name, command, Clock()));
        }
    }

    internal bool TakeApproval(string roomId, string name, string command)
    {
        lock (_gate)
        {
            var i = _approved.FindIndex(a => a.Room == roomId && a.Name == name && a.Command == command && Clock() - a.At <= ApprovalLife);
            if (i < 0) return false;
            _approved.RemoveAt(i);
            return true;
        }
    }

    /// <summary>그 방 · 이름의 표를 모두 버린다 (허용한 뒤 거절로 바뀐 때).</summary>
    internal void DropApprovals(string roomId, string name)
    {
        lock (_gate) _approved.RemoveAll(a => a.Room == roomId && a.Name == name);
    }
}
