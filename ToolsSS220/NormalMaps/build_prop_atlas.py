"""Build and verify the station-prop relief atlas (Python 3, Pillow, NumPy).

All pixels come from the working tree. Only single-frame, single-direction
32 px states are eligible; no assumptions about RSI animation ordering.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import re
import subprocess
from collections import defaultdict
from pathlib import Path

import numpy as np
from PIL import Image

from build_normal_maps import HEADER, SIDECAR, TEXTURES, NORMALS

ROOT = TEXTURES.parents[1]
OUTPUT = NORMALS / "StationProps"
REGISTRY = TEXTURES.parent / "Prototypes/SS220/Tiles/station_sprite_normals.yml"
SIDE = 16
SIZE = 32
SLOTS = SIDE * SIDE
LIMIT = 3000
MAX_PAGES = 12
RSI_NAME = re.compile(r"(?:sprite|rsi):\s*['\"]?([A-Za-z0-9_./ +@-]+?\.rsi)(?=['\"\s#,}\]]|$)")
STATE = re.compile(r"\bstate:\s*['\"]?([A-Za-z0-9_./ +@-]+?)(?=['\"\s#,}\]]|$)")
SKIP = re.compile(r"(^|[_-])(inhand|equipped|worn|light|unlit|lit|emissive|overlay|screen|glow|flashing|spark|indicator|effect|hud|laser|beam|burning|charging|highlight|mask|wire|icon-overlay)([_-]|$)", re.I)
FORBIDDEN = {"Clothing", "Mobs", "Interface", "Effects", "Overlays", "Actions", "Weapons", "MiscellaneousEffects"}


def tracked(path):
    data = subprocess.check_output(["git", "-C", str(ROOT), "ls-files", "-z", "--", path])
    return sorted(p.decode("utf-8") for p in data.split(b"\0") if p)


def candidates():
    # Index actual resource references, not unused RSI sheets dotted around the repo.
    paths, state_names = set(), {"icon", "base", "full"}
    for file in tracked("Resources/Prototypes/**/*.yml"):
        src = (ROOT / file).read_text(encoding="utf-8-sig", errors="replace")
        if ".rsi" in src or "state:" in src:
            paths.update(m.group(1).lstrip("/") for m in RSI_NAME.finditer(src))
            state_names.update(m.group(1) for m in STATE.finditer(src))
    result = []
    for rsi in sorted(paths):
        parts = set(Path(rsi).parts)
        if ("Structures" not in parts and "Objects" not in parts) or parts & FORBIDDEN:
            continue
        meta = TEXTURES / rsi / "meta.json"
        if not meta.is_file():
            continue
        doc = json.loads(meta.read_text(encoding="utf-8-sig"))
        if doc.get("size") != {"x": SIZE, "y": SIZE} or not doc.get("license") or not doc.get("copyright"):
            continue
        if doc["license"] not in {"CC-BY-SA-3.0", "CC0-1.0"}:
            continue
        category = next((k for k in ("Walls", "Furniture", "Machines", "Power", "Doors", "Storage", "Decoration", "Tools", "Devices", "Medical", "Materials", "Food") if k in parts), "Structures" if "Structures" in parts else "Objects")
        states = []
        for state in doc["states"]:
            name = state["name"]
            if (name not in state_names or SKIP.search(name) or "/" in name or "\\" in name
                    or state.get("directions", 1) != 1 or state.get("delays") or not (meta.parent / (name+".png")).is_file()):
                continue
            states.append(name)
        states.sort(key=lambda name: (name not in ("icon", "full", "base", "closed", "idle"), name))
        for rank, name in enumerate(states):
            # Rotate through RSIs before taking their less common states.
            digest = hashlib.sha256((rsi + "/" + name).encode()).digest()
            result.append((rank, category, digest, rsi, name, doc["license"], doc["copyright"]))
    buckets = defaultdict(list)
    for row in sorted(result):
        buckets[row[1]].append(row)
    # Spread selections across families; structure-heavy sets get more turns.
    priorities = ["Walls","Furniture","Machines","Power","Doors","Storage","Decoration","Structures",
                  "Tools","Devices","Medical","Materials","Food","Objects","Furniture","Machines","Structures"]
    positions = defaultdict(int)
    while True:
        yielded = False
        for category in priorities:
            i = positions[category]
            if i < len(buckets[category]):
                yield buckets[category][i]
                positions[category] += 1
                yielded = True
        if not yielded:
            break


def relief(src, category):
    rgba = np.asarray(src, dtype=np.uint8)
    a = rgba[:, :, 3]
    solid = a >= 128
    if solid.sum() < 24:
        return None

    def neighbors(field):
        p = np.pad(field, 1, mode="edge")
        return (p[:-2,1:-1], p[2:,1:-1], p[1:-1,:-2], p[1:-1,2:])
    # Inset bevel follows the actual silhouette, not its rectangular atlas cell.
    inner = solid.copy()
    height = np.zeros(a.shape, dtype=np.float32)
    for depth in (0.5, 0.31, 0.14):
        inner = np.minimum.reduce([inner, *neighbors(inner)])
        height += inner * depth
    rgb = rgba[:,:,:3].astype(np.float32)
    luma = rgb @ np.array([.2126,.7152,.0722], np.float32)
    # Only narrow, relatively neutral dark grooves lower the material. Colored
    # paint and baked white highlights are deliberately not treated as relief.
    top,bottom,left,right = neighbors(luma)
    contrast = np.maximum(np.minimum(top,bottom), np.minimum(left,right)) - luma
    neutral = np.clip(1 - (rgb.max(2) - rgb.min(2))/110, 0, 1)
    depth = .55 if category in ("Walls","Machines","Power","Storage","Tools") else .32
    height -= np.clip((contrast - 18)/80, 0, 1)*neutral*depth*solid

    mask = np.pad(solid, 1, mode="edge")
    ph = np.pad(height, 1, mode="edge")
    def sample(x, y):
        valid = mask[y:y+SIZE,x:x+SIZE]
        return np.where(valid, ph[y:y+SIZE,x:x+SIZE], height)
    dx = sum(w*(sample(2,i)-sample(0,i)) for i,w in enumerate((3,10,3)))/32
    dy = sum(w*(sample(i,2)-sample(i,0)) for i,w in enumerate((3,10,3)))/32
    norm = np.sqrt(1+dx*dx+dy*dy)
    vec = np.stack((-dx/norm,dy/norm,1/norm),axis=2)
    out = np.empty_like(rgba)
    out[:,:,:3] = np.rint((vec+1)*127.5).astype(np.uint8)
    out[a==0,:3] = (128,128,255)
    out[:,:,3]=a
    if np.count_nonzero(np.max(np.abs(out[:,:,:2].astype(np.int16)-128), axis=2) > 4) < 16:
        return None
    return Image.fromarray(out)


def emit(path, data, check):
    b = data.encode("utf-8")
    if path.exists() and path.read_bytes().replace(b"\r\n", b"\n") == b:
        return
    if check:
        raise ValueError(f"Unexpected contents: {path}")
    path.write_bytes(b)


def preserve_previous_layout(pages, origins):
    manifest = OUTPUT/"sources.json"
    if not manifest.exists():
        return
    old = json.loads(manifest.read_text(encoding="utf-8"))
    if old != origins[:len(old)]:
        raise ValueError("Previously generated cell bindings changed")
    for p, page in enumerate(pages):
        count = min(SLOTS, len(old)-p*SLOTS)
        if count <= 0:
            break
        with Image.open(OUTPUT/f"props_{p}.png") as prev:
            if prev.mode != "RGBA" or prev.size != page.size:
                raise ValueError(f"Previous atlas dimensions differ: {p}")
            for i in range(count):
                x,y = SIZE*(i%SIDE), SIZE*(i//SIDE)
                box = (x,y,x+SIZE,y+SIZE)
                if prev.crop(box).tobytes() != page.crop(box).tobytes():
                    raise ValueError(f"Previous normal differs in atlas {p}, cell {i}")


def emit_page(path, page, check):
    if path.exists():
        with Image.open(path) as stored:
            if stored.mode == "RGBA" and stored.size == page.size and stored.tobytes() == page.tobytes():
                return
    if check:
        raise ValueError(f"{path}: packed pixels differ")
    temporary = path.with_name(path.name+".tmp")
    page.save(temporary, format="PNG", optimize=True)
    temporary.replace(path)


def bake_catalog(check, preserve=False):
    existing = len(list(NORMALS.glob("*.png")))
    target = LIMIT - existing
    if not 0 < target <= SLOTS*MAX_PAGES:
        raise ValueError("Unexpected hand-authored catalog size")
    pages, seen, bindings, license_rows = [], set(), [], []
    counts = defaultdict(int)
    for _, group, _, rsi, state, license_id, owner in candidates():
        path = TEXTURES/rsi/(state+".png")
        with Image.open(path) as raw:
            if raw.size != (SIZE,SIZE):
                continue
            src = raw.convert("RGBA")
        normal = relief(src, group)
        if normal is None:
            continue
        key = hashlib.sha256(normal.tobytes()).digest()
        if key in seen:
            continue
        seen.add(key)
        slot = len(seen)-1
        page,index=divmod(slot,SLOTS)
        if index==0:
            pages.append(Image.new("RGBA",(SIZE*SIDE,SIZE*SIDE),(128,128,255,0)))
            bindings.append(defaultdict(dict))
        pages[page].paste(normal, (SIZE*(index%SIDE),SIZE*(index//SIDE)))
        bindings[page]["/Textures/"+rsi][state]=index
        license_rows.append({"page":page,"cell":index,"source":"/Textures/"+rsi+"/"+state+".png","license":license_id,"copyright":owner})
        counts[group]+=1
        if slot+1 == target:
            break
    if len(seen)!=target:
        raise ValueError(f"Only {len(seen)} distinct eligible maps (wanted {target})")
    if preserve:
        preserve_previous_layout(pages, license_rows)
    if not check:
        OUTPUT.mkdir(parents=True,exist_ok=True)
    rows=[HEADER, ""]
    for p, atlas in enumerate(pages):
        filename=f"props_{p}.png"
        out=OUTPUT/filename
        emit_page(out, atlas, check)
        emit(out.with_suffix(".png.yml"), SIDECAR, check)
        rows += ["- type: spriteNormalAtlas",f"  id: StationPropNormals{p}",
                 f"  texture: /Textures/SS220/NormalMaps/StationProps/{filename}", "  states:"]
        for rsi, states in sorted(bindings[p].items()):
            rows.append(f"    {json.dumps(rsi)}: {json.dumps(states,sort_keys=True)}")
        rows.append("")
    attribution = [
        "- files: [" + ", ".join(f'"props_{i}.png"' for i in range(len(pages))) + "]",
        '  license: "CC-BY-SA-3.0"',
        '  copyright: "Derived from CC-BY-SA-3.0 and CC0-1.0 sprites. Cell-by-cell attribution, original notices and exact source paths are listed in sources.json beside these atlases."',
        '  source: "https://github.com/Yukota-Space/ss220-funny-stuff/tree/experimental-cla/Resources/Textures"',
    ]
    emit(OUTPUT/"attributions.yml", "\n".join(attribution)+"\n",check)
    emit(REGISTRY, "\n".join(rows), check)
    emit(OUTPUT/"sources.json", json.dumps(license_rows, ensure_ascii=False, indent=1)+"\n",check)
    print(f"{'Verified' if check else 'Baked'}: {existing} existing PNGs + {len(seen)} distinct sprite maps, {len(pages)} lazy {SIZE*SIDE}px atlas pages; {dict(sorted(counts.items()))}")


if __name__=="__main__":
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check",action="store_true")
    parser.add_argument("--preserve-existing",action="store_true",
                        help="Fail before writing if any prior cell or binding changed.")
    args = parser.parse_args()
    bake_catalog(args.check, args.preserve_existing)
