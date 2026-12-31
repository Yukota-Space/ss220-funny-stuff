"""Cross-check each material against its real RSI source and native world-space UVs."""
import hashlib
import json

import numpy as np
import yaml
from PIL import Image

from build_prop_atlas import LIMIT, MAX_PAGES, NORMALS, OUTPUT, REGISTRY, SIDE, SIZE, SLOTS, TEXTURES


def verify():
    origins = json.loads((OUTPUT / "sources.json").read_text(encoding="utf-8"))
    pages = yaml.safe_load(REGISTRY.read_text(encoding="utf-8"))
    cells = {(item["page"], item["cell"]): item for item in origins}
    assert len(cells) == len(origins)
    assert len(cells) + len(list(NORMALS.glob("*.png"))) == LIMIT
    assert (len(cells) + SLOTS - 1) // SLOTS == len(pages)
    assert len(pages) <= MAX_PAGES
    names = {f"props_{i}.png" for i in range(len(pages))}
    assert names == {f.name for f in OUTPUT.glob("props_*.png")}
    assert SLOTS * len(pages) * SIZE**2 * 4 <= 12 * 1024**2
    unique, states_seen, mapped = set(), set(), 0
    worst_error = 0.
    for page, fields in enumerate(pages):
        assert fields["type"] == "spriteNormalAtlas" and fields["id"] == f"StationPropNormals{page}"
        page_slots = [slot for states in fields["states"].values() for slot in states.values()]
        assert sorted(page_slots) == list(range(min(SLOTS, len(origins) - page * SLOTS)))
        path = TEXTURES / fields["texture"].removeprefix("/Textures/")
        assert path.name == f"props_{page}.png"
        settings = yaml.safe_load(path.with_suffix(".png.yml").read_text(encoding="utf-8"))
        assert settings == {"srgb": False, "preload": False, "sample": {"filter": False}}
        with Image.open(path) as atlas:
            assert atlas.mode == "RGBA" and atlas.size == (SIZE * SIDE,) * 2
            for slot in range(len(page_slots), SLOTS):
                x,y = (slot % SIDE) * SIZE, (slot // SIDE) * SIZE
                unused = np.asarray(atlas.crop((x,y,x+SIZE,y+SIZE)))
                assert np.all(unused == [128,128,255,0])
            for rsi, states in fields["states"].items():
                root = TEXTURES / rsi.removeprefix("/Textures/")
                meta = json.loads((root / "meta.json").read_text(encoding="utf-8-sig"))
                for name, slot in states.items():
                    assert (rsi, name) not in states_seen
                    states_seen.add((rsi, name))
                    origin = cells.pop((page, slot))
                    assert origin["source"] == f"{rsi}/{name}.png"
                    assert meta["copyright"] == origin["copyright"] and meta["license"] == origin["license"]
                    state = next(s for s in meta["states"] if s["name"] == name)
                    assert state.get("directions", 1) == 1 and not state.get("delays")
                    with Image.open(root / f"{name}.png") as src:
                        alpha = np.asarray(src.convert("RGBA"))[:, :, 3]
                    # GL origin is lower-left; address centers of the first/last texel.
                    x, y = slot % SIDE, SIDE - 1 - slot // SIDE
                    l, t, r, b = x*SIZE, (SIDE-y-1)*SIZE, (x+1)*SIZE, (SIDE-y)*SIZE
                    px = np.asarray(atlas.crop((l, t, r, b)))
                    assert np.array_equal(px[:, :, 3], alpha)
                    assert np.all(px[alpha == 0, :3] == [128, 128, 255])
                    v = px[:, :, :3].astype(np.float32) / 127.5 - 1
                    error = np.abs(np.linalg.norm(v, axis=2) - 1.).max()
                    worst_error = max(worst_error, float(error))
                    assert error < .008 and v[:, :, 2].min() > 0.
                    assert np.count_nonzero(np.max(np.abs(v[:, :, :2]), axis=2) > .02) >= 8
                    key = hashlib.sha256(px.tobytes()).digest()
                    assert key not in unique
                    unique.add(key)
                    mapped += 1
    assert not cells and mapped == len(origins)
    print(f"OK: {mapped} unique, referenced 32x32 relief maps, validated source alpha, licenses, UV and normalization; max length error {worst_error:.5f}")


if __name__ == "__main__":
    verify()
