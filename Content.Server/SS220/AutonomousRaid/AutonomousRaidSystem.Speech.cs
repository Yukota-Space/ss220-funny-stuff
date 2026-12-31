// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.Numerics;
using Content.Server.Chat.Systems;
using Content.Server.Radio;
using Content.Shared.Chat;
using Content.Shared.Chat.Prototypes;
using Content.Shared.Dataset;
using Content.Shared.IdentityManagement;
using Content.Shared.Movement.Pulling.Components;
using Content.Shared.Pinpointer;
using Content.Shared.Radio;
using Content.Shared.Radio.Components;
using Robust.Shared.Player;
using Content.Shared.Speech;
using Content.Shared.Speech.Components;
using Content.Shared.SS220.AutonomousRaid;
using Content.Shared.SS220.Language.Systems;
using Robust.Shared.Map;
using Robust.Shared.Random;
using Robust.Shared.Prototypes;

namespace Content.Server.SS220.AutonomousRaid;

public sealed partial class AutonomousRaidSystem
{
    [Dependency] private ChatSystem _chat = default!;
    [Dependency] private SharedLanguageSystem _languages = default!;

    private static readonly ProtoId<RadioChannelPrototype> RaidChannel = "Syndicate";
    private const float ConversationRange = 4.7f;

    private void InitializeSpeech()
    {
        SubscribeLocalEvent<AutonomousRaidCaptiveComponent, EmoteEvent>(OnCaptiveEmote);
        SubscribeLocalEvent<AutonomousRaiderComponent, ListenEvent>(OnHearLocal);
        SubscribeLocalEvent<AutonomousRaiderComponent, HeadsetRadioReceiveRelayEvent>(OnHearRadio);
    }

    private void QueueCue(AutonomousRaiderComponent npc, RaidCue cue, EntityUid? subject = null)
    {
        var now = _time.CurTime;
        if (cue == RaidCue.Equipment)
        {
            if (!npc.NeedsAir && !npc.NeedsResupply)
                return;
            cue = npc.NeedsAir ? RaidCue.Breathing : RaidCue.Supplies;
        }
        if (cue == RaidCue.FoundObjective && TryComp(npc.Raid, out AutonomousRaidComponent? raid)
            && raid.Mission.Kind is RaidMission.Assault or RaidMission.Bloodline)
            return;
        if (cue == RaidCue.LostContact)
            subject = npc.Hostile;

        var seen = npc.SpeechHistory.TryGetValue(cue, out var previous);
        npc.SpeechHistory[cue] = (subject, now, previous.NextAllowed);
        if (seen && previous.Subject == subject &&
            (now < previous.NextAllowed || now - previous.LastSignal < TimeSpan.FromSeconds(9)))
            return;

        if (npc.PendingCue is { } queued && now < npc.CueExpires && CuePriority(cue) <= CuePriority(queued)
            && !(queued == RaidCue.RescueStarted && cue == RaidCue.RescueDelivered && npc.CueSubject == subject))
            return;

        npc.PendingCue = cue;
        npc.CueSubject = subject;
        npc.CueExpires = now + TimeSpan.FromSeconds(cue == RaidCue.Contact || CuePriority(cue) >= 4 ? 12 : 5);
    }

    private static int CuePriority(RaidCue cue)
    {
        return cue switch
        {
            RaidCue.Surrender or RaidCue.Critical or RaidCue.MissionSuccess or RaidCue.MissionFailure => 5,
            RaidCue.Breathing or RaidCue.Retreat or RaidCue.Loss or RaidCue.FoundObjective
                or RaidCue.RescueStarted or RaidCue.RescueDelivered => 4,
            RaidCue.Contact or RaidCue.Wounded or RaidCue.Bleeding or RaidCue.Treating or RaidCue.Fear => 3,
            _ => 1,
        };
    }

    private static bool IsRadioCue(RaidCue cue)
    {
        return cue is RaidCue.Radio or RaidCue.Contact or RaidCue.LostContact or RaidCue.Moving
            or RaidCue.Docked or RaidCue.FoundObjective or RaidCue.Retreat or RaidCue.Boarding
            or RaidCue.MissionSuccess or RaidCue.MissionFailure or RaidCue.Breathing
            or RaidCue.Wounded or RaidCue.Bleeding or RaidCue.Critical or RaidCue.Supplies
            or RaidCue.RescueStarted or RaidCue.RescueDelivered;
    }

