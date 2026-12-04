local editor = {}
local testDrive = {gridMarkers = {}, laps = "1", spawnPlacements = true}
local updateName = "DriverSFRouteEditor"
local source = debug.getinfo(1, "S").source
local directory
if source:sub(1, 1) == "@" then
  directory = source:sub(2):match("^(.*[/\\])") or ""
else
  directory = UserLuaMediaPath or "Common/UserLuaScripts/"
end
local catalog, catalogError
local roadsByName = {}

if RouteEditor then RouteEditor.shutdown() end

local draft = {name = "", checkpoints = {}, roads = {}, arrows = {}, props = {}, scripted = {}}
local scripted = {handles = {}, pending = {}, requested = {}, enabled = false, category = "vehicle", group = "Police", model = "", damage = "0",
  groups = {"Bus", "Fire", "Mini", "Old Muscle", "PickUp", "Police", "Rig Truck", "Saloon",
    "Sports", "SUV", "Tanker", "Taxi", "Tow Truck", "Truck", "Van"}}
local view = {
  open = false, snapCheckpoints = true, worldPreviews = true, highlightSelection = true, prop = "Barrier_01",
  propSearch = "", arrow = "219", section = "checkpoints", selected = 1,
  moveTo = "", minimap = true, rotationDelta = "15"
}
local draftChange = 0
local function changed()
  draftChange = draftChange + 1
end
local history = {undo = {}, redo = {}, limit = 10,
  sections = {"checkpoints", "roads", "arrows", "props", "scripted"}}

