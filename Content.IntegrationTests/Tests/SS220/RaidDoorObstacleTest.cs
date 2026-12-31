// c SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.Numerics;
using Content.IntegrationTests.Fixtures;
using Content.Server.Doors.Systems;
using Content.Server.Hands.Systems;
using Content.Server.SS220.AutonomousRaid;
using Content.Shared.Access.Systems;
using Content.Shared.Doors.Components;
using Content.Shared.SS220.AutonomousRaid;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;

namespace Content.IntegrationTests.Tests.SS220;

[TestFixture]
public sealed class RaidDoorObstacleTest : GameTest
{
    [TestCase(1f, 0f, true)]
    [TestCase(1f, .6f, false)]
    [TestCase(-1f, 0f, false)]
    [TestCase(2f, 0f, false)]
    public void OnlyAnImmediateDoorOnTheRemainingRouteCanBeWorked(float x, float y, bool expected)
    {
        Assert.That(AutonomousRaidSystem.IsImmediateRouteDoor(Vector2.Zero, new Vector2(5f, 0f),
            new Vector2(x, y)), Is.EqualTo(expected));
        Assert.That(AutonomousRaidSystem.IsImmediateRouteDoor(Vector2.Zero, Vector2.Zero, Vector2.Zero), Is.False);
        Assert.That(AutonomousRaidSystem.IsImmediateRouteDoor(Vector2.Zero, new Vector2(.3f, 0f),
            Vector2.UnitX), Is.False);
    }

    [Test]
    public async Task MedicReselectsWeaponAfterTreatmentButNotDuringTreatment()
    {
        var map = await Pair.CreateTestMap();
        await Server.WaitAssertion(() =>
        {
            var actor = SEntMan.SpawnEntity("MobHuman", map.GridCoords);
            var raider = SEntMan.EnsureComponent<AutonomousRaiderComponent>(actor);
            raider.Role = RaidRole.Medic;
            raider.Raid = actor;
            var raid = new AutonomousRaidComponent { Phase = RaidPhase.Active };
            var system = Server.System<AutonomousRaidSystem>();
            var hands = Server.System<HandsSystem>();
            var pistol = SEntMan.SpawnEntity("WeaponPistolViper", map.GridCoords);
            var gauze = SEntMan.SpawnEntity("Gauze", map.GridCoords);
            Assert.That(hands.TryPickupAnyHand(actor, pistol), Is.True);
            Assert.That(hands.TryPickupAnyHand(actor, gauze), Is.True);
            Assert.That(hands.TrySelect(actor, gauze), Is.True);
            raider.IssuedWeapon = pistol;

            raider.Intent = RaidIntent.Treat;
            system.ReadyRaidWeapon((actor, raider), raid);
            Assert.That(hands.GetActiveItem(actor), Is.EqualTo(gauze));

            raider.Intent = RaidIntent.Move;
            system.ReadyRaidWeapon((actor, raider), raid);
            Assert.That(hands.GetActiveItem(actor), Is.EqualTo(pistol));
            Assert.That(hands.IsHolding(actor, gauze), Is.True);
        });
    }

    [Test]
    public async Task LockedFirelockStartsOneNativePryWithoutChangingAccess()
    {
        var map = await Pair.CreateTestMap();
        await Server.WaitAssertion(() =>
        {
            var actor = SEntMan.SpawnEntity("MobHuman", map.GridCoords.Offset(new Vector2(0.5f, 0.5f)));
            var raider = SEntMan.EnsureComponent<AutonomousRaiderComponent>(actor);
            raider.Raid = actor;
            var crowbar = SEntMan.SpawnEntity("Crowbar", map.GridCoords);
            Assert.That(Server.System<HandsSystem>().TryPickupAnyHand(actor, crowbar), Is.True);
            raider.Inventory.Add(crowbar);

            var gate = SEntMan.SpawnEntity("Firelock", map.GridCoords.Offset(new Vector2(1.5f, 0.5f)));
            var lockState = SEntMan.GetComponent<FirelockComponent>(gate);
            lockState.Powered = false;
            lockState.Pressure = true;
            var door = SEntMan.GetComponent<DoorComponent>(gate);
            var doors = Server.System<DoorSystem>();
            doors.SetState(gate, DoorState.Closed);
            var access = Server.System<AccessReaderSystem>();
            Assert.That(access.IsAllowed(actor, gate), Is.False);
            Assert.That(doors.CanOpen(gate, door, actor), Is.False);

            var attempt = new RaidDoorObstacleEvent(gate, door);
            SEntMan.EventBus.RaiseLocalEvent(actor, ref attempt);
            Assert.That(attempt.Handled && attempt.Passable, Is.True);
            var firstAction = raider.DoorPryAction;
            Assert.That(firstAction, Is.Not.Null);
            var waiting = new RaidDoorObstacleEvent(gate, door);
            SEntMan.EventBus.RaiseLocalEvent(actor, ref waiting);
            Assert.That(waiting.Passable, Is.True);
            Assert.That(raider.DoorPryAction, Is.EqualTo(firstAction));
            Assert.That(doors.CanOpen(gate, door, actor), Is.False);
            Assert.That(access.IsAllowed(actor, gate), Is.False);
            Assert.That(door.State, Is.EqualTo(DoorState.Closed));
        });
    }
}
