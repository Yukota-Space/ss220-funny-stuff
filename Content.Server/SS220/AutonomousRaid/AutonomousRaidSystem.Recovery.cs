// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.Numerics;
using Content.Server.NPC.Components;
using Content.Shared.Buckle.Components;
using Content.Shared.Movement.Components;
using Content.Shared.Stunnable;

namespace Content.Server.SS220.AutonomousRaid;

public sealed partial class AutonomousRaidSystem
{
    [Dependency] private SharedStunSystem _raidStun = default!;

    private bool WaitForRaidRecovery(Entity<AutonomousRaiderComponent> npc, TimeSpan now)
    {
        var state = npc.Comp;
        if (state.Surrendered)
            return false;

        var knockedDown = TryComp(npc, out KnockedDownComponent? knocked);
        var stunned = HasComp<StunnedComponent>(npc);
        var buckled = TryComp(npc, out BuckleComponent? buckle) && buckle.Buckled;
        var down = !buckled && _standing.IsDown(npc.Owner);

        if (!knockedDown && !stunned && !down)
        {
            if (state.RecoveringFromFall)
            {
                state.RecoveringFromFall = false;
                state.RecoveryCount++;
                state.NextDecision = now;
                state.NextStandAttempt = TimeSpan.Zero;
                ResetRoute(state);
            }
            return false;
        }

        if (!state.RecoveringFromFall || HasComp<NPCSteeringComponent>(npc) || state.PerformingEva)
        {
            StopMoving(npc);
            if (TryComp(npc, out InputMoverComponent? mover))
            {
                mover.CurTickSprintMovement = Vector2.Zero;
                mover.CurTickWalkMovement = Vector2.Zero;
            }
            ResetRoute(state);
            state.RecoveringFromFall = true;
        }

        if (stunned || buckled || now < state.NextStandAttempt || !_blocker.CanMove(npc))
            return true;

        state.NextStandAttempt = now + TimeSpan.FromSeconds(1);
        if (knockedDown && knocked != null)
        {
            if (_raidStun.CanStand((npc.Owner, knocked)))
                _raidStun.SetAutoStand((npc.Owner, knocked), true);
        }
        else if (down)
        {
            _standing.Stand(npc.Owner);
        }

        return true;
    }
}
