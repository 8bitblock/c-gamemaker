// Include after Glacier's reflection helpers, with <optional> included at file scope.
// The installed shared area helper's child 8 forwards SetTrue to child 16.
// Read the same local byte that ZPersistentBool exposes through IBoolCondition.
std::optional<bool> DiscoveryPersistentValue(const Entity& child)
{
    if (child.id != 0xE8B93657912C9245ULL || !child.type || !child.reference) return std::nullopt;
    uintptr_t instance = 0, condition = 0;
    for (const auto& item : Interfaces(child))
    {
        if (item.typeId == imageBase + 0x462D998 && item.name == "ZPersistentBool")
        {
            if (instance && instance != item.address) return std::nullopt;
            instance = item.address;
        }
        else if (item.typeId == imageBase + 0x4627F38 && item.name == "IBoolCondition")
        {
            if (condition && condition != item.address) return std::nullopt;
            condition = item.address;
        }
    }
    if (!instance && condition) instance = Offset(condition, -0x18);
    if (!instance || (condition && condition != Offset(instance, 0x18)) ||
        Read<uintptr_t>(instance) != imageBase + 0x1DDBB00 ||
        Read<uintptr_t>(instance + 0x18) != imageBase + 0x1DDBAA0 ||
        Read<uintptr_t>(imageBase + 0x1DDBAA0 + 5 * sizeof(uintptr_t)) != imageBase + 0x32D5D0)
        return std::nullopt;

    // Post-init configures this helper as server-synced, binds its RepositoryItem
    // and replaces the template's example identifier with this specific area.
    if (Read<uint32_t>(instance + 0x44) != 1 || !Read<uintptr_t>(instance + 0x28)) return std::nullopt;
    const auto nativeId = Read<NativeString>(instance + 0x30);
    size_t length = nativeId.length & 0x3FFFFFFFu;
    if (!length || length > 256) return std::nullopt;
    const auto key = StringData(nativeId);
    if (key.empty() || key == "AD_LEVELCODENAME_AREANAME" || key.find('\0') != std::string::npos) return std::nullopt;
    auto value = Read<uint8_t>(instance + 0x40);
    return value <= 1 ? std::optional<bool>(value != 0) : std::nullopt;
}
