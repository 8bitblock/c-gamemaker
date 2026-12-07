#pragma once
// Included after the scene resolver and Job/BeforeMutation in Glacier.cpp.
constexpr char DiscoveryListProperty[] = "trainer.DiscoveryAreas";
constexpr char DiscoveryInput[] = "DEBUG_DiscoverArea";

std::optional<bool> DiscoveryAreaState(const LoadedDiscoveryArea& loaded)
{
    if (!loaded.helperBlueprint) return std::nullopt;
    try
    {
        const auto child = DiscoverySubentity(loaded, 16, 0xE8B93657912C9245ULL);
        return DiscoveryPersistentValue(child);
    }
    catch (const std::exception&) { return std::nullopt; }
}

Value DiscoveryList(const std::vector<LoadedDiscoveryArea>& areas)
{
    Value rows = Array();
    for (const auto& loaded : areas)
    {
        const auto& area = *loaded.definition;
        auto state = DiscoveryAreaState(loaded);
        rows.items.push_back(Object({{"id", String(Hex(area.entity))}, {"blueprint", String(Hex(area.blueprint))},
            {"name", String(area.name)}, {"discovered", state ? Boolean(*state) : Value{}}}));
    }
    return rows;
}

Value DispatchAreaDiscovery(Job& job, const Value& selector, const std::string& generation,
    const std::vector<LoadedDiscoveryArea>& areas)
{
    if (const auto* payload = job.request.Find("value"); payload && payload->kind != Kind::Null)
        Fail("Area discovery accepts only a void input.");
    if (TextOr(selector, "kind") != "Entity" || TextOr(selector, "source") != "native" ||
        TextOr(selector, "sceneGeneration") != generation)
        Fail("This discovery area belongs to a different scene. List the areas again.");
    uint64_t id = ParseHex(Text(Field(selector, "id")));
    uint64_t blueprint = ParseHex(Text(Field(selector, "tblu")));
    const LoadedDiscoveryArea* selected = nullptr;
    for (const auto& area : areas)
    {
        if (area.definition->entity != id || area.definition->blueprint != blueprint) continue;
        if (selected) Fail("More than one instance of this area is loaded. No discovery event was submitted.");
        selected = &area;
    }
    if (!selected) Fail("This area is no longer loaded. List discovery areas again.");
    if (DiscoveryAreaState(*selected).value_or(false))
        return Object({{"ready", Boolean(true)}, {"confirmed", Boolean(true)}, {"dispatchCompleted", Boolean(false)},
            {"message", String("HITMAN already shows this area as discovered. No event was sent.")}});
    // The installed helper blueprint forwards this void input to the same persistent
    // bool and RepositoryID -> Event_AreaDiscovered fork as ordinary volume entry.
    // Its compiled forwarding invokers need not be direct native void method invokers.
    uint32_t idPin = PinId(DiscoveryInput);
    if (Read<uintptr_t>(selected->entity.reference) != selected->entity.type)
        Fail("The discovery helper has an unsupported shared dispatch slot. No event was submitted.");
    if (!Pins(selected->entity, false).count(idPin))
        Fail("The loaded discovery helper does not expose its expected input. No event was submitted.");
    NativeValue empty{voidTypeId, nullptr};
    RequireCode(signalInputFunction);
    BeforeMutation(job, selected->entity, generation);
    if (!CallPin(signalInputFunction, selected->entity.reference, idPin, &empty))
        Fail("HITMAN interrupted the discovery event. Check the map and challenge journal before trying again.");
    CheckJob(job);
    return Object({{"ready", Boolean(true)}, {"confirmed", Boolean(false)}, {"dispatchCompleted", Boolean(true)},
        {"message", String("The mission's area-discovery event was dispatched once. Check HITMAN's map or challenge journal for credit.")}});
}
