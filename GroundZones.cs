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
using Newtonsoft.Json;

namespace EndgameBossMods2;

// Danger zones drawn from "groundCircles" in Data/bosses.json, plus pause handling and JSON reload.
public partial class EndgameBossMods
{
    /// <summary>Stops the plugin and recorder clocks while the game is paused, so timers, bars and zone countdowns freeze with it.</summary>
    private void SyncPause()
    {
        var paused = false;
        try { paused = GameController.Game.IsEscapeState; } catch { }
        if (paused) _hudClock.Stop(); else _hudClock.Start();
        _rec.SetPaused(paused);
    }

    private string _reloadStatus = "";

    /// <summary>Re-reads Data/*.json without restarting the HUD, rebinds the running encounter and attaches a known boss that is already there.</summary>
    private void ReloadData()
    {
        var error = "";
        var db = BossDatabase.Load(DirectoryFullName, s => { LogMessage(s); if (s.Contains("failed")) error = s; });
        if (error != "" || db.Encounters.Count == 0)
        {
            _reloadStatus = "NOT reloaded, old data kept. " + (error != "" ? error : "No encounters found in " + Path.Combine(DirectoryFullName, "Data"));
            return;
        }
        _db = db;
        _manualBossPaths = null;
        ClearZones();   // drops the zones drawn with the old definitions and re-matches the monsters

        var current = _enc == null ? null : _db.Encounters.FirstOrDefault(e => e.Id == _enc.Id);
        if (current != null)
        {
            _enc = current;
            _bossPaths = _db.BossPaths(current);
            foreach (var sk in current.Skills)
            {
                if (!_stats.TryGetValue(sk.Key, out var stat)) _stats[sk.Key] = stat = new SkillStat();   // keeps the cast history
                stat.Callout = sk.Callout; stat.DbCooldown = CooldownFor(sk); stat.Voice = sk.Voice;
            }
        }
        else if (GameController.InGame)
        {
            foreach (var e in GameController.EntityListWrapper.OnlyValidEntities.ToList())
                if (TryAutoAttachKnownBoss(e)) break;
        }
        _reloadStatus = $"Reloaded {_db.Encounters.Count} encounters at {DateTime.Now:HH:mm:ss} from {Path.Combine(DirectoryFullName, "Data")}. Active: {_enc?.Name ?? "none"}";
    }

    // ---- ground circles: zones aimed at a point, read from actor actions (no entity exists for them) ----
    // "current" source (Asinia Delayed Blast): a cast is new when the skill was not current a moment ago or the destination changed.
    // "detached" source (Geonor moonbeams): every matching DetachedActions entry is its own zone, new when its point first shows up.
    private class CircleMark { public Vector3N Pos; public Vector3N From; public double Start; public int Index; public GroundCircleDef Def; public uint EntityId; public uint CasterId; public bool Locked; public double Held; public bool Gone; public float Prog; }
    private readonly List<CircleMark> _circles = new();
    private uint _zoneFill;   // fill colour of the zone being drawn
    private readonly Dictionary<(uint, GroundCircleDef), (int X, int Y, double Seen, double Last, int Count)> _circleCasts = new();
    private readonly Dictionary<(uint, GroundCircleDef), float> _circleProg = new();
    private readonly Dictionary<(uint Id, string Skill, int X, int Y), double> _circleDetached = new();

    /// <summary>Every encounter (with ground zones) that has a matching monster alive right now, with those monsters.</summary>
    private readonly List<(EncounterDef Enc, List<Entity> Monsters)> _zoneBosses = new();
    private double _nextZoneMatch;

    private readonly Dictionary<GroundCircleDef, double> _nextRepeat = new();   // "repeatSec": when the next one is due

    private void ClearZones()
    {
        _nextRepeat.Clear(); _circles.Clear(); _circleCasts.Clear(); _circleProg.Clear(); _circleDetached.Clear(); _bornDuring.Clear(); _zoneBosses.Clear(); _nextZoneMatch = 0;
    }

    private void UpdateZones()
    {
        var player = GameController.Player;
        if (player == null) return;
        _playerPos = player.Pos;
        _playerGrid = player.GridPos;
        _playerRender = player.GetComponent<Render>();
        UpdateMapState();
        var now = Now;
        if (now >= _nextZoneMatch) { _nextZoneMatch = now + 0.25; MatchZoneBosses(); }
        ScanGroundCircles(now);
    }

    private void MatchZoneBosses()
    {
        _zoneBosses.Clear();
        List<Entity> monsters;
        try { monsters = GameController.EntityListWrapper.ValidEntitiesByType[EntityType.Monster].Where(e => e.IsValid && e.IsAlive && e.IsHostile).ToList(); }
        catch { return; }
        var disabled = (Settings.DisabledEncounters.Value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries);
        foreach (var enc in _db.Encounters)
        {
            if (enc.GroundCircles.Count == 0 || disabled.Contains(enc.Id)) continue;
            var paths = _db.BossPaths(enc);
            var found = monsters.Where(m => paths.Any(p => (m.Path ?? "").Contains(p, StringComparison.Ordinal))).ToList();
            if (found.Count > 0) _zoneBosses.Add((enc, found));
        }
        // a boss that died or left takes its zones with it
        _circles.RemoveAll(c => !_zoneBosses.Any(z => z.Enc.GroundCircles.Contains(c.Def)));
    }
    private const double CircleLingerSec = 0.8;

