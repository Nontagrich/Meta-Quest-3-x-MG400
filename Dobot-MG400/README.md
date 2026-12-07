# Dobot-MG400 – CAD files

3D CAD models of the **Dobot MG400** desktop robot arm and of the **MG400 Training System (DT-BE-R-02-M)** station
it is mounted on. This folder contains geometry only: no code, no robot settings, no taught poses.
The arm is controlled by `../RobotControl/` (`robot_server.py`, `gem_picker.py`, `robot_config.json`).

![Training station](Training-Station/Station.png)

## Folder layout

```
Dobot-MG400/                          (57 files, ~66 MB)
├─ MG400-arm.stp                      Arm only, STEP (AP203). Exported from Creo Parametric, 2024-07-26. 13 parts, 12 solids. ~7.6 MB
├─ MG400-arm-SolidWorks2014.zip       Same arm as SolidWorks 2014 files (zip of SolidWorks2014/ + __MACOSX junk). ~7.0 MB
├─ SolidWorks2014/                    Arm only, SolidWorks 2014
│   ├─ mg400-solidworks_asm.SLDASM    Arm assembly (open this)
│   ├─ J2_J3_1.sldprt, J4_MOTOR_1.sldprt
│   └─ 220xxxxxxx_*.sldprt            11 Dobot part-number parts (base, links, covers…)
└─ Training-Station/                  Whole station (arm + table + modules)
    ├─ MG400-Training-Station.SLDASM  Station assembly – SolidWorks 2024 or newer
    ├─ MG400-Training-Station.step    Whole station in ONE file, STEP AP214 (SolidWorks 2024 export). 203 solids. ~18.8 MB
    ├─ MG400-Training-Station-SolidWorks.zip   Zip of the station assembly + all sub-folders (38 files). ~12.8 MB
    ├─ Station.png                    Render of the station
    ├─ README.md                      Original notes (Thai): sources, layout, sizes
    ├─ MG400/                         The arm parts again (same 14 names as SolidWorks2014/, re-saved: files differ)
    ├─ Custom/Part1.SLDPRT            Gripper plate from the supplied file (3 mm, 4 holes on a 30 mm circle)
    ├─ Modules/                       12 station modules, modelled from sketches + Extrude
    └─ Workpieces/                    9 workpieces (R = row from top, C = column from left)
```

## Which file to open

| Goal | File |
|---|---|
| Arm only, SolidWorks | `SolidWorks2014/mg400-solidworks_asm.SLDASM` |
| Arm only, any CAD (Fusion, FreeCAD, Creo, Inventor…) | `MG400-arm.stp` |
| Whole station, SolidWorks 2024+ | `Training-Station/MG400-Training-Station.SLDASM` (keep `MG400/`, `Modules/`, `Custom/`, `Workpieces/` next to it) |
| Whole station, any CAD | `Training-Station/MG400-Training-Station.step` |
| Unity | Unity cannot import STEP or SolidWorks files. Convert first (e.g. FreeCAD / Blender + CAD importer → FBX or OBJ, millimetres → metres = scale 0.001, Z-up → Y-up), then decimate for Quest. |

## Station modules (`Training-Station/Modules`)

| Part | What it is |
|---|---|
| Base-Frame | Slotted aluminium table frame (900 × 600, side lugs → 960 wide) |
| Belt-Conveyor | Belt conveyor, 543 × 55 mm (driven by DO2 in `RobotControl`) |
| Workpiece-Tray | 12-position tray frame, 180 × 120 × 140 mm |
| Material-Feeder | Stacked feeder tube at the conveyor start |
| Pneumatic-Pump | Black vacuum pump box, 160 × 140 × 50 mm |
| Vacuum-Tool | Suction cup tool on the J4 wrist |
| MG400-End-Flange | J4 end flange (ref: Pololu MG400 flange CAD) |
| Equipment-Cover | Transparent cover / guard |
| Vision-Stand | Pole + arm for a camera |
| Operator-Buttons | Start / stop / reset + E-STOP panel |
| Signal-Tower | Red / yellow / green tower light |
| Tool-Case | Tool case at the side |

In the assembly the modules are **Fixed**; right-click → **Float** to move one. The flange, gripper plate and suction
cup are fixed to the J4 wrist with a Lock mate.

## Workpieces (`Training-Station/Workpieces`)

| Row (as in the photo) | Left | Middle | Right |
|---|---|---|---|
| 1 | Round blue | Round blue | Round red |
| 2 | Round green | Round green | empty |
| 3 | Square blue | Square blue | Square red |
| 4 | Square green | empty | empty |

To lift a workpiece out of its pocket: select it, then **Assembly → Move Component → Free Drag**.

## Key dimensions (mm)

| Item | Size |
|---|---|
| Station envelope W × D × H | 960 × 600 × 706 |
| Frame (installation guide) | 900 × 600 |
| Conveyor L × W | 543 × 55 |
| Tray frame (12 positions) | 180 × 120 × 140 |
| MG400 base | 190 × 190 |
| Pump box | 160 × 140 × 50 |

Seen from the operator-button side, the arm stands to the **left of the black pump box**.

## Accuracy – read before using for real coordinates

- The **arm** parts are Dobot's own CAD (Dobot part numbers `2204…`/`2205…`/`2206…`, joints `J2_J3`, `J4_MOTOR`).
- The **station modules** are re-modelled from photos and the installation drawing. Table height, slot profile,
  side lugs, suction-cup shape, feeder details and module positions are **estimated**. Measure the real station
  before drilling, making parts or using these positions as robot coordinates. The taught poses in
  `../RobotControl/robot_config.json` are the source of truth for the robot.

## Notes

- The arm parts exist twice (`SolidWorks2014/` and `Training-Station/MG400/`). The file names match but the contents
  differ (the station copies were re-saved by a newer SolidWorks). Keep the copy that sits next to each assembly.
- Both `.zip` files only repeat files that are already unzipped here. Both also contain `__MACOSX/` resource-fork
  junk, which is safe to ignore.
- The folder is not in git yet (untracked, ~66 MB). Before committing, think about Git LFS or leaving out the zips
  and the duplicate arm folder; GitHub warns above 50 MB per file and blocks above 100 MB.

## Sources

- Station specs (Dobot): https://th.dobot-robots.com/ecosystem/accessories/697.html
- Installation guide and layout (Fig. 3.1): https://digioptima.eu/wp-content/uploads/2023/10/1-MG400-Training-System-Installation-Guide.pdf#page=9
- MG400 end flange CAD: https://www.pololu.com/file/0J2076/MG400_End_Flange_3D.stp
