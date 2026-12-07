// The objective's original authored record is returned by IContractObjective slot 1.
// A specific weapon/disguise condition can live on the parent and name another
// objective by UUID. Never associate a condition by its position in either list.
using ObjectiveRepoFind = void*(*)(uintptr_t, uintptr_t*, const InventoryGuid*);
uintptr_t objectiveRepoIndex{}, objectiveResourceContainer{};
ObjectiveRepoFind objectiveRepoFind{};

JournalValue FindObjectiveRepositoryRecord(const std::string& id)
{
    if (!objectiveRepoFind || !ObjectiveGuidText(id)) return {};
    const int index = Read<int>(objectiveRepoIndex);
    const auto container = Read<uintptr_t>(objectiveResourceContainer);
    if (!container || index < 0 || index >= 4194304 || static_cast<uint32_t>(index) >= Read<uint32_t>(container)) return {};
    const auto resources = Read<uintptr_t>(Offset(container, 8));
    const auto entry = Offset(resources, static_cast<int64_t>(index) * 64);
    if (Read<int>(Offset(entry, 0x20)) != 4) return {};
    const auto repository = Read<uintptr_t>(Offset(entry, 8));
    if (!repository) return {};
    const auto guid = ParseRepositoryGuid(id);
    std::array<uintptr_t,3> result{};
    __try { objectiveRepoFind(repository, result.data(), &guid); }
    __except (EXCEPTION_EXECUTE_HANDLER) { return {}; }
    return result[0] ? Read<JournalValue>(Offset(result[0], 16)) : JournalValue{};
}

std::string ObjectiveRepositoryName(const std::string& raw)
{
    auto id = Lower(raw);
    if (!ObjectiveGuidText(id)) return raw;
    try
    {
        const auto record = FindObjectiveRepositoryRecord(id);
        for (auto field : {"Name_LOC", "Title_LOC"})
        {
            const auto key = JournalString(JournalField(record, field));
            if (key.empty()) continue;
            const auto localized = LocalizedGameText(key);
            if (localized != key) return localized;
        }
        for (auto field : {"Name", "Title", "CommonName"})
        {
            const auto value = JournalString(JournalField(record, field));
            if (!value.empty()) return value;
        }
    }
    catch (const std::exception&) { } // Keep the authored ID when this repository entry is unavailable.
    return id;
}

std::string ObjectiveExitName(const std::string& raw)
{
    const auto id = Lower(raw);
    // Exit UUIDs identify placements inside an authored scene. The same UUID can
    // designate a different exit in another map. Match the loaded root TEMP too.
    const auto scene = DiscoveryResourceId(Offset(sceneContext, 0x60));
    if (scene == 0x00A29AD0B46C7795 && id == "757442c5-ce14-412e-aa56-d40e9bfad07e")
        return "Paris Main Gate / front door - " + id;
    if (scene == 0x00CBAACEE868D00C && id == "07a71270-12ce-43a6-bd89-ff46cd196c6b")
        return "New York Bank Main Entrance / front door - " + id;
    return ObjectiveRepositoryName(raw);
}

std::string ObjectiveText(std::string value)
{
    if (value.rfind("$loc ", 0) == 0)
    {
        do { value.erase(0, 5); } while (value.rfind("$loc ", 0) == 0);
        return LocalizedGameText(value);
    }
    constexpr char repository[] = "$($repository ";
    if (value.rfind(repository, 0) == 0 && value.size() == sizeof(repository) - 1 + 36 + 6 &&
        value.compare(value.size() - 6, 6, ").Name") == 0)
        return ObjectiveRepositoryName(value.substr(sizeof(repository) - 1, 36));
    return value.empty() || value[0] == '$' ? std::string{} : JournalTitle(value);
}
std::string ObjectiveDisplayText(JournalValue field)
{
    const auto plain = ObjectiveText(JournalString(field));
    if (!plain.empty()) return plain;
    const auto loc = JournalField(field, "$loc");
    const auto arg = ObjectiveText(JournalString(JournalField(loc, "data")));
    const auto key = JournalString(JournalField(loc, "key"));
    auto title = LocalizedGameText(key);
    if (arg.empty()) return title;
    if (title.empty() || title == key) return arg;
    for (auto token : {"{0}", "%s"})
    {
        const auto offset = title.find(token);
        if (offset != std::string::npos) return title.replace(offset, std::strlen(token), arg);
    }
    return title + " (" + arg + ")";
}

