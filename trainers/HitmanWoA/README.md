# HITMAN: World of Assassination

An editable **Hitman WoA** trainer built and published through Trainer Maker.
Start HITMAN, load a mission, open the trainer and attach to the game.

| Control | Use |
| --- | --- |
| Spawn gun in inventory | Choose one of 12 firearms and activate once to request it for 47's current mission inventory. |
| Spawn item in inventory | Choose one of 16 tools, throwables, poisons and explosives. Each press requests one item. |
| Mission items | **Run** to show the quest items, keys and keycards this mission uses as image tiles, such as Paris's **Auction Password Dongle** and **Helmuts Phone**. Click a tile to give that item to 47. In Maker, item **0** lists them and a number gives that listed item. |
| NPC ESP | Draw a green box and distance over up to 32 nearby NPCs in the camera view. Select a maximum distance of 5–200 m before running. |
| Copy nearby disguise | Stand near an NPC and equip the closest wearable disguise within 10 game units. The NPC keeps their clothes. |
| Lethal gunshots | Make 47's damaging firearm projectiles lethal to supported NPCs. |
| No weapon kick | Suppress the angular aiming kick when 47 fires a supported gun. |
| God mode | Toggle Agent 47's invincibility flag. Ctrl+Shift+F4. |
| Infinite magazine (no reload) | Fill 47's carried magazines and keep them full as you fire and switch guns. Ctrl+Shift+F5. |
| Infinite reserve ammo | Enable unlimited spare ammunition. |
| Refill carried magazines | Top up the magazines in 47's supported firearms, including empty ones. |
| No detection (NPCs and restricted areas) | Every active NPC ignores 47, gunshots, weapons, bodies, accidents, trespassing and lockdowns, and 47 can enter restricted and hostile areas. The game refreshes the zone when toggled. Enable before a guard starts combat. Ctrl+Shift+F6. |
| Complete mission objective | Leave the field blank to list the loaded contract's objectives, or enter part of a name to search. Enter the exact name or displayed code to mark that objective achieved. |
| Mission stories | Select **List or refresh mission stories** and **Run**. Choose a story by its in-game name, choose **Complete story**, **Unlock in notebook** or **Lock in notebook**, then **Run** again. In Maker, story number **0** lists the names and numbers. |
| Discover map area | Leave the field blank to list this mission's loaded areas. Enter a name or code to trigger the same discovery event as visiting that area, or **all** for every undiscovered area. |
| Challenge tiles | Open HITMAN's Challenges screen in an online mission, choose a category and **Run** to see its challenges as image tiles with completion ticks and counters. Double-click a tile marked **click to complete** to complete it. |
| View mission challenges | Open HITMAN's Challenges screen in an online mission, then read its challenge names, completion flags and available progress counters in pages of 15. |
| Invisible to security cameras | Prevent new CCTV sightings of 47. Ctrl+Shift+F8. |
| Erase CCTV evidence | Erase footage already recorded in the mission. Check active cheats shows whether footage exists. |
| Unrestricted item carry | Treat carried items as ordinary in the mission's outfit-based legality checks. Trespassing, firing and frisk checks have their own rules. |
| Steady aim (zero gun spread) | Remove random projectile spread from 47's supported firearms. |
| Set fire rate | Move the slider from 25% to 500% in steps of 25 and apply it. Set it to 100% for normal firing speed. It follows 47 when switching supported guns. |
| Freeze NPC AI | Suspend NPC behavior updates. Switch off to resume them. |
| Set 47's movement speed | Apply a 50%–300% multiplier to 47's horizontal walking and sprinting. |
| Reset 47's movement speed | Restore 47's normal movement speed (100%). |
| Hide player model | Hide/show the rendered character. This visual setting does not affect AI detection. |
| Find loose items | Search actual pickup names in pages, with quantities and distance. |
| Bring item to player | Enter a full name, such as **Coin** or **Emetic Rat Poison**, to move an available loose item to your feet. Pick it up normally. Ctrl+Shift+F7. |
| Teleport to loose item | Enter a pickup's name to move 47 to its location. |
| Save teleport position | Save one of five positions for this mission. Ctrl+Shift+F2. |
| Teleport to saved position | Return to a selected saved position. Ctrl+Shift+F3. |
| Move player | Teleport by a bounded world X/Y/Z offset. Collision stays enabled. |
| Teleport to copied position | Paste the token printed by Save teleport position. |
| Turn player | Change facing around the vertical world Z axis. |
| Check active cheats | Show current switches, 47's speed, AI update status and the number of protected magazine decreases. Ctrl+Shift+F1. |

