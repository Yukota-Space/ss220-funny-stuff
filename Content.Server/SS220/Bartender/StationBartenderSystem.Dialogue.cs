// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.Text;
using Content.Server.Chat.Systems;
using Content.Shared.Chat;
using Content.Shared.Chemistry.Reagent;
using Content.Shared.Speech;
using Content.Shared.SS220.Bartender;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;

namespace Content.Server.SS220.Bartender;

public sealed partial class StationBartenderSystem
{
    private void OnSpeech(EntityUid uid, StationBartenderComponent bar, ListenEvent ev)
    {
        if (bar.AlarmStarted != null || ev.Obfuscated || !HasComp<ActorComponent>(ev.Source) || HasComp<ActorComponent>(uid)
            || !_mobs.IsAlive(uid) || ev.Message.Length > 256 || CounterFor(uid, bar, ev.Source) == null)
            return;
        if (ev.LanguageMessage is {} language)
        {
            foreach (var node in language.Nodes)
            {
                if (!_languages.CanUnderstand(uid, node.LanguageId))
                    return;
            }
        }

        var words = Words(ev.LanguageMessage?.GetMessage(uid, true, false) ?? ev.Message);
        if (TryComp(ev.Source, out BarConversationComponent? talk) && talk.Bartender == uid)
        {
            if (words is "да" or "ага" or "yes" or "yep" or "the usual")
            {
                Reply(ev.Source, talk, true);
                return;
            }
            if (words is "нет" or "не надо" or "no" or "no thanks")
            {
                Reply(ev.Source, talk, false);
                return;
            }
        }

        if (!ClosestBartender(uid, bar, ev.Source))
            return;

        EnsureMenu();
        var sentence = " " + words + " ";
        string? drink = null;
        foreach (var (alias, id) in _names)
        {
            if (!sentence.Contains(" " + alias + " ", StringComparison.Ordinal))
                continue;
            if (drink != null && drink != id)
            {
                Say(uid, bar, Loc.GetString("ss220-bar-conflict"));
                return;
            }
            drink = id;
            sentence = sentence.Replace(" " + alias + " ", " ", StringComparison.Ordinal);
        }

        if (drink != null)
            Order(uid, bar, ev.Source, drink);
        else if (words is "меню" or "menu")
            Say(uid, bar, Loc.GetString("ss220-bar-title"));
        else if (words is "бармен" or "bartender" or "привет бармен" or "hey bartender")
        {
            if (!HasComp<BarConversationComponent>(ev.Source) && Say(uid, bar, Loc.GetString("ss220-bar-hello")))
                OpenPrompt(uid, ev.Source, false);
        }
    }

    private bool ClosestBartender(EntityUid uid, StationBartenderComponent bar, EntityUid customer)
    {
        var distance = Distance(Transform(customer).Coordinates, uid);
        var query = EntityQueryEnumerator<StationBartenderComponent>();
        while (query.MoveNext(out var other, out var candidate))
        {
            if (other == uid || candidate.AlarmStarted != null || HasComp<ActorComponent>(other) || !_mobs.IsAlive(other)
                || !CustomerAtBar(other, candidate, customer))
                continue;
            var alt = Distance(Transform(customer).Coordinates, other);
            if (alt < distance || alt == distance && other.Id < uid.Id)
                return false;
        }

        return true;
    }

