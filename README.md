# unity-ios-forge

Turns a **Windows Mono Unity game** you own into a **native iOS IPA** with GitHub Actions. You get touch
controls with an on-device layout editor, and the IPA installs with SideStore, AltStore or TrollStore.

**This repository contains no game files.** Game files, patched assemblies, converted data and IPAs only ever
live in the private repo `unity-ios-forge-private`. This repo and its CI logs are public.

## How it works

The game is not decompiled and not re-created. Its own compiled C# (IL) is AOT-compiled for ARM64 by IL2CPP,
the same compiler Unity uses for every official iOS build, so game code runs at native speed. Its own data
files are converted for Metal.

1. **Detect** (`tools/detect.py`): finds the game's Unity version and checks that it is a Mono build. IL2CPP
   PC builds have no IL left and cannot be ported this way.
2. **Unity** (`ci/resolve_unity.py`): downloads the exact editor version and its iOS module from Unity's
   release API. If that version isn't public, it uses the newest public patch of the same line. The editor is
   cached per version, so later builds of any game on that version skip the download. Apple-silicon editors
   run natively; versions before 2021.2 run under Rosetta.
3. **Patch** (`tools/patcher`, Mono.Cecil): P/Invokes (Steam, Discord, Win32, ...) become stubs.
   `UnityEngine.Input`, `Cursor`, `Microphone`, `Screen.SetResolution`, frame rate and `Process.Start` are
   redirected to `ForgeShim`.
4. **Touch layer** (`mod/ForgeTouch.dll`): virtual keyboard and mouse driven by touch. For Input System games,
   `mod-inputsystem/ForgeInputSystem.dll` adds a virtual Keyboard and Mouse device.
5. **Shell** (`shell/`): a minimal Unity project. The game DLLs are added as iOS-only plugins and IL2CPP plus
   Xcode build an unsigned, ldid-fakesigned app.
6. **Data** (`tools/convert_data.py`):
   * DX11 shaders become Metal via HLSLcc, using the converter for the game's Unity era (`tools/eras/`).
   * BC/DXT textures become ASTC.
   * The platform tag becomes iOS.
   * Addressables bundles and the catalog are fixed.
7. **Package** (`tools/package_ipa.py`): the shell's placeholder data is replaced with the game's, and the
   result is published as release `ipa-<id>` of the private repo.

| Unity line | Shader converter | Origin |
|---|---|---|
| 2019.4 – 2020.3 | `eras/u2020` (2019.x is untested) | People Playground port |
| 2021.x – 2022.3 | `eras/u2022` | R.E.P.O. port |
| 6000.x | `eras/u6000` (also compute shaders) | PEAK port |

## Adding a game (private repo)

1. Zip the game folder, the one containing `<Name>.exe` and `<Name>_Data/`, and upload it as an asset of a
   release named `game-<id>` in `unity-ios-forge-private`. Assets over 2 GB need to be split:
   `split -b 1900m -d -a 3 game.zip game.zip.` gives `game.zip.000`, `game.zip.001`, and so on.
2. Optional: add `games/<id>/game.json`:
   ```json
   { "name": "My Game", "bundle_id": "com.me.mygame", "version": "1.2.3",
     "orientation": "landscape", "color_space": "linear", "unity": "" }
   ```
   and `games/<id>/layout.json`, a default touch layout (same format the editor saves, see below).
3. Run **Actions → Forge iOS IPA → Run workflow** with `game = <id>`, or use
   `gh workflow run forge.yml -f game=<id>`.
4. The IPA appears in release `ipa-<id>` of the private repo. Split parts are rejoined with
   `cat <id>.ipa.0* > <id>.ipa`.

## Touch controls and the layout editor

* **⚙** (top right) opens the menu: **Edit layout**, show/hide controls, iOS keyboard, opacity, look
  sensitivity, FPS cap (30 / 60 / 120 / max).
* **Edit layout**: drag any control to move it, then tap it for its panel. There you can resize it, change the
  key (◀ ▶), set hold or toggle, set the label, choose when it shows (`all` / `play` = cursor locked /
  `menu` = cursor free), or delete it. Use **+ Button**, **+ Stick** or **+ Look** to add controls,
  **Defaults** to reset, then **Save** or **Cancel**.
* When the game frees the cursor (menus), tapping anywhere clicks there. When it locks the cursor (gameplay),
  look areas turn drags into mouse movement.
* The layout is saved to `Documents/forge-layout.json`, which you can see in the Files app. Copy it to
  `games/<id>/layout.json` in the private repo to make it that game's default.
* Logs: `Documents/forge.log` and `Documents/forge-native.log` (the previous run's are kept as `-prev`).

## Limits

* Mono PC builds only, Unity 2019.4 and newer.
* Shader programs HLSLcc cannot translate (geometry/tessellation, some compute) are dropped; the convert
  report in the release lists them.
* Games with native plugins (FMOD/Wwise desktop builds, custom DLLs) need per-game work: their P/Invokes are
  stubbed, so those features are off.
* Game-specific fixes (Steam-only menus, multiplayer, …) are not automatic. The per-game ports these tools
  came from show what that takes.
* Release assets are limited to 2 GB, so larger IPAs are split.

Secrets used by CI: `UNITY_LICENSE`, `UNITY_EMAIL`, `UNITY_PASSWORD`, `PRIVATE_REPO_TOKEN`.
