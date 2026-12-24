# SMP Hair Auto

Adds SMP physics (FSMP / hdtSMP64) to every non-SMP hair installed in Skyrim Special Edition, on the user's own PC. It
reads the installed mods (never changes them) and writes one output mod: rigged hair meshes, their SMP XMLs, a
head-and-neck collider, a BodySlide body-collider set and a small regular (not ESL-flagged) plugin that attaches the colliders to the hair. Named NPCs
who wear a converted hair get the physics and colliders too: the converter patches their baked FaceGen files into the output mod,
no Creation Kit needed.

User documentation: [docs/README-user.txt](docs/README-user.txt) (the README shipped with the release).

## HIMBO and UBE (new, untested)

- **HIMBO:** male hair collides with a male body collider. Convert, build the BodySlide group
  "SMP Hair Auto - Collisions (HIMBO)", then convert again.
- **UBE:** build UBE's own "KS Hairdos SMP - Collision 1" and "2 (UBE 2.0)" sets in BodySlide, then convert. No UBE file is
  included.

Details, and what to attach when reporting a problem, are in the [user README](docs/README-user.txt).

## 1.5.1

SMP XMLs keep their author's order, with only the hair shapes moved to the end (1.5.0 lost named and trailing defaults, so NPC hair could fall). First-run and update fixes: the window checks that its files are present and the same version before every job, the converter reports a bad option or a missing list file instead of exiting silently, a missing data folder or older settings file is handled, choosing a data folder that already has settings loads them instead of overwriting them, the data folder choice falls back to `%APPDATA%\SMPHairAuto` when the tool's folder cannot be written, and hair lists go through the Windows temp folder. Also fixes the degree sign in the log and the wigs tooltip. See "Updating from an earlier version" in the [user README](docs/README-user.txt).

## 1.5.0

Baked (facegen-only) hairs are cut into real hair NIFs, NPCs on a race-default or already-SMP hair are face-patched, Vortex setups read plugins.txt, every SMP XML comes from one writer (bones before shapes), a live status bar with a silence warning and a 10-minute per-hair timeout, a two-click Cancel, right-click Convert/Revert, and a dark theme with a new icon. See the [user README](docs/README-user.txt).

## Projects

| Folder | What |
|---|---|
| `smp-hair-tool/` | The converter (console): scan, convert, inspect. .NET 10. |
| `gui/` | `SMPHairAuto.exe`, the WPF window that drives the converter. |
| `smp-hair-tool.Tests/` | xUnit tests. The `HairCheckTests` need local fixtures (`test-fixtures/inspect-old`, converted KS meshes that are never committed) and are reported as skipped without them. |
| `BodySlide/` | The body-collider set (slider sets, groups, shape data), female shapes derived from KS Hairdos SMP's collision bodies, included with ousnius's permission under its own names; male shapes derived from the HIMBO body, included with Kreiste's permission (see [NOTICE.txt](NOTICE.txt)). |
| `tools/collider-gen/` | Makes a collider set for a body from its BodySlide set (used for HIMBO). |
| `tools/check-release.ps1` | Fails when a folder, .zip or .7z contains anything that must not be distributed (hair NIFs, fixtures, reports, build output). |

## Build

Requires the .NET 10 SDK on Windows.

```powershell
dotnet test smp-hair-tool.Tests
dotnet publish smp-hair-tool/smp-hair-tool.csproj -c Release -r win-x64 --self-contained true -o "out/SMP Hair Auto"
dotnet publish gui/SMPHairAuto.csproj -c Release -r win-x64 --self-contained true -o "out/SMP Hair Auto"
```

Then copy `docs/README-user.txt` (as `README.txt`), `LICENSE` (as `LICENSE.txt`) and `NOTICE.txt` into the folder, zip it,
and run `tools/check-release.ps1 -Path <zip>`.

## About AI

SMP Hair Auto was built with the help of AI (Claude, by Anthropic). I designed the tool, set its rules, and tested every change in game.

I don't need AI to write code, and I have been writing code for years. AI helps me understand what's needed and get it done faster, so more of my time goes to testing and support.

The converter itself is ordinary code. No AI runs inside it. The full source is public on GitHub. It writes only to its own output mod and never changes your other mods, and apart from the body collider shapes credited in NOTICE.txt it redistributes no other mod's assets.

## License

GNU General Public License v3 (see [LICENSE](LICENSE)); third-party notices in [NOTICE.txt](NOTICE.txt). Uses
[nifly](https://github.com/ousnius/nifly) (ousnius) and [NiflySharp](https://github.com/SteveTownsend/niflyswig)
(Steve Townsend), both GPL v3. No KS Hairdos hair assets are included, and none may be added to this repository.
