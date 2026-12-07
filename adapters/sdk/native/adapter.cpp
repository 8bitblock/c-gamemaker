#include "trainer_adapter.hpp"

// Replace the cooperative host callback with this game's verified API and dispatcher.
// TS_Pump is called by the host update thread; do not cache moving game object addresses.
ts::JsonObject ts::execute(const std::wstring& command, const JsonObject& arguments) {
    return host_call(command, arguments);
}
