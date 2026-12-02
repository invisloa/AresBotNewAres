# Legend of Ares visual environment

Snapshot of `C:\Reforgix\Legend of Ares` from December 2, 2026. The installed client reports file version `1.0.0.181` and `Ares.ini` reports `Version=144`. The [file inventory](legend-of-ares-visual-files.csv) records the source-relative paths, live SHA-256 hashes, and backup evidence for 1,421 confirmed files, including 38 `.dxt` textures. It includes the meshes, effects, and tables needed to reproduce the textures in use.

The initial audit enumerated 6,061 textures across the game asset directories and compared documented changes with the live files. A clean copy of this exact build was unavailable for a complete stock-to-live comparison. Recent textures outside the backup manifests include the four `FX/Particle/warn_{fill,ring}_{blue,red}_256_0000.dxt` files, the `Item/{1111,1211,2111,2211}_1500_{1,3,4}.dxt` files, and `UI/icons/icon_200115.dxt` through `icon_200120.dxt` plus `icon_200115_sp.dxt`. Those files are present in the source installation, but their origins are unconfirmed. The full-folder transfer below carries those files too.

## Ground drops and item textures


The item table stores the ground bundle in zero-based column 50 and the grade in column 56. `DATA/BattomItem.tbl` maps bundle IDs to the models in `object`. Transfer both tables together, along with the assets they reference. The color values below describe the texture pixels. In-game lighting can affect how they appear.

| What changes | Active texture or resource | Appearance and coverage |
| --- | --- | --- |
| Aquamarine loot marker | `object/bundle_selected_white.dxt`, with its `.n3object`, `.n3shape`, and `.n3pmesh` | Opaque aquamarine `#00FFAA`, on a 0.6 × 0.6 × 0.6 cube. Bundle 30 covers **1,332 entries** in the table: G4 6, G5 8, G6 3, G7 194, G8 103, G9 568, and G10 450. |
| G4–G6 jewelry | Same aquamarine bundle 30 | Case-insensitive whole name tokens `necklace`, `ring`, and `bracelet`, including plurals and underscore-separated names such as `GM_Ring`. Earrings are a separate item type. All 17 matches previously used bundle 3. See the item IDs below. |
| Sleek Warder and Sleek Tase | Original `object/BUNDLE_SHIELD.n3object` | Shield drop, bundle 17. Restored G9 entries 2308 and 2334 for Sleek Warder and 2303 and 2333 for Sleek Tase. |
| Scroll of Destruction and Scroll of Protection | `object/bundle_paperg.dxt`, `object/bundle_paperb.dxt`, and the corresponding `bundle_paper*_bundle_paper*.n3pmesh` assets | Opaque DeepPink `#FF1493` on 0.6-unit cubes for drops that use bundles 6 and 7. Scroll of Destruction (+7), ID 1273, and Scroll of Protection (+5), ID 1274, are G7 and use the aquamarine marker. |
| Mark of Discovery and the shared quest bundle | `object/bundle___quest.dxt` | DeepPink `#FF1493` on the existing crystal shape, bundle 29. This bundle has 1,289 current item entries, including Mark of Discovery, ID 9327. |
| Cursed Candle | `object/bundle_cursed_candle.dxt` and matching model, shape, mesh, animation, and collision assets | DeepPink cube, private bundle 31 for ID 9812. |
| Goblin Crest | `object/bundle_goblin_crest.dxt` and matching model, shape, mesh, animation, and collision assets | DeepPink cube, private bundle 32 for ID 3518. |
| Vital Core | `object/bundle_vital_core.dxt` and matching model, shape, mesh, animation, and collision assets | Aquamarine cube, private bundle 33 for ID 9050. It is separate from the bundle 30 count. |
| White potion drops | `object/bundle_podo_white.dxt`, `object/bundle_sage_silver.dxt` | White and gray parts darkened to black, with colored details retained. Other drops that reference these textures share the change. |
| Ground-drop glow | `FX/bundle_item_bora_fxh.fxb` | Empty effect bundle removes the shared stars and smoke. |

