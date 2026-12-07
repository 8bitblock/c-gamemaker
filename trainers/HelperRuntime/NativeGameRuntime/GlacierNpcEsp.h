// Sample one camera and the active NPC list on the game update thread. Only
// logical IDs, normalized screen coordinates and distances leave the process.
constexpr char NpcEspProperty[] = "trainer.NpcEsp";
uintptr_t espViewportGetter = 0, espDestinationGetter = 0, espProjectionGetter = 0;

struct EspViewport { uint32_t x, y, width, height; };
struct EspCamera
{
    DirectX::XMMATRIX worldToClip;
    EspViewport viewport;
    uint32_t frameWidth, frameHeight;
};
std::optional<EspCamera> ReadEspCamera(uintptr_t reference)
{
    if (!reference) return {};
    // The qualified current-camera function returns the ZCameraEntity itself.
    // Its embedded reference can resolve to a composite entity with a different spatial interface.
    ResolveReference(reference);
    uintptr_t spatial = Offset(reference, -8);
    uintptr_t camera = Offset(spatial, 0xD0), table = Read<uintptr_t>(camera);
    if (!espViewportGetter || !espProjectionGetter || Read<uintptr_t>(Offset(table, 7 * 8)) != espViewportGetter ||
        Read<uintptr_t>(Offset(table, 19 * 8)) != espProjectionGetter)
        Fail("The active HITMAN camera uses an unsupported projection or viewport.");
    auto viewport = Read<EspViewport>(Offset(camera, 0x154));
    if (!viewport.width || !viewport.height) return {};
    if (viewport.width > 32768 || viewport.height > 32768 || viewport.x > 32768 || viewport.y > 32768)
        Fail("The gameplay camera returned invalid viewport dimensions.");
    auto frame = viewport;
    if (viewport.x || viewport.y)
    {
        // Slot 8 returns the viewport supplied by the render destination. Use
        // its extent for an inset camera rather than stretching the inset across the overlay.
        if (!espDestinationGetter || Read<uintptr_t>(Offset(table, 8 * 8)) != espDestinationGetter)
            Fail("The active HITMAN camera has an unsupported render destination.");
        frame = Read<EspViewport>(Offset(camera, 0x164));
        if (frame.x || frame.y || frame.width > 32768 || frame.height > 32768 ||
            viewport.x + viewport.width > frame.width || viewport.y + viewport.height > frame.height) return {};
    }
    Matrix projection = Read<Matrix>(Offset(camera, 0x94));
    for (float entry : projection.values) if (!std::isfinite(entry)) Fail("The current camera projection is invalid.");
    if (projection.values[0] <= 0 || projection.values[5] <= 0 || projection.values[11] >= 0 || projection.values[15] != 0)
        return {};
    Matrix pose = WorldMatrix(spatial);
    using namespace DirectX;
    XMVECTOR determinant;
    XMMATRIX worldToView = XMMatrixInverse(&determinant, XMLoadFloat4x4(reinterpret_cast<const XMFLOAT4X4*>(pose.values)));
    float det = XMVectorGetX(determinant);
    if (!std::isfinite(det) || std::abs(det) < 0.000001f) return {};
    return EspCamera{worldToView * XMLoadFloat4x4(reinterpret_cast<const XMFLOAT4X4*>(projection.values)),
        viewport, frame.width, frame.height};
}

// Clip the standing segment before the perspective divide. One end may
// cross the near plane when an actor passes close to a tilted camera.
bool EspScreenSegment(const EspCamera& camera, float x, float y, float z,
    DirectX::XMFLOAT2& feet, DirectX::XMFLOAT2& head)
{
    using namespace DirectX;
    auto a = XMVector4Transform(XMVectorSet(x, y, z, 1), camera.worldToClip);
    auto b = XMVector4Transform(XMVectorSet(x, y, z + 1.75f, 1), camera.worldToClip);
    // Both returned endpoints must be inside the D3D depth interval 0 <= Z <= W.
    auto clipPlane = [&](float first, float second) {
        if (!std::isfinite(first) || !std::isfinite(second) || (first < 0 && second < 0)) return false;
        if ((first < 0) != (second < 0))
        {
            auto intersection = XMVectorLerp(a, b, first / (first - second));
            if (first < 0) a = intersection;
            else b = intersection;
        }
        return true;
    };
    if (!clipPlane(XMVectorGetZ(a), XMVectorGetZ(b)) ||
        !clipPlane(XMVectorGetW(a) - XMVectorGetZ(a), XMVectorGetW(b) - XMVectorGetZ(b))) return false;
    auto project = [&](FXMVECTOR clip, XMFLOAT2& point) {
        float w = XMVectorGetW(clip);
        if (!(w > 0.00001f)) return false;
        const auto& v = camera.viewport;
        point.x = (v.x + 0.5f * (1 + XMVectorGetX(clip) / w) * v.width) / camera.frameWidth;
        point.y = (v.y + 0.5f * (1 - XMVectorGetY(clip) / w) * v.height) / camera.frameHeight;
        return std::isfinite(point.x) && std::isfinite(point.y);
    };
    return project(a, feet) && project(b, head);
}

