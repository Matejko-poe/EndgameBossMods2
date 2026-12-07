# Endgame Boss Mods 2 (Path of Exile 2, ExileCore2)

## Latest update: Act 5 and Act 6 bosses (based on poe2db, version 1.0.0)
- Added 27 bosses (87 encounters in total): 8 from Act 5 and 19 from Act 6, with names, areas and levels from poe2db.
- Skills and wiki cooldowns are imported only for Phanos, Thane Wulfric, Elzarah and Azmadi (cooldowns are lower bounds, not measured timers; part of the data for the last three comes from a summarised page and needs in-game verification). The other bosses have names, areas and levels only; their skill lists and metadata paths will come from recordings.
- Warning tags for unknown skills were refined: `ADDS`, `JUMP+AREA`, `AREA`, `BEAM`, `PROJECTILES`, `MOVE`, `ENRAGE`, `SKILL`.
- Grey "earliest next" wiki bars are hidden below 8 s (setting `WikiTimerMinSec`, 0-40).
- Xesht, Olroth and Atziri have no poe2db pages yet, so they are not included.

## Still missing
- Skill lists and cooldowns for 23 of the 27 new bosses (poe2db boss pages not imported yet); metadata paths (`bossPathHints`) for the same bosses, so they do not attach automatically.
- In-game verification: wiki skill ids match recorder skill ids only for Bloated Miller and Beira; the rest is assumed.
- Verbatim check of the Thane Wulfric, Elzarah and Azmadi skill data (partly from a summarised page).
- Real timers: wiki cooldowns are lower bounds; fixed timers need at least 3 gaps in 2 or more recorded fights per skill.
- `callout` / `instruction` (what to do, where the damage area is) for every wiki-only boss; poe2db has no area or reaction data, so it must come from recordings.
- Area ids for most bosses, and campaign order for Acts 5 and 6.
- Xesht, Olroth, Atziri and other bosses with no poe2db page yet; wiki levels are campaign values and may differ on maps.