| Grade | Jewelry with aquamarine drops |
| --- | --- |
| 4 | Ring of Mekan (596), Ring of Rohen (598), Bracelet of Gaisen (600), Bracelet of Meros (602), Necklace of Tersion (604), Necklace of Hassen (606) |
| 5 | Ring of Owen (607), Bracelet of Jacken (609), Necklace of Nemier (611), Eileen's Ring (3401), Edith's ring (3410), Ring of Muto (3503), Necklace of Muto (3504), GM_Ring (3981) |
| 6 | Ring of Owen (608), Bracelet of Jacken (610), Necklace of Nemier (612) |

## Mob and player models

| What changes | Active files or model families | Appearance |
| --- | --- | --- |
| Hyena, mob 9 | `Item/0009_2_01.dxt`, `.n3cpart`, and `.n3cskins` | 1024 × 1024 bullseye texture with magenta rings and a cyan center on a dark background. Sphere geometry is scaled to 3× the original marker size. |
| Wolf, mob 36 | `Item/0036_2_01.n3cpart` and `.n3cskins` | Static red sphere, colored by its material. |
| Cork Blatta, mob 232 | `Item/0232_2_01.dxt`, `.n3cpart`, and `.n3cskins` | Magenta and cyan sphere based on the Hyena marker. |
| Thread Weaver, mob 234 | `Item/0234_2_01.dxt`, `.n3cpart`, and `.n3cskins` | Magenta and cyan sphere with an amber outer halo and four outward fins. |
| Alliance and Empire player markers, v4 | 650 Alliance files in `Item/1111_*`, `1211_*`, and the `pl_kumran_*` families. 658 Empire files in `Item/2111_*`, `2211_*`, and `pl_basel_*` families. Exact paths are in the CSV. | Alliance uses a bright green upright triangular prism. Empire uses a bright yellow upright square prism. The modified model parts replace character geometry and materials and remove texture references. Players appear as solid-color prisms. |
| Cloaks and mantles | 18 `Item/cloak*.n3cskins` files listed in the CSV | Meshes at one-third scale, with existing textures and skinning. |
| Loot Goblin, Loot Goblin King, and ordinary Goblin using model 1611 | `Item/1611.n3cskins` | Mesh is 5× larger. The model still uses `Item/1611.dxt`. |

## Spell and potion effects

| What changes | Active files | Appearance |
| --- | --- | --- |
| White Quick Potion ground rune | `FX/object/podo_white01_128.dxt` | RGB black across the mipmaps with alpha preserved. |
| Speed Up aura particles and object flashes | `FX/Particle/ba15su_big01_256_0000.dxt`, `FX/Particle/ba15su_small01_128_0000.dxt`, `FX/object/ba15su_black0001_128.dxt`, `FX/object/bw15m_black01_1280000.dxt`, related shapes, and `FX/{ba15su,ca15su}_s01_fxh.fxb` | Black rune particles and private black object textures referenced by the modified effects. |
| Surt aura circles | `FX/Particle/surt_g001_0000.dxt` through `surt_g001_0004.dxt`, plus `surt_g002_0000.dxt` | Black RGB with alpha preserved. |
| Surt aura stars | `FX/Particle/surt_star_0001.dxt` through `surt_star_0005.dxt` | Black RGB with alpha preserved. The live `surt_star_0000.dxt` matches its original bytes. |
| Quickening aura | Six `FX/Particle/dark_g*.dxt` files and eleven linked `FX/agility_aura_*` effect files | Rotating rune textures are black. The backup manifest records the active files. |
| Goblin Priest and Goblin Elder Master fire | `FX/Particle/goblinelder_fire_0000.dxt`, `FX/goblinelder-casting.fxb`, `FX/pillaroffire.fxb` | Warm gold, yellow, and orange in the copied texture become red. Cyan and grayscale pixels are preserved. The cast and hit color ramps are red. |
| Cork Blatta poison | `FX/ord_cokblat_s01_fxh.fxb`, `FX/ord_cokblat_h01_fxh.fxb` | Green cast and hit color ramps recolored red. |
| Archer Poison Arrow | `FX/{ba,ca}05pa_{s,h}01_fxh.fxb`, the two `FX/object/{ba,ca}05pa_m01_h.n3shape` files, `FX/Particle/poison_arrow_red_0000.dxt`, and `FX/object/poison_arrow_{launch,hit}_red.dxt` | Red projectile and impact visuals. All 40 Poison Arrow rows in the skill tree use launch FX 463 and hit FX 464. The edited files redirect the particles and shapes to private red textures and recolor the green impact ramps. Backup `archer-poison-arrow-red-backup-20261202-160902` contains the six original files, all nine installed files, and their hashes. |

