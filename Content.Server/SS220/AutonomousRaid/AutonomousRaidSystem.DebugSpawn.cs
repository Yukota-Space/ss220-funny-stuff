// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.Linq;
using Content.Server.NPC;
using Content.Server.NPC.HTN;
using Content.Shared.Preferences;
using Content.Shared.SS220.AutonomousRaid;
using Content.Shared.SS220.TTS;
using Content.Shared.SS220.TTS.Requirements;
using Robust.Shared.Map;
using Robust.Shared.Prototypes;

namespace Content.Server.SS220.AutonomousRaid;

public sealed partial class AutonomousRaidSystem
{
    private static readonly ProtoId<HTNCompoundPrototype> LoneRaiderPlan = "SimpleHumanoidHostileCompound";

    private void OnDebugSpawnerInit(Entity<RaidDebugSpawnerComponent> marker, ref MapInitEvent args)
    {
        var location = Transform(marker).Coordinates;
        var role = marker.Comp.Role;
        var squad = FindDebugSquad(marker);
        var difficulty = squad?.Comp.Difficulty ?? Math.Clamp(marker.Comp.Difficulty, 0f, 1f);
        QueueDel(marker);

        if (SelectRaidArmament(difficulty) is not { } armament)
        {
            Log.Warning($"No raid armament available for debug role {role} at {difficulty}.");
            return;
        }

        var gear = _prototypes.EnumeratePrototypes<RaidLoadoutPrototype>().ToArray();
        if (squad is not { } active)
        {
            SpawnLoneRaider(location, role, difficulty, gear, armament);
            return;
        }

        var raid = active.Comp;
        var names = new HashSet<string>();
        foreach (var uid in raid.Members)
        {
            if (!TerminatingOrDeleted(uid))
                names.Add(MetaData(uid).EntityName);
        }

        if (SpawnRaider(active.Owner, raid, role, location, raid.Members.Count, names, gear, armament, humanOnly: true) is not { } member)
            return;

        raid.Members.Add(member);
        AssignCrew(raid);
    }

    private Entity<AutonomousRaidComponent>? FindDebugSquad(EntityUid marker)
    {
        var grid = Transform(marker).GridUid;
        if (grid == null)
            return null;

        var station = _station.GetOwningStation(marker);
        Entity<AutonomousRaidComponent>? match = null;
        var ambiguous = false;
        var query = EntityQueryEnumerator<AutonomousRaidComponent>();
        while (query.MoveNext(out var uid, out var raid))
        {
            if (raid.Halted || raid.Phase != RaidPhase.Active)
                continue;

            if (raid.Shuttle == grid)
                return (uid, raid);

            if (raid.Station != station)
                continue;

            if (match != null)
                ambiguous = true;

            match = (uid, raid);
        }

        return ambiguous ? null : match;
    }

    private void SpawnLoneRaider(EntityCoordinates location, RaidRole role, float difficulty,
        RaidLoadoutPrototype[] gear, RaidArmamentPrototype armament)
    {
        var profile = HumanoidCharacterProfile.RandomWithSpecies("Human");
        var uid = SpawnRaidBody(location, profile);
        EquipRaider(uid, role, difficulty, gear);
        if (!TrySpawnLoadedRaidWeapon(uid, armament, out var weapon))
        {
            QueueDel(uid);
            return;
        }

        if (!_hands.TryPickupAnyHand(uid, weapon, checkActionBlocker: false, animate: false))
        {
            QueueDel(weapon);
            QueueDel(uid);
            Log.Warning($"No free hand for debug raider {role}.");
            return;
        }

        GiveRaidSpares(uid, weapon, armament, Math.Clamp(armament.SpareMagazines, 1, 4), null);
        if (_tts.IsAnyProviderEnabled() && _tts.PickNpcVoice(profile.VoicePreferences,
                new TtsVoiceRequirementCheckData { Profile = profile }) is { } voice)
            _tts.SetVoicePreferences(uid, new TtsVoicePreferences { [voice.Provider] = voice.ID });

        var brain = new HTNComponent { RootTask = new HTNCompoundTask { Task = LoneRaiderPlan } };
        brain.Blackboard.SetValue(NPCBlackboard.NavInteract, true);
        brain.Blackboard.SetValue(NPCBlackboard.NavPry, true);
        brain.Blackboard.SetValue(NPCBlackboard.NavClimb, true);
        AddComp(uid, brain);
    }
}
