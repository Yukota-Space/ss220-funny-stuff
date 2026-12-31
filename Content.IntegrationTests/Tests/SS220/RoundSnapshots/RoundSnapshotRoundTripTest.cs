using System;
using System.IO;
using System.Linq;
using Content.IntegrationTests.Fixtures;
using Content.Server.GameTicking;
using Content.Shared.CCVar;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Mind;
using Content.Shared.Mind.Components;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;

namespace Content.IntegrationTests.Tests.SS220.RoundSnapshots;

[TestFixture]
public sealed class RoundSnapshotRoundTripTest : GameTest
{
    public override PoolSettings PoolSettings => new() { Connected = false, Dirty = true, DummyTicker = false };

    [Test]
    public async Task RestoresNamedEntityIntoFreshLobbyWithoutStartingANewScenario()
    {
        var root = Directory.CreateTempSubdirectory("ss14-round-test-");
        var game = Server.System<GameTicker>();
        var maps = Server.System<SharedMapSystem>();
        var cfg = Server.ResolveDependency<IConfigurationManager>();
        var entities = Server.EntMan;
        var marker = $"round-snapshot-{Guid.NewGuid():N}";
        try
        {
            await Server.WaitAssertion(() =>
            {
                Assert.That(game.RunLevel, Is.EqualTo(GameRunLevel.InRound));
                if (!GameTicker.RoundSnapshotEngineAvailable)
                {
                    Assert.Throws<InvalidOperationException>(() => game.SaveRoundSnapshot("round", root.FullName));
                    Assert.Throws<InvalidOperationException>(() => game.LoadRoundSnapshot("round", root.FullName));
                    Assert.That(root.EnumerateFileSystemInfos(), Is.Empty);
                    Assert.That(game.RunLevel, Is.EqualTo(GameRunLevel.InRound));
                    return;
                }

                var start = new EntityCoordinates(maps.GetMap(game.DefaultMap), 1.75f, 4.5f);
                var entity = entities.SpawnEntity("MobHuman", start);
                var tool = entities.SpawnEntity("Crowbar", start);
                var hands = Server.System<SharedHandsSystem>();
                Assert.That(hands.TryPickupAnyHand(entity, tool, checkActionBlocker: false, animate: false), Is.True);
                var minds = Server.System<SharedMindSystem>();
                var mind = minds.CreateMind(null, "snapshot-fixture");
                minds.TransferTo(mind.Owner, entity, mind: mind.Comp);
                Server.System<MetaDataSystem>().SetEntityName(entity, marker);
                Server.System<MetaDataSystem>().SetEntityName(tool, marker + "-inventory");
                var elapsed = game.RoundDuration();
                var preset = game.CurrentPreset!.ID;
                var sourceRound = game.RoundId;
                game.SaveRoundSnapshot("round", root.FullName);
                Assert.Throws<InvalidOperationException>(() => game.LoadRoundSnapshot("round", root.FullName));
                Assert.That(entities.EntityExists(entity), Is.True);

                cfg.SetCVar(CCVars.GameLobbyEnabled, true);
                game.RestartRound();
                Assert.That(game.RunLevel, Is.EqualTo(GameRunLevel.PreRoundLobby));
                Assert.That(entities.EntityExists(entity), Is.False);
                game.LoadRoundSnapshot("round", root.FullName);
                Assert.That(game.RunLevel, Is.EqualTo(GameRunLevel.InRound));
                Assert.That(game.CurrentPreset?.ID, Is.EqualTo(preset));
                Assert.That(game.RoundId, Is.Not.EqualTo(sourceRound));
                Assert.That(game.RoundDuration(), Is.EqualTo(elapsed));
                var found = entities.GetEntities().Single(uid => entities.GetComponent<MetaDataComponent>(uid).EntityName == marker);
                var held = entities.GetEntities().Single(uid => entities.GetComponent<MetaDataComponent>(uid).EntityName == marker + "-inventory");
                Assert.That(hands.IsHolding(found, held), Is.True);
                var restoredMind = entities.GetComponent<MindContainerComponent>(found).Mind;
                Assert.That(restoredMind.HasValue, Is.True);
                Assert.That(entities.GetComponent<MindComponent>(restoredMind!.Value).OwnedEntity, Is.EqualTo(found));
                var transform = entities.GetComponent<TransformComponent>(found);
                Assert.That(transform.MapID, Is.EqualTo(game.DefaultMap));
                Assert.That(transform.LocalPosition.X, Is.EqualTo(1.75f));
                Assert.That(transform.LocalPosition.Y, Is.EqualTo(4.5f));
            });
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
