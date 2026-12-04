Driver SF Route Editor for DriverNGHook

Install

For the WPF app, see Desktop/README.md. Use Game Link > Browse to select your
DriverNGHook game folder, then click Install game tools. For a manual install,
copy RouteEditorBridge.lua, RouteEditor.lua and RouteEditorRoads.dat from this
repository's Common/UserLuaScripts into the same folder in your game installation.

Start Driver with the Hook's Lua tools enabled and enter offline free drive.
Run this in the DriverNGHook console:

   user_open("RouteEditorBridge.lua"); user_open("RouteEditor.lua")

Press F6 to open the editor. To load the scripts at startup, add the same calls
inside Launch() in your existing Common/UserLuaScripts/bootstrap.lua. If your
bootstrapper has a Shutdown() function, add these calls there:

   if RouteEditor then RouteEditor.shutdown() end
   if RouteEditorBridge then RouteEditorBridge.shutdown() end

Before upgrading, save the route in WPF or export the in-game draft. Install
the matching scripts and reload both. Reloading RouteEditor.lua starts a new
in-game draft. If Roads reports a data error, check that RouteEditorRoads.dat
is beside the scripts and use Retry road data.

Live Sync

With both scripts loaded, open Game Link in WPF and choose Start Live Sync with
WPF route to send the selected WPF route to Driver. Committed edits then sync
in both directions. You can also start with the in-game draft. Set the route
name in WPF and use Save Lua to keep an editable copy.

Controls

- F6 opens or hides the in-game editor. F7 and F8 are active in offline free drive
  after you open the editor once. Use the desktop Route Editor map with Live Sync
  to view the full route.
- Each section has a scrollable entry list followed by Selected entry and Add entry.
  Click a row to show its actions. Remove selected deletes it, and Move up and
  Move down reorder it by one place. To move road 5 to road 8, select road 5,
  enter 8 beside Move to list position, and press that button.
- Tools contains free camera, route-wide previews, minimap controls, free-roam
  controls and export. Test Drive & Grid opens the test drive and grid preview.
- Undo and Redo keep up to ten draft edits. With the panel open and no input
  active, use Ctrl+Z and Ctrl+Y.
- Use Flip direction in the Roads section to reverse the saved road direction.
  The selected road has a green route entry marker and a red route exit marker
  in the world and on the minimap. The markers use nearby route connections
  when they are clear and fall back to the saved road direction.
- F7 places a checkpoint and F8 places an entry in the active section.
  Both use the player's position while driving and the reticle target while in Zap.
  The Place at player and Place at Zap reticle buttons follow the same rule. Use
  Move selected to player / Zap reticle for an existing entry. Rotation uses a
  signed delta in degrees in the Arrows, Props and Scripted sections.
- In free camera, Place at free-camera aim and Move selected to free-camera aim are
  available as separate actions. Aim at a surface before using either button.
- Checkpoints snap to the nearest road center by default when the placement is
  close to that road at the same elevation. The heading follows the road in the
  intended direction. Turn snapping off for exact placements and stunt lines.
  Snap selected to road repositions and aligns a checkpoint already in the draft.
- World previews are on by default. Checkpoints use the game's race gates, sized
  to the nearby road. Arrows preview the chosen game model at 1.5x scale.
  Props use the game's runtime prop system, so their assets need to be streamed in.
  A placement can still be saved when its preview is temporarily unavailable.
- Select a row in Props or Scripted to show a world marker above its saved location.
  Toggle Highlight selected to hide it. The marker works with world previews hidden.
- Hide world previews removes the temporary objects while keeping the draft.
  Show world previews brings them back. Refresh previews retries assets that could
  not be displayed.
- The minimap shows yellow checkpoints (ID 73) and arrows (ID 70), blue road markers
  (ID 38), regular prop markers (ID 195), and scripted item markers (ID 288).
  Turn the icons off with Minimap icons.
- In Shift, Move Zap reticle to selected centers the camera on the selected
  placement or the midpoint of the selected road, then lowers Shift to ground
  level and restores the minimap.
- In Scripted, use Spawn all scripted previews to load the full group through
  the game's AbandonedVehicles spawner. Use Despawn all scripted previews to
  clear it. Keep world previews on while spawning.
- Restore prop positions recreates regular props at their saved transforms. If
  the native scripted group contains runtime props, it respawns that group too.
- For arrows, props, and scripted placements, enter a signed Rotation delta in
  degrees and press Apply rotation delta. Checkpoints use road alignment.
- The prop picker supports multiple search terms and scrollable results. In
  Scripted, switch Type to Runtime prop and pick a model to fill its UID
  automatically. The picker lists models with meshes in the city archive that
  WPF indexed when you installed the game tools.
- Traffic: OFF turns off civilian traffic and new ambient or cop events.
  Events & Garages: OFF hides their markers and proximity prompts. Use the
  same buttons to restore them. Both controls are available in the WPF header
  and in both Test Drive panels and share the same settings in Driver.

Grid preview

In WPF, open Test Drive, select the starting grid and Grid preview mode, then
click Preview grid. The slots appear on the WPF map and in Driver.

In ImGui, open Test Drive & Grid and choose a Grid preview mode. Capture the
first anchor at the car or Shift reticle, then capture additional anchors for
split grids. To adjust one, select it under Grid anchor and click Recapture.
Click Preview starting grid after changing an anchor. Driver Madness and
Smash Props can preview two or four grid anchors.

Export

In ImGui, Tools > Export Lua writes a new RouteEditor_*.lua alongside the
editor scripts. An unnamed draft uses "Untitled route" as its route key. The
export includes checkpoints, roads and arrows, plus any regular props and
scripted placements. Use Publish in WPF to register an event in Modular MP.

Qualifying publishing

In WPF, select a Qualifying entry under Publish to ModularMP. Choose the route
document containing the spawn checkpoints and any regular props, then set the
vehicle set, mood and max points. Most types use checkpoint 1. Driver Madness
and Smash Props take two or four grid checkpoints, and Smash Props can use
one additional checkpoint as the target.

The publisher adds an area to the existing type and extends its rotation.
Traffic and scoring rules come from that Qualifying type. Custom types such
as Alleyway Rush require their existing ModularMP definition. Scripted
placements are only supported by the main event publisher.

If the installed Hook has a different text field binding, set the route name and
optional prop and arrow selection from the console, for example:

   RouteEditor.set("My Route", "MP_Thin_Ramp", 220)

The binary road catalog contains 1,695 AI paths from the PC AI chunk used by the
Modular MP and Hook Test installs. It stores 3D centerline samples at quarter-meter
precision and loads only when the editor needs road data. The editor resolves live
Atlas indices by comparing road length and 3D endpoints.
