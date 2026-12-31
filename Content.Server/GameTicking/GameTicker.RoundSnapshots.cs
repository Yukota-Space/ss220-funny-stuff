using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Content.Server.SS220.RoundSnapshots;
using Content.Shared.Body;
using Content.Shared.Item;
using Content.Shared.Mind;
using Content.Shared.Mind.Components;
using Content.Shared.Mobs.Components;
using Content.Shared.Players;
using Robust.Shared.EntitySerialization;
using Robust.Shared.EntitySerialization.Systems;
using Robust.Shared.Map.Components;
using Robust.Shared.Network;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization.Markdown;
using Robust.Shared.Serialization.Markdown.Mapping;
using Robust.Shared.Serialization.Markdown.Sequence;
using Robust.Shared.Serialization.Markdown.Value;

namespace Content.Server.GameTicking;

public sealed partial class GameTicker
{
    private static string SnapshotBuild => string.Join('/',
        typeof(GameTicker).Module.ModuleVersionId, typeof(MindComponent).Module.ModuleVersionId,
        typeof(MapLoaderSystem).Module.ModuleVersionId);

    internal void SaveRoundSnapshot(string slot) => SaveRoundSnapshot(slot, SnapshotRoot());

    internal void SaveRoundSnapshot(string slot, string root)
    {
        if (RunLevel != GameRunLevel.InRound || _startingRound || CurrentPreset == null ||
            !_map.TryGetMap(DefaultMap, out var main))
            throw new InvalidOperationException(Loc.GetString("ssnapshot-need-round"));

        var options = GetRoundSnapshotOptions();
        var roster = SnapshotRoster();
        MappingDataNode world;
        EnsureComp<RoundSnapshotAnchorComponent>(main.Value);
        try
        {
            if (!_loader.TrySerializeAllEntities(out var serialized, options))
                throw new InvalidDataException(Loc.GetString("ssnapshot-world-failed"));
            world = serialized;
        }
        finally
        {
            RemComp<RoundSnapshotAnchorComponent>(main.Value);
        }

        var header = new SnapshotHeader(RoundSnapshotArchive.Version, SnapshotBuild, RoundDuration().Ticks,
            CurrentPreset.ID, _gameMapManager.GetSelectedMap()?.ID, DisallowLateJoin,
            world.Get<SequenceDataNode>("maps").Count, world.Get<SequenceDataNode>("grids").Count,
            roster, _allPreviousGameRules.Select(p => new SnapshotRule(p.Item1.Ticks, p.Item2)).ToArray(), "");
        VerifyWorld(world, header);
        RoundSnapshotArchive.Save(root, slot, header, world.Write);
        var saved = world.Get<MappingDataNode>("meta").Get<ValueDataNode>("entityCount").Value;
        Log.Info($"Saved slot {slot}: {saved} serialized entities, {header.Maps} maps, {header.Grids} grids, {roster.Length} account bindings (engine-unsavable entities excluded).");
    }

    internal static bool RoundSnapshotEngineAvailable => RoundSnapshotEngine.Available;

    private SerializationOptions GetRoundSnapshotOptions()
    {
        if (!RoundSnapshotEngine.TryCreateOptions(IsDurableRoundEntity, out var options))
            throw new InvalidOperationException(Loc.GetString("ssnapshot-engine-unavailable"));
        return options;
    }

    private string SnapshotRoot() => _resourceManager.UserData.RootDir ??
        throw new InvalidOperationException(Loc.GetString("ssnapshot-no-disk"));

    private SnapshotPlayer[] SnapshotRoster()
    {
        var roster = new List<SnapshotPlayer>();
        var query = AllEntityQuery<MindComponent>();
        while (query.MoveNext(out var uid, out var mind))
        {
            if (mind.UserId is not {} owner)
                continue;
            if (!CanSave(uid) || mind.OwnedEntity is {} body && !CanSave(body) ||
                mind.VisitingEntity is {} visiting && !CanSave(visiting))
                throw new InvalidOperationException(Loc.GetString("ssnapshot-unsavable-mind"));
            roster.Add(new SnapshotPlayer(owner.UserId, mind.OwnedEntity.HasValue, mind.IsVisitingEntity));
        }
        return roster.ToArray();
    }

