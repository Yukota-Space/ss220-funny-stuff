// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Robust.Shared.Configuration;

namespace Content.Shared.SS220.CCVars;

public sealed partial class CCVars220
{
    public static readonly CVarDef<bool> StationAcoustics =
        CVarDef.Create("audio.station_acoustics", true, CVar.CLIENTONLY | CVar.ARCHIVE);

    public static readonly CVarDef<float> StationEchoMultiplier =
        CVarDef.Create("audio.station_echo_multiplier", 1f, CVar.CLIENTONLY | CVar.ARCHIVE);
}
