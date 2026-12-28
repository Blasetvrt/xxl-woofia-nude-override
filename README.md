# WoofiaNudeOverride

A MelonLoader mod for the Steam version of XXL WOOFIA that replaces every
character's clothed Spine model with the naked model that already ships with
the game, everywhere they appear clothed: story, menus, summon, profile.

No game files are modified and no external assets are used. The mod swaps the
`SkeletonDataAsset` at runtime through Addressables, from the clothed
`<id>_0_SkeletonData` to the naked `<id>_1_SkeletonData`, and applies the
`ErectOn` / `ErectOff` Spine skin from the naked skeleton.

## Controls

- **F9** toggles erect / flaccid. The choice is saved.

## Install

Download the release zip from the Releases page, extract it anywhere, and run
`WoofiaNudeOverride.Installer.exe`. Close the game first. The installer will:

1. Find the game in your Steam libraries.
2. Install MelonLoader if it is missing, from the official LavaGang release.
3. Install a HybridCLR-patched `Il2CppInterop.Runtime.dll`. The stock build
   crashes on this game because it hooks a metadata function that HybridCLR
   modifies. Your original DLL is kept as `Il2CppInterop.Runtime.dll.original`.
4. Generate the Il2Cpp assemblies. This game ships protected IL2CPP metadata,
   so Cpp2IL cannot read it from disk. The installer extracts the decrypted
   metadata from the running game's memory, validates it with Cpp2IL offline,
   temporarily swaps it in so MelonLoader can generate assemblies, and then
   restores the original file, verified by SHA-512 hash.
5. Copy `WoofiaNudeOverride.dll` into the game's `Mods` folder.

The game is launched through Steam (`-applaunch`) during setup, never by
running the executable directly. Do not close it while the installer works;
the installer closes it when each step is done. If anything fails, the
installer stops with a clear message and a non-zero exit code, and the
original metadata is always restored.

If the game is installed somewhere the installer cannot find, pass the folder
explicitly:

```
WoofiaNudeOverride.Installer.exe --game "D:\SteamLibrary\steamapps\common\xxlwoofia"
```

### Manual install

If you already have a working MelonLoader setup for this game, including
generated assemblies and the HybridCLR-patched Il2CppInterop runtime, just
copy `WoofiaNudeOverride.dll` from the release zip into the game's `Mods`
folder.

## Configuration

Preferences live in `UserData/MelonPreferences.cfg` under
`WoofiaNudeOverride`:

- `Enabled` (default `true`)
- `Erect` (default `false`, toggled with F9)
- `AllOutfits` (default `false`): also replace outfits other than the
  default `_0` outfit.

## Build from source

You need the .NET SDK and a game install where MelonLoader has already
generated its assemblies (run the installer once). Then, from the repo root:

```
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

This builds the mod against your game's assemblies, embeds it (and the
patched Il2CppInterop runtime from your game folder, if present) into the
installer, publishes the installer as a single-file win-x64 executable, and
packs a release zip into `dist/`. Pass `-GameDir` if the game is not in a
Steam library the script can find.

## How it works

Every 50 ms the mod scans for `SkeletonGraphic` and `SkeletonAnimation`
components. When one uses a clothed `<id>_0_SkeletonData` asset, it loads the
naked `<id>_1_SkeletonData` through Addressables, clears the animation
tracks, swaps the asset, reinitializes the component, reapplies the current
face skin combined with the chosen erect/flaccid skin, and restores the
animation that was playing. Characters are hidden briefly while their naked
asset loads, so there is no clothed flash. Characters with no naked asset in
the game data are left clothed.

## Known issues

- After a model reappears, its animation can stay frozen for about one Idle
  cycle before it starts moving again.
- On some models an attachment can end up transparent, or the erect and
  flaccid attachments can overlap.
- Brand-new characters may not have a naked asset in the game data yet; those
  stay clothed.
- Static images (icons, HCG) are not Spine models and are not changed.

## Compatibility

The mod detects characters by the `<id>_0` to `<id>_1` asset naming pattern
and the installer extracts the IL2CPP metadata generically, so new characters
and routine game updates should keep working. That is not a guarantee: if a
game update changes the asset naming, the Addressables keys, the Spine API, or
the metadata protection, the mod or the installer can break until updated.

## Disclaimer

Unofficial fan mod. Not affiliated with the developers or publishers of
XXL WOOFIA. Use at your own risk; back up your save data before modding.
