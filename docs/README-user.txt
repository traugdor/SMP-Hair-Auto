SMP Hair Auto 1.5.1
===================

Adds SMP physics (FSMP / hdtSMP64) to every non-SMP hair you have installed, on your own PC. It reads your mods (never
changes them) and writes one output mod: converted hair meshes, their physics XMLs, a head-and-neck collider, the body
collider set for BodySlide and a small regular (not ESL-flagged) plugin, SMP Hair Auto.esp, that attaches the colliders to
the hair.

SMPHairAuto.exe is the window. It drives smp-hair-tool.exe, which does the scanning, converting and inspecting.
Keep everything in this folder together. Nothing else needs installing: the .NET runtime is included.

Updating from an earlier version
--------------------------------
Do not mix files from two versions: the window refuses to run if smp-hair-tool.exe and the window do not match.
SMPHairAuto.config.json, next to the exe, remembers where your data folder is. Keeping it saves you picking the folder again:
- delete everything in the old tool folder EXCEPT SMPHairAuto.config.json, then extract the new version there; or
- extract to a new, empty folder, copy SMPHairAuto.config.json into it, and point your MO2 or Vortex entry at the new
  SMPHairAuto.exe.
Without that file the tool asks for the data folder again. Pick the same one as before: its settings, Include / Exclude
moves and last scan are loaded, not overwritten.
After updating from 1.5.0: Patched NPC faces need to be made again: press Convert included once with Patch NPC faces on. If the Include list is empty, move one converted hair into it first.
Your data folder and your output mod are not part of the tool folder and stay as they are.

Requirements
------------
- Skyrim Special Edition / Anniversary Edition with SKSE64.
- Faster HDT-SMP (FSMP) or HDT-SMP (hdtSMP64): it does the physics in game.
- BodySlide and Outfit Studio: to build the body colliders for your body (and to fine-tune weights by hand if wanted).
- RaceMenu (recommended): to re-pick a hair on an existing character.
- Mod Organizer 2 (tested). Vortex is supported in principle but NOT tested yet (see Vortex below).

Mod Organizer 2
---------------
1. MO2 > Settings > Workarounds > Executables Blacklist: add  smp-hair-tool.exe  on a line of its own, OK.
   REQUIRED: without it SMP Hair Auto will not scan, convert or inspect, and tells you so. (Inside MO2's virtual file system
   long conversions can crash and files can land in the wrong mod; the converter reads your mods folder directly and does
   not need it.)
2. MO2 > Tools > Executables (the gears icon) > "+" > Add from file... > pick SMPHairAuto.exe in this folder.
   Title: SMP Hair Auto. Leave the arguments empty, leave "Start in" EMPTY, and leave "Create files in mod instead of
   overwrite" UNTICKED. Apply / OK.
3. Pick "SMP Hair Auto" in MO2's executable drop-down and press Run. The window finds your MO2 mods folder, profiles
   folder and profile by itself (also when the mods folder was moved to another drive) and shows one line:
   "Using MO2: <mods>, profile <name> -> output <mods>\SMP Hair Auto". Press "Change..." only to use another mods folder
   or profile. Under MO2 the output mod is always <mods>\SMP Hair Auto. You do not need to create it first (an empty mod
   you made in MO2 for it is fine too). If a different mod already uses that name, the window asks, then renames that
   mod to "SMP Hair Auto (old <date>)" and creates a fresh one: nothing is ever deleted or overwritten.
4. Press "Scan for new hairs" (the window also loads your last scan when it starts). It reads every hair in the profile's
   enabled mods, plus vanilla hair in the game's BSA archives.
   - Include (left) holds every hair to convert.
   - Exclude (right) holds hair already SMP from its own mod (locked), hair this tool already converted (move it back to
     re-convert), and hair-like objects that aren't head parts (armor hair).
   - Move hair between the lists with the buttons, a double-click or the right-click menu. Your moves are remembered;
     "Reset to defaults" forgets them.
