// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Content.Server.Atmos.EntitySystems;
using Content.Shared.GameTicking;
using Content.Shared.Ghost;
using Content.Shared.SS220.Acoustics;
using Robust.Shared.Enums;
using Robust.Shared.Network;
using Robust.Shared.Player;

namespace Content.Server.SS220.Acoustics;

public sealed class AcousticPressureSystem : EntitySystem
{
    [Dependency] private readonly AtmosphereSystem _atmosphere = default!;
    [Dependency] private readonly ISharedPlayerManager _players = default!;

    private readonly Dictionary<NetUserId, (EntityUid Entity, byte Pressure)> _sent = new();
    private float _remaining;

    public override void Initialize()
    {
        SubscribeLocalEvent<RoundRestartCleanupEvent>(_ => _sent.Clear());
        _players.PlayerStatusChanged += OnPlayerStatusChanged;
    }

    public override void Shutdown()
    {
        _players.PlayerStatusChanged -= OnPlayerStatusChanged;
    }

    public override void Update(float frameTime)
    {
        _remaining -= frameTime;
        if (_remaining > 0f)
            return;

        _remaining = 0.3f;
        foreach (var session in _players.Sessions)
        {
            if (session.Status != SessionStatus.InGame || session.AttachedEntity is not { } listener)
                continue;

            var fallback = Transform(listener).GridUid == null ? 0f : 100f;
            var kPa = HasComp<GhostComponent>(listener) ? 100f : _atmosphere.GetTileMixture(listener)?.Pressure ?? fallback;
            var pressure = (byte) Math.Clamp(MathF.Round(kPa / 5f), 0f, 20f);
            var state = (listener, pressure);
            if (_sent.TryGetValue(session.UserId, out var previous) && previous == state)
                continue;

            _sent[session.UserId] = state;
            RaiseNetworkEvent(new AcousticPressureEvent(GetNetEntity(listener), pressure), session);
        }
    }

    private void OnPlayerStatusChanged(object? sender, SessionStatusEventArgs args)
    {
        if (args.NewStatus == SessionStatus.Disconnected)
            _sent.Remove(args.Session.UserId);
    }
}
