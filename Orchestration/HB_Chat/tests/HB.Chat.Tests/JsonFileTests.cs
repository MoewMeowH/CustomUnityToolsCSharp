using System.Text;
using System.Text.Json;
using HB.Chat;

namespace HB.Chat.Tests;

/// <summary>공통 파일 저장: 잠깐 · 오래 잠김, 동시 저장, 읽기 결과의 갈래.</summary>
public sealed class JsonFileTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hbchat-json-" + Guid.NewGuid().ToString("N"));
    private string Target => Path.Combine(_dir, "a.json");

    public JsonFileTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private sealed class Data
    {
        public int Version { get; set; } = 1;
        public string? Name { get; set; }
    }

    private JsonFile<Data> Open() => new(Target, Json, version: 1);

    private static FileStream Lock(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.None);

    /// <summary>다른 프로그램처럼 파일을 혼자 잡고 있다가 그 시간 뒤에 놓는다. 시험이 몰려 스레드 풀이 밀려도 제때 놓게 따로 스레드를 쓴다.</summary>
    internal static Thread Hold(string path, int ms)
    {
        var held = Lock(path);
        var release = new Thread(() => { Thread.Sleep(ms); held.Dispose(); });
        release.Start();
        return release;
    }

    [Fact]
    public void Write_WaitsOutShortLock()
    {
        AtomicFile.WriteAllText(Target, "old");
        var hold = Hold(Target, 60);
        AtomicFile.WriteAllText(Target, "new");
        hold.Join();
        Assert.Equal("new", File.ReadAllText(Target));
        Assert.Single(Directory.GetFiles(_dir));
    }

    [Fact]
    public void Write_LongLock_Throws_KeepsOldFile_AndLeavesNoTemp()
    {
        AtomicFile.WriteAllText(Target, "old");
        using (Lock(Target))
            Assert.ThrowsAny<Exception>(() => AtomicFile.WriteAllText(Target, "new"));
        Assert.Equal("old", File.ReadAllText(Target));
        Assert.Single(Directory.GetFiles(_dir));
    }

    [Fact]
    public void Write_SameFileFromManyThreads_AllSucceed()
    {
        Parallel.For(0, 200, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i => AtomicFile.WriteAllText(Target, new string((char)('a' + i % 26), 2000)));
        var text = File.ReadAllText(Target);
        Assert.Equal(2000, text.Length);
        Assert.Single(text.Distinct()); // 섞이지 않은 한 번의 내용
        Assert.Single(Directory.GetFiles(_dir));
    }

    [Fact]
    public void Write_BomOnlyWhenAsked()
    {
        AtomicFile.WriteAllText(Target, "가");
        Assert.Equal(Encoding.UTF8.GetBytes("가"), File.ReadAllBytes(Target));
        AtomicFile.WriteAllText(Target, "가", bom: true);
        Assert.Equal([0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("가")], File.ReadAllBytes(Target));
        Assert.Equal("가", AtomicFile.ReadAllText(Target));
    }

    [Fact]
    public void Read_WaitsOutShortLock_PatientWaitsLonger()
    {
        Open().Write(new Data { Name = "가" });
        var hold = Hold(Target, 60);
        Assert.Equal("가", Open().Read().Value?.Name);
        hold.Join();
        hold = Hold(Target, 900);
        Assert.Equal(JsonState.Unreadable, Open().Read().State);
        Assert.Equal("가", Open().Read(patient: true).Value?.Name);
        hold.Join();
    }

    [Fact]
    public void Read_TellsStatesApart()
    {
        Assert.Equal(JsonState.Missing, Open().Read().State);
        Assert.Equal(JsonState.Missing, new JsonFile<Data>(Path.Combine(_dir, "none", "a.json"), Json).Read().State);
        foreach (var broken in new[] { "", "{ broken", "null", "[]", new string('\0', 4) })
        {
            File.WriteAllText(Target, broken);
            var read = Open().Read();
            Assert.Equal((JsonState.Broken, (Data?)null), (read.State, read.Value));
            Assert.NotNull(read.Error);
        }
        File.WriteAllText(Target, """{"version":2,"name":"가"}""");
        Assert.Equal(JsonState.Newer, Open().Read().State);
        Assert.Equal(JsonState.Ok, new JsonFile<Data>(Target, Json).Read().State); // 판을 보지 않는 파일
        File.WriteAllText(Target, """{"name":"가"}"""); // version이 없으면 지금 판
        Assert.Equal("가", Open().Read().Value?.Name);
    }

    [Fact]
    public void TryWrite_ReturnsReason()
    {
        Assert.Null(Open().TryWrite(new Data()));
        using (Lock(Target))
            Assert.StartsWith("저장하지 못했습니다: ", Open().TryWrite(new Data()));
        Assert.Equal("a.json을 읽지 못해 쓰지 않습니다: 까닭", Open().Refusal("까닭"));
    }
}
