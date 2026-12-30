// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.Globalization;
using Content.Server.Administration;
using Content.Shared.Administration;
using Robust.Shared.Console;

namespace Content.Server.SS220.AutonomousRaid;

[AdminCommand(AdminFlags.Admin)]
public sealed class AutonomousRaidCommand : IConsoleCommand
{
    public string Command => "autonomous_raid";
    public string Description => string.Empty;
    public string Help => Loc.GetString("autonomous-raid-command-help");

    public CompletionResult GetCompletion(IConsoleShell shell, string[] args)
    {
        return args.Length switch
        {
            1 => CompletionResult.FromHint("<0..1>"),
            2 => CompletionResult.FromHintOptions([new CompletionOption("nuclear"), new CompletionOption("assault"), new CompletionOption("bloodline")], "mission"),
            3 when args[1].Equals("bloodline", StringComparison.OrdinalIgnoreCase) || args[1] == "3" => CompletionResult.FromHint("[120+ | 0 | infinite]"),
            _ => CompletionResult.Empty,
        };
    }

    public void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (args.Length is < 1 or > 3
            || !(float.TryParse(args[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var difficulty)
                || float.TryParse(args[0], NumberStyles.Float, CultureInfo.CurrentCulture, out difficulty))
            || !float.IsFinite(difficulty)
            || difficulty is < 0f or > 1f)
        {
            shell.WriteError(Help);
            return;
        }

        RaidMission? mission = null;
        if (args.Length >= 2)
        {
            mission = args[1].ToLowerInvariant() switch
            {
                "nuclear" or "1" => RaidMission.Nuclear,
                "assault" or "2" => RaidMission.Assault,
                "bloodline" or "3" => RaidMission.Bloodline,
                _ => null,
            };
            if (mission == null)
            {
                shell.WriteError(Help);
                return;
            }
        }

        int? seconds = null;
        if (args.Length == 3)
        {
            if (mission != RaidMission.Bloodline || !TryParseBloodlineDuration(args[2], out var duration))
            {
                shell.WriteError(Help);
                return;
            }

            seconds = duration;
        }

        var raids = IoCManager.Resolve<IEntitySystemManager>().GetEntitySystem<AutonomousRaidSystem>();
        if (!raids.TryStartRaid(difficulty, out var count, out var error, mission, seconds))
        {
            shell.WriteError(Loc.GetString(error));
            return;
        }

        shell.WriteLine(Loc.GetString("autonomous-raid-command-success", ("count", count)));
    }

    internal static bool TryParseBloodlineDuration(string value, out int duration)
    {
        duration = 0;
        return value.Equals("infinite", StringComparison.OrdinalIgnoreCase)
            || int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out duration)
            && AutonomousRaidSystem.IsValidBloodlineSeconds(duration);
    }
}

[AdminCommand(AdminFlags.Admin)]
public sealed class AutonomousRaidRecallCommand : IConsoleCommand
{
    public string Command => "autonomous_raid_recall";
    public string Description => string.Empty;
    public string Help => Loc.GetString("autonomous-raid-recall-help");

    public void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        NetEntity? requested = null;
        if (args.Length != 0)
        {
            if (args.Length != 1 || !NetEntity.TryParse(args[0], out var id))
            {
                shell.WriteError(Help);
                return;
            }

            requested = id;
        }

        var raids = IoCManager.Resolve<IEntitySystemManager>().GetEntitySystem<AutonomousRaidSystem>();
        if (raids.TryRecallBloodline(requested, out var recalled, out var error))
            shell.WriteLine(Loc.GetString("autonomous-raid-recall-success", ("id", recalled.ToString())));
        else
            shell.WriteError(Loc.GetString(error));
    }
}

[AdminCommand(AdminFlags.Admin)]
public sealed class AutonomousRaidStatusCommand : IConsoleCommand
{
    public string Command => "autonomous_raid_status";
    public string Description => string.Empty;
    public string Help => "autonomous_raid_status";

    public void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        var raids = IoCManager.Resolve<IEntitySystemManager>().GetEntitySystem<AutonomousRaidSystem>();
        raids.WriteRaidStatus(shell);
    }
}

[AdminCommand(AdminFlags.Admin)]
public sealed class AutonomousRaidTraceCommand : IConsoleCommand
{
    public string Command => "autonomous_raid_trace";
    public string Description => string.Empty;
    public string Help => "autonomous_raid_trace <seconds: 0-600>";

    public void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (args.Length != 1 || !int.TryParse(args[0], out var seconds) || seconds is < 0 or > 600)
        {
            shell.WriteError(Help);
            return;
        }

        var raids = IoCManager.Resolve<IEntitySystemManager>().GetEntitySystem<AutonomousRaidSystem>();
        raids.TraceRaidStatus(seconds);
        shell.WriteLine($"Raid navigation trace: {seconds} seconds.");
    }
}