    private void UpdateSpeech(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid, TimeSpan now)
    {
        var state = npc.Comp;
        if (TrySpeakCaptiveTurn(npc, raid, now))
            return;

        if (state.PendingCue == null && state.Reply == null)
            return;

        if (state.PendingCue != null && now >= state.CueExpires)
            ClearCue(state);
        if (state.Reply != null && now >= state.ReplyExpires)
            state.Reply = null;
        if (now < state.NextSpeech || HasComp<ActorComponent>(npc) || !_blocker.CanSpeak(npc))
            return;

        if (state.Reply != null && (state.PendingCue is not { } queued || CuePriority(queued) <= 1))
        {
            if (SendReply(npc, raid, now))
                return;
        }

        if (state.PendingCue is { } cue)
        {
            var subject = state.CueSubject;
            var priority = CuePriority(cue);
            if (CueStillApplies(npc, raid, cue, subject, now))
            {
                var radio = IsRadioCue(cue) && CanRadio(npc);
                EntityUid? topic = cue switch
                {
                    RaidCue.Contact or RaidCue.LostContact or RaidCue.Loss or RaidCue.Thanks or RaidCue.Treating
                        or RaidCue.FoundObjective or RaidCue.RescueStarted or RaidCue.RescueDelivered => subject,
                    RaidCue.Surrender or RaidCue.Critical or RaidCue.Breathing => npc.Owner,
                    _ => null,
                };
                if (!RepeatedCall(npc, raid, cue, topic, radio, now))
                {
                    if (priority >= 3 && now < (radio ? raid.NextRadio : raid.NextLocalCall))
                        return;

                    if (priority >= 3 || now >= raid.NextRoutineCall && now >= (radio ? raid.NextRadio : raid.NextLocalCall))
                    {
                        var line = ContextLine(npc, raid, cue, subject);
                        Speak(npc, raid, line, radio, subject, cue);
                        raid.RecentCalls[raid.NextCallSlot] = (cue, topic, Transform(npc).Coordinates, radio,
                            now + TimeSpan.FromSeconds(cue is RaidCue.Contact or RaidCue.LostContact ? 12 : 27));
                        raid.NextCallSlot = (raid.NextCallSlot + 1) % raid.RecentCalls.Length;
                        var history = state.SpeechHistory[cue];
                        state.SpeechHistory[cue] = (history.Subject, history.LastSignal,
                            now + TimeSpan.FromSeconds(cue == RaidCue.Contact ? 6 : priority >= 4 ? 24 : 42));
                        if (cue == RaidCue.Contact)
                        {
                            state.ReportedContact = subject;
                            state.ContactReportedAt = now;
                        }
                        PlayCueEmote(npc, cue);
                        DeferDialogue(raid, now + TimeSpan.FromSeconds(priority >= 3 ? 14 : 6));
                        ClearCue(state);
                        return;
                    }
                }
            }
            ClearCue(state);
        }

        SendReply(npc, raid, now);
    }

    private bool SendReply(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid, TimeSpan now)
    {
        if (npc.Comp.Reply is not { } topic || now < (npc.Comp.ReplyRadio ? raid.NextRadio : raid.NextLocalCall))
            return false;

        npc.Comp.Reply = null;
        if (npc.Comp.SpeechAddress is not { } address || TerminatingOrDeleted(address) ||
            HasComp<RaidCaptiveGesturesComponent>(address) ||
            !(npc.Comp.ReplyRadio ? CanRadio(npc) : CanSee(npc, address, ConversationRange)))
            return false;

        var reply = topic;
        if (npc.Comp.Surrendered && topic is RaidCue.ReplyHelp or RaidCue.ReplyStatus)
            reply = RaidCue.Surrender;
        else if (topic == RaidCue.ReplyStatus && npc.Comp.NeedsAir)
            reply = RaidCue.Breathing;
        else if (topic == RaidCue.ReplyStatus && npc.Comp.NeedsTreatment)
            reply = RaidCue.Wounded;
        else if (topic == RaidCue.ReplyWait && npc.Comp.Hostile == null && raid.Phase == RaidPhase.Active)
            npc.Comp.PauseForConversationUntil = now + TimeSpan.FromSeconds(3);

        LocId line = npc.Comp.LastReplyCaller == address && npc.Comp.LastReplyTopic == RaidCue.ReplyMission
            && topic == RaidCue.ReplyMission && now - npc.Comp.LastReplyAt < TimeSpan.FromSeconds(20)
            ? "autonomous-raid-reply-mission-again" : PickCue(npc.Comp, reply);
        npc.Comp.LastReplyCaller = address;
        npc.Comp.LastReplyTopic = topic;
        npc.Comp.LastReplyAt = now;
        npc.Comp.NextReply = now + TimeSpan.FromSeconds(8 + (1f - npc.Comp.Sociability) * 7f);
        Speak(npc, raid, line, npc.Comp.ReplyRadio, address);
        DeferDialogue(raid, now + TimeSpan.FromSeconds(6));
        return true;
    }

