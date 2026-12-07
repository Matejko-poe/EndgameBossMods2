using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;

namespace EndgameBossMods2;

public class SkillDef
{
    [JsonProperty("key")] public string Key { get; set; }
    [JsonProperty("name")] public string Name { get; set; }
    [JsonProperty("voice")] public string Voice { get; set; }
    [JsonProperty("kind")] public string Kind { get; set; }
    [JsonProperty("phases")] public List<string> Phases { get; set; } = new();
    [JsonProperty("callout")] public string Callout { get; set; }
    [JsonProperty("instruction")] public string Instruction { get; set; }
    [JsonProperty("uber")] public string Uber { get; set; }
    [JsonProperty("cooldownSec")] public float? CooldownSec { get; set; }
    /// <summary>Skill-definition cooldown from the wiki: a LOWER BOUND of the real gap, never a measured timer. Drives the grey "earliest next" demo bar only.</summary>
    [JsonProperty("wikiCooldownSec")] public float? WikiCooldownSec { get; set; }
    [JsonProperty("uberCooldownSec")] public float? UberCooldownSec { get; set; }
    /// <summary>Measured regularity of the gap between casts: "fixed" (reliable, bar allowed), "variable" (random-looking) or "unknown" (too few casts).</summary>
    [JsonProperty("timing")] public string Timing { get; set; }
    [JsonProperty("uberTiming")] public string UberTiming { get; set; }
    [JsonProperty("castSec")] public float? CastSec { get; set; }
    [JsonProperty("measured")] public bool Measured { get; set; }
    [JsonProperty("skillIdHint")] public string SkillIdHint { get; set; }
    [JsonProperty("soakEntityHint")] public string SoakEntityHint { get; set; }

    /// <summary>skillIdHint may end with '*' (prefix match).</summary>
    public bool MatchesSkill(string skillName)
    {
        if (string.IsNullOrEmpty(SkillIdHint) || string.IsNullOrEmpty(skillName)) return false;
        return SkillIdHint.EndsWith('*')
            ? skillName.StartsWith(SkillIdHint[..^1], StringComparison.Ordinal)
            : skillName.Equals(SkillIdHint, StringComparison.Ordinal);
    }
}

public class PhaseDef
{
    [JsonProperty("id")] public string Id { get; set; }
    [JsonProperty("name")] public string Name { get; set; }
    [JsonProperty("enter")] public string Enter { get; set; }
    [JsonProperty("exit")] public string Exit { get; set; }
}

/// <summary>HP-driven event (phase change, storm, portal...). Independent of kill speed: we show it as hp% and an ETA from live DPS.</summary>
public class HpTrigger
{
    [JsonProperty("hp")] public float Hp { get; set; }
    [JsonProperty("uberHp")] public float? UberHp { get; set; }
    [JsonProperty("what")] public string What { get; set; }
    [JsonProperty("callout")] public string Callout { get; set; }
    [JsonProperty("measured")] public bool Measured { get; set; }
}

public class StageStart
{
    /// <summary>Boss name WITHOUT the @level suffix, compared for equality (e.g. AtlasExile5, not AtlasExile5Apparition).</summary>
    [JsonProperty("entity")] public string Entity { get; set; }
    /// <summary>"attackable" (became attackable) or "immune" (became immune/untargetable) - counted per boss name.</summary>
    [JsonProperty("event")] public string Event { get; set; }
    [JsonProperty("count")] public int Count { get; set; } = 1;
    /// <summary>Lowest hp% of the bosses that were attackable is at or below this value.</summary>
    [JsonProperty("hpBelow")] public float? HpBelow { get; set; }
    /// <summary>An entity whose path contains this text has spawned.</summary>
    [JsonProperty("spawn")] public string Spawn { get; set; }
}

public class StageDef
{
    [JsonProperty("name")] public string Name { get; set; }
    [JsonProperty("hint")] public string Hint { get; set; }
    [JsonProperty("start")] public StageStart Start { get; set; }
}

