use crate::{
    adapters, authoring,
    build_tools::{self, Operation, OwnedDirectory},
    compiler,
    util::*,
};
use base64::Engine;
use serde_json::{Value, json};
use std::{
    collections::HashSet,
    fs,
    path::{Path, PathBuf},
    sync::{Mutex, OnceLock},
};
const SDK: &str = include_str!("../../../../adapters/sdk/managed/AdapterSdk.cs");
const CONTRACTS: &str = include_str!("../../../../src/TrainerStudio.Core/AdapterContracts.cs");
const MANAGED: &str = include_str!("../../../../adapters/examples/managed/GameAdapter.cs");
const NATIVE: &str = include_str!("../../../../adapters/sdk/native/adapter.cpp");
const HEADER: &str = include_str!("../../../../adapters/sdk/native/trainer_adapter.hpp");
const CLIENT: &str = include_str!("../../../../adapters/sdk/native/trainer_adapter.cpp");
const CMAKE: &str = include_str!("../../../../adapters/sdk/native/CMakeLists.txt");
const UNITY: &str =
    include_str!("../../../../adapters/examples/unity/Assets/TrainerAdapterExample.cs");
const UNITY_BUILD: &str =
    include_str!("../../../../adapters/examples/unity/Assets/Editor/TrainerAdapterBuild.cs");