    private void ScanGroundCircles(double now)
    {
        _circles.RemoveAll(c => c.EntityId == 0 && (c.Def.HoldWhileCasting || c.Def.HitAt > 0 ? now - c.Held > Math.Max(CircleLingerSec, c.Def.LingerSec) : now - c.Start > c.Def.Delay + CircleLingerSec));   // entity zones live as long as their entity
        foreach (var (enc, monsters) in _zoneBosses)
        foreach (var def in enc.GroundCircles)
        {
            if (string.Equals(def.Source, "entity", StringComparison.OrdinalIgnoreCase)) { ScanEntityCircles(def, monsters, now); continue; }
            IEnumerable<Entity> casters = monsters;
            if (!string.IsNullOrEmpty(def.Caster))
            {
                try { casters = GameController.EntityListWrapper.ValidEntitiesByType[EntityType.Monster].Where(e => (e.Path ?? "").Contains(def.Caster, StringComparison.Ordinal)); }
                catch { continue; }
            }
            if (string.Equals(def.Source, "projectile", StringComparison.OrdinalIgnoreCase)) { ScanProjectileLines(def, casters, now); continue; }
            foreach (var e in casters.ToList())
            {
                if (!e.IsValid) continue;
                try
                {
                    var actor = e.GetComponent<Actor>();
                    if (actor == null) continue;
                    if (string.Equals(def.Source, "detached", StringComparison.OrdinalIgnoreCase))
                    {
                        var actions = actor.DetachedActions;
                        if (actions == null) continue;
                        foreach (var act in actions)
                        {
                            if (act?.Skill?.Name != def.Skill) continue;
                            var key = (e.Id, def.Skill, act.DestinationX, act.DestinationY);
                            var known = _circleDetached.TryGetValue(key, out var seen) && now - seen <= 0.3;
                            _circleDetached[key] = now;
                            if (known) continue;
                            // blasts of one chain are counted so "radii" can differ per blast
                            _circleCasts.TryGetValue((e.Id, def), out var chain);
                            var nth = chain.Count > 0 && now - chain.Last <= def.ChainGapSec ? chain.Count : 0;
                            _circleCasts[(e.Id, def)] = (act.DestinationX, act.DestinationY, now, now, nth + 1);
                            if (def.LatestOnly) _circles.RemoveAll(c => c.Def == def && c.CasterId == e.Id);
                            AddCircle(def, e, act.DestinationX, act.DestinationY, nth, now);
                        }
                    }
                    else
                    {
                        var act = actor.CurrentAction;
                        if (act?.Skill?.Name != def.Skill) continue;
                        // not counted as seen, so the real cast starts a fresh zone; a cast already drawn keeps updating if the caster steps
                        if (def.IgnoreWhileMoving && actor.isMoving && !_circles.Any(c => c.Def == def && c.CasterId == e.Id && now - c.Held <= 0.3)) continue;
                        int dx = act.DestinationX, dy = act.DestinationY;
                        _circleCasts.TryGetValue((e.Id, def), out var st);
                        if (def.LatestOnly)
                        {
                            var sameCast = st.Seen != 0 && now - st.Seen <= 0.3;
                            var prog = actor.AnimationController?.AnimationProgress ?? float.NaN;
                            // back-to-back casts never leave CurrentAction: the animation starting over marks the next one
                            if (sameCast && !def.OncePerCast && _circleProg.TryGetValue((e.Id, def), out var before) && prog < before - 0.2f) sameCast = false;
                            if (float.IsFinite(prog)) _circleProg[(e.Id, def)] = prog;
                            var count = st.Count;
                            if (!sameCast)
                            {
                                var nth = st.Count > 0 && now - st.Seen <= def.ChainGapSec ? st.Count : 0;   // picks the radius
                                count = nth + 1;
                                _circles.RemoveAll(c => c.Def == def && c.CasterId == e.Id);
                                AddCircle(def, e, dx, dy, nth, now);
                            }
                            _circleCasts[(e.Id, def)] = (dx, dy, now, now, count);
                            var live = _circles.FindLast(c => c.Def == def && c.CasterId == e.Id);
                            if (live != null) { live.Held = now; if (float.IsFinite(prog)) live.Prog = prog; }
                            if (live != null && !live.Locked)
                            {
                                live.Pos = AimPoint(def, e, dx, dy, live.Pos.Z - def.ZOffset);   // move it, the countdown keeps running
                                if (def.Follow) live.From = new Vector3N(e.GridPos.X * GridToWorld, e.GridPos.Y * GridToWorld, e.Pos.Z);
                                if (def.Spin != 0 && float.IsFinite(prog)) live.Pos = Turned(live.From, live.Pos, def.Spin * Math.Max(prog - def.SpinFrom, 0f));
                                if (def.LockAt > 0 && prog >= def.LockAt) live.Locked = true;
                            }
                            // aim log: the last progress at which dest still changed (while the player moves) is the real lock point
                            if (_rec.IsOpen && float.IsFinite(prog))
                                // len/speed: the animation's own length and playback speed, to turn game-file hit times into percentages
                                _rec.Write("aim", new { id = e.Id, skill = def.Skill, prog = Math.Round(prog, 3), len = actor.AnimationController?.MaxRawAnimationProgress, speed = actor.AnimationController?.AnimationSpeed, dest = new { x = dx, y = dy }, player = new { x = Math.Round(_playerGrid.X, 1), y = Math.Round(_playerGrid.Y, 1) } });
                            continue;
                        }
                        var isNew = st.Seen == 0 || now - st.Seen > 0.3 || st.X != dx || st.Y != dy;
                        if (!isNew) { _circleCasts[(e.Id, def)] = (dx, dy, now, st.Last, st.Count); continue; }
                        var idx = (st.Count == 0 || now - st.Last > def.ChainGapSec) ? 0 : st.Count;
                        _circleCasts[(e.Id, def)] = (dx, dy, now, now, idx + 1);
                        AddCircle(def, e, dx, dy, idx, now);
                    }
                }
                catch { }
            }
        }
        if (_circleDetached.Count > 2000) _circleDetached.Clear();
    }

    private readonly Dictionary<uint, string> _bornDuring = new();   // object id -> skill a boss was casting when it first appeared

    private readonly Dictionary<GroundCircleDef, double> _castSeen = new();   // "whileCasting": when the cast was last running

