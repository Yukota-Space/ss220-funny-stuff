// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.Numerics;
using Robust.Client.Graphics;

namespace Content.Client.SS220.Visibility;

internal sealed class VisibilityMemoryAtlas : IDisposable
{
    internal const int TexelsPerMeter = 16;
    private const int PageMeters = 8;
    private const int PageTexels = TexelsPerMeter * PageMeters;
    private const int PagesPerAxis = 16;
    private const int Capacity = PagesPerAxis * PagesPerAxis;
    private const int MaxViewPages = 144;

    private static readonly ushort[] Indices = [0, 1, 2, 0, 2, 3];
    private readonly Dictionary<Vector2i, int> _slots = new(Capacity);
    private readonly Page[] _pages = new Page[Capacity];
    private readonly DrawVertexUV2DColor[] _quad = new DrawVertexUV2DColor[4];
    private readonly int[] _visited = new int[MaxViewPages];
    private readonly int[] _clear = new int[MaxViewPages];
    private readonly IRenderTexture _texture;
    private ulong _stamp;
    private int _allocated;
    private bool _empty = true;

    public VisibilityMemoryAtlas(IClyde clyde)
    {
        const int size = PageTexels * PagesPerAxis;
        _texture = clyde.CreateRenderTarget((size, size),
            new RenderTargetFormatParameters(RenderTargetColorFormat.Rgba8Srgb),
            name: "SS220 visibility memory pages");
    }

    private struct Page
    {
        public Vector2i Key;
        public ulong Used;
    }

    internal static bool IsSupportedView(Box2 localBounds)
    {
        return TryRange(localBounds, out _, out _);
    }

    private static bool TryRange(Box2 bounds, out Vector2i min, out Vector2i max)
    {
        min = default;
        max = default;
        if (!float.IsFinite(bounds.Left) || !float.IsFinite(bounds.Right) ||
            !float.IsFinite(bounds.Top) || !float.IsFinite(bounds.Bottom) ||
            MathF.Max(MathF.Max(MathF.Abs(bounds.Left), MathF.Abs(bounds.Right)),
                MathF.Max(MathF.Abs(bounds.Top), MathF.Abs(bounds.Bottom))) > 16_000_000f)
            return false;

        min = new Vector2i((int) MathF.Floor(bounds.Left / PageMeters), (int) MathF.Floor(bounds.Bottom / PageMeters));
        max = new Vector2i((int) MathF.Ceiling(bounds.Right / PageMeters), (int) MathF.Ceiling(bounds.Top / PageMeters));
        var width = (long) max.X - min.X;
        var height = (long) max.Y - min.Y;
        return width > 0 && height > 0 && width * height <= MaxViewPages;
    }

    public void Observe(IRenderHandle handle, IClydeViewport viewport, Box2 bounds, Matrix3x2 anchorToMap,
        Texture source, ShaderInstance erase, ShaderInstance capture)
    {
        if (!TryRange(bounds, out var min, out var max))
            return;

        var stamp = ++_stamp;
        for (var y = min.Y; y < max.Y; y++)
        for (var x = min.X; x < max.X; x++)
        {
            if (_slots.TryGetValue(new Vector2i(x, y), out var slot))
                _pages[slot].Used = stamp;
        }

        var count = 0;
        var clearCount = 0;
        for (var y = min.Y; y < max.Y; y++)
        for (var x = min.X; x < max.X; x++)
        {
            var key = new Vector2i(x, y);
            if (!_slots.TryGetValue(key, out var slot))
            {
                slot = TakeSlot(key, stamp);
                _clear[clearCount++] = slot;
            }

            _visited[count++] = slot;
        }

        var screen = handle.DrawingHandleScreen;
        Exception? failure = null;
        handle.RenderInRenderTarget(_texture, () =>
        {
            try
            {
                screen.SetTransform(Matrix3x2.Identity);
                screen.UseShader(erase);
                if (!_empty)
                {
                    for (var i = 0; i < clearCount; i++)
                        screen.DrawRect(SlotRect(_clear[i]), Color.Black);
                }

                screen.UseShader(capture);
                for (var i = 0; i < count; i++)
                {
                    var slot = _visited[i];
                    var region = SlotRect(slot);
                    var tile = LocalRect(_pages[slot].Key);
                    SetVertex(0, region.BottomLeft, tile.BottomLeft);
                    SetVertex(1, region.BottomRight, tile.BottomRight);
                    SetVertex(2, region.TopRight, tile.TopRight);
                    SetVertex(3, region.TopLeft, tile.TopLeft);
                    screen.DrawPrimitives(DrawPrimitiveTopology.TriangleList, source, Indices, _quad);
                }
                screen.UseShader(null);
            }
            catch (Exception e)
            {
                // Return through Clyde's render-target pop before failing the observation.
                failure = e;
            }
        }, _empty ? Color.Transparent : null);
        if (failure != null)
            throw new InvalidOperationException("Failed to update the visibility atlas.", failure);
        _empty = false;

        void SetVertex(int i, Vector2 target, Vector2 local)
        {
            var pixel = viewport.WorldToLocal(Vector2.Transform(local, anchorToMap));
            var uv = pixel / (Vector2) viewport.Size;
            _quad[i] = new DrawVertexUV2DColor(target, new Vector2(uv.X, 1f - uv.Y), Color.White);
        }
    }

    public void Recall(DrawingHandleWorld handle, Box2 bounds, Matrix3x2 anchorToMap, ShaderInstance hidden)
    {
        if (_empty || !TryRange(bounds, out var min, out var max))
            return;

        handle.SetTransform(anchorToMap);
        handle.UseShader(hidden);
        for (var y = min.Y; y < max.Y; y++)
        for (var x = min.X; x < max.X; x++)
        {
            var key = new Vector2i(x, y);
            if (!_slots.TryGetValue(key, out var slot))
                continue;

            var region = SlotRect(slot);
            // Never sample the neighbouring page, including at a rotated page edge.
            var inset = new UIBox2(region.TopLeft + new Vector2(0.5f), region.BottomRight - new Vector2(0.5f));
            handle.DrawTextureRectRegion(_texture.Texture, LocalRect(key), Color.White, inset);
        }
        handle.UseShader(null);
        handle.SetTransform(Matrix3x2.Identity);
    }

    private int TakeSlot(Vector2i key, ulong stamp)
    {
        int slot;
        if (_allocated < Capacity)
        {
            slot = _allocated++;
        }
        else
        {
            slot = 0;
            for (var i = 1; i < Capacity; i++)
            {
                if (_pages[i].Used < _pages[slot].Used)
                    slot = i;
            }
            _slots.Remove(_pages[slot].Key);
        }
        _pages[slot] = new Page { Key = key, Used = stamp };
        _slots.Add(key, slot);
        return slot;
    }

    private static UIBox2 SlotRect(int slot)
    {
        var offset = new Vector2(slot % PagesPerAxis * PageTexels, slot / PagesPerAxis * PageTexels);
        return UIBox2.FromDimensions(offset, new Vector2(PageTexels));
    }

    private static Box2 LocalRect(Vector2i key) =>
        Box2.FromDimensions((Vector2) key * PageMeters, new Vector2(PageMeters));

    public void Dispose() => _texture.Dispose();
}