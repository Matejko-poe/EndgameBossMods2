using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using ExileCore2;
using Vector4N = System.Numerics.Vector4;

namespace EndgameBossMods2;

/// <summary>
/// Settings window: pick an encounter, see everything the database knows about it (abilities, damage multipliers,
/// phases, hp triggers, monster ids), toggle Uber / per-encounter activation, force an encounter in the current area,
/// and see live data of the running fight.
/// </summary>
public partial class EndgameBossMods
{
    private int _viewIdx = -1;

    // Text that may contain '%' (hp thresholds, "50% less damage"...) must never go through printf-style ImGui.Text:
    // a stray "% x" reads garbage varargs and takes the whole HUD down. TextUnformatted is always safe.
    private static void T(string s) => ImGui.TextUnformatted(s ?? "");
    private static void TW(string s) { ImGui.PushTextWrapPos(0f); ImGui.TextUnformatted(s ?? ""); ImGui.PopTextWrapPos(); }
    private static void TC(Vector4N c, string s) { ImGui.PushStyleColor(ImGuiCol.Text, c); ImGui.TextUnformatted(s ?? ""); ImGui.PopStyleColor(); }
    private static void TD(string s) { ImGui.PushStyleColor(ImGuiCol.Text, new Vector4N(0.6f, 0.6f, 0.6f, 1f)); ImGui.TextUnformatted(s ?? ""); ImGui.PopStyleColor(); }
    private static void BT(string s) { ImGui.Bullet(); ImGui.SameLine(); ImGui.TextUnformatted(s ?? ""); }


    public override void DrawSettings()
    {
        // Own layout instead of the automatic one: every group of settings is a coloured, collapsible section.
        try { DrawSectionedSettings(); }
        catch (Exception ex) { LogError($"[EndgameBossMods2] settings GUI (sections): {ex.Message}"); }
        try { DrawEncounterGui(); }
        catch (Exception ex) { LogError($"[EndgameBossMods2] settings GUI: {ex.Message}"); }
    }

    // ---- small widgets bound to the setting nodes ----
    private static void Chk(string label, ExileCore2.Shared.Nodes.ToggleNode n) { var v = n.Value; if (ImGui.Checkbox(label, ref v)) n.Value = v; }
    private static void SlF(string label, ExileCore2.Shared.Nodes.RangeNode<float> n) { var v = n.Value; if (ImGui.SliderFloat(label, ref v, n.Min, n.Max)) n.Value = v; }
    private static void SlI(string label, ExileCore2.Shared.Nodes.RangeNode<int> n) { var v = n.Value; if (ImGui.SliderInt(label, ref v, n.Min, n.Max)) n.Value = v; }
    private static void Col(string label, ExileCore2.Shared.Nodes.ColorNode n)
    {
        var c = n.Value; var v = new Vector4N(c.R / 255f, c.G / 255f, c.B / 255f, c.A / 255f);
        if (ImGui.ColorEdit4(label, ref v)) n.Value = System.Drawing.Color.FromArgb((int)(v.W * 255), (int)(v.X * 255), (int)(v.Y * 255), (int)(v.Z * 255));
    }
    private static void Hot(string label, ExileCore2.Shared.Nodes.HotkeyNodeV2 n)
    {
        T(label); ImGui.SameLine();
        try { n.DrawPickerButton($"{n.Value}##hk_{label}"); } catch { T(n.Value.ToString()); }
    }

    /// <summary>Coloured collapsible section header. Returns true when the section is open.</summary>
    private static bool Section(string title, Vector4N color, bool defaultOpen = false)
    {
        ImGui.PushStyleColor(ImGuiCol.Header, new Vector4N(color.X * 0.55f, color.Y * 0.55f, color.Z * 0.55f, 0.85f));
        ImGui.PushStyleColor(ImGuiCol.HeaderHovered, new Vector4N(color.X * 0.75f, color.Y * 0.75f, color.Z * 0.75f, 0.95f));
        ImGui.PushStyleColor(ImGuiCol.HeaderActive, new Vector4N(color.X, color.Y, color.Z, 1f));
        var open = ImGui.CollapsingHeader(title, defaultOpen ? ImGuiTreeNodeFlags.DefaultOpen : ImGuiTreeNodeFlags.None);
        ImGui.PopStyleColor(3);
        return open;
    }


