using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HB.Chat.Pages;

namespace HB.Chat.Tests;

/// <summary>
/// React 화면이 받는 JSON의 TypeScript 타입 파일(src/HB.Chat.Web/src/api-types.ts)을 C# 타입에서 만든다.
/// 파일이 옛것이면 실패한다 — 환경 변수 HB_WRITE_TS=1로 이 시험을 돌리면 다시 쓴다.
/// </summary>
public sealed class ReactTypesTests
{
    [Fact]
    public void TypeScriptTypes_MatchCSharp()
    {
        var file = Path.Combine(Path.GetDirectoryName(ThisFile())!, "..", "..", "src", "HB.Chat.Web", "src", "api-types.ts");
        var want = TsTypes.Write(typeof(LiveEvent), typeof(RoomRow), typeof(ChangesJson), typeof(ChangeDiffJson),
            typeof(RoomInfoJson), typeof(RoomModel.SideRun), typeof(OpinionsJson), typeof(AttachmentsJson), typeof(ConnectionsJson), typeof(DocsJson), typeof(SubRoomsJson), typeof(SubPickJson),
            typeof(MessagesJson), typeof(UndoPreview), typeof(UndoOutcome), typeof(ShownDocJson), typeof(LiveHtmlJson), typeof(RunsJson), typeof(ChatJson), typeof(SearchJson), typeof(FindJson), typeof(FileRefsJson), typeof(FileJson),
            typeof(PostedJson), typeof(SideJson), typeof(LimitsJson), typeof(SharesJson), typeof(HomeJson), typeof(TrashJson),
            typeof(GeneralJson), typeof(WorkJson), typeof(ConnectJson), typeof(DecorJson), typeof(DataJson), typeof(FoldersJson), typeof(ReposJson), typeof(RepoPreviewJson), typeof(RepoAddedJson));
        if (Environment.GetEnvironmentVariable("HB_WRITE_TS") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, want);
        }
        var have = File.Exists(file) ? File.ReadAllText(file).ReplaceLineEndings("\n") : "";
        Assert.True(want == have, "api-types.ts가 C# 타입과 다릅니다 — HB_WRITE_TS=1로 이 시험을 돌려 다시 만드세요.");
    }

    private static string ThisFile([CallerFilePath] string path = "") => path;
}

/// <summary>C# 레코드 → TypeScript interface (camelCase). null이 될 수 있는 값은 빠지기도 하므로(SSE는 null을 싣지 않음) `?: T | null`.</summary>
internal static class TsTypes
{
    public static string Write(params Type[] roots)
    {
        var todo = new Queue<Type>(roots);
        var done = new SortedDictionary<string, string>(StringComparer.Ordinal);
        while (todo.TryDequeue(out var type))
        {
            if (done.ContainsKey(type.Name)) continue;
            var nulls = new NullabilityInfoContext();
            var sb = new StringBuilder($"export interface {type.Name} {{\n");
            foreach (var p in type.GetProperties(BindingFlags.Public | BindingFlags.Instance).OrderBy(p => p.MetadataToken))
            {
                if (p.GetCustomAttribute<JsonIgnoreAttribute>() is not null) continue;
                var optional = Nullable.GetUnderlyingType(p.PropertyType) is not null || nulls.Create(p).ReadState == NullabilityState.Nullable;
                var named = p.GetCustomAttribute<JsonConverterAttribute>() is not null;
                sb.Append($"  {JsonNamingPolicy.CamelCase.ConvertName(p.Name)}{(optional ? "?" : "")}: {Name(p.PropertyType, named, todo)}{(optional ? " | null" : "")};\n");
            }
            done[type.Name] = sb.Append("}\n").ToString();
        }
        return "// C# 타입에서 만든 파일 — 손으로 고치지 않는다 (tests/HB.Chat.Tests/ReactTypesTests.cs).\n\n" + string.Join("\n", done.Values);
    }

    private static string Name(Type t, bool named, Queue<Type> todo)
    {
        t = Nullable.GetUnderlyingType(t) ?? t;
        if (t == typeof(string) || t == typeof(char) || t == typeof(DateTimeOffset)) return "string";
        if (t == typeof(bool)) return "boolean";
        if (t == typeof(int) || t == typeof(long) || t == typeof(double)) return "number";
        if (t.IsEnum) // 이름으로 바꾸는 표시가 없으면 숫자로 나간다
            return named || t.GetCustomAttribute<JsonConverterAttribute>() is not null ? string.Join(" | ", Enum.GetNames(t).Select(n => $"\"{n}\"")) : "number";
        if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>))
            return $"Record<string, {Name(t.GetGenericArguments()[1], false, todo)}>";
        if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(IReadOnlyList<>)) return Name(t.GetGenericArguments()[0], false, todo) + "[]";
        if (t.Namespace?.StartsWith("HB.", StringComparison.Ordinal) != true) throw new NotSupportedException($"TypeScript로 옮길 줄 모르는 타입: {t}");
        todo.Enqueue(t);
        return t.Name;
    }
}
