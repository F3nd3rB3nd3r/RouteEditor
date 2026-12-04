local bridge = {}
local updateName = "DSFRouteEditorBridge"
local requestName = "RouteEditorBridge.request"
local preferredDirectory = UserLuaMediaPath or "COM:UserLuaScripts\\"
local lastRequest, captureKey

if RouteEditorBridge then RouteEditorBridge.shutdown() end

local function object(value)
  local kind = type(value)
  return kind == "table" or kind == "userdata"
end

local function finite(value)
  return type(value) == "number" and value == value and math.abs(value) < math.huge
end

local function hitDistance(origin, heading, length)
  if not physics or type(physics.LineCheck) ~= "function" then return nil end
  local params = {Position = origin, Heading = heading, Length = length}
  local car = object(localPlayer.currentVehicle) and localPlayer.currentVehicle.gameVehicle
  if object(car) then params.IgnoreGameVehicles = {car} end
  local result = physics.LineCheck(params)
  local distance = object(result) and result.Intercept
  if finite(distance) and distance > 0 and distance < length then
    return distance, result.Normal, result.CollisionType
  end
end

local function terrainHeight(x, z)
  if not performance or type(performance.GetTerrainHeight) ~= "function" then return nil end
  local height, available = performance.GetTerrainHeight(x, z)
  if available == true and finite(height) then return height end
end

function bridge.placementGround(position)
  if not object(position) or not finite(position.x) or not finite(position.y) or not finite(position.z) then return nil end
  if spoolsystem and spoolsystem.IsLocationResident and not spoolsystem.IsLocationResident(position) then return nil end
  local x, y, z = position.x, position.y, position.z
  local top, bottom = y + 1.25, y - 12
  local down = vec.vector(0, -1, 0, 0)
  for _ = 1, 5 do
    if top <= bottom then break end
    local depth, normal, kind = hitDistance(vec.vector(x, top, z, 1), down, top - bottom)
    if not depth then break end
    local hitY = top - depth
    if (kind == "terrain" or kind == "static") and object(normal) and finite(normal.y) and normal.y >= 0.35 then
      return vec.vector(x, hitY, z, 1), "surface"
    end
    -- Continue below a passing vehicle, runtime prop or steep surface.
    top = hitY - 0.06
  end
  local height = terrainHeight(x, z)
  if height and height <= y + 1.25 and height >= y - 2 then
    return vec.vector(x, height, z, 1), "terrain"
  end
end

local function aimAtTerrain(origin, direction, reach)
  if direction.y >= -0.02 then return nil end
  local function at(distance)
    local x = origin.x + direction.x * distance
    local z = origin.z + direction.z * distance
    local y = terrainHeight(x, z)
    if y then return origin.y + direction.y * distance - y, x, y, z end
  end

  local previous
  for distance = 0, reach, 8 do
    local above, x, y, z = at(distance)
    if above and above <= 0 and previous then
      local low, high = previous, distance
      for _ = 1, 8 do
        local middle = (low + high) / 2
        local difference, sampleX, sampleY, sampleZ = at(middle)
        if not difference then return nil end
        if difference > 0 then
          low = middle
        else
          high, x, y, z = middle, sampleX, sampleY, sampleZ
        end
      end
      return vec.vector(x, y, z, 1)
    end
    -- Do not interpolate a hit across unloaded terrain.
    previous = above and above > 0 and distance or nil
  end
end

