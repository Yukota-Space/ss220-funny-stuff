// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.Numerics;
using Content.Server.Chat.Systems;
using Content.Server.Hands.Systems;
using Content.Server.NPC.Components;
using Content.Server.NPC.Systems;
using Content.Shared.ActionBlocker;
using Content.Shared.Chat;
using Content.Shared.Interaction;
using Content.Shared.Mobs.Systems;
using Content.Shared.Physics;
using Content.Shared.Placeable;
using Content.Shared.Speech;
using Content.Shared.SS220.Bartender;
using Content.Shared.SS220.Language.Systems;
using Robust.Shared.Containers;
using Robust.Shared.Map;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Server.SS220.Bartender;

public sealed partial class StationBartenderSystem : EntitySystem
{
    [Dependency] private readonly IGameTiming _time = default!;
    [Dependency] private readonly IPrototypeManager _prototypes = default!;
    [Dependency] private readonly EntityLookupSystem _lookup = default!;
    [Dependency] private readonly SharedInteractionSystem _interaction = default!;
    [Dependency] private readonly SharedContainerSystem _containers = default!;
    [Dependency] private readonly NPCSteeringSystem _steering = default!;
    [Dependency] private readonly HandsSystem _hands = default!;
    [Dependency] private readonly MobStateSystem _mobs = default!;
    [Dependency] private readonly ActionBlockerSystem _blocker = default!;
    [Dependency] private readonly ChatSystem _chat = default!;
    [Dependency] private readonly SharedLanguageSystem _languages = default!;

    private static readonly Vector2[] Sides = [Vector2.UnitX, Vector2.UnitY, -Vector2.UnitX, -Vector2.UnitY];
    private const float Reach = 1.45f;
    private TimeSpan _nextConversationCheck;

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<StationBartenderComponent, ListenEvent>(OnSpeech);
        SubscribeLocalEvent<StationBartenderComponent, Content.Shared.Damage.Systems.DamageChangedEvent>(OnDamage);
        SubscribeLocalEvent<BarConversationComponent, EmoteEvent>(OnEmote);
        _prototypes.PrototypesReloaded += OnReload;
    }

    public override void Shutdown()
    {
        _prototypes.PrototypesReloaded -= OnReload;
        base.Shutdown();
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);
        var now = _time.CurTime;
        var bartenders = EntityQueryEnumerator<StationBartenderComponent>();
        while (bartenders.MoveNext(out var uid, out var bar))
        {
            if (now < bar.NextWork)
                continue;

            bar.NextWork = now + TimeSpan.FromSeconds(.65);
            if (HasComp<ActorComponent>(uid) || !_mobs.IsAlive(uid) || !_blocker.CanInteract(uid, null))
            {
                if (bar.AlarmStarted != null)
                    EndAlarm(uid, bar, now);
                if (bar.Customer != null || HasComp<NPCSteeringComponent>(uid))
                    Finish(uid, bar);
                continue;
            }

            bar.Home ??= Transform(uid).Coordinates;
            if (!HandleAlarm(uid, bar, now))
                Work(uid, bar, now);
        }

        if (now >= _nextConversationCheck)
        {
            _nextConversationCheck = now + TimeSpan.FromSeconds(1);
            UpdateConversations(now);
        }
    }

    private float Distance(EntityCoordinates from, EntityUid target)
    {
        return !TerminatingOrDeleted(target) && from.TryDistance(EntityManager, Transform(target).Coordinates, out var meters)
            ? meters : float.PositiveInfinity;
    }

    private bool CustomerAtBar(EntityUid bartender, StationBartenderComponent bar, EntityUid player)
    {
        return bar.Home is {} home && !TerminatingOrDeleted(player) && HasComp<ActorComponent>(player)
            && _mobs.IsAlive(player) && Distance(home, player) <= bar.BarRadius
            && !_containers.IsEntityOrParentInContainer(player)
            && _interaction.InRangeUnobstructed(bartender, player, bar.BarRadius + 1, CollisionGroup.Opaque);
    }

    private EntityUid? CounterFor(EntityUid bartender, StationBartenderComponent bar, EntityUid player)
    {
        if (!CustomerAtBar(bartender, bar, player))
            return null;

        var at = Transform(player).Coordinates;
        var eligible = 1.7f;
        EntityUid? closest = null;
        bar.Nearby.Clear();
        _lookup.GetEntitiesInRange(at, eligible, bar.Nearby, LookupFlags.Static | LookupFlags.Dynamic);
        foreach (var table in bar.Nearby)
        {
            if (!TryComp(table, out PlaceableSurfaceComponent? surface) || !surface.IsPlaceable
                || !IsCounter(table) || !Transform(table).Anchored || !_interaction.InRangeUnobstructed(player, table, 1.7f))
                continue;

            var distance = Distance(at, table);
            if (distance < eligible || distance == eligible && table.Id < closest?.Id)
            {
                eligible = distance;
                closest = table;
            }
        }

        return closest;
    }

    private bool WalkTo(EntityUid uid, StationBartenderComponent bar, EntityUid target)
    {
        if (_interaction.InRangeUnobstructed(uid, target, Reach))
        {
            Stop(uid, bar);
            return true;
        }

        var now = _time.CurTime;
        if (bar.ApproachTarget != target)
        {
            bar.ApproachTarget = target;
            bar.ApproachIndex = 0;
            var shortest = float.PositiveInfinity;
            for (var i = 0; i < Sides.Length; i++)
            {
                if (!Transform(uid).Coordinates.TryDistance(EntityManager, new EntityCoordinates(target, Sides[i]), out var d) || d >= shortest)
                    continue;
                bar.ApproachIndex = i;
                shortest = d;
            }
            bar.NextApproach = now + TimeSpan.FromSeconds(4);
        }
        else if (now >= bar.NextApproach)
        {
            bar.ApproachIndex = (bar.ApproachIndex + 1) % Sides.Length;
            bar.NextApproach = now + TimeSpan.FromSeconds(4);
        }

        var destination = new EntityCoordinates(target, Sides[bar.ApproachIndex]);
        if (TryComp<NPCSteeringComponent>(uid, out var stalled) && stalled.Status == SteeringStatus.NoPath
            && !stalled.Coordinates.Equals(destination))
            _steering.Unregister(uid, stalled);
        var mover = _steering.Register(uid, destination);
        mover.Range = .3f;
        return false;
    }

    private void Stop(EntityUid uid, StationBartenderComponent bar)
    {
        if (HasComp<NPCSteeringComponent>(uid))
            _steering.Unregister(uid);
        bar.ApproachTarget = null;
    }

    private void Finish(EntityUid uid, StationBartenderComponent bar)
    {
        Stop(uid, bar);
        ReturnRemainder(uid, bar);
        bar.Mixer = null;
        bar.ShakeStarted = false;
        if (bar.Glass is {} glass && !TerminatingOrDeleted(glass) && _hands.IsHolding(uid, glass))
            _hands.TryDrop(uid, glass);
        bar.Customer = null;
        bar.Counter = null;
        bar.Glass = null;
        bar.Drink = null;
        bar.VendDeadline = null;
        bar.PourIndex = 0;
        bar.Pours.Clear();
    }
}
