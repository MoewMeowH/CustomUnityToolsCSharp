using System.Text;

namespace HB.Chat;

/// <summary>
/// 파이프 한 스트림의 바이트 → 글 (터미널 탭 · '!' 명령이 함께 쓴다). 줄마다 UTF-8로 먼저 읽고, 그 줄에서 틀리면 줄이 끝날 때까지만 시스템 ANSI로 —
/// cmd 자체의 글은 cp949, 그 안에서 띄운 git · dotnet은 UTF-8이라 한 출력에 둘이 섞인다.
/// 줄 끝(\n · \r)은 디코더에 넣지 않고 따로 붙인다 — 반쪽 ANSI 글자 바로 뒤면 디코더가 그 글자의 둘째 바이트로 먹는다.
/// 조각은 받은 대로 바로 내보내고 이미 내보낸 글은 바꾸지 않는다. 우연히 바른 UTF-8인 ANSI 줄은 가릴 수 없다.
/// </summary>
internal sealed class ConsoleDecoder(Encoding ansi)
{
    private static readonly UTF8Encoding Utf8 = new(false, throwOnInvalidBytes: true);

    /// <summary>이 줄을 ANSI로 읽는 중이면 그 디코더 (조각 경계의 반쪽 글자를 들고 있는다).</summary>
    private Decoder? _ansi;

    /// <summary>UTF-8로 읽는 중 아직 끝나지 않은 글자의 바이트 — ANSI로 바꿀 때 함께 다시 읽는다.</summary>
    private byte[] _held = [];

    public string Feed(ReadOnlySpan<byte> chunk)
    {
        var text = new StringBuilder(chunk.Length);
        while (!chunk.IsEmpty)
        {
            var end = chunk.IndexOfAny((byte)'\n', (byte)'\r');
            text.Append(Decode(end < 0 ? chunk : chunk[..end]));
            if (end < 0) break;
            text.Append(EndLine()).Append((char)chunk[end]);
            chunk = chunk[(end + 1)..];
        }
        return text.ToString();
    }

    /// <summary>줄 끝: 끝나지 않은 글자의 바이트를 ANSI로 마무리하고(반쪽이면 대체 글자) 다음 줄은 다시 UTF-8부터.</summary>
    private string EndLine()
    {
        if (_ansi is null && _held.Length == 0) return "";
        var decoder = _ansi ?? ansi.GetDecoder();
        var rest = _held;
        (_ansi, _held) = (null, []);
        var chars = new char[decoder.GetCharCount(rest, 0, rest.Length, flush: true)];
        return new string(chars, 0, decoder.GetChars(rest, 0, rest.Length, chars, 0, flush: true));
    }

    /// <summary>끝: 들고 있던 바이트가 ANSI로 온전한 글자면 돌려준다 (UTF-8 글자의 앞부분처럼 보여 기다리던 것).</summary>
    public string Finish()
    {
        var rest = _held;
        _held = [];
        try { return Encoding.GetEncoding(ansi.CodePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback).GetString(rest); }
        catch (DecoderFallbackException) { return ""; }
    }

    private string Decode(ReadOnlySpan<byte> part)
    {
        if (_ansi is null)
        {
            byte[] all = [.. _held, .. part];
            var tail = IncompleteUtf8Tail(all);
            try
            {
                var text = Utf8.GetString(all, 0, all.Length - tail);
                _held = all[^tail..];
                return text;
            }
            catch (DecoderFallbackException)
            {
                _held = [];
                _ansi = ansi.GetDecoder();
                part = all;
            }
        }
        var chars = new char[_ansi.GetCharCount(part, flush: false)];
        return new string(chars, 0, _ansi.GetChars(part, chars, flush: false));
    }

    /// <summary>끝에서 아직 끝나지 않은 UTF-8 글자의 바이트 수 (0~3).</summary>
    internal static int IncompleteUtf8Tail(ReadOnlySpan<byte> bytes)
    {
        for (var i = 1; i <= Math.Min(3, bytes.Length); i++)
        {
            var b = bytes[^i];
            if ((b & 0xC0) == 0x80) continue; // 이어지는 바이트
            var need = b >= 0xF0 ? 4 : b >= 0xE0 ? 3 : b >= 0xC0 ? 2 : 1;
            return need > i ? i : 0;
        }
        return 0;
    }
}