### Open the ESP script in Maker

An active **NPC ESP** run clears the previous frame during a mission restart, then resumes when the new player and camera are available. **Stop** also works while the mission is loading.

In Electron **Trainer Maker → Hitman WoA → Trainer workshop → Saved controls**, select **NPC ESP**. The **Run script** tab contains the editable C# example. To try it in fullscreen, load a mission with 47 playable, attach to HITMAN, select **In game only** under **Script drawing**, and set **Internal renderer** to **DirectX 12** or **Auto detect**. Set the range, press **Run**, and return focus to the game. Maker reports **Drawing inside the game with DirectX 12** after presentation. The trainer menu can stay closed. Press **Stop** in Maker when finished. The ESP uses the script slot while it runs and has a one-hour deadline.

The loop reads one batch of NPC markers per update. It gets positions from each actor's linked geometry, falling back to the actor's own spatial transform when needed. The runtime projects the feet and estimated standing height through the gameplay camera. The script clips boxes and labels to the camera viewport, including inset views. Markers clear during camera transitions and return when a gameplay camera is available. The outline and distance use `Draw.Box` and `Draw.Text`. `Draw.Present(350)` replaces the previous frame. Change the green color or label in the script and run it again to see the effect. The script uses the same drawing calls for fullscreen DirectX rendering and the windowed desktop fallback. The renderer resolves the current WOA swap chain and queue directly on the two qualified executable builds. **Open internal menu** works before running an ESP or gameplay control. The internal renderer supports single-sample, 8-bit SDR output. [Editable NPC ESP source](Builtin/scripts/npc-esp.csx)

Spawn gun and Spawn item use the game's inventory creation service. Choose an
entry by its in-game name, such as **ICA19 Silverballer**, **Sieker 1**,
**Lockpick** or **Modern Lethal Syringe**. The engine loads the item and
handles pickup. A grant can take several seconds. The log distinguishes a
queued request from a new item observed in 47's inventory. **Check active
cheats** can show the latest request after the initial wait. Inspect the
inventory wheel if delivery is unconfirmed before requesting another copy.
Large firearms need a free carry slot. If the slot is occupied, the engine can
leave the new weapon on the ground, where an NPC may pick it up. **Unrestricted
item carry** changes outfit legality; it does not add carry slots.

**Mission items** lists only the items that the loaded mission's own scene and
bricks use: story items such as dongles, invitations and phones, plus keys and
keycards. In Paris that is the Auction Password Dongle, Camera Lens, Fashion
Show and Muse Event invitations, Helmuts Phone, Walkie Talkie, Speedboat key
and Palace Master key. The list comes from
`trainers/HelperRuntime/NativeGameRuntime/GlacierQuestItemCatalog.h`, which
`python scripts/generate-hitman-quest-items.py` builds from the installed game
files: 546 repository quest items, keys and keycards, and the 960 entity
templates that name them. A given item is the same repository item the mission
hands out, so the story's own checks accept it. Delivery uses the same inventory
service and receipts as Spawn item. Some quest items go to quest storage rather
than the weapon wheel, so the **In inventory** tick can stay off after a
delivery. Check the inventory before giving another copy. Items from other
missions are refused. Regenerate the catalog after a game update. Decompressing
every template needs the `lz4` Python package or an `lz4.dll`.

**Complete mission objective** reads the current contract's briefing, required
exits and target-specific kill or disguise conditions. For example, search
for **front door** or **duck** in a contract that includes that condition. Run
with the code beside the matching entry. In a Paris or New York contract
that requires the main entrance, **front door** finds the Paris Main Gate
or New York Bank Main Entrance. The list includes each exit's authored ID.
Other exits show their repository name or ID. A kill-method condition and the
target's elimination can have separate codes. The trainer uses the selected
objective's ID and reports success when the game confirms its completed state.
It can recover a failed condition while that objective is still loaded and
enabled. Some required-exit conditions begin in **Completed** and can fail
later. Select the code for that row once. **Achieved for this run** confirms
the trainer will preserve that condition's local Success state through
subsequent contract events. You still perform a physical exit to finish the
mission. Restarting or loading another mission clears the selection. Timed
success states are checked at the moment of completion. Repeating objectives
and unavailable rows can be inspected in the list. Online scoring and
challenge credit follow the game's own evaluation.