const STARTUP: &str = r#"public static class StartupHook {
 public static void Initialize() {
  if (!System.Environment.Is64BitProcess) return;
  _ = System.Threading.Tasks.Task.Run(async () => { try {
   var folder = System.IO.Path.GetDirectoryName(typeof(StartupHook).Assembly.Location)!;
   var definition = System.Text.Json.JsonSerializer.Deserialize<TrainerStudio.Core.AdapterDefinition>(System.IO.File.ReadAllText(System.IO.Path.Combine(folder,"adapter.json")),TrainerStudio.Core.JsonDefaults.Options)!;
   if(System.Environment.GetEnvironmentVariable("TRAINERSTUDIO_ADAPTER_ID") != definition.Id.ToString("D")) return;
   await GameAdapter.Connect(definition);
  } catch(System.Exception error) { System.Diagnostics.Trace.WriteLine("Trainer adapter: " + error); } });
 }
}"#;
const GLOBALS: &str = "global using System; global using System.IO; global using System.Collections.Generic; global using System.Linq; global using System.Threading; global using System.Threading.Tasks;";
fn argument(
    key: &str,
    label: &str,
    kind: &str,
    value: &str,
    min: &str,
    max: &str,
    numeric: Option<&str>,
) -> Value {
    json!({"key":key,"label":label,"kind":kind,"numericType":numeric,"defaultValue":value,"minimum":min,"maximum":max,"choices":[]})
}
pub fn starter(runtime: &str) -> Result<Value> {
    if !matches!(runtime, "CoreClr" | "Native" | "UnityIl2Cpp") {
        return Err("Choose a supported adapter runtime".into());
    }
    let results = vec![
        argument("money", "Money", "Integer", "", "", "", Some("Int32")),
        argument(
            "entityCount",
            "Entity count",
            "Integer",
            "",
            "1",
            "",
            Some("Int32"),
        ),
        argument("x", "Player X", "Number", "", "", "", Some("Float64")),
        argument("y", "Player Y", "Number", "", "", "", Some("Float64")),
        argument("z", "Player Z", "Number", "", "", "", Some("Float64")),
    ];
    let command = |id: &str, name: &str, mutates: bool, args: Vec<Value>| json!({"id":id,"name":name,"description":"","mutates":mutates,"arguments":args,"results":results});
    let mut sources = vec![
        json!({"name":if runtime=="CoreClr"{"GameAdapter.cs"}else{"adapter.cpp"},"content":if runtime=="CoreClr"{MANAGED}else{NATIVE}}),
    ];
    if runtime == "UnityIl2Cpp" {
        sources.extend([
            json!({"name":"Assets/TrainerAdapterExample.cs","content":UNITY}),
            json!({"name":"Assets/Editor/TrainerAdapterBuild.cs","content":UNITY_BUILD}),
        ]);
    }
    let adapter = json!({"id":uuid::Uuid::new_v4().to_string(),"name":format!("{runtime} example adapter"),"runtime":runtime,"sources":sources,"commands":[command("inspect","Inspect example game",false,vec![]),command("addMoney","Add money",true,vec![argument("amount","Amount","Integer","10","-100000","100000",None)]),command("spawn","Spawn example entities",true,vec![argument("count","Count","Integer","1","1","20",None)]),command("teleport","Move example entity",true,vec![argument("entity","Entity ID","Text","player","","",None),argument("x","X","Number","0","-10000","10000",None),argument("y","Y","Number","0","-10000","10000",None),argument("z","Z","Number","0","-10000","10000",None)])],"assets":[],"requiredModules":[],"assetRoot":"","entryPoint":"","builtSourceSha256":"","expectedTargetSha256":"","launchEnabled":false});
    adapters::validate(&adapter)?;
    Ok(adapter)
}
pub fn source_hash(adapter: &Value) -> String {
    authoring::hash(&dotnet_json(
        &json!({"id":adapter["id"],"runtime":adapter["runtime"],"sources":adapter["sources"],"commands":adapter["commands"],"requiredModules":adapter["requiredModules"]}),
    ))
}
pub fn verify(adapter: &Value) -> Result<()> {
    adapters::validate(adapter)?;
    if s(adapter, "entryPoint").is_empty()
        || !source_hash(adapter).eq_ignore_ascii_case(s(adapter, "builtSourceSha256"))
    {
        return Err(
            "Build the adapter after changing its source, commands or required modules".into(),
        );
    }
    let root = Path::new(s(adapter, "assetRoot"));
    if !root.is_dir() {
        return Err("Built adapter assets are missing".into());
    }
    for asset in a(adapter, "assets") {
        let path = build_tools::owned_path(root, s(asset, "relativePath"))?;
        if fs::metadata(&path).map_err(|e| e.to_string())?.len() > 128 * 1024 * 1024
            || !build_tools::hash_file(&path)?.eq_ignore_ascii_case(s(asset, "sha256"))
        {
            return Err(format!(
                "Adapter asset '{}' changed",
                s(asset, "relativePath")
            ));
        }
    }
    Ok(())
}
fn references(runtime: &Path) -> Result<Vec<Value>> {
    let mut directories = vec![
        runtime.join("adapter-resources/references/net8.0"),
        runtime.join("launcher/resources/host/adapter-resources/references/net8.0"),
        runtime.join("launcher/resources/adapter-resources/references/net8.0"),
        runtime.join("maker/resources/adapter-resources/references/net8.0"),
    ];
    let packs = PathBuf::from(
        std::env::var_os("ProgramFiles").unwrap_or_else(|| "C:/Program Files".into()),
    )
    .join("dotnet/packs/Microsoft.NETCore.App.Ref");
    if let Ok(entries) = fs::read_dir(packs) {
        let mut versions = entries
            .filter_map(|e| e.ok())
            .filter(|e| e.file_name().to_string_lossy().starts_with("8."))
            .map(|e| e.path().join("ref/net8.0"))
            .collect::<Vec<_>>();
        versions.sort();
        versions.reverse();
        directories.extend(versions);
    }
    let folder=directories.into_iter().find(|p|p.join("System.Runtime.dll").is_file()).ok_or("The .NET 8 reference pack is missing; use the complete package or install the .NET 8 SDK")?;
    let mut result = fs::read_dir(folder)
        .map_err(|e| e.to_string())?
        .filter_map(|e| e.ok())
        .filter(|e| e.path().extension().is_some_and(|e| e == "dll"))
        .map(|e| json!(e.path().to_string_lossy()))
        .collect::<Vec<_>>();
    result.sort_by_key(|v| string(v).to_owned());
    Ok(result)
}
fn native_project(adapter: &Value) -> String {
    let sources = a(adapter, "sources")
        .iter()
        .filter(|f| {
            matches!(
                Path::new(s(f, "name")).extension().and_then(|e| e.to_str()),
                Some("c" | "cc" | "cpp" | "cxx")
            )
        })
        .map(|f| {
            let name = s(f, "name");
            let mut equals = String::new();
            while name.contains(&format!("]{equals}]")) {
                equals.push('=');
            }
            format!("[{equals}[{name}]{equals}]")
        })
        .collect::<Vec<_>>()
        .join(" ");
    CMAKE.replace("LANGUAGES CXX", "LANGUAGES CXX C").replace(
        "trainer_adapter.cpp adapter.cpp",
        &format!("trainer_adapter.cpp {sources}"),
    )
}
fn manifest(adapter: &Value) -> Value {
    let mut manifest = adapter.clone();
    for key in ["sources", "assets"] {
        manifest[key] = json!([]);
    }
    for key in ["assetRoot", "entryPoint", "builtSourceSha256"] {
        manifest[key] = json!("");
    }
    manifest["launchEnabled"] = json!(false);
    manifest
}
fn write_sources(adapter: &Value, root: &Path) -> Result<()> {
    for file in a(adapter, "sources") {
        build_tools::new_file(
            &build_tools::owned_path(root, s(file, "name"))?,
            s(file, "content").as_bytes(),
        )?;
    }
    Ok(())
}
pub fn build(
    adapter: &Value,
    target: &Path,
    destination: &Path,
    runtime: &Path,
    operation: &Operation,
) -> Result<Value> {
    adapters::validate(adapter)?;
    operation.check()?;
    if !target.is_file() {
        return Err("Choose the target executable before binding this adapter".into());
    }
    let mut adapter = adapter.clone();
    let target = target.canonicalize().map_err(|e| e.to_string())?;
    let expected = build_tools::fingerprint(&target)?;
    adapter["expectedTargetSha256"] = json!(expected);
    let game = target.parent().unwrap();
    let mut modules = a(&adapter, "requiredModules")
        .iter()
        .map(|m| s(m, "relativePath").to_owned())
        .collect::<Vec<_>>();
    modules.extend([
        target.file_name().unwrap().to_string_lossy().into_owned(),
        target
            .with_extension("dll")
            .file_name()
            .unwrap()
            .to_string_lossy()
            .into_owned(),
        "GameAssembly.dll".into(),
        "UnityPlayer.dll".into(),
    ]);
    let mut names = HashSet::new();
    let mut required = vec![];
    for name in modules {
        if !names.insert(name.to_lowercase()) {
            continue;
        }
        let path = build_tools::owned_path(game, &name)?;
        if path.is_file() {
            required.push(json!({"relativePath":name,"sha256":build_tools::hash_file(&path)?}));
        }
    }
    adapter["requiredModules"] = json!(required);
    let directory = destination
        .join(s(&adapter, "id").replace('-', ""))
        .join(uuid::Uuid::new_v4().simple().to_string());
    fs::create_dir_all(&directory).map_err(|e| e.to_string())?;
    let guard = OwnedDirectory(directory.clone());
    let project = directory.join("source");
    let output = directory.join("assets");
    fs::create_dir(&project).map_err(|e| e.to_string())?;
    fs::create_dir(&output).map_err(|e| e.to_string())?;
    write_sources(&adapter, &project)?;
    let mut diagnostics = json!([]);
    if s(&adapter, "runtime") == "CoreClr" {
        let mut sources = a(&adapter, "sources")
            .iter()
            .filter(|s| {
                crate::util::s(s, "name")
                    .to_ascii_lowercase()
                    .ends_with(".cs")
            })
            .cloned()
            .collect::<Vec<_>>();
        sources.extend([
            json!({"name":"AdapterSdk.cs","content":SDK}),
            json!({"name":"AdapterContracts.cs","content":CONTRACTS}),
            json!({"name":"StartupHook.cs","content":STARTUP}),
            json!({"name":"GlobalUsings.cs","content":GLOBALS}),
        ]);
        let result = compiler::invoke_cancellable(
            "emitLibrary",
            &json!({"assemblyName":format!("TrainerStudio.Adapter.{}",s(&adapter,"id").replace('-',"")),"sources":sources,"references":references(runtime)?}),
            &|| operation.check(),
        )?;
        operation.check()?;
        diagnostics = result["diagnostics"].clone();
        if !b(&result, "success") {
            return Err(format!(
                "Adapter compilation failed: {}",
                a(&result, "diagnostics")
                    .iter()
                    .map(|d| s(d, "message"))
                    .collect::<Vec<_>>()
                    .join("\n")
            ));
        }
        for (key, name) in [
            ("image", "TrainerStudioAdapter.dll"),
            ("symbols", "TrainerStudioAdapter.pdb"),
        ] {
            let bytes = base64::engine::general_purpose::STANDARD
                .decode(s(&result, key))
                .map_err(|e| e.to_string())?;
            build_tools::new_file(&output.join(name), &bytes)?;
        }
    } else {
        build_tools::new_file(&project.join("trainer_adapter.hpp"), HEADER.as_bytes())?;
        build_tools::new_file(&project.join("trainer_adapter.cpp"), CLIENT.as_bytes())?;
        build_tools::new_file(
            &project.join("CMakeLists.txt"),
            native_project(&adapter).as_bytes(),
        )?;
        let build = std::env::temp_dir().join(format!(
            "ts-adapter-{}",
            &uuid::Uuid::new_v4().simple().to_string()[..8]
        ));
        fs::create_dir(&build).map_err(|e| e.to_string())?;
        let _build_guard = OwnedDirectory(build.clone());
        build_tools::run(
            "cmake",
            &[
                "-S".into(),
                project.to_string_lossy().into_owned(),
                "-B".into(),
                build.to_string_lossy().into_owned(),
                "-G".into(),
                "Visual Studio 17 2022".into(),
                "-A".into(),
                "x64".into(),
            ],
            &directory,
            operation,
        )?;
        build_tools::run(
            "cmake",
            &[
                "--build".into(),
                build.to_string_lossy().into_owned(),
                "--config".into(),
                "Release".into(),
            ],
            &directory,
            operation,
        )?;
        build_tools::new_file(
            &output.join("TrainerStudioAdapter.dll"),
            &fs::read(build.join("Release/TrainerStudioAdapter.dll")).map_err(|e| e.to_string())?,
        )?;
    }
    operation.check()?;
    if build_tools::fingerprint(&target)? != expected {
        return Err("The target changed during adapter compilation; review and build again".into());
    }
    for module in a(&adapter, "requiredModules") {
        if !build_tools::hash_file(&build_tools::owned_path(game, s(module, "relativePath"))?)?
            .eq_ignore_ascii_case(s(module, "sha256"))
        {
            return Err("A required game module changed during adapter compilation".into());
        }
    }
    build_tools::new_file(
        &output.join("adapter.json"),
        &serde_json::to_vec(&manifest(&adapter)).map_err(|e| e.to_string())?,
    )?;
    adapter["assetRoot"] = json!(output.to_string_lossy());
    adapter["entryPoint"] = json!("TrainerStudioAdapter.dll");
    adapter["builtSourceSha256"] = json!(source_hash(&adapter));
    let mut assets = vec![];
    for entry in fs::read_dir(&output).map_err(|e| e.to_string())? {
        let entry = entry.map_err(|e| e.to_string())?;
        assets.push(json!({"relativePath":entry.file_name().to_string_lossy(),"sha256":build_tools::hash_file(&entry.path())?}));
    }
    adapter["assets"] = json!(assets);
    verify(&adapter)?;
    std::mem::forget(guard);
    Ok(json!({"adapter":adapter,"diagnostics":diagnostics}))
}
pub fn export(adapter: &Value, directory: &Path, operation: &Operation) -> Result<()> {
    adapters::validate(adapter)?;
    operation.check()?;
    write_sources(adapter, directory)?;
    let files = if s(adapter, "runtime") == "CoreClr" {
        vec![
            ("AdapterSdk.cs", SDK),
            ("AdapterContracts.cs", CONTRACTS),
            ("StartupHook.cs", STARTUP),
            (
                "Adapter.csproj",
                r#"<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0-windows</TargetFramework><PlatformTarget>x64</PlatformTarget><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><LangVersion>12</LangVersion><AssemblyName>TrainerStudioAdapter</AssemblyName></PropertyGroup><ItemGroup><None Update="adapter.json" CopyToOutputDirectory="PreserveNewest" /></ItemGroup></Project>"#,
            ),
        ]
    } else {
        vec![
            ("trainer_adapter.hpp", HEADER),
            ("trainer_adapter.cpp", CLIENT),
        ]
    };
    for (name, content) in files {
        let path = directory.join(name);
        if !path.exists() {
            build_tools::new_file(&path, content.as_bytes())?;
        }
    }
    if s(adapter, "runtime") != "CoreClr" {
        build_tools::new_file(
            &directory.join("CMakeLists.txt"),
            native_project(adapter).as_bytes(),
        )?;
    }
    build_tools::new_file(
        &directory.join("adapter.json"),
        &serde_json::to_vec(&manifest(adapter)).map_err(|e| e.to_string())?,
    )?;
    build_tools::new_file(
        &directory.join("adapter.definition.json"),
        &serde_json::to_vec_pretty(adapter).map_err(|e| e.to_string())?,
    )?;
    build_tools::new_file(&directory.join("README.txt"),b"Trainer Studio adapter SDK project\nManaged: dotnet build Adapter.csproj -c Release. Native: cmake -S . -B build -G \"Visual Studio 17 2022\" -A x64, then cmake --build build --config Release. Keep adapter.json beside the DLL.\nThe example dispatcher supports the cooperative sample game. Integrate it with your game's update thread before use elsewhere. Native/IL2CPP supports x64. Unity requires a licensed Editor with Windows IL2CPP Build Support. Building does not launch games or execute actions. Mutations are never retried automatically; prior changes are not rolled back.\n")?;
    operation.check()
}
fn new_destination(parent: &Path, prefix: &str) -> Result<PathBuf> {
    if !parent.is_dir() {
        return Err("Choose an existing output directory".into());
    }
    let destination = parent.join(format!("{prefix}-{}", uuid::Uuid::new_v4().simple()));
    fs::create_dir(&destination).map_err(|e| e.to_string())?;
    Ok(destination)
}
#[derive(Clone)]
pub struct SampleBuild {
    pub executable: PathBuf,
    pub directory: PathBuf,
    pub runtime: String,
    pub adapter_id: String,
}
fn samples() -> &'static Mutex<std::collections::HashMap<String, SampleBuild>> {
    static BUILDS: OnceLock<Mutex<std::collections::HashMap<String, SampleBuild>>> =
        OnceLock::new();
    BUILDS.get_or_init(|| Mutex::new(std::collections::HashMap::new()))
}
pub fn sample(project: &str, adapter: &Value) -> Result<SampleBuild> {
    samples()
        .lock()
        .map_err(|e| e.to_string())?
        .get(project)
        .filter(|b| b.adapter_id == s(adapter, "id") && b.runtime == s(adapter, "runtime"))
        .cloned()
        .ok_or("Build an owned example for this adapter first".into())
}
fn build_sample(
    adapter: &Value,
    directory: &Path,
    editor: &str,
    operation: &Operation,
) -> Result<PathBuf> {
    let runtime = s(adapter, "runtime");
    if runtime == "CoreClr" {
        build_tools::new_file(
            &directory.join("Program.cs"),
            include_bytes!("../../../../adapters/examples/managed/Fixture/Program.cs"),
        )?;
        build_tools::new_file(
            &directory.join("AdapterFixture.csproj"),
            include_bytes!("../../../../adapters/examples/managed/Fixture/AdapterFixture.csproj"),
        )?;
        build_tools::new_file(&directory.join("Directory.Build.props"),b"<Project><PropertyGroup><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><LangVersion>latest</LangVersion></PropertyGroup></Project>")?;
        build_tools::run(
            "dotnet",
            &[
                "build".into(),
                directory
                    .join("AdapterFixture.csproj")
                    .to_string_lossy()
                    .into_owned(),
                "-c".into(),
                "Release".into(),
                "-o".into(),
                directory.join("player").to_string_lossy().into_owned(),
            ],
            directory,
            operation,
        )?;
        return Ok(directory.join("player/AdapterFixture.exe"));
    }
    if runtime == "Native" {
        for (name, content) in [
            ("sdk/native/trainer_adapter.hpp", HEADER),
            ("sdk/native/trainer_adapter.cpp", CLIENT),
            ("sdk/native/adapter.cpp", NATIVE),
            ("sdk/native/CMakeLists.txt", CMAKE),
            (
                "examples/native/fixture.cpp",
                include_str!("../../../../adapters/examples/native/fixture.cpp"),
            ),
            (
                "examples/native/CMakeLists.txt",
                include_str!("../../../../adapters/examples/native/CMakeLists.txt"),
            ),
        ] {
            build_tools::new_file(&directory.join(name), content.as_bytes())?;
        }
        let build = std::env::temp_dir().join(format!(
            "ts-sample-{}",
            &uuid::Uuid::new_v4().simple().to_string()[..8]
        ));
        fs::create_dir(&build).map_err(|e| e.to_string())?;
        let _guard = OwnedDirectory(build.clone());
        build_tools::run(
            "cmake",
            &[
                "-S".into(),
                directory
                    .join("examples/native")
                    .to_string_lossy()
                    .into_owned(),
                "-B".into(),
                build.to_string_lossy().into_owned(),
                "-G".into(),
                "Visual Studio 17 2022".into(),
                "-A".into(),
                "x64".into(),
            ],
            directory,
            operation,
        )?;
        build_tools::run(
            "cmake",
            &[
                "--build".into(),
                build.to_string_lossy().into_owned(),
                "--config".into(),
                "Release".into(),
            ],
            directory,
            operation,
        )?;
        let player = directory.join("player/AdapterNativeFixture.exe");
        build_tools::new_file(
            &player,
            &fs::read(build.join("Release/AdapterNativeFixture.exe")).map_err(|e| e.to_string())?,
        )?;
        return Ok(player);
    }
    if !Path::new(editor).is_file() {
        return Err("A licensed Unity Editor with Windows IL2CPP Build Support is required".into());
    }
    let project = directory.join("UnityProject");
    fs::create_dir_all(project.join("ProjectSettings")).map_err(|e| e.to_string())?;
    for file in a(adapter, "sources")
        .iter()
        .filter(|f| s(f, "name").starts_with("Assets/"))
    {
        build_tools::new_file(
            &build_tools::owned_path(&project, s(file, "name"))?,
            s(file, "content").as_bytes(),
        )?;
    }
    let output = directory.join("player/AdapterUnityExample.exe");
    build_tools::run(
        editor,
        &[
            "-batchmode".into(),
            "-quit".into(),
            "-projectPath".into(),
            project.to_string_lossy().into_owned(),
            "-buildTarget".into(),
            "Win64".into(),
            "-executeMethod".into(),
            "TrainerAdapterBuild.Build".into(),
            "-trainerOutput".into(),
            output.to_string_lossy().into_owned(),
            "-logFile".into(),
            "-".into(),
        ],
        directory,
        operation,
    )?;
    if !output.is_file() || !output.parent().unwrap().join("GameAssembly.dll").is_file() {
        return Err("Unity did not produce an IL2CPP player; check licensing and Windows IL2CPP Build Support".into());
    }
    Ok(output)
}
pub fn invoke(method: &str, request: &Value) -> Result<Value> {
    let p = &request["parameters"];
    if method == "maker.adapter.starter" {
        return starter(s(p, "runtime"));
    }
    if method == "maker.adapter.cancel" || method == "maker.authoring.cancel" {
        build_tools::cancel(s(p, "projectId"))?;
        return Ok(
            json!({"success":true,"message":"Cancellation requested; earlier completed actions remain applied"}),
        );
    }
    let adapter = &p["adapter"];
    adapters::validate(adapter)?;
    let operation = Operation::new(s(p, "projectId").into())?;
    if method == "maker.adapter.export" {
        let directory = new_destination(Path::new(s(p, "directory")), "adapter-sdk")?;
        export(adapter, &directory, &operation)?;
        return Ok(
            json!({"success":true,"message":format!("Exported SDK project: {}",directory.display())}),
        );
    }
    if method == "maker.adapter.buildSample" {
        stop_sample(s(p, "projectId"))?;
        samples()
            .lock()
            .map_err(|e| e.to_string())?
            .remove(s(p, "projectId"));
        let directory = new_destination(Path::new(s(p, "directory")), "adapter-example")?;
        let executable = build_sample(adapter, &directory, s(p, "unityEditor"), &operation)?;
        samples().lock().map_err(|e| e.to_string())?.insert(
            s(p, "projectId").into(),
            SampleBuild {
                executable: executable.clone(),
                directory,
                runtime: s(adapter, "runtime").into(),
                adapter_id: s(adapter, "id").into(),
            },
        );
        return Ok(
            json!({"success":true,"message":format!("Example built: {}",executable.display())}),
        );
    }
    if !matches!(method, "maker.adapter.save" | "maker.adapter.build") {
        return Err(format!("Unknown adapter authoring method {method}"));
    }
    let mut profile = request["profile"].clone();
    let built = if method == "maker.adapter.build" {
        if !build_tools::fingerprint(Path::new(s(&profile, "executablePath")))?
            .eq_ignore_ascii_case(s(&profile, "expectedSha256"))
        {
            return Err("Accept the current game build before binding an adapter".into());
        }
        build(
            adapter,
            Path::new(s(&profile, "executablePath")),
            &Path::new(s(request, "root"))
                .join("adapter-builds")
                .join(s(&profile, "id").replace('-', "")),
            Path::new(s(request, "runtime")),
            &operation,
        )?
    } else {
        json!({"adapter":adapter,"diagnostics":[]})
    };
    let adapter = &built["adapter"];
    if b(adapter, "launchEnabled") {
        verify(adapter)?;
        if !s(adapter, "expectedTargetSha256").eq_ignore_ascii_case(s(&profile, "expectedSha256")) {
            return Err("Rebuild this adapter for the project's accepted target before enabling it on launch".into());
        }
    }
    let list = profile["adapters"]
        .as_array_mut()
        .ok_or("Project adapters missing")?;
    if let Some(old) = list.iter_mut().find(|a| a["id"] == adapter["id"]) {
        *old = adapter.clone();
    } else {
        list.push(adapter.clone());
    }
    authoring::validate_profile_authoring(&profile)?;
    Ok(
        json!({"profile":profile,"adapter":adapter,"diagnostics":built["diagnostics"],"_updatedProfile":profile}),
    )
}