5. Press "Convert included". Cancel: the first click finishes the current hair and stops; click again to stop at once. Either
   way what is done is kept. (Scan, Rewrite and Revert stop on the first click.)
   - "Use all CPU cores (parallel)": one hair per CPU thread at once (about 2x faster on an 8-core / 16-thread CPU).
     WARNING: the PC can become sluggish or unusable until the conversion finishes. The output is the same either way.
   - "Convert short hairs" (off by default): short hair (under 30 units, rigged strand by strand) is skipped, except
     hairs you moved to Include by hand. Short hairs are a known weak spot: their results may need the weights
     fine-tuned in Outfit Studio.
   - A conversion that crashes or is killed loses nothing that was finished: every hair is written whole or not at all,
     and the plugin is saved every N hairs (set N next to "Save plugin every"). Scan and Convert again to do the rest.
6. Back in MO2, refresh (F5). Enable the "SMP Hair Auto" mod (below the hair mods it converted) and tick
   SMP Hair Auto.esp in the Plugins tab.
7. BodySlide: build the group that matches your body, into your BodySlide output mod: "SMP Hair Auto - Collisions (CBBE)"
   (CBBE / 3BA), "... (BHUNP)" or "... (TBD)" for female hair, "... (HIMBO)" for male hair (see below). Then run Convert
   again so it uses your build.
8. In game, re-pick the hair in RaceMenu (or use a new character): saved characters keep the extra parts their hair had.
9. Optional: press "Inspect and Fix" (see below).

HIMBO colliders for male hair (new, UNTESTED)
---------------------------------------------
Male hair, on a male player or male NPC, collides with its own body collider, cut from the HIMBO body (four levels; the
converter uses 1 and 2).
1. Convert with "Overwrite existing output" on, so earlier male hairs pick up the male colliders.
2. In BodySlide, pick your male preset and batch build the group "SMP Hair Auto - Collisions (HIMBO)".
3. Run Convert again.
Without a build, male hair uses the unbuilt HIMBO shape, also when you do not use HIMBO.

UBE support (new, UNTESTED)
---------------------------
UBE races are meant to get UBE's own hair colliders; other races keep the CBBE / BHUNP / TBD ones. No UBE file is
included: you build the colliders UBE ships.
1. Install UBE, with its BodySlide files, as an enabled mod.
2. In BodySlide, build "KS Hairdos SMP - Collision 1 (UBE 2.0)" and "KS Hairdos SMP - Collision 2 (UBE 2.0)". They
   build to meshes\KS Hairdo's\HDT. Keep that output in its own mod, so a KS build for another body cannot overwrite it.
3. Convert with "Overwrite existing output" on. The log says which files the UBE colliders were taken from.
If there is no UBE build, UBE characters use the ordinary female collider. Not yet confirmed: whether the game keeps
the two female colliders apart by race on heads it builds itself (the player, NPCs without a patched face).

Reporting a HIMBO or UBE problem
--------------------------------
Use the Bugs tab and attach: the latest convert-*.json from the reports folder and any crash-*.txt (see "Files"),
Documents\My Games\Skyrim Special Edition\SKSE\hdtSMP64.log from a session that shows the problem, the body mod and
version, the BodySlide set and preset you built, the character's sex and race (player or NPC name), the hair's name,
and a screenshot or video.

Right-click menu
----------------
"Convert this hair" converts only the selected hairs. "Revert Converted hair" removes everything the tool made for the
selected hairs and marks them "Manually reverted". Both run in the background; afterwards press "Rewrite plugin and SPID".

Status bar
----------
The bar at the bottom shows what the converter is doing, from the converter itself, once a second, including which hairs it
is on. If the converter says nothing for more than 8 seconds the bar turns orange and says so. The window stays usable
while it works. A hair that takes more than 10 minutes is marked as an error and the run moves on.

