// The ordinary ZHM5MovementLocomotion step produces a proposed transform. The
// hero update then measures its translation and runs the game's movement and
// collision pass. Adjust the proposal at that boundary, before collision.
constexpr char PlayerSpeedProperty[] = "trainer.PlayerSpeed";
constexpr char PlayerSpeedStepsProperty[] = "trainer.PlayerSpeedSteps";
using LocomotionStep = void (*)(uintptr_t, const Matrix*, Matrix*, const int64_t*);
LocomotionStep originalLocomotionStep = nullptr;
uintptr_t locomotionVtable = 0;
uintptr_t locomotionSlot = 0;
uintptr_t normalMovementCaller = 0;
uintptr_t alternateMovementCaller = 0;

struct PlayerSpeedSelection
{
    Entity entity{};
    uintptr_t player = 0;
    uintptr_t context = 0;
    uintptr_t scene = 0;
    uint64_t resource = 0;
    std::string generation;
    float multiplier = 1.0f;
    std::atomic<uint64_t> appliedSteps{0};
};
std::shared_ptr<PlayerSpeedSelection> playerSpeedSelection;
void PlayerLocomotionHook(uintptr_t controller, const Matrix* from, Matrix* proposed, const int64_t* event);

bool IsSelectedLocomotion(const PlayerSpeedSelection& selected, uintptr_t controller)
{
    if (!controller || Read<uintptr_t>(locomotionSlot) != reinterpret_cast<uintptr_t>(&PlayerLocomotionHook) ||
        Read<uintptr_t>(controller) != locomotionVtable ||
        Read<uintptr_t>(Offset(controller, 0x38)) != selected.player ||
        Read<uintptr_t>(Offset(selected.player, 0xAA0)) != controller) return false;
    const uintptr_t context = Read<uintptr_t>(Offset(entityManager, 8));
    if (context != selected.context || Read<uintptr_t>(Offset(context, 0xD8)) != selected.scene ||
        Read<uint64_t>(Offset(context, 0x60)) != selected.resource || Read<int>(Offset(context, 0x178)) != 8) return false;
    const Entity local = ResolveReference(CurrentPlayerReference());
    return local.reference == selected.entity.reference && local.type == selected.entity.type && local.id == selected.entity.id;
}

bool IsOrdinaryStep(uintptr_t controller)
{
    // The original locomotion operation can replace its usual translation
    // with a scripted interpolation, hold it still, or add a forced offset.
    return Read<uint8_t>(Offset(controller, 0x1762)) == 0 &&
        Read<uint8_t>(Offset(controller, 0x1828)) == 0 && Read<uint8_t>(Offset(controller, 0x1620)) == 0;
}

bool ScalePlayerStep(const Matrix& from, Matrix& proposed, int64_t gameDelta, float multiplier)
{
    // HITMAN frame time is fixed point with 20 fractional bits. A long frame,
    // teleport, pronounced vertical movement or idle step passes through.
    if (gameDelta <= 0 || gameDelta > 131072) return false;
    const float dx = proposed.values[12] - from.values[12];
    const float dy = proposed.values[13] - from.values[13];
    const float dz = proposed.values[14] - from.values[14];
    const float planar = dx * dx + dy * dy;
    const float limit = std::min(0.65f, 10.0f * static_cast<float>(gameDelta) / 1048576.0f);
    if (!std::isfinite(planar) || !std::isfinite(dz) || planar < 0.00000001f || planar > limit * limit ||
        std::abs(dz) > 0.03f + 0.75f * std::sqrt(planar)) return false;
    proposed.values[12] = from.values[12] + dx * multiplier;
    proposed.values[13] = from.values[13] + dy * multiplier;
    return true;
}

void DispatchLocomotionStep(uintptr_t caller, uintptr_t controller, const Matrix* from, Matrix* proposed, const int64_t* event)
{
    const auto selected = std::atomic_load(&playerSpeedSelection);
    bool eligible = false;
    if (selected && from && proposed && event && from != proposed &&
        (caller == normalMovementCaller || caller == alternateMovementCaller))
    {
        try { eligible = IsSelectedLocomotion(*selected, controller) && IsOrdinaryStep(controller); }
        catch (const std::exception&) { /* An unavailable player or transition passes through. */ }
    }
    originalLocomotionStep(controller, from, proposed, event);
    if (!eligible || std::atomic_load(&playerSpeedSelection) != selected) return;
    try
    {
        if (IsSelectedLocomotion(*selected, controller) && IsOrdinaryStep(controller) &&
            ScalePlayerStep(*from, *proposed, *event, selected->multiplier)) ++selected->appliedSteps;
    }
    catch (const std::exception&) { /* Preserve the game's proposal on a changed player. */ }
}

__declspec(noinline) void PlayerLocomotionHook(uintptr_t controller, const Matrix* from, Matrix* proposed, const int64_t* event)
{
    DispatchLocomotionStep(reinterpret_cast<uintptr_t>(_ReturnAddress()), controller, from, proposed, event);
}

void ClearPlayerSpeed()
{
    std::atomic_store(&playerSpeedSelection, std::shared_ptr<PlayerSpeedSelection>{});
    const uintptr_t hook = reinterpret_cast<uintptr_t>(&PlayerLocomotionHook);
    if (locomotionSlot && Read<uintptr_t>(locomotionSlot) == hook)
        ExchangeHookSlot(locomotionSlot, hook, reinterpret_cast<uintptr_t>(originalLocomotionStep));
}