    private bool IsDurableRoundEntity(EntityUid uid)
    {
        if (HasComp<MindContainerComponent>(uid) || HasComp<MobStateComponent>(uid) || HasComp<MindComponent>(uid))
            return true;
        if (!HasComp<ItemComponent>(uid) && !HasComp<OrganComponent>(uid))
            return false;

        // Inventory inside a backpack, or organs inside a body, may themselves be excluded
        // from map templates. Do not include transient decals, cursors or arbitrary children.
        for (var depth = 0; depth < 64 && TryComp(uid, out TransformComponent? transform); depth++)
        {
            uid = transform.ParentUid;
            if (!uid.IsValid())
                break;
            if (HasComp<MindContainerComponent>(uid) || HasComp<MobStateComponent>(uid))
                return true;
        }
        return false;
    }

    private bool CanSave(EntityUid uid) =>
        TryComp(uid, out MetaDataComponent? meta) && (meta.EntityPrototype?.MapSavable != false || IsDurableRoundEntity(uid));

    internal void LoadRoundSnapshot(string slot) => LoadRoundSnapshot(slot, SnapshotRoot());

    internal void LoadRoundSnapshot(string slot, string root)
    {
        _ = GetRoundSnapshotOptions();
        // Replacing a running world cannot roll back arbitrary ECS startup events. A clean, empty
        // server lobby also guarantees that saved account IDs never displace an existing session.
        if (DummyTicker || _startingRound || RunLevel != GameRunLevel.PreRoundLobby || RoundId == 0 ||
            _playerManager.PlayerCount != 0 || _map.GetAllMapIds().Any() ||
            EntityManager.GetEntities().Any(id => HasComp<MindComponent>(id)))
            throw new InvalidOperationException(Loc.GetString("ssnapshot-need-lobby"));

        RoundSnapshotArchive.Read(root, slot, SnapshotBuild, RestoreRoundWorld);
    }

    private void RestoreRoundWorld(SnapshotHeader header, Stream stream)
    {
        var preset = FindGamePreset(header.Preset);
        if (preset == null || header.Map is {} map && !_gameMapManager.CheckMapExists(map))
            throw new InvalidDataException(Loc.GetString("ssnapshot-missing-content"));

        using var reader = new StreamReader(stream, leaveOpen: true);
        if (DataNodeParser.ParseYamlStream(reader).Single().Root is not MappingDataNode node)
            throw new InvalidDataException(Loc.GetString("ssnapshot-world-failed"));

        VerifyWorld(node, header);
        var options = new MapLoadOptions { ExpectedCategory = FileCategory.Save };
        LoadResult? loaded = null;
        try
        {
            if (!_loader.TryLoadGeneric(node, "round-snapshot", out loaded, options))
                throw new InvalidDataException(Loc.GetString("ssnapshot-world-failed"));
            var primary = loaded.Maps.Single(m => HasComp<RoundSnapshotAnchorComponent>(m.Owner));
            var count = node.Get<MappingDataNode>("meta").Get<ValueDataNode>("entityCount").Value;
            if (!int.TryParse(count, out var expected) || loaded.Entities.Count != expected ||
                loaded.Maps.Count != header.Maps || loaded.Grids.Count != header.Grids ||
                !SnapshotRoster().ToHashSet().SetEquals(header.Players))
                throw new InvalidDataException(Loc.GetString("ssnapshot-incomplete"));
            foreach (var uid in loaded.Entities)
            {
                if (!TryComp<MindComponent>(uid, out var mind) || mind.UserId == null)
                    continue;
                if (mind.OwnedEntity is {} body &&
                    (!TryComp<MindContainerComponent>(body, out var container) || container.Mind != uid))
                    throw new InvalidDataException(Loc.GetString("ssnapshot-incomplete"));
            }
            RemComp<RoundSnapshotAnchorComponent>(primary.Owner);
            CommitRestoredRound(header, preset, primary);
            foreach (var uid in loaded.Entities)
            {
                if (TryComp<MindComponent>(uid, out var mind) && mind.UserId is {} user &&
                    _playerManager.TryGetPlayerData(user, out var player) && player.ContentData() is {} data)
                    data.Mind = uid;
            }
        }
        catch (Exception ex)
        {
            // Component startup may have run arbitrary game code. Never admit this as a valid
            // continuation, and never try a second load or start a new round on top of it.
            Paused = true;
            _startingRound = true;
            _runLevel = GameRunLevel.PreRoundLobby;
            if (loaded != null)
                _loader.Delete(loaded);
            throw new InvalidOperationException(Loc.GetString("ssnapshot-restart", ("error", ex.Message)), ex);
        }
    }

