# © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

"""Bake tangent-space maps offline. Heights are measured in source texels."""

import argparse
import math
from pathlib import Path

from PIL import Image

from station_materials import station_tiles


TEXTURES = Path(__file__).resolve().parents[2] / "Resources" / "Textures"
NORMALS = TEXTURES / "SS220" / "NormalMaps"
TILE_SIZE = 32
NEUTRAL = (128, 128, 255)
PLATE_PATTERNS = (
    "steel", "steel_mini", "steel_mono", "steel_offset", "steel_diagonal",
    "steel_diagonal_mini", "steel_pavement", "steel_pavement_vertical",
    "steel_herringbone",
)
SLAT_PATTERNS = (
    "steel_slats_continuous", "steel_horizontal_slats_bordered",
    "steel_vertical_slats_bordered",
)

# Only structural values differ in height. Painted highlights stay on the face.
PLATE = {
    "303030": -1.6, "454545": -1.35, "5e5e5e": -0.15,
    "6a6a6a": 0.0, "797979": 0.0,
}
SLAT = {
    "424141": -1.55, "555555": -1.30, "787878": -0.22, "7c7c7c": -0.12,
    "818181": 0.0, "848484": 0.0, "898686": 0.0, "8b8989": 0.0, "8d8c8c": 0.0,
}
PLATING = {
    "212126": -1.45, "25252a": -0.80, "313135": -0.35, "303138": -1.15,
    "36373a": -0.35, "35363d": 0.0, "404144": 0.15, "515255": 0.15,
}
HEADER = "# © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt"
SIDECAR = HEADER + "\n\nsrgb: false\npreload: false\nsample:\n  filter: false\n"


def open_rgba(path):
    with Image.open(path) as image:
        return image.convert("RGBA")


def bake(image, heights, tile_strip=True):
    width, rows = image.size
    if tile_strip and (rows != TILE_SIZE or width % TILE_SIZE):
        raise ValueError(f"Expected a horizontal strip of {TILE_SIZE}px tiles, got {image.size}")

    alpha = image.getchannel("A")
    result = Image.new("RGBA", image.size)

    frame_width = TILE_SIZE if tile_strip else width
    for x0 in range(0, width, frame_width):
        for y in range(rows):
            for x in range(x0, x0 + frame_width):
                i = y * width + x
                a = alpha.getpixel((x, y))
                if not a:
                    result.putpixel((x, y), (*NEUTRAL, 0))
                    continue

                def height(dx, dy):
                    # Wrap inside the current variant, never across its neighbours in the strip.
                    if tile_strip:
                        xx, yy = x0 + (x - x0 + dx) % frame_width, (y + dy) % rows
                    else:
                        xx, yy = min(width - 1, max(0, x + dx)), min(rows - 1, max(0, y + dy))
                    if alpha.getpixel((xx, yy)) == 0:
                        return heights[i]
                    return heights[yy * width + xx]

                dx = sum(w * (height(1, k) - height(-1, k)) for k, w in ((-1, 3), (0, 10), (1, 3))) / 32
                dy = sum(w * (height(k, 1) - height(k, -1)) for k, w in ((-1, 3), (0, 10), (1, 3))) / 32
                length = math.sqrt(1 + dx * dx + dy * dy)
                # Image +y is down, tangent +Y is up. +Z faces the viewer.
                rgb = tuple(round(127.5 * (1 + value / length)) for value in (-dx, dy, 1))
                result.putpixel((x, y), (*rgb, a))
    return result


def evidence_board_map():
    source = open_rgba(TEXTURES / "SS220" / "Structures" / "Furniture" / "evidence_board.rsi" / "icon.png")

    def height(pixel):
        r, g, b, a = pixel
        if not a:
            return 0.0
        # The wooden frame and taut threads stand proud of the cork. Ink sits on the paper.
        if (r, g, b) == (73, 47, 30):
            return 1.65
        if (r, g, b) in ((63, 41, 26), (135, 88, 56)):
            return 0.75
        if r >= 210 and g <= 24 and b <= 24:
            return 0.95
        if max(r, g, b) - min(r, g, b) <= 15:
            return 0.24
        return 0.0

    return bake(source, [height(pixel) for pixel in source.getdata()], tile_strip=False)


def material_map(path, palette):
    source = open_rgba(path)
    levels = {tuple(bytes.fromhex(color)): value for color, value in palette.items()}
    try:
        heights = [levels[r, g, b] if a else 0 for r, g, b, a in source.getdata()]
    except KeyError as error:
        raise ValueError(f"{path}: assign a physical height to RGB {error.args[0]}") from error
    return bake(source, heights)