**Discover map area** sends
the mission's normal area event with its repository ID. The trainer distinguishes
an event sent from an area marked discovered in the current mission. Enter **all**
to send one event for each undiscovered loaded area, about 0.4 seconds apart. This
is how a location's **Discover** challenge progresses. Reopen
the in-game Challenges screen to check what your regular IOI profile credited.

**No detection** gives every active NPC the same ignore settings the game uses for scripted NPCs: deaf and blind, and ignoring weapons, bodies, accidents, trespassing and lockdowns. These settings cover reactions the original version left on, such as hearing an unsilenced shot or finding a target's body. The trainer reapplies these settings a few times a second and removes only the ones it added when you switch it off. An NPC you shoot and wound still knows they were attacked and can start combat. Use **Lethal gunshots** for one-shot kills. Deaf NPCs also ignore coin and noise distractions while it is on. **Check active cheats** shows how many NPCs carry the settings.

**Mission stories** uses English titles from the installed game's localized
story resources. Refresh after changing missions. A story marked **Unavailable**
can be checked again as its mission brick loads. Each notebook change is confirmed
against the selected notebook entry for this run.

**Complete story** finishes the story the same way playing it does. The trainer
sets the private trigger of the story's own completion stage. The game's stage
logic then finishes the story, plays its completion cue and sends its normal
completion event with the story's ID. When you are online, that event is what
IOI's service uses to record the story and its **Mission Story** challenge. The
trainer confirms that HITMAN committed the completion stage and latched the
story's Finished signal. It does not see the service's reply, so reopen the
Challenges screen to check credit. 133 of the 142 catalogued stories have a
supported completion stage. The others, and any story that has already failed in
this run (for example because its target was eliminated), are refused without
changes. Restart the mission to try again. Completed stories show **Completed**
in the list and can't be chosen again in that run. Failed stories show **Failed**.

After a list, **Mission stories** also shows a tile grid with each story's
notebook image, name and state: a green tick for **Completed**, greyed out for
**Failed**. Click a Locked or Unlocked tile to choose it, then click it again
within four seconds to complete that story.

**Challenge tiles** shows one category of the mission's Challenges screen
(Signature kills, Discovery, Feats, Targets or Classics) as tiles with the
game's challenge images, completion ticks and progress counters, plus a
completed count for the category. Open the in-game Challenges screen once per
mission so HITMAN loads the list. Up to 60 tiles are shown; every challenge in
the category is listed in the log. **View mission challenges** still lists all
challenges with their IDs in pages of 15.

Tiles marked **click to complete** can be completed through the game: click
once to arm, then again within four seconds. A tile is marked only when IOI's
definition for that challenge completes on one event the loaded mission raises
itself:

