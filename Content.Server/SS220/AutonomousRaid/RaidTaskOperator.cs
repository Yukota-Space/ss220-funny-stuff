// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.Threading;
using System.Threading.Tasks;
using Content.Server.NPC;
using Content.Server.NPC.HTN;
using Content.Server.NPC.HTN.PrimitiveTasks;

namespace Content.Server.SS220.AutonomousRaid;

public sealed partial class RaidTaskOperator : HTNOperator
{
    internal const string IntentKey = "AutonomousRaidIntent";

    [DataField(required: true)] public RaidIntent Intent;

    private AutonomousRaidSystem _raids = default!;

    public override void Initialize(IEntitySystemManager sysManager)
    {
        base.Initialize(sysManager);
        _raids = sysManager.GetEntitySystem<AutonomousRaidSystem>();
    }

    public override Task<(bool Valid, Dictionary<string, object>? Effects)> Plan(NPCBlackboard blackboard,
        CancellationToken cancelToken)
    {
        var valid = blackboard.ContainsKey(IntentKey) && blackboard.GetValue<RaidIntent>(IntentKey) == Intent;
        return Task.FromResult<(bool, Dictionary<string, object>?)>((valid, null));
    }

    public override HTNOperatorStatus Update(NPCBlackboard blackboard, float frameTime)
    {
        return _raids.RunTask(blackboard.GetValue<EntityUid>(NPCBlackboard.Owner), Intent, frameTime);
    }

    public override void TaskShutdown(NPCBlackboard blackboard, HTNOperatorStatus status)
    {
        _raids.StopMoving(blackboard.GetValue<EntityUid>(NPCBlackboard.Owner));
    }
}
