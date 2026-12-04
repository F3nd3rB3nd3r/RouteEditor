# Driver SF Route Editor for Windows

Open `DSFRouteEditor.exe` from the Release output folder. Keep the files in that folder together, including `RouteEditorRoads.dat`. The app uses the .NET 8 Desktop Runtime and can run with the game closed.

To build from source, run this from the LuaSF_new directory using the .NET 8 SDK or newer:

```powershell
dotnet build RouteEditor/Desktop/RouteEditor.Desktop.csproj -c Release
```

The executable is in `RouteEditor/Desktop/bin/Release/net8.0-windows`.

## City backdrop

The **City backdrop** toggle shows a marker-free overhead view beneath the clickable road paths. The view uses baked textures from the PC city archive in a neutral palette. It shows street and building detail even where the route AI catalog has gaps. Clickable segments still come from the road catalog.

Click **Open city archive** and choose `Install/san_francisco.dngc` in your game folder. The app reads the archive directly and decodes tiles at the current zoom. It also uses that folder to find `media/san_franciscoAI.fchunk` when you enable **Traffic lanes**. In **Game Link** and **Publish**, use **Browse** to choose your installation.

## Make a route

- Scroll to zoom. Drag to pan. Click a road to pick it, and use **Cycle nearby roads** to choose a different segment at an overlap. The pick shows the road's elevation.
- Enable **Traffic lanes** below the map and zoom in to see the AI driving lane bands. Teal shows the direction along the stored spline and purple shows the reverse. The display uses the PC lane widths and interpolates between each spline's two cross-sections. Gold lines show the lane-to-lane paths through junctions, using the turn curves and lane endpoints stored in the PC AI archive.
- **Auto elevation** uses a snapped road height or estimates ground height from the PC city terrain. It applies to map placement and dragging in the Props and Scripted tabs. Switch it off to supply Y manually for an unsnapped map placement or preserve the current Y while dragging. The terrain estimate can differ from detailed in-game collision, especially on ramps or stacked surfaces.
- In **Roads**, use **Add at map pick** or turn on **Click to add** to build the route directly on the map. Amber lines show covered roads. The white arrow previews the next road direction. Zoom in to see the fixed catalog endpoints **A** and **B** alongside the route?s **IN** and **OUT**. With runs A to B and Against runs B to A. Choose **Auto**, **With**, or **Against** for map additions. Auto compares endpoints with the preceding road and defaults to With for the first road. With follows the stored road order and Against reverses it. To change an existing entry, use **Against catalog direction (fields)** and **Apply to selected**.
- In **Checkpoints**, **Arrows**, or **Props**, click the map and add an entry at the pick. Snapping takes X, Y, Z, and heading from the road sample. For an exact X/Z pick, Shift-click or switch off snapping. Checkpoints and arrows use the elevation field for exact picks. Props and scripted placements use the local elevation by default.
- Select an entry to change its fields, or use **Move to map pick** to reposition it. Select **Apply to selected** to commit field edits. Use the up and down buttons or **Move to** for ordering. **Remove** deletes the selected item.
- Arrow headings use the race engine convention through the map, Live Sync, and Lua output. If a custom arrow was aligned using the old preview, add 90 degrees to its stored heading once.
- Select a checkpoint, arrow, prop, or scripted placement to show its gizmo. Drag the center to move it. With **Snap map placement to road center** enabled, checkpoint drags stay on the road network and stop at the most recent valid point. Arrows retain their elevation during a drag. Props and scripted placements follow the local surface when Auto elevation is on. Drag their ring to rotate the heading, or press Escape to cancel an active drag.
- The arrow model picker shows the short (78), horizontal (169), long (219), and very long (220) arrows at the same scale. The silhouettes use the game meshes from media/NonCityGadgets.fchunk when available. Choose **Apply to selected** to change an existing arrow. The numeric field also accepts imported or custom IDs.
- Use **Browse props** to search the stock prop catalog and preview a mesh from the PC city archive. Some models are missing from the global city resource and show an unavailable preview. You can also enter a game prop name such as `MP_Thin_Ramp`. New props are placed upright at the entered heading. Moving or rotating an imported prop preserves its original tilt.

## Scripted placements

The **Scripted** tab edits the Items table used by AbandonedVehicles.Spawn. For
Pure Race files, the editor follows the mode's additional settings to match the
correct group. The route and the group are saved together under their original keys.

- **EditorVehicle** uses a PC vehicle group and initial damage from 0 to 1.
  The editor preserves imported siren fields when editing a vehicle. This PC
  spawn binding ignores that field. Accepted group names are Bus, Fire, Mini,
  Old Muscle, PickUp, Police, Rig Truck, Saloon, Sports, SUV, Tanker, Taxi,
  Tow Truck, Truck, and Van.
- **RuntimeProp** takes a name and a 64-bit model UID. Browse for a prop to fill
  the two unsigned decimal fields automatically, or enter the UID halves directly.
- Both types can be added, moved, reordered, and removed. Marker positions come
  from their matrices. Moving or rotating an existing placement preserves its tilt.
- For a newly created group, use its generated key with the mission's
  AbandonedVehicles.Spawn call and arrange cleanup in the game script.

## Open and save