def write_or_check(path, normal, check):
    sidecar = path.with_suffix(path.suffix + ".yml")
    if check:
        with Image.open(path) as stored:
            if stored.mode != "RGBA" or stored.size != normal.size or stored.tobytes() != normal.tobytes():
                raise ValueError(f"{path}: pixels do not match the recipe")
        if sidecar.read_text(encoding="utf-8") != SIDECAR:
            raise ValueError(f"{sidecar}: import settings do not match the recipe")
        return
    path.parent.mkdir(parents=True, exist_ok=True)
    normal.save(path, format="PNG", optimize=True)
    sidecar.write_text(SIDECAR, encoding="utf-8", newline="\n")



def tactical_board_map():
    directory = TEXTURES / "SS220" / "Objects" / "Misc" / "sec_tacmap.rsi"
    source = open_rgba(directory / "map.png")
    coverage = source.getchannel("A")
    bounds = coverage.getbbox()
    if bounds is None:
        raise ValueError("Tactical board has no silhouette")
    for state in ("map_nox", "map_axioma", "map_eclipse"):
        variant = open_rgba(directory / f"{state}.png")
        if variant.size != source.size or variant.getchannel("A").tobytes() != coverage.tobytes():
            raise ValueError(f"{state}: frame can no longer share the tactical board normal map")
    left, top, right, bottom = bounds
    def rim(x, y):
        distance = min(x - left, right - 1 - x, y - top, bottom - 1 - y)
        return 1.15 if distance == 0 else (0.35 if distance == 1 else 0.0)
    heights = [rim(x, y) for y in range(source.height) for x in range(source.width)]
    return bake(source, heights, tile_strip=False)


def bake_station_tiles(check):
    directory = TEXTURES / "SS220" / "Tiles"
    registry = TEXTURES.parent / "Prototypes" / "SS220" / "Tiles" / "station_material_normals.yml"
    rows = []
    unique = {}
    for tile_id, source_name, palette in station_tiles():
        normal = material_map(directory / f"{source_name}.png", palette)
        # An identical image, including alpha and every variant, needs one GPU texture.
        key = normal.size, normal.tobytes()
        if key not in unique:
            unique[key] = source_name
            write_or_check(NORMALS / f"{source_name}.png", normal, check)
        rows.append(f"- type: tileNormalMap\n  id: {tile_id}\n  normal: /Textures/SS220/NormalMaps/{unique[key]}.png")
    content = HEADER + "\n\n" + "\n\n".join(rows) + "\n"
    if check:
        if registry.read_text(encoding="utf-8") != content:
            raise ValueError(f"{registry}: tile bindings do not match material recipes")
    else:
        registry.write_text(content, encoding="utf-8", newline="\n")
    return len(rows), len(unique)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check", action="store_true", help="verify assets without writing")
    parser.add_argument("--height", type=Path, help="custom grayscale height strip, alpha = coverage")
    parser.add_argument("--out", type=Path, help="output PNG for the custom height image")
    parser.add_argument("--sprite", action="store_true", help="single sprite, any size; do not wrap its edges")
    parser.add_argument("--depth", type=float, default=1.5, help="custom strip height range, in texels")
    args = parser.parse_args()
    if bool(args.height) != bool(args.out):
        parser.error("--height and --out must be supplied together")
    if args.sprite and not args.height:
        parser.error("--sprite requires --height and --out")
    if args.height:
        if args.out.suffix.lower() != ".png" or args.out.resolve() == args.height.resolve():
            parser.error("--out must be a new PNG path, different from the height strip")
        if not math.isfinite(args.depth) or args.depth <= 0:
            parser.error("--depth must be a finite positive value")
        source = open_rgba(args.height)
        if any(r != g or r != b for r, g, b, a in source.getdata() if a):
            parser.error("--height needs grayscale values, not colored diffuse pixels")
        heights = [r * args.depth / 255 for r, _, _, _ in source.getdata()]
        write_or_check(args.out, bake(source, heights, tile_strip=not args.sprite), args.check)
        return

    recipes = [
        *((TEXTURES / "SS220" / "Tiles" / f"{name}.png", PLATE) for name in PLATE_PATTERNS),
        *((TEXTURES / "Tiles" / f"{name}.png", SLAT) for name in SLAT_PATTERNS),
        (TEXTURES / "Tiles" / "plating.png", PLATING),
    ]
    for path, palette in recipes:
        write_or_check(NORMALS / path.name, material_map(path, palette), args.check)
    write_or_check(NORMALS / "evidence_board.png", evidence_board_map(), args.check)
    write_or_check(NORMALS / "tactical_board.png", tactical_board_map(), args.check)
    tiles, new_maps = bake_station_tiles(args.check)
    print(f"{'Verified' if args.check else 'Baked'} {len(recipes) + new_maps} tile strips "
          f"(including {tiles} extended tile bindings) and 2 sprite normal maps.")


if __name__ == "__main__":
    main()
