using Robust.Shared.Configuration;

namespace Content.Shared.SS220.CCVars;

public sealed partial class CCVars220
{
    public static readonly CVarDef<bool> BloodVisuals =
        CVarDef.Create("graphics.blood_visuals", true, CVar.CLIENTONLY | CVar.ARCHIVE);
}
