// c SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Content.IntegrationTests.Fixtures;
using Content.Server.NPC.HTN;
using Content.Server.SS220.TTS;
using Content.Shared.Chat;
using Content.Shared.SS220.CCVars;
using Content.Shared.SS220.TTS.Systems;
using Content.Shared.SS220.TTS.Components;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;

namespace Content.IntegrationTests.Tests.SS220.TTS;

[TestFixture]
public sealed class NpcSpeechVoiceTest : GameTest
{
    public override PoolSettings PoolSettings => new() { Connected = false, Dirty = true };

    [Test]
    public async Task VoiceIsAssignedLazilyAndIsNotReplacedOnLaterSpeech()
    {
        var map = await Pair.CreateTestMap();
        await Server.WaitAssertion(() =>
        {
            var cfg = Server.ResolveDependency<IConfigurationManager>();
            cfg.SetCVar(CCVars220.TtsEnabled, true);
            cfg.SetCVar(CCVars220.TtsNTTSEnabled, false);
            cfg.SetCVar(CCVars220.TtsSileroEnabled, false);
            cfg.SetCVar(CCVars220.TtsDerpApiUrl, "http://127.0.0.1:1/");
            cfg.SetCVar(CCVars220.TtsDerpEnabled, true);
            var tts = Server.System<TtsSystem>();
            var npc = SEntMan.SpawnEntity("MobCarp", map.GridCoords);
            Assert.That(SEntMan.HasComponent<HTNComponent>(npc), Is.True);
            if (SEntMan.HasComponent<TtsComponent>(npc))
                SEntMan.RemoveComponent<TtsComponent>(npc);
            Assert.That(SEntMan.HasComponent<TtsComponent>(npc), Is.False);

            var prop = SEntMan.SpawnEntity("Crowbar", map.GridCoords);
            SEntMan.EventBus.RaiseLocalEvent(prop, new TransformSpeechEvent(prop, "Test"));
            Assert.That(SEntMan.HasComponent<TtsComponent>(prop), Is.False);
            SEntMan.EventBus.RaiseLocalEvent(npc, new TransformSpeechEvent(npc, "Test"));
            Assert.That(tts.TryGetAvailableVoice(npc, out var first), Is.True);
            Assert.That(first!.Provider, Is.EqualTo(TtsProvider.Derp));
            Assert.That(tts.IsVoiceOffered(first), Is.True);

            SEntMan.EventBus.RaiseLocalEvent(npc, new TransformSpeechEvent(npc, "Again"));
            Assert.That(tts.TryGetAvailableVoice(npc, out var second), Is.True);
            Assert.That(second!.ID, Is.EqualTo(first.ID));
        });
    }
}