local function livePose(groundOnly)
  if not object(localPlayer) or not object(localPlayer.position) then
    return nil, "Enter free drive before capturing a pose."
  end
  if Network and Network.isOnlineGame and Network.isOnlineGame() then
    return nil, "Capture is available in offline free drive."
  end
  if localPlayer.inCutscene then return nil, "Wait until the cutscene finishes." end
  if groundOnly and localPlayer.cameraMode ~= "FreeCam" and not localPlayer.inZap then
    return nil, "Enter Shift or free camera to capture the ground."
  end
  if localPlayer.cameraMode == "FreeCam" then
    local matrix = object(free_camera) and free_camera.matrix
    local origin, axis
    if object(matrix) then origin, axis = matrix[3], matrix[2] end
    if not object(origin) or not object(axis) then return nil, "No free-camera transform is available." end

    local direction = vec.vector(-axis.x, -axis.y, -axis.z, 0)
    local heading = math.atan2(direction.x, direction.z)
    local reach = 400
    if groundOnly then
      local distance, normal = hitDistance(origin, vec.vector(0, -1, 0, 0), reach)
      if distance and (not object(normal) or (finite(normal.y) and normal.y >= 0.3)) then
        return vec.vector(origin.x, origin.y - distance, origin.z, 1), heading, "surface"
      end
      local y = terrainHeight(origin.x, origin.z)
      if y and y <= origin.y and origin.y - y < reach then
        return vec.vector(origin.x, y, origin.z, 1), heading, "terrain"
      end
      return nil, "Fly directly above a loaded stretch of road or terrain."
    end

    local distance = hitDistance(origin, direction, reach)
    if distance then
      return vec.vector(origin.x + direction.x * distance, origin.y + direction.y * distance,
        origin.z + direction.z * distance, 1), heading, "surface"
    end
    local point = aimAtTerrain(origin, direction, reach)
    if point then return point, heading, "terrain" end
    return nil, "Aim down at a loaded surface or fly above it and press F10."
  end
  if localPlayer.inZap then
    if localPlayer.zapTransition or not zapcontroller or not zapcontroller.ZapCameraGetTargetPos then
      return nil, "Wait for the Shift reticle to settle."
    end
    local position = zapcontroller.ZapCameraGetTargetPos()
    if not object(position) then return nil, "The Shift reticle has no position." end
    local heading = zapcontroller.ZapCameraGetTargetHeading and zapcontroller.ZapCameraGetTargetHeading()
    heading = finite(heading) and heading or localPlayer.heading
    if groundOnly then
      local ground = bridge.placementGround(position)
      if not ground then return nil, "No loaded ground near the Shift reticle. Zoom in and aim at the surface." end
      return ground, heading, "shift-ground"
    end
    return position, heading, "shift"
  end
  if not object(localPlayer.currentVehicle) then return nil, "Return to a car or use the Shift reticle." end
  return localPlayer.position, localPlayer.heading, "player"
end

local fallbackDirectories = {"COM:UserLuaScripts\\", "Common/UserLuaScripts/"}
local function openBridgeFile(name, mode)
  local handle, err = io.open(preferredDirectory .. name, mode)
  if handle then return handle end
  for _, directory in ipairs(fallbackDirectories) do
    if directory ~= preferredDirectory then
      handle = io.open(directory .. name, mode)
      if handle then
        preferredDirectory = directory
        return handle
      end
    end
  end
  return nil, err
end

function bridge.status()
  print("[Route link] physics.LineCheck: " .. type(physics and physics.LineCheck)
    .. ", physics.LinePick: " .. type(physics and physics.LinePick)
    .. ", physics.MissionEditorInit: " .. type(physics and physics.MissionEditorInit)
    .. ", luaConsole: " .. type(luaConsole)
    .. ", performance.GetTerrainHeight: " .. type(performance and performance.GetTerrainHeight))
  print("[Route link] Requests: " .. preferredDirectory .. requestName .. ". Replies: Driver.log.")
end

local function reportPose(id, ok, position, heading, source)
  local payload
  if ok and position and finite(position.x) and finite(position.y) and finite(position.z) and finite(heading) then
    payload = string.format("%s\t%.9g\t%.9g\t%.9g\t%.9g", source, position.x, position.y, position.z, heading)
  else
    local message = ok and (not position and heading or "The game returned an invalid pose.") or position
    payload = "error\t" .. tostring(message):gsub("[%c]", " "):sub(1, 200)
  end
  -- DriverNGHook records Lua print output in Driver.log.
  print("[Route link pose] DSF1\t" .. id .. "\t" .. payload)