    private static void ClearCue(AutonomousRaiderComponent npc)
    {
        npc.PendingCue = null;
        npc.CueSubject = null;
    }

    private bool RepeatedCall(EntityUid speaker, AutonomousRaidComponent raid, RaidCue cue, EntityUid? topic,
        bool radio, TimeSpan now)
    {
        if (cue == RaidCue.Contact && topic is { } target && radio
            && (!raid.Reports.TryGetValue(target, out var heard) || now - heard.SeenAt > TimeSpan.FromSeconds(12)
                || !heard.Position.TryDistance(EntityManager, Transform(target).Coordinates, out var movement) || movement >= 5f))
            return false;

        var origin = Transform(speaker).Coordinates;
        foreach (var call in raid.RecentCalls)
        {
            if (call.Until <= now || call.Cue != cue || call.Topic != topic || call.Radio != radio)
                continue;

            if (radio || origin.TryDistance(EntityManager, call.Origin, out var distance) && distance < ConversationRange * 2)
                return true;
        }

        return false;
    }

    private bool CueStillApplies(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid,
        RaidCue cue, EntityUid? subject, TimeSpan now)
    {
        var state = npc.Comp;
        if (state.Surrendered && cue != RaidCue.Surrender)
            return false;

        return cue switch
        {
            RaidCue.Briefing => raid.Phase == RaidPhase.Briefing && raid.Leader == npc.Owner,
            RaidCue.Radio => raid.Phase is RaidPhase.Inbound or RaidPhase.Outbound,
            RaidCue.Moving => raid.Phase == RaidPhase.Active && state.HasBoarded && _station.GetOwningStation(npc) == raid.Station,
            RaidCue.Boarding => raid.Phase == RaidPhase.Extracting && Transform(npc).GridUid == raid.Shuttle,
            RaidCue.Docked => raid.Phase == RaidPhase.Active && raid.RoutePortal >= 0,
            RaidCue.FoundObjective => raid.Phase == RaidPhase.Active && subject != null &&
                (raid.Mission.Kind == RaidMission.Sabotage ||
                    raid.Mission.Kind is (RaidMission.Theft or RaidMission.Nuclear) && raid.Payload == subject),
            RaidCue.MissionSuccess => raid.Phase == RaidPhase.Finished && raid.ObjectiveAchieved,
            RaidCue.MissionFailure => raid.Phase == RaidPhase.Finished && !raid.ObjectiveAchieved,
            RaidCue.Surrender => state.Surrendered,
            RaidCue.Retreat => raid.Phase == RaidPhase.Extracting && raid.Leader == npc.Owner || state.RetreatUntil > now,
            RaidCue.Critical => Damage(npc) >= 85,
            RaidCue.Wounded => Damage(npc) >= 18,
            RaidCue.Breathing => state.NeedsAir,
            RaidCue.Bleeding => (CompOrNull<Content.Shared.Body.Components.BloodstreamComponent>(npc)?.BleedAmount ?? 0) >= 1.5,
            RaidCue.Contact => subject is { } contact && !TerminatingOrDeleted(contact) && state.Hostile == contact && state.VisibleHostiles.Contains(contact),
            RaidCue.LostContact => subject != null && state.ReportedContact == subject && state.VisibleHostiles.Count == 0
                && now - state.ContactReportedAt < TimeSpan.FromSeconds(30),
            RaidCue.Loss => subject is { } casualty && state.ReportedCasualties.Contains(casualty),
            RaidCue.Fear => state.Stress > .65f && (state.Hostile != null || state.ThreatUntil > now),
            RaidCue.Blocked or RaidCue.Frustration => state.FailedMoves >= 3 || state.RouteBlockedUntil > now,
            RaidCue.Supplies => state.NeedsResupply,
            RaidCue.Treating => subject != null && state.Intent == RaidIntent.Treat && state.Target == subject,
            RaidCue.Stabilized => subject == null && !state.NeedsTreatment,
            RaidCue.RescueStarted => subject is { } patient && !TerminatingOrDeleted(patient) && _mobState.IsCritical(patient)
                && CompOrNull<PullerComponent>(npc)?.Pulling == patient,
            RaidCue.RescueDelivered => subject is { } delivered && !TerminatingOrDeleted(delivered) && !_mobState.IsDead(delivered)
                && Transform(npc).Coordinates.TryDistance(EntityManager, Transform(delivered).Coordinates, out var distance)
                && distance <= ConversationRange,
            RaidCue.Thanks => subject is { } helper && !TerminatingOrDeleted(helper) && CanSee(npc, helper, ConversationRange),
            RaidCue.Assured => state.Intent == RaidIntent.Repair && state.Target is { } machine
                && !TerminatingOrDeleted(machine) && Damage(machine) <= 0f,
            _ => false,
        };
    }

