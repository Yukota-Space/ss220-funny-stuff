// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Content.Shared.SS220.Lighting;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Shared.Prototypes;

namespace Content.Client.SS220.Lighting;

public sealed partial class NormalMapSystem
{
    [Dependency] private readonly IPrototypeManager _prototypes = default!;
    [Dependency] private readonly SpriteSystem _sprites = default!;

    private static readonly ProtoId<ShaderPrototype> SpriteShader = "SS220SpriteNormalMap";
    private bool _spritesEnabled;

    private void InitializeSprites()
    {
        SubscribeLocalEvent<NormalMappedSpriteComponent, ComponentStartup>(OnSpriteStart);
        SubscribeLocalEvent<NormalMappedSpriteComponent, ComponentShutdown>(OnSpriteStop);
    }

    private void OnSpriteStart(Entity<NormalMappedSpriteComponent> ent, ref ComponentStartup args)
    {
        if (_spritesEnabled && TryComp<SpriteComponent>(ent, out var sprite))
            SetLayers(ent, ent.Comp, sprite, true);
    }

    private void OnSpriteStop(Entity<NormalMappedSpriteComponent> ent, ref ComponentShutdown args)
    {
        if (TryComp<SpriteComponent>(ent, out var sprite))
            SetLayers(ent, ent.Comp, sprite, false);
    }

    private void SetSpritesEnabled(bool enabled)
    {
        if (enabled == _spritesEnabled)
            return;

        _spritesEnabled = enabled;
        var query = AllEntityQuery<NormalMappedSpriteComponent, SpriteComponent>();
        while (query.MoveNext(out var uid, out var mapped, out var sprite))
            SetLayers(uid, mapped, sprite, enabled);
    }

    private void SetLayers(EntityUid uid, NormalMappedSpriteComponent mapped, SpriteComponent sprite, bool enabled)
    {
        foreach (var key in mapped.Layers)
        {
            if (!_sprites.LayerMapTryGet((uid, sprite), key, out var index, false) ||
                !_sprites.TryGetLayer((uid, sprite), index, out var layer, false))
                continue;

            if (!enabled)
            {
                if (layer.ShaderPrototype != SpriteShader)
                    continue;

                var owned = layer.Shader;
                sprite.LayerSetShader(index, null, null);
                if (owned is { Mutable: true })
                    owned.Dispose();
                continue;
            }

            // Do not replace a visualizer's shader or an explicitly unshaded layer.
            if (layer.Shader != null || layer.ShaderPrototype != null)
                continue;

            var shader = _prototypes.Index(SpriteShader).InstanceUnique();
            shader.SetParameter("NormalSrgb", mapped.NormalRsi);
            sprite.LayerSetShader(index, shader, SpriteShader.Id);
        }
    }
}
