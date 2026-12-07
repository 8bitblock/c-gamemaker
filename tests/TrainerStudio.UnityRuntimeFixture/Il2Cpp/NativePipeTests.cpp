// Exercise the production, internal pipe reader without starting Unity or loading GameAssembly.
#include "../../../trainers/HelperRuntime/UnityIl2CppNative/Runtime.cpp"
#include <future>

void CheckFrame(const char* description, const std::vector<std::string>& chunks,
    bool expectedSuccess, const std::string& expectedLine = {}, bool keepClientOpen = false)
{
    std::wstring name = L"\\\\.\\pipe\\TrainerStudio.Il2CppFrameTest." + std::to_wstring(GetCurrentProcessId());
    HANDLE server = CreateNamedPipeW(name.c_str(), PIPE_ACCESS_INBOUND | FILE_FLAG_OVERLAPPED | FILE_FLAG_FIRST_PIPE_INSTANCE,
        PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_REJECT_REMOTE_CLIENTS, 1, 0, 128 * 1024, 0, nullptr);
    if (server == INVALID_HANDLE_VALUE) throw std::runtime_error("Could not create fixture pipe.");
    HANDLE client = CreateFileW(name.c_str(), GENERIC_WRITE, 0, nullptr, OPEN_EXISTING, 0, nullptr);
    if (client == INVALID_HANDLE_VALUE) { CloseHandle(server); throw std::runtime_error("Could not open fixture pipe."); }
    for (const auto& chunk : chunks)
    {
        DWORD written = 0;
        if (!WriteFile(client, chunk.data(), static_cast<DWORD>(chunk.size()), &written, nullptr) || written != chunk.size())
        { CloseHandle(client); CloseHandle(server); throw std::runtime_error("Could not send fixture bytes."); }
    }
    if (!keepClientOpen) CloseHandle(client);
    std::string line;
    bool success = ReadLine(server, line, GetTickCount64() + (keepClientOpen ? 50 : 3000));
    if (keepClientOpen) CloseHandle(client);
    CloseHandle(server);
    if (success != expectedSuccess || (success && line != expectedLine)) throw std::runtime_error(description);
    std::printf("PASS %s\n", description);
}

void CheckUnreadReply()
{
    const std::wstring name = L"\\\\.\\pipe\\TrainerStudio.Il2CppReplyTest." + std::to_wstring(GetCurrentProcessId());
    auto makeServer = [&] {
        return CreateNamedPipeW(name.c_str(), PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED | FILE_FLAG_FIRST_PIPE_INSTANCE,
            PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_REJECT_REMOTE_CLIENTS, 1, 65536, 65536, 0, nullptr);
    };
    HANDLE server = makeServer();
    if (server == INVALID_HANDLE_VALUE) throw std::runtime_error("Could not create fixture reply pipe.");
    HANDLE client = CreateFileW(name.c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_EXISTING, 0, nullptr);
    if (client == INVALID_HANDLE_VALUE) { CloseHandle(server); throw std::runtime_error("Could not open fixture reply pipe."); }
    auto send = std::async(std::launch::async, [server] {
        bool written = WriteAll(server, "reply\n");
        CloseHandle(server);
        return written;
    });
    bool returned = send.wait_for(std::chrono::seconds(2)) == std::future_status::ready;
    HANDLE next = returned ? makeServer() : INVALID_HANDLE_VALUE;
    char reply[16]; DWORD count = 0;
    bool received = ReadFile(client, reply, sizeof(reply), &count, nullptr) && std::string_view(reply, count) == "reply\n";
    CloseHandle(client);
    if (next != INVALID_HANDLE_VALUE) CloseHandle(next);
    if (!send.get() || !returned || next == INVALID_HANDLE_VALUE || !received)
        throw std::runtime_error("An unread reply must leave the server available and preserve the buffered response.");
    std::printf("PASS unread reply leaves the next connection available\n");
}