    private LocId ContextLine(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid, RaidCue cue, EntityUid? subject)
    {
        return cue switch
        {
            RaidCue.Briefing => "autonomous-raid-briefing-say",
            RaidCue.Radio when raid.Phase == RaidPhase.Inbound => "autonomous-raid-flight-inbound",
            RaidCue.Radio => "autonomous-raid-flight-outbound",
            RaidCue.Retreat when raid.Phase == RaidPhase.Extracting && raid.Leader == npc.Owner => "autonomous-raid-extraction-call",
            RaidCue.FoundObjective when raid.Mission.Kind == RaidMission.Nuclear => "autonomous-raid-disk-recovered",
            RaidCue.Assured => "autonomous-raid-repair-complete",
            RaidCue.Treating when subject == npc.Owner => "autonomous-raid-treat-self",
            RaidCue.RescueStarted => "autonomous-raid-rescue-started",
            RaidCue.RescueDelivered => "autonomous-raid-rescue-delivered",
            _ => PickCue(npc.Comp, cue),
        };
    }

    private static void DeferDialogue(AutonomousRaidComponent raid, TimeSpan until)
    {
        if (until > raid.NextDialogue)
            raid.NextDialogue = until;
    }

    private LocId PickCue(AutonomousRaiderComponent npc, RaidCue cue)
    {
        return PickSpeechLine(npc, $"AutonomousRaid{cue}");
    }

    private LocId PickSpeechLine(AutonomousRaiderComponent npc, string id)
    {
        if (!_prototypes.TryIndex<LocalizedDatasetPrototype>(id, out var dataset) || dataset.Values.Count == 0)
            return "autonomous-raid-acknowledge";

        var count = dataset.Values.Count;
        var midpoint = Math.Max(1, count / 2);
        var index = count > 1 && _random.Prob(npc.Sociability * .75f + npc.Stress * .20f)
            ? _random.Next(midpoint, count)
            : _random.Next(midpoint);
        if (count > 1 && dataset.Values[index] == npc.LastLine)
            index = (index + 1) % count;

        return dataset.Values[index];
    }

    private void Speak(Entity<AutonomousRaiderComponent> speaker, AutonomousRaidComponent raid, LocId line,
        bool radio, EntityUid? other = null, RaidCue? cue = null)
    {
        if (!_blocker.CanSpeak(speaker) || HasComp<ActorComponent>(speaker))
            return;

        var now = _time.CurTime;
        var npc = speaker.Comp;
        var contact = other is { } subject && !TerminatingOrDeleted(subject) ? Identity.Name(subject, EntityManager) : string.Empty;
        var lostMember = cue == RaidCue.Loss ? other : raid.LastLoss;
        var casualty = lostMember is { } lost && !TerminatingOrDeleted(lost)
            ? Identity.Name(lost, EntityManager) : Loc.GetString("autonomous-raid-absent-comrade");
        var location = Loc.GetString("autonomous-raid-location-unknown");
        if (cue == RaidCue.Contact && other is { } target && npc.Observations.TryGetValue(target, out var observation))
        {
            location = ApproximateLocation(observation.Position);
            npc.Transmitting = target;
            npc.TransmissionPosition = observation.Position;
        }

        var message = Loc.GetString(line,
            ("name", Identity.Name(speaker, EntityManager)),
            ("mission", Loc.GetString(raid.Mission.Briefing)),
            ("contact", contact),
            ("location", location),
            ("casualty", casualty),
            ("past", Loc.GetString(npc.Past)),
            ("motive", Loc.GetString(npc.Motive)),
            ("future", Loc.GetString(npc.Future)),
            ("losses", raid.Casualties)).TrimEnd().TrimEnd('.');
        if (radio && _prototypes.TryIndex(RaidChannel, out var channel))
        {
            message = $":{channel.KeyCode} {message}";
            raid.NextRadio = now + TimeSpan.FromSeconds(3.5);
        }

        EnsureRaidVoice(speaker, raid);
        _chat.TrySendInGameICMessage(speaker, message, InGameICChatType.Speak, ChatTransmitRange.Normal,
            checkRadioPrefix: radio);
        npc.Transmitting = null;
        raid.NextRoutineCall = now + TimeSpan.FromSeconds(12);
        raid.NextLocalCall = now + TimeSpan.FromSeconds(3);
        npc.LastLine = line;
        npc.NextSpeech = now + TimeSpan.FromSeconds(2.2 + Math.Min(message.Length, 120) / 55f);
    }