Inspect and Fix
---------------
A cleanup pass after Convert. It inspects every converted hair in the output mod and lists, worst first, what could make a
hair fly off, tear or sag in game: Problem (likely), Warning (may look wrong), Info. A hairline that is a copy of its hair
is listed with it. Then it fixes only the hairs flagged for a known problem, nothing else:
- a piece of hair far from its chain, or a rope lying in its own sheet's hair: that hair is planned again more carefully
  (every vertex goes to the region it hangs in, one chain per region, chains follow the middle of the cards);
- short hair with no spring: the spring is added to its XML.
Only the fixed hairs are inspected again; a fix that does not clear the problem is undone. Confirmed fixes are remembered
(smp-hair-tool-fixed.json in the output mod), so a later run does not fix them again. When nothing is flagged, nothing is
converted and the plugin is not rewritten. It reuses the hairs found by the Scan button when your mods have not changed.
If a hair still looks wrong in game, open its NIF from the output mod in Outfit Studio, select the flagged bones, and
repaint the weights (head or spine for hair that should stay still). Save, then press Inspect and Fix again.

1 inside head   A rope's first bone with 10%+ of its moving hair inside the head-and-neck collider (Problem: pushed out
                every frame, it can fly up); 5%+ of all moving hair inside it (Warning; Info for short hair).
2 bones/weights Physics bones not linked to the head or body, skinned bones missing from the XML, weights not adding up
                to 1 (Problem).
3 below neck    A rope hanging from the head but starting below the neck joint (Problem: it swings through the neck and
                shoulders when the head turns); 100+ vertices below the neck joint held by the head that move 2+ units on
                a 30-degree head turn (Warning).
4 far piece     A piece of hair on the other side of the head (front/back) from the chain it moves with (Problem);
                a piece 12+ units from its chain on its own side (Info: a wide sheet on one chain).
5 sag           Short-hair chains without a spring whose tips can sag 3+ units under gravity (Warning).
6 XML           No physics shape named after the head part (Problem: SMP will not move it); swing limits over 0.5 rad.
7 NIF           Vertices with more than 4 bone influences, or invalid or huge positions (Problem).

MO2 setup traps (and what the tool does about them)
---------------------------------------------------
- Don't pre-create the output mod: not needed. If you did, a mod folder holding only MO2's meta.ini is used as is; a
  different mod named "SMP Hair Auto" is renamed aside after asking (never deleted).
- Mods or profiles folder moved (for example mods on another drive, profiles in %LOCALAPPDATA%\ModOrganizer\...): the
  folders are read from ModOrganizer.ini, so this works by itself. If the profile is still not found, the message lists
  the folders it tried; start the tool from MO2 or set the profile under "Change...".
- "Create files in mod instead of overwrite" or "Start in" set on the SMP Hair Auto executable: leave both empty. After
  converting, the window checks that the plugin and the meshes are together in the output mod, and looks in MO2's
  Overwrite folder and the other mods for files of this conversion; it names any it finds and says what to change.
- smp-hair-tool.exe not on MO2's Executables Blacklist: nothing runs until it is; the window shows the exact steps.

Crash or error?
---------------
Nothing should ever close silently: the window shows a dialog, and both the window and smp-hair-tool.exe write the full
details to crash-*.txt in the logs folder of your data folder (before a data folder is chosen:
%LOCALAPPDATA%\SMPHairAuto\logs). Please attach that file (and the latest convert-*.json from the reports folder) when
reporting a problem.
- A custom head mesh (creature or SMP heads) with bones the skeleton lacks (MouthL, ...) no longer stops the conversion:
  the head collider ignores those bones, falls back to a simpler shape if it must, and the log says so.
- A single hair that cannot be converted is reported in the list and the report; the run goes on with the others.

Full rebuild (after a tool update)
----------------------------------
Close the game. Move everything inside <mods>\SMP Hair Auto somewhere outside the mods folder (a backup), then Scan and
Convert with "Overwrite existing output" on. Your BodySlide-built colliders live in your BodySlide output mod and are
picked up again by themselves. Re-pick the hairs in RaceMenu.

