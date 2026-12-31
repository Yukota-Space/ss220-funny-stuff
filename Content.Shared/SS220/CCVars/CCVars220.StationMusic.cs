using Robust.Shared.Configuration;

namespace Content.Shared.SS220.CCVars;

public sealed partial class CCVars220
{
    public static readonly CVarDef<bool> StationMusicEnabled =
        CVarDef.Create("station_music.enabled", true, CVar.SERVERONLY | CVar.ARCHIVE);

    public static readonly CVarDef<int> StationMusicCooldown =
        CVarDef.Create("station_music.cooldown_seconds", 90, CVar.SERVERONLY | CVar.ARCHIVE);
}