    // ---- logs: open folder / one ZIP file to send ----
    private volatile string _zipStatus = "";
    private volatile bool _zipBusy;

    private void OpenRecordingsFolder()
    {
        try
        {
            Directory.CreateDirectory(RecordingsDir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{RecordingsDir}\"") { UseShellExecute = true });
        }
        catch (Exception ex) { _zipStatus = "Could not open the folder: " + ex.Message; }
    }

    /// <summary>Packs the recordings into ONE zip in Recordings/exports (runs in the background; files being written are read with sharing).</summary>
    private void CreateLogsZip(bool full)
    {
        if (_zipBusy) return;
        _zipBusy = true; _zipStatus = "Creating ZIP ...";
        var dir = RecordingsDir;
        Task.Run(() =>
        {
            try
            {
                var exports = Path.Combine(dir, "exports");
                Directory.CreateDirectory(exports);
                var name = $"EndgameBossMods_{(full ? "full" : "summaries")}_{DateTime.Now:yyyyMMdd_HHmmss}.zip";
                var zipPath = Path.Combine(exports, name);
                var files = Directory.GetFiles(dir, full ? "*.*" : "*.summary.json", SearchOption.TopDirectoryOnly)
                                     .Where(f => f.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".summary.json", StringComparison.OrdinalIgnoreCase))
                                     .Where(f => full || f.EndsWith(".summary.json", StringComparison.OrdinalIgnoreCase))
                                     .ToList();
                if (files.Count == 0) { _zipStatus = "No recordings found in " + dir; return; }
                using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
                {
                    var n = 0;
                    foreach (var f in files)
                    {
                        _zipStatus = $"Creating ZIP ... {++n}/{files.Count}";
                        var entry = zip.CreateEntry(Path.GetFileName(f), CompressionLevel.Optimal);
                        using var es = entry.Open();
                        using var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        fs.CopyTo(es);
                    }
                }
                var mb = new FileInfo(zipPath).Length / 1048576.0;
                _zipStatus = $"ZIP ready: {name}  ({files.Count} files, {mb:F1} MB)  -> folder 'exports'";
                try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{zipPath}\"") { UseShellExecute = true }); } catch { }
            }
            catch (Exception ex) { _zipStatus = "ZIP failed: " + ex.Message; }
            finally { _zipBusy = false; }
        });
    }

    private void DrawSectionedSettings()
    {
        EnsureSettingNodes();
        MarkPreview();
        Chk("Enable plugin", Settings.Enable);
        if (ImGui.Button("Reload boss data (JSON)")) ReloadData();
        if (!string.IsNullOrEmpty(_reloadStatus)) TW(_reloadStatus);
        TD("Sections below: blue = what is shown, teal = where it is placed + TEST, green = lines, red = recording, orange = manual scan, grey = debug.");

        if (Section("1. DISPLAY - what is shown", new Vector4N(0.25f, 0.5f, 1f, 1f), true))
        {
            Chk("Timer bars", Settings.ShowBars);
            Chk("Timers (cooldown / cast / immunity)", Settings.ShowTimers);
            Chk("Hide uncertain timers (random skills / not measured)", Settings.HideUncertainTimers);
            TD("A 'Next: <skill>' bar counts down from the LAST cast of that skill to its measured gap. If the gap is random (e.g. Eater Dash 9-27s) the bar would lie, so it is hidden. Cast timers and alerts triggered by a real cast always stay.");
            Chk("Centre alerts (flashing banner)", Settings.ShowCallouts);
            Chk("Phase / stage info", Settings.ShowPhaseInfo);
            Chk("Upcoming hp-trigger bars", Settings.ShowUpcoming);
            Chk("... show all upcoming (not only the nearest)", Settings.ShowAllUpcoming);
            SlI("Max bars on screen", Settings.MaxBars);
            TD("Per-boss on/off of single elements: see 'Display for <boss>' in the Encounters section below.");
        }

        if (Section("2. LAYOUT + TEST - position, size, preview of a boss", new Vector4N(0.1f, 0.75f, 0.75f, 1f), true))
        {
            TC(new Vector4N(0.4f, 0.9f, 0.9f, 1f), "Timer bars");
            SlF("Bars X", Settings.BarsX); SlF("Bars Y", Settings.BarsY);
            SlF("Bar width", Settings.BarWidth); SlF("Bar height", Settings.BarHeight);
            TC(new Vector4N(0.4f, 0.9f, 0.9f, 1f), "Title / stage lines");
            SlF("Title X", Settings.HudX); SlF("Title Y", Settings.HudY);
            TC(new Vector4N(0.4f, 0.9f, 0.9f, 1f), "Centre alert (the flashing red/black/yellow banner)");
            SlF("Alert X", Settings.CalloutX); SlF("Alert Y", Settings.CalloutY); SlF("Alert size", Settings.CalloutScale);
            ImGui.Separator();
            TC(new Vector4N(0.4f, 0.9f, 0.9f, 1f), "TEST / PREVIEW (like /dbm test)");
            Chk("Show preview bars while this window is open", Settings.PreviewBars);
            var encsT = _db.Encounters;
            var items = new List<string> { "(generic sample)" };
            items.AddRange(encsT.Select(e => e.Name));
            var cur = Math.Max(0, encsT.FindIndex(e => e.Id == Settings.TestEncounterId.Value) + 1);
            if (ImGui.Combo("Preview / test boss", ref cur, items.ToArray(), items.Count))
                Settings.TestEncounterId.Value = cur == 0 ? "" : encsT[cur - 1].Id;
            Chk("... as UBER", Settings.TestUber);
            TD("Pick a boss: the preview and the test play that boss's REAL timers, alerts and stages (with your per-boss options).");
            if (ImGui.Button(_testMode ? "STOP test indicators" : "START test indicators (fake fight)")) ToggleTestMode();
            ImGui.SameLine(); Hot("hotkey", Settings.TestKey);
        }

        if (Section("3. LINES + MAP - guide lines to bosses / soak / danger", new Vector4N(0.2f, 0.8f, 0.3f, 1f)))
        {
            Chk("Line to boss", Settings.LineToBoss);
            Chk("Line to soak object (Eater spheres, Dread roses ...)", Settings.LineToSoak);
            Chk("Draw danger circles", Settings.DrawDanger);
            SlF("Danger radius", Settings.DangerRadius);
            Chk("Draw in the world", Settings.DrawInWorld);
            Chk("Draw on the map", Settings.DrawOnMap);
            SlF("Line thickness", Settings.LineThickness);
            Col("Boss line colour", Settings.BossLineColor);
            Col("Attack-now line colour", Settings.AttackLineColor);
            Col("Soak line colour", Settings.SoakLineColor);
            Col("Danger colour", Settings.DangerColor);
            Chk("Fill danger zones (places you don't want to be)", Settings.FillZones);
            Col("Zone fill colour (alpha = transparency)", Settings.ZoneFillColor);
            Chk("Show text labels on danger zones", Settings.ZoneLabels);
        }

        if (Section("4. RECORDING - measuring fights (files in Recordings/)", new Vector4N(0.9f, 0.25f, 0.25f, 1f)))
        {
            Chk("Recorder enabled", Settings.RecorderEnable);
            TD("Recording is independent of everything shown on screen: switch the debug overlay off, the recorder keeps working.");
            Chk("Record player buffs", Settings.RecordPlayerBuffs);
            Chk("Record ground objects", Settings.RecordGroundObjects);
            SlI("Snapshot interval (ms) while fighting", Settings.SnapshotIntervalMs);
            SlI("Snapshot interval (ms) before the fight", Settings.PreFightIntervalMs);
            SlF("Engage distance (starts fast recording)", Settings.EngageDistance);
            SlF("Snapshot radius", Settings.SnapshotRadius);
            SlF("Ground object max distance", Settings.GroundObjectMaxDistance);
            SlI("Max objects per snapshot", Settings.MaxSnapshotObjects);
            Hot("Mark hotkey (optional)", Settings.MarkKey);
            ImGui.Separator();
            TC(new Vector4N(1f, 0.55f, 0.55f, 1f), "Logs - one file to send");
            if (ImGui.Button("Open recordings folder")) OpenRecordingsFolder();
            ImGui.SameLine();
            if (ImGui.Button(_zipBusy ? "working ..." : "ZIP: summaries only (small)")) CreateLogsZip(false);
            ImGui.SameLine();
            if (ImGui.Button(_zipBusy ? "working ..." : "ZIP: everything (large)")) CreateLogsZip(true);
            if (!string.IsNullOrEmpty(_zipStatus)) TW(_zipStatus);
            TD("Summaries (.summary.json) are tens-hundreds of KB per fight and hold the casts, timings, hp thresholds and spawns - usually enough. 'Everything' adds the full 100 ms recordings (tens of MB each).");
        }

        if (Section("5. MANUAL SCAN - unknown bosses / events (Delve architects ...)", new Vector4N(1f, 0.6f, 0.15f, 1f)))
        {
            if (ImGui.Button(_manualScan ? "STOP boss scan" : "START boss scan (any area)")) ToggleManualScan();
            ImGui.SameLine(); Hot("hotkey", Settings.ScanKey);
            SlF("Rare monster radius (manual scan)", Settings.ManualScanRareRadius);
            TD("Known Delve bosses (Kurgal, Aul) attach by themselves - the scan is only for unknown bosses.");
        }

        if (Section("6. DEBUG - extra on-screen lines", new Vector4N(0.55f, 0.55f, 0.55f, 1f)))
        {
            Chk("Debug overlay (enc=..., rec=..., boss skill / hp lines)", Settings.DebugOverlay);
            TD("OFF = less clutter. The recorder is not affected.");
        }

        ImGui.Separator();
    }

    private void DrawEncounterGui()
    {
        EnsureSettingNodes();
        TC(new Vector4N(1f, 0.85f, 0.2f, 1f), "7. ENCOUNTERS - per boss data and display options");

        var encs = _db.Encounters;
        if (encs.Count == 0) { TW("Data/bosses.json not loaded."); return; }

        if (_viewIdx < 0)
            _viewIdx = Math.Max(0, encs.FindIndex(e => e.Id == Settings.ViewedEncounterId.Value));
        if (_viewIdx >= encs.Count) _viewIdx = 0;

        var names = encs.Select(e => e.Name).ToArray();
        if (ImGui.Combo("Boss / encounter", ref _viewIdx, names, names.Length))
            Settings.ViewedEncounterId.Value = encs[_viewIdx].Id;
        var enc = encs[_viewIdx];

        // ---- Uber / activation ----
        var mode = Settings.UberMode.Value;
        var uberAuto = mode == 0; var uberOn = mode == 2;
        if (ImGui.RadioButton("Uber: auto", uberAuto)) Settings.UberMode.Value = 0;
        ImGui.SameLine();
        if (ImGui.RadioButton("Normal", mode == 1)) Settings.UberMode.Value = 1;
        ImGui.SameLine();
        if (ImGui.RadioButton("Uber", uberOn)) Settings.UberMode.Value = 2;
        ImGui.SameLine();
        TD("(applies to the active fight)");

        var disabled = Settings.DisabledEncounters.Value.Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();
        var enabled = !disabled.Contains(enc.Id);
        if (ImGui.Checkbox($"Enable '{enc.Name}'", ref enabled))
        {
            if (enabled) disabled.Remove(enc.Id); else if (!disabled.Contains(enc.Id)) disabled.Add(enc.Id);
            Settings.DisabledEncounters.Value = string.Join(",", disabled);
        }

        var forced = Settings.ForceEncounterId.Value == enc.Id;
        if (ImGui.Checkbox("Force this encounter in ANY area (use if auto-detect fails)", ref forced))
            Settings.ForceEncounterId.Value = forced ? enc.Id : "";
        TD("Takes effect on the next area change.");

        // ---- what is drawn for THIS boss ----
        ImGui.Separator();
        TC(new Vector4N(1f, 0.85f, 0.2f, 1f), $"Display for '{enc.Name}'");
        void Opt2(string label, string token)
        {
            var on = Opt(enc.Id, token);
            if (ImGui.Checkbox(label + "##opt_" + token, ref on)) SetOpt(enc.Id, token, on);
        }
        Opt2("Timer bars", "bars"); ImGui.SameLine(); Opt2("Immune countdown", "immune"); ImGui.SameLine(); Opt2("HP trigger bars", "hp");
        Opt2("Centre alerts", "callouts"); ImGui.SameLine(); Opt2("Lines to boss", "lines"); ImGui.SameLine(); Opt2("Soak lines", "soak");
        Opt2("Danger circles", "danger"); ImGui.SameLine(); Opt2("Stage line", "stage"); ImGui.SameLine(); Opt2("Fight-start bar", "intro");
        if (enc.DangerPaths.Count > 0 || enc.DangerVisuals.Count > 0 || enc.TravelPaths.Count > 0)
        {
            TD("Danger objects (each can be hidden separately):");
            foreach (var dp in enc.DangerPaths.Concat(enc.DangerVisuals).Concat(enc.TravelPaths.Select(t => t.Path))) { ImGui.Indent(); Opt2(dp, "dpath:" + dp); ImGui.Unindent(); }
        }
        TD("Per ability: tab 'Abilities' -> column Show.");

        ImGui.Separator();
        var live = _enc?.Id == enc.Id;
        T($"Status: {(live ? $"ACTIVE{(_uber ? " (UBER)" : " (normal)")}" : "inactive")}   current area: {_areaId} (lvl {_areaLevel})");
        if (_rec.IsOpen) TW($"Recording: {_rec.FilePath}  [{_rec.T:F0}s]");

        if (!ImGui.BeginTabBar("##encTabs")) return;

        if (ImGui.BeginTabItem("Overview"))
        {
            TW($"Arena: {enc.Arena}");
            TW($"Area ids: {string.Join(", ", enc.AreaIds)}");
            if (enc.UberAreaIds.Count > 0) TW($"Uber area ids: {string.Join(", ", enc.UberAreaIds)}");
            if (enc.UberAreaLevel.HasValue) TW($"Uber when area level >= {enc.UberAreaLevel}");
            ImGui.Separator();
            T("Phases");
            foreach (var ph in enc.Phases)
                BT($"{ph.Name}   [{ph.Enter} -> {ph.Exit}]");
            if (enc.HpTriggers.Count > 0)
            {
                ImGui.Separator();
                T("HP triggers");
                foreach (var tr in enc.HpTriggers)
                    BT($"@{(tr.UberHp.HasValue ? $"{tr.Hp:F0}% (uber {tr.UberHp:F0}%)" : $"{tr.Hp:F0}%")}  {tr.What}");
            }
            ImGui.EndTabItem();
        }

        if (ImGui.BeginTabItem($"Abilities ({enc.Skills.Count})"))
        {
            var flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollY;
            if (ImGui.BeginTable("##skills", 7, flags, new System.Numerics.Vector2(0, 420)))
            {
                ImGui.TableSetupColumn("Show"); ImGui.TableSetupColumn("Ability"); ImGui.TableSetupColumn("Kind"); ImGui.TableSetupColumn("Voice line");
                ImGui.TableSetupColumn("CD / cast (s)"); ImGui.TableSetupColumn("Measured"); ImGui.TableSetupColumn("What to do" + (_uber ? " (uber note)" : ""));
                ImGui.TableHeadersRow();
                foreach (var sk in enc.Skills)
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    { var on = Opt(enc.Id, "skill:" + sk.Key); if (ImGui.Checkbox("##show_" + sk.Key, ref on)) SetOpt(enc.Id, "skill:" + sk.Key, on); }
                    ImGui.TableNextColumn(); TW(sk.Name ?? sk.Key);
                    ImGui.TableNextColumn(); T(sk.Kind ?? "");
                    ImGui.TableNextColumn(); TW(sk.Voice ?? "-");
                    ImGui.TableNextColumn(); T($"{(sk.CooldownSec?.ToString("F0") ?? "?")} / {(sk.CastSec?.ToString("F0") ?? "?")}  [{sk.Timing ?? "?"}/{sk.UberTiming ?? "?"}]");
                    ImGui.TableNextColumn(); T(sk.Measured ? "yes" : "no");
                    ImGui.TableNextColumn();
                    TW(sk.Instruction ?? "");
                    if (_uber && !string.IsNullOrEmpty(sk.Uber)) TC(new Vector4N(1f, 0.5f, 0.3f, 1f), "UBER: " + sk.Uber);
                    if (ImGui.IsItemHovered() && !string.IsNullOrEmpty(sk.SkillIdHint)) { ImGui.BeginTooltip(); ImGui.TextUnformatted($"skill id: {sk.SkillIdHint}"); ImGui.EndTooltip(); }
                }
                ImGui.EndTable();
            }
            ImGui.EndTabItem();
        }

        if (ImGui.BeginTabItem("Monsters / damage"))
        {
            if (_db.Monsters.TryGetValue(enc.Id, out var mons))
            {
                foreach (var m in mons)
                {
                    var dmg = m.DmgMult.HasValue ? $"dmg x{m.DmgMult:0.##}" : "dmg ?";
                    var hp = m.HpMult.HasValue ? $"life x{m.HpMult:0.##}" : "life ?";
                    if (ImGui.TreeNode($"{m.Meta}  -  {m.Role}  ({dmg}, {hp})###{m.Meta}"))
                    {
                        TW(string.Join(", ", m.Skills));
                        ImGui.TreePop();
                    }
                }
            }
            else TD("No monster data.");
            TD("Per-skill damage numbers: see BOSSES.md (wiki values; live measurement comes from the Recorder).");
            ImGui.EndTabItem();
        }

        if (ImGui.BeginTabItem("Live"))
        {
            if (!live) TD("This encounter is not active.");
            else
            {
                T($"Bosses tracked: {_bosses.Count}   focus: {(_attackNowLabel == "" ? "-" : _attackNowLabel)}   next: {(_attackNextLabel == "" ? "-" : _attackNextLabel)}");
                foreach (var b in _bossInfo)
                    BT($"{b.Boss.Substring(b.Boss.LastIndexOf('/') + 1)}  skill='{b.Skill}'  hp={b.Hp * 100:F0}%");
                ImGui.Separator();
                T("Skills seen this fight (known to DB):");
                foreach (var kv in _stats.Where(k => k.Value.Count > 0))
                {
                    var avg = kv.Value.Count > 1 ? $"{kv.Value.IntervalSum / (kv.Value.Count - 1):F1}s" : "-";
                    BT($"{kv.Key}: x{kv.Value.Count}, avg gap {avg}");
                }
            }
            ImGui.EndTabItem();
        }
        ImGui.EndTabBar();
    }
}