    private void ScanEntityCircles(GroundCircleDef def, List<Entity> bosses, double now)
    {
        if (string.IsNullOrEmpty(def.Path)) return;
        // "whileCasting": objects that lie around harmlessly until a boss casts the skill that sets them off
        if (def.WhileCasting)
        {
            if (bosses.Any(b => b.IsValid && b.GetComponent<Actor>()?.CurrentAction?.Skill?.Name == def.Skill)) _castSeen[def] = now;
            else if (!_castSeen.TryGetValue(def, out var cast) || now - cast > def.LingerSec)
            {
                _circles.RemoveAll(c => c.Def == def);
                return;
            }
        }
        var present = new HashSet<uint>();
        var ends = new List<Entity>();   // "link"
        foreach (var kind in new[] { EntityType.None, EntityType.Effect, EntityType.Monster, EntityType.MiscellaneousObjects, EntityType.Terrain, EntityType.TriggerableBlockage })
        {
            List<Entity> list;
            try { list = GameController.EntityListWrapper.ValidEntitiesByType[kind].ToList(); } catch { continue; }
            foreach (var e in list)
            {
                if (!e.IsValid || !(e.Path ?? "").Contains(def.Path, StringComparison.Ordinal)) continue;
                if (!string.IsNullOrEmpty(def.Visual) && !VisualOf(e).Contains(def.Visual, StringComparison.OrdinalIgnoreCase)) continue;
                if (def.AliveOnly && !e.IsAlive) continue;
                if (!string.IsNullOrEmpty(def.Anim) && Convert.ToString(SafeAnim(e)) != def.Anim) continue;
                if (!string.IsNullOrEmpty(def.HasBuff) && !(e.GetComponent<Buffs>()?.BuffsList?.Any(b => b.Name == def.HasBuff) ?? false)) continue;
                if (!string.IsNullOrEmpty(def.HasState) && !(e.GetComponent<StateMachine>()?.States?.Any(t => t.Name == def.HasState && t.Value > 0) ?? false)) continue;
                if (def.BornDuring.Count > 0 || def.NotBornDuring.Count > 0)
                {
                    // tells apart identical objects made by different skills
                    if (!_bornDuring.TryGetValue(e.Id, out var born))
                        _bornDuring[e.Id] = born = bosses.Where(b => b.IsValid).Select(b => b.GetComponent<Actor>()?.CurrentAction?.Skill?.Name).FirstOrDefault(n => n != null) ?? "";
                    if (def.BornDuring.Count > 0 && !def.BornDuring.Contains(born)) continue;
                    if (def.NotBornDuring.Contains(born)) continue;
                }
                present.Add(e.Id);
                if (def.Link || def.Gaps) { ends.Add(e); continue; }
                if (def.Facing)
                {
                    // lane from the object along its own facing (a charging clone)
                    var a = (e.GetComponent<Positioned>()?.Rotation ?? 0f) - MathF.PI / 2f;
                    var lane = _circles.FirstOrDefault(c => c.EntityId == e.Id && c.Def == def);
                    if (lane == null)
                    {
                        _circles.Add(lane = new CircleMark { Start = now, Def = def, EntityId = e.Id });
                        if (def.RepeatSec > 0) _nextRepeat[def] = now + def.RepeatSec;
                    }
                    lane.From = new Vector3N(e.Pos.X, e.Pos.Y, _playerPos.Z);
                    lane.Pos = lane.From + new Vector3N(MathF.Cos(a), MathF.Sin(a), 0) * ((def.Length > 0 ? def.Length : 100f) * GridToWorld);
                    continue;
                }
                if (def.FromBoss)
                {
                    // beam from the boss to each target object, both ends followed
                    var source = bosses.FirstOrDefault(b => b.IsValid && b.IsAlive);
                    if (source == null) continue;
                    var beam = _circles.FirstOrDefault(c => c.EntityId == e.Id && c.Def == def);
                    if (beam == null) _circles.Add(beam = new CircleMark { Start = now, Def = def, EntityId = e.Id });
                    beam.From = new Vector3N(source.GridPos.X * GridToWorld, source.GridPos.Y * GridToWorld, _playerPos.Z);
                    beam.Pos = new Vector3N(e.Pos.X, e.Pos.Y, _playerPos.Z);
                    continue;
                }
                if (def.Span.Count == 4)
                {
                    // fixed arena area: a segment placed by grid offsets from the object (an arena centre marker)
                    var area = _circles.FirstOrDefault(c => c.EntityId == e.Id && c.Def == def);
                    if (area == null) _circles.Add(area = new CircleMark { Start = now, Def = def, EntityId = e.Id });
                    area.From = new Vector3N((e.GridPos.X + def.Span[0]) * GridToWorld, (e.GridPos.Y + def.Span[1]) * GridToWorld, _playerPos.Z);
                    area.Pos = new Vector3N((e.GridPos.X + def.Span[2]) * GridToWorld, (e.GridPos.Y + def.Span[3]) * GridToWorld, _playerPos.Z);
                    continue;
                }
                if (def.AwayFromBoss)
                {
                    var boss = string.IsNullOrEmpty(def.AwayFrom) ? bosses.FirstOrDefault(b => b.IsValid && b.IsAlive)
                        : GameController.EntityListWrapper.OnlyValidEntities.FirstOrDefault(a => (a.Path ?? "").Contains(def.AwayFrom, StringComparison.Ordinal));
                    if (boss == null) continue;
                    var out_ = new Vector3N(e.Pos.X - boss.GridPos.X * GridToWorld, e.Pos.Y - boss.GridPos.Y * GridToWorld, 0);
                    if (out_.LengthSquared() < 1f) continue;
                    var mark = _circles.FirstOrDefault(c => c.EntityId == e.Id && c.Def == def);
                    if (mark == null) _circles.Add(mark = new CircleMark { Start = now, Def = def, EntityId = e.Id });
                    mark.From = e.Pos;
                    mark.Pos = e.Pos + Vector3N.Normalize(out_) * 100f; mark.Pos.Z = _playerPos.Z;
                    continue;
                }
                var placed = _circles.FirstOrDefault(c => c.EntityId == e.Id && c.Def == def);
                var spot = def.PlayerHeight ? new Vector3N(e.Pos.X, e.Pos.Y, _playerPos.Z) : e.Pos;
                if (placed != null)
                {
                    if (def.Follow) placed.Pos = placed.From = spot;
                    if (!placed.Gone && !string.IsNullOrEmpty(def.GoneAnim) && Convert.ToString(SafeAnim(e)) == def.GoneAnim) placed.Gone = true;
                    continue;
                }
                // "waveSec": objects appearing close together go off together, so they share the countdown of the first one
                var first = def.WaveSec > 0 ? _circles.Where(c => c.Def == def && now - c.Start <= def.WaveSec).Select(c => c.Start).DefaultIfEmpty(now).Min() : now;
                _circles.Add(new CircleMark { Pos = spot, From = spot, Start = first, Def = def, EntityId = e.Id });
                if (_rec.IsOpen) _rec.Write("circle", new { id = e.Id, path = def.Path, dest = new { x = Math.Round(e.GridPos.X, 1), y = Math.Round(e.GridPos.Y, 1) } });
            }
        }
        if (def.Gaps) { MarkGaps(def, ends, now); return; }
        if (def.Link)
        {
            // line between two objects, rebuilt every scan so it follows them
            _circles.RemoveAll(c => c.Def == def);
            ends.Sort((x, y) => x.Id.CompareTo(y.Id));   // the two of a pair are made together, so their ids are neighbours
            for (var i = 0; i + 1 < ends.Count; i += 2)
            {
                var (a, b) = (ends[i], ends[i + 1]);
                _circles.Add(new CircleMark { From = new Vector3N(a.Pos.X, a.Pos.Y, _playerPos.Z), Pos = new Vector3N(b.Pos.X, b.Pos.Y, _playerPos.Z), Start = now, Def = def, EntityId = a.Id });
            }
            return;
        }
        _circles.RemoveAll(c => c.Def == def && !present.Contains(c.EntityId));
    }

