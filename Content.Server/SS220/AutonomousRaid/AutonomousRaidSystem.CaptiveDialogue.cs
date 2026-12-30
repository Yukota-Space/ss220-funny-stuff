// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Content.Shared.Chat;
using Content.Shared.SS220.AutonomousRaid;
using Robust.Shared.Player;
using Robust.Shared.Random;

namespace Content.Server.SS220.AutonomousRaid;

public sealed partial class AutonomousRaidSystem
{
    private const float CaptiveTalkRange = 3f;
    private const int CaptiveReplyLimit = 2;

    private void OpenCaptiveDialogue(EntityUid player, AutonomousRaidCaptiveComponent captive, AutonomousRaidComponent raid, TimeSpan now)
    {
        captive.Prompt = raid.LastCaptivePrompt switch
        {
            RaidCaptiveLine.Hearing => RaidCaptiveLine.Question,
            RaidCaptiveLine.Question => RaidCaptiveLine.Hearing,
            _ => _random.Prob(.5f) ? RaidCaptiveLine.Hearing : RaidCaptiveLine.Question,
        };
        raid.LastCaptivePrompt = captive.Prompt;
        captive.PromptSpoken = false;
        captive.PendingLine = captive.Prompt;
        captive.LastReply = null;
        captive.ReplyCount = 0;
        captive.SpeakAfter = now;
        EnsureComp<RaidCaptiveGesturesComponent>(player);
    }

    private void CloseCaptiveDialogue(AutonomousRaidComponent raid)
    {
        if (raid.HostageCaptive is not { } target || TerminatingOrDeleted(target)
            || !TryComp(target, out AutonomousRaidCaptiveComponent? captive)
            || captive.Custodian != raid.HostageCustodian || captive.Restraints != raid.HostageCuffs)
            return;

        captive.PendingLine = null;
        RemComp<RaidCaptiveGesturesComponent>(target);
    }

    private bool CaptiveCanConverse(EntityUid player, AutonomousRaidCaptiveComponent captive, AutonomousRaidComponent raid, TimeSpan now)
    {
        return !raid.Halted && raid.Phase == RaidPhase.Active && raid.HostageStatus == RaidHostageStatus.Holding
            && now < raid.HostageDeadline && raid.HostageCaptive == player && raid.HostageCustodian == captive.Custodian
            && raid.HostageCuffs == captive.Restraints && HasComp<ActorComponent>(player) && _mobState.IsAlive(player)
            && IsOperative(captive.Custodian) && CanSee(captive.Custodian, player, CaptiveTalkRange)
            && HasRaidCuff(player, captive.Restraints);
    }

    private bool TrySpeakCaptiveTurn(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid, TimeSpan now)
    {
        if (raid.HostageStatus != RaidHostageStatus.Holding || raid.HostageCustodian != npc.Owner
            || raid.HostageCaptive is not { } player || !HasComp<RaidCaptiveGesturesComponent>(player)
            || !TryComp(player, out AutonomousRaidCaptiveComponent? captive))
            return false;

        if (npc.Comp.PendingCue is RaidCue.Breathing or RaidCue.Critical or RaidCue.Surrender or RaidCue.Retreat)
            return false;
        if (captive.PendingLine is not { } line || now < captive.SpeakAfter || now < npc.Comp.NextSpeech)
            return true;
        if (now < raid.NextLocalCall && now < captive.SpeakAfter + TimeSpan.FromSeconds(2))
            return true;
        if (!_blocker.CanSpeak(npc) || !CaptiveCanConverse(player, captive, raid, now))
            return false;

        captive.PendingLine = null;
        if (captive.PromptSpoken)
        {
            captive.LastReply = line;
            captive.ReplyCount++;
        }
        else
            captive.PromptSpoken = true;

        var text = PickSpeechLine(npc.Comp, $"AutonomousRaidCaptive{line}");
        Speak(npc, raid, text, radio: false, other: player);
        DeferDialogue(raid, now + TimeSpan.FromSeconds(5));
        return true;
    }

    private void OnCaptiveEmote(EntityUid uid, AutonomousRaidCaptiveComponent captive, ref EmoteEvent args)
    {
        var reply = args.Emote.ID switch
        {
            "RaidCaptiveNod" => RaidCaptiveReply.Yes,
            "RaidCaptiveShakeHead" => RaidCaptiveReply.No,
            "Sigh" or "Crying" => RaidCaptiveReply.Distress,
            "Laugh" => RaidCaptiveReply.Laughter,
            _ => RaidCaptiveReply.None,
        };
        ReceiveCaptiveReply(uid, captive, reply);
    }

