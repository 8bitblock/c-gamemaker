# Bloons TD6 command-line trainer builder

This console tool uses the same visual action generator, typed-input validation, project storage, package service, compiler worker, and LauncherHost as Maker. It opens no windows and contains no game offsets or built-in recipe specification.

The combined portable package includes the current-built executable at `trainers/BloonsTD6/builder/BloonsTD6.Builder.exe`. Its compile worker is `workers/memory/TrainerStudio.TrainerWorker.exe`; live commands use `launcher/resources/host/TrainerStudio.LauncherHost.exe`. Keep these inside the same complete package. The latest local package is `artifacts/current`; start its `Trainer Maker.exe` for the graphical editor, or `TrainerStudio.exe` for Classic Maker.

For the historical BTD6 read-only inspector, first run `trainers/BloonsTD6/New-InspectionSpecification.ps1` with your absolute local game directory and a new absolute output filename. It verifies the three known game-file hashes and preserves `InspectOnly=true`, while replacing the old machine-specific executable path. Follow the [bundled inspector instructions](../README.md#build-the-read-only-inspector). Generate immediately before building, and regenerate if the game files change. The saved recipe is evidence from one prior match, not a newly verified pointer map for other game builds or sessions.

The supplied JSON must contain `ExecutablePath`, `Name`, and either a `Fields` array of verified `TrainerHelperField` objects or an `Adapter` object using the Core `AdapterDefinition` schema. They cannot be mixed. Set `InspectOnly` to `true` to generate only inspection, including when fields are named `Cash` or `Lives` or the adapter declares mutating commands. Each raw field must use a persistent recipe with a module basename. Session-only addresses, managed-field recipes, duplicate fields, and missing module files are rejected. A successful build proves generation, compilation, and package integrity; it does not prove that a supplied address or adapter command has the correct game meaning.

Unless `InspectOnly` is true, fields named `Cash` and `Lives` produce typed **Add match cash**, **Set match lives**, and **Add cash if below limit** actions. All supplied fields appear in **Inspect current values (read-only)**. Each control retains its visual definition and generated C# snapshot. Input types follow the exact field type, and configured bounds are enforced before writes. Conditional addition checks the current value; it does not cap the resulting amount to the threshold.

An adapter specification must supply an already built adapter with its sources, commands, asset hashes, absolute `AssetRoot`, entry point, build-source hash, accepted target fingerprint, and any required game-module hashes. The builder verifies those assets and target modules before compilation and again before installation. It copies assets into the evidence directory and installed data root; package import and publication each receive their own copies. It never builds an unverified native game adapter, loads a DLL into the game, or invokes commands during `build`.

The game adapter contract is:

| Command | Mutation | Argument | Returned values |
| --- | --- | --- | --- |
| `inspect` | false | none | `cash`, `lives`, `shield` |
| `add-cash` | true | `amount`, bounds 0..100000 | `cash` |
| `set-lives` | true | `lives`, bounds 1..10000 | `lives` |
| `set-cash` (optional) | true | `cash`, bounds 0..1000000 | `cash` |

All listed numeric arguments and results use `Kind: Number` and `NumericType: Float64`; protocol values remain strings. The builder copies argument bounds from the supplied manifest into its typed input definitions. It generates only declared mutation commands. **Inspect match via adapter (separate reads)** calls `inspect` three times to capture one typed result per visual step; its cash, lives, and shield observations are separate reads. Mutating controls call their command exactly once and report its primary returned value. Conditional cash addition performs one cash inspection and at most one addition. Adapter controls require the accepted exact game build and do not receive field-only automatic revalidation. Give this adapter trainer a distinct name if a raw-memory trainer for the same executable is already installed.

Commands (all paths must be absolute):

```text
BloonsTD6.Builder.exe build --spec <verified.json> --worker <TrainerStudio.TrainerWorker.exe> --output <new-evidence-folder> [--data-root <Maker-data-folder>] [--publish]
BloonsTD6.Builder.exe verify --data-root <Maker-data-folder> --host <TrainerStudio.LauncherHost.exe> --profile-id <guid> --pid <id> --start-time <exact-UTC-ticks> --output <new-evidence-folder>
BloonsTD6.Builder.exe activate --data-root <Maker-data-folder> --host <TrainerStudio.LauncherHost.exe> --profile-id <guid> --control-id <guid> --pid <id> --start-time <exact-UTC-ticks> [--inputs <input-values.json>] --output <new-evidence-folder>
```

`build` compiles every action in an unattached worker, saves a schema 2 staging library, exports a package, imports it into a separate library, and verifies an isolated publication. It records the executable/runtime fingerprint, referenced module hashes, control IDs, source hashes, and diagnostics. It never attaches to a game. Passing `--data-root` also installs the generated draft; `--publish` publishes that installed draft. Existing custom edits are preserved by rejecting replacement. Output folders must be new or empty.

`verify` attaches through the actual LauncherHost and executes only the unchanged generated raw-memory inspection action. It refuses source changes even if the saved source checksum was replaced, and does not whitelist adapter commands based on their `Mutates` metadata. For adapter inspection, use `activate` with its explicit published control ID and omit `--inputs` because inspection has no parameters. Every parameterized activation requires all input values as JSON strings, such as `{"amount":"25"}`. Both commands require the exact process start time, preserve the normal data-root target lease, record the named run and observations, and detach afterwards. Neither command launches or restarts the game. Earlier writes from an explicit activation are not rolled back or automatically retried.

Use the normal Maker data root for live commands. Separate roots have separate target-lease files. The CLI does not load a mod, bypass an encoded field representation, or make unverified pointer paths safe. Bloons values must be verified semantically before supplying a specification; an encoded-value buffer is not a valid writable cash recipe.

The source-repository self-test accepts an absolute TrainerWorker executable path. It executes generated raw and adapter actions against explicitly synthetic in-memory APIs and compiles them in an unattached real worker. The adapter package test compiles an inert fixture assembly from source and never executes it. Tests cover exact mutation counts, typed results, malformed or failed inspection, input bounds, raw-only verifier isolation, asset copying, package import, and publication. Temporary libraries and publication are isolated and removed afterwards. It never attaches to Bloons or invokes a real adapter. The portable package includes the built CLI; running the source self-test requires the repository and .NET SDK.

```text
dotnet run --project SelfTest/BloonsTD6.Builder.SelfTest.csproj -- <absolute-TrainerWorker.exe>
```