// Supply metadata-only IL2CPP functions. Any attempted invocation or class initialization fails the fixture.
void CheckBindingValidation()
{
    static int fieldCount = 1, fieldFlags = FieldStatic, fieldKind = TI4;
    static size_t fieldOffset = 48;
    auto owner = reinterpret_cast<Il2CppClass*>(1);
    auto valueType = reinterpret_cast<const Il2CppType*>(2);
    classes["Fixture.dll|Fixture.Player"] = owner;
    il2cpp.class_get_fields = [](Il2CppClass*, void** iterator) -> FieldInfo* {
        auto index = reinterpret_cast<uintptr_t>(*iterator);
        if (index >= static_cast<uintptr_t>(fieldCount)) return nullptr;
        *iterator = reinterpret_cast<void*>(index + 1); return reinterpret_cast<FieldInfo*>(index + 3);
    };
    il2cpp.field_get_name = [](FieldInfo*) { return "Score"; };
    il2cpp.field_get_flags = [](FieldInfo*) { return fieldFlags; };
    il2cpp.field_get_offset = [](FieldInfo*) { return fieldOffset; };
    il2cpp.field_get_type = [](FieldInfo*) { return reinterpret_cast<const Il2CppType*>(2); };
    il2cpp.type_get_type = [](const Il2CppType*) { return fieldKind; };
    il2cpp.type_is_byref = [](const Il2CppType*) { return false; };
    il2cpp.runtime_invoke = [](const MethodInfo*, void*, void**, Il2CppException**) -> Il2CppObject* { throw std::runtime_error("Binding validation invoked game code."); };
    il2cpp.runtime_class_init = [](Il2CppClass*) { throw std::runtime_error("Binding validation initialized a game class."); };
    auto catalog = std::make_unique<Catalog>();
    catalog->bindingId = std::string(64, 'A');
    std::string id(64, 'B');
    catalog->text = id + "\tFixture.dll\tFixture.Player\tScore\tF\t1\t0\tSystem.Int32\t0";
    catalog->lines.emplace(std::string_view(catalog->text.data(), 64), std::string_view(catalog->text));
    catalogs.push_back(std::move(catalog));
    Request request; request.bindingId = std::string(64, 'A'); request.operation = ValidateBindings;
    auto validate = [&] { fields.clear(); typeNames.clear(); return Execute("fixture", request, Checker{ [](void*) {}, nullptr }); };
    if (!validate().success || fields.at(id).offset != 48 || fields.at(id).type != valueType) throw std::runtime_error("Current field metadata was not resolved.");
    fieldOffset = 80;
    if (!validate().success || fields.at(id).offset != 80) throw std::runtime_error("An updated field offset was not rebound.");
    auto reject = [&](const char* description) {
        bool rejected = false;
        try { validate(); } catch (const Failure&) { rejected = true; }
        if (!rejected) throw std::runtime_error(description);
    };
    fieldFlags = FieldStatic | FieldInitOnly; reject("Changed readonly field was accepted.");
    fieldFlags = FieldStatic; fieldKind = TI8; reject("Changed field type was accepted.");
    fieldKind = TI4; fieldCount = 2; reject("Ambiguous field was accepted.");
    fieldCount = 0; reject("Missing field was accepted.");
    fieldCount = 1;
    bool cancelled = false;
    try { Execute("fixture", request, Checker{ [](void*) { Fail("cancelled"); }, nullptr }); } catch (const Failure&) { cancelled = true; }
    if (!cancelled) throw std::runtime_error("Binding validation ignored cancellation.");
    catalogs.clear(); fields.clear(); classes.clear(); typeNames.clear();
    std::printf("PASS binding validation refreshes offsets and rejects changed signatures without game code\n");
}

