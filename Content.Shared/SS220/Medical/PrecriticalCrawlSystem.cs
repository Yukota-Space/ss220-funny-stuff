// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Content.Shared.Damage.Systems;
using Content.Shared.FixedPoint;
using Content.Shared.Mobs;
using Content.Shared.Stunnable;

namespace Content.Shared.SS220.Medical;

public sealed class PrecriticalCrawlSystem : EntitySystem
{
    public override void Initialize()
    {
        SubscribeLocalEvent<PrecriticalCrawlComponent, StandUpAttemptEvent>(OnStandAttempt);
    }

    public bool DeferThreshold(EntityUid uid, MobState current, MobState next, FixedPoint2 total,
        FixedPoint2 threshold, DamageChangedEvent? hit)
    {
        if (TryComp(uid, out PrecriticalCrawlComponent? crawl) && crawl.Active)
        {
            if (current == MobState.Alive && next == MobState.Critical)
                return true;

            var end = new EndPrecriticalCrawlEvent();
            RaiseLocalEvent(uid, ref end);
            return false;
        }

        if (current != MobState.Alive || next != MobState.Critical ||
            hit is not { DamageIncreased: true, DamageDelta: { } delta, Origin: { } attacker } ||
            attacker == uid || total - delta.GetTotal() >= threshold)
            return false;

        var attempt = new StartPrecriticalCrawlEvent(attacker);
        RaiseLocalEvent(uid, ref attempt);
        return attempt.Started;
    }

    private void OnStandAttempt(Entity<PrecriticalCrawlComponent> ent, ref StandUpAttemptEvent args)
    {
        if (!ent.Comp.Active)
            return;

        args.Autostand = false;
        args.Cancelled = true;
    }
}

[ByRefEvent]
public record struct StartPrecriticalCrawlEvent(EntityUid Attacker, bool Started = false);

[ByRefEvent]
public readonly record struct EndPrecriticalCrawlEvent;
