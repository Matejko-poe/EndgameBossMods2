using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Newtonsoft.Json;

namespace EndgameBossMods2;

/// <summary>
/// Fire-and-forget fight recorder. The game thread only enqueues objects; a background thread serialises
/// and writes them (no frame hitches, flushed every line so a crash/disconnect loses nothing).
/// Output: Recordings/{encounter}[_UBER]_{time}.jsonl   (one {t,type,d} object per line)
///         Recordings/{encounter}[_UBER]_{time}.summary.json  (auto-analysis written when the area is left)
/// Event types: area, snap (periodic full state), skill, hp, attackable, spawn, despawn, buff+/-, bossbuff+/-, mark.
/// </summary>
public sealed class Recorder : IDisposable
{
    private readonly Stopwatch _clock = new();

    /// <summary>Game paused: recording time stands still.</summary>
    public void SetPaused(bool paused)
    {
        if (!IsOpen) return;
        if (paused) _clock.Stop(); else _clock.Start();
    }
    private BlockingCollection<(double T, string Type, object Data)> _queue;
    private Thread _thread;
    private StreamWriter _w;
    private string _summaryPath;
    private string _encounter = "";
    private bool _uber;

    public bool IsOpen { get; private set; }
    public string FilePath { get; private set; }
    public double T => _clock.Elapsed.TotalSeconds;

    // ---- aggregates for the auto summary (touched only from the game thread) ----
    private readonly Dictionary<string, List<(double T, float Hp, double Dist)>> _skillCasts = new();
    private readonly Dictionary<string, (int Count, double LifeSum, double LifeMax)> _spawnAgg = new();
    private readonly List<(double T, string Boss, bool Attackable, float Hp)> _attackToggles = new();
    private readonly Dictionary<string, (double First, double Last)> _bossBuffSpans = new();
    private readonly Dictionary<string, double> _bossBuffOpen = new();
    private readonly List<(double T, string Boss, float Hp)> _hpTimeline = new();
    private double _firstBossT = -1, _lastBossT = -1;