public class TravelDef
{
    [JsonProperty("path")] public string Path { get; set; }
    /// <summary>"landing" = circle at the target + ring that fills until the impact; "lane" = line along the whole flight path.</summary>
    [JsonProperty("style")] public string Style { get; set; } = "landing";
    /// <summary>Landing radius in grid units (landing style).</summary>
    [JsonProperty("radius")] public float? Radius { get; set; }
    /// <summary>Seconds from first sighting to the impact (fills the ring); 0 = no ring.</summary>
    [JsonProperty("delay")] public float Delay { get; set; }
    [JsonProperty("label")] public string Label { get; set; }
    /// <summary>"safelane" style: arena bounds (grid units) and lane spacing; lane slot = round((coord - arenaMin) / step).</summary>
    [JsonProperty("arenaMin")] public float ArenaMin { get; set; }
    [JsonProperty("arenaMax")] public float ArenaMax { get; set; }
    [JsonProperty("step")] public float Step { get; set; }
    /// <summary>Half width of a ball in grid units (default 4.1 = 45 world units).</summary>
    [JsonProperty("ballRadius")] public float BallRadius { get; set; } = 4.1f;
}

public class SoakStyle
{
    [JsonProperty("color")] public string Color { get; set; }
    [JsonProperty("label")] public string Label { get; set; }
}

public class ImmuneWindow
{
    [JsonProperty("hp")] public float Hp { get; set; }
    [JsonProperty("sec")] public float Sec { get; set; }
    [JsonProperty("uberSec")] public float? UberSec { get; set; }
    [JsonProperty("what")] public string What { get; set; }
}

public class EncounterDef
{
    /// <summary>Ordered stages of the fight (first = start). The HUD shows the current stage and the next one.</summary>
    [JsonProperty("stages")] public List<StageDef> Stages { get; set; } = new();
    /// <summary>Measured seconds from the first boss being seen until it can be attacked (the "FIGHT STARTS" bar).</summary>
    [JsonProperty("introSec")] public float? IntroSec { get; set; }
    [JsonProperty("introUberSec")] public float? IntroUberSec { get; set; }
    /// <summary>Display tokens that are OFF until the user turns them on (bars, danger, soak, lines, callouts, hp, immune, skill:key, dpath:path).</summary>
    [JsonProperty("defaultOff")] public List<string> DefaultOff { get; set; } = new();
    /// <summary>Measured immunity windows: when the boss at ~hp% becomes immune it stays so for sec seconds (drives the IMMUNE countdown bar).</summary>
    [JsonProperty("immuneWindows")] public List<ImmuneWindow> ImmuneWindows { get; set; } = new();
    [JsonProperty("hpTriggers")] public List<HpTrigger> HpTriggers { get; set; } = new();
    /// <summary>true = never auto-activated by area id (Delve_Main covers every Delve node). Attached when a manual scan sees one of its boss paths.</summary>
    [JsonProperty("soakAllowDead")] public bool SoakAllowDead { get; set; }
    /// <summary>Soak objects count only while this StateMachine state has one of the given values (Eater doom spheres: "active" = 2 means armed).</summary>
    [JsonProperty("soakStateName")] public string SoakStateName { get; set; }
    [JsonProperty("soakStateValues")] public List<long> SoakStateValues { get; set; } = new();
    /// <summary>Per soak path fragment: line colour (#RRGGBB) and on-screen label, e.g. the red / blue Dread roses.</summary>
    [JsonProperty("soakStyles")] public Dictionary<string, SoakStyle> SoakStyles { get; set; } = new();
    [JsonProperty("pickupHeuristic")] public bool PickupHeuristic { get; set; }
    [JsonProperty("manualOnly")] public bool ManualOnly { get; set; }
    [JsonProperty("act")] public int? Act { get; set; }
    [JsonProperty("campaignOrder")] public int? CampaignOrder { get; set; }
    [JsonProperty("id")] public string Id { get; set; }
    [JsonProperty("name")] public string Name { get; set; }
    [JsonProperty("arena")] public string Arena { get; set; }
    [JsonProperty("areaIds")] public List<string> AreaIds { get; set; } = new();
    [JsonProperty("uberAreaIds")] public List<string> UberAreaIds { get; set; } = new();
    [JsonProperty("uberAreaLevel")] public int? UberAreaLevel { get; set; }
    [JsonProperty("bossPathHints")] public List<string> BossPathHints { get; set; } = new();
    [JsonProperty("phases")] public List<PhaseDef> Phases { get; set; } = new();
    [JsonProperty("skills")] public List<SkillDef> Skills { get; set; } = new();
    /// <summary>Entity path fragments of soakable floor objects (filled in after the Recorder run).</summary>
    [JsonProperty("soakPaths")] public List<string> SoakPaths { get; set; } = new();
    /// <summary>Entity path fragments of objects the player must AVOID (drowning orbs, storm zones...).</summary>
    [JsonProperty("dangerPaths")] public List<string> DangerPaths { get; set; } = new();
    /// <summary>Effects share generic paths, so hazards made of effects are matched by the name of their visual (".ao" file), case-insensitive substring, e.g. "voidsand".</summary>
    /// <summary>Danger paths that are only drawn as small dots (already active objects), not as big circles.</summary>
    /// <summary>Projectile-like entities whose flight path is known in advance (Positioned.TravelStart/TravelTarget): draw where they land ("landing") or the lane they fly along ("lane").</summary>
    [JsonProperty("travelPaths")] public List<TravelDef> TravelPaths { get; set; } = new();
    /// <summary>Zones aimed at a ground point, read from actor actions (no entity exists for them).</summary>
    [JsonProperty("groundCircles")] public List<GroundCircleDef> GroundCircles { get; set; } = new();
    [JsonProperty("dangerDots")] public List<string> DangerDots { get; set; } = new();
    [JsonProperty("dangerVisuals")] public List<string> DangerVisuals { get; set; } = new();

