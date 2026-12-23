namespace HB.Orchestration.Dashboard;

/// <summary>화면에 보일 짧은 폴더 이름 (전체 경로는 title로 따로 보인다).</summary>
public static class FolderName
{
    public static string Of(string? dir) =>
        string.IsNullOrEmpty(dir) ? "-" : Path.GetFileName(dir.TrimEnd('/', '\\'));
}