    // "gaps": walls of objects running along grid Y with some left out (a maze). "circle" marks each hole, "line" joins them into a route.
    private void MarkGaps(GroundCircleDef def, List<Entity> objects, double now)
    {
        _circles.RemoveAll(c => c.Def == def);
        var walls = new List<List<Entity>>();
        foreach (var e in objects.OrderBy(o => o.GridPos.X))
        {
            if (walls.Count == 0 || e.GridPos.X - walls[^1][^1].GridPos.X > 5f) walls.Add(new List<Entity>());
            walls[^1].Add(e);
        }
        var rows = walls.Select(w => w.Select(o => o.GridPos.Y).OrderBy(y => y).ToList()).ToList();
        // the normal distance between two neighbours, taken from the objects themselves
        var step = rows.SelectMany(r => r.Zip(r.Skip(1), (a, b) => b - a)).Where(d => d > 5f).DefaultIfEmpty(0f).Min();
        if (step <= 0f) return;
        float first = rows.Min(r => r[0]), last = rows.Max(r => r[^1]);
        Vector3N? previous = null;
        for (var w = 0; w < walls.Count; w++)
        {
            var x = walls[w].Average(o => o.GridPos.X);
            var ys = rows[w].Prepend(first - step).Append(last + step).ToList();   // so a hole at either end counts too
            for (var i = 0; i + 1 < ys.Count; i++)
            {
                if (ys[i + 1] - ys[i] < step * 1.5f) continue;
                var hole = new Vector3N(x * GridToWorld, (ys[i] + ys[i + 1]) / 2f * GridToWorld, _playerPos.Z);
                var id = walls[w][0].Id;
                if (def.Shape != "line") _circles.Add(new CircleMark { Pos = hole, From = hole, Start = now, Def = def, EntityId = id });
                else if (previous is { } from) _circles.Add(new CircleMark { From = from, Pos = hole, Start = now, Def = def, EntityId = id });
                previous = hole;
            }
        }
    }

    // Projectiles are not in the entity list: they hang off the caster's DetachedActions, and carry their own start and target (world units).
    private readonly Dictionary<string, float> _flightHeight = new();   // skill -> measured height of its projectiles above the caster's ground

    private void ScanProjectileLines(GroundCircleDef def, IEnumerable<Entity> casters, double now)
    {
        var present = new HashSet<uint>();
        foreach (var e in casters.ToList())
        {
            if (!e.IsValid) continue;
            try
            {
                var actions = e.GetComponent<Actor>()?.DetachedActions;
                if (actions == null) continue;
                foreach (var act in actions)
                {
                    if (act?.Skill?.Name != def.Skill) continue;
                    var proj = act.ProjectileEntity;
                    var pos = proj?.GetComponent<Positioned>();
                    if (pos == null) continue;
                    var start = pos.TravelStart; var target = pos.TravelTarget;
                    if (!def.Follow && target.LengthSquared() < 1f) continue;
                    present.Add(proj.Id);
                    var flies = e.Pos.Z - proj.Pos.Z;   // Z points down
                    if (flies > 0 && flies < 1000) _flightHeight[def.Skill] = flies;
                    // "follow": the mark rides the projectile itself (weaving projectiles), instead of its start->target path
                    var at = def.Follow ? new Vector3N(proj.Pos.X, proj.Pos.Y, _playerPos.Z) : new Vector3N(target.X, target.Y, _playerPos.Z);
                    var old = _circles.FirstOrDefault(c => c.EntityId == proj.Id && c.Def == def);
                    if (old != null) { if (def.Follow) old.Pos = at; continue; }
                    _circles.Add(new CircleMark { From = new Vector3N(start.X, start.Y, _playerPos.Z), Pos = at, Start = now, Def = def, EntityId = proj.Id, CasterId = e.Id });
                    // calibration data for a "fan" entry: each shard's angle relative to the cast's aim point
                    if (_rec.IsOpen)
                    {
                        // from the caster centre (where the fan is drawn from), not from the shard spawn point
                        var ox = e.GridPos.X * GridToWorld; var oy = e.GridPos.Y * GridToWorld;
                        var aimed = Math.Atan2(act.DestinationY * GridToWorld - oy, act.DestinationX * GridToWorld - ox);
                        var flown = Math.Atan2(target.Y - oy, target.X - ox);
                        var off = Math.IEEERemainder(flown - aimed, 2 * Math.PI) * 180 / Math.PI;
                        _rec.Write("shard", new { skill = def.Skill, id = proj.Id, offsetDeg = Math.Round(off, 1), length = Math.Round(Vector2N.Distance(new Vector2N(start.X, start.Y), new Vector2N(target.X, target.Y)) / GridToWorld, 1) });
                    }
                }
            }
            catch { }
        }
        _circles.RemoveAll(c => c.Def == def && !present.Contains(c.EntityId));
    }

    private void AddCircle(GroundCircleDef def, Entity caster, int dx, int dy, int idx, double now)
    {
        if (_circles.Count >= 200) _circles.RemoveAt(0);
        var z = _playerPos.Z;
        var from = new Vector3N(caster.GridPos.X * GridToWorld, caster.GridPos.Y * GridToWorld, caster.Pos.Z);
        var pos = AimPoint(def, caster, dx, dy, z);
        if (def.Lanes.Count > 0)
        {
            // a fixed arena lane: the action only names one end, the table supplies the other; unlisted ends draw nothing
            var anchor = GameController.EntityListWrapper.OnlyValidEntities.FirstOrDefault(a => (a.Path ?? "").Contains(def.Anchor, StringComparison.Ordinal));
            if (anchor == null) return;
            var end = new Vector2N(dx, dy) - anchor.GridPos;
            var lane = def.Lanes.FirstOrDefault(l => l.Length == 4 && Vector2N.Distance(end, new Vector2N(l[0], l[1])) < 10f);
            if (lane == null) return;
            var start = anchor.GridPos + new Vector2N(lane[2], lane[3]);
            from = new Vector3N(start.X * GridToWorld, start.Y * GridToWorld, z);
        }
        _circles.Add(new CircleMark { Pos = pos, From = from, Start = now, Index = idx, Def = def, CasterId = caster.Id });
        if (_rec.IsOpen) _rec.Write("circle", new { id = caster.Id, skill = def.Skill, idx, dest = new { x = dx, y = dy }, caster = new { x = Math.Round(caster.GridPos.X, 1), y = Math.Round(caster.GridPos.Y, 1) }, player = new { x = Math.Round(_playerGrid.X, 1), y = Math.Round(_playerGrid.Y, 1) } });
    }

