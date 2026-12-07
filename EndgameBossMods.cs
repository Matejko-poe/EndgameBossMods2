using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ExileCore2;
using ExileCore2.PoEMemory;
using ExileCore2.PoEMemory.Components;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Enums;
using ExileCore2.Shared.Helpers;
using Vector2N = System.Numerics.Vector2;
using Vector3N = System.Numerics.Vector3;

namespace EndgameBossMods2;

/// <summary>
/// One plugin for every endgame encounter. Auto-activates from Area.Id (+ area level for uber),
/// confirms the boss from entity paths, shows DBM-style timers/callouts, draws guide lines
/// (player -> boss, player -> soak object) and records everything for the measuring walkthrough.
/// </summary>
public partial class EndgameBossMods : BaseSettingsPlugin<EndgameBossModsSettings>
{
    private const float GridToWorld = 250f / 23f;
    private const float CameraAngle = 38.7f * MathF.PI / 180f;
    private static readonly float CameraAngleCos = MathF.Cos(CameraAngle);
    private static readonly float CameraAngleSin = MathF.Sin(CameraAngle);

    private BossDatabase _db = new();
    private readonly Recorder _rec = new();

    // Active encounter
    private EncounterDef _enc;
    private bool _uber;
    private string _areaId = "";
    private int _areaLevel;
    private List<string> _bossPaths = new();

    // Tracked entities
    private readonly Dictionary<uint, Entity> _bosses = new();
    private readonly Dictionary<uint, string> _lastSkill = new();
    private readonly Dictionary<(uint, string), double> _lastSkillWrite = new();
    private readonly Dictionary<uint, int> _lastHpStep = new();
    private readonly Dictionary<uint, (string Path, double SpawnT)> _spawned = new();
    private readonly Dictionary<string, int> _spawnCountByPath = new();
    private readonly HashSet<string> _lastBuffs = new();
    private double _nextBuffPoll;
    private double _nextSnap;
    private double _previewUntil;
    // stage / start / end tracking
    private readonly Dictionary<string, int> _evCount = new();
    private readonly HashSet<string> _seenSpawn = new();
    private int _stageIdx;
    private double _stageChangedAt;
    private float _fightHp = 100f;
    private double _firstBossSeen;
    private bool _ended;
    private double _endedAt, _deadSince;
    private bool _testMode;
    private double _testStart;
    private readonly Dictionary<uint, (double T0, float Hp)> _immuneSince = new();
    private readonly HashSet<uint> _wasAttackable = new();
    private readonly List<(string Boss, float Hp, double Dur)> _immuneHistory = new();
    private readonly System.Diagnostics.Stopwatch _hudClock = System.Diagnostics.Stopwatch.StartNew();
    private double Now => _hudClock.Elapsed.TotalSeconds;
    private bool _manualScan;   // started with the scan hotkey (any area: Delve architects, unknown bosses ...)
    private double _nextScan;
    private class ActiveTimer { public string Label; public double Start; public double Duration; public string Kind; public string Key; }
    private readonly List<ActiveTimer> _active = new();
    private bool _scanMode;     // exploring an area that is not in the database (Settings.ScanUnknownBosses)
    private bool _engaged;

    // Timers learned/measured at runtime: skill -> (last cast time, interval list)
    private class SkillStat { public double LastCast = double.NegativeInfinity; public int Count; public double IntervalSum; public string Callout; public float? DbCooldown; public string Voice; public bool Armed; }
    private readonly Dictionary<string, SkillStat> _stats = new();
    private string _currentCallout = "";
    private double _calloutUntil;

    // Cached for Render
    private Vector3N _playerPos;
    private Vector2N _playerGrid;
    private Render _playerRender;
    private bool? _largeMap;
    private Vector2N _mapCenter;
    private float _mapScale;
    private readonly List<(Vector3N Pos, string Label, bool Soak, bool Attackable)> _targets = new();
    private readonly List<(string Skill, string Boss, float Hp)> _bossInfo = new();
    private readonly List<Vector3N> _dangers = new();
    private readonly List<Vector3N> _dots = new();

    // Attackable-target tracking (real Sirus among clones, Elder vs Shaper, ...)
    private readonly Dictionary<uint, bool> _lastAttackable = new();
    private readonly Dictionary<uint, HashSet<string>> _lastBossBuffs = new();
    private readonly Queue<(double T, float Hp)> _hpHistory = new();
    private uint _focusId;
    private string _attackNowLabel = "";
    private string _attackNextLabel = "";

    public EndgameBossMods() { Name = "Endgame Boss Mods 2"; }

    /// <summary>Saved settings written by an older build can contain null for these nodes (they used to be plain strings).</summary>
    private void EnsureSettingNodes()
    {
        Settings.ForceEncounterId ??= new ExileCore2.Shared.Nodes.TextNode("");
        Settings.DisabledEncounters ??= new ExileCore2.Shared.Nodes.TextNode("");
        Settings.ViewedEncounterId ??= new ExileCore2.Shared.Nodes.TextNode("");
        Settings.TestEncounterId ??= new ExileCore2.Shared.Nodes.TextNode("");
        Settings.TestEncounterId.Value ??= "";
        Settings.EncounterOptions ??= new ExileCore2.Shared.Nodes.TextNode("{}");
        if (string.IsNullOrWhiteSpace(Settings.EncounterOptions.Value)) Settings.EncounterOptions.Value = "{}";
        Settings.ForceEncounterId.Value ??= "";
        Settings.DisabledEncounters.Value ??= "";
        Settings.ViewedEncounterId.Value ??= "";
    }

    public override bool Initialise()
    {
        EnsureSettingNodes();
        _db = BossDatabase.Load(DirectoryFullName, s => LogMessage(s));
        // plugin enabled/reloaded while already inside an arena: start tracking without needing a zone change
        try { if (GameController.InGame) AreaChange(GameController.Area.CurrentArea); } catch { }
        return true;
    }

    private string RecordingsDir => Path.Combine(DirectoryFullName, "Recordings");

