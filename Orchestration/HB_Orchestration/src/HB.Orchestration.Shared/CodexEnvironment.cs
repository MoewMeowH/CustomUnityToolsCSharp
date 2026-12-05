namespace HB.Orchestration.Shared;

/// <summary>
/// Codex CLI 자식 프로세스에 남기는 환경 변수 (허용 목록, 대소문자 무시). 나머지는 모두 지운다 — Codex는 셸 명령을 쓸 수 있어
/// 이름 끝 금지 목록으로는 AWS_SECRET_ACCESS_KEY · *_PASSWORD · DATABASE_URL 같은 값이 모델 문맥에 들어갈 수 있다
/// (/cross-review 90978dee2f C6 · e37c6e41c9 C2). 프록시 변수는 Codex가 OpenAI에 닿는 데 필요해 남긴다.
/// Shared에 두는 까닭: 작업 서버 env 이름 검사(<see cref="WorkServerRules"/>)가 HB_Chat에서도 같은 목록을 본다.
/// </summary>
public static class CodexEnvironment
{
    public static readonly IReadOnlySet<string> Kept = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "PATH", "PATHEXT", "SystemRoot", "SystemDrive", "windir", "ComSpec", "TEMP", "TMP",
        "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "HOME", "APPDATA", "LOCALAPPDATA", "ProgramData", "ALLUSERSPROFILE", "PUBLIC",
        "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432", "CommonProgramFiles", "CommonProgramFiles(x86)", "CommonProgramW6432",
        "USERNAME", "USERDOMAIN", "COMPUTERNAME", "OS", "NUMBER_OF_PROCESSORS",
        "PROCESSOR_ARCHITECTURE", "PROCESSOR_IDENTIFIER", "PROCESSOR_LEVEL", "PROCESSOR_REVISION", "PSModulePath", "DriverData",
        "LANG", "LC_ALL", "TERM", "NO_COLOR", "CODEX_HOME",
        "DOTNET_ROOT", "DOTNET_ROOT_X64", "DOTNET_ROOT_X86", "DOTNET_ROOT_ARM64",
        "HTTP_PROXY", "HTTPS_PROXY", "NO_PROXY", "ALL_PROXY", "SSL_CERT_FILE", "SSL_CERT_DIR",
    };
}
