# Карты нормалей пола и статичных спрайтов

Освещение мелкого рельефа на клиенте не меняет цвет спрайта, геометрию или коллизии. Карта нормалей хранит направление поверхности. Плоскость: RGBA (128, 128, 255, 255); +X вправо в PNG, +Y вверх, +Z к зрителю. Альфа задаёт покрытие. Цветовые профили, sRGB и сглаживание для таких карт не применяются.

## Добавить материал

1. Найдите фактический `sprite` и `variants` прототипа тайла, учитывая наследование. Размер одного кадра этой станции 32×32. Варианты идут **слева направо**, в том же порядке и количестве, что у исходной текстуры. Не масштабируйте и не переставляйте кадры.
2. Нарисуйте соответствующую карту высот в градациях серого: тёмное утоплено, светлое выступает. Не копируйте в неё окраску, тень или блик. Перенесите альфу исходного тайла. Либо нарисуйте готовые RGB-нормали напрямую.
3. Для карты высот используйте Python 3 и Pillow. В примере глубина рельефа 1,5 пикселя исходного изображения:

   ```text
   python ToolsSS220/NormalMaps/build_normal_maps.py --height panel_height.png --out Resources/Textures/SS220/NormalMaps/panel.png --depth 1.5
   ```

   Утилита создаёт PNG и `panel.png.yml` с линейным цветом, выборкой ближайшего пикселя и без предзагрузки. Фильтр вычисляет наклон только внутри текущего варианта с повторением его края. Прозрачные пиксели не создают ложную каёмку. Для нарисованной вручную карты скопируйте `.png.yml` у соседней.
4. Зарегистрируйте карту в `Resources/Prototypes/SS220/Tiles/normal_maps.yml`. `id` задаёт **точное** имя существующего прототипа тайла. Для разных тайлов с одной геометрией можно переиспользовать PNG. Пример существующей регистрации:

   ```yaml
   - type: tileNormalMap
     id: FloorSteel
     normal: /Textures/SS220/NormalMaps/steel.png
   ```

5. Для нового ассета добавьте источник, автора и лицензию в `Resources/Textures/SS220/NormalMaps/attributions.yml`. Проверьте два варианта рядом и осветите тайл поочерёдно с противоположных сторон. На выпуклости освещённая кромка должна смениться; на плоском участке оттенок не должен меняться от включения карт.

## Воспроизвести комплект

```text
python ToolsSS220/NormalMaps/build_normal_maps.py
python ToolsSS220/NormalMaps/build_normal_maps.py --check
```

Для пола есть 13 карт: девять рисунков стальных панелей (у тёмной и белой отделки та же геометрия), три полосы по четыре варианта реек и подпольная обшивка. Для этих пиксельных материалов в утилите явно заданы структурные цвета и их высоты; рисованные блики и окраска не превращаются в дополнительные выступы. Неизвестный цвет при изменении исходника вызывает ошибку, а не случайный рельеф. Параметр `--check` ничего не записывает: сверяет RGBA-пиксели, размер и настройки импорта с рецептом.

## Карта для статичного спрайта

Пример уже в игре: `EvidenceBoard` (доска с заметками). В дереве прототипов смотрите `Resources/Prototypes/SS220/Entities/Structures/Furniture/evidence_board.yml`. На поверхность пробки выступают рамка, листы бумаги и нити, а цвет чернил не влияет на высоту.

1. Для одного кадра используйте `--sprite` вместе с `--height` и `--out`. Размер PNG должен в точности совпадать с **кадром** исходного спрайта; у доски это 64×32, а не два тайла 32×32. Края спрайта не закольцовываются.
2. Укажите целевой слой в `NormalMappedSprite.layers` и назначьте ему такой же ключ `map` в `Sprite.layers`. Перед ним поместите слой `texture` с картой нормалей и `copyToShaderParameters`. Он передаёт `NormalSheet` и `NormalRect` в целевой слой, а не рисуется поверх мебели.
3. Оставьте `Icon` с исходным RSI и состоянием, чтобы в меню появления был виден предмет, а не синяя служебная текстура. Не сдвигайте индексы слоёв в чужом визуализаторе. Этот пример рассчитан на одно неподвижное состояние, не на анимацию персонажа.

## Расширенные материалы станции

`station_materials.py` задаёт материал по палитре исходного PNG, а не по яркости: у кафеля бара, кухни и медотсека краска и блики лежат на одной высоте; темнее и глубже именно швы. Обшивка техтоннелей имеет более глубокие пазы. У паркета понижены стыки, а блеск лака остаётся плоским. Неизвестный цвет источника останавливает сборку и требует проверить новый рисунок.

Утилита записывает дополнительные привязки в `Resources/Prototypes/SS220/Tiles/station_material_normals.yml`. Не редактируй его вручную: укажи имя реального прототипа и источник в рецепте и запусти генератор. Если совпадают размер и все RGBA-пиксели вычисленной карты, перекрашенные варианты ссылаются на одну текстуру. Если меняется хотя бы один шов или кадр, текстуру нельзя переиспользовать.

После расширения покрыто 120 прототипов тайлов: исходные 32 плюс 88 дополнительных. Для последних достаточно 42 PNG-полос. Четыре тактических стола используют одну карту рамки: напечатанная схема остаётся плоской. Утилита проверяет совпадение размеров и альфы всех четырёх состояний RSI. Глобальная настройка нормалей и поведение остальных спрайтов не менялись.


## Station prop atlases

The `spriteNormalAtlas` registry maps the **actual RSI resource path and state**
to a cell in twelve 512×512 RGBA atlases. The 2943 distinct cells cover single-frame,
single-direction, 32×32 station props; animated, directional, emissive and custom
shader layers keep their original materials. This complements the 57 standalone
floor/sprite maps; there are 3000 normal maps, not 3000 standalone PNGs.

The client looks up visible sprites in the spatial tree and binds immutable
materials only for the native entity drawing pass. Individual cells and pages
are loaded on demand. Twelve fully loaded pages use 12 MiB of RGBA texels (exclusive
of drivers and cached materials); no per-entity copies of these textures are made.

Build from the repository root with Python 3, Git, Pillow and NumPy:

```text
python ToolsSS220/NormalMaps/build_prop_atlas.py
python ToolsSS220/NormalMaps/build_prop_atlas.py --check
python ToolsSS220/NormalMaps/verify_prop_atlas.py
```

When increasing the catalog size, run the builder with `--preserve-existing` to fail before writing if a previous cell or binding would change.

The last command also uses PyYAML. It checks original alpha pixel-for-pixel,
RSI geometry, atlas coordinates, unique material data, finite unit normals and
source attribution. Each added cell is derived from a CC-BY-SA-3.0 or CC0-1.0
sprite from this checkout. See `StationProps/sources.json` for exact paths and
per-cell author notices.

Texture startup uses on-demand loading by default to avoid the engine's large
RSI meta-atlas failing on supported hardware. This does not disable normal maps.
Explicitly opting in with `--cvar res.texturepreloadingenabled=true` selects a
4096-pixel RSI atlas, geometrically verified against the current asset catalog;
that optional route still requires live hardware verification.
