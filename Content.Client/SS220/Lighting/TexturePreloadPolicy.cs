// c SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Robust.Shared;
using Robust.Shared.Configuration;

namespace Content.Client.SS220.Lighting;

internal static class TexturePreloadPolicy
{
    private const int SafeRsiAtlasSize = 4096;

    public static void Apply(IConfigurationManager config)
    {
        // Lazy resource loading avoids the 12288px RSI mega-atlas that rendered black
        // on tested hardware. Explicit preload opt-in remains available.
        config.OverrideDefault(CVars.ResTexturePreloadingEnabled, false);
        config.OverrideDefault(CVars.ResRSIAtlasSize, SafeRsiAtlasSize);

        // Only permit the atlas size verified against the current resource geometry.
        if (config.GetCVar(CVars.ResTexturePreloadingEnabled) &&
            config.GetCVar(CVars.ResRSIAtlasSize) != SafeRsiAtlasSize)
        {
            config.SetCVar(CVars.ResRSIAtlasSize, SafeRsiAtlasSize);
        }
    }
}