    public void Open(string dir, string encounterId, string areaId, int level, bool uber)
    {
        Close();
        try
        {
            Directory.CreateDirectory(dir);
            var stem = $"{encounterId}{(uber ? "_UBER" : "")}_{DateTime.Now:yyyyMMdd_HHmmss}";
            FilePath = Path.Combine(dir, stem + ".jsonl");
            _summaryPath = Path.Combine(dir, stem + ".summary.json");
            _w = new StreamWriter(new FileStream(FilePath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
            _queue = new BlockingCollection<(double, string, object)>(new ConcurrentQueue<(double, string, object)>());
            _thread = new Thread(WriterLoop) { IsBackground = true, Name = "EndgameBossMods.Recorder" };
            _thread.Start();
            _encounter = encounterId; _uber = uber;
            _skillCasts.Clear(); _spawnAgg.Clear(); _attackToggles.Clear(); _bossBuffSpans.Clear();
            _bossBuffOpen.Clear(); _hpTimeline.Clear(); _firstBossT = _lastBossT = -1;
            _clock.Restart();
            IsOpen = true;
            Write("area", new { areaId, level, uber, encounter = encounterId });
        }
        catch { IsOpen = false; }
    }

    private void WriterLoop()
    {
        try
        {
            foreach (var (t, type, data) in _queue.GetConsumingEnumerable())
            {
                try { _w.WriteLine(JsonConvert.SerializeObject(new { t = Math.Round(t, 3), type, d = data })); }
                catch { }
            }
        }
        catch { }
    }

    public void Write(string type, object data)
    {
        if (!IsOpen) return;
        try { _queue.Add((T, type, data)); } catch { }
    }

    // ---- aggregate hooks (called by the plugin next to Write) ----
    public void NoteSkill(string boss, string skill, float hp, double dist)
    {
        var key = $"{boss}:{skill}";
        if (!_skillCasts.TryGetValue(key, out var l)) _skillCasts[key] = l = new();
        l.Add((T, hp, dist));
    }

    public void NoteSpawn(string path) { _spawnAgg.TryGetValue(path, out var a); _spawnAgg[path] = (a.Count + 1, a.LifeSum, a.LifeMax); }

    public void NoteDespawn(string path, double life)
    {
        _spawnAgg.TryGetValue(path, out var a);
        _spawnAgg[path] = (a.Count, a.LifeSum + life, Math.Max(a.LifeMax, life));
    }

    public void NoteAttackable(string boss, bool attackable, float hp) => _attackToggles.Add((T, boss, attackable, hp));

    public void NoteBossBuff(string boss, string buff, bool added)
    {
        var k = $"{boss}:{buff}";
        if (added) _bossBuffOpen[k] = T;
        else if (_bossBuffOpen.Remove(k, out var start))
        {
            _bossBuffSpans.TryGetValue(k, out var s);
            // keep first start / longest-ish end for a quick idea of how long it lasts
            _bossBuffSpans[k] = (s.First == 0 ? T - start : Math.Max(s.First, T - start), T);
        }
    }

    public void NoteHp(string boss, float hpPct) { _hpTimeline.Add((T, boss, hpPct)); }

    public void NoteBossSeen() { if (_firstBossT < 0) _firstBossT = T; _lastBossT = T; }

    public void Close()
    {
        if (!IsOpen) return;
        IsOpen = false;
        try
        {
            WriteSummary();
            _queue.CompleteAdding();
            _thread.Join(2000);
            _w.Dispose();
        }
        catch { }
        _clock.Stop();
    }

    private void WriteSummary()
    {
        var skills = _skillCasts.Select(kv =>
        {
            var times = kv.Value.Select(c => c.T).OrderBy(x => x).ToList();
            var gaps = times.Zip(times.Skip(1), (a, b) => b - a).ToList();
            return new
            {
                skill = kv.Key,
                casts = times.Count,
                firstT = Math.Round(times.First(), 1),
                firstHpPct = Math.Round(kv.Value.First().Hp * 100, 1),
                avgGapSec = gaps.Count > 0 ? Math.Round(gaps.Average(), 2) : (double?)null,
                minGapSec = gaps.Count > 0 ? Math.Round(gaps.Min(), 2) : (double?)null,
                maxGapSec = gaps.Count > 0 ? Math.Round(gaps.Max(), 2) : (double?)null,
                avgDistToPlayer = Math.Round(kv.Value.Average(c => c.Dist), 1),
                castTimesSec = times.Select(x => Math.Round(x, 1)).ToList(),
                castHpPct = kv.Value.Select(c => Math.Round(c.Hp * 100, 1)).ToList()
            };
        }).OrderBy(x => x.firstT).ToList();

        // what usually follows what (boss skill sequence), independent of kill speed
        var seq = _skillCasts.SelectMany(kv => kv.Value.Select(c => (c.T, Key: kv.Key))).OrderBy(x => x.T).ToList();
        var trans = new Dictionary<string, Dictionary<string, int>>();
        for (int i = 0; i + 1 < seq.Count; i++)
        {
            if (!trans.TryGetValue(seq[i].Key, out var d)) trans[seq[i].Key] = d = new();
            d[seq[i + 1].Key] = d.GetValueOrDefault(seq[i + 1].Key) + 1;
        }

        var summary = new
        {
            encounter = _encounter, uber = _uber,
            fightDurationSec = _firstBossT >= 0 ? Math.Round(_lastBossT - _firstBossT, 1) : (double?)null,
            skills,
            nextSkillAfter = trans,
            attackableToggles = _attackToggles.Select(a => new { t = Math.Round(a.T, 1), a.Boss, a.Attackable, hpPct = Math.Round(a.Hp * 100, 1) }),
            spawnedPaths = _spawnAgg.OrderByDescending(kv => kv.Value.Count).Select(kv => new
            {
                path = kv.Key, count = kv.Value.Count,
                avgLifeSec = kv.Value.LifeSum > 0 ? Math.Round(kv.Value.LifeSum / kv.Value.Count, 1) : (double?)null,
                maxLifeSec = Math.Round(kv.Value.LifeMax, 1)
            }),
            bossBuffDurations = _bossBuffSpans.Select(kv => new { buff = kv.Key, maxDurationSec = Math.Round(kv.Value.First, 1) }),
            hpMilestones = _hpTimeline.GroupBy(h => h.Boss).ToDictionary(g => g.Key,
                g => g.Select(h => new { t = Math.Round(h.T, 1), hpPct = Math.Round(h.Hp, 1) }).ToList())
        };
        File.WriteAllText(_summaryPath, JsonConvert.SerializeObject(summary, Formatting.Indented));
    }

    public void Dispose() => Close();
}
