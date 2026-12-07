local mod = RegisterMod("Isaac Health Trainer", 1)

local function onConsoleCommand(_, command, args)
    if string.lower(command) ~= "isaachealth" then
        return
    end

    if Game():GetNumPlayers() < 1 then
        Isaac.ConsoleOutput("Isaac Health Trainer: start a run before changing health.\n")
        return
    end

    local player = Isaac.GetPlayer(0)
    local currentUnits = player:GetHearts()
    local maximumUnits = player:GetEffectiveMaxHearts()
    local maximumHearts = maximumUnits / 2
    local input = string.match(args or "", "^%s*(.-)%s*$")

    if input == "" then
        Isaac.ConsoleOutput(string.format(
            "Isaac Health Trainer: red health %.1f / %.1f hearts. Use 'isaachealth <hearts>' or 'isaachealth full'.\n",
            currentUnits / 2,
            maximumHearts
        ))
        return
    end

    if maximumUnits < 1 then
        Isaac.ConsoleOutput("Isaac Health Trainer: this character has no red-heart capacity; this option only changes red health.\n")
        return
    end

    local targetHearts
    if string.lower(input) == "full" then
        targetHearts = maximumHearts
    else
        targetHearts = tonumber(input)
    end

    if targetHearts == nil or targetHearts ~= targetHearts or targetHearts == math.huge or targetHearts == -math.huge then
        Isaac.ConsoleOutput("Isaac Health Trainer: enter a number of hearts, such as 'isaachealth 3', or use 'isaachealth full'.\n")
        return
    end

    local targetUnits = targetHearts * 2
    local roundedUnits = math.floor(targetUnits + 0.5)
    if targetHearts < 0.5 or targetHearts > maximumHearts or math.abs(targetUnits - roundedUnits) > 0.0001 then
        Isaac.ConsoleOutput(string.format(
            "Isaac Health Trainer: choose 0.5 to %.1f hearts in half-heart steps.\n",
            maximumHearts
        ))
        return
    end

    player:AddHearts(roundedUnits - currentUnits)

    local actualHearts = player:GetHearts() / 2
    Isaac.ConsoleOutput(string.format(
        "Isaac Health Trainer: red health is now %.1f / %.1f hearts.\n",
        actualHearts,
        maximumHearts
    ))
end

mod:AddCallback(ModCallbacks.MC_EXECUTE_CMD, onConsoleCommand)