    private void PlayCueEmote(Entity<AutonomousRaiderComponent> npc, RaidCue cue)
    {
        if (_time.CurTime < npc.Comp.NextEmote)
            return;

        ProtoId<EmotePrototype>? emote = cue switch
        {
            RaidCue.Breathing => "Cough",
            RaidCue.Critical => "Gasp",
            RaidCue.Fear when npc.Comp.Stress > .87f && npc.Comp.Composure < .25f => "Scream",
            RaidCue.Fear => "Gasp",
            RaidCue.Loss when npc.Comp.LostCount > 0 && npc.Comp.Composure < .38f => "Crying",
            RaidCue.Frustration when npc.Comp.Sociability > .6f => "Sigh",
            _ => null,
        };

        if (emote is { } id && _chat.TryEmoteWithChat(npc, id))
            npc.Comp.NextEmote = _time.CurTime + TimeSpan.FromSeconds(36);
    }

    private bool CanRadio(EntityUid speaker)
    {
        if (!_inventory.TryGetSlotEntity(speaker, "ears", out var headset)
            || !TryComp(headset, out ActiveRadioComponent? radio))
            return false;

        return radio.Channels.Contains(RaidChannel);
    }

    private void OnHearLocal(EntityUid uid, AutonomousRaiderComponent component, ListenEvent args)
    {
        if (!args.Obfuscated && args.Source != uid)
            HearSpeech((uid, component), args.Source, args.LanguageMessage, args.Message, radio: false);
    }

    private void OnHearRadio(Entity<AutonomousRaiderComponent> npc, ref HeadsetRadioReceiveRelayEvent args)
    {
        var message = args.RelayedEvent;
        if (message.Channel.ID == RaidChannel && message.MessageSource != npc.Owner)
            HearSpeech(npc, message.MessageSource, message.LanguageMessage, message.Message, radio: true);
    }

    private void HearSpeech(Entity<AutonomousRaiderComponent> npc, EntityUid source, LanguageMessage? language,
        string message, bool radio)
    {
        if (HasComp<RaidCaptiveGesturesComponent>(source))
        {
            if (!radio && TryComp(source, out AutonomousRaidCaptiveComponent? captive)
                && captive.Custodian == npc.Owner && Understands(npc, language))
            {
                var words = language?.GetMessage(npc, true, false) ?? message;
                ReceiveCaptiveReply(source, captive, ClassifyCaptiveWords(words));
            }

            return;
        }

        var squadmate = TryComp(source, out AutonomousRaiderComponent? other) && other.Raid == npc.Comp.Raid;
        if (squadmate)
        {
            if (other!.Transmitting == null)
                return;
        }
        else if (!HasComp<ActorComponent>(source) || _time.CurTime < npc.Comp.NextReply
            || npc.Comp.PendingCue is { } pending && CuePriority(pending) >= 3 || HasComp<ActorComponent>(npc))
            return;

        if (!TryComp(npc.Comp.Raid, out AutonomousRaidComponent? raid) || raid.Halted || !_mobState.IsAlive(npc))
            return;

        if (!(radio ? CanRadio(npc) : CanSee(npc, source, ConversationRange + 1.8f))
            || !Understands(npc, language))
            return;

        if (squadmate)
            ReceiveReport(npc, other!, raid);
        else
            TryQueueReply(npc, raid, source, language?.GetMessage(npc, true, false) ?? message, radio);
    }

    private bool Understands(EntityUid listener, LanguageMessage? message)
    {
        if (message == null)
            return true;

        foreach (var node in message.Nodes)
        {
            if (!_languages.CanUnderstand(listener, node.LanguageId))
                return false;
        }

        return true;
    }

    private void ReceiveReport(Entity<AutonomousRaiderComponent> npc, AutonomousRaiderComponent source,
        AutonomousRaidComponent raid)
    {
        if (source.Transmitting is not { } target || TerminatingOrDeleted(target))
            return;

        var now = _time.CurTime;
        Remember(npc.Comp, target, source.TransmissionPosition, now);
        if (raid.Reports.Count >= MemoryCapacity && !raid.Reports.ContainsKey(target))
            raid.Reports.Clear();
        raid.Reports[target] = (source.TransmissionPosition, now);

        if (npc.Comp.Hostile == null && npc.Comp.Role != Content.Shared.SS220.AutonomousRaid.RaidRole.Pilot
            && npc.Comp.Discipline + npc.Comp.Aggression > 1.15f
            && source.Observations.TryGetValue(target, out var reported) && now - reported.SeenAt < ContactMemory)
        {
            npc.Comp.Hostile = target;
            npc.Comp.LastHostilePosition = source.TransmissionPosition;
            npc.Comp.LastHostileAt = reported.SeenAt;
            npc.Comp.CombatReactionUntil = now + TimeSpan.FromSeconds(.8);
        }
    }