end

function bridge.capture(id, groundOnly)
  if type(id) ~= "string" or #id ~= 32 or not id:match("^%x+$") then id = "manual" end
  reportPose(id, pcall(livePose, groundOnly))
end

-- Use short log lines because the game's console can truncate a long print.
local draftSerial = 0
function bridge.sendDraft(source, session, revision)
  if type(source) ~= "string" or #source == 0 then return nil, "The draft is empty." end
  if #source > 512 * 1024 then return nil, "This draft is too large for the live link. Export it as Lua." end
  local chunkSize = 240
  local count = math.ceil(#source / chunkSize)
  draftSerial = draftSerial + 1
  local id = tostring(draftSerial)
  local prefix = "[Route link draft] "
  local scope = session and (" " .. session .. " " .. revision) or ""
  print(prefix .. "begin " .. id .. " " .. count .. scope)
  for sequence = 1, count do
    local bytes = source:sub((sequence - 1) * chunkSize + 1, sequence * chunkSize)
    local hex = bytes:gsub(".", function(value) return string.format("%02x", value:byte()) end)
    print(prefix .. "chunk " .. id .. " " .. sequence .. " " .. hex)
  end
  print(prefix .. "end " .. id)
  return true, draftSerial
end

local sync = {ticks = 0}

local function fields(line)
  local result, first = {}, 1
  while true do
    local nextTab = line:find("\t", first, true)
    result[#result + 1] = line:sub(first, nextTab and nextTab - 1 or -1)
    if not nextTab then return result end
    first = nextTab + 1
  end
end

local function text(value)
  if not value or #value % 2 ~= 0 or value:find("[^%x]") then error("Invalid sync text.") end
  return (value:gsub("..", function(pair) return string.char(tonumber(pair, 16)) end))
end

local function coordinate(value)
  local number = tonumber(value)
  -- Compare at half scale to stay within the retail compiler's literal range.
  if not finite(number) or math.abs(number) / 2 >= 4194303 then error("Invalid sync coordinate.") end
  return number
end

local function optionalNumber(raw)
  if raw and raw ~= "" then return coordinate(raw) end
end

local function optionalIndex(raw)
  local value = optionalNumber(raw)
  if value and (value < 0 or value % 1 ~= 0) then error("Invalid checkpoint index.") end
  return value
end

local function optionalBoolean(raw)
  if not raw or raw == "" then return nil end
  if raw == "true" then return true end
  if raw == "false" then return false end
  error("Invalid sync boolean.")
end

local function matrix(row, offset)
  local values = {}
  for i = 1, 16 do values[i] = coordinate(row[offset + i - 1]) end
  return values
end

local function readRoute(input)
  local draft = {name = "", checkpoints = {}, roads = {}, arrows = {}, props = {}, scripted = {}}
  local nameSeen, size = false, 0
  while true do
    local line = input:read("*l")
    if not line then error("Incomplete live route.") end
    size = size + #line + 1
    if size > 512 * 1024 then error("Live route is too large.") end
    local row = fields(line:gsub("\r$", ""))
    local kind = row[1]
    if kind == "end" then
      if not nameSeen then error("Live route has no name row.") end
      return draft
    elseif kind == "name" and #row == 2 and not nameSeen then
      draft.name, nameSeen = text(row[2]), true
    elseif kind == "cp" and (#row == 6 or #row == 9) then
      local road = text(row[6])
      draft.checkpoints[#draft.checkpoints + 1] = {
        position = {coordinate(row[2]), coordinate(row[3]), coordinate(row[4])},
        heading = coordinate(row[5]), roadName = road ~= "" and road or nil,
        roadWidth = optionalNumber(row[7]), displayWidth = optionalNumber(row[8]),
        distance = optionalNumber(row[9])
      }
    elseif kind == "rd" and #row == 5 and (row[3] == "with" or row[3] == "against") then
      draft.roads[#draft.roads + 1] = {road = text(row[2]), direction = row[3],
        roadWidth = optionalNumber(row[4]), displayWidth = optionalNumber(row[5])}
    elseif kind == "ar" and (#row == 6 or #row == 9) then
      draft.arrows[#draft.arrows + 1] = {
        position = {coordinate(row[2]), coordinate(row[3]), coordinate(row[4])},
        heading = coordinate(row[5]), modelId = coordinate(row[6]),
        checkpointStart = optionalIndex(row[7]), checkpointEnd = optionalIndex(row[8]),
        horizontalArrow = optionalBoolean(row[9])
      }
    elseif kind == "pr" and #row == 18 then
      draft.props[#draft.props + 1] = {name = text(row[2]), matrix = matrix(row, 3)}
    elseif kind == "sv" and #row == 20 then
      local siren = row[4]
      if siren == "true" then siren = true
      elseif siren == "false" then siren = false
      elseif siren == "" then siren = nil
      elseif siren ~= "nil" then error("Invalid siren value.") end
      draft.scripted[#draft.scripted + 1] = {type = "EditorVehicle", group = text(row[2]),
        damage = coordinate(row[3]), siren = siren, matrix = matrix(row, 5)}
    elseif kind == "sp" and #row == 20 and row[3]:match("^%d+$") and row[4]:match("^%d+$") then
      draft.scripted[#draft.scripted + 1] = {type = "RuntimeProp", name = text(row[2]),
        low = row[3], high = row[4], matrix = matrix(row, 5)}
    else
      error("Invalid live route row.")
    end
  end
end

function bridge.sync(change, getDraft, applyDraft)
  sync.ticks = sync.ticks + 1
  if sync.ticks < 7 then return end
  sync.ticks = 0
  local input = openBridgeFile("RouteEditorBridge.sync", "rb")
  if not input then return end
  local header = input:read("*l")
  local row = header and fields(header:gsub("\r$", ""))
  if not row or #row ~= 5 or row[1] ~= "DSFS1" or #row[2] ~= 32 or row[2]:find("[^%x]") then
    input:close()
    return
  end
  local session, revision, acknowledgement, action = row[2], tonumber(row[3]), tonumber(row[4]), row[5]
  if not revision or not acknowledgement or (action ~= "pull" and action ~= "push" and action ~= "stop") then
    input:close()
    return
  end

  local newSession = sync.session ~= session
  local function pause(message)
    sync.paused = true
    print("[Route link sync] paused " .. session .. " " .. tostring(message):gsub("[%c]", " "):sub(1, 200))
    return "Live Sync paused. " .. tostring(message)
  end
  if not newSession and not sync.paused and sync.editor ~= getDraft then
    input:close()
    return pause("The in-game editor was reloaded. Start a new session.")
  end
  local function send()
    local ok, token = bridge.sendDraft(getDraft(), session, sync.revision)
    if not ok then return pause(token) end
    sync.sent, sync.sentChange = token, change
    return "Live Sync sent the game draft."
  end

  if action == "stop" then
    input:close()
    if not newSession and not sync.paused then
      sync.paused = true
      return "Live Sync stopped."
    end
    return
  end

  if newSession then
    sync.session, sync.revision, sync.clean, sync.editor = session, revision, change, getDraft
    sync.sent, sync.paused = nil, false
    if action == "pull" then
      input:close()
      return send()
    end
  elseif sync.paused then
    input:close()
    return
  elseif revision > sync.revision and sync.sent == acknowledgement then
    input:close()
    sync.revision, sync.clean, sync.sent = revision, sync.sentChange, nil
    if change ~= sync.clean then return send() end
    return "Live Sync received by WPF."
  elseif revision > sync.revision and change ~= sync.clean then
    input:close()
    send() -- Report the game version before pausing without applying the desktop version.
    sync.paused = true
    return "Live Sync paused: both drafts were edited."
  elseif revision <= sync.revision then
    input:close()
    if not sync.sent and change ~= sync.clean then return send() end
    return
  end

  local ok, draft = pcall(readRoute, input)
  input:close()
  if not ok then
    return pause(draft)
  end
  sync.revision, sync.clean, sync.sent = revision, change, nil
  local applied, reason = pcall(applyDraft, draft)
  if not applied then return pause(reason) end
  if newSession then print("[Route link sync] ready " .. session) end
  return "Live Sync applied the WPF draft."
end

function bridge.pose(groundOnly)
  return livePose(groundOnly)
end

function bridge.ground()
  bridge.capture(nil, true)
end

local testName = "RouteEditorBridge.test"
local function readTestHeader(input)
  local header = input:read("*l")
  local row = header and fields(header:gsub("\r$", ""))
  if row and row[1] == "DSFT1" and row[2] and #row[2] == 32 and row[2]:match("^%x+$") then
    return row
  end
end

local function initialTestId()
  local input = openBridgeFile(testName, "rb")
  if not input then return end
  local row = readTestHeader(input)
  input:close()
  return row and row[2]
end
local lastTestId = initialTestId()

local function checkTestRequest()
  local input = openBridgeFile(testName, "rb")
  if not input then return end
  local row = readTestHeader(input)
  if not row or lastTestId == row[2] then input:close(); return end
  local id, action = row[2], row[3]
  lastTestId = id
  local ok, err = pcall(function()
    assert(RouteEditor and RouteEditor.testDrive, "Load the updated in-game Route Editor first.")
    if action == "stop" or action == "hide" or action == "cars" then
      RouteEditor.testDrive(action, id)
      return
    end
    assert(action == "preview" or action == "start", "Unknown Test Drive action.")
    local laps = tonumber(row[4])
    assert(laps and laps >= 1 and laps <= 99 and laps % 1 == 0, "Invalid lap count.")
    local anchor = {position = {coordinate(row[5]), coordinate(row[6]), coordinate(row[7])}, heading = coordinate(row[8])}
    local model = tonumber(row[9]) or 0
    assert(model >= 0 and model < 65535 and model % 1 == 0, "Invalid car model.")
    local plan = {anchor = anchor, laps = laps, model = model ~= 0 and model or nil,
      spawnPlacements = row[10] ~= "false"}
    if action == "preview" and row[11] then
      local count = tonumber(row[12])
      assert(count and count >= 1 and count % 1 == 0, "Invalid grid checkpoint count.")
      plan.gridMode, plan.gridAnchorCount, plan.gridAnchors = row[11], count, {}
      for i = 1, math.min(count, 4) do
        local first = 13 + (i - 1) * 4
        plan.gridAnchors[i] = {position = {coordinate(row[first]), coordinate(row[first + 1]),
          coordinate(row[first + 2])}, heading = coordinate(row[first + 3])}
      end
    end
    plan.course = readRoute(input)
    RouteEditor.testDrive(action, id, plan)
  end)
  input:close()
  if not ok then print("[Route link test] DSFT1\t" .. id .. "\terror\t" .. tostring(err):gsub("[%c]", " ")) end
end

local freeRoamRequests = {
  {action = "state", file = "RouteEditorBridge.freeroam"},
  {action = "traffic", file = "RouteEditorBridge.traffic"},
  {action = "hotspots", file = "RouteEditorBridge.hotspots"}
}

local function readFreeRoamRequest(request)
  local input = openBridgeFile(request.file, "rb")
  if not input then return end
  local data = input:read(128)
  input:close()
  if not data or data:sub(-1) ~= "\n" then return end
  local row = fields(data:gsub("\r?\n$", ""))
  local id = row[2]
  if row[1] ~= "DSFF1" or not id or #id ~= 32 or not id:match("^%x+$") then return end
  if request.action == "state" then
    if #row == 2 then return id end
  elseif #row == 3 and (row[3] == "0" or row[3] == "1") then
    return id, row[3] == "1"
  end
end

for _, request in ipairs(freeRoamRequests) do request.lastId = readFreeRoamRequest(request) end

local lastFreeRoamState
local function reportFreeRoam(id, action, desired)
  local prefix = "[Route link free roam] DSFF1\t" .. id .. "\t"
  local ok, available, traffic, hotspots, message = pcall(RouteEditor.freeRoam, action, desired)
  if not ok then
    if id ~= "-" then print(prefix .. "error\t" .. tostring(available):gsub("[%c]", " ")) end
    return
  end
  local state = (available and "1" or "0") .. "\t" .. (traffic and "1" or "0") .. "\t" .. (hotspots and "1" or "0")
  if id ~= "-" or state ~= lastFreeRoamState then
    lastFreeRoamState = state
    print(prefix .. state .. "\t" .. (message or ""):gsub("[%c]", " "))
  end
end

local function checkFreeRoamRequests()
  if not RouteEditor or not RouteEditor.freeRoam then return end
  for _, request in ipairs(freeRoamRequests) do
    local id, desired = readFreeRoamRequest(request)
    if id and id ~= request.lastId then
      request.lastId = id
      reportFreeRoam(id, request.action, desired)
    end
  end
  reportFreeRoam("-", "state")
end

local function update()
  checkTestRequest()
  checkFreeRoamRequests()
  if captureKey then
    local groundOnly = captureKey == "ground"
    captureKey = nil
    bridge.capture(nil, groundOnly)
  end
  local input = openBridgeFile(requestName, "rb")
  if not input then return end
  local data = input:read(256)
  input:close()
  if not data or data:sub(-1) ~= "\n" then return end
  local row = fields(data:gsub("\r?\n$", ""))
  local id = row[2]
  if #row ~= 6 or row[1] ~= "DSF1" or row[3] ~= "ground" or not id or #id ~= 32 or
      not id:match("^%x+$") or id == lastRequest then return end
  lastRequest = id
  reportPose(id, pcall(function()
    if not object(localPlayer) or localPlayer.inCutscene or (gameStatus and gameStatus.onlineSession)
        or (Network and Network.isOnlineGame and Network.isOnlineGame()) then
      return nil, "Sample map elevation in offline free drive."
    end
    local position = vec.vector(coordinate(row[4]), coordinate(row[5]), coordinate(row[6]), 1)
    local ground = bridge.placementGround(position)
    if not ground then
      return nil, "No loaded surface near that elevation. Load the area in Driver or try a closer elevation hint."
    end
    return ground, 0, "map-ground"
  end))
end

function bridge.shutdown()
  removeUserUpdateFunction(updateName)
  if ImGui_RemoveUpdateFunction then ImGui_RemoveUpdateFunction(updateName) end
  RouteEditorBridge = nil
end

RouteEditorBridge = bridge
addUserUpdateFunction(updateName, update, 12)
if ImGui_AddUpdateFunction and ImGui and ImGui.IsKeyPressed then
  ImGui_AddUpdateFunction(updateName, function()
    if not (ImGui.IsAnyItemActive and ImGui.IsAnyItemActive()) then
      if ImGui.IsKeyPressed(0x79) and localPlayer and (localPlayer.cameraMode == "FreeCam" or localPlayer.inZap) then
        captureKey = "ground"
      elseif ImGui.IsKeyPressed(0x78) then
        captureKey = "aim"
      end
    end
    return false
  end, true)
end
bridge.status()
print("[Route link] Ready. F9 captures the aim. F10 captures ground at the Shift reticle or below free camera.")
return bridge
