# BTD6 authoring with offline native/IL2CPP recovery

Maker can analyze the installed BTD6 files and prepare external memory controls without a live adapter or computer-use automation. Analysis does not run BTD6. Running a saved memory control later still needs an explicit normal attachment to a running game.

1. Select the BTD6 project and open **Native / IL2CPP recovery**. Maker selects the adjacent `GameAssembly.dll` when present.
2. Select `BloonsTD6_Data/il2cpp_data/Metadata/global-metadata.dat`. For the tested Steam build 26122510, the exact Unity version is `6000.3.23f1` and metadata version is 39. Use the version belonging to your own installed pair after updates.
3. Choose **Load IL2CPP metadata**. Search for `InGame`, `UnityToSimulation`, or `KonFuze`; select a type to view its fields and methods. **Disassemble selected method** displays file-backed native instructions at a recovered method RVA.
4. Expand **Create a memory draft from an explicit address recipe** to prepare a Watch or Set-value draft, or choose **Create helper draft**. Supply the complete module data address or pointer-root chain yourself. Field offsets and method RVAs are not live value addresses. No address is filled automatically from a selected field or method.

The offline test recovered 29,369 types across 118 assembly images. On the tested file pair, `InGame.instance` is at static-storage offset 0, `InGame.bridge` is at object offset 192, and `InGame.Update` maps to native RVA `0xA8E250`. `KonFuze.honey` is a `System.Double` at object offset 40. These are static layout/code observations, not confirmation that a particular match object currently exists.

The prior [verified inspection recipes](verified-inspection.json) contain module-rooted pointer chains for the numeric cash, lives, and shield copies. That earlier read-only match test reported 1,155 cash, 200 lives, and 25 shield. Its process has exited; absolute addresses are stale, and the recipes were not accepted across a restarted match. The new recovery test only read installed files and checked the recovered offsets against those earlier observations.

Cash and lives use the game's `KonFuze` protected-value wrapper. Writing its matching double alone does not establish a valid game change. Do not convert the inspector into cash/lives setters on that basis. Native recovery lets you inspect the wrapper and author explicit ordinary memory controls, but does not automatically reconstruct a valid external update of protected values or game-thread behavior. No new writable BTD6 cash/lives control is claimed as tested.

File identities for the offline test:

- `GameAssembly.dll`: `CAF18ADDE5B26658F65A8D040413624886FF90BB15C789A29DED4736F6E6689C`.
- `global-metadata.dat`: `FE394723C3FAC17693C519526ECA172B7A8BA400CE05D6CD9600670D97A8F3F9`.
- Local analysis evidence: `artifacts/il2cpp-recovery`; these local results and proprietary input files are not bundled into the portable app.

The adapter and loader directories remain separate, unverified development work. This recovery workflow neither installs nor runs them.