#[cfg(windows)]
#[derive(Clone)]
struct OwnedSample {
    session: studio_runtime::Session,
    id: String,
    owned_id: String,
    adapter: Value,
}
#[cfg(windows)]
fn running_samples() -> &'static Mutex<std::collections::HashMap<String, OwnedSample>> {
    static SAMPLES: OnceLock<Mutex<std::collections::HashMap<String, OwnedSample>>> =
        OnceLock::new();
    SAMPLES.get_or_init(|| Mutex::new(std::collections::HashMap::new()))
}
#[cfg(windows)]
fn stop_sample(project: &str) -> Result<()> {
    let previous = running_samples()
        .lock()
        .map_err(|e| e.to_string())?
        .remove(project);
    if let Some(previous) = previous {
        previous
            .session
            .dispatch("adapter.stop", json!({"ownedSessionId":previous.owned_id}))
            .map_err(|e| e.to_string())?;
    }
    Ok(())
}
#[cfg(not(windows))]
fn stop_sample(_: &str) -> Result<()> {
    Ok(())
}
#[cfg(windows)]
pub fn sample_invoke(method: &str, request: &Value) -> Result<Value> {
    let p = &request["parameters"];
    let project = s(p, "projectId");
    if method == "maker.adapter.launchSample" {
        let adapter = &p["adapter"];
        adapters::validate(adapter)?;
        let sample = sample(project, adapter)?;
        let operation = Operation::new(project.into())?;
        stop_sample(project)?;
        let built = build(
            adapter,
            &sample.executable,
            &sample.directory.join("sample-adapters"),
            Path::new(s(request, "runtime")),
            &operation,
        )?;
        let mut adapter = built["adapter"].clone();
        adapter["launchEnabled"] = json!(true);
        let profile = json!({"executablePath":sample.executable,"launchExecutablePath":sample.executable,"launchArguments":"","workingDirectory":"","expectedSha256":adapter["expectedTargetSha256"],"adapters":[adapter]});
        let session = studio_runtime::Session::new(
            Path::new(s(request, "root")).join("adapter-sample-sessions"),
        );
        let identity = session
            .dispatch("adapter.launch", json!({"profile":profile,"owned":true}))
            .map_err(|e| e.to_string())?;
        let owned_id = s(&identity, "ownedSessionId").to_owned();
        if let Err(error) = operation.check() {
            let _ = session.dispatch("adapter.stop", json!({"ownedSessionId":owned_id}));
            return Err(error);
        }
        let id = uuid::Uuid::new_v4().to_string();
        running_samples().lock().map_err(|e| e.to_string())?.insert(
            project.into(),
            OwnedSample {
                session,
                id: id.clone(),
                owned_id,
                adapter: adapter.clone(),
            },
        );
        return Ok(
            json!({"success":true,"message":format!("Owned example ready (PID {}).",n(&identity,"processId")),"sampleSessionId":id,"commands":adapter["commands"]}),
        );
    }
    let sample = running_samples()
        .lock()
        .map_err(|e| e.to_string())?
        .get(project)
        .cloned();
    if method == "maker.adapter.stopSample" && sample.is_none() {
        return Ok(json!({"success":true,"message":"Owned example stopped"}));
    }
    let sample =
        sample.ok_or("Launch this adapter's owned example and use its current command catalog")?;
    if !p["adapterId"].is_null() && p["adapterId"] != sample.adapter["id"]
        || !p["sampleSessionId"].is_null() && p["sampleSessionId"] != sample.id
    {
        return Err(
            "Launch this adapter's owned example and use its current command catalog".into(),
        );
    }
    if method == "maker.adapter.stopSample" {
        stop_sample(project)?;
        return Ok(json!({"success":true,"message":"Owned example stopped"}));
    }
    let operation = Operation::new(project.into())?;
    let call = |command: &str, args: Value| -> Result<Value> {
        operation.check()?;
        let result=sample.session.dispatch("adapter.call",json!({"ownedSessionId":sample.owned_id,"adapter":sample.adapter,"request":{"adapterId":sample.adapter["id"],"commandId":command,"arguments":args}})).map_err(|e|e.to_string())?;
        if !b(&result, "success") {
            return Err(s(&result, "message").into());
        }
        Ok(result)
    };
    if method == "maker.adapter.testSample" {
        call("inspect", json!({}))?;
        call("addMoney", json!({"amount":"5"}))?;
        call("spawn", json!({"count":"1"}))?;
        call(
            "teleport",
            json!({"entity":"player","x":"1","y":"2","z":"3"}),
        )?;
        let mut page = call(
            "$browse",
            json!({"collection":"entities","offset":"0","count":"100"}),
        )?;
        let after = call("inspect", json!({}))?;
        page["values"] = after["values"].clone();
        page["message"] = json!(
            "Inspected, added 5 resources, spawned one entity, moved the player, and read the sample back."
        );
        return Ok(page);
    }
    if method == "maker.adapter.inspect" {
        if !b(p, "sample") {
            return Err("Inspect the attached project through the host's current session".into());
        }
        if !matches!(s(p, "commandId"), "$describe" | "$browse") {
            return Err("The live inspector only accepts catalog and entity reads".into());
        }
    } else if !a(&sample.adapter, "commands")
        .iter()
        .any(|c| c["id"] == p["commandId"])
    {
        return Err("Choose a command declared by the running sample adapter".into());
    }
    call(s(p, "commandId"), p["arguments"].clone())
}
#[cfg(not(windows))]
pub fn sample_invoke(_: &str, _: &Value) -> Result<Value> {
    Err("Owned adapter samples require Windows".into())
}