void RefreshPlayerSpeed(bool sceneUsable)
{
    const auto selected = std::atomic_load(&playerSpeedSelection);
    if (selected && (!sceneUsable || selected->generation != sceneGeneration ||
        Read<uintptr_t>(locomotionSlot) != reinterpret_cast<uintptr_t>(&PlayerLocomotionHook))) ClearPlayerSpeed();
}

void AddPlayerSpeedProperties(Value& properties, const Entity& entity)
{
    if (!locomotionSlot || !properties.Find(InfiniteAmmoProperty)) return;
    if (properties.Find(PlayerSpeedProperty) || properties.Find(PlayerSpeedStepsProperty))
        Fail("A reflected property conflicts with a trainer player-speed property.");
    const auto selected = std::atomic_load(&playerSpeedSelection);
    const bool active = selected && Read<uintptr_t>(locomotionSlot) == reinterpret_cast<uintptr_t>(&PlayerLocomotionHook) &&
        selected->generation == sceneGeneration && selected->entity.reference == entity.reference &&
        selected->entity.type == entity.type && selected->entity.id == entity.id;
    properties.members.emplace_back(PlayerSpeedProperty, Object({{"type", String("float32")}, {"data", Numeric(active ? selected->multiplier : 1.0f)}}));
    properties.members.emplace_back(PlayerSpeedStepsProperty, Object({{"type", String("uint64")}, {"data", Numeric(active ? selected->appliedSteps.load() : uint64_t{0})}}));
}

void SetPlayerSpeed(Job& job, const Entity& entity, const std::string& generation, const Value& value)
{
    const double number = Real(value);
    if (number < 0.5 || number > 3.0) Fail("Choose a player movement speed between 0.5x and 3x. Use 1x for normal movement.");
    const auto player = QualifiedCurrentHitman(entity, Interfaces(entity));
    if (!locomotionSlot || !originalLocomotionStep || !player) Fail("Player speed needs the current qualified Agent 47 in a mission.");
    const float desired = static_cast<float>(number);
    auto selection = std::make_shared<PlayerSpeedSelection>();
    selection->entity = entity; selection->player = player; selection->generation = generation;
    selection->context = sceneContext; selection->scene = sceneReference; selection->resource = sceneResource; selection->multiplier = desired;
    BeforeMutation(job, entity, generation);
    if (QualifiedCurrentHitman(entity, Interfaces(entity)) != player) Fail("The player changed before the speed update.");
    if (desired == 1.0f) ClearPlayerSpeed();
    else
    {
        // Installation affects only this concrete locomotion controller's data
        // slot. The original step always runs, including foreign calls.
        ExchangeHookSlot(locomotionSlot, reinterpret_cast<uintptr_t>(originalLocomotionStep), reinterpret_cast<uintptr_t>(&PlayerLocomotionHook));
        std::atomic_store(&playerSpeedSelection, selection);
    }
    CheckJob(job); RequireScene();
    if (sceneGeneration != generation || QualifiedCurrentHitman(entity, Interfaces(entity)) != player)
        Fail("The selected mission or player changed after the speed update.");
}

void InitializePlayerSpeed()
{
    Anchor(0x2E5FF6, "488B8FA00A00004C8D45104C8BCE488D9580000000488B01FF50500F2845400F5C85B0000000");
    Anchor(0x2E69A2, "488B8FA00A00004C8D45104C8BCE488D9580000000488B01FF50500F57DB4C8D4510F3480F2A1E");
    Anchor(0x2E69C9, "488D9580000000488BCFF3410F59D9E8C3740100");
    Anchor(0x2FE5F6, "410F104630410F5CC6C7836C13000000000000");
    Anchor(0xFEF4F, "488B01498BD8488BFA488BF1FF9058010000488B064C8BC3488BD7488BCE");
    Anchor(0xFEF7C, "48FFA060010000");
    Anchor(0x6D3B12, "498BF8488BF24C8BC2488BD9488BD7488D4C2440E8E5F4ACFF");
    Anchor(0x6D3B49, "80BB62170000007449");
    Anchor(0x6D3B9B, "80BB2818000000740A0F1046300F114730EB1B80BB2016000000");
    Anchor(0x6D47A6, "488B4138488BD980B8380C000000");
    locomotionVtable = imageBase + 0x1E3B8D8;
    locomotionSlot = locomotionVtable + 0x50;
    originalLocomotionStep = reinterpret_cast<LocomotionStep>(imageBase + 0xFEF40);
    normalMovementCaller = imageBase + 0x2E6011; alternateMovementCaller = imageBase + 0x2E69BD;
    if (Read<uintptr_t>(locomotionVtable - 8) != imageBase + 0x2045880 || Read<uint32_t>(imageBase + 0x2045880 + 12) != 0x255A898 ||
        CString(imageBase + 0x255A898 + 16, 64) != ".?AVZHM5MovementLocomotion@@" ||
        Read<uintptr_t>(locomotionVtable + 0x158) != imageBase + 0x6D47A0 || Read<uintptr_t>(locomotionVtable + 0x160) != imageBase + 0x6D3B00)
        Fail("The installed locomotion class differs from the qualified HITMAN layout.");
}
