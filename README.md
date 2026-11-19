# Synthos Icon Override Generator

[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)
[![GitHub release](https://img.shields.io/github/v/release/GRIMREAPER35487/VRC-Icon-Override-Generator?include_prereleases)](https://github.com/GRIMREAPER35487/VRC-Icon-Override-Generator/releases)

A Unity Editor tool for VRChat avatar creators that reads your avatar's **complete** expressions menu — the descriptor's base menu plus everything VRCFury adds at build time — and lets you give every item a new icon without touching the original menus or prefabs. The result is a single prefab of VRCFury **Set Icon** components you drop onto the avatar.

## Features

- **Full Menu Reconstruction:** Merges the avatar descriptor's expressions menu with VRCFury `Full Controller` menus, `Toggle`, `Puppet` and `Modes` items, then applies existing VRCFury `Set Icon` and `Move Menu Item` operations so paths match what you see in-game.
- **Respects What Ships:** Reads VRCFury components on inactive objects too, as VRCFury does at build time, and optionally skips `EditorOnly`-tagged branches and VRCFury `Delete During Upload` objects.
- **Smart Icon Auto-Matcher:** Point it at a folder of textures and it matches filenames to menu item names (exact, ignoring spaces, then whole-word), splitting `CamelCase`, digits and `_ - .` into words and ignoring noise words like `icon`, `toggle`, `btn`. Items that already have an override are never replaced, and items with several equally good matches are left for you to pick.
- **Search & Filters:** Filter to overridden items, items with no icon at all, or folders only.
- **Non-Destructive Prefab Updates:** Regenerating into an existing prefab only touches `Set Icon` entries for items in the list (replaced, or dropped if you cleared or removed them). Entries for other menu paths and all other components are kept, except entries whose texture is missing: VRCFury would apply those with no icon and blank the item in game, so they are deleted and listed in the success dialog for you to reassign. Generating with no overrides assigned is allowed when the prefab already exists (it just drops the cleared and removed entries). One `Set Icon` is written per distinct menu path; items that share a path (for example a folder and a toggle with the same name) share one override, and the list notes them. Overrides already saved in the target prefab (or in Load Existing Overrides) fill every item that has no override, except items you cleared or removed, so a rescan never undoes a clear or a remove, and pointing the tool at a different existing prefab keeps that prefab's overrides. Removing an item removes every item sharing its path, and removing a folder also removes everything inside it. If a scan fails, the current list is kept as it was.
- **Load Existing Overrides:** Pull overrides from any existing icon override prefab or GameObject; overrides for paths not on the current avatar are kept rather than dropped.
- **Icon Texture Optimisation:** Optionally sets assigned icons to no mipmaps, 128px crunched ETC2 / ASTC 6x6 on Android & iOS and 256px crunched DXT on PC.

## Requirements

- **Unity 2022.3**
- **VRChat Avatars SDK (>= 3.5.0)**
- **VRCFury (>= 1.1298.0)** — installed automatically by VCC / ALCOM as a dependency (add the VRCFury listing if it isn't already). Without it the tool only reads the descriptor's base menu, warns after scanning, and can't generate. Modular Avatar menus are not read.

## How to Use

1. Open **Tools → Synthos → Icon Override Generator** (or **Window → Synthos → Icon Override Generator**).
2. Pick the avatar descriptor (auto-detected if there's one in the scene) and click **Scan / Read Avatar Menus**.
3. Assign icons per item, or use **Auto-Match Icons from Folder**.
4. Choose an output folder and prefab name, then click **Generate Icon Prefab**.
5. Drag the generated prefab under your avatar root. VRCFury applies the icons at build time.

## Installation via VPM (VRChat Creator Companion / ALCOM)

Add the Synthos package repository:
```
https://grimreaper35487.github.io/Synthos-VRC-Packages/index.json
```
Then search for **Synthos Icon Override Generator** and click **Install**.

## License

MIT License - Copyright (c) 2026 Synthos.