void NameMissionObjectives(std::vector<MissionObjective>& rows)
{
    std::map<std::string, std::string> conditions;
    for (auto& row : rows)
    {
        if (row.key.empty()) continue;
        try
        {
            const auto record = Read<JournalValue>(Offset(row.instance, 0x80));
            const auto hud = JournalField(record, "HUDTemplate");
            std::string name = ObjectiveDisplayText(JournalField(hud, "display"));
            if (name.empty()) name = ObjectiveDisplayText(JournalField(record, "BriefingText"));
            if (name.empty()) name = ObjectiveText(row.label);
            if (!name.empty()) row.label = name;

            const auto targets = JournalArray(JournalField(JournalField(JournalField(record, "Definition"), "Context"), "Targets"), 128);
            const auto event = JournalField(record, "SuccessEvent");
            auto target = targets.count == 1 ? JournalString(Read<JournalValue>(targets.data)) : std::string{};
            if (target.empty() && JournalString(JournalField(event, "EventName")) == "Kill")
                target = JournalString(JournalField(JournalField(event, "EventValues"), "RepositoryId"));
            if (!target.empty())
            {
                const auto resolved = ObjectiveRepositoryName(target);
                if (name.empty() || row.label == row.fallback) row.label = resolved;
                else if (row.label.find(resolved) == std::string::npos) row.detail = resolved;
            }
            const auto exits = JournalArray(JournalField(record, "Exits"), 128);
            for (size_t i = 0; i < exits.count; ++i)
            {
                const auto exit = JournalString(Read<JournalValue>(exits.data + i * sizeof(JournalValue)));
                if (!exit.empty()) row.detail += (row.detail.empty() ? "" : ", ") + ObjectiveExitName(exit);
            }
            auto links = JournalArray(JournalField(record, "TargetConditions"), 128);
            for (size_t i = 0; i < links.count; ++i)
            {
                const auto link = Read<JournalValue>(links.data + i * sizeof(JournalValue));
                const auto child = Lower(JournalString(JournalField(link, "ObjectiveId")));
                if (!ObjectiveGuidText(child)) continue;
                const auto type = Lower(JournalString(JournalField(link, "Type")));
                const auto id = JournalString(JournalField(link, "RepositoryId"));
                auto method = JournalString(JournalField(link, "KillMethod"));
                std::string label;
                if (type == "killmethod_specificitem" && !id.empty()) label = "Kill with " + ObjectiveRepositoryName(id);
                else if (type == "disguise" && !id.empty()) label = "Wear " + ObjectiveRepositoryName(id);
                else if (type == "hitmansuit") label = "Wear 47's suit";
                else if (type.rfind("killmethod", 0) == 0 && !method.empty()) label = "Kill method - " + method;
                if (label.empty()) continue;
                if (!target.empty()) label += " (" + ObjectiveRepositoryName(target) + ")";
                else if (row.label != row.fallback) label += " (" + row.label + ")";
                auto [found, inserted] = conditions.emplace(child, label);
                if (!inserted && found->second != label) found->second.clear();
            }
        }
        catch (const std::exception&) { } // A missing translation or partial record never prevents selection by UUID.
    }
    for (auto& row : rows)
    {
        if (row.key.empty()) continue;
        const auto found = conditions.find(row.key.substr(row.key.rfind('|') + 1));
        if (found != conditions.end() && !found->second.empty()) row.label = found->second;
    }
}
