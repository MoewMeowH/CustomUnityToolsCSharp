using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace HB.Orchestration.Agents;

/// <summary>제공사가 돌려준 usage 원문을 꺼낸다 (기록용). UsageDetails에 자리가 없는 값도 원문에는 남는다.</summary>
public static class UsageExtractor
{
    /// <summary>응답의 원본 표현을 따라가 CLI 제공사가 실어 둔 원문을 꺼낸다. 없으면 null.</summary>
    public static string? RawUsageJson(object? raw)
    {
        // AgentResponse → ChatResponse → 원문 순서로 감싸져 있다. 버전에 따라 단계가 달라질 수 있어 짧게 따라간다.
        for (var depth = 0; depth < 4; depth++)
        {
            switch (raw)
            {
                case AgentResponse agent: raw = agent.RawRepresentation; break;
                case ChatResponse chat: raw = chat.RawRepresentation; break;
                case Providers.ClaudeCliRawResponse cli: return cli.Json;
                default: return null;
            }
        }
        return null;
    }
}
