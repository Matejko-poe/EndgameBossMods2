# Endgame Boss Mods 2 (Path of Exile 2, ExileCore2)

Work-in-progress port of Endgame Boss Mods (PoE 1) to PoE 2. Source only; no binaries are published.

## Goal
PoE 2 bosses are mostly undocumented, so the plugin first **records** fights, then the recordings are **analysed offline**, and the results are added to `Data/bosses.json` (timers, phases, alerts). Same rule as in PoE 1: numbers come from recordings; unmeasured values are `null`.

## Install
1. Set the environment variable `exilecore2Package` to your ExileCore2 (PoE 2 HUD) folder.
2. Copy this folder to `<HUD>/Plugins/Source/EndgameBossMods2/` and start the HUD loader (it compiles the plugin).
3. Enable "Endgame Boss Mods 2" in the plugin list.

## Recorder (what to test in game)
- **Auto scan** (default on): in every non-town area that is not in the database the plugin waits; when a hostile **Unique** monster (or a monster whose metadata path contains `Boss`) appears, it starts fast recording immediately (`EngageOnSight`, no distance gate).
- **Unknown-skill warnings** (`WarnUnknownSkills`): any boss skill not in the database shows a tag + readable name (ADDS / MOVE / AREA / PROJECTILES / SKILL); plain melee is ignored.
- **F9**: start/stop a manual scan anywhere (also picks up nearby rares). **F8**: drop a marker in the recording. **F10**: test overlay.
- Output: `<plugin config dir>/Recordings/<id>_<date>_<time>.jsonl` (full state every 33 ms near a boss (setting `SnapshotIntervalMs`, 20 ms minimum), 1 s before) plus `.summary.json` written when you leave the area.
- Known bosses (see `Data/bosses.json`) attach by metadata path as soon as they appear.

## Data status
`Data/bosses.json` contains PoE 2 encounters taken from poe2db.tw (names, metadata paths, wiki skill ids and wiki cooldowns). **Nothing is measured yet.** `cooldownSec` is the skill-definition cooldown from the wiki, not a confirmed fight timer; "Next" bars are only shown for skills marked `timing: fixed`, which only happens after measurement. Area ids are empty (unknown) - encounters attach by path.

## Porting notes (PoE 1 -> PoE 2)
See `PORTING.md`.

## Data layout
- `Data/bosses.json` - encounters (`act` / `campaignOrder` where it is a campaign boss; `measuredRun` holds what recordings showed).
- `Data/campaign.json` - campaign bosses in story order per act (names/areas from poe2db; area ids only where known).

## Wiki import (demo timers and warnings)
`Data/bosses.json` now holds ~60 PoE 2 bosses (campaign Acts 1-4, Trial of the Sekhemas / Chaos, plus recorded ones). Imported bosses attach automatically by metadata path (`bossPathHints`) the moment they appear.
- Source: poe2db.tw skill blocks (`tools/wiki_import_data.py`, merged by `tools/build_wiki_encounters.py`). Only skills with a stated cooldown are stored; the full skill list is on the poe2db page of each boss.
- **`wikiCooldownSec` is a lower bound**, not a real timer: recordings show real gaps are often 1.2-2x longer (e.g. Ice Shard wiki 6.5 s vs ~12 s seen). Demo bars are therefore grey and labelled "earliest next: <skill>" (`ShowWikiTimers`). Measured skills get a real `cooldownSec` later.
- Every cast of a skill (imported or unknown) shows a keyword tag warning (ADDS / MOVE / AREA / PROJECTILES / SKILL) - see `WarnUnknownSkills`.
- Area ids are unknown for all but a few areas; fill them from recordings (`areaId` in the first `area` record).
- Entries marked in `measuredRun` come from our own recordings; everything else is wiki data of 2026-12-05 and may be outdated after patches.