    private Vector3N AimPoint(GroundCircleDef def, Entity caster, int dx, int dy, float z)
    {
        var point = FlatAimPoint(def, caster, dx, dy, z);
        if (def.GroundHeight) point.Z = GameController.IngameState.Data.GetTerrainHeightAt(new Vector2N(point.X / GridToWorld, point.Y / GridToWorld));
        point.Z += def.ZOffset;
        return point;
    }

    /// <summary>The point turned clockwise (as seen on screen) around the origin.</summary>
    private static Vector3N Turned(Vector3N origin, Vector3N point, float degrees)
    {
        var (sin, cos) = MathF.SinCos(-degrees * MathF.PI / 180f);
        var d = point - origin;
        return new Vector3N(origin.X + d.X * cos - d.Y * sin, origin.Y + d.X * sin + d.Y * cos, point.Z);
    }

    private static Vector3N FlatAimPoint(GroundCircleDef def, Entity caster, int dx, int dy, float z)
    {
        if (def.OnCaster) return new Vector3N(caster.GridPos.X * GridToWorld, caster.GridPos.Y * GridToWorld, z);
        if (!def.Facing)
        {
            var off = new Vector2N(dx - caster.GridPos.X, dy - caster.GridPos.Y);
            var at = def.MaxRange > 0 && off.Length() > def.MaxRange ? caster.GridPos + Vector2N.Normalize(off) * def.MaxRange : new Vector2N(dx, dy);
            if (def.PastAim != 0)
            {
                var ahead = (caster.GetComponent<Positioned>()?.Rotation ?? 0f) - MathF.PI / 2f;
                at += new Vector2N(MathF.Cos(ahead), MathF.Sin(ahead)) * def.PastAim;
            }
            return new Vector3N(at.X * GridToWorld, at.Y * GridToWorld, z);
        }
        // Positioned.Rotation is a quarter turn ahead of the grid-space facing (calibrated on recorded melee hits)
        var a = (caster.GetComponent<Positioned>()?.Rotation ?? 0f) - MathF.PI / 2f + def.FacingOffset * MathF.PI / 180f;
        var len = def.Length > 0 ? def.Length : 50f;
        return new Vector3N((caster.GridPos.X + MathF.Cos(a) * len) * GridToWorld, (caster.GridPos.Y + MathF.Sin(a) * len) * GridToWorld, z);
    }

    private void DrawGroundCircles(ImDrawListPtr dl, Camera camera)
    {
        if (!Settings.DrawDanger.Value) return;
        // countdown above the player to the next repeat; it disappears at zero if nothing comes
        var line = 0;
        foreach (var (def, due) in _nextRepeat)
        {
            var left = due - Now;
            var at = camera.WorldToScreen(_playerPos);
            if (left > 0 && at != Vector2N.Zero) dl.AddText(at + new Vector2N(-40, -110 - 18 * line++), 0xFF00FFFFu, $"next {def.Label} {left:0.0}s");
        }
        if (_circles.Count == 0) return;
        var col = Settings.DangerColor.Value.ToImgui();
        var now = Now;
        foreach (var m in _circles)
        {
            var def = m.Def;
            if (def.Hidden) continue;
            if (m.Gone || (def.HideAfter > 0 && now - m.Start > def.HideAfter)) continue;
            if (def.ShowAfter > 0 && now - m.Start < def.ShowAfter) continue;   // a later stage of a growing attack
            var owner = _zoneBosses.FirstOrDefault(z => z.Enc.GroundCircles.Contains(def)).Enc;
            if (owner != null && !Opt(owner.Id, "danger")) continue;
            var fill = (float)Math.Clamp((now - m.Start) / Math.Max(def.Delay, 0.01f), 0.05, 1.0);
            if (def.HideAt > 0 && m.Prog > def.HideAt) continue;   // first part of a multi-part cast is over
            if (def.HitAt > 0)
            {
                // timed by the cast animation instead of seconds (a later part of a multi-hit cast)
                if (m.Prog < def.ShowFrom) continue;
                fill = Math.Clamp((m.Prog - def.ShowFrom) / Math.Max(def.HitAt - def.ShowFrom, 0.01f), 0.05f, 1f);
            }
            var radius = def.Radii.Count > 0 ? def.Radii[Math.Min(m.Index, def.Radii.Count - 1)] : Settings.DangerRadius.Value;
            var rw = radius * GridToWorld;
            // casts with a lock point: thin while still aiming, thick yellow once locked
            var zoneCol = m.Locked ? 0xFF00FFFFu : def.Safe ? Settings.SoakLineColor.Value.ToImgui() : col;
            // a "safe" zone is somewhere to stand: same colour as the soak lines, see-through like the danger fill
            _zoneFill = def.Safe ? (Settings.SoakLineColor.Value.ToImgui() & 0x00FFFFFFu) | 0x3C000000u : Settings.ZoneFillColor.Value.ToImgui();
            var thick = m.Locked ? 5f : def.LockAt > 0 ? 1.5f : 2.5f;
            if (Settings.DrawInWorld.Value)
            {
                switch ((def.Shape ?? "circle").ToLowerInvariant())
                {
                    case "line":
                        var end = m.Pos;
                        var aim = m.Pos - m.From;
                        if (def.Length > 0 && aim.LengthSquared() > 1f) end = m.From + Vector3N.Normalize(aim) * (def.Length * GridToWorld);
                        var begin = m.From;
                        if (def.StartAt != 0 && aim.LengthSquared() > 1f)
                        {
                            var gap = Vector3N.Normalize(aim) * (def.StartAt * GridToWorld);
                            begin += gap; end += gap;
                        }
                        FillLine(dl, camera, begin, end, rw);
                        DrawZoneLine(dl, camera, begin, end, rw, zoneCol, thick);
                        if (def.Delay > 0.05f || def.HitAt > 0) DrawZoneLine(dl, camera, begin, Vector3N.Lerp(begin, end, fill), rw, 0xFFFFFFFF, 2f);
                        break;
                    case "cone":
                        // "atAim": the cone starts on the aim point and carries on away from where the caster was
                        var (apex, toward) = def.AtAim ? (m.Pos, m.Pos + (m.Pos - m.From)) : (m.From, m.Pos);
                        var coneSpan = def.Angle * MathF.PI / 180f;
                        FillArc(dl, camera, apex, 0, rw, MathF.Atan2(toward.Y - apex.Y, toward.X - apex.X) - coneSpan / 2f, coneSpan);
                        DrawZoneCone(dl, camera, apex, toward, rw, def.Angle, zoneCol, thick);
                        DrawZoneCone(dl, camera, apex, toward, rw * fill, def.Angle, 0xFFFFFFFF, 2f);
                        break;
                    case "fan":
                        var dir = m.Pos - m.From;
                        var mid = MathF.Atan2(dir.Y, dir.X);
                        var spread = def.Angle * MathF.PI / 180f;
                        var len = (def.Length > 0 ? def.Length : 80f) * GridToWorld;
                        var rays = def.Offsets.Count > 0 ? def.Offsets.Count : def.Count;
                        var origin = m.From - new Vector3N(MathF.Cos(mid), MathF.Sin(mid), 0) * (def.OriginBack * GridToWorld);
                        for (int i = 0; i < rays; i++)
                        {
                            var a = def.Offsets.Count > 0 ? mid + def.Offsets[i] * MathF.PI / 180f
                                : def.Count > 1 ? mid - spread / 2f + spread * i / (def.Count - 1) : mid;
                            // follow the ground: caster height at the caster, player height from the player's distance on (Z points down)
                            var height = def.AutoHeight && _flightHeight.TryGetValue(def.Skill, out var measured) ? measured : def.Height;
                            var up = new Vector3N(0, 0, -height);
                            var flat = new Vector3N(MathF.Cos(a), MathF.Sin(a), 0);
                            var reach = Math.Clamp(Vector2N.Distance(new Vector2N(origin.X, origin.Y), new Vector2N(_playerPos.X, _playerPos.Y)), 1f, len);
                            var knee = origin + flat * reach; knee.Z = _playerPos.Z;
                            var tip = origin + flat * len; tip.Z = _playerPos.Z;
                            foreach (var (s0, s1) in new[] { (origin + up, knee + up), (knee + up, tip + up) })
                            {
                                FillLine(dl, camera, s0, s1, rw);
                                if (rw > 0) DrawZoneLine(dl, camera, s0, s1, rw, zoneCol, thick);
                                else ZoneSegment(dl, camera, s0, s1, zoneCol, thick);
                            }
                        }
                        break;
                    case "ring":
                        var inner = def.InnerRadius * GridToWorld;
                        FillArc(dl, camera, m.Pos, inner, rw, 0, MathF.Tau);
                        WorldCircle(dl, camera, m.Pos, rw, col, 2.5f);
                        WorldCircle(dl, camera, m.Pos, inner, col, 2.5f);
                        WorldCircle(dl, camera, m.Pos, inner + (rw - inner) * fill, 0xFFFFFFFF, 2f);
                        break;
                    default:
                        FillArc(dl, camera, m.Pos, 0, rw, 0, MathF.Tau);
                        WorldCircle(dl, camera, m.Pos, rw, zoneCol, thick);
                        WorldCircle(dl, camera, m.Pos, rw * fill, 0xFFFFFFFF, 2f);
                        break;
                }
                var c = camera.WorldToScreen(m.Pos);
                var text = def.Label ?? "";
                if (def.ChainGapSec > 0 && string.Equals(def.Source, "current", StringComparison.OrdinalIgnoreCase)) text += $" {m.Index + 1}";
                if (m.Locked) text += " LOCKED";
                if (Settings.ZoneLabels.Value && c != Vector2N.Zero && !string.IsNullOrEmpty(def.Label)) dl.AddText(c + new Vector2N(-12, -8), m.Locked ? zoneCol : 0xFFFFFFFF, text);
            }
            if (Settings.DrawOnMap.Value && _largeMap != null && _playerRender != null)
                dl.AddCircle(WorldToMap(m.Pos), 4f, def.Safe ? zoneCol : col, 12, 2f);
        }
    }