Value ReadNpcEsp(Job& job, const Entity& player, int limit)
{
    const uintptr_t cameraReference = CurrentCameraReference();
    const auto camera = ReadEspCamera(cameraReference);
    auto waiting = [] { return Object({{"waiting", String("Waiting for the gameplay camera.")}, {"aspect", Numeric(1)}, {"markers", Array()}}); };
    if (!camera) return waiting();
    const auto origin = WorldMatrix(QualifiedSpatialAddress(player));
    const auto& view = camera->viewport;
    const double left = static_cast<double>(view.x) / camera->frameWidth;
    const double right = static_cast<double>(view.x + view.width) / camera->frameWidth;
    const double top = static_cast<double>(view.y) / camera->frameHeight;
    const double bottom = static_cast<double>(view.y + view.height) / camera->frameHeight;
    const double aspect = static_cast<double>(camera->frameWidth) / camera->frameHeight;
    struct Marker { uint64_t id; double distanceSquared; DirectX::XMFLOAT2 feet, head; };
    const auto actors = ActiveNpcActors(); // NPC manager enforces the 500-entry native capacity.
    std::vector<Marker> visible;
    visible.reserve(actors.size());
    std::set<uintptr_t> sampled;
    for (size_t i = 0; i < actors.size(); ++i)
    {
        if (i % 16 == 0) CheckJob(job);
        const auto& ref = actors[i];
        try
        {
            Entity actor{};
            if (!ValidOutfitRef(ref, disguiseActorTable, &actor) || actor.reference == player.reference ||
                sampled.count(actor.reference)) continue;
            // The actor manager queries ZSpatialEntity on the actor's linked geometry.
            // The spatial interface on the logical actor can be missing or at a different position.
            auto geometry = Read<uintptr_t>(Offset(ref[1], 0xC8));
            auto spatial = geometry ? QualifiedSpatialAddress(ResolveReference(geometry)) : 0;
            if (!spatial) spatial = QualifiedSpatialAddress(actor);
            if (!spatial) continue;
            const Matrix position = WorldMatrix(spatial);
            const float x = position.values[12], y = position.values[13], z = position.values[14];
            Marker marker{actor.id, OutfitDistanceSquared(origin, position), {}, {}};
            if (!EspScreenSegment(*camera, x, y, z, marker.feet, marker.head)) continue;
            sampled.insert(actor.reference);
            double halfWidth = std::max(3.0 / 720, 0.18 * std::abs(marker.feet.y - marker.head.y)) / aspect;
            if (std::min(marker.feet.x, marker.head.x) - halfWidth < right && std::max(marker.feet.x, marker.head.x) + halfWidth > left &&
                std::min(marker.feet.y, marker.head.y) < bottom && std::max(marker.feet.y, marker.head.y) > top)
                visible.push_back(marker);
        }
        catch (const std::runtime_error&) { /* Deleted or unqualified actors cannot supply a marker. */ }
    }
    if (CurrentCameraReference() != cameraReference) return waiting();
    CheckJob(job);
    std::sort(visible.begin(), visible.end(), [](const Marker& a, const Marker& b) {
        return a.distanceSquared == b.distanceSquared ? a.id < b.id : a.distanceSquared < b.distanceSquared;
    });
    Value markers = Array();
    for (size_t i = 0; i < std::min(static_cast<size_t>(limit), visible.size()); ++i)
    {
        const auto& m = visible[i];
        markers.items.push_back(Object({{"id", String(Hex(m.id))}, {"x", Numeric(m.feet.x)}, {"y", Numeric(m.feet.y)},
            {"headX", Numeric(m.head.x)}, {"headY", Numeric(m.head.y)}, {"distance", Numeric(std::sqrt(m.distanceSquared))}}));
    }
    return Object({{"markers", std::move(markers)}, {"aspect", Numeric(aspect)},
        {"viewport", Object({{"left", Numeric(left)}, {"right", Numeric(right)}, {"top", Numeric(top)}, {"bottom", Numeric(bottom)}})}});
}

void InitializeNpcEsp()
{
    // ICameraEntity slots 7 and 19 return SViewport and the 4x4 perspective
    // matrix. Project calls slot 19 and reads the viewport width and height.
    Anchor(0x119F450, "488D8154010000C3");
    Anchor(0x119F460, "488D8164010000C3");
    Anchor(0x119F610, "488D8194000000C3");
    Anchor(0x119F682, "FF90980000000F280DE15EBA000F57E4F30F2AA360010000");
    Anchor(0x11A06A6, "0F1181640100004881C130FFFFFF");
    Anchor(0x473FB9, "4C8D3DE0311B04488B43084C8B88C8000000");
    espViewportGetter = imageBase + 0x119F450;
    espDestinationGetter = imageBase + 0x119F460;
    espProjectionGetter = imageBase + 0x119F610;
}
