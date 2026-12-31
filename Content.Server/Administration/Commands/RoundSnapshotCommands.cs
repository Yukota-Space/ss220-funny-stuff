using System;
using Content.Server.GameTicking;
using Content.Server.SS220.RoundSnapshots;
using Content.Shared.Administration;
using Robust.Shared.Console;

namespace Content.Server.Administration.Commands;

public abstract class RoundSnapshotCommand : LocalizedEntityCommands
{
    [Dependency] private readonly GameTicker _ticker = default!;
    protected abstract bool IsLoad { get; }

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        var slot = args.Length == 0 ? "latest" : args[0];
        if (args.Length > 1 || !RoundSnapshotArchive.ValidSlot(slot))
        {
            shell.WriteError(Loc.GetString("ssnapshot-invalid-slot"));
            return;
        }

        try
        {
            if (IsLoad)
                _ticker.LoadRoundSnapshot(slot);
            else
                _ticker.SaveRoundSnapshot(slot);
            shell.WriteLine(Loc.GetString(IsLoad ? "ssnapshot-loaded" : "ssnapshot-saved", ("slot", slot)));
        }
        catch (Exception e)
        {
            Logger.GetSawmill("round-snapshot").Error($"{Command} {slot}: {e}");
            shell.WriteError(Loc.GetString("ssnapshot-error", ("error", e.Message)));
        }
    }
}

[AdminCommand(AdminFlags.Server)]
public sealed class SSaveCommand : RoundSnapshotCommand
{
    public override string Command => "ssave";
    protected override bool IsLoad => false;
}

[AdminCommand(AdminFlags.Server)]
public sealed class SLoadCommand : RoundSnapshotCommand
{
    public override string Command => "sload";
    protected override bool IsLoad => true;
}