    // ---- filled "do not stand here" areas (Settings.FillZones) ----
    private static void FillQuad(ImDrawListPtr dl, Camera camera, Vector3N a, Vector3N b, Vector3N c, Vector3N d, uint col)
    {
        var sa = camera.WorldToScreen(a); var sb = camera.WorldToScreen(b); var sc = camera.WorldToScreen(c); var sd = camera.WorldToScreen(d);
        if (sa != Vector2N.Zero && sb != Vector2N.Zero && sc != Vector2N.Zero && sd != Vector2N.Zero) dl.AddQuadFilled(sa, sb, sc, sd, col);
    }

    private void FillLine(ImDrawListPtr dl, Camera camera, Vector3N from, Vector3N to, float halfWidth)
    {
        if (!Settings.FillZones.Value || halfWidth <= 0) return;
        var a = MathF.Atan2(to.Y - from.Y, to.X - from.X);
        var side = new Vector3N(-MathF.Sin(a) * halfWidth, MathF.Cos(a) * halfWidth, 0);
        FillQuad(dl, camera, from + side, to + side, to - side, from - side, _zoneFill);
    }

    /// <summary>Slice of a disc or ring around centre; inner = 0 gives a full circle or cone.</summary>
    private void FillArc(ImDrawListPtr dl, Camera camera, Vector3N centre, float inner, float outer, float startRad, float spanRad)
    {
        if (!Settings.FillZones.Value) return;
        var col = _zoneFill;
        const int steps = 32;
        if (inner > 0)
        {
            for (int i = 0; i < steps; i++)
            {
                var a0 = startRad + spanRad * i / steps; var a1 = startRad + spanRad * (i + 1) / steps;
                var d0 = new Vector3N(MathF.Cos(a0), MathF.Sin(a0), 0); var d1 = new Vector3N(MathF.Cos(a1), MathF.Sin(a1), 0);
                FillQuad(dl, camera, centre + d0 * inner, centre + d0 * outer, centre + d1 * outer, centre + d1 * inner, col);
            }
            return;
        }
        // discs and cones are filled as one shape: separate slices show spokes where they meet
        var full = spanRad >= MathF.Tau - 0.01f;
        var parts = full || spanRad <= MathF.PI ? 1 : (int)MathF.Ceiling(spanRad / MathF.PI);   // each part must be convex
        for (int part = 0; part < parts; part++)
        {
            var points = new List<Vector2N>();
            if (!full) points.Add(camera.WorldToScreen(centre));
            for (int i = 0; i <= steps; i++)
            {
                if (full && i == steps) break;
                var a = startRad + spanRad * (part + (float)i / steps) / parts;
                points.Add(camera.WorldToScreen(centre + new Vector3N(MathF.Cos(a), MathF.Sin(a), 0) * outer));
            }
            if (points.Contains(Vector2N.Zero)) continue;
            foreach (var point in points) dl.PathLineTo(point);
            dl.PathFillConvex(col);
        }
    }

    private static void ZoneSegment(ImDrawListPtr dl, Camera camera, Vector3N a, Vector3N b, uint col, float thick)
    {
        var sa = camera.WorldToScreen(a); var sb = camera.WorldToScreen(b);
        if (sa != Vector2N.Zero && sb != Vector2N.Zero) dl.AddLine(sa, sb, col, thick);
    }

