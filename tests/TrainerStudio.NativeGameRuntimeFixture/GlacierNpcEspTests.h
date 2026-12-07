void TestNpcEsp()
{
    Scene scene(8);
    std::array<uintptr_t, 20> cameraTable{};
    auto oldManager = npcManager, oldManagerTable = npcManagerVtable;
    auto oldSpatial = disguiseSpatialType, oldActorTable = disguiseActorTable;
    std::array<unsigned char, 0x3EB0> manager{};
    npcManager = Address(manager); npcManagerVtable = Address(scene.vtable); Put(manager, 0, npcManagerVtable);
    disguiseActorTable = Address(scene.vtable); disguiseSpatialType = Address(scene.spatialId);
    espViewportGetter = cameraTable[7] = Address(scene.spatialType);
    espDestinationGetter = cameraTable[8] = Address(scene.hitmanType);
    espProjectionGetter = cameraTable[19] = Address(scene.scalarType);
    auto& cam = scene.objects[6]; fixtureCamera = Address(cam);
    Put(cam, 0xD0, Address(cameraTable));
    Put(cam, 0xD0 + 0x154, EspViewport{0, 0, 1200, 600});
    Put(cam, 0xD0 + 0x164, EspViewport{0, 0, 1200, 600});
    Put(scene.types[6], 0x20, uintptr_t{0}); // Camera returned by the game, without a reflected spatial entry.
    // Camera at (2,-4,1) looking toward world +Y, with world +Z up.
    Put(cam, 0x20, std::array<float, 12>{1,0,0, 0,0,1, 0,-1,0, 2,-4,1});
    DirectX::XMFLOAT4X4 perspective{};
    DirectX::XMStoreFloat4x4(&perspective, DirectX::XMMatrixPerspectiveFovRH(DirectX::XM_PIDIV2, 2, 0.1f, 100));
    Put(cam, 0xD0 + 0x94, perspective);
    auto position = [&](size_t actor, float x, float y, float z) { Put(scene.objects[actor], 0x44, std::array<float, 3>{x, y, z}); };
    position(0, 2, -1, 1); position(1, 300, 6, 1); position(2, 2, 16, 1);
    position(7, 3, 6, 1);
    Put(scene.objects[1], 0xC8, Address(scene.objects[7]) + 8);
    Put(scene.types[1], 0x20, uintptr_t{0}); // Its linked geometry provides its only spatial transform.
    position(3, 2, -14, 1); position(4, 200, 6, 1); position(5, 2, 3, 1);
    Put(scene.objects[5], 0x14, uint32_t{8}); // Being deleted.
    const auto ref = [&](size_t i) { return OutfitRef{Address(scene.objects[i]) + 8, Address(scene.objects[i])}; };
    std::array<OutfitRef, 9> actors{ref(2), ref(3), ref(4), ref(0), ref(1), ref(1), ref(5), OutfitRef{}, {ref(1)[0], ref(4)[1]}};
    Put(manager, 0x1F68, actors); Put(manager, 0x3EA8, static_cast<uint32_t>(actors.size()));
    auto request = [](int count) {
        Value req = Request(); req.members.emplace_back("property", String(NpcEspProperty)); req.members.emplace_back("count", Numeric(count)); return req;
    };
    auto sample = [&](int count) {
        auto result = Invoke(request(count));
        const auto& property = Field(Field(Field(result, "entity"), "properties"), NpcEspProperty);
        Check(Text(Field(property, "type")) == "NpcEsp", "selective native ESP property has the documented marker format");
        return Field(property, "data");
    };
    auto close = [](const Value& value, const char* key, double target) { return std::abs(Real(Field(value, key)) - target) < 0.0001; };
    auto frame = sample(32);
    const auto& markers = Field(frame, "markers").items;
    Check(close(frame, "aspect", 2) && markers.size() == 2, "ESP uses the camera viewport and excludes deleted, offscreen, behind, duplicate and local references");
    Check(Text(Field(markers.at(0), "id")) == Hex(101) && Text(Field(markers.at(1), "id")) == Hex(102), "ESP sorts eligible actors by distance to the player");
    Check(close(markers[0], "x", 0.525) && close(markers[0], "y", 0.5) && close(markers[0], "headX", 0.525) &&
        close(markers[0], "headY", 0.4125) && close(markers[0], "distance", std::sqrt(50.0)), "linked NPC geometry supplies both screen coordinates and distance");
    Check(Field(sample(1), "markers").items.size() == 1, "ESP honors the requested count after sorting");
    position(3, 2, 6, 10.5f); // Feet just below the top, head above the viewport.
    auto edgeFrame = sample(32);
    const auto& edge = Field(edgeFrame, "markers").items.at(1);
    Check(Text(Field(edge, "id")) == Hex(103) && Real(Field(edge, "headY")) < 0 && Real(Field(edge, "y")) > 0,
        "an actor partly visible at the top edge reaches the script for clipping");
    Put(cam, 0xD0 + 0x154, EspViewport{120, 60, 960, 480});
    auto inset = sample(32);
    const auto& firstInset = Field(inset, "markers").items.at(0);
    const auto& view = Field(inset, "viewport");
    Check(close(inset, "aspect", 2) && close(view, "left", .1) && close(view, "bottom", .9) &&
        close(firstInset, "x", .52) && close(firstInset, "headY", .43), "inset camera projects into its actual region of the full drawing surface");
    Put(cam, 0xD0 + 0x164, EspViewport{0, 0, 1000, 500});
    Check(sample(32).Find("waiting") != nullptr, "a render destination being resized clears the frame");
    Put(cam, 0xD0 + 0x154, EspViewport{0, 0, 1200, 600});
    using namespace DirectX;
    EspCamera tilted{XMMatrixRotationX(XM_PIDIV4) * XMLoadFloat4x4(&perspective), {0, 0, 1200, 600}, 1200, 600};
    XMFLOAT2 feet{}, head{};
    Check(EspScreenSegment(tilted, 0, 0, -1, feet, head) && std::isfinite(head.y),
        "a standing segment straddling the near plane projects without losing the actor");
    Check(!EspScreenSegment(tilted, 0, 0, 1, feet, head), "a standing segment entirely behind the camera is excluded");
    Put(manager, 0x3EA8, uint32_t{0});
    Check(Field(sample(32), "markers").items.empty(), "empty active list produces an empty frame");
    Put(manager, 0x3EA8, uint32_t{501}); Reject([&] { sample(32); }, "invalid count"); Put(manager, 0x3EA8, uint32_t{0});
    auto wrong = request(1); wrong.members[3].second = Object({{"kind", String("Camera")}});
    Reject([&] { Invoke(wrong); }, "current player");
    Reject([&] { sample(0); }, "1 to 64"); Reject([&] { sample(65); }, "outside");
    Put(cam, 0xD0 + 0x154, EspViewport{0, 0, 32769, 100});
    Reject([&] { sample(1); }, "invalid viewport"); Put(cam, 0xD0 + 0x154, EspViewport{0, 0, 1200, 600});
    cameraTable[19] = 0; Reject([&] { sample(1); }, "unsupported projection");
    cameraTable[19] = espProjectionGetter; fixtureCamera = 0;
    Check(sample(1).Find("waiting") != nullptr, "temporarily missing camera clears the frame without terminating a run");
    fixtureCamera = Address(cam);
    Check(!sample(1).Find("waiting"), "camera sampling resumes when the gameplay camera returns");
    Put(scene.context, 0x178, int{7});
    Check(!Invoke(request(1)).Find("entity"), "a restarting mission reports a successful read with no current player");
    Put(scene.context, 0x178, int{8}); scene.playerRecords[0] = 0;
    Check(!Invoke(request(1)).Find("entity"), "a new scene can wait for Agent 47 to spawn");
    scene.playerRecords[0] = Address(scene.player);
    Check(!sample(1).Find("waiting"), "the same ESP request resumes after mission restart");
    Check(getterReads == 0 && scalarWrites == 0 && transformWrites == 0, "ESP sampling never enumerates unrelated getters or mutates actors");
    disguiseSpatialType = oldSpatial; disguiseActorTable = oldActorTable;
    npcManager = oldManager; npcManagerVtable = oldManagerTable; espViewportGetter = espDestinationGetter = espProjectionGetter = 0;
}
