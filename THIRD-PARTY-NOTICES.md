# Third-party components

The original Trainer Studio application and debugger integration are kept separate from third-party code. This project does not adopt a GPL debugger foundation or redistribute Microsoft's Visual Studio debugger.

| Component | Version | License | Source |
| --- | --- | --- | --- |
| Electron | 45.0.0 | MIT, with Chromium/Node and bundled notices | https://github.com/electron/electron |
| MinHook and Hacker Disassembler Engine (WGL presentation) | Vendored x64 sources used by the Bloons adapter | BSD-2-Clause, see `notices/MinHook-LICENSE.txt` | https://github.com/TsudaKageyu/minhook |
| .NET / Windows Desktop runtime | 10.0.12 (see published runtimeconfig) | MIT and bundled third-party notices | https://github.com/dotnet/runtime |
| .NET adapter reference assemblies | .NET 8 (exact pack recorded with portable references) | MIT and bundled third-party notices | https://github.com/dotnet/runtime |
| AvalonEdit | 6.3.1.120 | MIT | https://github.com/icsharpcode/AvalonEdit |
| ICSharpCode.Decompiler (ILSpy engine) | 11.1.0.9782 | MIT | https://github.com/icsharpcode/ILSpy/tree/a6909b2e1062d2404a52711926fa74030bd96119 |
| Iced x86/x64 decoder | 1.21.0 | MIT | https://github.com/icedland/iced/tree/601c40570d6c986c8e1a6a2e483dd2fdf5ade552 |
| LibCpp2IL and WasmDisassembler | 2022.1.0-pre-release.21 | MIT | https://github.com/SamboyCoding/Cpp2IL/tree/58fc404ac503f4e512055cafc48c03088fc6e224 |
| AssetRipper.Primitives | 3.2.0 | MIT | https://github.com/AssetRipper/AssetRipper.Primitives/tree/d759b3db98bf2a1cb8c2181faf5d405610aac585 |
| Roslyn Common, CSharp, Scripting, Workspaces, Features | 4.14.0 | MIT | https://github.com/dotnet/roslyn |
| ClrDebug | 0.4.2 | MIT | https://github.com/lordmilko/ClrDebug |
| dnlib | 4.5.0 | MIT | https://github.com/0xd4d/dnlib |
| Microsoft.Diagnostics.DbgShim | 9.0.661903 | MIT | https://github.com/dotnet/diagnostics |
| Microsoft.Diagnostics.Runtime (ClrMD) | 4.0.732401 | MIT | https://github.com/microsoft/clrmd |
| Managed inspection transitive runtime dependencies | Exact versions in `notices/ManagedInspection/packages.json` | MIT and included package notices | Sources in the inventory |
| Mono.Debugger.Soft | e7fbb713d156d11193ed404783ad6fe9c4042a6d | MIT | https://github.com/mono/debugger-libs |
| Mono.Cecil | 0.11.6 | MIT | https://github.com/jbevain/cecil |
| BepInEx Unity Mono loader | 5.4.23.6 | MIT | https://github.com/BepInEx/BepInEx/tree/v5.4.23.6 |
| BepInEx Unity Mono/IL2CPP loader | 6.0.0-be.791+b782da4 | LGPL-2.1 | https://github.com/BepInEx/BepInEx/tree/b782da4 |
| Il2CppInterop | 1.5.3 | LGPL-3.0 | https://github.com/BepInEx/Il2CppInterop/tree/v1.5.3 |
| Cpp2IL Core / LibCpp2IL / StableNameDotNet / WasmDisassembler (binding worker) | 2022.1.0-development.1452 | MIT | https://github.com/SamboyCoding/Cpp2IL/tree/558ddd98642010897d54316b51fbaa7889fda093 |
| UnityDoorstop (bundled loader) | 4.6.0 | LGPL-2.1 | https://github.com/NeighTools/UnityDoorstop/tree/v4.6.0 |
| Newtonsoft.Json (helper bridges) | 13.0.3 | MIT | https://github.com/JamesNK/Newtonsoft.Json/tree/13.0.3 |
| Lib.Harmony (CLR helper hooks) | 2.4.2 | MIT | https://github.com/pardeike/Harmony/tree/a264a1bf1ce689e4589e8dcc54b1e2818602a90a |
| Microsoft.SymbolStore / Microsoft.FileFormats | 1.0.411401 | MIT | https://github.com/dotnet/symstore |

Full notices are included under `notices` and the debugger worker's `Licenses` folder. Self-contained .NET runtime notices are copied from the exact restored runtime packs into `notices/dotnet`. Electron's `LICENSE` and `LICENSES.chromium.html` remain alongside `Trainer Launcher.exe`; the launcher runs no remote web content. Electron development tooling is not a runtime dependency of the maker.

Managed C# recovery and IL disassembly use the MIT-licensed ILSpy engine, not a bundled dnSpy debugger. Its pinned package metadata, package hash, and upstream license are under `notices/ManagedRecovery`. Recovery reads compiled metadata and IL without loading the inspected assembly as executable code. Decompiled game source and game assemblies are not bundled with the app.

Native PE disassembly uses Iced. Offline IL2CPP schemas and native method mappings use the pinned LibCpp2IL parser in a disposable worker; its WasmDisassembler dependency is included, although this UI only accepts Windows x86/x64 PE inputs. AssetRipper.Primitives supplies Unity version types. Package hashes, exact NuGet metadata, and unmodified upstream licenses are under `notices/NativeRecovery`. The app does not bundle proprietary game files, recovered game source, parser plugins, or a native target loader for this feature.

Managed field inspection uses a matching diagnostic library from the target's installed CLR runtime. It does not redistribute game assemblies or source, call game methods, download replacement diagnostic libraries, or use the Azure authentication functionality bundled transitively with ClrMD. Its Microsoft/ClrMD licenses, restored package notices, and exact dependency inventory are under `notices/ManagedInspection`. The inventory maps each dependency to its included license files and version-specific upstream license; `notices/ManagedInspection/README.txt` records their provenance.

Optional Unity helper setup includes separately loaded BepInEx, Il2CppInterop, and UnityDoorstop components. Their unmodified upstream licenses and corresponding source archives are under `notices/HelperRuntime`; `sources.json` records exact archive URLs and hashes. They remain replaceable shared components. The app's hash checks select compatible setup inputs; source rebuilds can use replacement components by updating the explicit compatibility manifest. Reverse engineering for debugging modifications to these libraries is permitted. No game assembly is loaded inside the script worker.

`notices/HelperRuntime/components-inventory.json` records the exact binaries shipped in each pinned loader, including HarmonyX, AsmResolver, AssetRipper.CIL/Primitives, Disarm, Capstone.NET, Iced, Mono.Cecil/MonoMod, SemanticVersioning, Dobby, and the loader's .NET 6.0.7 runtime. Their notices are in that folder or the existing NativeRecovery/ManagedInspection notice folders. Matching Unity reference libraries are downloaded separately into the app cache for local binding generation; proprietary game binaries and generated interop assemblies are not part of the app distribution.

The repository's deterministic test fixtures are original test code. The Barotrauma source used for local checksum validation is not included in the application or portable package.