    private void ReceiveCaptiveReply(EntityUid player, AutonomousRaidCaptiveComponent captive, RaidCaptiveReply reply)
    {
        if (reply == RaidCaptiveReply.None || !captive.PromptSpoken || captive.PendingLine != null
            || captive.ReplyCount >= CaptiveReplyLimit || !HasComp<RaidCaptiveGesturesComponent>(player))
            return;

        var line = SelectCaptiveReply(captive.Prompt, captive.LastReply, reply);
        if (line == null || line == captive.LastReply || !TryComp(captive.Raid, out AutonomousRaidComponent? raid))
            return;

        var now = _time.CurTime;
        if (!CaptiveCanConverse(player, captive, raid, now))
            return;

        captive.PendingLine = line;
        captive.SpeakAfter = now + TimeSpan.FromSeconds(.8);
    }

    private static RaidCaptiveLine? SelectCaptiveReply(RaidCaptiveLine prompt, RaidCaptiveLine? last, RaidCaptiveReply input)
    {
        return input switch
        {
            RaidCaptiveReply.Yes when last == null => prompt == RaidCaptiveLine.Hearing ? RaidCaptiveLine.Heard : RaidCaptiveLine.Ask,
            RaidCaptiveReply.No when last == null => prompt == RaidCaptiveLine.Hearing ? RaidCaptiveLine.Repeat : RaidCaptiveLine.Quiet,
            RaidCaptiveReply.Distress => RaidCaptiveLine.Distress,
            RaidCaptiveReply.Release => RaidCaptiveLine.Release,
            RaidCaptiveReply.Purpose => RaidCaptiveLine.Purpose,
            RaidCaptiveReply.Identity => RaidCaptiveLine.Identity,
            RaidCaptiveReply.Laughter => RaidCaptiveLine.Laughter,
            RaidCaptiveReply.OtherQuestion when last == RaidCaptiveLine.Ask => RaidCaptiveLine.OtherQuestion,
            _ => null,
        };
    }

    private static RaidCaptiveReply ClassifyCaptiveWords(string message)
    {
        if (message.Length > 160)
            return RaidCaptiveReply.None;

        var original = message.AsSpan().Trim();
        var text = original.TrimEnd(".!?…").TrimEnd();
        foreach (var prefix in CaptiveCourtesyPrefixes)
        {
            if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                text = text[prefix.Length..].TrimStart();
                break;
            }
        }
        if (text.IsEmpty)
            return RaidCaptiveReply.None;

        foreach (var (reply, words) in CaptivePhrases)
        {
            foreach (var word in words)
            {
                if (text.Equals(word, StringComparison.OrdinalIgnoreCase))
                    return reply;
            }
        }

        return original.EndsWith("?") ? RaidCaptiveReply.OtherQuestion : RaidCaptiveReply.None;
    }

    private static readonly string[] CaptiveCourtesyPrefixes = ["пожалуйста, ", "слушай, ", "скажите, ", "скажи, ", "please, "];

    private static readonly (RaidCaptiveReply Reply, string[] Phrases)[] CaptivePhrases =
    [
        (RaidCaptiveReply.Yes, ["да", "ага", "да, слышу", "слышу", "так точно", "хочу", "yes", "yeah", "i can hear you"]),
        (RaidCaptiveReply.No, ["нет", "неа", "не слышу", "не хочу", "вопросов нет", "no", "nope", "no questions"]),
        (RaidCaptiveReply.Distress, ["мне больно", "мне плохо", "мне страшно", "я ранен", "я ранена", "нужен медик", "i'm hurt", "i need a medic"]),
        (RaidCaptiveReply.Release, ["отпустишь", "отпусти", "отпусти меня", "отпустите", "отпустите меня", "отпустите пожалуйста", "ты меня отпустишь", "вы меня отпустите", "меня отпустят", "когда отпустите", "let me go", "will you let me go"]),
        (RaidCaptiveReply.Purpose, ["зачем", "что вам нужно", "чего вы хотите", "зачем я вам", "почему я", "why me", "what do you want"]),
        (RaidCaptiveReply.Identity, ["кто ты", "кто вы", "как тебя зовут", "who are you", "what's your name"]),
    ];
}