    private static string Words(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (char.IsLetterOrDigit(ch))
                sb.Append(char.ToLowerInvariant(ch) switch { 'ё' => 'е', var c => c });
            else if (sb.Length > 0 && sb[^1] != ' ')
                sb.Append(' ');
        }
        return sb.ToString().TrimEnd();
    }

    private void Order(EntityUid uid, StationBartenderComponent bar, EntityUid player, string drink)
    {
        if (!_prototypes.HasIndex<ReagentPrototype>(drink) || bar.Customer == player)
            return;
        foreach (var job in bar.Orders)
        {
            if (job.Customer == player)
                return;
        }

        var patron = EnsureComp<BarRegularComponent>(player);
        if (patron.NextOrder > _time.CurTime)
            return;
        patron.NextOrder = _time.CurTime + TimeSpan.FromSeconds(4);
        if (bar.Orders.Count >= 4)
        {
            Say(uid, bar, Loc.GetString("ss220-bar-busy"));
            return;
        }

        bar.Orders.Enqueue((player, drink));
        if (TryComp(player, out BarConversationComponent? talk) && talk.Bartender == uid)
            RemComp<BarConversationComponent>(player);
        if (bar.Customer != null || bar.Orders.Count > 1)
            Say(uid, bar, Loc.GetString("ss220-bar-queued"));
    }

    private void UpdateConversations(TimeSpan now)
    {
        var prompts = EntityQueryEnumerator<BarConversationComponent>();
        while (prompts.MoveNext(out var customer, out var talk))
        {
            if (talk.Expires <= now || !TryComp(talk.Bartender, out StationBartenderComponent? bar)
                || bar.AlarmStarted != null || !CustomerAtBar(talk.Bartender.Value, bar, customer))
                RemCompDeferred<BarConversationComponent>(customer);
        }

        var regulars = EntityQueryEnumerator<BarRegularComponent>();
        while (regulars.MoveNext(out var player, out var regular))
        {
            if (regular.NextCheck > now)
                continue;
            regular.NextCheck = now + TimeSpan.FromSeconds(2);
            foreach (var (uid, visit) in regular.Visits)
            {
                if (!TryComp(uid, out StationBartenderComponent? bar))
                    continue;
                if (!CustomerAtBar(uid, bar, player) || !_mobs.IsAlive(uid))
                {
                    visit.AwaySince ??= now;
                    continue;
                }

                if (visit.AwaySince is {} away && now - away >= bar.ReturnInterval)
                {
                    if (bar.AlarmStarted != null || bar.Customer != null || bar.NextSpeech > now || HasComp<BarConversationComponent>(player)
                        || CounterFor(uid, bar, player) == null || !ClosestBartender(uid, bar, player))
                        continue;
                    if (_prototypes.TryIndex<ReagentPrototype>(visit.LastDrink, out var drink))
                    {
                        Say(uid, bar, Loc.GetString("ss220-bar-welcome", ("drink", drink.LocalizedName)));
                        OpenPrompt(uid, player, true);
                    }
                }
                visit.AwaySince = null;
            }
        }
    }

    private void OpenPrompt(EntityUid uid, EntityUid customer, bool repeat)
    {
        var talk = EnsureComp<BarConversationComponent>(customer);
        talk.Bartender = uid;
        talk.Repeat = repeat;
        talk.Expires = _time.CurTime + TimeSpan.FromSeconds(18);
    }

    private void OnEmote(EntityUid player, BarConversationComponent talk, ref EmoteEvent ev)
    {
        if (ev.Emote.ID == "StationBartenderNod")
            Reply(player, talk, true);
        else if (ev.Emote.ID == "StationBartenderShake")
            Reply(player, talk, false);
        else if (!talk.Repeat && CanReply(player, talk, out var uid, out var bar))
        {
            var line = ev.Emote.ID switch
            {
                "Sigh" or "Crying" => "ss220-bar-comfort",
                "Laugh" or "Giggle" => "ss220-bar-cheer",
                "Clap" or "Salute" => "ss220-bar-thanks",
                _ => null
            };
            if (line != null)
            {
                RemComp<BarConversationComponent>(player);
                Say(uid, bar, Loc.GetString(line), true);
            }
        }
    }

    private bool CanReply(EntityUid player, BarConversationComponent talk, out EntityUid uid,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out StationBartenderComponent? bar)
    {
        uid = talk.Bartender.GetValueOrDefault();
        bar = null;
        return talk.Expires > _time.CurTime && talk.Bartender != null && TryComp(uid, out bar)
            && bar.AlarmStarted == null && !HasComp<ActorComponent>(uid) && _mobs.IsAlive(uid)
            && CounterFor(uid, bar, player) != null;
    }

    private void Reply(EntityUid player, BarConversationComponent talk, bool yes)
    {
        if (!CanReply(player, talk, out var uid, out var bar))
            return;
        var repeat = talk.Repeat;
        RemComp<BarConversationComponent>(player);
        if (repeat && yes && TryComp(player, out BarRegularComponent? regular) && regular.Visits.TryGetValue(uid, out var visit))
            Order(uid, bar, player, visit.LastDrink);
        else
            Say(uid, bar, Loc.GetString(repeat ? "ss220-bar-new" : yes ? "ss220-bar-yes" : "ss220-bar-no"), true);
    }

    private bool Say(EntityUid uid, StationBartenderComponent bar, string line, bool important = false)
    {
        if (!important && bar.NextSpeech > _time.CurTime)
            return false;
        bar.NextSpeech = _time.CurTime + TimeSpan.FromSeconds(3);
        _chat.TrySendInGameICMessage(uid, line, InGameICChatType.Speak, ChatTransmitRange.Normal, checkRadioPrefix: false);
        return true;
    }
}
