Optional helper-runtime and offline binding components

The loader archives are unmodified, pinned BepInEx distributions. Their download URLs and SHA-256 hashes are recorded in pinned-archives.json. components-inventory.json records each bundled DLL's exact path, product version, and SHA-256 hash. licenses.json records the downloaded upstream notices and their hashes; existing notices/NativeRecovery includes AssetRipper.Primitives and Iced notices.

BepInEx 5.4.23.6 is MIT. BepInEx 6 build 791 is LGPL-2.1. Il2CppInterop 1.5.3 is LGPL-3.0. UnityDoorstop 4.6.0 is LGPL-2.1. Their corresponding source archives and complete license text are included beside this file. sources.json records provenance and hashes. The Il2CppInterop license file includes the incorporated GPL-3.0 text.

TrainerStudio's provider source is in trainers/HelperRuntime and its common dispatcher/serializer source is in src/TrainerStudio.HelperRuntime. The offline binding worker source is in src/TrainerStudio.Il2CppBindingWorker. These use shared DLL references; they do not embed the third-party implementations. Rebuild with scripts/Prepare-HelperRuntimeComponents.ps1 -BuildProviders, then scripts/publish.ps1. Compatibility hashes deliberately select the documented qualification stack; substitute ABI-compatible library builds in a source build by updating those explicit pins. Modification of these libraries and reverse engineering to debug such modifications are permitted.

No game binaries or game-specific recovered interop assemblies are distributed with TrainerStudio. Matching Unity base libraries are downloaded to the user's app cache during generation when absent, with progress, and reused offline after validation.
