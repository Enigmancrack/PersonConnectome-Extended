# People Playground 1.28 (build 26411268) — loading this mod

People Playground 1.28 stopped compiling `mod.json` → `Scripts` sources on load. A folder that
contains only the manifest, the C# sources and the connectome carrier is listed by the game and
then fails to load, because there is nothing to execute:

```
[PPGCompat] scanning 1 mod manifest(s)
Loaded mod: Person Connectome [47BED6D8]
ERROR: no prebuilt assembly for Mods\PersonConnectome\mod.json
        (expected CompiledMods/<name>.dll or <mod>/bin/<name>.dll)
```

The manifest therefore declares `"AssemblyName": "PersonConnectome"`, and the built assembly must
sit next to the sources:

```
Mods/PersonConnectome/
  mod.json
  README.txt
  thumb.png
  connectome/malecns-human-v1.png
  Mod/..., Core/..., UI/..., Adapters/...      (legacy sources, still shipped)
  bin/PersonConnectome.dll                     (required on 1.28)
```

`bin/Release/PersonConnectome.dll` is the build output; copy it to `Mods/PersonConnectome/bin/`.
On Linux, `scripts/deploy/deploy-linux.sh` does that after running `Deploy-Mod.ps1`:

```
scripts/deploy/deploy-linux.sh              # build + deploy + copy the assembly
scripts/deploy/deploy-linux.sh --no-build   # reuse bin/Release/PersonConnectome.dll
scripts/deploy/deploy-linux.sh --check-compat  # only preflight the patch, deploy nothing
```

The wrapper preflights the local patch before deploying: it checks that
`People Playground_Data/Managed/Assembly-CSharp.dll` carries the `PPGCompat` loader hook and that
`PPGCompat.dll` sits next to it. A Steam update restores the vanilla assembly, so this catches the
usual "mods silently stopped loading" case. Exit status `3` means the files were deployed but the
game is not patched; `--check-compat` returns the same status without touching the mod directory.

On Windows, run `Deploy-Mod.ps1` and copy `bin\Release\PersonConnectome.dll` into
`Mods\PersonConnectome\bin\` yourself.

## 1.28 compatibility patch (local, required)

1.28 also removed the legacy C# mod loader, so `~/projekty/ppg-128-patch` injects a bridge
(`PPGCompat.dll`) that re-implements `ModLoader.LoadAllMods`, item-catalogue installation and
`ModificationManager.Invoke` for legacy manifests. Without the patch the mod never reaches the
`AssemblyName` lookup above.

1. Back up the vanilla assembly:
   `People Playground_Data/Managed/Assembly-CSharp.dll`
   (this repo's history used `ppg-128-patch/backup/Assembly-CSharp.dll.pre-patch-<date>`).
2. Build the patcher (`ppg128patcher`) and run it against the *installed* vanilla DLL:
   `ppg128patcher <vanilla Assembly-CSharp.dll> <PPGCompat.dll> <patched output> <Managed dir>`
   It reports each of the three injections and re-reads the written assembly (≈906 types).
3. Copy the patched `Assembly-CSharp.dll` and `PPGCompat.dll` into `Managed/`.
4. Steam updates overwrite `Assembly-CSharp.dll` — re-inject after every game update and verify
   the build id in `steamapps/appmanifest_1118200.acf`.

The patch is revision-sensitive by design: it fails loudly instead of silently producing a broken
game when the vanilla method bodies no longer match.

## Verification

Start the game, load any chamber, then check `Player.log` (under
`compatdata/1118200/pfx/drive_c/users/steamuser/AppData/LocalLow/Studio Minus/People Playground/`
for the Proton prefix, or `%USERPROFILE%\AppData\LocalLow\...` natively) for:

```
[PPGCompat] scanning 1 mod manifest(s)
[PPGCompat] loaded assembly 'PersonConnectome' for mod at Mods\PersonConnectome
Human — Brain Linked registered as item modification
[PPGCompat] applied 1 modification(s), skipped 0.
[PPGCompat] registered spawn hook (AfterSpawn).
```

The spawn catalogue filter `brain` then shows exactly one item, `Human — Brain Linked`, whose
tooltip names the connectome size and F6. The mod loads no separate UI until a controlled person
exists, so an empty screen before spawning is expected.

## Rollback

Delete `Mods/PersonConnectome/`, restore the pre-patch `Assembly-CSharp.dll`, and remove
`Managed/PPGCompat.dll`. Steam → Properties → Installed Files → Verify integrity restores a
vanilla assembly as well.

## Open follow-up

`scripts/deploy/Deploy-Mod.ps1` and `scripts/deploy/Package-Mod.ps1` still ship only the manifest,
sources, README, thumbnail and carrier, so the packaged ZIP contains no `bin/PersonConnectome.dll`
and a Windows deploy needs the manual copy. Both scripts should copy
`bin/<Configuration>/PersonConnectome.dll` to `bin/PersonConnectome.dll` and verify its hash like
every other deployed file. `deploy-linux.sh` already performs that step for local Linux installs.