Use **Open Lua** for exports from either route editor and the indexed route files in `customMPcontent/routes/purerace`. When a file has several routes, the main race opens first. Use **Route in file** above the entry tabs to switch between the main race, the starting grid, and any target routes. The map fits the selected route. Changes to each route stay in the open file when you switch. Starting-grid documents show gold arrows for the saved spawn headings. Use **Reverse grid heading** on a selected grid checkpoint to turn it 180 degrees. Files are parsed as data. General Lua scripts that execute custom logic are outside this import format.

When you open a route inside a Modular MP customMPcontent folder, the editor also reads its mission setup and loads referenced prop groups from props/. **Save Lua** keeps the original missionProps group keys, including empty groups after deletion, and every route from the opened file. It writes the same `routes[name]` and optional `missionProps[name]` structures as the in-game editor. Each list can be empty, and a blank route name gets a timestamp. Game mode registration and start-grid setup are separate.

The map uses the 1,695 stock PC AI road paths and sampled elevations. It displays route markers schematically. Live prop and gadget rendering and checkpoint testing take place in the game.


### Publish to ModularMP

Open the course file and use **Add route** to create a starting grid or finish route if the file lacks one. Select **Publish...**, choose the ModularMP installation and game mode, then select the route documents for the roles shown. The dialog offers all 11 stock competitive modes and uses each mode's stock grid layout. Vehicle sets, moods, and traffic choices come from the selected installation. Use **Save Lua** to keep an editable route file. **Remove route** removes the selected draft from the open route list. Use **Save Lua** to write the updated list.

Publishing adds plain file paths to `customMPcontent/filelist.lua` and inserts a numbered entry into the mode's existing mission setup table. Scripted groups are registered in the mode's additional-settings table. A mode without a stock ModularMP loader gets mode-specific setup and logic files. The editor generates conventional filenames such as `routes/purerace/mp_purerace65.lua` and `props/purerace65.lua`. You can reopen the published route directly and recover both regular props and scripted items.

The dialog selects the mode from recognized stock and published route filenames. It shows a target route only for Sprint Race, a lap count only for Pure Race, and an objective radius only for Rush Down. Choose a vehicle set, mood, and traffic preset or Off. When a preset has multiple variants, choose a variant or Random. Enter the lap count or objective radius when the selected mode requires it.

Use the same game mode and event name to update its existing slot. The Publish dialog identifies the existing event and loads the saved settings before you update it. A preset with only one traffic variant uses variant 0. Republishing the same event can convert a single older queued publish in place. Roll back legacy dispatchers or other old queued events before converting an installation with multiple older publishes. Restart the game and enter the Party Bus to load the changes.

### Capture a pose from the running game

Use **Game link...** to choose your Driver installation and install `RouteEditorBridge.lua`. In offline free drive, run `user_open("RouteEditorBridge.lua")` in the DriverNGHook console. The bridge prints which physics and MissionEditor bindings are exposed. You can print them again with `RouteEditorBridge.status()`.

Use **Request live pose** in WPF and switch back to Driver if it is paused. You can also press **F9** in the game and use **Use last capture** in WPF. The bridge captures the car position while driving, the reticle position in Shift, or the collision hit at the center of the screen in free camera. A downward aim can fall back to the game's terrain height when the collision ray misses. Press **F10** in free camera to capture directly below the camera. WPF fills the coordinate and heading fields. **Apply to selected** uses those values directly, including the game-supplied elevation. In the other placement tabs, **Add from fields** can create a new entry from the capture. Create checkpoints on the WPF map or in Driver.

WPF writes requests under the selected installation's `Common/UserLuaScripts`. Driver reads them through the mounted user-script path and sends tagged pose replies through DriverNGHook's existing `Driver.log`. Running the console command again after a restart loads the bridge for that session.


### Author a draft in Driver

In **Game link...**, select **Install game tools**. In the DriverNGHook console, run `user_open("RouteEditorBridge.lua"); user_open("RouteEditor.lua")`. Open the in-game editor with **F6** in offline free drive.

Place checkpoints, arrows, regular props, and scripted items at the player, Shift reticle, or free-camera aim. The Roads tab captures the AI road and travel direction. Use **Spawn all scripted previews** or **Despawn all scripted previews** for the entire group, including runtime props. The game uses each car's vehicle group. **Restore prop positions** recreates props from the draft and also respawns the native scripted group if it contains runtime props. In **Scripted**, switch the type to **Runtime prop**. Selecting a model fills its UID from the catalog. The prop picker lists only models with a mesh in the city archive indexed when you install the game tools. Select a row in **Props** or **Scripted** to see a marker above its saved location. **Highlight selected** toggles the marker independently of world previews.

Use Live Sync to edit the route in both tools. Set the route name in WPF. The in-game console command `RouteEditor.sendDraft()` can still send a one-time draft for **Game link... > Import game draft**. Use **Save Lua** to keep an editable copy or **Publish...** to register the event.


### Live Sync

Install the updated game tools and load both Lua scripts in offline free drive. In **Game link...**, start Live Sync with either the game draft or the selected WPF route. The selected starting draft is copied to the other editor. Committed edits then sync in both directions. Use **Stop sync** to edit independently. Switching WPF route documents also stops that session.

Live Sync exchanges a complete draft when a committed edit is made. If both sides edit before receiving an update, sync pauses and keeps each draft where it was edited. Start a new session and choose the draft to use. Saving Lua and publishing remain separate actions.
