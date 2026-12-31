// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Content.Shared.Body.Components;
using Content.Shared.Body.Systems;
using Content.Shared.CCVar;
using Content.Shared.Humanoid;
using Content.Shared.Mobs;
using Content.Shared.Mobs.Systems;
using Content.Shared.SS220.Medical;
using Content.Shared.Standing;
using Content.Shared.Stunnable;
using Robust.Shared.Configuration;
using Robust.Shared.Player;
using Robust.Shared.Timing;

namespace Content.Server.SS220.Medical;

public sealed class PvpPrecriticalSystem : EntitySystem
{
    [Dependency] private readonly SharedBloodstreamSystem _blood = default!;
    [Dependency] private readonly IConfigurationManager _config = default!;
    [Dependency] private readonly MobStateSystem _mobs = default!;
    [Dependency] private readonly StandingStateSystem _standing = default!;
    [Dependency] private readonly SharedStunSystem _stun = default!;
    [Dependency] private readonly MobThresholdSystem _thresholds = default!;
    [Dependency] private readonly IGameTiming _timing = default!;

    private static readonly TimeSpan CrawlTime = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan RecoveryTime = TimeSpan.FromSeconds(30);

    public override void Initialize()
    {
        SubscribeLocalEvent<ActorComponent, StartPrecriticalCrawlEvent>(OnCrossing);
        SubscribeLocalEvent<PrecriticalCrawlComponent, EndPrecriticalCrawlEvent>(OnThresholdExit);
        SubscribeLocalEvent<PrecriticalCrawlComponent, MobStateChangedEvent>(OnStateChanged);
        SubscribeLocalEvent<PrecriticalCrawlComponent, PlayerDetachedEvent>(OnDetached);
    }

    private void OnCrossing(Entity<ActorComponent> victim, ref StartPrecriticalCrawlEvent args)
    {
        if (victim.Comp.PlayerSession.AttachedEntity != victim.Owner ||
            !TryComp(args.Attacker, out ActorComponent? attacker) ||
            attacker.PlayerSession.AttachedEntity != args.Attacker ||
            attacker.PlayerSession.UserId == victim.Comp.PlayerSession.UserId ||
            !HasComp<HumanoidProfileComponent>(victim) || !TryComp(victim, out CrawlerComponent? crawler) ||
            !TryComp(victim, out BloodstreamComponent? blood) || !_config.GetCVar(CCVars.MovementCrawling) ||
            !_mobs.HasState(victim.Owner, MobState.Critical))
            return;

        var now = _timing.CurTime;
        if (TryComp(victim, out PrecriticalCrawlComponent? previous) && now < previous.EligibleAt)
            return;

        var resume = !TryComp(victim, out KnockedDownComponent? down) || down.AutoStand;
        if (!_stun.TryKnockdown((victim.Owner, crawler), TimeSpan.FromSeconds(0.35), autoStand: false) ||
            !_standing.IsDown(victim.Owner))
            return;

        var crawl = EnsureComp<PrecriticalCrawlComponent>(victim);
        crawl.Active = true;
        crawl.EndsAt = now + CrawlTime;
        crawl.EligibleAt = crawl.EndsAt + RecoveryTime;
        crawl.Attacker = args.Attacker;
        crawl.ResumeAutoStand = resume;
        Dirty(victim.Owner, crawl);
        args.Started = true;

        // One real blood sample feeds the existing wound, cleanable drag marks and puddles.
        _blood.TryBleedOut((victim.Owner, blood), 3);
    }

    private void OnThresholdExit(Entity<PrecriticalCrawlComponent> ent, ref EndPrecriticalCrawlEvent args)
    {
        EndCrawl(ent, recheck: false);
    }

    private void OnStateChanged(Entity<PrecriticalCrawlComponent> ent, ref MobStateChangedEvent args)
    {
        if (args.NewMobState != MobState.Alive)
            EndCrawl(ent, recheck: false);
    }

    private void OnDetached(Entity<PrecriticalCrawlComponent> ent, ref PlayerDetachedEvent args)
    {
        EndCrawl(ent, recheck: true);
    }

    public override void Update(float frameTime)
    {
        var now = _timing.CurTime;
        var query = EntityQueryEnumerator<PrecriticalCrawlComponent>();
        while (query.MoveNext(out var uid, out var crawl))
        {
            if (crawl.Active && (now >= crawl.EndsAt || !_standing.IsDown(uid)))
                EndCrawl((uid, crawl), recheck: true);

            if (!crawl.Active && now >= crawl.EligibleAt)
                RemCompDeferred<PrecriticalCrawlComponent>(uid);
        }
    }

    private void EndCrawl(Entity<PrecriticalCrawlComponent> ent, bool recheck)
    {
        if (!ent.Comp.Active)
            return;

        var origin = ent.Comp.Attacker;
        ent.Comp.Active = false;
        ent.Comp.Attacker = null;
        Dirty(ent);
        if (ent.Comp.ResumeAutoStand && HasComp<KnockedDownComponent>(ent))
            _stun.SetAutoStand(ent.Owner, true);

        if (recheck && !TerminatingOrDeleted(ent))
            _thresholds.VerifyThresholdsWithOrigin(ent.Owner, Exists(origin) ? origin : null);
    }
}