    private static void DrawZoneLine(ImDrawListPtr dl, Camera camera, Vector3N from, Vector3N to, float halfWidth, uint col, float thick)
    {
        var a = MathF.Atan2(to.Y - from.Y, to.X - from.X);
        var side = new Vector3N(-MathF.Sin(a) * halfWidth, MathF.Cos(a) * halfWidth, 0);
        ZoneSegment(dl, camera, from + side, to + side, col, thick);
        ZoneSegment(dl, camera, from - side, to - side, col, thick);
        ZoneSegment(dl, camera, from + side, from - side, col, thick);
        ZoneSegment(dl, camera, to + side, to - side, col, thick);
    }

    private static void DrawZoneCone(ImDrawListPtr dl, Camera camera, Vector3N from, Vector3N aim, float length, float angleDeg, uint col, float thick)
    {
        var mid = MathF.Atan2(aim.Y - from.Y, aim.X - from.X);
        var span = angleDeg * MathF.PI / 180f;
        var prev = from;
        for (int i = 0; i <= 12; i++)
        {
            var a = mid - span / 2f + span * i / 12f;
            var p = from + new Vector3N(MathF.Cos(a) * length, MathF.Sin(a) * length, 0);
            ZoneSegment(dl, camera, prev, p, col, thick);
            prev = p;
        }
        ZoneSegment(dl, camera, prev, from, col, thick);
    }
}

