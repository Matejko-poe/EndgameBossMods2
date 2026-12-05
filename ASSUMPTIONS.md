# Endgame Boss Mods - assumptions and measuring method

What the plugin does, what it assumes, and **how to measure and compute new values in the future**.
Data lives in `Data/bosses.json`, code in `*.cs`. Target: Path of Exile 2 (ExileCore2). Ported from the PoE 1 version (ExileApi); the PoE 1 sections below describe the measuring method, which is unchanged.

---

## 1. Goal

A DBM-style plugin for PoE 1 endgame bosses:
- activates by itself on entering the arena (by `Area.Id`; uber by area level >= 85 or its own area id),
- shows stage (`STAGE x/n` + `NEXT`), fight-start countdown, timer bars, alerts and immunity countdowns,
- draws lines to every boss that can be attacked right now (world + minimap),
- **records the fight** (JSONL, every 100 ms) so the database is measured, not guessed.

Rule number one: **never guess numbers - they come from recordings.** What is not measured is `null` in the database and the plugin says "(no estimate yet)" or shows nothing.

## 2. Detection

| Item | Rule |
|---|---|
| Activation | `Area.Id` in `areaIds` / `uberAreaIds`; uber also when area level >= `uberAreaLevel` (85). A prefix match on `MapWorlds*` ids covers arenas with a suffix such as `_Uber`. |
| Boss | monster entity whose path **contains** an entry of `bossPathHints` (or `monsters.json`). Entries must be **narrow**: the hint `Synthesis` matched every mob of the Cortex map; a trailing `@` (the level separator) excludes minions with a longer name (`ConsumeBoss@` vs `ConsumeBossTentacle`). |
| Can be attacked | alive, `IsTargetable`, not `IsHidden` and **none** of the buffs `hidden_monster`, `monster_invulnerable`, `invulnerable`, `uber_elder_immune_buff`, `uber_shaper_immune_buff`, `shaper_immune`, `no_players_in_range_immunity`. |
| Known Delve bosses | attach by themselves the moment their entity appears (no scan key needed). Unknown bosses: manual scan only (`F9`). |
| Manual scan | only by hotkey / button - never automatic (Delve has a single area id for all nodes). |
| End of fight | every boss that was ever attackable is dead and the last stage was reached for > 2 s: bars/lines disappear, `ENCOUNTER ENDED` banner for 8 s. |

## 3. Stages (`stages` in bosses.json)

A stage starts when its `start` rule is met:
- `entity` + `event` (`attackable` / `immune`) + `count`: the n-th transition of that boss. The name is the path without the level (`@85`) and without a trailing `UBER` (`BenevolenceBossUBER` -> `BenevolenceBoss`),
- `spawn`: a spawned monster path contains this fragment,
- `hpBelow`: hp of the bosses that were attackable dropped below the value.

Stages only move forward. A stage change **hides the timers of the previous stage** (a skill is "armed" only after it is cast in the current stage). The first appearance of a boss as untargetable and its death (hp 0) are **not** events. After you die and come back the counter restarts at stage 1 (boss life persists, so earlier stages may be skipped).

## 4. How to measure new things

Everything is computed from the recordings in `Plugins/Temp/EndgameBossMods2/Recordings/` (`<boss>[_UBER]_<date>_<time>.jsonl` + `.summary.json`). Record types: `area, snap, skill, hp, attackable, spawn, despawn, buff+/-, bossbuff+/-, effectvis, hit, pickupcand, mark, engaged, stage, ended`.

**Formulas used everywhere:**
- **Cooldown** = mean gap between consecutive casts of the same skill in the same stage (`avgGapSec` in the summary). Gaps across phase changes distort it - use the median of several fights or `minGapSec`.
- **Reliability** (`timing`): `fixed` when at least 70 % of the gaps are within +-15 % of the median and there are >= 3 gaps; `variable` otherwise; `unknown` with < 3 gaps. Only `fixed` skills get a "Next:" bar by default (the median becomes `cooldownSec`).
- **Immunity window** = time from a boss turning `immune` to its next `attackable`. Collect them per hp threshold (75/50/25 ...) over many fights and use the **median**; also note min-max.
- **Phase threshold** = boss hp at the moment it turns immune. With high DPS hp overshoots the threshold (34 % instead of 50 %): trust fights where hp dropped slowly.
- **Fight start** (`introSec`, `introUberSec`) = first sighting of the boss to its first `attackable`. It depends on your distance.
- **Constant delays** (e.g. Maven: death -> Nucleus 14.0 s): confirm in >= 3 fights; if the spread is < 0.2 s it is an engine constant - store it as `castSec`.
- Snapshots are 100 ms apart, so times are accurate to +-0.1 s.

**How to record good data:** use a weak skill (long fight), do not skip phases with burst, repeat each fight several times, and record uber separately. The `F8` mark is optional (one-off "I am standing on the thing" markers).

