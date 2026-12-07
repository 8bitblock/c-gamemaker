void TestDiscoveryDispatch()
{
    Scene scene;
    scene.AddPins();
    const auto& definition = DiscoveryAreaCatalog[0];
    LoadedDiscoveryArea area{};
    area.definition = &definition;
    area.entity = ResolveReference(CurrentPlayerReference());
    auto selector = Object({{"kind", String("Entity")}, {"source", String("native")}, {"id", String(Hex(definition.entity))},
        {"tblu", String(Hex(definition.blueprint))}, {"sceneGeneration", String(sceneGeneration)}});
    std::vector<LoadedDiscoveryArea> areas{area};
    Value rows = DiscoveryList(areas);
    Check(rows.items.size() == 1 && Text(Field(rows.items[0], "name")) == definition.name &&
        Field(rows.items[0], "discovered").kind == Kind::Null, "discovery list preserves the real label and distinguishes unknown local state");
    auto job = MakeJob(Signal("SignalInput", DiscoveryInput));
    Reject([&] { DispatchAreaDiscovery(*job, selector, "old-scene", areas); }, "different scene");
    Reject([&] { DispatchAreaDiscovery(*job, selector, sceneGeneration, {}); }, "no longer loaded");
    Reject([&] { DispatchAreaDiscovery(*job, selector, sceneGeneration, {area, area}); }, "More than one");
    auto wrongOwner = selector;
    for (auto& item : wrongOwner.members) if (item.first == "tblu") item.second = String("0000000000000001");
    Reject([&] { DispatchAreaDiscovery(*job, wrongOwner, sceneGeneration, areas); }, "no longer loaded");
    Reject([&] { DispatchAreaDiscovery(*job, selector, sceneGeneration, areas); }, "expected input");
    Put(scene.inputDescriptors, 32, PinId(DiscoveryInput));
    auto payloadJob = MakeJob(Signal("SignalInput", DiscoveryInput));
    payloadJob->request.members.emplace_back("value", Boolean(true));
    Reject([&] { DispatchAreaDiscovery(*payloadJob, selector, sceneGeneration, areas); }, "void input");
    auto cancelled = MakeJob(Signal("SignalInput", DiscoveryInput)); cancelled->abandoned.store(true);
    Reject([&] { DispatchAreaDiscovery(*cancelled, selector, sceneGeneration, areas); }, "cancelled");
    Check(inputDispatches == 0, "invalid selections never emit a discovery event");
    Value result = DispatchAreaDiscovery(*job, selector, sceneGeneration, areas);
    Check(Field(result, "dispatchCompleted").boolean && !Field(result, "confirmed").boolean && inputDispatches == 1,
        "one void event for the selected area reports delivery without claiming online mastery");
}