/// <summary>
/// A zone aimed at a ground point. No entity exists for it: the point is read from a monster's actor actions, e.g. Asinia "Delayed Blast"
/// (CurrentAction) or Geonor's wolf-form moonbeams (one DetachedActions entry per beam).
/// </summary>
public class GroundCircleDef
{
    /// <summary>Exact action Skill.Name.</summary>
    [JsonProperty("skill")] public string Skill { get; set; }
    /// <summary>"current" = Actor.CurrentAction (default); "detached" = every matching entry of Actor.DetachedActions; "entity" = every entity matching "path" (drawn while it exists); "projectile" = flight path of every projectile hanging off a matching DetachedActions entry (use shape "line").</summary>
    [JsonProperty("source")] public string Source { get; set; } = "current";
    /// <summary>"entity" source: path fragment of the zone entity.</summary>
    [JsonProperty("path")] public string Path { get; set; }
    /// <summary>Path fragment of the casting monster. Empty = the tracked bosses; set it when the caster is a helper or copy that is not tracked.</summary>
    [JsonProperty("caster")] public string Caster { get; set; }
    /// <summary>"circle" (default) and "ring" are centred on the point; "line", "cone" and "fan" start at the caster and aim at the point ("fan" = "count" rays spread evenly over "angle", the gaps are the safe spots).</summary>
    [JsonProperty("shape")] public string Shape { get; set; } = "circle";
    [JsonProperty("label")] public string Label { get; set; } = "";
    /// <summary>Grid units: circle/ring radius, cone length, line half width. One value per cast of a chain (first = first cast), the last is reused. Empty = Settings.DangerRadius.</summary>
    [JsonProperty("radii")] public List<float> Radii { get; set; } = new();
    /// <summary>"ring" shape: radius of the safe hole, grid units.</summary>
    [JsonProperty("innerRadius")] public float InnerRadius { get; set; }
    /// <summary>"line" shape: fixed length in grid units from the caster toward the point. 0 = the line ends at the point.</summary>
    [JsonProperty("length")] public float Length { get; set; }
    /// <summary>"line" shape: grid units between the caster and the start of the line; the length is kept.</summary>
    [JsonProperty("startAt")] public float StartAt { get; set; }
    /// <summary>Without facing: grid units added past the action's destination, along the caster's facing.</summary>
    [JsonProperty("pastAim")] public float PastAim { get; set; }
    /// <summary>"cone" shape: full opening angle in degrees.</summary>
    [JsonProperty("angle")] public float Angle { get; set; } = 60f;
    /// <summary>Seconds from first sighting until the damage (the white outline fills over this time).</summary>
    [JsonProperty("delay")] public float Delay { get; set; } = 1.5f;
    /// <summary>"current" source: a cast later than this after the previous one begins a new chain.</summary>
    [JsonProperty("chainGapSec")] public float ChainGapSec { get; set; } = 4f;
    /// <summary>"current" source, for casts that keep following the target: one zone per caster, moved while the same cast runs.</summary>
    /// <summary>"fan" shape: number of rays.</summary>
    [JsonProperty("count")] public int Count { get; set; } = 1;
    /// <summary>"fan" shape: ray angles in degrees relative to the aim, for patterns that are uneven or off-centre. Overrides count/angle.</summary>
    [JsonProperty("offsets")] public List<float> Offsets { get; set; } = new();
    /// <summary>"fan" shape: world units to raise the rays above the ground (0 = ground, where the feet are).</summary>
    [JsonProperty("height")] public float Height { get; set; }
    /// <summary>"fan" shape: use the flight height measured from this skill's real projectiles (needs a "projectile" entry for the same skill); "height" is used until one was seen.</summary>
    [JsonProperty("autoHeight")] public bool AutoHeight { get; set; }
    /// <summary>"fan" shape: grid units the rays start behind the caster's centre (away from the aim).</summary>
    [JsonProperty("originBack")] public float OriginBack { get; set; }
    /// <summary>"entity" source with shape "line": the lane starts at the entity (and moves with it) and points away from the boss, "length" long.</summary>
    [JsonProperty("awayFromBoss")] public bool AwayFromBoss { get; set; }
    /// <summary>With awayFromBoss: point away from the object whose path contains this instead of from the boss.</summary>
    [JsonProperty("awayFrom")] public string AwayFrom { get; set; }
    /// <summary>"entity" source, "line" shape: [x1, y1, x2, y2] grid offsets from the object, for a fixed area of the arena ("radii" = half width).</summary>
    [JsonProperty("span")] public List<float> Span { get; set; } = new();
    /// <summary>A place to stand, not to avoid: drawn in the soak colour.</summary>
    [JsonProperty("safe")] public bool Safe { get; set; }
    /// <summary>"entity" source: only objects currently playing this animation (the recording's "a" value).</summary>
    [JsonProperty("anim")] public string Anim { get; set; }
    /// <summary>Scanned and written to the recording, but not drawn.</summary>
    [JsonProperty("hidden")] public bool Hidden { get; set; }
    /// <summary>"entity" source: also require this fragment in the entity's visual (.ao) name, for effects that share one path.</summary>
    [JsonProperty("visual")] public string Visual { get; set; }
    /// <summary>"current"/"detached" source: the zone is kept within this many grid units of the caster, along the aim. 0 = no limit.</summary>
    [JsonProperty("maxRange")] public float MaxRange { get; set; }
    /// <summary>"cone" shape: start at the aim point instead of the caster, pointing onward (a hit made where a jump lands).</summary>
    [JsonProperty("atAim")] public bool AtAim { get; set; }
    /// <summary>Centre on the caster instead of the aim point; with latestOnly the zone follows the caster (a hit made at the end of a dash).</summary>
    [JsonProperty("onCaster")] public bool OnCaster { get; set; }
    /// <summary>With latestOnly: the cast has several animation stages, so an animation restart is not a new cast.</summary>
    [JsonProperty("oncePerCast")] public bool OncePerCast { get; set; }
    /// <summary>Stop drawing this many seconds after first sighting, for objects that outlive their hit. 0 = no limit.</summary>
    [JsonProperty("hideAfter")] public float HideAfter { get; set; }
    /// <summary>Start drawing only this many seconds after first sighting (later stages of a growing attack).</summary>
    [JsonProperty("showAfter")] public float ShowAfter { get; set; }
    /// <summary>"entity" source: animation id that means the object has gone off; it is no longer drawn.</summary>
    [JsonProperty("goneAnim")] public string GoneAnim { get; set; }
    /// <summary>"entity" source: objects first seen within this many seconds of an earlier one share its countdown.</summary>
    [JsonProperty("waveSec")] public float WaveSec { get; set; }
    /// <summary>"entity" source with "facing": seconds between repeats; shows a countdown to the next one.</summary>
    [JsonProperty("repeatSec")] public float RepeatSec { get; set; }
    /// <summary>Aim "length" grid units along the caster's facing instead of at the action's destination (for casts aimed at the caster itself).</summary>
    [JsonProperty("facing")] public bool Facing { get; set; }
    /// <summary>With facing: degrees added to the facing, 180 = behind the caster.</summary>
    [JsonProperty("facingOffset")] public float FacingOffset { get; set; }
    [JsonProperty("latestOnly")] public bool LatestOnly { get; set; }
    /// <summary>With latestOnly: the zone stays as long as the cast runs; "delay" only fills the outline.</summary>
    [JsonProperty("holdWhileCasting")] public bool HoldWhileCasting { get; set; }
    /// <summary>With latestOnly: animation progress (0..1) from which the aim is locked - the zone stops moving and is drawn highlighted. 0 = never.</summary>
    [JsonProperty("lockAt")] public float LockAt { get; set; }
    /// <summary>"current" source: draw nothing while the caster is still walking into range (the skill is already its current action then).</summary>
    [JsonProperty("ignoreWhileMoving")] public bool IgnoreWhileMoving { get; set; }
    /// <summary>Entity (path substring) that "lanes" are measured from.</summary>
    [JsonProperty("anchor")] public string Anchor { get; set; }
    /// <summary>"line" shape: fixed lanes as [endX, endY, startX, startY] offsets from "anchor"; the one whose end is the action's destination is drawn.</summary>
    [JsonProperty("lanes")] public List<float[]> Lanes { get; set; } = new();
    /// <summary>"entity" source: draw only while a boss is casting "skill".</summary>
    [JsonProperty("whileCasting")] public bool WhileCasting { get; set; }
    /// <summary>"entity" source, "line" shape: join the two matching objects instead of drawing on each.</summary>
    [JsonProperty("link")] public bool Link { get; set; }
    /// <summary>"entity" source: mark the holes in walls of matching objects ("circle" = each hole, "line" = a route through them).</summary>
    [JsonProperty("gaps")] public bool Gaps { get; set; }
    /// <summary>"entity" source: the zone moves with its object. With latestOnly casts: the zone's start moves with the caster.</summary>
    [JsonProperty("follow")] public bool Follow { get; set; }
    /// <summary>"entity" source: only objects that first appeared while a boss was casting one of these.</summary>
    [JsonProperty("bornDuring")] public List<string> BornDuring { get; set; } = new();
    /// <summary>"entity" source: skip objects that first appeared while a boss was casting one of these.</summary>
    [JsonProperty("notBornDuring")] public List<string> NotBornDuring { get; set; } = new();
    /// <summary>With whileCasting or holdWhileCasting: seconds the zone stays after the cast ends.</summary>
    [JsonProperty("lingerSec")] public float LingerSec { get; set; }
    /// <summary>"entity" source: skip objects that are dead (spent invisible monsters stay in the list).</summary>
    [JsonProperty("aliveOnly")] public bool AliveOnly { get; set; }
    /// <summary>"entity" source: only objects that currently have this buff.</summary>
    [JsonProperty("hasBuff")] public string HasBuff { get; set; }
    /// <summary>With latestOnly and hitAt: animation progress (0..1) at which the zone appears.</summary>
    [JsonProperty("showFrom")] public float ShowFrom { get; set; }
    /// <summary>With latestOnly: animation progress of the hit; the zone fills up to it and "delay" is ignored. 0 = fill by "delay".</summary>
    [JsonProperty("hitAt")] public float HitAt { get; set; }
    /// <summary>With latestOnly: animation progress after which the zone is no longer drawn. 0 = never.</summary>
    [JsonProperty("hideAt")] public float HideAt { get; set; }
    /// <summary>"entity" source, "line" shape: from the boss to each matching object.</summary>
    [JsonProperty("fromBoss")] public bool FromBoss { get; set; }
    /// <summary>"entity" source: only while this StateMachine state of the object is above 0 (an armed crystal).</summary>
    [JsonProperty("hasState")] public string HasState { get; set; }
    /// <summary>"entity" source: draw at the player's height, for objects whose own height is not the floor.</summary>
    [JsonProperty("playerHeight")] public bool PlayerHeight { get; set; }
    /// <summary>"current" source: draw at the floor height of the aimed spot instead of the player's height.</summary>
    [JsonProperty("groundHeight")] public bool GroundHeight { get; set; }
    /// <summary>"current" source: world units to lower (positive) or raise the drawing, to line it up with the effect.</summary>
    [JsonProperty("zOffset")] public float ZOffset { get; set; }
    /// <summary>With latestOnly and follow: degrees the zone turns clockwise over the whole cast animation, for attacks whose turning the caster's facing does not show.</summary>
    [JsonProperty("spin")] public float Spin { get; set; }
    /// <summary>With spin: animation progress at which the turning starts.</summary>
    [JsonProperty("spinFrom")] public float SpinFrom { get; set; }
    /// <summary>false = sizes and delay are placeholders, not measured.</summary>
    [JsonProperty("measured")] public bool Measured { get; set; }
    [JsonProperty("note")] public string Note { get; set; }
}