The live scroll inventory atlases `UI/icon25.dxt`, `UI/icon26.dxt`, `UI/icon27.dxt`, and `UI/icon36.dxt` match their original backups. The earlier G9 Axel Spear texture experiment and older player-marker shapes are historical. The current G9 appearance comes from the ground bundle.

## Set up another PC

1. Install and patch the game normally to the same build. Match both the client file version and the `Version` line in `Ares.ini`. Close the game and launcher on both PCs for the transfer.
2. Keep a clean backup of the destination. If you want to keep textured player models, read [Keep or restore player textures](#keep-or-restore-player-textures) before copying. Copy the live asset folders from the source game, retaining their paths. Run the PowerShell example with your own paths. It copies game resources, including `MISC/SNOW.DXT`, and leaves the destination's client, launcher, DLLs, anti-cheat, logs, screenshots, and player macros in place.
3. Keep this guide and the CSV together. To retain rollback history, archive the source game's `tools` and visual-mod backup folders separately. The file-inventory `Evidence` column names the backup manifest for each confirmed change. The latest item-table changes are in the source backup folders below.
4. Verify the destination against the CSV before starting the game. Then open the game normally and check an aquamarine drop, a Sleek shield drop, and the markers or effects you use. If a launcher update changes these files, compare builds before reapplying anything.

```powershell
# Point to the source game directory and the backed-up destination.
$src = 'E:\Legend of Ares'
$dst = 'D:\Games\Legend of Ares'

$src = (Resolve-Path -LiteralPath $src).Path
$dst = (Resolve-Path -LiteralPath $dst).Path
if ($src -eq $dst) { throw 'Choose two different game directories.' }

foreach ($config in @('ares.exe', 'Ares.ini')) {
    foreach ($root in @($src, $dst)) {
        if (!(Test-Path -LiteralPath (Join-Path $root $config) -PathType Leaf)) {
            throw "Missing $config in $root. Use the complete game folders for this check."
        }
    }
}
$srcVersion = (Get-Item -LiteralPath (Join-Path $src 'ares.exe')).VersionInfo.FileVersion
$dstVersion = (Get-Item -LiteralPath (Join-Path $dst 'ares.exe')).VersionInfo.FileVersion
$srcRevision = Get-Content -LiteralPath (Join-Path $src 'Ares.ini') | Where-Object { $_ -match '^Version\s*=' }
$dstRevision = Get-Content -LiteralPath (Join-Path $dst 'Ares.ini') | Where-Object { $_ -match '^Version\s*=' }
if (!$srcVersion -or !$srcRevision -or $srcVersion -ne $dstVersion -or $srcRevision -ne $dstRevision) {
    throw 'The source and destination game builds differ.'
}

$folders = @('CHR', 'CURSOR', 'DATA', 'dtex', 'FX', 'Item', 'LoginScene',
             'MOB', 'object', 'select', 'Snd', 'UI', 'Zones')
foreach ($folder in $folders) {
    if (!(Test-Path -LiteralPath (Join-Path $src $folder) -PathType Container)) {
        throw "Missing source asset folder $folder."
    }
}
$snow = Join-Path $src 'MISC/SNOW.DXT'
if (!(Test-Path -LiteralPath $snow -PathType Leaf)) { throw 'Missing source MISC/SNOW.DXT.' }
foreach ($folder in $folders) {
    robocopy (Join-Path $src $folder) (Join-Path $dst $folder) /E /IS /IT /COPY:DAT /DCOPY:DAT /XJ /R:2 /W:2
    if ($LASTEXITCODE -ge 8) { throw "Copy failed for $folder (Robocopy $LASTEXITCODE)." }
}
$misc = Join-Path $dst 'MISC'
New-Item -ItemType Directory -Path $misc -Force | Out-Null
Copy-Item -LiteralPath $snow -Destination $misc -Force -ErrorAction Stop
```

The version check reads the source executable and `Ares.ini` in place. The copy overlays source files without deleting destination-only files. Restoring the destination's clean backup reverses the complete transfer.

### Keep or restore player textures

The v4 Alliance and Empire markers replace the normal textured player models. A full asset copy installs these markers along with the other visual changes.

- **Before transferring:** To keep your current player appearance, exclude the paths whose `Change` is `Alliance player marker v4` or `Empire player marker v4` in the CSV. Use a file-level copy for `Item` or reapply those paths from your destination backup after the full copy. Keep the matching model parts and meshes together.
- **After transferring:** Close the game and launcher. Restore the overwritten player-marker files from the destination's pre-transfer backup, preserving their relative paths. For a full-folder copy, use both player-marker groups in the inventory to identify the relevant paths. For a partial transfer with a rollback manifest, restore only the paths that the manifest records as changed in those two groups. Verify the restored files against the backup hashes, then relaunch and check the player models. The restored files can differ from the v4 snapshot hashes.
- **Local rollback on December 2, 2026:** The transfer to `C:\Refor\Legend of Ares` replaced 698 player `.n3cpart` files, 349 per faction. All 698 were restored and verified against `C:\Refor\Legend of Ares visual rollback 20261202-220744\changes.csv` using the files in that backup's `originals` folder. The other 35 installed visual changes passed verification after the rollback. In-game appearance was not checked after the restore.


### Verify the documented files

Run this from the repository root or update `$inventory` to point to a shared copy of the CSV. Use the game path you want to check in `$game`.

```powershell
$game = 'D:\Games\Legend of Ares'
$inventory = '.\docs\legend-of-ares-visual-files.csv'
$rows = Import-Csv -LiteralPath $inventory -ErrorAction Stop
if (!$rows) { throw 'The visual file inventory is empty.' }

$mismatches = foreach ($row in $rows) {
    $path = Join-Path $game $row.Path
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) {
        "Missing: $($row.Path)"
    } elseif ((Get-FileHash -LiteralPath $path -Algorithm SHA256 -ErrorAction Stop).Hash -ne $row.SHA256) {
        "Hash differs: $($row.Path)"
    }
}
if ($mismatches) {
    $mismatches
    throw 'Visual environment verification failed.'
}
"Verified $($rows.Count) visual environment files."
```

### Item table history

| Source backup | State saved before that edit |
| --- | --- |
| `g7-g8-g10-ground-loot-backup-20261202-150302` | Before G7, G8, and G10 were assigned to the aquamarine bundle. |
| `sleek-warder-tase-ground-loot-backup-20261202-150719` | Before the four Sleek entries were restored to the shield bundle. |
| `g4-g6-jewelry-ground-loot-backup-20261202-155323` | Before the 17 jewelry entries were assigned to the aquamarine bundle. |

Each folder contains the prior `DATA/ItemBase.tbl` and a manifest. Restoring a whole prior table also rolls back edits made after that snapshot. Older individual mod tools check entire snapshots of shared tables, so use the CSV to verify this combined build. After a deliberate new edit, update the affected CSV row hashes and the appearance notes before sharing the next snapshot.