void CheckMethodBindingValidation()
{
    static uintptr_t firstMethod = 100;
    static int methodCount = 1, returnKind = TI4, parameterKind = TI4;
    static uint32_t methodFlags = MethodStatic, parameterCount = 1;
    static bool generic = false, unrelatedOverload = false;
    auto owner = reinterpret_cast<Il2CppClass*>(1);
    classes["Fixture.dll|Fixture.Player"] = owner;
    il2cpp.class_get_methods = [](Il2CppClass*, void** iterator) -> const MethodInfo* {
        auto index = reinterpret_cast<uintptr_t>(*iterator);
        if (index >= static_cast<uintptr_t>(methodCount)) return nullptr;
        *iterator = reinterpret_cast<void*>(index + 1); return reinterpret_cast<const MethodInfo*>(firstMethod + index);
    };
    il2cpp.method_get_name = [](const MethodInfo*) { return "Grant"; };
    il2cpp.method_is_generic = [](const MethodInfo*) { return generic; };
    il2cpp.method_get_flags = [](const MethodInfo*, uint32_t* implementation) { *implementation = 0; return methodFlags; };
    il2cpp.method_get_param_count = [](const MethodInfo*) { return parameterCount; };
    il2cpp.method_get_param = [](const MethodInfo* method, uint32_t) {
        uintptr_t identity = unrelatedOverload && reinterpret_cast<uintptr_t>(method) != firstMethod ? 4 : 2;
        return reinterpret_cast<const Il2CppType*>(identity);
    };
    il2cpp.method_get_return_type = [](const MethodInfo*) { return reinterpret_cast<const Il2CppType*>(3); };
    il2cpp.type_get_type = [](const Il2CppType* type) {
        auto identity = reinterpret_cast<uintptr_t>(type);
        return identity == 3 ? returnKind : identity == 4 ? static_cast<int>(TI8) : parameterKind;
    };
    il2cpp.type_is_byref = [](const Il2CppType*) { return false; };
    il2cpp.class_is_valuetype = [](const Il2CppClass*) { return false; };
    il2cpp.runtime_invoke = [](const MethodInfo*, void*, void**, Il2CppException**) -> Il2CppObject* { throw std::runtime_error("Method validation invoked game code."); };
    il2cpp.runtime_class_init = [](Il2CppClass*) { throw std::runtime_error("Method validation initialized a game class."); };
    auto catalog = std::make_unique<Catalog>();
    catalog->bindingId = std::string(64, 'C');
    std::string id(64, 'D');
    catalog->text = id + "\tFixture.dll\tFixture.Player\tGrant\tM\t1\t0\tSystem.Int32\t1\tSystem.Int32";
    catalog->lines.emplace(std::string_view(catalog->text.data(), 64), std::string_view(catalog->text));
    catalogs.push_back(std::move(catalog));
    Request request; request.bindingId = std::string(64, 'C'); request.operation = ValidateBindings;
    // Each metadata snapshot represents a freshly started game after an update.
    // The original helper descriptor stays identical while the live MethodInfo moves.
    auto validate = [&] { methods.clear(); typeNames.clear(); return Execute("fixture", request, Checker{ [](void*) {}, nullptr }); };
    if (!validate().success || methods.at(id).method != reinterpret_cast<const MethodInfo*>(100))
        throw std::runtime_error("Current method metadata was not resolved.");
    firstMethod = 200;
    if (!validate().success || methods.at(id).method != reinterpret_cast<const MethodInfo*>(200))
        throw std::runtime_error("An updated method address was not rebound.");
    methodCount = 2; unrelatedOverload = true;
    if (!validate().success || methods.at(id).method != reinterpret_cast<const MethodInfo*>(200))
        throw std::runtime_error("An unrelated method overload hid the exact signature.");
    unrelatedOverload = false;
    auto reject = [&](const char* description) {
        bool rejected = false;
        try { validate(); } catch (const Failure&) { rejected = true; }
        if (!rejected) throw std::runtime_error(description);
    };
    reject("Ambiguous method was accepted.");
    methodCount = 0; reject("Missing method was accepted.");
    methodCount = 1; methodFlags = 0; reject("Changed static method contract was accepted.");
    methodFlags = MethodStatic; returnKind = TI8; reject("Changed method return type was accepted.");
    returnKind = TI4; parameterKind = TI8; reject("Changed method parameter type was accepted.");
    parameterKind = TI4; parameterCount = 2; reject("Changed method parameter count was accepted.");
    parameterCount = 1; generic = true; reject("An open generic method was accepted.");
    catalogs.clear(); methods.clear(); classes.clear(); typeNames.clear();
    std::printf("PASS method validation refreshes addresses and rejects changed signatures without game code\n");
}

int main()
{
    try
    {
        std::string exact(64 * 1024, 'x');
        std::string unicode = std::string(4095, 'a') + "\xe2\x82\xac";
        CheckFrame("fragmented UTF-8 across the read buffer", { unicode.substr(0, 4096), unicode.substr(4096), "\n" }, true, unicode);
        CheckFrame("64 KiB followed by a separate delimiter", { exact, "\n" }, true, exact);
        CheckFrame("oversized request", { exact, "x\n" }, false);
        CheckFrame("two frames in one write", { "{}\n{}\n" }, false);
        CheckFrame("disconnect before a delimiter", { "partial" }, false);
        CheckFrame("deadline on an idle connection", {}, false, {}, true);
        CheckUnreadReply();
        CheckBindingValidation();
        CheckMethodBindingValidation();
        return 0;
    }
    catch (const std::exception& error) { std::fprintf(stderr, "FAIL %s\n", error.what()); return 1; }
}