    private void TryQueueReply(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid, EntityUid source,
        string message, bool radio)
    {
        var now = _time.CurTime;
        var name = Identity.Name(npc, EntityManager);
        var firstSpace = name.IndexOf(' ');
        var firstName = name.AsSpan(0, firstSpace >= 0 ? firstSpace : name.Length);
        var addressed = firstName.Length >= 3 && ContainsWord(message, firstName, true);
        var continuing = npc.Comp.LastReplyCaller == source && now - npc.Comp.LastReplyAt < TimeSpan.FromSeconds(20);
        var topic = DetectTopic(message);
        if (topic == RaidCue.ReplyUnknown && (!addressed || !message.Contains('?')))
            return;
        if (!addressed && !continuing && (!CallsForAnswer(message, topic) || radio && raid.Leader != npc.Owner))
            return;

        var distance = float.MaxValue;
        if (!radio && (!Transform(source).Coordinates.TryDistance(EntityManager, Transform(npc).Coordinates, out distance)
            || distance > ConversationRange))
            return;

        var sameRequest = raid.ReplyCaller == source && raid.ReplyEventTopic == topic
            && now - raid.ReplyEventAt < TimeSpan.FromSeconds(.3);
        if (npc.Comp.Reply != null && (!sameRequest || raid.ReplyNominee != npc.Owner))
            return;

        var rank = (addressed ? 4 : continuing ? 2 : 0) + (radio ? 1 : 0);
        if (sameRequest && raid.ReplyNominee is { } previous)
        {
            if (rank < raid.ReplyRank || rank == raid.ReplyRank
                && (distance > raid.ReplyDistance || distance == raid.ReplyDistance && npc.Owner.CompareTo(previous) >= 0))
                return;
            if (TryComp(previous, out AutonomousRaiderComponent? displaced) && displaced.SpeechAddress == source)
                displaced.Reply = null;
        }

        raid.ReplyCaller = source;
        raid.ReplyEventTopic = topic;
        raid.ReplyEventAt = now;
        raid.ReplyNominee = npc;
        raid.ReplyDistance = distance;
        raid.ReplyRank = rank;

        npc.Comp.SpeechAddress = source;
        npc.Comp.ReplyRadio = radio;
        npc.Comp.Reply = topic;
        npc.Comp.ReplyExpires = now + TimeSpan.FromSeconds(8);
    }

    private static readonly (RaidCue Cue, string[] Words)[] ReplyTopics =
    [
        (RaidCue.ReplyHelp, ["помог", "помощ", "медик", "нужен врач", "help", "medic"]),
        (RaidCue.ReplyIdentity, ["кто ты", "кто вы", "как зовут", "who are", "your name"]),
        (RaidCue.ReplyStatus, ["как ты", "ты цел", "ты как", "в порядке", "ранен", "how are", "are you okay"]),
        (RaidCue.ReplyWait, ["подожди", "стой", "постой", "wait", "hold on", "stop"]),
        (RaidCue.ReplyMission, ["зачем", "что здесь", "что вы", "куда вы", "контракт", "why", "mission"]),
        (RaidCue.ReplyGreeting, ["привет", "здравств", "добрый день", "добрый вечер", "hello", "hey"]),
    ];