**Identifying objects:** effects share generic paths (`Effects/Effect`), so the `effectvis` record stores the real visual (`.ao` file name). The `hit` record lists what stood near the player when he lost >= 3 % life - that is how floor hazards are identified. Entity path + `bossbuff` + positions in snapshots tell soak objects from dangerous ones.

## 5. Fields in `Data/bosses.json`

`id, name, arena, areaIds, uberAreaIds, uberAreaLevel, bossPathHints, skills[], phases[], hpTriggers[], stages[], immuneWindows[], introSec, introUberSec, soakPaths, soakAllowDead, soakStyles, dangerPaths, dangerDots, dangerVisuals, pickupHeuristic, defaultOff, manualOnly, measuredRun`.

- `skills[]`: `key, name, kind (telegraph/oneshot/phase), callout, instruction, cooldownSec, uberCooldownSec (0 = no bar in uber), castSec (countdown bar from the cast), skillIdHint (internal id; trailing * = prefix), timing, uberTiming, gapStats`.
- `immuneWindows[]`: `hp, sec, uberSec, what` - the IMMUNE bar counts down from these; without an entry the plugin learns from earlier windows of the same fight.
- `hpTriggers[]`: `hp, uberHp, callout` - "threshold is coming" bars with a DPS based ETA.
- `soakPaths` / `soakStyles` / `soakAllowDead`: objects to walk into (line is drawn; style = colour + label, e.g. red/blue Dread roses; remembered until they really despawn).
- `dangerPaths` (circles), `dangerDots` (already-active hazards drawn as small dots), `dangerVisuals` (effects matched by visual name), `travelPaths` (projectiles whose flight path is known: `safelane` shows the nearest lane without a fireball (Exarch; needs `arenaMin/arenaMax/step`), `landing` draws a circle at `Positioned.TravelTarget` with a ring that fills until impact, `lane` draws the line they fly along; `radius` in grid units, `delay` in seconds), `soakStateName`/`soakStateValues` (soak object counts only while its StateMachine state has that value, e.g. armed Eater doom spheres).
- `measuredRun`: raw measurement notes for humans (the code does not read them). Add date, number of fights and recording names after every measurement.

## 6. Adding a new boss

1. Add an encounter with `areaIds`, narrow `bossPathHints` (end with `@` to exclude minions) and `uberAreaLevel`.
2. Do 2-3 fights with the recorder on (one long).
3. From `.summary.json` take: order of `attackableToggles`, `skills[].castTimesSec/avgGapSec`, `hpMilestones`, `bossBuffDurations`, `spawnedPaths`.
4. Write `stages`, `immuneWindows` (medians), `introSec`, cooldowns, callouts.
5. Build, reload, check in the preview/test (`F10`) and in a fight.
6. Record the results in `measuredRun`.

## 7. Known gaps

- Dread roses (uber): hypothesis = the red/blue unique monsters; `collectable2` pickups were always within 3-14 units of the red one. The line is implemented but not fully confirmed in game.
- Eater: real Doom spheres. Sirus: clone phase (never seen in uber). Exarch: runes. Neglect: only short fights. Cortex: the black floor patches and the skulls of Catarina are not identified yet. Nightmare maps other than Ziggurat are wiki based only.
- Stages were validated only by replaying recordings offline plus a few in-game fights.

## 8. Design rules

- Manual scan only for unknown bosses; known Delve bosses attach automatically.
- Ignore normal mobs before the boss: no lines or bars outside the boss arena.
- Every element (bars, lines, soak, danger, stages, intro) can be switched per boss and per ability.
- Bars: position/size in the settings, preview and test mode; they widen automatically to fit their text.
- Counters must disappear when a phase or the fight ends.
- Random timings are not shown by default (*Hide uncertain timers*).

## 9. Build and distribution

```
dotnet build -c Release -p:exapiPackage="<folder containing ExileCore.dll>"
```
The plugin is distributed as **source only**: users download the repository and copy the folder into `Plugins/Source/` of their ExileApi, which compiles it. No binary packages are published. Recordings are never part of the repository.

## 10. Delve (manual scan / auto attach)

Delve has a single `Area.Id` (`Delve_Main`) for all nodes, so bosses are `manualOnly` and attached when their entity appears.
- **Kurgal, the Blackblooded**: darkness phase **exactly 45.0 s** (6/6 fights), revive **exactly 6.0 s**; obelisks about every 57 s, ground laser about every 58 s.
- **Aul, the Crystal King** (`ProtoVaalCityBoss@`): starts ~7 s, Shield Charge at 90 % (~14 s untargetable), darkness at 50 % (8 cores every 6 s; the boss returns **2.5 s after the 8th core**; usually 50 s, up to 77 s), final phase 11-15 s.
- Other `manual_Delve_Main_*` recordings are ordinary node monsters, not bosses.
