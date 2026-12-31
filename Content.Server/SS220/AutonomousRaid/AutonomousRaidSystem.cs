// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.Linq;
using System.Numerics;
using Content.Server.GameTicking;
using Content.Server.NPC;
using Content.Server.NPC.HTN;
using Content.Server.Nuke;
using Content.Server.Shuttles.Components;
using Content.Server.Station.Systems;
using Content.Server.SS220.TTS;
using Content.Shared.ActionBlocker;
using Content.Server.Administration.Logs;
using Content.Shared.Database;
using Content.Shared.Mobs.Systems;
using Content.Shared.Humanoid.Prototypes;
using Content.Shared.SS220.Experience.Components;
using Content.Shared.NPC.Prototypes;
using Content.Shared.NPC.Systems;
using Content.Shared.Preferences;
using Content.Shared.Roles;
using Content.Shared.Shuttles.Components;
using Content.Shared.SS220.AutonomousRaid;
using Content.Shared.SS220.TTS;
using Content.Shared.SS220.TTS.Systems;
using Content.Shared.SS220.TTS.Requirements;
using Content.Shared.Station.Components;
using Robust.Shared.EntitySerialization;
using Robust.Shared.Player;
using Robust.Shared.EntitySerialization.Systems;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Prototypes;
using Robust.Shared.Random;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Content.Server.SS220.AutonomousRaid;

public sealed partial class AutonomousRaidSystem : EntitySystem
{
    [Dependency] private GameTicker _ticker = default!;
    [Dependency] private StationSystem _station = default!;
    [Dependency] private StationSpawningSystem _spawning = default!;
    [Dependency] private SharedMapSystem _map = default!;
    [Dependency] private MapLoaderSystem _mapLoader = default!;
    [Dependency] private EntityLookupSystem _lookup = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private IRobustRandom _random = default!;
    [Dependency] private IGameTiming _time = default!;
    [Dependency] private IPrototypeManager _prototypes = default!;
    [Dependency] private HTNSystem _htn = default!;
    [Dependency] private NpcFactionSystem _factions = default!;
    [Dependency] private TtsSystem _tts = default!;
    [Dependency] private MobStateSystem _mobState = default!;
    [Dependency] private ActionBlockerSystem _blocker = default!;
    [Dependency] private IAdminLogManager _adminLog = default!;

