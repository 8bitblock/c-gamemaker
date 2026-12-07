// Production backend selection with owned stub backends; no game is accessed.
#include "../../trainers/HelperRuntime/NativeGameRuntime/NativeGameDispatch.cpp"
#include <cstdio>

namespace {
unsigned glacierInitializations = 0, apexInitializations = 0, enfusionInitializations = 0;
unsigned glacierCalls = 0, apexCalls = 0, enfusionCalls = 0, assertions = 0;
void Check(bool condition, const char* message) { if (!condition) throw std::runtime_error(message); ++assertions; }
template<class Action> void Refused(Action action, const char* message)
{
    try { action(); } catch (const std::exception&) { ++assertions; return; }
    throw std::runtime_error(message);
}
}
namespace nativegame {
void InitializeGlacier(const RuntimeContext&) { ++glacierInitializations; }
void InitializeApex(const RuntimeContext&) { ++apexInitializations; }
void InitializeEnfusion(const RuntimeContext&) { ++enfusionInitializations; }
json::Value ExecuteGlacier(const json::Value&, const RequestContext& context) { context.check(); ++glacierCalls; return json::Parse("{\"engine\":\"Glacier\"}"); }
json::Value ExecuteApex(const json::Value&, const RequestContext& context) { context.check(); ++apexCalls; return json::Parse("{\"engine\":\"Apex\"}"); }
json::Value ExecuteEnfusion(const json::Value&, const RequestContext& context) { context.check(); ++enfusionCalls; return json::Parse("{\"engine\":\"Enfusion\"}"); }
}
int main(int argc, char** argv)
{
    try {
        using namespace nativegame;
        Check(argc == 2, "Choose a fixture backend.");
        RuntimeContext hitman{ 123, 987654321, L"C:\\owned\\HITMAN3.exe", GlacierHash, "owned-runtime" };
        RuntimeContext hunter{ 124, 987654322, L"C:\\owned\\theHunterCotW_F.exe", ApexHash, "owned-runtime" };
        RuntimeContext reforger{ 125, 987654323, L"C:\\owned\\ArmaReforgerSteam.exe", enfusion::Reforger18013.sha256, "owned-runtime" };
        Check(SelectNativeGame(hitman) == NativeGameKind::Glacier, "HITMAN exact build selected the wrong backend.");
        auto updatedHitman = hitman; updatedHitman.executableSha256 = UpdatedGlacierHash;
        Check(SelectNativeGame(updatedHitman) == NativeGameKind::Glacier, "Updated equivalent HITMAN image did not select Glacier.");
        Check(SelectNativeGame(hunter) == NativeGameKind::Apex, "theHunter exact build selected the wrong backend.");
        Check(SelectNativeGame(reforger) == NativeGameKind::Enfusion, "Arma Reforger exact build selected the wrong backend.");
        auto updatedReforger = reforger; updatedReforger.executableSha256 = enfusion::Reforger19037.sha256;
        Check(SelectNativeGame(updatedReforger) == NativeGameKind::Enfusion, "Updated Arma Reforger did not select Enfusion.");
        auto diagnosticReforger = updatedReforger; diagnosticReforger.executablePath = L"C:\\owned\\ArmaReforgerSteamDiag.exe";
        Refused([&] { SelectNativeGame(diagnosticReforger); }, "The diagnostic executable selected the retail Enfusion backend.");
        auto changed = hitman; changed.executableSha256[0] = '1';
        Refused([&] { SelectNativeGame(changed); }, "A filename alone selected a backend.");
        changed = hitman; changed.executablePath = hunter.executablePath;
        Refused([&] { SelectNativeGame(changed); }, "Cross-game filename/hash was accepted.");
        changed = hunter; changed.executablePath = L"C:\\owned\\another.exe";
        Refused([&] { SelectNativeGame(changed); }, "A renamed executable selected a backend.");
        bool apex = std::string(argv[1]) == "Apex";
        bool enfusion = std::string(argv[1]) == "Enfusion";
        bool glacier = !apex && !enfusion;
        const auto& firstBuild = apex ? hunter : enfusion ? reforger : hitman;
        const auto& secondBuild = enfusion ? updatedReforger : updatedHitman;
        for (int variant = 0; variant < (apex ? 1 : 2); ++variant)
        {
        // Owned fixtures reset only their selection state to model two separate game processes.
        selected.reset(); glacierInitializations = apexInitializations = enfusionInitializations = glacierCalls = apexCalls = enfusionCalls = 0;
        const auto& target = variant == 0 ? firstBuild : secondBuild;
        const auto& other = glacier ? hunter : hitman;
        auto request = json::Parse(std::string("{\"operation\":\"Describe\",\"expectedModule\":\"") +
            (apex ? ApexModule : enfusion ? EnfusionModule : GlacierModule) + "\",\"expectedSha256\":\"" + target.executableSha256 + "\"}");
        RequestContext context{ target, 0, [] {} };
        Refused([&] { ExecuteNativeGame(request, context); }, "Request executed before backend initialization.");
        InitializeNativeGame(target); InitializeNativeGame(target);
        Check(glacierInitializations == (glacier ? 1u : 0u) && apexInitializations == (apex ? 1u : 0u) && enfusionInitializations == (enfusion ? 1u : 0u), "Initialization dispatched more than once or to multiple games.");
        Refused([&] { InitializeNativeGame(other); }, "An initialized runtime switched games.");
        auto result = ExecuteNativeGame(request, context);
        Check(result.Find("engine") && result.Find("engine")->text == (apex ? "Apex" : enfusion ? "Enfusion" : "Glacier"), "Request selected a different backend.");
        Check(glacierCalls == (glacier ? 1u : 0u) && apexCalls == (apex ? 1u : 0u) && enfusionCalls == (enfusion ? 1u : 0u), "Request reached multiple backends.");
        RequestContext expired{ target, 0, [] { throw std::runtime_error("revoked"); } };
        Refused([&] { ExecuteNativeGame(request, expired); }, "Revoked request reached a backend.");
        auto crossGame = json::Parse(std::string("{\"operation\":\"Describe\",\"expectedModule\":\"") +
            (glacier ? ApexModule : GlacierModule) + "\",\"expectedSha256\":\"" + other.executableSha256 + "\"}");
        Refused([&] { ExecuteNativeGame(crossGame, context); }, "Request payload switched the active game.");
        auto stale = target; stale.runtimeSession = "different-runtime";
        RequestContext staleContext{ stale, 0, [] {} };
        Refused([&] { ExecuteNativeGame(request, staleContext); }, "A stale runtime session reached a backend.");
        auto unknown = json::Parse("{\"operation\":\"Describe\"}");
        Refused([&] { ExecuteNativeGame(unknown, context); }, "A request without build binding reached a backend.");
        auto unknownBuild = request;
        for (auto& member : unknownBuild.members) if (member.first == "expectedSha256") member.second.text = std::string(64, '0');
        Refused([&] { ExecuteNativeGame(unknownBuild, context); }, "An unknown request build reached a backend.");
        if (!apex)
        {
            const auto& otherBuild = variant == 0 ? secondBuild : firstBuild;
            Refused([&] { InitializeNativeGame(otherBuild); }, "Initialization switched between accepted build hashes.");
            auto crossBuild = request;
            for (auto& member : crossBuild.members) if (member.first == "expectedSha256") member.second.text = otherBuild.executableSha256;
            Refused([&] { ExecuteNativeGame(crossBuild, context); }, "An old/new helper hash crossed an exact runtime build binding.");
            RequestContext otherBuildContext{otherBuild, 0, [] {}};
            Refused([&] { ExecuteNativeGame(crossBuild, otherBuildContext); }, "Changing the runtime context hash bypassed its initialized identity.");
        }
        Check(glacierCalls + apexCalls + enfusionCalls == 1, "Refused requests still reached a backend.");
        }
        std::printf("PASS %u %s dispatch assertions; owned contexts only, no game access\n", assertions, apex ? "Apex" : enfusion ? "Enfusion" : "Glacier");
        return 0;
    }
    catch (const std::exception& error) { std::fprintf(stderr, "FAIL %s\n", error.what()); return 1; }
}
