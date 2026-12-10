using ExileCore2.Shared.Interfaces;
using ExileCore2.Shared.Nodes;
using System.Drawing;
using System.Windows.Forms;

namespace EndgameBossMods2;

public class EndgameBossModsSettings : ISettings
{
    public ToggleNode Enable { get; set; } = new(true);

    // Overlay
    public ToggleNode ShowBars { get; set; } = new(true);
    public RangeNode<float> BarWidth { get; set; } = new(420f, 150f, 900f);
    public RangeNode<float> BarHeight { get; set; } = new(30f, 14f, 70f);
    /// <summary>Position of the timer bars (fraction of the game window; independent of the title/alert position).</summary>
    public RangeNode<float> BarsX { get; set; } = new(0.5f, 0f, 1f);
    public RangeNode<float> BarsY { get; set; } = new(0.20f, 0f, 1f);
    /// <summary>While this plugin window is open sample bars are drawn so you can place/size them.</summary>
    public ToggleNode PreviewBars { get; set; } = new(true);
    /// <summary>Hotkey that starts/stops the TEST indicators (like /dbm test): a looping fake fight with title, ATTACK line, centre alert and timer bars.</summary>
    public HotkeyNodeV2 TestKey { get; set; } = new HotkeyNodeV2(Keys.F10);
    /// <summary>JSON: per encounter display switches (edited in the plugin window).</summary>
    public TextNode EncounterOptions { get; set; } = new("{}");
    public RangeNode<int> MaxBars { get; set; } = new(8, 3, 15);
    public RangeNode<float> CalloutScale { get; set; } = new(2.2f, 1f, 4f);
    /// <summary>Position of the big centre alert (the flashing banner): fraction of the screen width / height.</summary>
    public RangeNode<float> CalloutX { get; set; } = new(0.5f, 0f, 1f);
    public RangeNode<float> CalloutY { get; set; } = new(0.32f, 0f, 1f);
    public ToggleNode ShowTimers { get; set; } = new(true);
    /// <summary>Hide "next cast" cooldown bars of skills whose timing was measured as random (or not measured yet): only reliable timers are shown.</summary>
    public ToggleNode HideUncertainTimers { get; set; } = new(true);
    public ToggleNode ShowCallouts { get; set; } = new(true);
    public ToggleNode ShowPhaseInfo { get; set; } = new(true);
    public ToggleNode ShowUpcoming { get; set; } = new(true);
    public ToggleNode ShowAllUpcoming { get; set; } = new(true);
    public RangeNode<float> HudX { get; set; } = new(0.5f, 0f, 1f);
    public RangeNode<float> HudY { get; set; } = new(0.12f, 0f, 1f);

    // Guide lines (Where-Is-Cursor style)
    public ToggleNode LineToBoss { get; set; } = new(true);
    public ToggleNode LineToSoak { get; set; } = new(true);
    public ToggleNode DrawDanger { get; set; } = new(true);
    public RangeNode<float> DangerRadius { get; set; } = new(12f, 3f, 40f);
    /// <summary>Fill every "do not stand here" zone, in the world.</summary>
    public ToggleNode FillZones { get; set; } = new(true);
    public ColorNode ZoneFillColor { get; set; } = Color.FromArgb(60, 255, 0, 0);
    public ToggleNode ZoneLabels { get; set; } = new(true);
    public ColorNode DangerColor { get; set; } = Color.FromArgb(200, 255, 0, 255);
    public ToggleNode DrawInWorld { get; set; } = new(true);
    public ToggleNode DrawOnMap { get; set; } = new(true);
    public ColorNode BossLineColor { get; set; } = Color.FromArgb(200, 255, 60, 60);
    public ColorNode AttackLineColor { get; set; } = Color.FromArgb(230, 60, 255, 60);
    public ColorNode SoakLineColor { get; set; } = Color.FromArgb(220, 60, 255, 120);
    public RangeNode<float> LineThickness { get; set; } = new(3f, 1f, 8f);

    // Recorder (used during the live walkthrough to MEASURE what each boss does)
    public ToggleNode RecorderEnable { get; set; } = new(true);
    public HotkeyNodeV2 MarkKey { get; set; } = new HotkeyNodeV2(Keys.F8);
    public ToggleNode RecordPlayerBuffs { get; set; } = new(true);
    public ToggleNode RecordGroundObjects { get; set; } = new(true);
    public RangeNode<float> GroundObjectMaxDistance { get; set; } = new(334f, 20f, 400f);
    /// <summary>Full-state sample period (default 33 ms = about one game server tick; 20 ms is the minimum and is limited by your frame rate); the file is written on a background thread.</summary>
    public RangeNode<int> SnapshotIntervalMs { get; set; } = new(33, 20, 1000);
    /// <summary>Slow sample period used until a boss is near/damaged/casting (map clearing, walking to the boss).</summary>
    public RangeNode<int> PreFightIntervalMs { get; set; } = new(1000, 250, 5000);
    /// <summary>Grid distance to a boss at which fast recording starts.</summary>
    public RangeNode<float> EngageDistance { get; set; } = new(333f, 30f, 400f);
    public RangeNode<float> SnapshotRadius { get; set; } = new(332f, 30f, 400f);
    public RangeNode<int> MaxSnapshotObjects { get; set; } = new(600, 20, 600);
    // Encounter selection (GUI)
    /// <summary>"" = auto-detect from area id. Otherwise treat every area as this encounter.</summary>
    public TextNode ForceEncounterId { get; set; } = new("");
    /// <summary>0 = auto (area level / uber area id), 1 = normal, 2 = uber.</summary>
    public RangeNode<int> UberMode { get; set; } = new(0, 0, 2);
    /// <summary>Comma separated encounter ids that must NOT activate.</summary>
    public TextNode DisabledEncounters { get; set; } = new("");
    public TextNode ViewedEncounterId { get; set; } = new("");
    /// <summary>Encounter whose real timers/alerts the TEST mode and the settings preview play ("" = generic sample).</summary>
    public TextNode TestEncounterId { get; set; } = new("");
    public ToggleNode TestUber { get; set; } = new(false);
    /// <summary>Press when you walk into a boss / event / Delve architect: starts (or stops) recording in ANY area.</summary>
    public HotkeyNodeV2 ScanKey { get; set; } = new HotkeyNodeV2(Keys.F9);
    public RangeNode<float> ManualScanRareRadius { get; set; } = new(80f, 20f, 250f);
    /// <summary>Arm the recorder in every area that is not in the database; it starts when a unique monster appears.</summary>
    public ToggleNode AutoScanUnknown { get; set; } = new(true);
    /// <summary>Also treat any hostile monster whose metadata path contains "Boss" as a boss while auto scanning.</summary>
    public ToggleNode AutoScanBossPaths { get; set; } = new(true);
    /// <summary>Start fast (100 ms) recording the moment any unique/boss is loaded, regardless of distance.</summary>
    public ToggleNode EngageOnSight { get; set; } = new(true);
    /// <summary>Show an on-screen warning (tag + readable skill name) for boss skills that are not in the database.</summary>
    public ToggleNode WarnUnknownSkills { get; set; } = new(true);
    /// <summary>Grey demo bars "earliest next: skill" from wiki cooldowns (lower bounds, not measured timers).</summary>
    public ToggleNode ShowWikiTimers { get; set; } = new(true);
    /// <summary>Hide grey wiki bars shorter than this (short cooldowns only add noise).</summary>
    public RangeNode<int> WikiTimerMinSec { get; set; } = new(8, 0, 40);
    public ToggleNode DebugOverlay { get; set; } = new(false);
}