    public override void AreaChange(AreaInstance area)
    {
        var resumeManualScan = _manualScan;   // scan started with the hotkey survives zone changes (Delve: stairs/portal into the arena)
        _rec.Close();
        _enc = null; _uber = false; _scanMode = false; _manualScan = false; _active.Clear();
        _bosses.Clear(); _lastSkill.Clear(); _lastHpStep.Clear(); _spawned.Clear();
        _spawnCountByPath.Clear(); _lastBuffs.Clear(); _lastAttackable.Clear(); _lastBossBuffs.Clear(); _hpHistory.Clear(); _focusId = 0; _engaged = false; _immuneSince.Clear(); _wasAttackable.Clear(); _immuneHistory.Clear(); _evCount.Clear(); _seenSpawn.Clear(); _pickupSeen.Clear(); _travel.Clear(); _laneBalls.Clear(); _safeSpot = null; _travelFirst.Clear(); _travelLogged.Clear(); _visCache.Clear(); _prevHp = -1; _soakMem.Clear(); _soakLogged.Clear(); _effectVisSeen.Clear(); _stageIdx = 0; _firstBossSeen = 0; _ended = false; _endedAt = 0; _deadSince = 0; _nextSnap = 0; _stats.Clear(); _targets.Clear(); _bossInfo.Clear();
        _currentCallout = "";
        ClearZones();

        _areaId = area?.Area?.Id ?? "";
        _areaLevel = area?.RealLevel ?? 0;
        LogMessage($"[EndgameBossMods2] Area changed: id='{_areaId}' level={_areaLevel} name='{area?.Area?.Name}'");

        // manual selection from the GUI wins over auto-detection (useful when an area id is unknown/wrong)
        EnsureSettingNodes();
        var forceId = Settings.ForceEncounterId.Value ?? "";
        var forced = forceId == "" ? null : _db.Encounters.FirstOrDefault(e => e.Id == forceId);
        var enc = forced ?? _db.FindByAreaId(_areaId);
        if (enc == null)
        {
            if (resumeManualScan) { ToggleManualScan(); return; }   // keep scanning in the new zone
            StartAutoScan(area);
            return;
        }
        if ((Settings.DisabledEncounters.Value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Contains(enc.Id)) return;

        _enc = enc;
        _uber = Settings.UberMode.Value switch
        {
            1 => false,
            2 => true,
            _ => enc.IsUberArea(_areaId, _areaLevel)
        };
        _bossPaths = _db.BossPaths(enc);
        foreach (var s in enc.Skills)
            _stats[s.Key] = new SkillStat { Callout = s.Callout, DbCooldown = CooldownFor(s), Voice = s.Voice };

        if (Settings.RecorderEnable.Value)
            _rec.Open(RecordingsDir, enc.Id, _areaId, _areaLevel, _uber);
        LogMessage($"[EndgameBossMods2] Activated: {enc.Name}{(_uber ? " (UBER)" : "")} area={_areaId} lvl={_areaLevel}");
    }

    /// <summary>
    /// PoE 2: most bosses are not in the database yet. In every non-town area outside the database the plugin waits
    /// (idle, no file written) and starts the recorder the moment a unique / "...Boss..." monster appears (see IsBossEntity).
    /// </summary>
    private void StartAutoScan(AreaInstance area)
    {
        if (!Settings.AutoScanUnknown.Value || !Settings.RecorderEnable.Value) return;
        if (area?.Area == null || area.Area.IsTown || area.Area.IsHideout) return;
        var safe = new string((_areaId ?? "").Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());
        _enc = new EncounterDef { Id = "auto_" + safe, Name = "Auto scan: " + (area.Area.Name ?? _areaId), AreaIds = new List<string> { _areaId } };
        _uber = false;
        _bossPaths = new List<string>();
        _scanMode = true; _manualScan = false; _nextSnap = 0;
        LogMessage($"[EndgameBossMods2] Auto scan armed in '{_areaId}' (lvl {_areaLevel}) - waiting for a unique/boss monster");
    }

    /// <summary>Cooldown for a skill: in uber an explicit uberCooldownSec wins (0 or less = no fixed cooldown, no bar).</summary>
    private float? CooldownFor(SkillDef s) => _uber && s.UberCooldownSec.HasValue ? (s.UberCooldownSec > 0 ? s.UberCooldownSec : null) : s.CooldownSec;

    /// <summary>During a manual scan: when a monster matches a manualOnly encounter (e.g. the Delve Abyssal Lich) switch to it, so its timers/bars/hp triggers appear.</summary>
    private void TryAttachEncounter(Entity e)
    {
        if (!_manualScan || _enc == null || !_enc.Id.StartsWith("manual_")) return;
        var path = e.Path ?? "";
        foreach (var enc in _db.Encounters)
        {
            if (!enc.ManualOnly) continue;
            var paths = _db.BossPaths(enc);
            if (!paths.Any(pp => path.Contains(pp, StringComparison.Ordinal))) continue;
            _enc = enc; _bossPaths = paths; _stats.Clear();
            foreach (var sk in enc.Skills)
                _stats[sk.Key] = new SkillStat { Callout = sk.Callout, DbCooldown = CooldownFor(sk), Voice = sk.Voice };
            LogMessage($"[EndgameBossMods2] Manual scan matched encounter '{enc.Name}'");
            return;
        }
    }

    private bool IsBossEntity(Entity e)
    {
        if (IsBossPath(e.Path)) return true;
        if (!_scanMode || e.Type != EntityType.Monster || !e.IsAlive || !e.IsHostile) return false;
        if (e.Rarity == MonsterRarity.Unique) return true;
        if (!_manualScan)
            return Settings.AutoScanBossPaths.Value && (e.Path ?? "").Contains("Boss", StringComparison.OrdinalIgnoreCase);
        // manual scan (Delve architects, league bosses ...): rares close to you and anything called Architect/Boss
        var path = e.Path ?? "";
        if (path.Contains("Architect", StringComparison.OrdinalIgnoreCase) || path.Contains("Boss", StringComparison.OrdinalIgnoreCase)) return true;
        return e.Rarity == MonsterRarity.Rare && DistanceToPlayer(e) < Settings.ManualScanRareRadius.Value;
    }

    /// <summary>Scan hotkey / GUI button: start or stop recording the current fight in ANY area (not only database encounters).</summary>
    private void ToggleManualScan()
    {
        if (_manualScan)
        {
            _rec.Close(); _manualScan = false; _scanMode = false; _enc = null; _bosses.Clear(); _active.Clear();
            LogMessage("[EndgameBossMods2] Manual scan stopped");
            return;
        }
        if (_enc != null && !_scanMode)
        {
            LogMessage($"[EndgameBossMods2] '{_enc.Name}' is a known encounter and is already being recorded");
            return;
        }
        if (_scanMode)   // auto scan was waiting for a unique monster - make it manual and start now
        {
            _manualScan = true; _engaged = true; ScanOpenIfNeeded();
            return;
        }
        var area = GameController.Area.CurrentArea;
        var safe = new string((_areaId ?? "").Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());
        _enc = new EncounterDef { Id = "manual_" + safe, Name = "Manual scan: " + (area?.Area?.Name ?? _areaId), AreaIds = new List<string> { _areaId } };
        _uber = _areaLevel >= 85;
        _bossPaths = new List<string>();
        _scanMode = true; _manualScan = true; _engaged = true; _nextSnap = 0;
        if (Settings.RecorderEnable.Value) _rec.Open(RecordingsDir, _enc.Id, _areaId, _areaLevel, _uber);
        LogMessage($"[EndgameBossMods2] Manual scan STARTED in '{_areaId}' (lvl {_areaLevel})");
    }

    private void ScanOpenIfNeeded()
    {
        if (!_scanMode || _rec.IsOpen || !Settings.RecorderEnable.Value) return;
        _rec.Open(RecordingsDir, _enc.Id, _areaId, _areaLevel, _uber);
        LogMessage($"[EndgameBossMods2] SCAN: boss found in '{_areaId}' - recording started");
    }

    private bool IsBossPath(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        foreach (var p in _bossPaths)
            if (path.Contains(p, StringComparison.Ordinal)) return true;
        return false;
    }

    private List<(EncounterDef Enc, List<string> Paths)> _manualBossPaths;

    /// <summary>
    /// Known manual-only bosses (Delve: Kurgal, Aul ...) are attached automatically the moment their entity appears, WITHOUT pressing the scan hotkey.
    /// Nothing else is scanned: unknown monsters are still ignored, so there is no spam in normal Delve nodes.
    /// </summary>
    private bool TryAutoAttachKnownBoss(Entity entity)
    {
        if ((_enc != null && !_enc.Id.StartsWith("auto_")) || entity.Type != EntityType.Monster) return false;
        _manualBossPaths ??= _db.Encounters.Where(e => e.ManualOnly).Select(e => (e, _db.BossPaths(e))).ToList();
        var path = entity.Path ?? "";
        foreach (var (enc, paths) in _manualBossPaths)
        {
            if (paths.Count == 0 || !paths.Any(pp => path.Contains(pp, StringComparison.Ordinal))) continue;
            if ((Settings.DisabledEncounters.Value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Contains(enc.Id)) return false;
            _enc = enc; _bossPaths = paths; _stats.Clear();
            foreach (var sk in enc.Skills)
                _stats[sk.Key] = new SkillStat { Callout = sk.Callout, DbCooldown = CooldownFor(sk), Voice = sk.Voice };
            _uber = false; _scanMode = false; _manualScan = false; _nextSnap = 0;
            if (Settings.RecorderEnable.Value && !_rec.IsOpen) _rec.Open(RecordingsDir, enc.Id, _areaId, _areaLevel, _uber);
            LogMessage($"[EndgameBossMods2] Auto-attached known boss '{enc.Name}' in '{_areaId}' (no scan needed)");
            return true;
        }
        return false;
    }

    public override void EntityAdded(Entity entity)
    {
        if (entity != null && (_enc == null || _enc.Id.StartsWith("auto_")) && !string.IsNullOrEmpty(entity.Path)) TryAutoAttachKnownBoss(entity);
        if (_enc == null || entity == null) return;
        var path = entity.Path;
        if (string.IsNullOrEmpty(path)) return;
        if (entity.Type == EntityType.Monster && _seenSpawn.Count < 400) _seenSpawn.Add(path);

        if (entity.Type == EntityType.Monster && IsBossEntity(entity))
        {
            _bosses[entity.Id] = entity;
            TryAttachEncounter(entity);
            ScanOpenIfNeeded();
            _rec.Write("spawn", new { id = entity.Id, path, kind = "boss", pos = Pos(entity) });
            return;
        }

        if (!Settings.RecordGroundObjects.Value || !_rec.IsOpen) return;
        if (entity.Type is EntityType.Player or EntityType.Npc or EntityType.WorldItem) return;

        // Cap per-path spam (summary is written when the area changes via counts below)
        _spawnCountByPath.TryGetValue(path, out var n);
        _spawnCountByPath[path] = n + 1;
        if (n >= 40) return;

        var d = DistanceToPlayer(entity);
        if (d > Settings.GroundObjectMaxDistance.Value && entity.Type != EntityType.Monster) return;

        _spawned[entity.Id] = (path, _rec.T);
        _rec.NoteSpawn(path);
        _rec.Write("spawn", new { id = entity.Id, path, type = entity.Type.ToString(), rarity = entity.Rarity.ToString(), pos = Pos(entity), dist = Math.Round(d, 1), hostile = entity.IsHostile });
    }

    public override void EntityRemoved(Entity entity)
    {
        if (_enc == null || entity == null) return;
        _soakMem.Remove(entity.Id);
        if (_bosses.Remove(entity.Id))
            _rec.Write("despawn", new { id = entity.Id, path = entity.Path, kind = "boss" });
        else if (_spawned.Remove(entity.Id, out var s))
        {
            _rec.Write("despawn", new { id = entity.Id, path = s.Path, life = Math.Round(_rec.T - s.SpawnT, 2) });
            _rec.NoteDespawn(s.Path, _rec.T - s.SpawnT);
        }
    }

    private static object Pos(Entity e) => new { x = Math.Round(e.GridPos.X, 1), y = Math.Round(e.GridPos.Y, 1) };

    private float DistanceToPlayer(Entity e) =>
        Vector2N.Distance(e.GridPos, GameController.Player.GridPos);

    public override void Tick()
    {
        SyncPause();
        if (!Settings.Enable.Value || !GameController.InGame)
            return;
        if (Settings.ScanKey.PressedOnce()) ToggleManualScan();
        if (Settings.TestKey.PressedOnce()) ToggleTestMode();
        UpdateZones();   // independent of the active encounter: several bosses per area all get their zones
        if (_enc == null)
            return;

        var player = GameController.Player;
        _playerPos = player.Pos;
        _playerGrid = player.GridPos;
        _playerRender = player.GetComponent<Render>();
        UpdateMapState();

        // Re-scan bosses in case EntityAdded was missed
        if (_bosses.Count == 0 || _bosses.Values.All(b => !b.IsValid) || (_scanMode && Now >= _nextScan))
        {
            _nextScan = Now + 0.5;
            foreach (var m in GameController.EntityListWrapper.ValidEntitiesByType[EntityType.Monster])
                if (IsBossEntity(m) && (_bosses.ContainsKey(m.Id) || _bosses.Count < 40)) { _bosses[m.Id] = m; TryAttachEncounter(m); ScanOpenIfNeeded(); }
        }

        _bossInfo.Clear();
        _targets.Clear();
        var now = Now;

        foreach (var boss in _bosses.Values.ToList())
        {
            if (!boss.IsValid) continue;
            var skillName = "";
            try { skillName = boss.GetComponent<Actor>()?.CurrentAction?.Skill?.Name ?? ""; } catch { }

            var hp = boss.GetComponent<Life>()?.HPPercentage ?? 1f;
            _rec.NoteBossSeen();
            if (_firstBossSeen == 0 && boss.IsValid) _firstBossSeen = now;
            _bossInfo.Add((skillName, boss.Path, hp));
            var attackable = IsAttackable(boss);
            UpdateImmune(boss, attackable, hp, now);
            var hadState = _lastAttackable.TryGetValue(boss.Id, out var wasA);
            if (!hadState || wasA != attackable)
            {
                // not events: a boss first seen already immune, and a boss that simply died (hp 0)
                if ((hadState || attackable) && (attackable || (boss.IsAlive && hp > 0.005f)))
                {
                    var evKey = EvName(boss) + ":" + (attackable ? "attackable" : "immune");
                    _evCount[evKey] = _evCount.GetValueOrDefault(evKey) + 1;
                }
                _lastAttackable[boss.Id] = attackable;
                _rec.Write("attackable", new { id = boss.Id, boss = ShortName(boss.Path), attackable, hp = Math.Round(hp * 100, 1) });
                _rec.NoteAttackable(ShortName(boss.Path), attackable, hp);
            }
            if (boss.IsAlive) _targets.Add((boss.Pos, ShortName(boss.Path) + (attackable ? "  << ATTACK" : ""), false, attackable));
            RecordBossBuffs(boss);

            // hp step recording (every 5%)
            var step = (int)MathF.Floor(hp * 20f);
            if (!_lastHpStep.TryGetValue(boss.Id, out var ls) || ls != step)
            {
                _lastHpStep[boss.Id] = step;
                _rec.Write("hp", new { id = boss.Id, path = ShortName(boss.Path), hp = Math.Round(hp * 100, 1) });
                _rec.NoteHp(ShortName(boss.Path), hp * 100f);
            }

            // skill transitions
            _lastSkill.TryGetValue(boss.Id, out var prev);
            // same skill id flickering on/off (e.g. DoLiterallyNothing fires ~15x/s) is recorded at most once per second
            var spamKey = (boss.Id, skillName);
            var isSpam = !string.IsNullOrEmpty(skillName) && _lastSkillWrite.TryGetValue(spamKey, out var lastW) && now - lastW < 1.0;
            if (!string.IsNullOrEmpty(skillName) && skillName != prev && !isSpam)
            {
                _lastSkillWrite[spamKey] = now;
                _rec.Write("skill", new
                {
                    id = boss.Id, boss = ShortName(boss.Path), skill = skillName,
                    hp = Math.Round(hp * 100, 1), dist = Math.Round(DistanceToPlayer(boss), 1),
                    pos = Pos(boss), playerPos = new { x = Math.Round(_playerGrid.X, 1), y = Math.Round(_playerGrid.Y, 1) }
                });
                _rec.NoteSkill(ShortName(boss.Path), skillName, hp, DistanceToPlayer(boss));
                OnSkillStart(skillName, now);
            }
            _lastSkill[boss.Id] = skillName;
        }

        UpdateStage(now);
        UpdateEnded(now);
        UpdateFocus(now);
        ScanDangers();
        ScanTravel(now);
        RecordHit(player, now);
        TakeSnapshot(now, player);

        // soak objects (paths come from bosses.json soakPaths after the Recorder run)
        if (Settings.LineToSoak.Value && _enc.SoakPaths.Count > 0 && Opt(_enc.Id, "soak"))
        {
            foreach (var kind in new[] { EntityType.Effect, EntityType.MiscellaneousObjects, EntityType.IngameIcon, EntityType.Monster, EntityType.None })
            {
                IEnumerable<Entity> list;
                try { list = GameController.EntityListWrapper.ValidEntitiesByType[kind]; } catch { continue; }
                foreach (var e in list)
                {
                    var p = e.Path;
                    if (string.IsNullOrEmpty(p)) continue;
                    foreach (var sp in _enc.SoakPaths)
                        if (p.Contains(sp, StringComparison.Ordinal))
                        {
                            // handled/activated spheres have CurHP 0, except for encounters that list their soak monsters as always valid
                            if (kind == EntityType.Monster && !e.IsAlive && !_enc.SoakAllowDead) break;
                            if (!string.IsNullOrEmpty(_enc.SoakStateName) && !SoakStateOk(e)) break;
                            if (_soakLogged.Add(e.Id))
                                LogMessage($"[EndgameBossMods2] soak object {ShortName(p)} id={e.Id} alive={e.IsAlive} targetable={e.IsTargetable} hidden={e.IsHidden} dist={DistanceToPlayer(e):F0}");
                            if (_enc.SoakAllowDead) _soakMem[e.Id] = (e.Pos, ShortName(p), Now);
                            else _targets.Add((e.Pos, ShortName(p), true, false));
                            break;
                        }
                }
            }
            if (_enc.SoakAllowDead)
            {
                foreach (var id in _soakMem.Where(kv => Now - kv.Value.LastSeen > 45).Select(kv => kv.Key).ToList()) _soakMem.Remove(id);
                foreach (var m in _soakMem.Values) _targets.Add((m.Pos, m.Label, true, false));
            }
        }

        // Dread "pick up the rose": the rose entity is not identified yet, so while no boss is attackable we draw a line to the
        // nearest TARGETABLE interactable object (not portals/doors/doodads). Every candidate is also written to the recording
        // ("pickupcand") so its real path can be put into soakPaths afterwards.
        if (_enc.PickupHeuristic && Settings.LineToSoak.Value && Opt(_enc.Id, "soak") && !_bosses.Values.Any(b => b.IsValid && IsAttackable(b)))
        {
            foreach (var kind in PickupTypes)
            {
                IEnumerable<Entity> list;
                try { list = GameController.EntityListWrapper.ValidEntitiesByType[kind]; } catch { continue; }
                foreach (var e in list)
                {
                    if (!e.IsValid || !e.IsTargetable || e.IsHidden) continue;
                    var p = e.Path;
                    if (string.IsNullOrEmpty(p) || PickupExclude.Any(x => p.Contains(x, StringComparison.OrdinalIgnoreCase))) continue;
                    if (_pickupSeen.Add(e.Id))
                        _rec.Write("pickupcand", new { id = e.Id, path = p, kind = kind.ToString(), x = Math.Round(e.GridPos.X, 1), y = Math.Round(e.GridPos.Y, 1), d = Math.Round(DistanceToPlayer(e), 0) });
                    _targets.Add((e.Pos, "ROSE? " + ShortName(p), true, false));
                }
            }
        }

        // player buff diff
        if (Settings.RecordPlayerBuffs.Value && _rec.IsOpen && now >= _nextBuffPoll)
        {
            _nextBuffPoll = now + 0.1;
            try
            {
                var cur = new HashSet<string>();
                var buffs = player.GetComponent<Buffs>()?.BuffsList;
                if (buffs != null) foreach (var b in buffs) if (!string.IsNullOrEmpty(b.Name)) cur.Add(b.Name);
                foreach (var n in cur) if (!_lastBuffs.Contains(n)) _rec.Write("buff+", new { name = n });
                foreach (var n in _lastBuffs) if (!cur.Contains(n)) _rec.Write("buff-", new { name = n });
                _lastBuffs.Clear(); foreach (var n in cur) _lastBuffs.Add(n);
            }
            catch { }
        }

        // manual marker (press while the boss does something we should look at)
        if (Settings.MarkKey.PressedOnce() && _rec.IsOpen)
        {
            var nearby = new List<object>();
            foreach (var kv in _spawned.Take(30)) nearby.Add(new { kv.Key, kv.Value.Path });
            _rec.Write("mark", new
            {
                playerPos = new { x = Math.Round(_playerGrid.X, 1), y = Math.Round(_playerGrid.Y, 1) },
                boss = _bossInfo.Select(b => new { b.Skill, hp = Math.Round(b.Hp * 100, 1) }),
                recentSpawns = nearby
            });
            LogMessage("[EndgameBossMods2] mark written");
        }
        return;
    }

    /// <summary>Match a started boss skill against the DB, update timers/callout.</summary>
    private void OnSkillStart(string skillName, double now)
    {
        foreach (var def in _enc.Skills)
        {
            if (!def.MatchesSkill(skillName)) continue;
            if (!_stats.TryGetValue(def.Key, out var st)) continue;
            if (st.Count > 0) st.IntervalSum += now - st.LastCast;
            st.LastCast = now; st.Count++; st.Armed = true;
            var skillOn = Opt(_enc.Id, "skill:" + def.Key);
            if (!string.IsNullOrEmpty(def.Callout) && skillOn && Opt(_enc.Id, "callouts")) { _currentCallout = def.Callout; _calloutUntil = now + (def.CastSec ?? 4f); }
            if (def.CastSec is > 0f && Settings.ShowBars.Value && skillOn && Opt(_enc.Id, "bars"))
            {
                _active.RemoveAll(a => a.Key == def.Key);
                _active.Add(new ActiveTimer { Key = def.Key, Label = string.IsNullOrEmpty(def.Callout) ? def.Name : def.Callout, Start = now, Duration = def.CastSec.Value, Kind = def.Kind ?? "" });
            }
            // wiki-only / unmeasured skill: readable warning + grey "earliest next cast" bar (lower bound from the wiki)
            if (string.IsNullOrEmpty(def.Callout) && skillOn && Settings.WarnUnknownSkills.Value && Settings.ShowCallouts.Value)
            {
                var w = DescribeUnknownSkill(skillName);
                if (w != null) { _currentCallout = w; _calloutUntil = now + 3f; }
            }
            if (def.WikiCooldownSec is > 0f && def.WikiCooldownSec >= Settings.WikiTimerMinSec.Value && def.CooldownSec == null && skillOn && Settings.ShowWikiTimers.Value && Settings.ShowBars.Value)
            {
                var k = def.Key + "#wiki";
                _active.RemoveAll(a => a.Key == k);
                _active.Add(new ActiveTimer { Key = k, Label = "earliest next: " + (string.IsNullOrEmpty(def.Name) ? def.Key : def.Name), Start = now, Duration = def.WikiCooldownSec.Value, Kind = "wiki" });
            }
            return;
        }
        // Not in the database: warn anyway, so unknown bosses are readable from their skill names alone.
        if (Settings.WarnUnknownSkills.Value && Settings.ShowCallouts.Value)
        {
            var w = DescribeUnknownSkill(skillName);
            if (w != null) { _currentCallout = w; _calloutUntil = now + 3f; }
        }
    }

    private static readonly System.Text.RegularExpressions.Regex CamelSplit = new(@"(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])", System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly string[] SkillPrefixes = { "SSM", "SOC", "EAS", "EAA", "MAS", "MAAS", "MPS", "GPS", "TC", "GT", "GS", "GA", "EG", "MD", "CGE", "DTT" };

    /// <summary>
    /// Readable warning from an internal skill id, e.g. HagBossIceSpearBarrage -> "BARRAGE: Hag Boss Ice Spear Barrage".
    /// Keyword based (no numbers, no guessing about timing). Plain melee / intro actions return null (no warning).
    /// </summary>
    internal static string DescribeUnknownSkill(string id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        if (id.Contains("Melee", StringComparison.OrdinalIgnoreCase) || id.Contains("Engage", StringComparison.OrdinalIgnoreCase)
            || id.Contains("EmptyAction", StringComparison.OrdinalIgnoreCase) || id.Equals("Move", StringComparison.OrdinalIgnoreCase)
            || id.Contains("Idle", StringComparison.OrdinalIgnoreCase)) return null;
        var core = id;
        foreach (var pre in SkillPrefixes)
            if (core.Length > pre.Length + 2 && core.StartsWith(pre, StringComparison.Ordinal) && char.IsUpper(core[pre.Length])) { core = core[pre.Length..]; break; }
        var pretty = string.Join(' ', CamelSplit.Split(core));
        bool Has(params string[] ks) { foreach (var k in ks) if (id.Contains(k, StringComparison.OrdinalIgnoreCase)) return true; return false; }
        // Order matters: minions/revive first, then combined leap+slam, then area, beams, projectiles, movement.
        string tag =
            Has("Minion", "Summon", "Raise", "Hoard", "Revive", "Resurrect") ? "ADDS" :
            Has("Leap", "Jump") && Has("Slam", "Stomp") ? "JUMP+AREA" :
            Has("Slam", "Nova", "Wave", "Explode", "Detonate", "Field", "Spike", "Geyser", "Cascade", "Stomp") ? "AREA" :
            Has("Beam", "Laser", "Breath", "Flamethrower") ? "BEAM" :
            Has("Barrage", "Shard", "Spear", "Bomb", "Fire", "Throw", "Grenade", "Cannon", "Orb", "Ball", "Mortar") ? "PROJECTILES" :
            Has("Charge", "Dash", "Leap", "Jump", "Teleport", "Dodge") ? "MOVE" :
            Has("Enrage") ? "ENRAGE" :
            "SKILL";
        return $"{tag}: {pretty}";
    }


    /// <summary>
    /// A boss we can actually damage right now: alive, targetable, not hidden, no hidden_monster buff.
    /// Sirus clones / the invulnerable half of Elder+Shaper should fail one of these. Exact invulnerability
    /// buff names are logged by RecordBossBuffs - add them to InvulnBuffs after the walkthrough.
    /// </summary>
    private static readonly string[] InvulnBuffs =
    {
        "hidden_monster", "monster_invulnerable", "invulnerable",
        // measured on Uber Elder (2026-11-25): who is immune right now
        "uber_elder_immune_buff", "uber_shaper_immune_buff", "shaper_immune",
        // measured on Sirus: no player nearby -> immune
        "no_players_in_range_immunity"
    };

    private static bool IsAttackable(Entity boss)
    {
        try
        {
            if (!boss.IsAlive || !boss.IsTargetable || boss.IsHidden) return false;
            var buffs = boss.GetComponent<Buffs>();
            if (buffs != null)
                foreach (var b in InvulnBuffs)
                    if (buffs.HasBuff(b)) return false;
            return true;
        }
        catch { return false; }
    }

    private void RecordBossBuffs(Entity boss)
    {
        if (!_rec.IsOpen) return;
        try
        {
            var cur = new HashSet<string>();
            var list = boss.GetComponent<Buffs>()?.BuffsList;
            if (list != null) foreach (var b in list) if (!string.IsNullOrEmpty(b.Name)) cur.Add(b.Name);
            if (!_lastBossBuffs.TryGetValue(boss.Id, out var prev)) prev = _lastBossBuffs[boss.Id] = new HashSet<string>();
            foreach (var n in cur) if (!prev.Contains(n)) { _rec.Write("bossbuff+", new { id = boss.Id, boss = ShortName(boss.Path), name = n }); _rec.NoteBossBuff(ShortName(boss.Path), n, true); }
            foreach (var n in prev) if (!cur.Contains(n)) { _rec.Write("bossbuff-", new { id = boss.Id, boss = ShortName(boss.Path), name = n }); _rec.NoteBossBuff(ShortName(boss.Path), n, false); }
            prev.Clear(); foreach (var n in cur) prev.Add(n);
        }
        catch { }
    }

    /// <summary>Pick the boss to hit (nearest attackable), keep ~10s of its HP for a DPS estimate, name the "next" one.</summary>
    private void UpdateFocus(double now)
    {
        _attackNowLabel = ""; _attackNextLabel = "";
        Entity focus = null; var best = float.MaxValue;
        foreach (var b in _bosses.Values)
        {
            if (!b.IsValid || !IsAttackable(b)) continue;
            var d = DistanceToPlayer(b);
            if (d < best) { best = d; focus = b; }
        }
        if (focus == null) { _focusId = 0; _hpHistory.Clear(); }
        else
        {
            if (_focusId != focus.Id) { _focusId = focus.Id; _hpHistory.Clear(); }
            _attackNowLabel = string.Join(" + ", _bosses.Values.Where(b => b.IsValid && IsAttackable(b)).Select(b => ShortName(b.Path)).Distinct());
            var hp = focus.GetComponent<Life>()?.HPPercentage ?? 1f;
            _hpHistory.Enqueue((now, hp));
            while (_hpHistory.Count > 1 && now - _hpHistory.Peek().T > 10) _hpHistory.Dequeue();
        }

        // "next": a living boss that is currently NOT attackable (other half of Elder/Shaper, ...)
        var other = _bosses.Values.FirstOrDefault(b => b.IsValid && b.IsAlive && b.Id != _focusId && !IsAttackable(b));
        if (other != null) _attackNextLabel = ShortName(other.Path);
    }

    /// <summary>Fraction of max HP lost per second on the focus boss over ~10s (null if not enough data).</summary>
    private float? HpPerSecond()
    {
        if (_hpHistory.Count < 2) return null;
        var first = _hpHistory.Peek(); var last = _hpHistory.Last();
        var dt = last.T - first.T;
        if (dt < 3) return null;
        var rate = (first.Hp - last.Hp) / (float)dt;
        return rate > 0.0005f ? rate : null;
    }


    /// <summary>
    /// Periodic full-state sample (default every 250 ms): player vitals + position, every boss (pos, rotation, hp, es,
    /// skill, animation, targetable/attackable) and every nearby non-player object (beams, orbs, portals, puddles, adds)
    /// with position/rotation/animation id. This is what lets us reconstruct a fight afterwards without pausing it.
    /// </summary>
    private void TakeSnapshot(double now, Entity player)
    {
        if (!_rec.IsOpen || now < _nextSnap) return;
        // Two-speed recording: while you are still clearing / walking to the boss we sample slowly with few objects;
        // the moment a boss is close, damaged or casting we switch to the fast rate and stay there.
        if (!_engaged && Settings.EngageOnSight.Value && _bosses.Values.Any(b => b.IsValid))
        {
            // PoE 2: record every unique from the moment it is loaded, whatever the distance (no range gate)
            _engaged = true;
            var first = _bosses.Values.First(b => b.IsValid);
            _rec.Write("engaged", new { boss = ShortName(first.Path), dist = Math.Round(DistanceToPlayer(first), 1), reason = "sight" });
            LogMessage($"[EndgameBossMods2] Unique/boss in sight ({ShortName(first.Path)}) - fast recording");
        }
        if (!_engaged)
        {
            foreach (var b in _bosses.Values)
            {
                if (!b.IsValid) continue;
                var hpNow = b.GetComponent<Life>()?.HPPercentage ?? 1f;
                if (DistanceToPlayer(b) < Settings.EngageDistance.Value || hpNow < 0.999f || !string.IsNullOrEmpty(SafeSkill(b)))
                {
                    _engaged = true;
                    _rec.Write("engaged", new { boss = ShortName(b.Path), dist = Math.Round(DistanceToPlayer(b), 1), hp = Math.Round(hpNow * 100, 1) });
                    LogMessage($"[EndgameBossMods2] Fight engaged ({ShortName(b.Path)}) - fast recording");
                    break;
                }
            }
        }
        _nextSnap = now + (_engaged ? Settings.SnapshotIntervalMs.Value : Settings.PreFightIntervalMs.Value) / 1000.0;

        try
        {
            var life = player.GetComponent<Life>();
            var me = new
            {
                x = Math.Round(_playerGrid.X, 1), y = Math.Round(_playerGrid.Y, 1),
                hp = life?.CurHP, hpMax = life?.MaxHP, es = life?.CurES, esMax = life?.MaxES, mana = life?.CurMana,
                alive = player.IsAlive,
                skill = SafeSkill(player)
            };

            var bosses = new List<object>();
            foreach (var b in _bosses.Values)
            {
                if (!b.IsValid) continue;
                var bl = b.GetComponent<Life>();
                bosses.Add(new
                {
                    id = b.Id, n = ShortName(b.Path),
                    x = Math.Round(b.GridPos.X, 1), y = Math.Round(b.GridPos.Y, 1),
                    rot = Math.Round(b.GetComponent<Positioned>()?.Rotation ?? 0f, 2),
                    hp = bl?.CurHP, hpMax = bl?.MaxHP, es = bl?.CurES, esMax = bl?.MaxES,
                    skill = SafeSkill(b), anim = SafeAnim(b),
                    tgt = b.IsTargetable, hid = b.IsHidden, atk = IsAttackable(b),
                    d = Math.Round(DistanceToPlayer(b), 1)
                });
            }

            var objs = new List<object>();
            var radius = Math.Max(Settings.SnapshotRadius.Value, Settings.GroundObjectMaxDistance.Value);   // either slider widens the scan (they were easy to mix up)
            var cap = _engaged ? Settings.MaxSnapshotObjects.Value : 25;
            var otherMonsters = 0;
            foreach (var kind in SnapshotTypes)
            {
                IEnumerable<Entity> list;
                try { list = GameController.EntityListWrapper.ValidEntitiesByType[kind]; } catch { continue; }
                foreach (var e in list)
                {
                    if (!e.IsValid || _bosses.ContainsKey(e.Id)) continue;
                    var d = DistanceToPlayer(e);
                    if (d > radius) continue;
                    if (kind == EntityType.Monster && !e.IsAlive) continue;
                    if (kind == EntityType.Monster) otherMonsters++;
                    if (kind == EntityType.Effect) LogEffectVisual(e, d);
                    if (objs.Count >= cap) continue;
                    objs.Add(new
                    {
                        id = e.Id, p = e.Path, k = (int)kind,
                        x = Math.Round(e.GridPos.X, 1), y = Math.Round(e.GridPos.Y, 1),
                        rot = Math.Round(e.GetComponent<Positioned>()?.Rotation ?? 0f, 2),
                        a = SafeAnim(e), d = Math.Round(d, 0),
                        tg = kind == EntityType.Monster || kind == EntityType.Effect ? (bool?)null : e.IsTargetable
                    });
                }
            }
            _rec.Write("snap", new { me, bosses, objs, monstersNear = otherMonsters, objsTruncated = objs.Count >= cap });
        }
        catch { }
    }

    private readonly HashSet<uint> _pickupSeen = new();
    /// <summary>Soak objects of encounters that list them as always valid (Dread roses): once seen they keep their line until they really despawn.</summary>
    private readonly Dictionary<uint, (Vector3N Pos, string Label, double LastSeen)> _soakMem = new();

    private (uint Color, string Label)? SoakStyleFor(string label)
    {
        if (_enc == null) return null;
        foreach (var kv in _enc.SoakStyles)
            if (label.Contains(kv.Key, StringComparison.Ordinal))
            {
                var hex = (kv.Value.Color ?? "").TrimStart('#');
                uint col = 0xFF00FF00;
                if (hex.Length == 6 && uint.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out var rgb))
                    col = 0xFF000000u | ((rgb & 0xFF) << 16) | (rgb & 0xFF00) | ((rgb >> 16) & 0xFF);
                return (col, kv.Value.Label ?? label);
            }
        return null;
    }

    private readonly HashSet<uint> _soakLogged = new();

    /// <summary>True when the entity's StateMachine has the configured soak state with one of the configured values.</summary>
    private bool SoakStateOk(Entity e)
    {
        try
        {
            var sm = e.GetComponent<StateMachine>();
            if (sm?.States == null) return false;
            foreach (var st in sm.States)
                if (st.Name == _enc.SoakStateName && _enc.SoakStateValues.Contains(st.Value)) return true;
        }
        catch { }
        return false;
    }
    private static readonly EntityType[] PickupTypes = { EntityType.MiscellaneousObjects, EntityType.Chest, EntityType.Npc, EntityType.Shrine };
    private static readonly string[] PickupExclude =
    {
        "AreaTransition", "Portal", "Door", "ForceField", "StairBlocker", "ArenaMiddle", "Doodad", "TargetMarker", "Waypoint", "Stash",
        "Rhoa", "NPC/Info", "PostGenerationBlocker", "Hideout", "Mapdevice", "MapDevice", "Checkpoint"
    };

    private readonly HashSet<string> _effectVisSeen = new();
    /// <summary>
    /// Effects all share a generic path (Effects/Effect, ServerEffect...). Their real look is the animated base object, so the first time each
    /// (effect path, visual) pair is seen we write an "effectvis" record - this is how roses, orbs and other pick-up visuals can be identified.
    /// </summary>
    private void LogEffectVisual(Entity e, double dist)
    {
        try
        {
            if (_effectVisSeen.Count > 600) return;
            var bao = e.GetComponent<Animated>()?.BaseAnimatedObjectEntity;
            var vis = bao?.Path;
            if (string.IsNullOrEmpty(vis)) return;
            if (!_effectVisSeen.Add(e.Path + "|" + vis)) return;
            _rec.Write("effectvis", new { id = e.Id, path = e.Path, vis, x = Math.Round(e.GridPos.X, 1), y = Math.Round(e.GridPos.Y, 1), d = Math.Round(dist, 0) });
        }
        catch { }
    }

    private static readonly EntityType[] SnapshotTypes =
    {
        EntityType.Monster, EntityType.MiscellaneousObjects, EntityType.IngameIcon, EntityType.Terrain, EntityType.Daemon, EntityType.Effect, EntityType.None
    };

    private static string SafeSkill(Entity e)
    {
        try { return e.GetComponent<Actor>()?.CurrentAction?.Skill?.Name; } catch { return null; }
    }

    /// <summary>Animation: Actor animation for monsters, AnimationController id (like SimonSaysWhat tiles) for animated effects.</summary>
    private static object SafeAnim(Entity e)
    {
        try
        {
            var actor = e.GetComponent<Actor>();
            if (actor != null) return actor.Animation.ToString();
            var bao = e.GetComponent<Animated>()?.BaseAnimatedObjectEntity;
            var ac = bao?.GetComponent<AnimationController>();
            return ac != null ? ac.CurrentAnimationId : null;
        }
        catch { return null; }
    }


    /// <summary>Objects to avoid (drowning orbs, storm zones ...) listed in the encounter's dangerPaths.</summary>
    private void ScanDangers()
    {
        _dangers.Clear(); _dots.Clear();
        if (!Settings.DrawDanger.Value || _enc == null || (_enc.DangerPaths.Count == 0 && _enc.DangerVisuals.Count == 0) || !Opt(_enc.Id, "danger")) return;
        if (_enc.DangerVisuals.Count > 0) ScanDangerVisuals();
        foreach (var kind in new[] { EntityType.Monster, EntityType.Effect, EntityType.MiscellaneousObjects })
        {
            IEnumerable<Entity> list;
            try { list = GameController.EntityListWrapper.ValidEntitiesByType[kind]; } catch { continue; }
            foreach (var e in list)
            {
                var p = e.Path;
                if (string.IsNullOrEmpty(p)) continue;
                if (kind == EntityType.Monster && !e.IsAlive) continue;   // handled/dead objects are harmless
                foreach (var dp in _enc.DangerPaths)
                    if (p.Contains(dp, StringComparison.Ordinal) && Opt(_enc.Id, "dpath:" + dp))
                    {
                        if (_enc.DangerDots.Contains(dp)) _dots.Add(e.Pos); else _dangers.Add(e.Pos);
                        break;
                    }
            }
        }
    }


    // ---- projectile flight paths (Positioned.TravelStart / TravelTarget) ----
    private readonly List<(Vector3N From, Vector3N To, TravelDef Def, double Age)> _travel = new();
    private readonly Dictionary<uint, double> _travelFirst = new();
    private readonly HashSet<uint> _travelLogged = new();

    private void ScanTravel(double now)
    {
        _travel.Clear(); _laneBalls.Clear(); _safeSpot = null; _safeNow = false; _bandAny = false; _cells.Clear();
        if (_enc == null || _enc.TravelPaths.Count == 0) { return; }
        var draw = Settings.DrawDanger.Value && Opt(_enc.Id, "danger");
        if (!draw && !_rec.IsOpen) return;
        foreach (var kind in new[] { EntityType.None, EntityType.Effect, EntityType.Monster, EntityType.MiscellaneousObjects })
        {
            IEnumerable<Entity> list;
            try { list = GameController.EntityListWrapper.ValidEntitiesByType[kind]; } catch { continue; }
            foreach (var e in list)
            {
                if (!e.IsValid) continue;
                var p = e.Path;
                if (string.IsNullOrEmpty(p)) continue;
                foreach (var tp in _enc.TravelPaths)
                {
                    if (!p.Contains(tp.Path, StringComparison.Ordinal)) continue;
                    Positioned pos;
                    try { pos = e.GetComponent<Positioned>(); } catch { break; }
                    if (pos == null) break;
                    var target = pos.TravelTarget; var start = pos.TravelStart;
                    if (target.LengthSquared() < 1f) break;
                    if (!_travelFirst.ContainsKey(e.Id)) _travelFirst[e.Id] = now;
                    if (_rec.IsOpen && _travelLogged.Add(e.Id) && _travelLogged.Count < 400)
                        _rec.Write("travel", new { id = e.Id, path = ShortName(p), from = new { x = Math.Round(start.X / GridToWorld, 1), y = Math.Round(start.Y / GridToWorld, 1) }, to = new { x = Math.Round(target.X / GridToWorld, 1), y = Math.Round(target.Y / GridToWorld, 1) } });
                    if (draw && Opt(_enc.Id, "dpath:" + tp.Path))
                    {
                        if (string.Equals(tp.Style, "safelane", StringComparison.OrdinalIgnoreCase))
                        {
                            var dv = new Vector2N(target.X - start.X, target.Y - start.Y);
                            var alongX = Math.Abs(dv.X) > Math.Abs(dv.Y);
                            _laneBalls.Add((e.GridPos, alongX, (alongX ? dv.X : dv.Y) < 0 ? -1f : 1f, tp));
                        }
                        else _travel.Add((e.Pos, new Vector3N(target.X, target.Y, e.Pos.Z), tp, now - _travelFirst[e.Id]));
                    }
                    break;
                }
            }
        }
        if (_travelFirst.Count > 2000) _travelFirst.Clear();
        if (_laneBalls.Count > 0) ComputeSafeLane(now);
    }

    // ---- safe cells: show where to STAND (Exarch "Fires of a Thousand Suns") ----
    // Balls fly along X (rows) and along Y (columns), so they form a grid; the places to stand are the grid CELLS where neither the row ball
    // nor the column ball will still pass (cell = intersection of a free row and a free column). Cells must stay safe for a short moment
    // before they are drawn, so the display does not flicker.
    private readonly List<(Vector2N Pos, bool AlongX, float Dir, TravelDef Def)> _laneBalls = new();
    private Vector2N? _safeSpot;
    private bool _safeNow;
    private bool _bandAny;
    private readonly List<(float X, float Y)> _cells = new();
    private double[] _cellSince = Array.Empty<double>();
    private float _cellHalf;
    private const double CellStableSec = 0.5;
    private Vector2N? _lockSpot;

    private void ComputeSafeLane(double now)
    {
        _cells.Clear();
        var def = _laneBalls[0].Def;
        if (def.Step <= 1f || def.ArenaMax <= def.ArenaMin) return;
        var n = (int)Math.Round((def.ArenaMax - def.ArenaMin) / def.Step) + 1;      // lanes
        var m = 2 * (n - 1) + 1;                                                    // candidate positions: lane centres and the gaps between them
        if (_cellSince.Length != m * m) _cellSince = new double[m * m];
        var margin = def.BallRadius;
        var rows = new List<(float Lane, float Pos, float Dir)>(); var cols = new List<(float Lane, float Pos, float Dir)>();
        foreach (var b in _laneBalls)
        {
            var lane = def.ArenaMin + def.Step * Math.Clamp((int)Math.Round(((b.AlongX ? b.Pos.Y : b.Pos.X) - def.ArenaMin) / def.Step), 0, n - 1);
            (b.AlongX ? rows : cols).Add((lane, b.AlongX ? b.Pos.X : b.Pos.Y, b.Dir));
        }
        _bandAny = true;
        _cellHalf = def.Step * 0.17f;
        var pp = _playerGrid;
        float? bestD = null;
        for (int i = 0; i < m; i++)          // x
        {
            var cx = def.ArenaMin + def.Step * 0.5f * i;
            for (int j = 0; j < m; j++)      // y
            {
                var cy = def.ArenaMin + def.Step * 0.5f * j;
                if ((i & 1) == 0 || (j & 1) == 0) continue;      // only the gaps between lanes: a lane centre can hold a ball that is not loaded yet
                var safe = true;
                foreach (var r in rows) if (Math.Abs(r.Lane - cy) < margin && (cx - r.Pos) * r.Dir >= -margin) { safe = false; break; }   // row ball still has to pass this spot
                if (safe) foreach (var c in cols) if (Math.Abs(c.Lane - cx) < margin && (cy - c.Pos) * c.Dir >= -margin) { safe = false; break; }
                var idx = i * m + j;
                if (!safe) { _cellSince[idx] = 0; continue; }
                if (_cellSince[idx] == 0) _cellSince[idx] = now;
                if (now - _cellSince[idx] < CellStableSec) continue;
                _cells.Add((cx, cy));
                var d = Vector2N.Distance(new Vector2N(cx, cy), pp);
                if (bestD == null || d < bestD) { bestD = d; _safeSpot = new Vector2N(cx, cy); }
            }
        }
        // keep the chosen target while it stays safe (no jumping between neighbours); a new one is taken only when it is lost
        if (_lockSpot.HasValue && _cells.Any(c => Math.Abs(c.X - _lockSpot.Value.X) < 0.1f && Math.Abs(c.Y - _lockSpot.Value.Y) < 0.1f)
            && Vector2N.Distance(_lockSpot.Value, pp) <= 60f) _safeSpot = _lockSpot;
        else _lockSpot = _safeSpot;
        _safeNow = _cells.Any(c => Math.Abs(c.X - pp.X) <= _cellHalf * 1.6f && Math.Abs(c.Y - pp.Y) <= _cellHalf * 1.6f);
        if (_safeNow) _safeSpot = null;
    }

    private void FillWorldCircle(ImDrawListPtr dl, Camera camera, Vector3N centre, float radiusWorld, uint col)
    {
        var c = camera.WorldToScreen(centre);
        if (c == Vector2N.Zero) return;
        var prev = Vector2N.Zero;
        for (int i = 0; i <= 28; i++)
        {
            var a = 2f * MathF.PI * i / 28f;
            var scr = camera.WorldToScreen(centre + new Vector3N(MathF.Cos(a) * radiusWorld, MathF.Sin(a) * radiusWorld, 0));
            if (i > 0 && prev != Vector2N.Zero && scr != Vector2N.Zero) dl.AddTriangleFilled(c, prev, scr, col);
            prev = scr;
        }
    }

    /// <summary>One clear target only: a big green disc at the nearest safe spot, a thick line to it and a banner. Nothing else is painted.</summary>
    private void DrawSafeLane(ImDrawListPtr dl, Camera camera)
    {
        if (_laneBalls.Count == 0 || !_bandAny) return;
        const uint green = 0xFF50FF50;
        var io = ImGui.GetIO();
        var cxs = io.DisplaySize.X * 0.5f;
        void Banner(string txt, uint col)
        {
            var sz = ImGui.CalcTextSize(txt);
            var pos = new Vector2N(cxs - sz.X * 0.5f, io.DisplaySize.Y * 0.22f);
            dl.AddRectFilled(pos - new Vector2N(14, 8), pos + new Vector2N(sz.X + 14, sz.Y + 8), 0xB0000000, 6f);
            dl.AddText(pos, col, txt);
            dl.AddText(pos + new Vector2N(1, 0), col, txt);       // fake bold
        }
        if (Settings.DrawInWorld.Value)
        {
            var z = _playerPos.Z;
            // wider manoeuvre zone: soft green discs on every safe spot around the player (they overlap into one area)
            foreach (var c in _cells.Where(c => Vector2N.Distance(new Vector2N(c.X, c.Y), _playerGrid) <= 50f)
                                    .OrderBy(c => Vector2N.Distance(new Vector2N(c.X, c.Y), _playerGrid)).Take(40))
                FillWorldCircle(dl, camera, new Vector3N(c.X * GridToWorld, c.Y * GridToWorld, z), 7.5f * GridToWorld, 0x2850FF50);
            if (_safeSpot.HasValue)
            {
                var spot = new Vector3N(_safeSpot.Value.X * GridToWorld, _safeSpot.Value.Y * GridToWorld, z);
                var a = camera.WorldToScreen(_playerPos); var b = camera.WorldToScreen(spot);
                FillWorldCircle(dl, camera, spot, 6.5f * GridToWorld, 0x9050FF50);
                WorldCircle(dl, camera, spot, 6.5f * GridToWorld, 0xFFFFFFFF, 4f);
                WorldCircle(dl, camera, spot, 3.0f * GridToWorld, green, 3f);
                if (a != Vector2N.Zero && b != Vector2N.Zero)
                {
                    dl.AddLine(a, b, 0xFFFFFFFF, 6f); dl.AddLine(a, b, green, 3.5f);
                    dl.AddText(b + new Vector2N(14, -10), 0xFFFFFFFF, $"STAND HERE ({Vector2N.Distance(_safeSpot.Value, _playerGrid):F0})");
                }
                Banner("MOVE TO GREEN", green);
            }
            else if (_safeNow)
                Banner("SAFE", green);
            else
                Banner("NO SAFE SPOT", 0xFF4040FF);
        }
        if (Settings.DrawOnMap.Value && _largeMap != null && _playerRender != null && _safeSpot.HasValue)
            dl.AddCircle(WorldToMap(new Vector3N(_safeSpot.Value.X * GridToWorld, _safeSpot.Value.Y * GridToWorld, _playerPos.Z)), 6f, green, 12, 3f);
    }

    private void WorldCircle(ImDrawListPtr dl, Camera camera, Vector3N centre, float radiusWorld, uint col, float thick)
    {
        var prev = Vector2N.Zero;
        for (int i = 0; i <= 24; i++)
        {
            var a = 2f * MathF.PI * i / 24f;
            var scr = camera.WorldToScreen(centre + new Vector3N(MathF.Cos(a) * radiusWorld, MathF.Sin(a) * radiusWorld, 0));
            if (i > 0 && prev != Vector2N.Zero && scr != Vector2N.Zero) dl.AddLine(prev, scr, col, thick);
            prev = scr;
        }
    }

    private void DrawTravel(ImDrawListPtr dl, Camera camera)
    {
        if (_travel.Count == 0) return;
        var col = Settings.DangerColor.Value.ToImgui();
        foreach (var (from, to, def, age) in _travel)
        {
            var landing = !string.Equals(def.Style, "lane", StringComparison.OrdinalIgnoreCase);
            if (Settings.DrawInWorld.Value)
            {
                var a = camera.WorldToScreen(from);
                var b = camera.WorldToScreen(to);
                if (a != Vector2N.Zero && b != Vector2N.Zero)
                {
                    dl.AddLine(a, b, (col & 0x00FFFFFF) | (landing ? 0x80000000u : 0xC0000000u), landing ? 1.5f : 3.5f);
                    if (!landing) dl.AddCircleFilled(a, 5f, col);
                }
                if (landing && b != Vector2N.Zero)
                {
                    var rw = (def.Radius ?? Settings.DangerRadius.Value) * GridToWorld;
                    WorldCircle(dl, camera, to, rw, col, 2.5f);
                    if (def.Delay > 0.2f)
                        WorldCircle(dl, camera, to, rw * (float)Math.Clamp(age / def.Delay, 0.05, 1.0), 0xFFFFFFFF, 2f);   // ring fills until the impact
                    if (!string.IsNullOrEmpty(def.Label)) dl.AddText(b + new Vector2N(8, -8), 0xFFFFFFFF, def.Label);
                }
                else if (!landing && b != Vector2N.Zero && !string.IsNullOrEmpty(def.Label))
                    dl.AddText(b + new Vector2N(6, -8), 0xFFFFFFFF, def.Label);
            }
            if (Settings.DrawOnMap.Value && _largeMap != null && _playerRender != null)
            {
                var ma = WorldToMap(from); var mb = WorldToMap(to);
                dl.AddLine(ma, mb, col, 1.5f);
                dl.AddCircle(mb, 4f, col, 12, 2f);
            }
        }
    }

    private readonly Dictionary<uint, string> _visCache = new();

    /// <summary>Visual name (.ao) of an effect entity, cached per entity id.</summary>
    private string VisualOf(Entity e)
    {
        if (_visCache.TryGetValue(e.Id, out var v)) return v;
        try { v = e.GetComponent<Animated>()?.BaseAnimatedObjectEntity?.Path ?? ""; } catch { v = ""; }
        if (_visCache.Count > 5000) _visCache.Clear();
        _visCache[e.Id] = v;
        return v;
    }

    private void ScanDangerVisuals()
    {
        IEnumerable<Entity> list;
        try { list = GameController.EntityListWrapper.ValidEntitiesByType[EntityType.Effect]; } catch { return; }
        foreach (var e in list)
        {
            if (!e.IsValid) continue;
            var vis = VisualOf(e);
            if (vis.Length == 0) continue;
            foreach (var dv in _enc.DangerVisuals)
                if (vis.Contains(dv, StringComparison.OrdinalIgnoreCase) && Opt(_enc.Id, "dpath:" + dv)) { _dangers.Add(e.Pos); break; }
        }
    }

    private double _lastHitLog, _prevHp = -1;

    /// <summary>
    /// "What just hurt me": when the player loses >= 3% of life+ES within a tick, the effect visuals / hostile things around the player are written as a "hit" record.
    /// This is how floor hazards (Cortex black patches ...) get identified from a recording.
    /// </summary>
    private void RecordHit(Entity player, double now)
    {
        if (!_rec.IsOpen) return;
        try
        {
            var life = player.GetComponent<Life>();
            if (life == null) return;
            double cur = life.CurHP + life.CurES, max = Math.Max(1, life.MaxHP + life.MaxES);
            if (_prevHp >= 0 && (_prevHp - cur) / max >= 0.03 && now - _lastHitLog > 0.4)
            {
                _lastHitLog = now;
                var near = new List<object>();
                foreach (var kind in new[] { EntityType.Effect, EntityType.Monster })
                {
                    IEnumerable<Entity> list;
                    try { list = GameController.EntityListWrapper.ValidEntitiesByType[kind]; } catch { continue; }
                    foreach (var e in list)
                    {
                        if (!e.IsValid || near.Count >= 24) break;
                        var d = DistanceToPlayer(e);
                        if (d > 9) continue;
                        if (kind == EntityType.Monster && !(e.IsAlive && e.IsHostile)) continue;
                        near.Add(new { id = e.Id, p = ShortName(e.Path), vis = kind == EntityType.Effect ? VisualOf(e) : null, d = Math.Round(d, 1) });
                    }
                }
                _rec.Write("hit", new { dropPct = Math.Round((_prevHp - cur) / max * 100, 1), hpPct = Math.Round(cur / max * 100, 1), near });
            }
            _prevHp = cur;
        }
        catch { }
    }

    private void DrawDangers(ImDrawListPtr dl, Camera camera)
    {
        // already-active hazards (crawling skeletons ...): small dots, no circles
        if (_dots.Count > 0)
        {
            var dcol = Settings.DangerColor.Value.ToImgui();
            foreach (var pos in _dots)
            {
                if (Settings.DrawInWorld.Value)
                {
                    var scr = camera.WorldToScreen(pos);
                    if (scr != Vector2N.Zero) { dl.AddCircleFilled(scr, 5f, dcol); dl.AddCircle(scr, 7f, 0xFF000000, 12, 1.5f); }
                }
                if (Settings.DrawOnMap.Value && _largeMap != null && _playerRender != null) dl.AddCircleFilled(WorldToMap(pos), 3f, dcol);
            }
        }
        if (_dangers.Count == 0) return;
        var col = Settings.DangerColor.Value.ToImgui();
        var radiusWorld = Settings.DangerRadius.Value * GridToWorld;
        var near = false;
        foreach (var pos in _dangers)
        {
            if (Vector3N.Distance(pos, _playerPos) < radiusWorld + 3 * GridToWorld) near = true;
            if (Settings.DrawInWorld.Value)
            {
                FillArc(dl, camera, pos, 0, radiusWorld, 0, MathF.Tau);
                var prev = Vector2N.Zero;
                for (int i = 0; i <= 24; i++)
                {
                    var a = 2f * MathF.PI * i / 24f;
                    var scr = camera.WorldToScreen(pos + new Vector3N(MathF.Cos(a) * radiusWorld, MathF.Sin(a) * radiusWorld, 0));
                    if (i > 0 && prev != Vector2N.Zero && scr != Vector2N.Zero) dl.AddLine(prev, scr, col, 2.5f);
                    prev = scr;
                }
            }
            if (Settings.DrawOnMap.Value && _largeMap != null && _playerRender != null)
                dl.AddCircle(WorldToMap(pos), 4f, col, 12, 2f);
        }
        if (near)
        {
            var rect = GameController.Window.GetWindowRectangle();
            const string warn = "DANGER - MOVE AWAY";
            var size = ImGui.CalcTextSize(warn);
            var tp = new Vector2N(rect.Width / 2f - size.X / 2f, rect.Height * 0.30f);
            dl.AddRectFilled(tp - new Vector2N(10, 5), tp + size + new Vector2N(10, 5), 0xCC000000, 6f);
            dl.AddText(tp, 0xFFFF40FF, warn);
        }
    }


    // ---------- per-encounter display options (edited in the plugin window) ----------
    private Dictionary<string, Dictionary<string, bool>> _opts = new();
    private string _optsRaw = "";

    private void LoadOpts()
    {
        var raw = Settings.EncounterOptions?.Value ?? "{}";
        if (raw == _optsRaw) return;
        _optsRaw = raw;
        try { _opts = Newtonsoft.Json.JsonConvert.DeserializeObject<Dictionary<string, Dictionary<string, bool>>>(raw) ?? new(); }
        catch { _opts = new(); }
    }

    /// <summary>Is a display element ON for this encounter? User choice wins, otherwise the database default (defaultOff).</summary>
    private bool Opt(string encId, string token)
    {
        LoadOpts();
        if (_opts.TryGetValue(encId, out var d) && d.TryGetValue(token, out var v)) return v;
        var enc = _enc != null && _enc.Id == encId ? _enc : _db.Encounters.FirstOrDefault(e => e.Id == encId);
        return enc == null || !enc.DefaultOff.Contains(token);
    }

    private void SetOpt(string encId, string token, bool on)
    {
        LoadOpts();
        if (!_opts.TryGetValue(encId, out var d)) _opts[encId] = d = new();
        d[token] = on;
        Settings.EncounterOptions.Value = Newtonsoft.Json.JsonConvert.SerializeObject(_opts);
        _optsRaw = Settings.EncounterOptions.Value;
    }


    // ---------- stages / end of the encounter ----------
    private bool StageMet(StageStart st)
    {
        if (st == null) return true;
        if (!string.IsNullOrEmpty(st.Spawn) && !_seenSpawn.Any(p => p.Contains(st.Spawn, StringComparison.Ordinal))) return false;
        if (!string.IsNullOrEmpty(st.Entity) && !string.IsNullOrEmpty(st.Event) &&
            _evCount.GetValueOrDefault(st.Entity + ":" + st.Event) < Math.Max(1, st.Count)) return false;
        if (st.HpBelow.HasValue && _fightHp > st.HpBelow.Value) return false;
        return true;
    }

    private void UpdateStage(double now)
    {
        if (_enc.Stages.Count == 0) return;
        var hps = _bosses.Values.Where(b => b.IsValid && b.IsAlive && _wasAttackable.Contains(b.Id))
                                .Select(b => (b.GetComponent<Life>()?.HPPercentage ?? 1f) * 100f).ToList();
        _fightHp = hps.Count > 0 ? hps.Min() : 100f;
        while (_stageIdx + 1 < _enc.Stages.Count && StageMet(_enc.Stages[_stageIdx + 1].Start))
        {
            _stageIdx++;
            _stageChangedAt = now;
            // timers of the previous stage are no longer valid: hidden until the skill is cast again
            foreach (var st in _stats.Values) st.Armed = false;
            _active.Clear();
            _currentCallout = "";
            _rec.Write("stage", new { idx = _stageIdx, name = _enc.Stages[_stageIdx].Name });
        }
    }

    /// <summary>Encounter over: every boss that was ever attackable is dead (and the last stage was reached). Everything is cleared.</summary>
    private void UpdateEnded(double now)
    {
        if (_ended) return;
        var relevant = _bosses.Values.Where(b => _wasAttackable.Contains(b.Id)).ToList();
        var anyAlive = relevant.Any(b => b.IsValid && b.IsAlive);
        var finalReached = _enc.Stages.Count == 0 || _stageIdx >= _enc.Stages.Count - 1;
        if (relevant.Count > 0 && !anyAlive && finalReached)
        {
            if (_deadSince == 0) _deadSince = now;
            else if (now - _deadSince > 2.0)
            {
                _ended = true; _endedAt = now;
                _active.Clear(); _immuneSince.Clear(); _currentCallout = "";
                foreach (var st in _stats.Values) st.Armed = false;
                _rec.Write("ended", new { stage = _stageIdx });
            }
        }
        else _deadSince = 0;
    }

    private void DrawEndedHud(ImDrawListPtr dl, ExileCore2.Shared.RectangleF rect)
    {
        var el = Now - _endedAt;
        if (el > 8) return;     // after a few seconds nothing is shown any more
        var cx = rect.Width * Settings.HudX.Value;
        var y = rect.Height * Settings.HudY.Value;
        var text = $"{_enc.Name.Split('(')[0].Trim()}: ENCOUNTER ENDED";
        var size = ImGui.CalcTextSize(text);
        var pos = new Vector2N(cx - size.X / 2f, y);
        dl.AddRectFilled(pos - new Vector2N(10, 4), pos + size + new Vector2N(10, 4), 0xCC206020, 5f);
        dl.AddText(pos, 0xFFFFFFFF, text);
    }

    // ---------- immunity countdown ----------
    private void UpdateImmune(Entity boss, bool attackable, float hp, double now)
    {
        if (attackable)
        {
            _wasAttackable.Add(boss.Id);
            if (_immuneSince.Remove(boss.Id, out var s) && now - s.T0 > 1.0) _immuneHistory.Add((ShortName(boss.Path), s.Hp, now - s.T0));
            return;
        }
        if (!boss.IsAlive || hp <= 0.005f) { _immuneSince.Remove(boss.Id); return; }
        if (_wasAttackable.Contains(boss.Id) && !_immuneSince.ContainsKey(boss.Id)) _immuneSince[boss.Id] = (now, hp);
    }

    /// <summary>Expected length of the current immunity: measured window from the database, else what we saw earlier in this fight at a similar hp.</summary>
    /// <summary>Boss name for stage rules: no level suffix and no "UBER" tail, so one rule set serves the normal and the uber entity (BenevolenceBoss / BenevolenceBossUBER).</summary>
    private static string EvName(Entity boss)
    {
        var n = ShortName(boss.Path).Split('@')[0];
        return n.EndsWith("UBER", StringComparison.Ordinal) ? n[..^4] : n;
    }

    private double? ImmuneEstimate(string bossName, float hp)
    {
        var hpPct = hp * 100f;
        var w = _enc.ImmuneWindows.Where(x => Math.Abs(x.Hp - hpPct) < 15f).OrderBy(x => Math.Abs(x.Hp - hpPct)).FirstOrDefault();
        if (w != null) return _uber && w.UberSec.HasValue ? w.UberSec.Value : w.Sec;
        var h = _immuneHistory.Where(x => x.Boss == bossName && Math.Abs(x.Hp - hp) < 0.15f).OrderBy(x => Math.Abs(x.Hp - hp)).Cast<(string Boss, float Hp, double Dur)?>().FirstOrDefault();
        return h?.Dur;
    }

    // ---------- bars ----------
    private void DrawBarList(ImDrawListPtr dl, ExileCore2.Shared.RectangleF rect, List<Bar> bars)
    {
        var cx = rect.Width * Settings.BarsX.Value;
        var y = rect.Height * Settings.BarsY.Value;
        var bw = Settings.BarWidth.Value; var bh = Settings.BarHeight.Value;
        var ty = (bh - ImGui.GetFontSize()) / 2f;
        // the bars grow to fit the longest "label + time" so text never overlaps or runs out of the bar (the width slider is the minimum)
        foreach (var b in bars)
        {
            var need = ImGui.CalcTextSize(b.Label ?? "").X + ImGui.CalcTextSize(b.Right ?? "").X + 36f;
            if (need > bw) bw = need;
        }
        bw = Math.Min(bw, rect.Width * 0.7f);
        foreach (var b in bars)
        {
            var left = cx - bw / 2f;
            var frac = (float)Math.Clamp(b.Remain / Math.Max(b.Total, 0.001), 0.0, 1.0);
            if (b.Hp) frac = 1f - frac;      // hp bars fill up while approaching the threshold
            if (b.Up) frac = 1f;
            var color = b.Fill;
            if (!b.Hp && !b.Up && b.Remain < 5) color = b.Remain < 2 ? 0xFF2020E0 : 0xFF20C0F0;   // yellow < 5s, red < 2s
            dl.AddRectFilled(new Vector2N(left, y), new Vector2N(left + bw, y + bh), 0xB0000000, 3f);
            dl.AddRectFilled(new Vector2N(left, y), new Vector2N(left + bw * frac, y + bh), (color & 0x00FFFFFF) | 0xC0000000, 3f);
            dl.AddRect(new Vector2N(left, y), new Vector2N(left + bw, y + bh), 0xFF000000, 3f);
            dl.AddText(new Vector2N(left + 8, y + ty), 0xFFFFFFFF, b.Label);
            var rs = ImGui.CalcTextSize(b.Right ?? "");
            dl.AddText(new Vector2N(left + bw - rs.X - 8, y + ty), 0xFFFFFFFF, b.Right ?? "");
            y += bh + 4;
        }
    }

    /// <summary>Sample bars shown while the plugin window is open and no fight is active (position/size preview).</summary>
    private void DrawPreviewBars(ImDrawListPtr dl, ExileCore2.Shared.RectangleF rect)
    {
        var tEnc = TestEnc();
        if (tEnc != null) { DrawEncounterTest(dl, rect, tEnc, Settings.TestUber.Value, Now, "PREVIEW of " + tEnc.Name.Split('(')[0].Trim()); return; }
        var t = Now;
        string F(double r) => r.ToString("F1");
        var r1 = 12 - t % 12; var r2 = 30 - t % 30; var r3 = 4 - t % 4; var r4 = 60 - t % 60;
        var bars = new List<Bar>
        {
            new Bar { Label = "Sample: BOSS IMMUNE", Remain = r2, Total = 30, Right = F(r2), Fill = 0xFFC060C0, Immune = true },
            new Bar { Label = "Sample: cast timer (urgent)", Remain = r3, Total = 4, Right = F(r3), Fill = 0xFF2040FF },
            new Bar { Label = "Sample: ability cooldown", Remain = r1, Total = 12, Right = F(r1), Fill = 0xFFB07030 },
            new Bar { Label = "Sample: spawn cycle", Remain = r4, Total = 60, Right = F(r4), Fill = 0xFFB07030 },
            new Bar { Hp = true, Label = "@50%  SAMPLE HP TRIGGER", Remain = 12, Total = 40, Right = "~8s", Fill = 0xFF30A0FF }
        };
        DrawBarList(dl, rect, bars);
        var txt = "PREVIEW - move with BarsX / BarsY, size with BarWidth / BarHeight";
        var size = ImGui.CalcTextSize(txt);
        dl.AddText(new Vector2N(rect.Width * Settings.BarsX.Value - size.X / 2f, rect.Height * Settings.BarsY.Value - size.Y - 6), 0xFF40D0FF, txt);
    }

    public void MarkPreview() => _previewUntil = Now + 0.5;

    /// <summary>True when the skill's cast interval was measured as regular (see timing.py / "timing" in bosses.json).</summary>
    private bool TimingReliable(SkillDef d)
    {
        var t = _uber && !string.IsNullOrEmpty(d.UberTiming) ? d.UberTiming : d.Timing;
        return t == "fixed";
    }

    private EncounterDef TestEnc()
    {
        var id = Settings.TestEncounterId?.Value;
        return string.IsNullOrEmpty(id) ? null : _db.Encounters.FirstOrDefault(e => e.Id == id);
    }

    /// <summary>
    /// Plays the REAL data of one encounter as a looping fake fight (start countdown, immunity window bars, skill cast/cooldown bars,
    /// hp-trigger bars, stage line, centre alerts) honouring that boss's display toggles, so you can see exactly what you will get.
    /// </summary>
    private void DrawEncounterTest(ImDrawListPtr dl, ExileCore2.Shared.RectangleF rect, EncounterDef enc, bool uber, double t, string tag)
    {
        bool O(string tok) => Opt(enc.Id, tok);
        string F(double r) => r.ToString("F1");
        var shortName = enc.Name.Split('(')[0].Trim();
        var cx = rect.Width * Settings.HudX.Value;
        var y = rect.Height * Settings.HudY.Value;
        void Line(string text, uint color)
        {
            var size = ImGui.CalcTextSize(text);
            var pos = new Vector2N(cx - size.X / 2f, y);
            dl.AddRectFilled(pos - new Vector2N(8, 3), pos + size + new Vector2N(8, 3), 0xAA000000, 4f);
            dl.AddText(pos, color, text);
            y += size.Y + 8;
        }

        Line($"{shortName}{(uber ? "  [UBER]" : "")}   * {tag}", 0xFF40D0FF);
        if (O("stage") && enc.Stages.Count > 0)
        {
            var idx = (int)(t / 6.0) % enc.Stages.Count;
            Line($"STAGE {idx + 1}/{enc.Stages.Count}: {enc.Stages[idx].Name}", 0xFFFFFFFF);
            if (idx + 1 < enc.Stages.Count) Line($"NEXT: {enc.Stages[idx + 1].Name}", 0xFFA0A0A0);
        }

        var bars = new List<Bar>();
        float? Cd(SkillDef s) => uber && s.UberCooldownSec.HasValue ? (s.UberCooldownSec > 0 ? s.UberCooldownSec : null) : s.CooldownSec;
        var intro = uber && enc.IntroUberSec.HasValue ? enc.IntroUberSec : enc.IntroSec;
        if (O("intro") && intro is > 3f)
        {
            var r = intro.Value - t % (intro.Value + 3.0);
            bars.Add(new Bar { Label = $"{shortName}: FIGHT STARTS", Remain = Math.Max(r, 0), Total = intro.Value, Fill = 0xFF40C040, Right = r > 0 ? F(r) : "NOW" });
        }
        if (O("immune"))
            foreach (var w in enc.ImmuneWindows)
            {
                var sec = uber && w.UberSec.HasValue ? w.UberSec.Value : w.Sec;
                if (sec <= 1) continue;
                var r = sec - t % (sec + 3.0);
                bars.Add(new Bar { Label = $"{shortName}  IMMUNE (@{w.Hp:F0}%)", Remain = Math.Max(r, 0), Total = sec, Fill = 0xFFC060C0, Immune = true, Right = r > 0 ? F(r) : "SOON" });
            }
        if (O("bars"))
            foreach (var sk in enc.Skills)
            {
                if (!O("skill:" + sk.Key)) continue;
                var name = sk.Name ?? sk.Key;
                if (sk.CastSec is > 0.3f)
                {
                    var r = sk.CastSec.Value - t % (sk.CastSec.Value + 5.0);
                    if (r > 0) bars.Add(new Bar { Label = $"Cast: {name}", Remain = r, Total = sk.CastSec.Value, Fill = 0xFF2040FF, Right = F(r) });
                }
                var cd = Cd(sk);
                var rel = (uber && !string.IsNullOrEmpty(sk.UberTiming) ? sk.UberTiming : sk.Timing) == "fixed";
                if (Settings.HideUncertainTimers.Value && !rel) cd = null;
                if (cd is > 2f)
                {
                    var r = cd.Value - t % cd.Value;
                    bars.Add(new Bar { Label = "Next: " + name + (rel ? "" : "  ?"), Remain = r, Total = cd.Value, Fill = 0xFFB07030, Right = F(r) });
                }
            }
        bars = bars.OrderBy(b => b.Remain).Take(Settings.MaxBars.Value).ToList();
        if (O("hp"))
            foreach (var tr in enc.HpTriggers.Take(2))
            {
                var trig = uber && tr.UberHp.HasValue ? tr.UberHp.Value : tr.Hp;
                var r = 25.0 - t % 25.0;
                bars.Add(new Bar { Hp = true, Label = $"@{trig:F0}%  {tr.Callout ?? tr.What}", Remain = r, Total = 40, Right = $"~{r / 2:F0}s", Fill = 0xFF30A0FF });
            }
        DrawBarList(dl, rect, bars);
        if (bars.Count == 0)
        {
            const string none = "(nothing to show for this boss with the current options / no measured timers yet)";
            var ns = ImGui.CalcTextSize(none);
            dl.AddText(new Vector2N(rect.Width * Settings.BarsX.Value - ns.X / 2f, rect.Height * Settings.BarsY.Value), 0xFFAAAAAA, none);
        }

        if (O("callouts"))
        {
            var callouts = enc.Skills.Where(s => !string.IsNullOrEmpty(s.Callout) && O("skill:" + s.Key)).Select(s => s.Callout)
                              .Concat(enc.HpTriggers.Where(h => !string.IsNullOrEmpty(h.Callout)).Select(h => h.Callout)).Distinct().ToList();
            if (callouts.Count > 0 && t % 4.0 < 3.0)
            {
                var alert = callouts[(int)(t / 4.0) % callouts.Count];
                var blink = ((int)(t * 4)) % 2 == 0;
                var size = ImGui.CalcTextSize(alert);
                var pos = new Vector2N(rect.Width * Settings.CalloutX.Value - size.X / 2f, rect.Height * Settings.CalloutY.Value);
                var scale = Settings.CalloutScale.Value;
                var pad = new Vector2N(14f * scale, 6f * scale);
                dl.AddRectFilled(pos - pad, pos + size + pad, blink ? 0xCC1010A0 : 0xCC000000, 8f);
                dl.AddRect(pos - pad, pos + size + pad, 0xFF00E0FF, 8f, 2f, ImDrawFlags.None);
                foreach (var off in new[] { new Vector2N(1, 0), new Vector2N(-1, 0), new Vector2N(0, 1), new Vector2N(0, -1), Vector2N.Zero })
                    dl.AddText(pos + off, 0xFF00E0FF, alert);
            }
        }
    }


    public void ToggleTestMode()
    {
        _testMode = !_testMode;
        _testStart = Now;
        LogMessage($"[EndgameBossMods2] Test indicators {(_testMode ? "ON" : "OFF")}");
    }

    /// <summary>
    /// TEST MODE (like /dbm test): a looping fake fight so bars, title, ATTACK line and the centre alert can be placed and sized
    /// anywhere (also outside boss zones). While it runs the real HUD is hidden; switch it off with the same key / button.
    /// </summary>
    private void DrawTestHud(ImDrawListPtr dl, ExileCore2.Shared.RectangleF rect)
    {
        var tEnc = TestEnc();
        if (tEnc != null) { DrawEncounterTest(dl, rect, tEnc, Settings.TestUber.Value, Now - _testStart, $"TEST MODE ({Settings.TestKey.Value} = stop)"); return; }
        var t = Now - _testStart;
        var cx = rect.Width * Settings.HudX.Value;
        var y = rect.Height * Settings.HudY.Value;
        void Line(string text, uint color)
        {
            var size = ImGui.CalcTextSize(text);
            var pos = new Vector2N(cx - size.X / 2f, y);
            dl.AddRectFilled(pos - new Vector2N(8, 3), pos + size + new Vector2N(8, 3), 0xAA000000, 4f);
            dl.AddText(pos, color, text);
            y += size.Y + 8;
        }

        Line($"TEST ENCOUNTER  [UBER]   * TEST MODE ({Settings.TestKey.Value} = stop)", 0xFF40D0FF);
        Line("STAGE 2/5: Nucleus phase", 0xFF40D0FF);
        Line("NEXT: Maven phase 2   (after the Nucleus window)", 0xFFB0B0B0);
        Line("ATTACK: TestBossA + TestBossB   NEXT: TestBossC", 0xFF50FF50);

        // centre alert: blinks for 3s out of every 7s
        var cyc = t % 7.0;
        if (cyc < 3.0)
        {
            const string alert = "MEMORY GAME IN 2.5s";
            var blink = ((int)(t * 4)) % 2 == 0;
            var size = ImGui.CalcTextSize(alert);
            var pos = new Vector2N(rect.Width * Settings.CalloutX.Value - size.X / 2f, rect.Height * Settings.CalloutY.Value);
            var scale = Settings.CalloutScale.Value;
            var pad = new Vector2N(14f * scale, 6f * scale);
            dl.AddRectFilled(pos - pad, pos + size + pad, blink ? 0xCC1010A0 : 0xCC000000, 8f);
            dl.AddRect(pos - pad, pos + size + pad, 0xFF00E0FF, 8f, 2f, ImDrawFlags.None);
            foreach (var off in new[] { new Vector2N(1, 0), new Vector2N(-1, 0), new Vector2N(0, 1), new Vector2N(0, -1), Vector2N.Zero })
                dl.AddText(pos + off, 0xFF00E0FF, alert);
        }
        else
        {
            const string hint = "(centre alert appears here for 3s every 7s)";
            var size = ImGui.CalcTextSize(hint);
            dl.AddText(new Vector2N(rect.Width * Settings.CalloutX.Value - size.X / 2f, rect.Height * Settings.CalloutY.Value), 0xAAAAAAAA, hint);
        }

        string F(double r) => r.ToString("F1");
        var r1 = 8 - t % 8; var r2 = 30 - t % 30; var r3 = 3 - t % 3; var r4 = 45 - t % 45; var r5 = 20 - t % 20;
        var bars = new List<Bar>
        {
            new Bar { Label = "Test encounter: FIGHT STARTS", Remain = 15 - t % 15, Total = 15, Right = F(15 - t % 15), Fill = 0xFF40C040 },
            new Bar { Label = "TestBossA  IMMUNE", Remain = r2, Total = 30, Right = F(r2), Fill = 0xFFC060C0, Immune = true },
            new Bar { Label = "Cast: Big Slam", Remain = r3, Total = 3, Right = F(r3), Fill = 0xFF2040FF },
            new Bar { Label = "Cooldown: Beam Barrage", Remain = r1, Total = 8, Right = F(r1), Fill = 0xFFB07030 },
            new Bar { Label = "Cooldown: Summon Adds", Remain = r5, Total = 20, Right = F(r5), Fill = 0xFFB07030 },
            new Bar { Label = "Phase change: Darkness", Remain = r4, Total = 45, Right = F(r4), Fill = 0xFFE08020 },
            new Bar { Hp = true, Label = "@50%  DARKNESS PHASE", Remain = 12, Total = 40, Right = "~8s", Fill = 0xFF30A0FF }
        };
        y = rect.Height * Settings.BarsY.Value;   // bars are positioned independently of the title
        DrawBarList(dl, rect, bars);
    }


    private static string ShortName(string path)
    {
        if (string.IsNullOrEmpty(path)) return "";
        var i = path.LastIndexOf('/');
        return i >= 0 ? path[(i + 1)..] : path;
    }

    private void UpdateMapState()
    {
        var ui = GameController.IngameState.IngameUi;
        var small = ui.Map.SmallMiniMap;
        if (small.IsValid && small.IsVisibleLocal)
        {
            _mapCenter = small.GetClientRectCache.Center;
            _largeMap = false; _mapScale = small.MapScale;
        }
        else if (ui.Map.LargeMap.IsVisibleLocal)
        {
            _mapCenter = ui.Map.LargeMap.MapCenter;
            _largeMap = true; _mapScale = ui.Map.LargeMap.MapScale;
        }
        else _largeMap = null;
    }

    public override void Render()
    {
        SyncPause();
        var preview = Settings.PreviewBars.Value && Now < _previewUntil;
        if (!Settings.Enable.Value || !GameController.InGame || (_enc == null && !preview && !_testMode && _circles.Count == 0)) return;

        var camera = GameController.IngameState.Camera;
        var rect = GameController.Window.GetWindowRectangle() with { Location = System.Numerics.Vector2.Zero };

        ImGui.SetNextWindowSize(new Vector2N(rect.Width, rect.Height));
        ImGui.SetNextWindowPos(new Vector2N(rect.Left, rect.Top));
        ImGui.Begin("endgamebossmods_overlay",
            ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoInputs | ImGuiWindowFlags.NoMove |
            ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoSavedSettings |
            ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoBringToFrontOnFocus | ImGuiWindowFlags.NoBackground);
        var dl = ImGui.GetWindowDrawList();
        DrawGroundCircles(dl, camera);

        if (_testMode)
        {
            DrawTestHud(dl, rect);
            ImGui.End();
            return;
        }

        if (_enc == null)
        {
            if (preview) DrawPreviewBars(dl, rect);
            ImGui.End();
            return;
        }

        if (_ended)
        {
            DrawEndedHud(dl, rect);
            ImGui.End();
            return;
        }

        DrawGuideLines(dl, camera);
        DrawDangers(dl, camera);
        DrawTravel(dl, camera);
        DrawSafeLane(dl, camera);
        DrawHud(dl, rect);

        ImGui.End();
    }

    private void DrawGuideLines(ImDrawListPtr dl, Camera camera)
    {
        if (_playerRender == null) return;
        var thick = Settings.LineThickness.Value;

        // nearest alive boss
        (Vector3N Pos, string Label, bool Soak, bool Attackable)? nearestBoss = null;
        var best = float.MaxValue;
        // attackable bosses win over non-attackable ones; fall back to the nearest boss
        var bossTargets = _targets.Where(t => !t.Soak).ToList();
        var pool = bossTargets.Any(t => t.Attackable) ? bossTargets.Where(t => t.Attackable) : bossTargets;
        foreach (var t in pool)
        {
            var d = Vector3N.Distance(t.Pos, _playerPos);
            if (d < best) { best = d; nearestBoss = t; }
        }

        if (Settings.LineToBoss.Value && nearestBoss.HasValue && Opt(_enc.Id, "lines"))
        {
            DrawLine(dl, camera, _playerPos, nearestBoss.Value.Pos,
                nearestBoss.Value.Attackable ? Settings.AttackLineColor.Value.ToImgui() : Settings.BossLineColor.Value.ToImgui(),
                thick, nearestBoss.Value.Label);
            // every OTHER attackable boss too (Elder + Shaper: both lines, nearest one thicker)
            foreach (var t in bossTargets.Where(t => t.Attackable && t.Pos != nearestBoss.Value.Pos))
                DrawLine(dl, camera, _playerPos, t.Pos, Settings.AttackLineColor.Value.ToImgui(), MathF.Max(1.5f, thick * 0.6f), t.Label);
        }

        if (Settings.LineToSoak.Value && Opt(_enc.Id, "soak"))
        {
            var soaks = _targets.Where(t => t.Soak).OrderBy(t => Vector3N.Distance(t.Pos, _playerPos)).ToList();
            for (int i = 0; i < soaks.Count; i++)
            {
                var style = SoakStyleFor(soaks[i].Label);
                var col = style?.Color ?? Settings.SoakLineColor.Value.ToImgui();
                var lbl = style?.Label ?? ("SOAK " + soaks[i].Label);
                DrawLine(dl, camera, _playerPos, soaks[i].Pos, col, i == 0 ? thick : MathF.Max(2f, thick * 0.7f), lbl);
            }
        }
    }

    private void DrawLine(ImDrawListPtr dl, Camera camera, Vector3N from, Vector3N to, uint color, float thickness, string label)
    {
        if (Settings.DrawInWorld.Value)
        {
            var a = camera.WorldToScreen(from);
            var b = camera.WorldToScreen(to);
            if (a != Vector2N.Zero && b != Vector2N.Zero)
            {
                dl.AddLine(a, b, color, thickness);
                dl.AddCircleFilled(b, 6f, color);
                if (!string.IsNullOrEmpty(label)) dl.AddText(b + new Vector2N(8, -8), 0xFFFFFFFF, label);
            }
        }

        if (Settings.DrawOnMap.Value && _largeMap != null)
        {
            var a = WorldToMap(from);
            var b = WorldToMap(to);
            dl.AddLine(a, b, color, thickness);
        }
    }

    // world (numerics, world units) -> minimap position, same projection as SimonSaysWhat
    private Vector2N WorldToMap(Vector3N world)
    {
        var grid = new Vector2N(world.X / GridToWorld, world.Y / GridToWorld);
        var delta = grid - _playerGrid;
        var playerHeight = -_playerRender.UnclampedHeight;
        var terrain = GameController.IngameState.Data.GetTerrainHeightAt(grid);
        var deltaZ = (playerHeight + terrain) * PoeMapExtension.WorldToGridConversion;
        return _mapCenter + _mapScale * Vector2N.Multiply(
            new Vector2N(delta.X - delta.Y, deltaZ - (delta.X + delta.Y)),
            new Vector2N(CameraAngleCos, CameraAngleSin));
    }

    // DBM-style HUD: title, big centre alert, ATTACK line, stack of shrinking timer bars (cast timers, cooldowns, hp triggers)
    private class Bar { public string Label; public double Remain; public double Total; public string Right; public uint Fill; public bool Hp; public bool Immune; public bool Up; }

    private void DrawHud(ImDrawListPtr dl, ExileCore2.Shared.RectangleF rect)
    {
        var cx = rect.Width * Settings.HudX.Value;
        var y = rect.Height * Settings.HudY.Value;
        var now = Now;

        void Line(string text, uint color)
        {
            var size = ImGui.CalcTextSize(text);
            var pos = new Vector2N(cx - size.X / 2f, y);
            dl.AddRectFilled(pos - new Vector2N(8, 3), pos + size + new Vector2N(8, 3), 0xAA000000, 4f);
            dl.AddText(pos, color, text);
            y += size.Y + 8;
        }

        if (Settings.ShowPhaseInfo.Value)
        {
            var title = $"{_enc.Name}{(_uber ? "  [UBER]" : "")}";
            if (_manualScan) title += $"   * SCANNING {TimeSpan.FromSeconds(_rec.IsOpen ? _rec.T : 0):mm\\:ss}  ({Settings.ScanKey.Value} = stop)";
            else if (_scanMode && !_rec.IsOpen) title += "   (scan: waiting for a unique monster)";
            Line(title, _manualScan ? 0xFF40D0FF : 0xFFFFFFFF);
        }

        if (_enc.Stages.Count > 0 && Opt(_enc.Id, "stage"))
        {
            var cur = _enc.Stages[Math.Min(_stageIdx, _enc.Stages.Count - 1)];
            Line($"STAGE {_stageIdx + 1}/{_enc.Stages.Count}: {cur.Name}", 0xFF40D0FF);
            if (_stageIdx + 1 < _enc.Stages.Count)
            {
                var nx = _enc.Stages[_stageIdx + 1];
                Line($"NEXT: {nx.Name}" + (string.IsNullOrEmpty(nx.Hint) ? "" : $"   ({nx.Hint})"), 0xFFB0B0B0);
            }
        }

        if (!string.IsNullOrEmpty(_attackNowLabel))
            Line($"ATTACK: {_attackNowLabel}" + (string.IsNullOrEmpty(_attackNextLabel) ? "" : $"   NEXT: {_attackNextLabel}"), 0xFF50FF50);

        // ---- big centre alert (DBM "special warning") ----
        if (Settings.ShowCallouts.Value && Opt(_enc.Id, "callouts") && now < _calloutUntil && !string.IsNullOrEmpty(_currentCallout))
        {
            var blink = ((int)(now * 4)) % 2 == 0;
            // (no font-scale API in this ImGui binding): wide banner + 'bold' text drawn with a 1px offset
            var scale = Settings.CalloutScale.Value;
            var size = ImGui.CalcTextSize(_currentCallout);
            var pos = new Vector2N(rect.Width * Settings.CalloutX.Value - size.X / 2f, rect.Height * Settings.CalloutY.Value);
            var pad = new Vector2N(14f * scale, 6f * scale);
            dl.AddRectFilled(pos - pad, pos + size + pad, blink ? 0xCC1010A0 : 0xCC000000, 8f);
            dl.AddRect(pos - pad, pos + size + pad, 0xFF00E0FF, 8f, 2f, ImDrawFlags.None);
            foreach (var off in new[] { new Vector2N(1, 0), new Vector2N(-1, 0), new Vector2N(0, 1), new Vector2N(0, -1), Vector2N.Zero })
                dl.AddText(pos + off, 0xFF00E0FF, _currentCallout);
        }

        var barsOn = Settings.ShowBars.Value && Opt(_enc.Id, "bars");
        if (!barsOn) goto debug;

        // ---- collect bars ----
        var bars = new List<Bar>();
        _active.RemoveAll(a => now - a.Start > a.Duration + 0.5);
        foreach (var a in _active)
        {
            var remain = a.Duration - (now - a.Start);
            var phase = a.Kind == "phase" || a.Kind == "oneshot";
            bars.Add(new Bar { Label = a.Label, Remain = remain, Total = a.Duration, Right = remain > 0 ? remain.ToString("F1") : "NOW",
                               Fill = phase ? 0xFF2040FF : 0xFFE08020 });
        }
        if (Settings.ShowTimers.Value)
        {
            foreach (var def in _enc.Skills)
            {
                if (!_stats.TryGetValue(def.Key, out var st) || st.Count == 0 || !st.Armed) continue;
                if (_active.Any(a => a.Key == def.Key) || !Opt(_enc.Id, "skill:" + def.Key)) continue;
                var reliable = TimingReliable(def);
                if (Settings.HideUncertainTimers.Value && !reliable) continue;   // random / not measured: do not promise a time
                var cd = st.DbCooldown ?? (st.Count >= 2 ? (float?)(st.IntervalSum / (st.Count - 1)) : null);
                if (cd == null || cd.Value < 3f) continue;
                var remain = cd.Value - (now - st.LastCast);
                if (remain <= -1) continue;   // a finished timer disappears instead of lingering
                bars.Add(new Bar { Label = "Next: " + def.Name + (reliable ? "" : "  ?"), Remain = remain, Total = cd.Value,
                                   Right = remain > 0 ? remain.ToString("F1") : "READY?", Fill = 0xFFB07030 });
            }
        }
        // encounter start: boss seen (it starts talking) but not attackable yet
        if (Opt(_enc.Id, "intro") && (_uber && _enc.IntroUberSec.HasValue ? _enc.IntroUberSec : _enc.IntroSec) is > 3f && _wasAttackable.Count == 0 && _firstBossSeen > 0)
        {
            var introTotal = (_uber && _enc.IntroUberSec.HasValue ? _enc.IntroUberSec.Value : _enc.IntroSec.Value);
            var rem = introTotal - (now - _firstBossSeen);
            if (rem > -3)
                bars.Add(new Bar { Label = $"{_enc.Name.Split('(')[0].Trim()}: FIGHT STARTS", Remain = rem, Total = introTotal, Fill = 0xFF40C040,
                                   Right = rem > 0 ? rem.ToString("F1") : "NOW" });
        }

        // immunity countdown: boss that WAS attackable and is now immune/untargetable
        if (Opt(_enc.Id, "immune"))
        {
            foreach (var kv in _immuneSince)
            {
                if (!_bosses.TryGetValue(kv.Key, out var ib) || !ib.IsValid) continue;
                var name = ShortName(ib.Path); var el = now - kv.Value.T0;
                var est = ImmuneEstimate(name, kv.Value.Hp);
                if (est.HasValue)
                    bars.Add(new Bar { Label = $"{name.Split('@')[0]}  IMMUNE", Remain = est.Value - el, Total = est.Value, Fill = 0xFFC060C0, Immune = true,
                                       Right = est.Value - el > 0 ? (est.Value - el).ToString("F1") : "SOON" });
                else
                    bars.Add(new Bar { Label = $"{name.Split('@')[0]}  IMMUNE (no estimate yet)", Remain = el + 9000, Total = 1, Fill = 0xFFC060C0, Immune = true, Up = true, Right = $"+{el:F0}s" });
            }
        }
        bars = bars.OrderBy(b => b.Remain).Take(Settings.MaxBars.Value).ToList();

        // hp triggers: shown as bars that fill as the boss approaches the threshold
        if (Settings.ShowUpcoming.Value && _enc.HpTriggers.Count > 0 && Opt(_enc.Id, "hp"))
        {
            var focusHp = _hpHistory.Count > 0 ? _hpHistory.Last().Hp * 100f : (float?)null;
            var rate = HpPerSecond();
            foreach (var tr in _enc.HpTriggers)
            {
                var trig = _uber && tr.UberHp.HasValue ? tr.UberHp.Value : tr.Hp;
                if (focusHp == null || focusHp.Value <= trig || focusHp.Value - trig > 40f) continue;
                var eta = rate.HasValue ? (focusHp.Value - trig) / (rate.Value * 100f) : (double?)null;
                bars.Add(new Bar { Hp = true, Label = $"@{trig:F0}%  {tr.Callout ?? tr.What}", Remain = focusHp.Value - trig, Total = 40,
                                   Right = eta.HasValue ? $"~{eta.Value:F0}s" : $"{focusHp.Value:F0}%", Fill = 0xFF30A0FF });
                if (!Settings.ShowAllUpcoming.Value) break;
            }
        }

        DrawBarList(dl, rect, bars);

        debug:
        if (Settings.DebugOverlay.Value)
        {
            Line($"enc={_enc.Id} area={_areaId} lvl={_areaLevel} bosses={_bosses.Count} rec={(_rec.IsOpen ? _rec.T.ToString("F0") + "s" : "off")}", 0xFFAAAAAA);
            foreach (var b in _bossInfo.Take(6)) Line($"{ShortName(b.Boss)}: skill='{b.Skill}' hp={b.Hp * 100:F0}%", 0xFFAAAAAA);
        }
    }

    public override void OnUnload() => _rec.Close();
}