- the story's own **Completed** event, such as Paris's *Mission Story - A Drink
  to Die For* (the trainer runs the story's completion stage);
- a mission **level event**, such as *Mission Story - A Private Meeting*
  (`Story_PagodaMeeting`), *Lights Out* (`Story_Chandelier`) and *15 Seconds of
  Fame* (`Story_HelmutDahlia`). The trainer sends the mission's own
  StoryObjectiveEvent helper's **Send** input once, as the story's gameplay does;
- the location's **Discover** challenge, which sends the discovery event for every
  undiscovered loaded area.

The trainer then waits up to about 25 seconds for HITMAN to show the credit and
refreshes the tiles. Other challenges depend on what 47 does: *Guest of Honor*
needs 47 in the Sheikh's outfit, *A Quick Break* a set-piece distraction and
*Playing with Fire* picking up the firework remote. Clicking those tiles explains
that HITMAN's server decides them.

Completing a story from **Mission stories** also raises its Mission Story
challenge's level event when the mission's Challenges screen lists one, so the
story tile and its challenge tick together.

The routes come from
`trainers/HelperRuntime/NativeGameRuntime/GlacierChallengeEventCatalog.h`, which
`python scripts/generate-hitman-challenge-events.py <Peacock contractdata>` builds
from the installed game's templates and the challenge definitions published by
[Peacock](https://github.com/thepeacockproject/Peacock): 374 level-event helpers,
145 level-event challenges and 60 story challenges across all locations.

The tile images are read from your own HITMAN installation by
`python scripts/extract-hitman-tiles.py`, which writes
`%LOCALAPPDATA%\TrainerStudio\image-packs\hitman-story-tiles.pack`,
`hitman-challenge-tiles.pack` and `hitman-item-tiles.pack` (the inventory image
of every item, used by **Mission items**). They are never bundled into a trainer. Without
these files the tiles show only the name and state. Run the script again after
a game update. It needs Python with Pillow.

The trainer can't mark arbitrary challenges complete. IOI's service decides
challenge credit from the gameplay events the game sends. The trainer can only
trigger the game's own events for stories, map areas and mission objectives.
Kill, disguise, item and rating challenges still need those actions in the
mission. Credit is recorded on your IOI profile and can't be undone from the
trainer.

**Bring item to player** moves an existing loose pickup to 47's feet. Find
loose items examines 100 candidates per page. Bring item searches up to
2,000 candidates for an available exact name match.

Enabled ability switches, movement speed and fire rate reapply when 47 is playable
after a mission restart or reload. **Check active cheats** lists the selections
under **Reapply while attached**. Switch an ability Off or reset a rate to 100%
to stop reapplying it. Pausing writes suspends reapplication. Detaching or closing
the trainer clears the selection. Infinite magazine follows the owner of each firearm
and protects the round count when you fire. Refill carried magazines also
works as a one-time action and can fill a newly acquired empty gun.
Teleport slots and copied positions are tied to the current mission, player
and runtime session. Slots are stored in
`%LOCALAPPDATA%\TrainerStudio\HitmanWoA\bookmarks`.

The trainer targets the two qualified Steam x64 **3.290.1.0** executables.
The objective reader and completion routines have identical code and data
in the original build (SHA-256 begins `0E0DC963`) and the re-signed build
(`0A337C79`). Each generated trainer checks its target's full SHA-256.
It loads the bundled native runtime on first use, without installing files
in the game folder or requiring a mod loader. After updating the native
runtime, fully quit HITMAN to the desktop and relaunch it; reloading a
mission cannot replace an already-loaded DLL.

The old developer inspectors and arbitrary property editors remain in
`Builtin/scripts` but are retired from the published menu. Installation
backs up the full project and removes only exact, unchanged distributed
controls. Customized controls and the original custom helper starter remain.

In Maker's Trainer workshop, each option opens with its action first.
For example, the God mode script sets 47's invincibility flag and checks the
result. The gun spawner has the firearm list and inventory delivery check.
Each toggle has a separate Off script. To edit the source before installation,
open the matching file in `Builtin/scripts`. Its `#load` lines select reusable
functions from `Builtin/support`. The installer embeds those functions in the
saved option so the exported trainer can run directly from its package.

Reinstalling upgrades recognized stock scripts. An edited name, script, input
form or timeout is preserved, and the installer prints the option's name.
Custom shortcuts carry forward when a stock script is upgraded. Imported
projects keep their assigned control IDs. Accept the executable build in
Maker before reinstalling an imported project.

To compile in a disposable library, install, or rebuild the standalone EXE:

```powershell
$env:TRAINER_STUDIO_PACKAGE_ROOT = (Resolve-Path artifacts/woa-ui-20261107).Path
node scripts/install-maker-trainer.cjs hitman
node scripts/install-maker-trainer.cjs hitman --apply
node scripts/build-hitman-trainer.cjs --output artifacts/Hitman-WoA-Cheats.exe --report artifacts/hitman-mastery-20261105/portable-report.json
```

The updated standalone output is `artifacts/Hitman-WoA-Cheats.exe`; the editable
Maker export is `trainers/HitmanWoA/Hitman-WoA.trainer.zip`.
`node scripts/verify-hitman-controls.cjs` checks all scripts and input forms.

Offline tests cover camera sight acquisition and loss, the manager's cached
visibility query, separate recorder erasure, outfit-based carry restrictions,
and both weapon controls across ownership changes. The tests also check normal
behavior after disabling each toggle or changing missions. Inventory tests
cover creation, asynchronous receipts, repeated requests, stack observation
and ownership checks. Tests also exercise restricted and hostile zone changes,
weapon timing at both slider limits, native objective completion, discovery
area identity, mission story unlock flags, story completion stages, journal reads and the mission item catalog. The editable control manifest includes 35 gameplay
controls. The previous native gameplay checks are in
`artifacts/hitman-mastery-20261105`. Offline compilation and input-form
reports for both qualified executables are in `artifacts/hitman-isolated-options`.