    private static readonly ResPath ShuttlePath = new("/Maps/Shuttles/infiltrator.yml");
    private static readonly ProtoId<HTNCompoundPrototype> RaidPlan = "AutonomousRaid";
    private static readonly ProtoId<NpcFactionPrototype> RaidFaction = "Syndicate";
    private static readonly RaidRole[] SpecialistRoles =
        [RaidRole.Pilot, RaidRole.Medic, RaidRole.Engineer, RaidRole.Scout, RaidRole.Assault, RaidRole.Operative];
    private static readonly HashSet<string> ExcludedSpecies = ["Diona", "IPC", "Vox", "SlimePerson"];
    private static readonly float[] SquadSizes = [1, 3, 9, 15, 18];
    private static readonly float[] SquadDifficulty = [0f, .2f, .5f, .8f, 1f];

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<GameRunLevelChangedEvent>(OnRunLevelChanged);
        SubscribeLocalEvent<RaidDebugSpawnerComponent, MapInitEvent>(OnDebugSpawnerInit);
        InitializeFlight();
        InitializeBehavior();
        InitializeSpeech();
        InitializeObjectives();
    }

    public override void Update(float frameTime)
    {
        var now = _time.CurTime;
        UpdateRaidDiagnostics(now);
        var raids = EntityQueryEnumerator<AutonomousRaidComponent>();
        while (raids.MoveNext(out var uid, out var raid))
        {
            if (raid.Halted || now < raid.NextUpdate)
                continue;

            raid.NextUpdate = now + TimeSpan.FromSeconds(.5);
            UpdateHostageState((uid, raid), now);
            UpdateRaid((uid, raid), now);
        }

        var raiders = EntityQueryEnumerator<AutonomousRaiderComponent, HTNComponent, TransformComponent>();
        while (raiders.MoveNext(out var uid, out var npc, out var brain, out var xform))
        {
            if (now < npc.NextDecision || !brain.Enabled || !TryComp(npc.Raid, out AutonomousRaidComponent? raid)
                || raid.Halted || !_mobState.IsAlive(uid))
                continue;

            npc.NextDecision = now + TimeSpan.FromSeconds(.55 + (1f - raid.Difficulty) * .35 + _random.NextFloat(0f, .20f));
            Think((uid, npc), brain, xform, raid, now);
            UpdateSpeech((uid, npc), raid, now);
        }
    }

    public bool TryStartRaid(float difficulty, out int count, out LocId error, RaidMission? requestedMission = null, int? bloodlineSeconds = null)
    {
        count = 0;
        error = "autonomous-raid-error-round";
        if (!float.IsFinite(difficulty) || difficulty is < 0f or > 1f || _ticker.RunLevel != GameRunLevel.InRound)
            return false;

        if (bloodlineSeconds is { } duration && (requestedMission != RaidMission.Bloodline || !IsValidBloodlineSeconds(duration)))
            return false;

        error = "autonomous-raid-error-station";
        if (!TrySelectStation(out var station, out var stationGrid))
            return false;

        var home = _map.CreateMap(out var mapId);
        error = "autonomous-raid-error-shuttle";
        try
        {
            return TryStageRaid(home, mapId, station, stationGrid, difficulty, requestedMission, bloodlineSeconds, out count);
        }
        finally
        {
            if (count == 0)
                _map.DeleteMap(mapId);
        }
    }

    private bool TryStageRaid(EntityUid home, MapId mapId, EntityUid station, EntityUid stationGrid,
        float difficulty, RaidMission? requestedMission, int? bloodlineSeconds, out int count)
    {
        count = 0;
        var options = DeserializationOptions.Default with { InitializeMaps = true };
        if (!_mapLoader.TryLoadGrid(mapId, ShuttlePath, out var loaded, options))
            return false;

        var (shuttle, grid) = loaded.Value;
        if (!HasComp<ShuttleComponent>(shuttle)
            || !TryFindShuttleEquipment(shuttle, out var console, out var bomb)
            || !TryFindSpawnTiles((shuttle, grid), console, out var tiles)
            || !TrySelectMission(bomb, difficulty, requestedMission, out var mission))
            return false;

        var goal = GetSquadSize(difficulty);
        var armament = SelectRaidArmament(difficulty);
        if (armament == null)
            return false;
        if (tiles.Count < goal)
            return false;

        var staging = SelectStagingTiles(tiles, goal);
        ConfigureHome(home, mapId);
        var raid = AddComp<AutonomousRaidComponent>(home);
        raid.Station = station;
        raid.StationGrid = stationGrid;
        raid.Shuttle = shuttle;
        raid.Console = console;
        raid.Bomb = bomb;
        if (bomb is { } device)
            raid.BombStowPosition = Transform(device).Coordinates;
        raid.Mission = mission;
        if (mission.Kind == RaidMission.Bloodline)
            raid.BloodlineDuration = bloodlineSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : mission.BloodlineDuration;
        raid.Rendezvous = tiles[0];
        raid.SafeHarbor = Transform(shuttle).Coordinates;
        raid.Difficulty = difficulty;
        raid.Phase = RaidPhase.Briefing;
        raid.PhaseUntil = _time.CurTime + TimeSpan.FromSeconds(38);
        raid.NextDialogue = _time.CurTime + TimeSpan.FromSeconds(2);
        if (mission.Kind == RaidMission.Nuclear && TryComp(bomb, out NukeComponent? nuke))
            raid.BombCode = nuke.Code;

        var names = new HashSet<string>();
        var allGear = _prototypes.EnumeratePrototypes<RaidLoadoutPrototype>().ToArray();
        for (var i = 0; i < goal; i++)
        {
            var role = i == 0 ? RaidRole.Commander : SpecialistRoles[(i - 1) % SpecialistRoles.Length];
            var member = SpawnRaider(home, raid, role, staging[i], i, names, allGear, armament);
            if (member == null)
                return false;
            raid.Members.Add(member.Value);
        }

        raid.Leader = raid.Members[0];
        QueueCue(Comp<AutonomousRaiderComponent>(raid.Leader.Value), RaidCue.Briefing);
        AssignCrew(raid);
        ProvisionHostageRestraints(raid);
        if (mission.Kind == RaidMission.Bloodline)
            PrepareBloodlineRescue(raid);
        if (tiles.Count >= goal + 3)
            LoadShuttleStores(raid, tiles);
        count = raid.Members.Count;
        _adminLog.Add(LogType.EventStarted, LogImpact.High,
            $"Autonomous raid started on {ToPrettyString(station)} with {count} operatives, {mission.ID}, difficulty {difficulty:0.00}.");
        return true;
    }

    private bool TrySelectStation(out EntityUid station, out EntityUid grid)
    {
        station = grid = EntityUid.Invalid;
        var bestArea = 0f;
        var stations = EntityQueryEnumerator<StationDataComponent>();
        while (stations.MoveNext(out var uid, out var data))
        {
            if (_station.GetLargestGrid((uid, data)) is not { } target
                || !TryComp(target, out MapGridComponent? mapGrid)
                || Transform(target).MapUid is not { } mapUid
                || !TryComp(mapUid, out FTLDestinationComponent? destination)
                || !destination.Enabled || destination.RequireCoordinateDisk || _shuttles.IsBeaconMap(mapUid))
                continue;

            var area = mapGrid.LocalAABB.Width * mapGrid.LocalAABB.Height;
            if (area <= bestArea)
                continue;

            bestArea = area;
            station = uid;
            grid = target;
        }

        return grid.Valid;
    }

    private int GetSquadSize(float difficulty)
    {
        if (difficulty >= 1f)
            return 20;

        for (var i = 1; i < SquadDifficulty.Length; i++)
        {
            var high = SquadDifficulty[i];
            if (difficulty > high)
                continue;

            var low = SquadDifficulty[i - 1];
            var fraction = (difficulty - low) / (high - low);
            var min = (int) MathF.Round(float.Lerp(SquadSizes[i - 1], SquadSizes[i], fraction));
            return min + _random.Next(2);
        }

        return 20;
    }

    private bool TryFindShuttleEquipment(EntityUid shuttle, out EntityUid console, out EntityUid? bomb)
    {
        console = EntityUid.Invalid;
        bomb = null;
        var children = Transform(shuttle).ChildEnumerator;
        while (children.MoveNext(out var child))
        {
            if (TryComp(child, out ShuttleConsoleComponent? helm) && helm.CanControlShuttle)
                console = child;

            if (HasComp<NukeComponent>(child))
                bomb = child;
        }

        return console.Valid;
    }

    private bool TryFindSpawnTiles(Entity<MapGridComponent> shuttle, EntityUid console, out List<EntityCoordinates> tiles)
    {
        var consolePos = _transform.GetWorldPosition(console);
        var candidates = new List<(EntityCoordinates Tile, float Distance)>();
        foreach (var tile in _map.GetAllTiles(shuttle, shuttle))
        {
            if (tile.Tile.IsEmpty)
                continue;

            var coords = _map.GridTileToLocal(shuttle, shuttle, tile.GridIndices);
            var blocked = false;
            foreach (var item in _lookup.GetEntitiesIntersecting(coords, LookupFlags.Static | LookupFlags.Dynamic))
            {
                if (item == shuttle.Owner)
                    continue;

                if (HasComp<Content.Shared.Doors.Components.DoorComponent>(item)
                    || TryComp(item, out PhysicsComponent? physics) && physics.CanCollide
                    && (physics.CollisionLayer & (int) Content.Shared.Physics.CollisionGroup.MobMask) != 0)
                {
                    blocked = true;
                    break;
                }
            }

            if (!blocked)
                candidates.Add((coords, Vector2.DistanceSquared(_transform.ToMapCoordinates(coords).Position, consolePos)
                    + (IsHazardousAir(coords) ? 2500f : 0f)));
        }

        candidates.Sort((a, b) => a.Distance.CompareTo(b.Distance));
        tiles = candidates.Select(candidate => candidate.Tile).ToList();
        return tiles.Count != 0;
    }

    private List<EntityCoordinates> SelectStagingTiles(List<EntityCoordinates> candidates, int count)
    {
        var available = new List<EntityCoordinates>(candidates);
        if (available.Count >= count + 3)
            available.RemoveRange(available.Count - 3, 3);

        var unsafeTiles = new HashSet<EntityCoordinates>(available.Where(IsHazardousAir));
        var selected = new List<EntityCoordinates>(count);
        for (var i = 0; i < count; i++)
        {
            var best = 0;
            if (i >= 2)
            {
                var bestScore = float.NegativeInfinity;
                for (var j = 0; j < available.Count; j++)
                {
                    var minimum = float.PositiveInfinity;
                    foreach (var point in selected)
                        minimum = Math.Min(minimum, Vector2.DistanceSquared(point.Position, available[j].Position));

                    var score = Math.Min(minimum, 16f) - (unsafeTiles.Contains(available[j]) ? 100f : 0f);
                    if (score <= bestScore)
                        continue;

                    bestScore = score;
                    best = j;
                }
            }

            selected.Add(available[best]);
            available.RemoveAt(best);
        }

        return selected;
    }

    private EntityUid? SpawnRaider(EntityUid home, AutonomousRaidComponent raid, RaidRole role,
        EntityCoordinates location, int index, HashSet<string> names,
        RaidLoadoutPrototype[] gear, RaidArmamentPrototype armament, bool humanOnly = false)
    {
        HumanoidCharacterProfile RandomProfile() => humanOnly
            ? HumanoidCharacterProfile.RandomWithSpecies("Human")
            : HumanoidCharacterProfile.Random(ExcludedSpecies);

        var profile = RandomProfile();
        for (var i = 0; i < 6 && names.Contains(profile.Name); i++)
            profile = RandomProfile();
        if (!names.Add(profile.Name))
            profile = profile.WithName(Loc.GetString("autonomous-raid-name-repeat", ("name", profile.Name), ("number", index + 1)));

        var uid = SpawnRaidBody(location, profile);
        var npc = AddComp<AutonomousRaiderComponent>(uid);
        npc.Raid = home;
        npc.Role = role;
        npc.Courage = _random.NextFloat();
        npc.Caution = _random.NextFloat();
        npc.Sociability = _random.NextFloat();
        npc.Discipline = _random.NextFloat();
        npc.Aggression = _random.NextFloat();
        npc.Composure = _random.NextFloat();
        npc.Veteran = role == RaidRole.Commander || index != 1 && _random.Prob(.3f + .5f * raid.Difficulty);
        npc.Past = $"autonomous-raid-past-{_random.Next(1, 10)}";
        npc.Motive = $"autonomous-raid-motive-{_random.Next(1, 10)}";
        npc.Future = $"autonomous-raid-future-{_random.Next(1, 10)}";
        npc.CombatSkill = Skill(raid.Difficulty, role is RaidRole.Assault or RaidRole.Commander);
        npc.MedicalSkill = Skill(raid.Difficulty, role == RaidRole.Medic);
        npc.TechnicalSkill = Skill(raid.Difficulty, role is RaidRole.Engineer or RaidRole.Pilot);
        npc.NextDecision = _time.CurTime + TimeSpan.FromSeconds(index * .049);
        npc.LastSafePosition = location;
        npc.StagingPosition = location;
        npc.LastProgress = location;

        npc.VoiceProfile = profile;
        _tts.SetVoicePreferences(uid, new TtsVoicePreferences());
        EnsureRaidVoice((uid, npc), raid);
        EnsureComp<Content.Shared.Speech.Components.ActiveListenerComponent>(uid).Range = 7f;
        EquipRaider(uid, role, raid.Difficulty, gear);
        if (!TryEquipRaidArmament((uid, npc), armament))
        {
            QueueDel(uid);
            return null;
        }

        var brain = new HTNComponent
        {
            RootTask = new HTNCompoundTask { Task = RaidPlan },
            ConstantlyReplan = false,
            CheckServices = false,
            PlanCooldown = .25f,
            PlanAccumulator = index * .033f,
        };
        brain.Blackboard.SetValue(NPCBlackboard.NavInteract, true);
        brain.Blackboard.SetValue(NPCBlackboard.NavPry, true);
        brain.Blackboard.SetValue(NPCBlackboard.NavClimb, true);
        brain.Blackboard.SetValue(RaidTaskOperator.IntentKey, RaidIntent.Hold);
        AddComp(uid, brain);
        return uid;
    }

    private void EnsureRaidVoice(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid)
    {
        if (npc.Comp.VoiceProfile is not { } profile || !_tts.IsAnyProviderEnabled())
            return;

        if (npc.Comp.AssignedVoice is { } current && _tts.TryGetVoice(current.ID, out var active)
            && active.Speaker == current.Speaker && _tts.IsVoiceOffered(active))
            return;

        var used = new HashSet<(TtsProvider, string)>();
        foreach (var member in raid.Members)
        {
            if (member != npc.Owner && TryComp(member, out AutonomousRaiderComponent? ally) && ally.AssignedVoice is { } voice)
                used.Add((voice.Provider, voice.Speaker));
        }

        var requirements = new TtsVoiceRequirementCheckData { Profile = profile };
        if (_tts.PickNpcVoice(profile.VoicePreferences, requirements, used) is { } selected)
        {
            npc.Comp.AssignedVoice = selected;
            _tts.SetVoicePreferences(npc.Owner, new TtsVoicePreferences { [selected.Provider] = selected.ID });
            return;
        }

        if (npc.Comp.AssignedVoice != null)
        {
            npc.Comp.AssignedVoice = null;
            _tts.SetVoicePreferences(npc.Owner, new TtsVoicePreferences());
        }
    }

    private EntityUid SpawnRaidBody(EntityCoordinates location, HumanoidCharacterProfile profile)
    {
        var species = _prototypes.Index<SpeciesPrototype>(profile.Species);
        var uid = EntityManager.CreateEntityUninitialized(species.Prototype, location);
        EnsureComp<ExperienceComponent>(uid);
        EntityManager.InitializeAndStartEntity(uid, _transform.GetMapId(location));
        _spawning.SpawnPlayerMob(location, null, profile, null, uid);
        _factions.ClearFactions(uid, dirty: false);
        _factions.AddFaction(uid, RaidFaction);
        return uid;
    }

    private float Skill(float difficulty, bool specialist)
    {
        return Math.Clamp(.20f + difficulty * .48f + (specialist ? .23f : 0f) + _random.NextFloat(0f, .15f), 0f, 1f);
    }

    private void EquipRaider(EntityUid uid, RaidRole role, float difficulty, RaidLoadoutPrototype[] options)
    {
        RaidLoadoutPrototype? generic = null;
        RaidLoadoutPrototype? specialist = null;
        foreach (var option in options)
        {
            if (option.MinimumDifficulty > difficulty)
                continue;

            if (option.Role == role && (specialist == null || option.MinimumDifficulty > specialist.MinimumDifficulty))
                specialist = option;
            else if (option.Role == null && (generic == null || option.MinimumDifficulty > generic.MinimumDifficulty))
                generic = option;
        }

        var selected = specialist != null && (generic == null || specialist.MinimumDifficulty >= generic.MinimumDifficulty)
            ? specialist
            : generic;
        if (selected != null)
            _spawning.EquipStartingGear(uid, _prototypes.Index(selected.Gear));

        PrepareSuit(uid);
    }

    private void OnRunLevelChanged(GameRunLevelChangedEvent args)
    {
        if (args.New != GameRunLevel.PostRound)
            return;

        var query = EntityQueryEnumerator<AutonomousRaidComponent>();
        while (query.MoveNext(out var uid, out var raid))
        {
            if (raid.Phase != RaidPhase.Finished)
                FinishRaid((uid, raid), emit: false);

            raid.Halted = true;
            foreach (var member in raid.Members)
            {
                if (TryComp(member, out HTNComponent? brain))
                    _htn.SetHTNEnabled((member, brain), false);
                StopMoving(member);
            }
        }
    }

    private bool IsOperative(EntityUid uid)
    {
        return !TerminatingOrDeleted(uid) && TryComp(uid, out AutonomousRaiderComponent? npc)
            && !npc.Surrendered && !HasComp<ActorComponent>(uid) && _mobState.IsAlive(uid);
    }
}