    private void CommitRestoredRound(SnapshotHeader header, Presets.GamePresetPrototype preset, Entity<MapComponent> primary)
    {
        // Reuse this server's new database round ID: historic admin logs and user profiles
        // are not rolled back. Do not run StartRound: that would spawn new crew and rules.
        CurrentPreset = preset;
        Preset = preset;
        Decoy = null;
        if (header.Map != null)
            _gameMapManager.SelectMap(header.Map);
        DefaultMap = primary.Comp.MapId;
        var elapsed = TimeSpan.FromTicks(header.RoundTicks);
        RoundStartTimeSpan = _gameTiming.CurTime - elapsed;
        _roundStartDateTime = DateTime.UtcNow - elapsed;
        DisallowLateJoin = header.LateJoinLocked;
        _allPreviousGameRules.Clear();
        foreach (var rule in header.Rules)
            _allPreviousGameRules.Add((TimeSpan.FromTicks(rule.Ticks), rule.Name));
        RoundLengthMetric.Set(elapsed.TotalSeconds);
        Paused = false;
        RunLevel = GameRunLevel.InRound;
        SendStatusToAll();
        UpdateLateJoinStatus();
        UpdateInfoText();
    }

    private void VerifyWorld(MappingDataNode world, SnapshotHeader header)
    {
        var maps = world.Get<SequenceDataNode>("maps");
        var metadata = world.Get<MappingDataNode>("meta");
        if (metadata.Get<ValueDataNode>("category").Value != nameof(FileCategory.Save)
            || !int.TryParse(metadata.Get<ValueDataNode>("entityCount").Value, out var declared) || declared < 1
            || maps.Count != header.Maps || maps.Count == 0 ||
            world.Get<SequenceDataNode>("grids").Count != header.Grids)
            throw new InvalidDataException(Loc.GetString("ssnapshot-incomplete"));

        var mapIds = maps.Cast<ValueDataNode>().Select(id => id.Value).ToHashSet();
        var owners = new HashSet<Guid>();
        var anchors = 0;
        var seen = 0;
        foreach (var group in world.Get<SequenceDataNode>("entities").Cast<MappingDataNode>())
        {
            var proto = group.Get<ValueDataNode>("proto").Value;
            if (!string.IsNullOrEmpty(proto) && !_prototypeManager.HasIndex<EntityPrototype>(proto))
                throw new InvalidDataException($"Missing entity prototype: {proto}");
            foreach (var ent in group.Get<SequenceDataNode>("entities").Cast<MappingDataNode>())
            {
                seen++;
                if (!ent.TryGet<SequenceDataNode>("components", out var comps))
                    continue;
                foreach (var c in comps.Cast<MappingDataNode>())
                {
                    var type = c.Get<ValueDataNode>("type").Value;
                    if (Factory.GetComponentAvailability(type) != ComponentAvailability.Available)
                        throw new InvalidDataException($"Unavailable saved component: {type}");
                    if (type == "RoundSnapshotAnchor")
                    {
                        if (!mapIds.Contains(ent.Get<ValueDataNode>("uid").Value))
                            throw new InvalidDataException(Loc.GetString("ssnapshot-incomplete"));
                        anchors++;
                    }
                    if (type == "Mind" && c.TryGet<ValueDataNode>("userId", out var user) &&
                        Guid.TryParse(user.Value, out var id) && !owners.Add(id))
                        throw new InvalidDataException(Loc.GetString("ssnapshot-incomplete"));
                }
            }
        }

        if (seen != declared || anchors != 1 || !owners.SetEquals(header.Players.Select(p => p.User)))
            throw new InvalidDataException(Loc.GetString("ssnapshot-incomplete"));
    }
}