    private static bool CallsForAnswer(ReadOnlySpan<char> text, RaidCue topic)
    {
        if (text.Contains('?'))
            return true;
        var phrase = text.TrimStart();
        foreach (var (candidate, words) in ReplyTopics)
        {
            if (candidate != topic)
                continue;
            foreach (var word in words)
            {
                if (phrase.StartsWith(word, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            break;
        }

        return false;
    }

    private static RaidCue DetectTopic(string text)
    {
        foreach (var (cue, words) in ReplyTopics)
        {
            foreach (var word in words)
            {
                if (ContainsWord(text, word, char.IsAsciiLetter(word[0]) || word is "стой" or "постой"))
                    return cue;
            }
        }

        return RaidCue.ReplyUnknown;
    }

    private static bool ContainsWord(ReadOnlySpan<char> text, ReadOnlySpan<char> word, bool wholeWord)
    {
        var offset = 0;
        while (offset < text.Length)
        {
            var match = text[offset..].IndexOf(word, StringComparison.OrdinalIgnoreCase);
            if (match < 0)
                break;
            var start = match + offset;
            var end = start + word.Length;
            if ((start == 0 || !char.IsLetterOrDigit(text[start - 1]))
                && (!wholeWord || end == text.Length || !char.IsLetterOrDigit(text[end])))
                return true;
            offset = start + 1;
        }

        return false;
    }

    private string ApproximateLocation(EntityCoordinates coordinates)
    {
        if (_transform.GetGrid(coordinates) is not { } grid || !TryComp(grid, out NavMapComponent? map))
            return Loc.GetString("autonomous-raid-location-unknown");

        var position = _transform.ToCoordinates(grid, _transform.ToMapCoordinates(coordinates)).Position;
        var best = 30f;
        string? text = null;
        foreach (var beacon in map.Beacons.Values)
        {
            var distance = Vector2.DistanceSquared(beacon.Position, position);
            if (distance >= best)
                continue;

            best = distance;
            text = beacon.Text;
        }

        return text ?? Loc.GetString("autonomous-raid-location-unknown");
    }

    private void UpdateDialogue(Entity<AutonomousRaidComponent> raid, TimeSpan now)
    {
        if (raid.Comp.NextDialogue > now)
            return;

        if (raid.Comp.Conversation == null)
        {
            if (!TryPickConversation(raid))
            {
                raid.Comp.NextDialogue = now + TimeSpan.FromSeconds(_random.NextFloat(14, 21));
                return;
            }
        }

        var conversation = raid.Comp.Conversation!;
        if (now >= raid.Comp.ConversationExpires || raid.Comp.Phase != raid.Comp.ConversationPhase
            || !SceneApplies(raid.Comp, conversation.Scene) || !ConversationContextMatches(raid.Comp, conversation))
        {
            EndConversation(raid.Comp, now, false);
            return;
        }

        for (var index = 0; index < raid.Comp.Speakers.Count; index++)
        {
            var uid = raid.Comp.Speakers[index];
            if (!SpeakerMatches(raid.Comp, conversation, uid, index) ||
                index != 0 && !CanSee(uid, raid.Comp.Speakers[0], ConversationRange))
            {
                EndConversation(raid.Comp, now, false);
                return;
            }
        }

        if (now < raid.Comp.NextLocalCall)
        {
            raid.Comp.NextDialogue = raid.Comp.NextLocalCall;
            return;
        }

        if (raid.Comp.DialogueTurn >= conversation.Turns.Count)
        {
            EndConversation(raid.Comp, now, true);
            return;
        }

        var turn = conversation.Turns[raid.Comp.DialogueTurn];
        if (turn.Speaker >= raid.Comp.Speakers.Count || turn.Speaker < 0 || turn.Lines.Count == 0)
        {
            Log.Error($"Invalid autonomous raid dialogue {conversation.ID} turn {raid.Comp.DialogueTurn}.");
            EndConversation(raid.Comp, now, false);
            return;
        }

        var speaker = raid.Comp.Speakers[turn.Speaker];
        var component = Comp<AutonomousRaiderComponent>(speaker);
        if (component.NextSpeech > now)
        {
            raid.Comp.NextDialogue = component.NextSpeech;
            return;
        }

        var line = _random.Pick(turn.Lines);
        Speak((speaker, component), raid.Comp, line, false);
        raid.Comp.DialogueTurn++;
        raid.Comp.NextDialogue = component.NextSpeech + TimeSpan.FromSeconds(_random.NextFloat(.8f, 2.2f));
        if (conversation.Scene == RaidScene.Quiet && raid.Comp.DialogueTurn == conversation.Turns.Count
            && component.Sociability > .73f && now >= component.NextEmote && _random.Prob(.4f))
        {
            _chat.TryEmoteWithChat(speaker, "Laugh");
            component.NextEmote = now + TimeSpan.FromSeconds(36);
        }
    }

    private bool TryPickConversation(Entity<AutonomousRaidComponent> raid)
    {
        var options = raid.Comp.DialogueOptions;
        options.Clear();
        foreach (var option in _prototypes.EnumeratePrototypes<RaidConversationPrototype>())
        {
            if (option.Scene is RaidScene.Briefing or RaidScene.Quiet && raid.Comp.LastIdleConversationPhase == raid.Comp.Phase)
                continue;
            if (!raid.Comp.UsedConversations.Contains(option.ID) && SceneApplies(raid.Comp, option.Scene))
                options.Add(option);
        }

        for (var remaining = options.Count; remaining > 0; remaining--)
        {
            var index = _random.Next(remaining);
            var pick = options[index];
            options[index] = options[remaining - 1];
            if (!TryChooseSpeakers(raid.Comp, pick))
                continue;

            raid.Comp.Conversation = pick;
            raid.Comp.ConversationPhase = raid.Comp.Phase;
            raid.Comp.ConversationLoss = raid.Comp.LastLoss;
            raid.Comp.ConversationExpires = _time.CurTime + TimeSpan.FromSeconds(65);
            raid.Comp.DialogueTurn = 0;
            raid.Comp.UsedConversations.Add(pick.ID);
            return true;
        }

        raid.Comp.Speakers.Clear();
        return false;
    }

    private static bool SceneApplies(AutonomousRaidComponent raid, RaidScene scene)
    {
        return scene switch
        {
            RaidScene.Briefing => raid.Phase == RaidPhase.Briefing,
            RaidScene.Quiet => raid.Phase is RaidPhase.Briefing or RaidPhase.Inbound or RaidPhase.Active,
            RaidScene.Casualty => raid.LastLoss != null && raid.Phase is RaidPhase.Active or RaidPhase.Extracting or RaidPhase.Finished,
            RaidScene.Treatment or RaidScene.Critical => raid.Phase is RaidPhase.Active or RaidPhase.Extracting,
            RaidScene.Extraction => raid.Phase is RaidPhase.Extracting or RaidPhase.Outbound,
            RaidScene.Debrief => raid.Phase == RaidPhase.Finished,
            _ => false,
        };
    }

    private bool TryChooseSpeakers(AutonomousRaidComponent raid, RaidConversationPrototype conversation)
    {
        if (conversation.Participants.Count < 2)
            return false;

        foreach (var anchor in raid.Members)
        {
            raid.Speakers.Clear();
            if (!SpeakerMatches(raid, conversation, anchor, 0))
                continue;

            raid.Speakers.Add(anchor);
            for (var index = 1; index < conversation.Participants.Count; index++)
            {
                foreach (var member in raid.Members)
                {
                    if (raid.Speakers.Contains(member) || !SpeakerMatches(raid, conversation, member, index)
                        || !CanSee(anchor, member, ConversationRange))
                        continue;

                    raid.Speakers.Add(member);
                    break;
                }

                if (raid.Speakers.Count <= index)
                    break;
            }

            if (raid.Speakers.Count == conversation.Participants.Count && ConversationContextMatches(raid, conversation))
                return true;
        }

        return false;
    }

    private bool ConversationContextMatches(AutonomousRaidComponent raid, RaidConversationPrototype conversation)
    {
        if (conversation.Scene == RaidScene.Casualty)
            return raid.LastLoss != null && (raid.Conversation == null || raid.LastLoss == raid.ConversationLoss);
        if (conversation.Scene is not (RaidScene.Critical or RaidScene.Treatment))
            return true;

        foreach (var speaker in raid.Speakers)
        {
            if (TryComp(speaker, out AutonomousRaiderComponent? carer) && carer.Intent == RaidIntent.Treat
                && carer.Target is { } patient && patient != speaker && raid.Speakers.Contains(patient))
                return true;
        }

        return false;
    }

    private bool SpeakerMatches(AutonomousRaidComponent raid, RaidConversationPrototype conversation, EntityUid uid, int index)
    {
        if (!IsOperative(uid) || !TryComp(uid, out AutonomousRaiderComponent? npc)
            || npc.Hostile != null || npc.PerformingEva || npc.Reply != null || !_blocker.CanSpeak(uid)
            || npc.Intent is RaidIntent.Fight or RaidIntent.Rescue or RaidIntent.Captive or RaidIntent.Surrender
            || npc.PendingCue is { } cue && CuePriority(cue) >= 3 || npc.ThreatUntil > _time.CurTime)
            return false;

        var part = conversation.Participants[index];
        if (part.Role is { } role && npc.Role != role || part.Veteran is { } veteran && npc.Veteran != veteran)
            return false;

        if (part.MinDamage > 0 && part.MinDamage > Damage(uid))
            return false;

        return conversation.Scene switch
        {
            RaidScene.Casualty => index != 1 || raid.LastLoss is { } loss && npc.ReportedCasualties.Contains(loss),
            RaidScene.Quiet => Transform(uid).GridUid == raid.Shuttle && !npc.NeedsAir && !npc.NeedsTreatment
                && npc.Intent == RaidIntent.Hold,
            RaidScene.Extraction or RaidScene.Debrief => Transform(uid).GridUid == raid.Shuttle,
            _ => true,
        };
    }

    private void EndConversation(AutonomousRaidComponent raid, TimeSpan now, bool complete)
    {
        if (raid.Conversation is { } conversation && raid.DialogueTurn > 0)
        {
            if (conversation.Scene is RaidScene.Briefing or RaidScene.Quiet)
                raid.LastIdleConversationPhase = raid.ConversationPhase;

            foreach (var speaker in raid.Speakers)
            {
                if (!TryComp(speaker, out AutonomousRaiderComponent? npc))
                    continue;

                npc.Discussed.Add(conversation.ID);
                foreach (var companion in raid.Speakers)
                {
                    if (companion != speaker)
                        npc.Trust[companion] = Math.Clamp(Trust(npc, companion) + (complete ? conversation.TrustChange : .01f), 0f, 1f);
                }
            }
        }

        raid.Conversation = null;
        raid.Speakers.Clear();
        DeferDialogue(raid, now + TimeSpan.FromSeconds(complete ? _random.NextFloat(50, 80) : _random.NextFloat(16, 25)));
    }
}