function history.push(stack, step)
  if #stack == history.limit then table.remove(stack, 1) end
  stack[#stack + 1] = step
end

function history.capture(label)
  -- Copy the order of each list. Editing a record replaces it, so snapshots can share unchanged entries.
  local copy = {name = draft.name}
  for _, section in ipairs(history.sections) do
    local items = {}
    for i, entry in ipairs(draft[section]) do items[i] = entry end
    copy[section] = items
  end
  return {draft = copy, section = view.section, selected = view.selected, label = label}
end

function history.record(label)
  history.push(history.undo, history.capture(label))
  history.redo = {}
end

function history.copyEntry(entry)
  local copy = {}
  for key, value in pairs(entry) do copy[key] = value end
  return copy
end

function history.sameEntry(first, second)
  for key, value in pairs(first) do
    local other = second[key]
    if type(value) == "table" and type(other) == "table" then
      if #value ~= #other then return false end
      for i = 1, #value do if value[i] ~= other[i] then return false end end
    elseif value ~= other then return false end
  end
  for key in pairs(second) do if first[key] == nil then return false end end
  return true
end

function history.sameDraft(nextDraft)
  if draft.name ~= nextDraft.name then return false end
  for _, section in ipairs(history.sections) do
    local entries, nextEntries = draft[section], nextDraft[section]
    if #entries ~= #nextEntries then return false end
    for i, entry in ipairs(entries) do
      if not history.sameEntry(entry, nextEntries[i]) then return false end
    end
  end
  return true
end

local status = "Enter offline free drive. Press F6 to open or hide the editor."
local queue = {}
local cameraState, zapFocus
local roadNames = {}
local markers, arrowMarkers, propHandles = {}, {}, {}
local previewHud = false
local arrowModels = {78, 169, 219, 220}
local savedPropNames
local selectionHighlight, roadHighlight = {}, {}
local minimapMarkers = {}
local minimapDirty = true
local lastMinimapPosition
local function isObject(value)
  local kind = type(value)
  return kind == "table" or kind == "userdata"
end

local function reportError(reason)
  print("[RouteEditor] " .. debug.traceback(tostring(reason), 2))
  return tostring(reason)
end

local function unsigned16(lo, hi)
  return lo + 256 * hi
end

local function coordinate(lo, hi)
  local value = unsigned16(lo, hi)
  if value >= 32768 then value = value - 65536 end
  return value / 4
end

local function roadPoint(points, offset)
  local xl, xh, yl, yh, zl, zh = points:byte(offset, offset + 5)
  return coordinate(xl, xh), coordinate(yl, yh), coordinate(zl, zh)
end

local function readRoadCatalog(file)
  local function read(size)
    local data = file:read(size)
    assert(data and #data == size, "Incomplete road data")
    return data
  end
  assert(read(7) == "DSFRT1\n", "Unsupported road data format")
  local count = unsigned16(read(2):byte(1, 2))
  assert(count > 0 and count <= 4096, "Invalid road count")
  local rows, names = {}, {}
  for i = 1, count do
    local nameLength, pl, ph, ll, lh = read(13):byte(1, 5)
    local pointCount = unsigned16(pl, ph)
    assert(nameLength > 0 and pointCount >= 2 and pointCount <= 512, "Invalid road entry")
    local name, points = read(nameLength), read(pointCount * 6)
    assert(not names[name], "Duplicate road name")
    local x1, y1, z1 = roadPoint(points, 1)
    local x2, y2, z2 = roadPoint(points, #points - 5)
    local row = {name, unsigned16(ll, lh) / 16, x1, y1, z1, x2, y2, z2, points}
    rows[i], names[name] = row, row
  end
  return rows, names
end

local function ensureCatalog()
  if catalog then return true end
  if catalogError then return false end
  local filename = "RouteEditorRoads.dat"
  local file, err = io.open(directory .. filename, "rb")
  if not file and UserLuaMediaPath and UserLuaMediaPath ~= directory then
    file, err = io.open(UserLuaMediaPath .. filename, "rb")
  end
  if not file and directory ~= "Common/UserLuaScripts/" then
    file, err = io.open("Common/UserLuaScripts/" .. filename, "rb")
  end
  if not file then
    catalogError = "Install RouteEditorRoads.dat beside RouteEditor.lua. " .. tostring(err)
    return false
  end
  -- Binary samples stay packed in strings. Only the small road index is decoded.
  local ok, rows, names = pcall(readRoadCatalog, file)
  file:close()
  if not ok then
    catalogError = "Could not read RouteEditorRoads.dat. " .. tostring(rows)
    print("[RouteEditor] " .. catalogError)
    return false
  end
  catalog, roadsByName = rows, names
  return true
end

local function xyz(vector)
  return {vector.x, vector.y, vector.z}
end

local function world(point)
  return vec.vector(point[1], point[2], point[3], 1)
end

local function distanceSquared(point, x, y, z)
  return (point.x - x)^2 + (point.y - y)^2 + (point.z - z)^2
end

-- Match geometry rather than assuming that a live road index is a path index.
local function roadName(index)
  if roadNames[index] ~= nil then return roadNames[index] or nil end
  if not ensureCatalog() then return end
  local length = Atlas.RoadLength(index)
  if type(length) ~= "number" or length <= 0 then return end
  local first = Atlas.RoadPositionAtDistanceAlong(index, 0)
  local last = Atlas.RoadPositionAtDistanceAlong(index, length)
  if not isObject(first) or not isObject(last) then return end
  local best, nextBest, name = math.huge, math.huge
  for _, row in ipairs(catalog) do
    local delta = math.abs(row[2] - length)
    if delta <= math.max(2, length * 0.015) then
      local a = distanceSquared(first, row[3], row[4], row[5])
      local b = distanceSquared(last, row[6], row[7], row[8])
      if a <= 9 and b <= 9 then
        local score = a + b + delta * delta
        if score < best then
          nextBest, best, name = best, score, row[1]
        elseif score < nextBest then
          nextBest = score
        end
      end
    end
  end
  if nextBest - best < 0.25 then name = nil end
  roadNames[index] = name
  return name
end

local function roadAt(position, maxHeightDifference)
  local index, distance = Atlas.ClosestRoadIndexAndDistanceAlong(position)
  if type(index) ~= "number" or index < 0 or index >= 65535 or type(distance) ~= "number" then return end
  local center = Atlas.RoadPositionAtDistanceAlong(index, distance)
  if not isObject(center) or math.abs(position.y - center.y) > (maxHeightDifference or 8) then return end
  local radius = math.max(7, (tonumber(Atlas.AverageRoadWidth(index)) or 0) * 0.5 + 2)
  if (position.x - center.x)^2 + (position.z - center.z)^2 > radius^2 then return end
  return index, distance, center
end

local function inFreeDrive()
  return gameStatus and not gameStatus.onlineSession
    and localPlayer and (localPlayer.inZap or isObject(localPlayer.currentVehicle))
    and not localPlayer.inCutscene
    and localPlayerManager and localPlayerManager.players and not localPlayerManager.players[1]
    and localPlayer.missionSupport and not localPlayer.missionSupport.hookedMission
    and Atlas and physics and vec
end

local freeRoamRestore

local function canChangeFreeRoam()
  return inFreeDrive() and not (dareSystem and dareSystem.isDareActive and dareSystem.isDareActive())
end

local function restoreFreeRoam()
  if not freeRoamRestore then return true end
  local restored = true
  for i = #freeRoamRestore, 1, -1 do
    local item = freeRoamRestore[i]
    if not pcall(item.set, item.previous) then restored = false end
  end
  freeRoamRestore = nil
  return restored
end

local function toggleFreeRoam()
  if freeRoamRestore then
    status = restoreFreeRoam() and "Free-roam traffic and cop events restored." or "Some free-roam settings could not be restored."
    return
  end
  if not canChangeFreeRoam() then
    status = "Use traffic controls in offline free roam."
    return
  end

  -- Stock civilian traffic exposes a setter only. Free roam normally has traffic enabled.
  if not (civilianTraffic and civilianTraffic.setTrafficOnOff and
      progressionSystem and progressionSystem.getTrafficEvents and TrafficEventsManager and TrafficEventsManager.SetEnable and
      PatrollingVehicleManager and PatrollingVehicleManager.Enable and PatrollingVehicleManager.IsEnabled and
      SuspiciousVehicleManager and SuspiciousVehicleManager.Enable and SuspiciousVehicleManager.IsEnabled) then
    status = "This build does not expose the free-roam traffic controls."
    return
  end
  local settings = {
    {set = civilianTraffic.setTrafficOnOff, previous = true},
    {set = TrafficEventsManager.SetEnable, previous = progressionSystem.getTrafficEvents() == true},
    {set = PatrollingVehicleManager.Enable, previous = PatrollingVehicleManager.IsEnabled()},
    {set = SuspiciousVehicleManager.Enable, previous = SuspiciousVehicleManager.IsEnabled()}
  }
  freeRoamRestore = {}
  for _, item in ipairs(settings) do
    freeRoamRestore[#freeRoamRestore + 1] = item
    if not pcall(item.set, false) then
      status = restoreFreeRoam() and "Could not disable traffic and cop events." or "Could not restore some free-roam settings."
      return
    end
  end
  status = "Civilian traffic and new cop events are disabled."
end

local restoreHotspots

local function showHotspots()
  if not restoreHotspots then return true end
  local restore = restoreHotspots
  restoreHotspots = nil
  local activitiesRestored = pcall(restore.activities)
  local garagesRestored = pcall(restore.garages, false)
  return activitiesRestored and garagesRestored
end

local function toggleHotspots()
  if restoreHotspots then
    status = showHotspots() and "Free-roam spots restored." or "Some free-roam spots could not be restored."
    return
  end
  if not canChangeFreeRoam() then
    status = "Use hotspot controls in offline free roam."
    return
  end
  local preview = feedbackSystem and feedbackSystem.previewScreen
  if not (activeChallenges and activeChallenges.disableActivities and activeChallenges.enableActivities
      and garage and garage.hide and preview) then
    status = "This build does not expose the hotspot controls."
    return
  end

  local prompted = preview.activityBeingPrompted
  if prompted then
    if prompted.hotspotType == "garage" then preview.hideGaragePrompt() end
    preview.hideActivityPrompt()
    if localPlayer.inZap then preview.hideZapPreview("hotspot") end
  end
  restoreHotspots = {activities = activeChallenges.enableActivities, garages = garage.hide}
  local activitiesHidden = pcall(activeChallenges.disableActivities)
  local garagesHidden = pcall(garage.hide, true)
  if activitiesHidden and garagesHidden then
    status = "Challenges, activities, dares, and garage spots hidden."
  else
    status = showHotspots() and "Could not hide all free-roam spots." or "Some free-roam spots could not be restored."
  end
end

function editor.freeRoam(action, desired)
  local available = not not canChangeFreeRoam()
  local message
  if action ~= "state" then
    if not available then
      message = "Use these controls in offline free drive."
    elseif action == "traffic" and desired ~= (freeRoamRestore ~= nil) then
      toggleFreeRoam()
      message = status
    elseif action == "hotspots" and desired ~= (restoreHotspots ~= nil) then
      toggleHotspots()
      message = status
    end
  end
  return available, freeRoamRestore ~= nil, restoreHotspots ~= nil, message
end

local function playerPlacementPosition()
  if not localPlayer.inZap then
    local position = localPlayer.position
    if isObject(position) then return position end
    return nil, "The player position is unavailable."
  end
  if localPlayer.zapTransition then return nil, "Wait for the Zap transition to finish." end
  if not zapcontroller or not zapcontroller.ZapCameraGetTargetPos then
    return nil, "The Zap reticle position is unavailable."
  end
  local position = zapcontroller.ZapCameraGetTargetPos()
  if not isObject(position) then return nil, "The Zap reticle position is unavailable." end
  return position
end

local function playerPlacementPose()
  local position, err = playerPlacementPosition()
  if not position then return nil, err end
  local heading = localPlayer.heading
  if localPlayer.inZap and zapcontroller.ZapCameraGetTargetHeading then
    local targetHeading = zapcontroller.ZapCameraGetTargetHeading()
    if type(targetHeading) == "number" then heading = targetHeading end
  end
  if type(heading) ~= "number" then return nil, "The placement heading is unavailable." end
  return position, heading
end

local function freeCameraAim()
  if RouteEditorBridge and RouteEditorBridge.pose then return RouteEditorBridge.pose() end
  if localPlayer.cameraMode ~= "FreeCam" then return nil, "Enter free camera to use its aim point." end
  local matrix = isObject(free_camera) and free_camera.matrix
  if not isObject(matrix) then return nil, "No active camera transform." end
  local origin, axis = matrix[3], matrix[2]
  if not isObject(origin) or not isObject(axis) then return nil, "No active camera transform." end
  local heading = vec.vector(-axis.x, -axis.y, -axis.z, 0)
  local reach = 400
  local params = {Position = origin, Heading = heading, Length = reach}
  local vehicle = localPlayer.currentVehicle
  local car = isObject(vehicle) and vehicle.gameVehicle
  if isObject(car) then params.IgnoreGameVehicles = {car} end
  -- IgnoreTrafficSystem takes a list of traffic handles in the PC binding.
  local hit = physics.LineCheck(params)
  local distance = isObject(hit) and hit.Intercept
  if type(distance) ~= "number" or distance <= 0 or distance >= reach then
    return nil, "Aim the center of the screen at a surface."
  end
  local position = vec.vector(
    origin.x + heading.x * distance, origin.y + heading.y * distance,
    origin.z + heading.z * distance, 1
  )
  return position, math.atan2(heading.x, heading.z)
end

local function worldGadget(entry, gadgetID, red, green, blue, scale, heading)
  scale = scale or 1
  return Marker:create({
    type = "World", gadgetID = gadgetID, localID = localPlayer.localID or 0,
    position = world(entry.position), heading = heading or entry.heading, facing = false,
    scale = vec.vector(scale, scale, scale, 1), colour = vec.vector(red, green, blue, 255),
    visible = true, fadedistance = 120, minalpha = 0, maxalpha = 255,
    introType = "Fade", outroType = "Fade"
  })
end

-- Width thresholds and regular/finish gadgets from the stock Checkpoint Gate style.
local gateSizes = {{75, 250, 248}, {66, 261, 262}, {54, 247, 249}, {45, 259, 260},
  {35, 60, 65}, {26, 59, 64}, {18, 58, 63}, {8, 57, 62}}
local function checkpointMarker(entry, finish)
  local width = entry.displayWidth
  if width == nil then
    local road = Atlas.ClosestRoadIndexAndDistanceAlong(world(entry.position))
    if type(road) == "number" and road >= 0 and road < 65535 then
      width = Atlas.AverageRoadWidth(road)
    end
  end
  if type(width) ~= "number" or width == 0 then width = 18 end
  local variant = finish and 3 or 2
  for _, gate in ipairs(gateSizes) do
    if width > gate[1] then return worldGadget(entry, gate[variant], 255, 255, 255) end
  end
  return worldGadget(entry, finish and 61 or 56, 255, 255, 255)
end

local function arrowMarker(entry)
  -- World gadgets use a different local forward axis from RouteArrowsManager.
  return worldGadget(entry, entry.modelId, 246, 196, 14, 1.5, entry.heading - math.pi / 2)
end

local function alignedRoadHeading(index, distance, heading)
  local transform = Atlas.RoadTransformationAtDistanceAlongAndDistanceAcross(index, distance, 0)
  local tangent = isObject(transform) and transform[2]
  if not isObject(tangent) or tangent.x^2 + tangent.z^2 == 0 then return heading end
  local dot = math.sin(heading) * tangent.x + math.cos(heading) * tangent.z
  local direction = dot < 0 and -1 or 1
  return math.atan2(tangent.x * direction, tangent.z * direction)
end

local function setCheckpointRoad(entry, position, snap)
  local index, distance, center = roadAt(position, 4)
  if not index then return false end
  entry.roadName = roadName(index)
  if snap then
    entry.position = xyz(center)
    entry.heading = alignedRoadHeading(index, distance, entry.heading)
  end
  return true
end

local function replaceMarker(handles, index, marker)
  if handles[index] then Marker:delete(handles[index]) end
  handles[index] = marker or nil
end

local function snapSelectedCheckpoint(index)
  local original = draft.checkpoints[index]
  if not original then return end
  local entry = history.copyEntry(original)
  if not setCheckpointRoad(entry, world(entry.position), true) then
    status = "No nearby road at the checkpoint's elevation."
    return
  end
  if history.sameEntry(original, entry) then return end
  history.record("checkpoint snap")
  draft.checkpoints[index] = entry
  if view.worldPreviews then replaceMarker(markers, index, checkpointMarker(entry)) end
  changed()
  minimapDirty = true
  status = "Checkpoint centered and aligned with the road."
end

-- Convert each decimal UID half without losing bits in the PC Lua number type.
local function hexWord(decimal)
  local high, low = 0, 0
  for i = 1, #decimal do
    low = low * 10 + decimal:byte(i) - 48
    high = high * 10 + math.floor(low / 65536)
    low = low % 65536
  end
  return string.format("%04x%04x", high, low)
end

local function createProp(entry)
  local params = {name = entry.name, matrix = vec.matrix(unpack(entry.matrix))}
  if entry.type == "RuntimeProp" and entry.high and entry.low then
    params.name = nil
    params.modelUID = "0x" .. hexWord(entry.high) .. hexWord(entry.low)
  end
  local handles = PropSystem.CreateRuntimeProps({params})
  local handle = isObject(handles) and handles[1]
  if handle and type(handle) ~= "boolean" and PropSystem.IsValidRuntimeProp(handle) then return handle end
end

local function deleteProp(handle)
  if handle and type(handle) ~= "boolean" and PropSystem.IsValidRuntimeProp(handle) then PropSystem.DeleteRuntimeProp(handle) end
end

function scripted.matrixValues(matrix)
  local values = {}
  for column = 0, 3 do
    for row = 0, 3 do values[#values + 1] = matrix[column][row] end
  end
  return values
end

function scripted.create(entry, scene)
  scene = scene or scripted
  if entry.type == "RuntimeProp" then
    local handle = createProp(entry)
    return handle and {prop = handle}
  end
  if not GameVehicleResource then return nil end
  local model = entry.previewModel or scene.fallbackModel
  if not model and entry.group == "Police" then model = 271 end
  if not model then
    local vehicle = localPlayer.currentVehicle or localPlayer.previousVehicle
    local car = isObject(vehicle) and vehicle.gameVehicle
    model = isObject(car) and car.model_id
  end
  if type(model) ~= "number" or model <= 0 or model >= 65535 then return nil end

  -- A mission vehicle request keeps the model resident for scripted spawning.
  if TrafficSpooler and TrafficSpooler.IsMissionVehicleLoaded and TrafficSpooler.RequestMissionVehicle
      and TrafficSpooler.ReleaseMissionVehicle then
    if not TrafficSpooler.IsMissionVehicleLoaded(model) then
      if not scene.requested[model] then
        TrafficSpooler.RequestMissionVehicle(model)
        scene.requested[model] = TrafficSpooler.ReleaseMissionVehicle
      end
      return nil, true
    end
  elseif VehicleLodSpooler and VehicleLodSpooler.IsVehicleLoaded
      and not VehicleLodSpooler.IsVehicleLoaded(model) then
    if not scene.requestedLod or not scene.requestedLod[model] then
      if scene.requestedLod then scene.requestedLod[model] = true end
      if scene ~= scripted or not scene.pending[entry] then VehicleLodSpooler.RequestVehicle(model) end
    end
    return nil, true
  end
  local vehicle = GameVehicleResource.create({
    Model_Id = model, Matrix = vec.matrix(unpack(entry.matrix)),
    SnapToTerrain = false, InitialVelocity = 0
  })
  return isObject(vehicle) and {vehicle = vehicle} or nil
end

function scripted.delete(item)
  if not item then return end
  if item.prop then deleteProp(item.prop) end
  if item.vehicle then GameVehicleResource.destroy(item.vehicle) end
end

function scripted.replace(index, entry)
  if scripted.enabled and scripted.native then
    scripted.refreshNative = true
    return true
  end
  pcall(scripted.delete, scripted.handles[index])
  scripted.handles[index] = nil
  local previous = draft.scripted[index]
  if previous then scripted.pending[previous] = nil end
  if entry and scripted.enabled then
    local ok, handle, waiting = pcall(scripted.create, entry)
    if ok then
      scripted.handles[index] = handle
      if waiting then scripted.pending[entry] = 200 end
      return handle or waiting
    end
  end
end

function scripted.updatePreviews()
  if not next(scripted.pending) then return end
  for index, entry in ipairs(draft.scripted) do
    local remaining = scripted.pending[entry]
    if remaining then
      local ok, handle, waiting = pcall(scripted.create, entry)
      if ok and handle then
        scripted.handles[index], scripted.pending[entry] = handle, nil
        status = "Scripted vehicle preview spawned."
      elseif ok and waiting and remaining > 1 then
        scripted.pending[entry] = remaining - 1
      else
        scripted.pending[entry] = nil
        status = "Vehicle preview unavailable. Check the model ID and try again."
      end
    end
  end
end

function scripted.clearNative()
  if scripted.nativeActive then
    AbandonedVehicles.Clear()
    scripted.nativeActive = false
  end
  scripted.refreshNative = false
end

function scripted.clear(releaseModels)
  scripted.clearNative()
  for _, handle in pairs(scripted.handles) do pcall(scripted.delete, handle) end
  scripted.handles, scripted.pending = {}, {}
  if releaseModels then
    for model, release in pairs(scripted.requested) do pcall(release, model) end
    scripted.requested = {}
  end
end

local function nativeScriptedItems(entries)
  local items = {}
  for i, entry in ipairs(entries) do
    if entry.type == "RuntimeProp" then
      items[i] = {type = entry.type, name = entry.name, low = entry.low, high = entry.high,
        matrix = vec.matrix(unpack(entry.matrix))}
    else
      items[i] = {type = entry.type, group = entry.group, damage = entry.damage,
        matrix = vec.matrix(unpack(entry.matrix))}
    end
  end
  return {Items = items}
end

function scripted.spawnAll()
  if scripted.native then
    scripted.clearNative()
    if #draft.scripted == 0 then return 0, 0 end
    -- Clear also owns cleanup of the native group's runtime props.
    scripted.nativeActive = true
    local ok, reason = pcall(AbandonedVehicles.Spawn, nativeScriptedItems(draft.scripted))
    if not ok or reason == false then
      scripted.clearNative()
      print("[RouteEditor] Native scripted spawn failed: " .. tostring(reason))
      return #draft.scripted, 0
    end
    return 0, 0
  end
  local missing, loading = 0, 0
  for i, entry in ipairs(draft.scripted) do
    if not scripted.replace(i, entry) then missing = missing + 1
    elseif scripted.pending[entry] then loading = loading + 1 end
  end
  return missing, loading
end

function scripted.toggleAll(modelText)
  if scripted.enabled then
    scripted.enabled = false
    scripted.clear(true)
    status = "Scripted previews despawned."
    return
  end
  if #draft.scripted == 0 then status = "There are no scripted placements."; return end
  if not view.worldPreviews then status = "Show world previews before spawning the scripted group."; return end
  scripted.native = AbandonedVehicles and AbandonedVehicles.Spawn and AbandonedVehicles.Clear
  local model = tonumber(modelText)
  if not scripted.native and modelText ~= "" and (not model or model <= 0 or model >= 65535 or model % 1 ~= 0) then
    status = "Enter a valid vehicle model ID for the preview."
    return
  end
  scripted.enabled, scripted.fallbackModel = true, model
  local missing, loading = scripted.spawnAll()
  if scripted.native then
    status = missing == 0 and "Scripted group sent to the game spawner." or "Scripted group unavailable. See Driver.log."
  else
    status = string.format("Scripted previews: %d spawned, %d loading, %d unavailable.",
      #draft.scripted - missing - loading, loading, missing)
  end
end

-- Work with 16-bit words to preserve all bits on the game's single-precision Lua.
local function decimalWord(hex)
  local high, low = tonumber(hex:sub(1, 4), 16), tonumber(hex:sub(5, 8), 16)
  local value = ""
  repeat
    local nextHigh = math.floor(high / 10)
    local combined = (high % 10) * 65536 + low
    value = tostring(combined % 10) .. value
    high, low = nextHigh, math.floor(combined / 10)
  until high == 0 and low == 0
  return value
end

local function propUID(name)
  local info = propType and propType[name]
  local uid = info and info.modelUID
  local hex = type(uid) == "string" and uid:match("^0[xX](%x+)$")
  if not hex or #hex > 16 then return end
  hex = string.rep("0", 16 - #hex) .. hex
  return decimalWord(hex:sub(9, 16)), decimalWord(hex:sub(1, 8))
end

function scripted.runtimeProp()
  local name = scripted.prop or view.prop
  local low, high = propUID(name)
  if not low or not high then return nil, "Choose a catalog prop with a model UID." end
  return {type = "RuntimeProp", name = name, low = low, high = high}
end

function scripted.entry(previous)
  if previous then
    local entry = {}
    for key, value in pairs(previous) do entry[key] = value end
    return entry
  end
  if scripted.category == "vehicle" then
    local damage = tonumber(scripted.damage)
    if not damage or damage ~= damage or damage < 0 or damage > 1 then
      return nil, "Enter damage between 0 and 1."
    end
    local model = tonumber(scripted.model)
    if scripted.model ~= "" and (not model or model <= 0 or model >= 65535 or model % 1 ~= 0) then
      return nil, "Enter a valid vehicle model ID for the preview."
    end
    return {type = "EditorVehicle", group = scripted.group, damage = damage,
      siren = scripted.siren or false, previewModel = model}
  end
  return scripted.runtimeProp()
end

local function clearSelectionHighlight()
  local handle = selectionHighlight.handle
  if handle then pcall(Marker.delete, Marker, handle) end
  selectionHighlight.entry, selectionHighlight.handle = nil, nil
end

local function updateSelectionHighlight(ready)
  local kind = view.section
  local entry = ready and view.open and view.highlightSelection
    and (kind == "props" or kind == "scripted") and draft[kind][view.selected]
  if not entry or not Marker then
    clearSelectionHighlight()
    return
  end

  -- A placement matrix stores its translation in slots 13 through 15.
  local x, y, z = entry.matrix[13], entry.matrix[14], entry.matrix[15]
  local current = selectionHighlight
  if current.entry == entry and current.x == x and current.y == y and current.z == z then return end
  clearSelectionHighlight()
  current.entry, current.x, current.y, current.z = entry, x, y, z

  -- Use the stock Target_arrow world marker.
  local ok, handle = pcall(Marker.create, Marker, {
    type = "World", gadgetID = 16, localID = localPlayer.localID or 0,
    position = vec.vector(x, y + 4, z, 1),
    scale = vec.vector(1, 1, 1, 0), colour = vec.vector(255, 255, 255, 255),
    visible = true, facing = true, fadedistance = 120, minalpha = 255, maxalpha = 255,
    introType = "Fade", outroType = "Fade"
  })
  if ok and handle then current.handle = handle end
end

local roadMinimapGadget, roadMinimapRadius = 38, 28

local function roadEndpointDistance(road, endpoint, x, y, z)
  return math.sqrt((road[endpoint] - x)^2 + (road[endpoint + 1] - y)^2 + (road[endpoint + 2] - z)^2)
end

local function connectedRoadEnd(road, neighbor, checkpoint)
  local function gap(endpoint)
    if neighbor then
      return math.min(
        roadEndpointDistance(road, endpoint, neighbor[3], neighbor[4], neighbor[5]),
        roadEndpointDistance(road, endpoint, neighbor[6], neighbor[7], neighbor[8]))
    end
    return roadEndpointDistance(road, endpoint, checkpoint[1], checkpoint[2], checkpoint[3])
  end
  if not neighbor and not checkpoint then return end
  local first, last = gap(3), gap(6)
  -- A close, unambiguous join is needed before overriding the stored direction in the preview.
  if math.min(first, last) > 20 or math.abs(first - last) < 3 then return end
  return first < last and 3 or 6
end

local function logicalRoadEntry(road, index)
  local previous, following = draft.roads[index - 1], draft.roads[index + 1]
  local first, last = draft.checkpoints[1], #draft.checkpoints > 1 and draft.checkpoints[#draft.checkpoints]
  local enter = connectedRoadEnd(road, previous and roadsByName[previous.road],
    index == 1 and first and first.position)
  local exit = connectedRoadEnd(road, following and roadsByName[following.road],
    index == #draft.roads and last and last.position)
  if enter and exit and enter == exit then return end
  if enter then return enter end
  if exit then return exit == 3 and 6 or 3 end
end

local function clearRoadHighlight()
  for _, handle in ipairs(roadHighlight) do pcall(Marker.delete, Marker, handle) end
  if roadHighlight.minimap then
    for _, handle in ipairs(roadHighlight.minimap) do pcall(Marker.delete, Marker, handle) end
  end
  roadHighlight = {}
end

local function updateRoadHighlight(ready)
  local entry = ready and view.open and view.section == "roads" and draft.roads[view.selected]
  if not entry or not Marker then
    if roadHighlight.entry then clearRoadHighlight() end
    return
  end
  if entry == roadHighlight.entry and entry.direction == roadHighlight.direction
      and view.selected == roadHighlight.index and draftChange == roadHighlight.revision
      and view.minimap == roadHighlight.showOnMinimap then return end
  if not ensureCatalog() then return end
  local road = roadsByName[entry.road]
  clearRoadHighlight()
  roadHighlight.entry, roadHighlight.direction = entry, entry.direction
  roadHighlight.index, roadHighlight.revision = view.selected, draftChange
  roadHighlight.showOnMinimap = view.minimap
  if not road then return end

  local function marker(offset, red, green, blue)
    local x, y, z = road[offset], road[offset + 1], road[offset + 2]
    local colour = vec.vector(red, green, blue, 255)
    local playerID = localPlayer.localID or 0
    local ok, handle = pcall(Marker.create, Marker, {
      type = "World", gadgetID = 16, localID = playerID,
      position = vec.vector(x, y + 5, z, 1),
      colour = colour, scale = vec.vector(1.6, 1.6, 1.6, 0),
      visible = true, facing = true, radius = 250, fadedistance = 220,
      minalpha = 255, maxalpha = 255, introType = "Fade", outroType = "Fade"
    })
    if ok and handle then roadHighlight[#roadHighlight + 1] = handle end
    if view.minimap then
      local mapOK, mapHandle = pcall(Marker.create, Marker, {
        type = "Minimap", gadgetID = roadMinimapGadget, localID = playerID,
        position = vec.vector(x, y, z, 1), colour = colour,
        radius = roadMinimapRadius, visible = true, canrotate = false, constrain = false, nofade = true
      })
      if mapOK and mapHandle then
        local endpoints = roadHighlight.minimap or {}
        endpoints[#endpoints + 1] = mapHandle
        roadHighlight.minimap = endpoints
      end
    end
  end
  local entrance = logicalRoadEntry(road, view.selected) or (entry.direction == "against" and 6 or 3)
  marker(entrance, 92, 255, 138)
  marker(entrance == 3 and 6 or 3, 255, 72, 72)
end

local function syncPreviewHud()
  -- The stock free camera turns the HUD layer off. Re-enable it only while
  -- this editor owns that camera and has markers to show.
  local inEditorCamera = cameraState and localPlayer and localPlayer.cameraMode == "FreeCam"
  local show = inEditorCamera and (next(markers) or next(arrowMarkers) or selectionHighlight.handle or roadHighlight[1])
    and Menu and GetHUDOn and GetHUDOn()
  if show and not previewHud then
    Menu.ShowHUD = 1
    previewHud = true
  elseif not show and previewHud then
    if inEditorCamera and Menu then Menu.ShowHUD = 0 end
    previewHud = false
  end
end

local function clearPreviews(keepModelRequests)
  for _, marker in pairs(markers) do pcall(Marker.delete, Marker, marker) end
  for _, marker in pairs(arrowMarkers) do pcall(Marker.delete, Marker, marker) end
  for _, handle in pairs(propHandles) do pcall(deleteProp, handle) end
  scripted.clear(not keepModelRequests)
  markers, arrowMarkers, propHandles = {}, {}, {}
  syncPreviewHud()
end

local function previewRoute()
  if testDrive.active then return end
  clearPreviews(true)
  minimapDirty = true
  local missing = 0
  for i, entry in ipairs(draft.checkpoints) do
    markers[i] = checkpointMarker(entry) or nil
    if not markers[i] then missing = missing + 1 end
  end
  for i, entry in ipairs(draft.arrows) do
    arrowMarkers[i] = arrowMarker(entry) or nil
    if not arrowMarkers[i] then missing = missing + 1 end
  end
  for i, entry in ipairs(draft.props) do
    propHandles[i] = createProp(entry)
    if not propHandles[i] then missing = missing + 1 end
  end
  if scripted.enabled then missing = missing + scripted.spawnAll() end
  status = missing > 0 and (missing .. " previews unavailable. Refresh after the game loads the models.") or "World previews refreshed."
end

local function restoreProps()
  local restored, missing = 0, 0
  for i, entry in ipairs(draft.props) do
    pcall(deleteProp, propHandles[i])
    local ok, handle = pcall(createProp, entry)
    propHandles[i] = ok and handle or nil
    if propHandles[i] then restored = restored + 1 else missing = missing + 1 end
  end
  if scripted.enabled and scripted.native then
    local hasProps
    for _, entry in ipairs(draft.scripted) do
      if entry.type == "RuntimeProp" then hasProps = true; break end
    end
    if hasProps then
      local failed = scripted.spawnAll()
      status = failed == 0 and string.format("%d regular props restored. Scripted group respawn requested. %d regular props unavailable.", restored, missing)
        or "Could not restore the scripted group. See Driver.log."
      return
    end
  elseif scripted.enabled then
    for i, entry in ipairs(draft.scripted) do
      if entry.type == "RuntimeProp" then
        if scripted.replace(i, entry) then restored = restored + 1 else missing = missing + 1 end
      end
    end
  end
  status = string.format("%d prop previews restored to their saved transforms. %d unavailable.", restored, missing)
end

local function toggleWorldPreviews()
  view.worldPreviews = not view.worldPreviews
  if view.worldPreviews then
    previewRoute()
  else
    scripted.enabled = false
    clearPreviews()
    status = "World previews hidden."
  end
end

local function placeEntry(kind, position, heading, replaceIndex)
  local index = replaceIndex or #draft[kind] + 1
  local entry = {position = xyz(position), heading = heading}
  local previous = replaceIndex and draft[kind][replaceIndex]
  local snapped
  if kind == "checkpoints" then
    if previous then
      entry.roadWidth, entry.displayWidth, entry.distance = previous.roadWidth, previous.displayWidth, previous.distance
    end
    local onRoad = setCheckpointRoad(entry, position, view.snapCheckpoints)
    snapped = onRoad and view.snapCheckpoints
  elseif kind == "arrows" then
    if previous then
      entry.checkpointStart, entry.checkpointEnd, entry.horizontalArrow =
        previous.checkpointStart, previous.checkpointEnd, previous.horizontalArrow
    end
    entry.modelId = tonumber(view.arrow)
    local supported = false
    for _, model in ipairs(arrowModels) do
      if model == entry.modelId then supported = true; break end
    end
    if not supported then
      status = "Choose an arrow model from the list."
      return
    end
  else
    local name = previous and previous.name or view.prop
    if kind == "scripted" then
      local err
      entry, err = scripted.entry(previous)
      if not entry then status = err; return end
      name = entry.name
    else
      entry = {name = name}
    end
    if kind == "props" and (not propType or not propType[name]) then
      status = "Unknown prop type: " .. tostring(name)
      return
    end
    entry.matrix = scripted.matrixValues(alignMatrix(position, heading))
  end
  if previous and history.sameEntry(previous, entry) then return end
  history.record((replaceIndex and "move in " or "placement in ") .. kind)
  if kind == "scripted" and draft[kind][index] then scripted.pending[draft[kind][index]] = nil end
  draft[kind][index] = entry
  changed()
  view.section, view.selected = kind, index
  minimapDirty = true
  status = string.format("Saved %s entry %d.", kind, index)
  if view.worldPreviews then
    local previewed
    if kind == "checkpoints" or kind == "arrows" then
      local handles = kind == "checkpoints" and markers or arrowMarkers
      local makeMarker = kind == "checkpoints" and checkpointMarker or arrowMarker
      previewed = makeMarker(entry)
      replaceMarker(handles, index, previewed)
    elseif kind == "scripted" then
      previewed = scripted.replace(index, entry)
    else
      deleteProp(propHandles[index])
      propHandles[index] = nil
      previewed = createProp(entry)
      propHandles[index] = previewed
    end
    if not previewed and (kind ~= "scripted" or scripted.enabled) then status = status .. " Preview unavailable here." end
  end
  if kind == "checkpoints" and view.snapCheckpoints then
    status = status .. (snapped and " Snapped to road center." or " No nearby road to snap to.")
  end
end

local function capture(kind, replaceIndex, getPose)
  local position, heading = (getPose or playerPlacementPose)()
  if not position then status = heading; return end
  if kind == "roads" then
    local index, distance = roadAt(position, 4)
    local name = index and roadName(index)
    if not name then status = "No matching AI road at that position and elevation."; return end
    local transform = Atlas.RoadTransformationAtDistanceAlongAndDistanceAcross(index, distance, 0)
    local tangent = isObject(transform) and transform[2]
    if not isObject(tangent) then status = "The road direction is unavailable here."; return end
    local against = math.sin(heading) * tangent.x + math.cos(heading) * tangent.z < 0
    local entryIndex = replaceIndex or #draft.roads + 1
    local previous = draft.roads[entryIndex]
    local entry = {road = name, direction = against and "against" or "with",
      roadWidth = previous and previous.roadWidth, displayWidth = previous and previous.displayWidth}
    if previous and history.sameEntry(previous, entry) then return end
    history.record(replaceIndex and "road replacement" or "road addition")
    draft.roads[entryIndex] = entry
    changed()
    view.selected, minimapDirty = entryIndex, true
    status = "Saved road " .. name .. "."
    return
  end
  placeEntry(kind, position, heading, replaceIndex)
end

function editor.rotateSelected(kind, index, angle)
  local original = draft[kind][index]
  if not original or angle % (2 * math.pi) == 0 then return end
  history.record("rotation in " .. kind)
  local entry = history.copyEntry(original)
  if kind == "scripted" then scripted.pending[original] = nil end
  draft[kind][index] = entry
  if entry.matrix then
    entry.matrix = {unpack(original.matrix)}
    local sine, cosine = math.sin(angle), math.cos(angle)
    for i = 1, 9, 4 do
      local x, z = entry.matrix[i], entry.matrix[i + 2]
      entry.matrix[i] = cosine * x + sine * z
      entry.matrix[i + 2] = cosine * z - sine * x
    end
  else
    entry.heading = entry.heading + angle
  end

  if view.worldPreviews then
    if kind == "checkpoints" then replaceMarker(markers, index, checkpointMarker(entry))
    elseif kind == "arrows" then replaceMarker(arrowMarkers, index, arrowMarker(entry))
    elseif kind == "scripted" then scripted.replace(index, entry)
    elseif kind == "props" then
      local handle = propHandles[index]
      if handle and PropSystem.UpdateRuntimeProp then
        local ok = pcall(PropSystem.UpdateRuntimeProp, handle, {matrix = vec.matrix(unpack(entry.matrix))})
        if not ok then
          deleteProp(handle)
          propHandles[index] = createProp(entry)
        end
      else
        deleteProp(handle)
        propHandles[index] = createProp(entry)
      end
    end
  end
  minimapDirty = true
  status = "Rotated selected placement."
  changed()
end

function editor.readPreviewTransform(kind, index)
  local entry = draft[kind][index]
  local transform
  local item = kind == "scripted" and scripted.handles[index]
  local prop = (kind == "props" and propHandles[index]) or (item and item.prop)
  if prop and PropSystem.GetRuntimePropTransform then
    transform = PropSystem.GetRuntimePropTransform(prop)
  elseif item and item.vehicle then
    transform = item.vehicle.matrix
  end
  if not isObject(transform) then status = "The selected placement has no live transform."; return end
  local edited = history.copyEntry(entry)
  edited.matrix = scripted.matrixValues(transform)
  if history.sameEntry(entry, edited) then return end
  history.record("saved live transform")
  draft[kind][index] = edited
  changed()
  minimapDirty = true
  status = "Saved the live preview transform."
end

local function numbers(values)
  local result = {}
  for i, value in ipairs(values) do result[i] = string.format("%.9g", value) end
  return table.concat(result, ", ")
end

local function routeSource(name)
  local format = string.format
  local function numberField(key, value)
    return value and format(", %s = %.9g", key, value) or ""
  end
  local lines = {"routes = routes or {}", "local name = " .. format("%q", name),
    "routes[name] = {", "  checkpoints = {"}
  for _, entry in ipairs(draft.checkpoints) do
    local road = entry.roadName and ", roadName = " .. format("%q", entry.roadName) or ""
    local fields = numberField("roadWidth", entry.roadWidth) .. numberField("displayWidth", entry.displayWidth)
      .. numberField("distance", entry.distance)
    lines[#lines + 1] = format("    {position = vec.vector(%s, 1), heading = %.9g%s%s},",
      numbers(entry.position), entry.heading, road, fields)
  end
  lines[#lines + 1] = "  },\n  roads = {"
  for _, entry in ipairs(draft.roads) do
    local fields = numberField("roadWidth", entry.roadWidth) .. numberField("displayWidth", entry.displayWidth)
    lines[#lines + 1] = format("    {road = %q, direction = %q%s},", entry.road, entry.direction, fields)
  end
  lines[#lines + 1] = "  },\n  arrows = {"
  for _, entry in ipairs(draft.arrows) do
    local range = numberField("checkpointStart", entry.checkpointStart) .. numberField("checkpointEnd", entry.checkpointEnd)
    local horizontal = entry.horizontalArrow ~= nil and ", horizontalArrow = " .. tostring(entry.horizontalArrow) or ""
    lines[#lines + 1] = format("    {position = vec.vector(%s, 1), heading = %.9g, modelId = %d%s%s},",
      numbers(entry.position), entry.heading, entry.modelId, range, horizontal)
  end
  lines[#lines + 1] = "  }\n}"
  if #draft.props > 0 then
    lines[#lines + 1] = "missionProps = missionProps or {}\nmissionProps[name] = {"
    for _, entry in ipairs(draft.props) do
      lines[#lines + 1] = format("  {name = %q, matrix = vec.matrix(%s)},", entry.name, numbers(entry.matrix))
    end
    lines[#lines + 1] = "}"
  end
  if #draft.scripted > 0 then
    lines[#lines + 1] = "Draft_" .. name:gsub("[^%w_]", "_"):sub(1, 50) .. "Items = { Items = {"
    for _, entry in ipairs(draft.scripted) do
      if entry.type == "EditorVehicle" then
        local siren = entry.siren == nil and "" or ", siren = " .. tostring(entry.siren)
        lines[#lines + 1] = format("  {type = %q, group = %q, damage = %.9g%s, matrix = vec.matrix(%s)},",
          entry.type, entry.group, entry.damage, siren, numbers(entry.matrix))
      else
        lines[#lines + 1] = format("  {type = %q, name = %q, low = %q, high = %q, matrix = vec.matrix(%s)},",
          entry.type, entry.name, entry.low, entry.high, numbers(entry.matrix))
      end
    end
    lines[#lines + 1] = "} }"
  end
  return table.concat(lines, "\n") .. "\n"
end

local function routeNameForExport()
  local name = draft.name:match("^%s*(.-)%s*$")
  return name ~= "" and name or "Untitled route"
end

local function exportRoute()
  local name = routeNameForExport()
  local stem = "RouteEditor_" .. name:gsub("[^%w_-]", "_"):sub(1, 55)
  local suffix, path = 1, directory .. stem .. ".lua"
  local existing = io.open(path, "rb")
  while existing do
    existing:close()
    suffix = suffix + 1
    path = directory .. stem .. "_" .. suffix .. ".lua"
    existing = io.open(path, "rb")
  end
  local output, err = io.open(path, "wb")
  if not output then status = tostring(err); return end
  local ok, writeError = output:write(routeSource(name))
  local closed, closeError = output:close()
  if not ok or not closed then
    if os and os.remove then os.remove(path) end
    status = "Export failed: " .. tostring(writeError or closeError)
    return
  end
  status = "Exported " .. path
end

local function setCamera(enabled)
  if enabled then
    if cameraState or localPlayer.cameraMode == "FreeCam" then return end
    if localPlayer.inZap or not isObject(localPlayer.currentVehicle) then
      status = "Return to a car to enter free camera."
      return
    end
    local state = {previous = localPlayer.cameraMode}
    setActiveCamera("FreeCam", 0)
    if localPlayer.cameraMode ~= "FreeCam" then
      allowFreeCam(true)
      state.enabled = true
      setActiveCamera("FreeCam", 0)
    end
    if localPlayer.cameraMode == "FreeCam" then
      cameraState = state
      status = "Free camera active. Press F6 to resume camera controls."
    else
      if state.enabled then allowFreeCam(false) end
      status = "Free camera was unavailable."
    end
  elseif cameraState then
    if localPlayer and localPlayer.cameraMode == "FreeCam" then
      setActiveCamera(cameraState.previous, 0)
    end
    if cameraState.enabled then allowFreeCam(false) end
    cameraState = nil
  end
end

local function previewHandles(kind)
  if kind == "checkpoints" then return markers end
  if kind == "arrows" then return arrowMarkers end
  if kind == "props" then return propHandles end
  if kind == "scripted" then return scripted.handles end
end

local function removeEntry(kind, index)
  if not draft[kind][index] then return end
  local handles = previewHandles(kind)
  if handles then
    if kind == "scripted" then
      scripted.replace(index, nil)
    elseif kind == "props" then
      deleteProp(handles[index])
    else
      replaceMarker(handles, index, nil)
    end
    for i = index, #draft[kind] do handles[i] = handles[i + 1] end
  end
  history.record("removal in " .. kind)
  table.remove(draft[kind], index)
  changed()
  view.selected = math.max(1, math.min(index, #draft[kind]))
  minimapDirty = true
  status = "Entry removed."
end

local function moveEntry(kind, from, to)
  local entries = draft[kind]
  if not to or to % 1 ~= 0 or to < 1 or to > #entries then
    status = "Choose a destination from 1 to " .. #entries .. "."
    return
  end
  if from == to or not entries[from] then return end
  history.record("reorder in " .. kind)
  local entry = table.remove(entries, from)
  table.insert(entries, to, entry)
  changed()

  local handles = previewHandles(kind)
  if handles then
    local handle = handles[from]
    local step = from < to and 1 or -1
    for i = from, to - step, step do handles[i] = handles[i + step] end
    handles[to] = handle
  end
  view.section, view.selected, view.moveTo = kind, to, ""
  status = "Entry moved to position " .. to .. "."
end

local function roadIconPosition(name)
  local row = roadsByName[name]
  if not row then return end
  if not row.iconPosition then
    local points, count = row[9], #row[9] / 6
    local left = (math.floor((count + 1) / 2) - 1) * 6 + 1
    local right = (math.ceil((count + 1) / 2) - 1) * 6 + 1
    local x1, y1, z1 = roadPoint(points, left)
    local x2, y2, z2 = roadPoint(points, right)
    row.iconPosition = {(x1 + x2) / 2, (y1 + y2) / 2, (z1 + z2) / 2}
  end
  return row.iconPosition
end

local function focusZapOnEntry(kind, entry)
  if not canChangeFreeRoam() or not localPlayer.inZap
      or localPlayer.cameraMode == "FreeCam" or localPlayer.zapReturning then
    status = "Enter Shift in offline free roam before focusing on a placement."
    return
  end
  if type(localPlayer.ZapTransitionToPoint) ~= "function" then
    status = "This build does not expose Shift camera transitions."
    return
  end
  if localPlayer.zapTransition and not localPlayer.zapToPointActive then
    status = "Wait for the current Shift transition to finish."
    return
  end

  local position
  if kind == "roads" then
    if not ensureCatalog() then status = catalogError; return end
    position = roadIconPosition(entry.road)
  elseif entry.matrix then
    position = {entry.matrix[13], entry.matrix[14], entry.matrix[15]}
  else
    position = entry.position
  end
  if not position then
    status = "The selected entry has no known position."
    return
  end
  local target = world(position)
  localPlayer:ZapTransitionToPoint(target, 0)
  zapFocus = {player = localPlayer, target = target, groundLevel = true}
  status = "Moving the Shift reticle to the selected entry."
end

local function finishZapFocus(ready)
  local focus = zapFocus
  if not focus then return end
  local player = focus.player
  if player ~= localPlayer or not ready then zapFocus = nil; return end
  if player.zapTransition or player.zapToPointActive then return end

  -- Stock Shift uses the city map at higher levels and the minimap below level 5.
  local level = zapcontroller and zapcontroller.getZapLevel and zapcontroller.getZapLevel()
  if type(level) ~= "number" and zap and zap.getZapLevel then level = zap.getZapLevel() end
  if focus.groundLevel and player.inZap and not player.zapReturning and level ~= 1 and player.SetZapLevel then
    focus.groundLevel = false
    player:SetZapLevel(1, nil, true, {disableZapFlash = true})
    if zapcontroller and zapcontroller.setActionPoinTracking then
      zapcontroller.setActionPoinTracking(focus.target, 0, 0, player.localID or 0)
    end
    return
  end
  zapFocus = nil
  if player.cameraMode ~= "FreeCam" and (not player.inZap or type(level) ~= "number" or level < 5)
      and player.minimapSupport and player.minimapSupport.show then
    player.minimapSupport:show()
  end
end

local minimapStyle = {
  checkpoints = {73, 255, 220, 0, 24},
  arrows = {70, 255, 220, 0, 40},
  roads = {roadMinimapGadget, 60, 150, 255, roadMinimapRadius},
  props = {195, 255, 255, 255, 28},
  scripted = {288, 255, 255, 255, 28}
}

local function clearMinimap()
  for _, mark in pairs(minimapMarkers) do pcall(Marker.delete, Marker, mark.handle) end
  minimapMarkers = {}
  minimapDirty, lastMinimapPosition = true, nil
end

local function updateMinimap(ready, position)
  if not ready or not view.minimap then
    if next(minimapMarkers) or lastMinimapPosition then clearMinimap() end
    return
  end
  if not position then return end
  if not minimapDirty and lastMinimapPosition
    and (position.x - lastMinimapPosition[1])^2 + (position.z - lastMinimapPosition[3])^2 < 6400 then return end
  minimapDirty, lastMinimapPosition = false, xyz(position)
  local desired, seen = {}, {}
  local function nearby(key, point, kind, heading, offset)
    if not point or seen[key] then return end
    seen[key] = true
    offset = offset or 1
    local x, y, z = point[offset], point[offset + 1], point[offset + 2]
    local distance = (position.x - x)^2 + (position.z - z)^2
    if distance <= 810000 then
      desired[#desired + 1] = {key = key, x = x, y = y, z = z, kind = kind, distance = distance, heading = heading}
    end
  end
  for _, entry in ipairs(draft.checkpoints) do nearby(entry, entry.position, "checkpoints") end
  for _, entry in ipairs(draft.arrows) do nearby(entry, entry.position, "arrows", entry.heading) end
  if #draft.roads > 0 and ensureCatalog() then
    for _, entry in ipairs(draft.roads) do nearby(entry.road, roadIconPosition(entry.road), "roads") end
  end
  for _, entry in ipairs(draft.props) do nearby(entry, entry.matrix, "props", nil, 13) end
  for _, entry in ipairs(draft.scripted) do nearby(entry, entry.matrix, "scripted", nil, 13) end
  table.sort(desired, function(a, b) return a.distance < b.distance end)

  local keep = {}
  for i = 1, math.min(96, #desired) do keep[desired[i].key] = desired[i] end
  for key, mark in pairs(minimapMarkers) do
    local item = keep[key]
    if not item or item.x ~= mark.x or item.y ~= mark.y or item.z ~= mark.z or item.heading ~= mark.heading then
      pcall(Marker.delete, Marker, mark.handle)
      minimapMarkers[key] = nil
    end
  end
  for i = 1, math.min(96, #desired) do
    local item = desired[i]
    if not minimapMarkers[item.key] then
      local style = minimapStyle[item.kind]
      local handle = Marker:create({
        type = "Minimap", localID = localPlayer.localID or 0, gadgetID = style[1],
        colour = vec.vector(style[2], style[3], style[4], 255), radius = style[5],
        position = vec.vector(item.x, item.y, item.z, 1), heading = item.heading,
        visible = true, canrotate = item.heading ~= nil,
        constrain = false, nofade = true
      })
      if handle then
        item.handle = handle
        minimapMarkers[item.key] = item
      end
    end
  end
end

local function enqueue(action, needsWorld)
  queue[#queue + 1] = {action = action, needsWorld = needsWorld}
end

function editor.syncDraft()
  return routeSource(draft.name)
end

local function sameScriptedModel(first, second)
  if first.type ~= second.type then return false end
  if first.type == "EditorVehicle" then return first.group == second.group end
  return first.name == second.name and first.low == second.low and first.high == second.high
end

local function sameMatrix(first, second)
  for i = 1, 16 do
    if math.abs(first[i] - second[i]) > 0.001 then return false end
  end
  return true
end

function history.refreshDraft()
  view.optionsEntry, view.options = nil, nil
  view.selected = math.max(1, math.min(view.selected, #draft[view.section]))
  view.moveTo = ""
  minimapDirty = true
  if view.worldPreviews then previewRoute() end
end

function history.step(redo)
  local source = redo and history.redo or history.undo
  local target = redo and history.undo or history.redo
  local step = table.remove(source)
  if not step then return end
  history.push(target, history.capture(step.label))
  draft, view.section, view.selected = step.draft, step.section, step.selected
  changed()
  history.refreshDraft()
  status = (redo and "Redid " or "Undid ") .. step.label .. "."
end

function editor.applySyncDraft(updated)
  local matched, assigned = {}, {}
  for i, original in ipairs(draft.scripted) do
    if original.previewModel then
      local function keepPreview(index, entry)
        entry.previewModel = original.previewModel
        matched[i], assigned[index] = true, true
      end
      local atIndex = updated.scripted[i]
      if atIndex and not assigned[i] and sameScriptedModel(original, atIndex) and sameMatrix(original.matrix, atIndex.matrix) then
        keepPreview(i, atIndex)
      else
        for index, entry in ipairs(updated.scripted) do
          if not assigned[index] and sameScriptedModel(original, entry) and sameMatrix(original.matrix, entry.matrix) then
            keepPreview(index, entry)
            break
          end
        end
      end
    end
  end
  if #updated.scripted == #draft.scripted then
    for i, entry in ipairs(updated.scripted) do
      local original = draft.scripted[i]
      if not assigned[i] and not matched[i] and sameScriptedModel(original, entry) then
        entry.previewModel = original.previewModel
      end
    end
  end
  if history.sameDraft(updated) then return end
  history.record("Live Sync update from WPF")
  draft = updated
  history.refreshDraft()
end

function testDrive.report(id, kind, value)
  if id then print("[Route link test] DSFT1\t" .. id .. "\t" .. kind .. "\t" .. tostring(value):gsub("[%c]", " ")) end
end

function testDrive.clearGrid()
  for _, marker in pairs(testDrive.gridMarkers) do pcall(Marker.delete, Marker, marker) end
  testDrive.gridMarkers = {}
end

function testDrive.usableCar(car)
  if not isObject(car) or type(car.teleport) ~= "function" or car.inTrailer then return false end
  local vehicle = car.gameVehicle
  return isObject(vehicle) and vehicle.isValid ~= false
    and (tonumber(vehicle.damage) or 0) < 1 and (tonumber(car.damage) or 0) < 1
end

function testDrive.reusableCar()
  local previous = localPlayer.previousVehicle
  if localPlayer.inZap and testDrive.usableCar(previous) then return previous end
  local current = localPlayer.currentVehicle
  if testDrive.usableCar(current) then return current end
end

function testDrive.carState()
  if not testDrive.reusableCar() then return "none" end
  return localPlayer.inZap and "return" or "current"
end

function testDrive.modelAvailable(model)
  local car = testDrive.reusableCar()
  if car and car.gameVehicle.model_id == model then return true end
  return (VehicleLodSpooler and VehicleLodSpooler.IsVehicleLoaded and VehicleLodSpooler.IsVehicleLoaded(model))
    or (TrafficSpooler and TrafficSpooler.IsMissionVehicleLoaded and TrafficSpooler.IsMissionVehicleLoaded(model))
end

function testDrive.refreshCars(id)
  assert(canChangeFreeRoam(), "Load offline free drive to list cars.")
  local candidates, cars = {}, {}
  for model in pairs(vehicleStats or {}) do candidates[model] = true end
  local car = testDrive.reusableCar()
  if car and car.gameVehicle.model_id then candidates[car.gameVehicle.model_id] = true end
  for vehicle in pairs(vehicleManager and vehicleManager.vehiclesByGameVehicle or {}) do
    if isObject(vehicle) and vehicle.isValid ~= false and not vehicle.parentVehicle and vehicle.model_id then
      candidates[vehicle.model_id] = true
    end
  end
  for model in pairs(candidates) do
    if type(model) == "number" and model % 1 == 0 and model > 0 and model < 65535 then
      local stats = vehicleStats and vehicleStats[model]
      local name = stats and stats.Picture1
      cars[#cars + 1] = {model = model, name = type(name) == "string" and name:gsub("_", " ") or "Model",
        loaded = not not testDrive.modelAvailable(model)}
    end
  end
  table.sort(cars, function(left, right) return left.name == right.name and left.model < right.model or left.name < right.name end)
  testDrive.cars = cars
  for _, car in ipairs(cars) do testDrive.report(id, "car", car.model .. " " .. (car.loaded and "1" or "0") .. " " .. car.name) end
  testDrive.report(id, "cars", #cars)
  if not id then testDrive.note = string.format("Found %d car models.", #cars) end
end

function testDrive.spawnScene(run)
  if not run.spawnPlacements then return end
  for _, entry in ipairs(run.course.props) do
    local ok, handle = pcall(createProp, entry)
    if ok and handle then run.scene.handles[#run.scene.handles + 1] = {prop = handle}
    else run.missing = run.missing + 1 end
  end
  if #run.course.scripted == 0 then return end
  if AbandonedVehicles and AbandonedVehicles.Spawn and AbandonedVehicles.Clear then
    run.scene.native = true
    local ok, result = pcall(AbandonedVehicles.Spawn, nativeScriptedItems(run.course.scripted))
    if ok and result ~= false then return end
    pcall(AbandonedVehicles.Clear)
    run.scene.native = false
    print("[RouteEditor] Native test placements failed: " .. tostring(result))
  end
  for _, entry in ipairs(run.course.scripted) do run.scene.pending[entry] = true end
end

function testDrive.loadScene(run, now)
  for entry in pairs(run.scene.pending) do
    local ok, handle, waiting = pcall(scripted.create, entry, run.scene)
    if ok and handle then
      run.scene.handles[#run.scene.handles + 1] = handle
      run.scene.pending[entry] = nil
    elseif not ok or not waiting or now >= run.placementsUntil then
      run.missing = run.missing + 1
      run.scene.pending[entry] = nil
    end
  end
  if next(run.scene.pending) then return end
  run.phase, run.go = "countdown", now + 3
  local detail = "On the grid. Countdown started."
  if run.missing > 0 then
    detail = detail .. " " .. run.missing .. " placements could not spawn."
    testDrive.note = detail
    print("[RouteEditor] " .. detail)
  end
  testDrive.report(run.id, "countdown", detail)
end

-- Layouts from spawnvehiclesstate.lua and phasemanagervehiclespawning.lua.
-- Group entries are {checkpoint index, vehicle count, gridMaxVehicles}.
testDrive.gridStyles = {
  [1] = {{1, 8, 8}},
  [3] = {{1, 4, 4}, {2, 4, 4}},
  [4] = {{1, 1, 4}, {2, 7, 4}},
  [6] = {{1, 2, 2}, {2, 2, 2}, {3, 2, 2}, {4, 2, 2}}
}
testDrive.gridModes = {
  {"pure race", "Pure Race (Classic Race)"},
  {"sprint race", "Sprint Race (Sprint GP)"},
  {"circuit race", "Circuit Race (Shift Race)"},
  {"team circuit race", "Team Circuit Race (Team Rush)", 1, 0},
  {"checkpoint rush", "Checkpoint Rush", 1, 0},
  {"burning rubber", "Burning Rubber (Relay Race)", 1, 0},
  {"takedown", "Takedown", 4},
  {"trail blazer", "Trailblazer"},
  {"tag", "Tag"},
  {"rush down", "Rush Down (Blitz)", 3},
  {"tug of war", "Tug of War (Capture the Flag)", 1, 0},
  {"qualifying alleyway", "Qualifying: Alleyway Rush"},
  {"qualifying barrelroll", "Qualifying: Barrel Roll"},
  {"qualifying drift", "Qualifying: Drift"},
  {"qualifying drivermadness", "Qualifying: Driver Madness", 3, 0, true},
  {"qualifying fiathunt", "Qualifying: Fiat Hunt"},
  {"qualifying highwayrush", "Qualifying: Highway Rush"},
  {"qualifying jump", "Qualifying: Jump"},
  {"qualifying marathon", "Qualifying: Drive Far"},
  {"qualifying overtake", "Qualifying: Overtake Cars"},
  {"qualifying propsmasher", "Qualifying: Prop Smasher"},
  {"qualifying ramptruckrodeo", "Qualifying: Ramp Truck Rodeo"},
  {"qualifying smash", "Qualifying: Smash Props", 3, 0, true}
}

function testDrive.gridMode(key)
  for _, mode in ipairs(testDrive.gridModes) do
    if mode[1] == key then return mode end
  end
  return testDrive.gridModes[1]
end

function testDrive.grid(anchor, model, count, size, stagger)
  assert(Spawn and Spawn.Spawn and type(model) == "number", "Grid spawning is unavailable for this car.")
  local vehicles = {}
  for i = 1, count or 8 do vehicles[i] = {modelID = model, shaderParams = {[0] = 0}} end
  local matrices = Spawn.Spawn({
    type = "Grid", matricesOnly = true, position = world(anchor.position), heading = anchor.heading,
    gridSpacing = 10, staggeredGridSpacing = stagger or 6, gridMaxVehicles = size or 8, vehicles = vehicles
  })
  assert(type(matrices) == "table" and #matrices > 0, "Driver could not calculate the grid here.")
  return matrices
end

function testDrive.preview(plan, id)
  assert(canChangeFreeRoam(), "Use offline free drive to preview the grid.")
  local car = testDrive.reusableCar()
  local useCurrent = plan.model and not testDrive.modelAvailable(plan.model)
  local model = not useCurrent and plan.model or (car and car.gameVehicle.model_id)
  assert(model, "No usable car for grid preview. Select a loaded model, or use Start to load the selected car.")
  local mode = testDrive.gridMode(plan.gridMode)
  local anchors = plan.gridAnchors or {plan.anchor}
  local style = mode[3] or 1
  if mode[5] then
    local count = plan.gridAnchorCount or #anchors
    if mode[1] == "qualifying smash" and plan.gridAnchorCount and (count == 3 or count == 5) then
      count = count - 1
    end
    assert(count == 2 or count == 4, "This Qualifying grid needs two or four anchors.")
    style = count == 4 and 6 or 3
  end
  local matrices = {}
  for _, group in ipairs(testDrive.gridStyles[style]) do
    -- Takedown and Rush Down load multiplayer positions A and B in reverse checkpoint order.
    local checkpoint = group[1]
    if mode[1] == "takedown" or mode[1] == "rush down" then checkpoint = 3 - checkpoint end
    local anchor = anchors[checkpoint]
    assert(anchor, "Add a second grid checkpoint or capture a second grid anchor.")
    local positions = testDrive.grid(anchor, model, group[2], group[3], mode[4])
    assert(#positions == group[2], "Driver returned an incomplete grid group.")
    for _, matrix in ipairs(positions) do matrices[#matrices + 1] = matrix end
  end
  testDrive.clearGrid()
  for i, matrix in ipairs(matrices) do
    local position, forward = matrix[3], matrix[2]
    local heading = math.atan2(forward.x, forward.z)
    local pose = {position = xyz(position), heading = heading}
    local x, y, z = position.x, position.y, position.z
    testDrive.gridMarkers[i] = worldGadget(pose, 78, 111, 223, 255, 0.65, heading - math.pi / 2)
    testDrive.report(id, "slot", string.format("%d %.9g %.9g %.9g %.9g", i, x, y, z, heading))
  end
  testDrive.note = string.format("Grid preview ready (%d slots).", #matrices)
  if useCurrent then testDrive.note = testDrive.note .. " Using the current car until the selected model loads." end
  testDrive.report(id, "grid", useCurrent and (#matrices .. " current") or #matrices)
end

function testDrive.keepProtection(run)
  if not run.protectionKey or userUpdateFunctions[run.protectionKey] then return end
  -- Let any stock Shift protection expire on its own. Only remove the timer this run adds.
  run.car:addTemporaryInvulnerability(math.huge)
  run.protectionUpdate = userUpdateFunctions[run.protectionKey].func
end

function testDrive.stop(message)
  local run = testDrive.active
  if not run then return end
  testDrive.active = nil
  local protection = run.protectionKey and userUpdateFunctions[run.protectionKey]
  if protection and protection.func == run.protectionUpdate then
    pcall(run.car.removeTemporaryInvulnerability, run.car)
  end
  if run.braked then pcall(run.car.unlockEmergencyBrakes, run.car) end
  if run.callback then pcall(checkpointTracker.removeCheckpoint, run.tracker, run.callback) end
  if run.tracked then pcall(checkpointTracker.removeTracker, run.tracker) end
  if run.trackerAdded and checkpointTracker.trackerAdded == run.trackerAdded then
    checkpointTracker.trackerAdded = run.oldTrackerAdded
    if not run.trackerWasActive then checkpointTracker.checkpointTrackerActive = false end
  end
  if run.scene.native then pcall(AbandonedVehicles.Clear) end
  for _, handle in ipairs(run.scene.handles) do pcall(scripted.delete, handle) end
  for model, release in pairs(run.scene.requested) do pcall(release, model) end
  if run.requestedCar and not run.attached and localPlayer
      and (not run.pickup or localPlayer.currentVehicle ~= run.pickup) then
    if run.phase == "carLoading" or not localPlayer.inZap then
      if run.originalModel then pcall(TrafficSpooler.SetAsPlayerVehicle, run.originalModel) end
      if run.pickup and run.pickup.delete then pcall(run.pickup.delete, run.pickup) end
    elseif not run.startedInShift and not localPlayer.zapTransition then
      local original = run.originalCar
      if testDrive.usableCar(original) and original.position
          and spoolsystem.IsLocationResident(original.position) then
        pcall(TrafficSpooler.SetAsPlayerVehicle, run.originalModel)
        pcall(localPlayer.SetZapLevel, localPlayer, 0, original, true, {disableZapFlash = true})
      end
    end
  end
  if run.gate then pcall(Marker.delete, Marker, run.gate) end
  for _, marker in pairs(run.arrows) do pcall(Marker.delete, Marker, marker) end
  if run.race then
    pcall(RouteArrowsManager.ClearArrows, run.localID)
    pcall(RaceManager.RemoveRace, run.race)
  end
  if message then
    testDrive.note = message
    testDrive.report(run.id, "stopped", message)
  end
  if canChangeFreeRoam() and view.worldPreviews then pcall(previewRoute) end
end

function testDrive.placeCar(run, matrix)
  run.car.gameVehicle.speed = 0
  run.car:teleport(matrix)
  run.car.gameVehicle.speed = 0
end

function testDrive.travel(run, matrix, nextStage)
  run.phase, run.destination, run.nextStage = "loading", matrix[3], nextStage
  run.loadingUntil = g_NetworkTime + 20
  testDrive.placeCar(run, matrix)
end

function testDrive.nextGate(run)
  if run.callback then
    checkpointTracker.removeCheckpoint(run.tracker, run.callback)
    run.callback = nil
  end
  if run.gate then Marker:delete(run.gate); run.gate = nil end
  local entry = run.course.checkpoints[run.index]
  run.hit = false
  run.callback = function() run.hit = run.hit or g_NetworkTime end
  checkpointTracker.addCheckpoint(run.tracker, {toolData = run.checkpoints[run.index]}, run.callback)
  run.gate = checkpointMarker(entry, run.index == #run.checkpoints and run.lap == run.laps)
end

function testDrive.enterCar(run, car, now)
  run.targetCar, run.phase, run.pickupUntil = car, "switching", now + 15
  localPlayer:SetZapLevel(0, car, true, {disableZapFlash = true})
end

function testDrive.locationReady(position)
  return spoolsystem.IsLocationResident(position) and (not spoolsystem.IsStalled or not spoolsystem.IsStalled())
end

function testDrive.start(plan, id)
  assert(canChangeFreeRoam() and localPlayer.cameraMode ~= "FreeCam", "Use offline free drive to start.")
  assert(not testDrive.active, "Stop the current test drive before starting another.")
  local fromShift = not not localPlayer.inZap
  if fromShift then
    assert(not localPlayer.zapTransition and not localPlayer.zapReturning, "Wait for the Shift transition to finish.")
  end
  local car = testDrive.reusableCar()
  assert(plan.model or car, "No usable current or Shift return car. Select a car model for the test drive.")
  assert(type(g_NetworkTime) == "number" and checkpointTracker and checkpointTracker.addTracker,
    "The game checkpoint tracker is unavailable.")
  local course = plan.course
  assert(#course.checkpoints > 0, "Add at least one course checkpoint.")
  assert(#course.checkpoints <= 32 and #course.arrows <= 50 and #course.roads <= 128,
    "Test Drive supports up to 32 checkpoints, 50 arrows and 128 roads.")
  if #course.roads > 0 then
    for i, arrow in ipairs(course.arrows) do
      local first, last = arrow.checkpointStart or 0, arrow.checkpointEnd or 0
      assert(first == 0 or last == 0 or (first <= #course.checkpoints and last <= #course.checkpoints),
        "Arrow " .. i .. " refers to a checkpoint outside the course.")
    end
  end
  local checkpoints = {}
  for i, entry in ipairs(course.checkpoints) do
    local position = world(entry.position)
    local name = entry.roadName
    if not name or name == "" then
      local index = Atlas.ClosestRoadIndexAndDistanceAlong(position)
      name = type(index) == "number" and index >= 0 and index < 65535 and roadName(index)
    end
    assert(name, "No road name for checkpoint " .. i .. ". Snap it to a road or enter its road name.")
    checkpoints[i] = {position = position, heading = entry.heading, roadName = name,
      roadWidth = entry.roadWidth, distance = entry.distance}
  end
  local tracker = {coreData = {actor = {ID = "Route Test Drive"}}}
  repeat tracker.coreData.taskObjectID = checkpointTracker.getCheckpointID()
  until not checkpointTracker.trackerAdded(tracker)
  local run = {id = id, course = course, checkpoints = checkpoints, car = car, arrows = {}, index = 1, lap = 1,
    laps = plan.laps, localID = localPlayer.localID or 0, tracker = tracker, startedInShift = fromShift,
    spawnPlacements = plan.spawnPlacements ~= false, missing = 0,
    scene = {handles = {}, pending = {}, requested = {}, requestedLod = {}}}
  testDrive.active, testDrive.lastPlan = run, plan
  testDrive.result, testDrive.note = nil, nil
  testDrive.clearGrid()
  clearPreviews()
  minimapDirty = true

  local function atGrid()
    run.startMatrix = run.startMatrix or testDrive.grid(plan.anchor, run.car.gameVehicle.model_id)[1]
    testDrive.placeCar(run, run.startMatrix)
    GameVehicleResource.resetDamage({gameVehicle = run.car.gameVehicle})
    run.protectionKey = tostring(run.car.gameVehicle) .. " invulnerablity"
    testDrive.keepProtection(run)
    if #course.roads > 0 and #course.arrows > 0 then
      local arrows = {}
      for i, entry in ipairs(course.arrows) do
        arrows[i] = {position = world(entry.position), heading = entry.heading, modelId = entry.modelId,
          checkpointStart = entry.checkpointStart, checkpointEnd = entry.checkpointEnd}
      end
      run.race = RaceManager.CreateRace()
      RaceManager.AddRoute(run.race, course.roads)
      RaceManager.AddCheckpoints(run.race, checkpoints)
      RaceManager.SetLapCount(run.race, run.laps)
      RaceManager.AddRacer(run.race, run.car.gameVehicle)
      RouteArrowsManager.AddArrows(run.localID, run.race, course.roads, arrows)
      RouteArrowsManager.SetTarget(run.localID, run.race, run.car.gameVehicle)
      RouteArrowsManager.HideArrows(run.localID, false)
    else
      for i, entry in ipairs(course.arrows) do run.arrows[i] = arrowMarker(entry) end
    end
    testDrive.spawnScene(run)
    run.phase, run.placementsUntil = "placements", g_NetworkTime + 8
    testDrive.loadScene(run, g_NetworkTime)
  end

  local function driveToGrid()
    run.braked = true
    run.car:lockEmergencyBrakes(0)
    testDrive.report(id, "loading", "Moving to the starting grid.")
    local anchor = setYRotation(plan.anchor.heading)
    anchor[3] = world(plan.anchor.position)
    testDrive.travel(run, anchor, atGrid)
  end

  if plan.model and (fromShift or not car or plan.model ~= car.gameVehicle.model_id) then
    assert(vehicleManager and vehicleManager.spawnVehicle and localPlayer.SetZapLevel
      and zapcontroller and zapcontroller.setActionPoinTracking and spoolsystem and spoolsystem.IsLocationResident
      and TrafficSpooler and TrafficSpooler.SetAsPlayerVehicle and TrafficSpooler.IsPlayerVehicleLoaded,
      "Driver's garage loading or Shift controls are unavailable.")
    run.originalCar, run.originalModel = car, car and car.gameVehicle.model_id
    run.requestedCar, run.phase, run.pickupUntil = plan.model, "carLoading", g_NetworkTime + 30
    run.anchor, run.onPickup = world(plan.anchor.position), atGrid
    run.heading, run.plan = plan.anchor.heading, plan
    TrafficSpooler.SetAsPlayerVehicle(plan.model)
    testDrive.report(id, "loading", "Loading the selected car.")
  elseif fromShift then
    assert(localPlayer.SetZapLevel and zapcontroller and zapcontroller.setActionPoinTracking
      and spoolsystem and spoolsystem.IsLocationResident, "Driver's Shift controls are unavailable.")
    local position = car.position or car.gameVehicle.position
    assert(isObject(position), "The return car's location is unavailable. Select a car model for the test drive.")
    run.returnPosition, run.onPickup = position, driveToGrid
    run.phase, run.pickupUntil = "returnLoading", g_NetworkTime + 30
    testDrive.report(id, "loading", "Returning to your car from Shift.")
    if not testDrive.locationReady(position) then
      zapcontroller.setActionPoinTracking(position, car.heading or 0, 0, run.localID)
    end
  else
    driveToGrid()
  end
end

function testDrive.tick(ready)
  if not ready then testDrive.clearGrid() end
  local run = testDrive.active
  if not run then return end
  if not ready or not canChangeFreeRoam() then
    testDrive.stop("Test Drive stopped. Use offline free drive.")
    return
  end
  local now = g_NetworkTime
  if run.phase == "returnLoading" then
    if not localPlayer.inZap or not testDrive.usableCar(run.car) then
      testDrive.stop("The Shift return car is no longer available. Select a car model for the test drive.")
    elseif not localPlayer.zapTransition and testDrive.locationReady(run.returnPosition) then
      testDrive.enterCar(run, run.car, now)
    elseif now >= run.pickupUntil then
      testDrive.stop("Driver did not finish streaming the return car. Select a car model for the test drive.")
    end
    return
  elseif run.phase == "carLoading" then
    local inShift = not not localPlayer.inZap
    if inShift ~= run.startedInShift or (not inShift and run.originalCar and localPlayer.currentVehicle ~= run.originalCar) then
      testDrive.stop("Test Drive stopped because the current car changed.")
    elseif TrafficSpooler.IsPlayerVehicleLoaded() then
      if not inShift then localPlayer:SetZapLevel(2, nil, true, {forcedOut = true, disableZapFlash = true}) end
      zapcontroller.setActionPoinTracking(run.anchor, run.heading, 0, run.localID)
      run.phase, run.pickupUntil, run.focusUntil = "gridLoading", now + 30, now + 0.5
      testDrive.report(run.id, "loading", "Moving the Shift reticle to the starting grid.")
    elseif now >= run.pickupUntil then
      testDrive.stop("Driver did not finish loading the selected car.")
    end
    return
  elseif run.phase == "gridLoading" then
    if now >= run.focusUntil and localPlayer.inZap and not localPlayer.zapTransition and testDrive.locationReady(run.anchor) then
      run.startMatrix = testDrive.grid(run.plan.anchor, run.requestedCar)[1]
      run.pickup = vehicleManager.spawnVehicle({modelID = run.requestedCar, matrix = run.startMatrix, initialVelocity = 0})
      assert(isObject(run.pickup) and isObject(run.pickup.gameVehicle), "Driver could not spawn the selected car.")
      if GameVehicleResource.setCharacterSpoolingEntityIndex then
        for i = 1, 3 do GameVehicleResource.setCharacterSpoolingEntityIndex(run.pickup.gameVehicle, i, "-1") end
      end
      testDrive.report(run.id, "loading", "Entering the selected car at the starting grid.")
      testDrive.enterCar(run, run.pickup, now)
    elseif now >= run.pickupUntil then
      testDrive.stop("Driver did not finish streaming the starting grid.")
    end
    return
  elseif run.phase == "switching" then
    local current = localPlayer.currentVehicle
    if not localPlayer.inZap and isObject(current) and current.gameVehicle == run.targetCar.gameVehicle then
      run.car, run.attached = current, true
      if run.pickup then
        run.braked = true
        current:lockEmergencyBrakes(0)
        current.gameVehicle.speed = 0
      end
      if localPlayer.buildZapReturn then pcall(localPlayer.buildZapReturn, localPlayer) end
      run.onPickup()
    elseif now >= run.pickupUntil then
      testDrive.stop(run.pickup and "Driver spawned the car but did not attach the player."
        or "Driver did not attach you to the Shift return car.")
    end
    return
  end
  if localPlayer.inZap or localPlayer.currentVehicle ~= run.car then
    testDrive.stop("Test Drive stopped. Stay in the same car.")
    return
  end
  testDrive.keepProtection(run)
  if run.id and run.phase == "driving" and now >= run.nextTimeReport and not run.hit then
    testDrive.report(run.id, "time", string.format("%.3f", now - run.started))
    run.nextTimeReport = now + 0.5
  end
  if run.phase == "loading" then
    if not spoolsystem or not spoolsystem.IsLocationResident or spoolsystem.IsLocationResident(run.destination) then
      run.nextStage()
    elseif now > run.loadingUntil then
      testDrive.stop("The starting area did not finish loading.")
    end
  elseif run.phase == "placements" then
    testDrive.loadScene(run, now)
  elseif run.phase == "countdown" and now >= run.go then
    testDrive.nextGate(run)
    run.oldTrackerAdded = checkpointTracker.trackerAdded
    run.trackerWasActive = checkpointTracker.checkpointTrackerActive
    run.trackerAdded = function(task) return task and run.oldTrackerAdded(task) end
    checkpointTracker.trackerAdded = run.trackerAdded
    checkpointTracker.addTracker(run.tracker, run.car.gameVehicle)
    run.tracked = true
    run.phase, run.started, run.nextTimeReport = "driving", now, now + 0.5
    run.car:unlockEmergencyBrakes()
    run.braked = false
    testDrive.report(run.id, "go", "Timing started.")
  elseif run.phase == "driving" and run.hit then
    if run.index < #run.checkpoints or run.lap < run.laps then
      if run.index == #run.checkpoints then run.index, run.lap = 1, run.lap + 1
      else run.index = run.index + 1 end
      testDrive.nextGate(run)
    else
      local elapsed = run.hit - run.started
      testDrive.stop()
      testDrive.result, testDrive.note = elapsed, nil
      testDrive.report(run.id, "finish", string.format("%.3f", elapsed))
    end
  end
end

function editor.testDrive(action, id, plan)
  if action == "stop" then
    testDrive.stop("Test Drive stopped.")
    testDrive.report(id, "stopped", "Test Drive stopped.")
    return
  elseif action == "hide" then
    testDrive.clearGrid()
    testDrive.report(id, "hidden", "Grid preview hidden.")
    return
  end
  if canChangeFreeRoam() then testDrive.report(id, "carState", testDrive.carState()) end
  local operation = action == "cars" and testDrive.refreshCars
    or action == "preview" and testDrive.preview or testDrive.start
  local ok, err
  if action == "cars" then ok, err = pcall(operation, id)
  else ok, err = pcall(operation, plan, id) end
  if not ok then
    if action == "preview" then testDrive.clearGrid()
    elseif action == "start" and testDrive.active and testDrive.active.id == id then testDrive.stop() end
    testDrive.note = tostring(err)
    testDrive.report(id, action == "preview" and "gridError" or "error", err)
  elseif id and plan then
    testDrive.gridModeSelection = plan.gridMode or testDrive.gridModeSelection
    testDrive.plan = plan
    testDrive.modelSelection = plan.model
    testDrive.spawnPlacements = plan.spawnPlacements ~= false
  end
end

local function update()
  local ready = inFreeDrive()
  if testDrive.active or (not ready and next(testDrive.gridMarkers)) then
    local testOK, testError = pcall(testDrive.tick, ready)
    if not testOK then testDrive.stop(reportError(testError)) end
  end
  finishZapFocus(ready)
  if (freeRoamRestore or restoreHotspots) and not canChangeFreeRoam() then
    restoreFreeRoam()
    showHotspots()
  end
  if not ready and (cameraState or next(markers) or next(arrowMarkers) or next(propHandles) or scripted.enabled) then
    scripted.enabled = false
    clearPreviews()
    pcall(setCamera, false)
    cameraState = nil
  end
  local actions = queue
  queue = {}
  for _, request in ipairs(actions) do
    if request.needsWorld and not ready then
      status = "Use placement and capture in offline free drive."
    else
      local ok, reason = xpcall(request.action, reportError)
      if not ok then status = tostring(reason) end
    end
  end
  if ready and RouteEditorBridge and RouteEditorBridge.sync then
    local ok, message = pcall(RouteEditorBridge.sync, draftChange, editor.syncDraft, editor.applySyncDraft)
    if message then status = ok and message or ("Live Sync error: " .. tostring(message)) end
  end
  if ready and scripted.refreshNative then
    local missing = scripted.spawnAll()
    if missing > 0 then status = "Scripted group unavailable. See Driver.log." end
  end
  if ready then scripted.updatePreviews() end
  updateSelectionHighlight(ready)
  updateRoadHighlight(ready)
  syncPreviewHud()
  local position
  if ready and view.minimap then
    position = playerPlacementPosition()
  end
  updateMinimap(ready, position)
end

local function text(value)
  (ImGui.TextUnformatted or ImGui.Text)(tostring(value))
end

local function input(label, value)
  if not ImGui.InputText or view.inputFailed then return value end
  local ok, first, second = pcall(ImGui.InputText, label, value, 256)
  if not ok then
    view.inputFailed = true
    status = "Text fields unavailable. Use RouteEditor.set in the Hook console."
  elseif type(second) == "string" then
    return second
  elseif type(first) == "string" then
    return first
  end
  return value
end

local function button(label, action, needsWorld)
  if ImGui.Button(label) then enqueue(action, needsWorld) end
end

local routeOptionFields = {
  checkpoints = {{"roadWidth", "Road width"}, {"displayWidth", "Display width"}, {"distance", "Distance"}},
  arrows = {{"checkpointStart", "Start checkpoint"}, {"checkpointEnd", "End checkpoint"}}
}

local function drawRouteOptions(kind, index, entry)
  local fields = routeOptionFields[kind]
  if view.optionsEntry ~= entry then
    view.optionsEntry = entry
    view.options = {horizontalArrow = entry.horizontalArrow}
    for _, field in ipairs(fields) do
      local value = entry[field[1]]
      view.options[field[1]] = value == nil and "" or string.format("%.9g", value)
    end
  end

  local options = view.options
  local isArrow = kind == "arrows"
  text(isArrow and "Optional arrow fields" or "Optional checkpoint fields")
  for _, field in ipairs(fields) do
    if ImGui.SetNextItemWidth then ImGui.SetNextItemWidth(100) end
    options[field[1]] = input(field[2] .. "##routeOption" .. index, options[field[1]])
  end
  text(isArrow and "Blank omits the field. Checkpoints are numbered from 1." or "Blank omits the field.")
  if isArrow then
    local horizontal = options.horizontalArrow
    local label = horizontal == nil and "Unset" or tostring(horizontal)
    if ImGui.Button("Horizontal arrow: " .. label .. "###routeOptionHorizontal") then
      if horizontal == nil then options.horizontalArrow = true
      elseif horizontal then options.horizontalArrow = false
      else options.horizontalArrow = nil end
    end
  end
  button("Apply optional fields", function()
    if draft[kind][index] ~= entry then return end
    local values = {}
    local limit = 2^23 - 2
    for _, field in ipairs(fields) do
      local key, label = field[1], field[2]
      local raw = options[key]
      if raw:find("%S") then
        local number = tonumber(raw)
        if not number or number ~= number or math.abs(number) >= limit
          or (isArrow and (number < 0 or number % 1 ~= 0)) then
          status = isArrow and ("Enter a non-negative integer for " .. label .. ".")
            or ("Enter a valid number for " .. label .. ".")
          return
        end
        values[key] = number
      end
    end
    local edited = history.copyEntry(entry)
    local different = isArrow and entry.horizontalArrow ~= options.horizontalArrow
    for _, field in ipairs(fields) do
      local key = field[1]
      different = different or entry[key] ~= values[key]
      edited[key] = values[key]
    end
    if not different then return end
    if isArrow then edited.horizontalArrow = options.horizontalArrow end
    history.record("optional fields in " .. kind)
    draft[kind][index], view.optionsEntry = edited, edited
    changed()
    if not isArrow and edited.displayWidth ~= entry.displayWidth and view.worldPreviews then
      replaceMarker(markers, index, checkpointMarker(edited))
    end
    status = "Updated optional fields."
  end, true)
end

function testDrive.drawStatus()
  local run = testDrive.active
  if not run then
    if testDrive.result then text(string.format("Finished in %.2f s", testDrive.result)) end
    if testDrive.note then text(testDrive.note) end
  elseif run.phase == "driving" then
    text(string.format("%.2f s   Lap %d/%d   Checkpoint %d/%d", g_NetworkTime - run.started,
      run.lap, run.laps, run.index, #run.checkpoints))
  elseif run.phase == "countdown" then
    text("Starting in " .. tostring(math.max(1, math.ceil(run.go - g_NetworkTime))))
  elseif run.phase == "returnLoading" then
    text("Returning to your car from Shift...")
  elseif run.phase == "carLoading" then
    text("Loading the selected car...")
  elseif run.phase == "gridLoading" then
    text("Streaming the starting grid...")
  elseif run.phase == "switching" then
    text("Entering the selected car...")
  elseif run.phase == "placements" then
    text("Loading route placements...")
  else
    text("Waiting for the starting area to load...")
  end
end

local function drawFreeRoamControls()
  button((freeRoamRestore and "Traffic: OFF" or "Traffic: ON") .. "###trafficToggle", toggleFreeRoam)
  button((restoreHotspots and "Events & Garages: OFF" or "Events & Garages: ON") .. "###hotspotsToggle", toggleHotspots)
end

function testDrive.captureAnchor(index)
  if not canChangeFreeRoam() then testDrive.note = "Use offline free drive."; return end
  local position, heading = playerPlacementPose()
  if not position then testDrive.note = heading; return end
  local anchor = {position = xyz(position), heading = heading}
  testDrive.anchors = testDrive.anchors or {}
  testDrive.anchors[index] = anchor
  testDrive.selectedGridAnchor = index
  if index == 1 then testDrive.anchor = anchor end
  testDrive.note = string.format("Grid anchor %d captured for the in-game draft.", index)
end

function testDrive.drawControls()
  testDrive.drawStatus()
  drawFreeRoamControls()
  if testDrive.active or testDrive.result then
    button("Restart Test Drive", function()
      testDrive.stop()
      editor.testDrive("start", nil, testDrive.lastPlan)
    end, true)
    ImGui.SameLine()
    if testDrive.active then
      button("Stop Test Drive", function() editor.testDrive("stop") end)
    elseif ImGui.Button("Dismiss result") then
      testDrive.result, testDrive.note = nil, nil
    end
    return
  end
  local mode = testDrive.gridMode(testDrive.gridModeSelection)
  if ImGui.BeginCombo and ImGui.Selectable then
    if ImGui.BeginCombo("Grid preview mode", mode[2]) then
      for _, choice in ipairs(testDrive.gridModes) do
        if ImGui.Selectable(choice[2], choice == mode) then testDrive.gridModeSelection = choice[1] end
      end
      ImGui.EndCombo()
    end
  elseif ImGui.Button("Grid preview mode: " .. mode[2] .. "###testGridMode") then
    for i, choice in ipairs(testDrive.gridModes) do
      if choice == mode then
        testDrive.gridModeSelection = (testDrive.gridModes[i + 1] or testDrive.gridModes[1])[1]
        break
      end
    end
  end
  local captureLocation = localPlayer and localPlayer.inZap and "Shift reticle" or "car"
  if testDrive.anchor and (mode[3] == 3 or mode[3] == 4) then
    local count = #testDrive.anchors
    local maxAnchors = mode[5] and 4 or 2
    local visibleCount = math.min(count, maxAnchors)
    local selected = math.min(testDrive.selectedGridAnchor or 1, visibleCount)
    text(string.format("Captured grid anchors: %d / %s", visibleCount, mode[5] and "2 or 4" or "2"))
    if visibleCount > 1 then
      if ImGui.BeginCombo and ImGui.Selectable then
        if ImGui.BeginCombo("Grid anchor", "Anchor " .. selected) then
          for i = 1, visibleCount do
            if ImGui.Selectable("Anchor " .. i, i == selected) then selected = i end
          end
          ImGui.EndCombo()
        end
      elseif ImGui.Button("Grid anchor: " .. selected .. "###testGridAnchor") then
        selected = selected % visibleCount + 1
      end
      testDrive.selectedGridAnchor = selected
    end
    button("Recapture anchor " .. selected .. " at " .. captureLocation, function()
      testDrive.captureAnchor(selected)
    end, true)
    if count < maxAnchors then
      button("Capture grid anchor " .. (count + 1), function() testDrive.captureAnchor(count + 1) end, true)
    end
    if count > 1 then
      button("Clear additional grid anchors", function()
        testDrive.anchors, testDrive.selectedGridAnchor = {testDrive.anchor}, 1
      end)
    end
  else
    button("Capture grid anchor at " .. captureLocation, function() testDrive.captureAnchor(1) end, true)
  end
  if testDrive.anchor then testDrive.laps = input("Laps##testDrive", testDrive.laps) end
  button("Refresh car list", function() editor.testDrive("cars") end, true)
  local model = testDrive.modelSelection
  local carState = canChangeFreeRoam() and testDrive.carState() or "none"
  local canReuse = carState ~= "none"
  local currentLabel = carState == "return" and "Current car (Shift return)" or "Current car"
  local label = model and ("Model " .. model) or (canReuse and currentLabel or "Select a car model")
  for _, car in ipairs(testDrive.cars or {}) do
    if car.model == model then label = car.name .. " (" .. model .. ")"; break end
  end
  if ImGui.BeginCombo and ImGui.Selectable then
    if ImGui.BeginCombo("Test car", label) then
      if canReuse then
        if ImGui.Selectable(currentLabel, not model) then testDrive.modelSelection = nil end
      else
        text("Current car unavailable")
      end
      for _, car in ipairs(testDrive.cars or {}) do
        if ImGui.Selectable(car.name .. " (" .. car.model .. ")" .. (car.loaded and " - loaded" or ""), car.model == model) then
          testDrive.modelSelection = car.model
        end
      end
      ImGui.EndCombo()
    end
  elseif ImGui.Button("Test car: " .. label .. "###testCar") then
    local nextModel, following
    for _, car in ipairs(testDrive.cars or {}) do
      if not model or following then nextModel = car.model; break end
      following = car.model == model
    end
    local first = testDrive.cars and testDrive.cars[1]
    testDrive.modelSelection = nextModel or (not canReuse and first and first.model) or nil
  end
  if ImGui.Button(testDrive.spawnPlacements and "Spawn route placements: On" or "Spawn route placements: Off") then
    testDrive.spawnPlacements = not testDrive.spawnPlacements
  end
  local source = testDrive.anchor and {course = draft, anchor = testDrive.anchor, laps = tonumber(testDrive.laps),
    gridAnchors = testDrive.anchors} or testDrive.plan
  if source then
    local plan = {course = source.course, anchor = source.anchor, laps = source.laps,
      model = testDrive.modelSelection, spawnPlacements = testDrive.spawnPlacements,
      gridMode = testDrive.gridModeSelection or source.gridMode,
      gridAnchors = source.gridAnchors, gridAnchorCount = source.gridAnchorCount}
    text(testDrive.anchor and "Course: in-game draft" or ("Course: " .. plan.course.name))
    if model or canReuse then
      button("Preview starting grid", function() editor.testDrive("preview", nil, plan) end, true)
      ImGui.SameLine()
      button("Start Test Drive", function()
        if not plan.laps or plan.laps < 1 or plan.laps > 99 or plan.laps % 1 ~= 0 then
          testDrive.note = "Enter a whole lap count from 1 to 99."
          return
        end
        if testDrive.anchor then plan.course = deepCopy(plan.course) end
        editor.testDrive("start", nil, plan)
      end, true)
    else
      text("No usable current or Shift return car. Select a model to start.")
    end
    if testDrive.plan and testDrive.anchor then
      button("Use WPF course and grid", function()
        testDrive.anchor, testDrive.anchors, testDrive.selectedGridAnchor = nil, nil, nil
        testDrive.gridModeSelection = testDrive.plan.gridMode
      end)
    end
  end
  if next(testDrive.gridMarkers) then
    button("Hide starting grid preview", function() editor.testDrive("hide") end)
  end
end

local sections = history.sections

local function readPropMeshList()
  local name = "RouteEditorPropMeshes.dat"
  local input = io.open(directory .. name, "rb")
  if not input and UserLuaMediaPath and UserLuaMediaPath ~= directory then
    input = io.open(UserLuaMediaPath .. name, "rb")
  end
  if not input and directory ~= "Common/UserLuaScripts/" then
    input = io.open("Common/UserLuaScripts/" .. name, "rb")
  end
  if not input then return end
  local data = input:read(16384)
  input:close()
  if not data or not data:match("^DSFPROP1\r?\n") then return end
  local models = {}
  for model in data:gmatch("[^\r\n]+") do models[model] = true end
  return models
end

local function drawPropChoices(forScripted)
  view.propSearch = input("Find prop by name", view.propSearch)
  local current = forScripted and (scripted.prop or view.prop) or view.prop
  text("Selected model: " .. current)
  if not propType then return end
  if not view.propMeshListRead then
    view.propMeshes = readPropMeshList()
    view.propMeshListRead = true
  end
  if not view.propMeshes then
    text("Install game tools from WPF with a city archive loaded to browse prop models.")
    return
  end
  if not savedPropNames then
    savedPropNames = {}
    for name in pairs(view.propMeshes) do
      if propType[name] then savedPropNames[#savedPropNames + 1] = name end
    end
    table.sort(savedPropNames)
  end

  if view.propSearch ~= view.lastPropSearch then
    local terms = {}
    for term in view.propSearch:lower():gmatch("[%w]+") do terms[#terms + 1] = term end
    view.lastPropSearch, view.propMatches = view.propSearch, {}
    for _, name in ipairs(savedPropNames) do
      local normalized = name:lower():gsub("[^%w]", "")
      local matches = true
      for _, term in ipairs(terms) do
        if not normalized:find(term, 1, true) then matches = false; break end
      end
      if matches then view.propMatches[#view.propMatches + 1] = name end
    end
  end
  if #view.propMatches == 0 then text("No matching props."); return end

  local function rows(limit)
    for i = 1, math.min(limit, #view.propMatches) do
      local name = view.propMatches[i]
      local label = name .. "##routeProp"
      local clicked
      if ImGui.Selectable then clicked = ImGui.Selectable(label, name == current)
      else clicked = ImGui.Button(label) end
      if clicked then
        if forScripted then
          scripted.prop = name
        else
          view.prop = name
        end
      end
    end
  end
  if ImGui.BeginChild and ImGui.EndChild then
    local visible = ImGui.BeginChild(forScripted and "ScriptedPropSearch" or "RegularPropSearch", 0, 110, true)
    local ok, err = true
    if visible then ok, err = pcall(rows, #view.propMatches) end
    ImGui.EndChild()
    if not ok then error(err, 0) end
  else
    rows(8)
  end
end

local function entryLabel(entry)
  local detail = entry.roadName or entry.road or entry.name or entry.group
    or (entry.modelId and ("Model " .. entry.modelId)) or "World position"
  if entry.direction then detail = detail .. " (" .. entry.direction .. ")" end
  return detail
end

local function drawEntryList(kind, entries)
  local function rows(first, last)
    for i = first, last do
      local label = string.format("%d. %s##routeEntry%s%d", i, entryLabel(entries[i]), kind, i)
      local clicked
      if ImGui.Selectable then
        clicked = ImGui.Selectable(label, i == view.selected)
      else
        clicked = ImGui.Button(label)
      end
      if clicked then view.selected, view.moveTo = i, "" end
    end
  end
  if ImGui.BeginChild and ImGui.EndChild then
    local visible = ImGui.BeginChild("RouteEntries##" .. kind, 0, 115, true)
    local ok, err = true
    if visible then ok, err = pcall(rows, 1, #entries) end
    ImGui.EndChild()
    if not ok then error(err, 0) end
  else
    rows(math.max(1, view.selected - 3), math.min(#entries, view.selected + 3))
  end
end

local function drawSelectedEntry(kind, index, entry, count, target, freeCam)
  ImGui.Separator()
  text(string.format("Selected entry %d of %d", index, count))

  if kind ~= "roads" then
    button("Move selected to " .. target .. "###routeMove", function() capture(kind, index) end, true)
    if freeCam then
      button("Move selected to free-camera aim", function() capture(kind, index, freeCameraAim) end, true)
    end
  end
  if localPlayer and localPlayer.inZap and not freeCam then
    button("Move Zap reticle to selected", function()
      if draft[kind][index] == entry then focusZapOnEntry(kind, entry) end
    end, true)
  end

  if kind == "checkpoints" then
    button("Snap selected to road", function() snapSelectedCheckpoint(index) end, true)
  elseif kind == "roads" then
    text(entry.direction == "against" and "Against: catalog end to catalog start." or "With: catalog start to catalog end.")
    text("Route ends on this road: green entry, red exit.")
    button("Flip direction", function()
      if draft.roads[index] ~= entry then return end
      history.record("road direction")
      local edited = history.copyEntry(entry)
      edited.direction = entry.direction == "with" and "against" or "with"
      draft.roads[index] = edited
      minimapDirty = true
      changed()
    end)
  else
    if ImGui.SetNextItemWidth then ImGui.SetNextItemWidth(100) end
    view.rotationDelta = input("Rotation delta (degrees)", view.rotationDelta)
    local degrees = tonumber(view.rotationDelta)
    ImGui.SameLine()
    button("Apply rotation delta", function()
      if draft[kind][index] ~= entry then return end
      if not degrees or degrees ~= degrees or math.abs(degrees) >= math.huge then
        status = "Enter a signed rotation in degrees."
      elseif degrees % 360 ~= 0 then
        editor.rotateSelected(kind, index, math.rad(degrees % 360))
      end
    end, true)
    if kind == "props" or (kind == "scripted" and not scripted.native) then
      button("Keep live preview transform", function() editor.readPreviewTransform(kind, index) end, true)
    end
    if kind == "props" or kind == "scripted" then
      if ImGui.Button(view.highlightSelection and "Highlight selected: On" or "Highlight selected: Off") then
        view.highlightSelection = not view.highlightSelection
      end
    end
  end

  button("Remove selected", function() removeEntry(kind, index) end)
  if index > 1 then
    ImGui.SameLine()
    button("Move up", function() moveEntry(kind, index, index - 1) end)
  end
  if index < count then
    ImGui.SameLine()
    button("Move down", function() moveEntry(kind, index, index + 1) end)
  end
  if count > 1 then
    if ImGui.SetNextItemWidth then ImGui.SetNextItemWidth(65) end
    view.moveTo = input("##routeMoveTo", view.moveTo)
    ImGui.SameLine()
    button("Move to list position", function() moveEntry(kind, index, tonumber(view.moveTo)) end)
  end

  if routeOptionFields[kind] then
    if ImGui.Button(view.showRouteOptions and "Hide optional fields" or "Show optional fields") then
      view.showRouteOptions = not view.showRouteOptions
    end
    if view.showRouteOptions then drawRouteOptions(kind, index, entry) end
  end
end

local function drawPlacement(kind, index, entry, target, freeCam)
  ImGui.Separator()
  text("Add entry")
  local placement = "Place at "
  if kind == "roads" then
    placement = "Add road at "
  elseif kind == "checkpoints" then
    if ImGui.Button(view.snapCheckpoints and "Snap checkpoints: On" or "Snap checkpoints: Off") then
      view.snapCheckpoints = not view.snapCheckpoints
    end
  elseif kind == "arrows" then
    text("Arrow model for placement and moves: " .. view.arrow)
    for i, model in ipairs(arrowModels) do
      if i > 1 then ImGui.SameLine() end
      if ImGui.Button(tostring(model) .. "##arrowModel") then view.arrow = tostring(model) end
    end
  elseif kind == "props" then
    drawPropChoices()
  else
    if ImGui.Button(scripted.category == "vehicle" and "Type: Vehicle" or "Type: Runtime prop") then
      scripted.category = scripted.category == "vehicle" and "prop" or "vehicle"
    end
    placement = scripted.category == "prop" and "Place runtime prop at " or "Place vehicle at "
    if scripted.category == "vehicle" then
      if not (AbandonedVehicles and AbandonedVehicles.Spawn and AbandonedVehicles.Clear) then
        scripted.model = input("Preview vehicle model ID", scripted.model)
      end
      if ImGui.BeginCombo and ImGui.Selectable and ImGui.BeginCombo("Vehicle group", scripted.group) then
        for _, group in ipairs(scripted.groups) do
          if ImGui.Selectable(group, group == scripted.group) then scripted.group = group end
        end
        ImGui.EndCombo()
      elseif not ImGui.BeginCombo or not ImGui.Selectable then
        local group = input("Vehicle group", scripted.group)
        for _, known in ipairs(scripted.groups) do
          if known == group then scripted.group = group; break end
        end
      end
      scripted.damage = input("Damage (0 to 1)", scripted.damage)
      if ImGui.Button(scripted.siren and "Siren: On" or "Siren: Off") then scripted.siren = not scripted.siren end
    else
      drawPropChoices(true)
    end
  end

  button(placement .. target .. " (F8)###routePlace", function() capture(kind) end, true)
  if freeCam then
    button(placement .. "free-camera aim###routePlaceAim", function() capture(kind, nil, freeCameraAim) end, true)
  end
  if kind == "scripted" and scripted.category == "prop" and entry and entry.type == "RuntimeProp" then
    button("Apply model to selected runtime prop", function()
      if draft.scripted[index] ~= entry then return end
      local model, err = scripted.runtimeProp()
      if not model then status = err; return end
      history.record("runtime prop model")
      local edited = history.copyEntry(entry)
      edited.name, edited.low, edited.high = model.name, model.low, model.high
      if scripted.enabled then scripted.replace(index, edited) end
      draft.scripted[index] = edited
      changed()
      status = "Updated the selected runtime prop model."
    end, true)
  end
  if kind == "roads" and catalogError then
    text(catalogError)
    button("Retry road data", function()
      catalogError = nil
      local loaded = ensureCatalog()
      minimapDirty = true
      status = loaded and "Road data loaded." or catalogError
    end)
  end
end

local function drawEntries(kind)
  local entries = draft[kind]
  local target = localPlayer and localPlayer.inZap and "Zap reticle" or "player"
  local freeCam = localPlayer and localPlayer.cameraMode == "FreeCam"
  if #entries == 0 then
    text("No entries yet.")
  else
    view.selected = math.max(1, math.min(view.selected, #entries))
    drawEntryList(kind, entries)
    local index = view.selected
    drawSelectedEntry(kind, index, entries[index], #entries, target, freeCam)
  end
  drawPlacement(kind, view.selected, entries[view.selected], target, freeCam)

  local canRestore = (kind == "props" or kind == "scripted") and view.worldPreviews
  local canToggleScripted = kind == "scripted" and (#entries > 0 or scripted.enabled)
  if canRestore or canToggleScripted then
    ImGui.Separator()
    text("Placement previews")
    if canToggleScripted then
      local modelText = scripted.model
      button(scripted.enabled and "Despawn all scripted previews" or "Spawn all scripted previews", function()
        scripted.toggleAll(modelText)
      end, true)
    end
    if canRestore then button("Restore prop positions", restoreProps, true) end
  end
end

local function drawRouteTools()
  text("Previews and minimap")
  button(view.worldPreviews and "Hide world previews" or "Show world previews", toggleWorldPreviews, true)
  if view.worldPreviews then
    ImGui.SameLine()
    button("Refresh previews", previewRoute, true)
  end
  if ImGui.Button(view.minimap and "Minimap icons: On" or "Minimap icons: Off") then
    enqueue(function()
      view.minimap = not view.minimap
      minimapDirty = true
    end)
  end
  ImGui.Separator()
  text("Free roam")
  button(cameraState and "Return to car camera" or "Enter free camera", function() setCamera(not cameraState) end, true)
  drawFreeRoamControls()
  ImGui.Separator()
  button("Export Lua", exportRoute)
end

local function drawContents()
  if testDrive.active or testDrive.result then testDrive.drawControls(); return end
  if #history.undo > 0 then button("Undo (" .. #history.undo .. ")###routeUndo", function() history.step(false) end, true)
  else text("Undo (0)") end
  ImGui.SameLine()
  if #history.redo > 0 then button("Redo (" .. #history.redo .. ")###routeRedo", function() history.step(true) end, true)
  else text("Redo (0)") end
  ImGui.SameLine()
  if ImGui.Button("Hide panel (F6)") then view.open = false end

  for i, section in ipairs(sections) do
    if i > 1 then ImGui.SameLine() end
    local label = section:sub(1, 1):upper() .. section:sub(2) .. " " .. #draft[section]
    if view.section == section and not view.panel then label = "[" .. label .. "]" end
    if ImGui.Button(label .. "###routeSection" .. section) then
      view.panel = nil
      if view.section ~= section then
        view.section, view.selected, view.moveTo = section, math.max(1, #draft[section]), ""
      end
    end
  end
  if ImGui.Button(view.panel == "tools" and "[Tools]###routeTools" or "Tools###routeTools") then
    view.panel = view.panel ~= "tools" and "tools" or nil
  end
  ImGui.SameLine()
  if ImGui.Button(view.panel == "test" and "[Test Drive & Grid]###routeTest" or "Test Drive & Grid###routeTest") then
    view.panel = view.panel ~= "test" and "test" or nil
  end
  text(status)
  ImGui.Separator()

  local panel = view.panel
  local kind = view.section
  local function drawPanel()
    if panel == "tools" then drawRouteTools()
    elseif panel == "test" then testDrive.drawControls()
    else drawEntries(kind) end
  end
  if ImGui.BeginChild and ImGui.EndChild then
    local visible = ImGui.BeginChild("RoutePanel##" .. (panel or kind), 0, 0, false)
    local ok, err = true
    if visible then ok, err = pcall(drawPanel) end
    ImGui.EndChild()
    if not ok then error(err, 0) end
  else
    drawPanel()
  end
end

local function draw()
  if ImGui.IsKeyPressed(0x75) then -- F6
    view.open = not view.open
    if view.open then view.placementHotkeys = true end
  end
  local typing = view.open and ImGui.IsAnyItemActive and ImGui.IsAnyItemActive()
  if view.open and not typing and not testDrive.active and not testDrive.result
      and ImGui.IsKeyDown and ImGui.IsKeyDown(0x11) then
    if ImGui.IsKeyPressed(0x5A) then enqueue(function() history.step(false) end, true) end
    if ImGui.IsKeyPressed(0x59) then enqueue(function() history.step(true) end, true) end
  end
  if not typing and not testDrive.active and view.placementHotkeys and ImGui.IsKeyPressed(0x76) then -- F7
    enqueue(function() capture("checkpoints") end, true)
  end
  if not typing and not testDrive.active and view.placementHotkeys and ImGui.IsKeyPressed(0x77) then -- F8
    local section = view.section
    enqueue(function() capture(section) end, true)
  end
  if not view.open then
    if testDrive.active or testDrive.result then
      local visible = ImGui.Begin("Route Test Drive")
      if visible then testDrive.drawControls() end
      ImGui.End()
    end
    return false
  end
  local conditions = ImGuiCond or (ImGui.constant and ImGui.constant.Cond)
  local firstUse = conditions and conditions.FirstUseEver or 4
  ImGui.SetNextWindowSize(560, 600, firstUse)
  local visible = ImGui.Begin("Driver SF Route Editor")
  local ok, err = true
  if visible then ok, err = xpcall(drawContents, reportError) end
  ImGui.End()
  if not ok then status = "Panel error: " .. tostring(err) end

  return view.open
end

function editor.set(name, prop, arrow)
  if name ~= nil and tostring(name) ~= draft.name then
    history.record("route name")
    draft.name = tostring(name)
    changed()
  end
  if prop ~= nil then view.prop = tostring(prop) end
  if arrow ~= nil then view.arrow = tostring(arrow) end
end

function editor.shutdown()
  testDrive.stop("Test Drive stopped because the game editor was reloaded.")
  testDrive.clearGrid()
  removeUserUpdateFunction(updateName)
  ImGui_RemoveUpdateFunction(updateName)
  restoreFreeRoam()
  showHotspots()
  local ready = inFreeDrive()
  if zapFocus then zapFocus.groundLevel = false end
  finishZapFocus(ready)
  clearSelectionHighlight()
  clearRoadHighlight()
  clearPreviews()
  clearMinimap()
  if ready then pcall(setCamera, false) end
  RouteEditor = nil
end

addUserUpdateFunction(updateName, update, 3)
ImGui_AddUpdateFunction(updateName, draw, true)
RouteEditor = editor
print("[RouteEditor] Loaded. F6 opens the editor. F8 places at the player or Zap reticle.")
return editor