NPC wigs (optional)
-------------------
"Give wigs to NPCs the face patch can't cover (needs SPID)" (off by default; needs "Patch NPC faces" and Spell Perk Item
Distributor). NPCs whose baked face cannot be patched (they take their face from a template, have no baked face, ...) get
their own converted hair as a wig armor (slots 31 and 41). SMP Hair Auto_DISTR.ini hands it out through SPID as part of the
NPC's own outfit, so their clothes stay as they are; an NPC whose outfit cannot be worked out gets no wig. NPCs whose face
already has SMP get none. NPCs that wear an already-SMP hair on a baked face without SMP get that face patched instead (whenever "Patch NPC faces"
is on, wigs or not). NPCs with no hair on their record wear their race's default hair, and the face patch uses that.
NPCs that share a hair with the player or the race presets (Pandorable, Kalilies, Bijin Redux, many vanilla-hair NPCs)
are still skipped; that is a known limit.
"Rewrite plugin and SPID" rewrites only SMP Hair Auto.esp and the SPID file from what is already in the output mod.

Baked hairs (experimental)
--------------------------
WARNING: THIS FEATURE IS VERY EXPERIMENTAL AND MAY HAVE UNPREDICTABLE RESULTS.
The "Baked hairs..." button opens a window for NPC hair that is baked into the NPC's face file and has no hair mesh anywhere
(its head part points at a NIF that is in no mod, no archive and no game folder; newer Project Cougar and NITHI do this),
so the main scan never finds it.
- Scan for baked hairs: finds those hairs through the NPCs' head parts and baked faces. Include / Exclude lists work as in
  the main window.
- Convert: cuts each included hair out of its own NPC's face into real hair NIFs (hair + HL), converts them to SMP, bakes
  them back into that face (every NPC gets its own copy), and writes SMPHairAutoBakedOverrides.esp (it points the hair
  head parts at the new meshes and adds the colliders).
- Short hairs are skipped unless "Convert short hairs" is ticked or you include the hair by hand.
- A face that fails the tool's offline check is not written: the NPC keeps the original face and nothing breaks. In the
  log, "errors" means exactly that (the converted hair was rejected), not a broken game.
- Put the output mod BELOW your NPC and hair mods, and enable SMPHairAutoBakedOverrides.esp last in the load order.

Theme
-----
The window has a dark theme and a new icon.

Data folder
-----------
Pick either the folder that holds your SMPHairAuto folder or the SMPHairAuto folder itself. If the chosen folder already
has settings, they are loaded and the ones you were using are not written over them. Nothing is overwritten: a second
copy of a settings file, report or log goes to "replaced" inside the data folder.
Settings, reports, logs and the BSA hair cache are kept in a folder you choose (the first run asks for it; "Change..." moves
everything across and leaves nothing behind in the old place). Once chosen, nothing else is kept in AppData or LocalAppData, with one exception: if the tool's own folder cannot be
written (Program Files, a read-only folder), SMPHairAuto.config.json is saved in %APPDATA%\SMPHairAuto instead. The
temporary hair lists handed to smp-hair-tool.exe go in the Windows temp folder.

Uninstall
---------
1. Disable (or delete) the "SMP Hair Auto" mod in MO2 and untick SMP Hair Auto.esp (and SMPHairAutoBakedOverrides.esp). Your hair mods are untouched, so the
   original hair comes back. Re-pick the hair in RaceMenu on characters that used it.
2. Optional: delete the BodySlide-built files meshes\SMP Hair Auto\Collision\ from your BodySlide output mod.
3. Delete this folder, and your data folder (the one you picked on first run; before 1.4.0: %APPDATA%\SMPHairAuto and %LOCALAPPDATA%\SMPHairAuto).

Vortex (not tested yet)
-----------------------
Without an MO2 profile the tool reads the game's plugins.txt for the load order, so the right NPC record wins. If no
plugins.txt is found, NPC face patching is skipped with a message.
Dashboard > Tools > "+" (Add Tool) > Target: SMPHairAuto.exe here. Run it from the dashboard. Choose "Data folder
(Vortex)" and point it at the game's Data folder. Put the output mod folder OUTSIDE Data, then install that folder as a
mod in Vortex (for example, zip it and drag the zip into Vortex). Reports from Vortex users are welcome.

