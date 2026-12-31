// © SS220, MIT full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/MIT_LICENSE.
using Content.Shared.ActionBlocker;
using Content.Shared.Hands.Components;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Interaction;
using Content.Shared.SS220.Input;
using Content.Shared.Weapons.Ranged.Components;
using Content.Shared.Weapons.Ranged.Systems;
using Robust.Shared.Input.Binding;
using Robust.Shared.Player;
using Robust.Shared.Timing;

namespace Content.Shared.SS220.Weapons.Ranged.Systems;

public sealed partial class GunUseSystem : EntitySystem
{
    [Dependency] private SharedHandsSystem _hands = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private ActionBlockerSystem _blocker = default!;

    [Dependency] private readonly SharedGunSystem _guns = default!;
    [Dependency] private readonly SharedInteractionSystem _interaction = default!;

    public override void Initialize()
    {
        base.Initialize();

        CommandBinds.Builder
            .Bind(KeyFunctions220.UseGunInHand, InputCmdHandler.FromDelegate(HandleUseGun, handle: false, outsidePrediction: false))
            .Bind(KeyFunctions220.ToggleGunBolt, InputCmdHandler.FromDelegate(HandleToggleBolt, handle: false, outsidePrediction: false))
            .Register<GunUseSystem>();
    }

    public override void Shutdown()
    {
        CommandBinds.Unregister<GunUseSystem>();
        base.Shutdown();
    }

    private void HandleToggleBolt(ICommonSession? session)
    {
        if (session?.AttachedEntity is not { } user ||
            !_hands.TryGetActiveItem((user, null), out var held) ||
            !HasComp<GunComponent>(held.Value) ||
            !TryComp<ChamberMagazineAmmoProviderComponent>(held.Value, out var chamber) ||
            chamber.BoltClosed == null ||
            !_blocker.CanInteract(user, held.Value) ||
            !_blocker.CanComplexInteract(user) ||
            !_interaction.InRangeAndAccessible(user, held.Value))
        {
            return;
        }

        _guns.ToggleBolt(held.Value, chamber, user);
    }

    public void HandleUseGun(ICommonSession? session)
    {
        if (session?.AttachedEntity != null)
            TryUseGunInHand(session.AttachedEntity.Value);
    }
    public bool TryUseGunInHand(EntityUid uid, bool altInteract = false, HandsComponent? handsComp = null, string? handName = null)
    {
        if (!_timing.IsFirstTimePredicted)
            return false;

        if (!Resolve(uid, ref handsComp, false))
            return false;

        var hand = handName;

        if (!_hands.TryGetHand(uid, hand, out _))
            hand = handsComp.ActiveHandId;

        if (!_hands.TryGetHeldItem((uid, handsComp), hand, out var held))
            return false;

        if (!HasComp<GunComponent>(held.Value))
            return false;

        if (!_blocker.CanInteract(uid, held.Value))
            return false;

        var ev = new GunCycleRequestEvent(uid, held.Value);
        RaiseLocalEvent(held.Value, ref ev);

        return true;
    }
}