    public bool IsUberArea(string areaId, int areaLevel) =>
        UberAreaIds.Contains(areaId) || (UberAreaLevel.HasValue && areaLevel >= UberAreaLevel.Value);
}

public class MonsterEntry
{
    [JsonProperty("meta")] public string Meta { get; set; }
    [JsonProperty("role")] public string Role { get; set; }
    [JsonProperty("dmgMult")] public float? DmgMult { get; set; }
    [JsonProperty("hpMult")] public float? HpMult { get; set; }
    [JsonProperty("skills")] public List<string> Skills { get; set; } = new();
}

public class BossDatabase
{
    private class BossFile { [JsonProperty("encounters")] public List<EncounterDef> Encounters { get; set; } = new(); }
    private class MonsterFile { [JsonProperty("monsters")] public Dictionary<string, List<MonsterEntry>> Monsters { get; set; } = new(); }

    public List<EncounterDef> Encounters { get; private set; } = new();
    public Dictionary<string, List<MonsterEntry>> Monsters { get; private set; } = new();

    public static BossDatabase Load(string pluginDir, Action<string> log)
    {
        var db = new BossDatabase();
        try
        {
            var bosses = Path.Combine(pluginDir, "Data", "bosses.json");
            if (File.Exists(bosses))
                db.Encounters = JsonConvert.DeserializeObject<BossFile>(File.ReadAllText(bosses))?.Encounters ?? new();
            var mon = Path.Combine(pluginDir, "Data", "monsters.json");
            if (File.Exists(mon))
                db.Monsters = JsonConvert.DeserializeObject<MonsterFile>(File.ReadAllText(mon))?.Monsters ?? new();
            log($"[EndgameBossMods2] Loaded {db.Encounters.Count} encounters, {db.Monsters.Count} monster groups");
        }
        catch (Exception ex) { log($"[EndgameBossMods2] DB load failed: {ex.Message}"); }
        return db;
    }

    public EncounterDef FindByAreaId(string areaId)
    {
        if (string.IsNullOrEmpty(areaId)) return null;
        var exact = Encounters.FirstOrDefault(e => e.AreaIds.Contains(areaId) || e.UberAreaIds.Contains(areaId));
        if (exact != null) return exact;
        // uber arenas often use the same id with a suffix (e.g. MapWorldsMemoryBoss2_Uber): accept a prefix match on a "MapWorlds*" id
        return Encounters.FirstOrDefault(e => e.AreaIds.Any(a => a.StartsWith("MapWorlds", StringComparison.Ordinal) && areaId.StartsWith(a, StringComparison.Ordinal)));
    }

    /// <summary>Boss entity paths (contains-match) for an encounter: monsters.json first, then bossPathHints.</summary>
    public List<string> BossPaths(EncounterDef enc)
    {
        var res = new List<string>();
        if (Monsters.TryGetValue(enc.Id, out var list))
            res.AddRange(list.Where(m => !string.IsNullOrEmpty(m.Meta)
                                         && !m.Meta.Contains(' ') && !m.Meta.Contains('{')          // descriptive, not a real path
                                         && !(m.Role ?? "").StartsWith("ALLY") && !(m.Role ?? "").Contains("soak"))   // never treat allies / soak objects as bosses
                          .Select(m => m.Meta));
        res.AddRange(enc.BossPathHints);
        return res.Distinct().ToList();
    }
}
