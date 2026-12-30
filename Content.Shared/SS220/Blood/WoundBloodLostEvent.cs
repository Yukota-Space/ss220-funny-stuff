// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Content.Shared.Chemistry.Components;

namespace Content.Shared.SS220.Blood;

[ByRefEvent]
public readonly record struct WoundBloodLostEvent(Solution Blood, EntityUid? ImpactOrigin);

