using HB.Orchestration.Agents.Work;
using HB.Orchestration.Shared;

namespace HB.Orchestration.Tests;

/// <summary>떠 있는 HB_Chat과 서버는 판이 다를 수 있다 → 약속한 값 자체를 고정한다.</summary>
public sealed class ChatContractTests
{
    [Fact]
    public void Names_shared_with_running_apps_do_not_change()
    {
        Assert.Equal(["HB_AGY_SETTINGS", "HB_AGY_WORKDIR", "HB_AGY_EXE", "HB_AGY_VERSION"],
            new[] { ChatContract.AgySettings, ChatContract.AgyWorkDir, ChatContract.AgyExe, ChatContract.AgyVersion });
        Assert.Equal(["HB_WORK_ROOT", "HB_WORK_ROOM_ID", "HB_WORK_APPROVALS"],
            new[] { ChatContract.WorkRoot, ChatContract.WorkRoomId, ChatContract.WorkApprovals });
        Assert.Equal(["list_modes", "run_mode", "save_result", "record_verdicts", "work_revert", "server_info"],
            new[] { ChatContract.ListModes, ChatContract.RunMode, ChatContract.SaveResult, ChatContract.RecordVerdicts, ChatContract.WorkRevert, ChatContract.ServerInfo });
        Assert.Equal(Path.Combine("d", "r1.json"), ChatContract.WorkApprovalPath("d", "r1"));
    }

    [Fact]
    public void Work_host_needs_all_three_values()
    {
        var env = new Dictionary<string, string> { ["HB_WORK_ROOT"] = "root", ["HB_WORK_ROOM_ID"] = "r1", ["HB_WORK_APPROVALS"] = "a" };

        Assert.Equal(new WorkHost("root", "r1", "a"), WorkHost.Read(env.GetValueOrDefault));
        env.Remove("HB_WORK_ROOM_ID");
        Assert.Null(WorkHost.Read(env.GetValueOrDefault));
    }
}
