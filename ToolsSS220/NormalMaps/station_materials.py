# © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

"""Material-specific height recipes. Color IDs refer to the artists' diffuse palettes."""

PAVING = (
    "california", "eight_bricks", "mixed_bricks", "mixed_bricks_mini",
    "mixed_pavement_horizontal", "mixed_pavement_vertical", "shifted_eight_bricks",
    "shifted_mini_horizontal", "shifted_mini_vertical",
)
CERAMIC = ("", "horizontal", "mini", "mini_horizontal", "mini_vertical", "mono", "vertical")
SERVICE = ("", "horizontal", "mini", "mono", "vertical", "drain_horizontal", "drain_middle", "drain_vertical")


def palette(colors, levels):
    return dict(zip(colors.split(), levels, strict=True))


def variants(prefix, base_id, suffixes, colors, levels, *, root_id=None, extra=None):
    material = palette(colors, levels)
    if extra:
        material.update(extra)
    for suffix in suffixes:
        source = prefix + ("_" + suffix if suffix else "")
        tail = "".join(word.title() for word in suffix.split("_"))
        yield (base_id + tail if suffix else root_id or base_id), source, material


def station_tiles():
    paving_depth = (-1.6, -1.35, -0.15, 0, 0)
    for metal, colors in (
        ("steel", "303030 454545 5e5e5e 6a6a6a 797979"),
        ("dark", "202022 28282a 2f2f32 36373a 3e3f42"),
        ("white", "424242 5e5e5e 7a7a7a 969696 a4a4a4"),
    ):
        yield from variants(metal, "Floor" + metal.title(), PAVING, colors, paving_depth)

    # Glossy diagonal painted streaks share the height of the ceramic face.
    for prefix, normal_id, colors in (
        ("freezer", "FloorFreezer", "5c6c70 717c84 888d96 a0a0a7 b7b6b9 cccccc"),
        ("sanitary", "FloorSanitary", "414958 576975 6c8c93 8aa8a7 a7beb7 bfd9d1"),
        ("sanitary_dark", "FloorSanitaryDark", "0e0e11 201c21 312b2d 403d3b 4d4e4b 676964"),
        ("showroom", "FloorShowroom", "21252c 323b43 43555b 557072 668a86 7b9d93"),
    ):
        yield from variants(prefix, normal_id, CERAMIC, colors, (-0.95, -0.78, -0.1, 0, 0, 0))

    for prefix, normal_id, root_id, colors, extra in (
        ("steel_maint", "FloorSteelMaint", "FloorTechMaint2", "1f1f1f 2e2e2e 3d3d3d 4d4d4d 5c5c5c", {}),
        ("tech_maint", "FloorTechMaint", "FloorTechMaint", "0e0e11 201c21 312b2d 403d3b 4d4e4b", {}),
        ("grating_maint", "FloorGratingMaint", "FloorTechMaint3", "2c2620 3f372c 514938 645c44 777150", {"4d4534": -0.4}),
    ):
        yield from variants(prefix, normal_id, SERVICE, colors, (-1.8, -1.35, -0.26, 0, 0), root_id=root_id, extra=extra)

    # Checker colors are decoration; both halves receive the same shallow bevel.
    white = "7a7a7a 969696 a4a4a4"
    for normal_id, source, painted in (
        ("FloorBar", "bar", "ab4d49 c06f6d d19694"),
        ("FloorSteelCheckerLight", "cafeteria", "5e5e5e 6a6a6a 797979"),
        ("FloorKitchen", "kitchen", "5e5e5e 6a6a6a 797979"),
        ("FloorKitchenRed", "kitchen_red", "570d17 6e0b18 86101f"),
    ):
        yield normal_id, source, palette(f"303030 454545 {white} {painted}", (-0.7, -0.55, -0.1, 0, 0, -0.1, 0, 0))

    # The two dark joint colors separate boards. Grain and varnish stay flat.
    for shade, colors in (
        ("", "34210e 3a2314 472e15 4c3117 55391a 5e4020"),
        ("black", "140f0c 1c1410 211813 261b15 2e211a 33251d"),
        ("dark", "231914 2c1f19 36271f 402e24 4b362b 543c30"),
        ("light", "59452e 70573a 8a6c47 a37f54 c09563 d5a66e"),
        ("red", "321310 401814 4e1e19 5d241d 6d2a23 792f27"),
    ):
        yield from variants("wood_parquet", "FloorWoodParquet", [shade], colors, (-0.7, -0.45, 0, 0, 0, 0))
