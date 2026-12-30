// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Robust.Shared.Configuration;

namespace Content.Shared.SS220.CCVars;

public sealed partial class CCVars220
{
    public static readonly CVarDef<bool> NormalMapsEnabled =
        CVarDef.Create("lighting.normal_maps", true, CVar.CLIENTONLY | CVar.ARCHIVE);
}
