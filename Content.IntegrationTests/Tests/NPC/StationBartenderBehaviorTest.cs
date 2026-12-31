using System.Numerics;
using Content.IntegrationTests.Fixtures;
using Content.Server.Chat.Systems;
using Content.Server.NPC.Components;
using Content.Server.SS220.Bartender;
using Content.Shared.Damage;
using Content.Shared.Damage.Prototypes;
using Content.Shared.Damage.Systems;
using Content.Shared.FixedPoint;
using Content.Shared.SS220.Bartender;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Prototypes; // SS220-build-fix: ProtoId for prototype lookup

namespace Content.IntegrationTests.Tests.NPC;

[TestFixture]
public sealed class StationBartenderBehaviorTest : GameTest
{
    private static readonly ProtoId<DamageTypePrototype> BluntDamageType = "Blunt"; // SS220-build-fix: avoid literal id in Index

    [Test]
    public async Task IdleWalkStaysNearSpawnAndDoesNotStartAnOrder()
    {
        var map = await Pair.CreateTestMap();
        await Server.WaitAssertion(() =>
        {
            var maps = Server.System<SharedMapSystem>();
            for (var x = -2; x <= 2; x++)
            for (var y = -2; y <= 2; y++)
                maps.SetTile(map.Grid.Owner, map.Grid.Comp, map.GridCoords.Offset(new Vector2(x, y)), map.Tile.Tile);

            var home = map.GridCoords.Offset(new Vector2(.5f, .5f));
            var bartender = SEntMan.SpawnEntity("MobStationBartenderAI", home);
            var bar = SEntMan.GetComponent<StationBartenderComponent>(bartender);
            Server.System<StationBartenderSystem>().Update(0);
            Assert.That(bar.LeisureTarget, Is.Not.Null);
            Assert.That(home.TryDistance(SEntMan, bar.LeisureTarget!.Value, out var distance), Is.True);
            Assert.That(distance, Is.InRange(.99f, bar.IdleRadius));
            Assert.That(bar.Customer, Is.Null);
            Assert.That(bar.Orders, Is.Empty);
        });
    }

    [Test]
    public async Task OnSingleTileInjuryTriggersDefenseThenExpiresWithoutPursuit()
    {
        var map = await Pair.CreateTestMap();
        await Server.WaitAssertion(() =>
        {
            var at = map.GridCoords.Offset(new Vector2(.5f, .5f));
            var bartender = SEntMan.SpawnEntity("MobStationBartenderAI", at);
            var attacker = SEntMan.SpawnEntity("MobHuman", at.Offset(new Vector2(.2f, 0)));
            var bar = SEntMan.GetComponent<StationBartenderComponent>(bartender);
            var damage = new DamageSpecifier(SProtoMan.Index(BluntDamageType), FixedPoint2.New(1));
            var health = Server.System<DamageableSystem>();

            Assert.That(health.TryChangeDamage(bartender, damage, true, origin: attacker), Is.True);
            Assert.That(bar.AlarmStarted, Is.Not.Null);
            Assert.That(bar.Aggressor, Is.EqualTo(attacker));
            var ai = Server.System<StationBartenderSystem>();
            ai.Update(0);
            Assert.That(SEntMan.GetComponent<NPCMeleeCombatComponent>(bartender).Target, Is.EqualTo(attacker));
            bar.CalmAt = SGameTiming.CurTime;
            bar.NextWork = TimeSpan.Zero;
            ai.Update(0);
            Assert.That(bar.AlarmStarted, Is.Null);
            Assert.That(SEntMan.HasComponent<NPCMeleeCombatComponent>(bartender), Is.False);
            health.TryChangeDamage(bartender, damage * -1, true, origin: attacker);
            Assert.That(bar.AlarmStarted, Is.Null);
        });
    }

    [Test]
    public async Task SighAnswersSmallTalkButCannotOrderARepeat()
    {
        var map = await Pair.CreateTestMap();
        await Server.WaitAssertion(() =>
        {
            var at = map.GridCoords.Offset(new Vector2(.5f, .5f));
            var maps = Server.System<SharedMapSystem>();
            maps.SetTile(map.Grid.Owner, map.Grid.Comp, at.Offset(Vector2.UnitX), map.Tile.Tile);
            var bartender = SEntMan.SpawnEntity("MobStationBartenderAI", at);
            var bar = SEntMan.GetComponent<StationBartenderComponent>(bartender);
            bar.Home = at;
            SEntMan.SpawnEntity("Table", at.Offset(Vector2.UnitX));
            var guest = SEntMan.SpawnEntity("MobHuman", at.Offset(new Vector2(.25f, 0)));
            var previous = ServerSession!.AttachedEntity;
            Server.PlayerMan.SetAttachedEntity(ServerSession, guest);
            try
            {
                var talk = SEntMan.EnsureComponent<BarConversationComponent>(guest);
                talk.Bartender = bartender;
                talk.Expires = SGameTiming.CurTime + TimeSpan.FromSeconds(10);
                talk.Repeat = true;
                var chat = Server.System<ChatSystem>();
                Assert.That(chat.TryEmoteWithoutChat(guest, "Sigh"), Is.True);
                Assert.That(SEntMan.HasComponent<BarConversationComponent>(guest), Is.True);
                Assert.That(bar.Orders, Is.Empty);
                talk.Repeat = false;
                Assert.That(chat.TryEmoteWithoutChat(guest, "Sigh"), Is.True);
                Assert.That(SEntMan.HasComponent<BarConversationComponent>(guest), Is.False);
            }
            finally
            {
                Server.PlayerMan.SetAttachedEntity(ServerSession, previous);
            }
        });
    }
}
