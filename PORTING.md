# Porting notes: ExileApi (PoE 1) -> ExileCore2 (PoE 2)

Verified by compiling against the ExileCore2 build shipped with the PoE 2 HUD (.NET 10, `net10.0-windows`; the official template still says net8.0 - the HUD itself runs on .NET 10).

| PoE 1 (ExileCore) | PoE 2 (ExileCore2) |
|---|---|
| `using ExileCore...` | `using ExileCore2...` |
| `GameOffsets.dll` | `GameOffsets2.dll` |
| `Entity.PosNum`, `Entity.GridPosNum` | `Entity.Pos` (Vector3), `Entity.GridPos` (Vector2) |
| `override Job Tick()` (return null) | `override void Tick()` |
| `SharpDX.Color` in settings / `ColorNode` | `System.Drawing.Color` |
| `SharpDX.RectangleF` | `ExileCore2.Shared.RectangleF` |
| `RectangleF.Center.ToVector2Num()` | `.Center` is already `System.Numerics.Vector2` |
| csproj refs `ExileCore`, `exapiPackage` | `ExileCore2`, `exilecore2Package` |

Compiles with 0 errors. **Not run in game yet**: component availability (Actor/animation/skill names, StateMachine, Buffs names, Positioned.TravelTarget) and area ids must be confirmed by the first recordings.

## "What's an AI Bridge?"
The bridge plugin (ExileApi) is written against `ExileCore`, so it does not load in the PoE 2 HUD as is. A trial compile against ExileCore2 gave ~70 errors, almost all of the same mechanical kind (`PosNum`/`GridPosNum`/`BoundsNum`/`BeamStartNum` renames, SharpDX types, a few missing UI element properties such as MapDeviceWindow). A port looks feasible but is not done and untested.