Known issues
------------
- Short hairs are a weak spot: bobs can droop or move patchily; fine-tune the weights in Outfit Studio if needed.
- Inspect and Fix lists "3 below neck" warnings (hair held rigidly by the head below the neck) and a part of a hairstyle
  rigged with its main hair's bones (a band: "both parts may need to be converted"); check them in game.
- Saved characters keep the hair's old extra parts: re-pick the hair in RaceMenu after converting or updating.
- Vortex is untested.
- NPC support is best effort and depends on your mods and load order. The main job is SMP hair for the player.
- Do not upload or share the output mod: it contains converted copies of other authors' hair.

Command line (smp-hair-tool.exe)
--------------------------------
smp-hair-tool version | scan | convert ... | inspect [--fix] --out-mod <folder>  (smp-hair-tool with no arguments lists all).
--parallel, --workers <n>   Convert several hairs at once.
--no-short-hair             Skip short hair (the GUI passes this unless "Convert short hairs" is ticked).
--always-convert <file>     With --no-short-hair: hairs listed in the file are converted anyway.
--stress-test               Offline bend test on short hair (18 poses). Off by default.
--no-skull-roots, --length-cap   Older short-hair rigs.

How the rig works (short version)
---------------------------------
- Long hair moves as a few big sheets (front left, front right, back); a long narrow tail (ponytail, braid, dreadlock)
  is a rope of its own, even when it is only a small part of the hair.
- A rope starts where it leaves the head; static rope hair follows what it lies on (the head at the skull, Spine2 below
  the neck joint).
- Short hair is rigged strand by strand and springs back to its rest shape (as KS's short hairs).
- Colliders: a head-and-neck collider generated from your head mesh, and BodySlide-built body colliders.

Files
-----
Data folder:     the one you chose on first run (SMPHairAuto.config.json next to the exe remembers it); inside it
                 <folder>\SMPHairAuto holds settings.json, reports, logs and bsa-cache.
Collider check:  after playing, Documents\My Games\Skyrim Special Edition\SKSE\hdtSMP64.log contains
                 "SkinSingleGeometry ... SMPA_HeadCollider" (SMPA_HeadColliderMale on a male character).

Living alongside KS Hairdos SMP
-------------------------------
No file of the output mod or the BodySlide folder shares a path with KS Hairdos SMP; collision shapes, tags, bones and
editor IDs of this tool all start with SMPA_. KS Hairdos SMP's own hairs are already SMP: the tool never touches them.
Converted hair meshes replace the original non-SMP mesh at its own path: keep "SMP Hair Auto" below the hair mods.

About AI
--------
SMP Hair Auto was built with the help of AI (Claude, by Anthropic). I designed the tool, set its rules, and tested every
change in game.

I don't need AI to write code, and I have been writing code for years. AI helps me understand what's needed and get it
done faster, so more of my time goes to testing and support.

The converter itself is ordinary code. No AI runs inside it. The full source is public on GitHub. It writes only to its
own output mod and never changes your other mods, and apart from the body collider shapes credited in NOTICE.txt it
redistributes no other mod's assets.

License and credits
-------------------
SMP Hair Auto is free software under the GNU General Public License v3 (LICENSE.txt); source code:
https://github.com/traugdor/SMP-Hair-Auto . It uses nifly by ousnius and NiflySharp by Steve Townsend (both GPL v3).
The female body collision shapes in BodySlide\ are derived from KS Hairdos SMP's collision bodies and are included with the
permission of their author, ousnius (30 Nov 2026), under their own names and folders. No KS hair is included. The
male body collision shapes are derived from the HIMBO body and are included with the permission of its author, Kreiste
(8 Dec 2026).
See NOTICE.txt.
