use crate::{
    Result,
    native::MAX_FILE,
    pe::{Image, read32},
};
use iced_x86::{
    Decoder, DecoderOptions, FlowControl, InstructionInfoFactory, Mnemonic, OpAccess, OpKind,
    Register,
};
use serde::Deserialize;
use serde_json::{Value, json};
use std::{
    collections::{BTreeMap, BTreeSet, HashMap, HashSet},
    path::Path,
    sync::LazyLock,
};
fn builds() -> Result<Value> {
    serde_json::from_str(include_str!("native_builds.json")).map_err(|e| e.to_string())
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct EnfusionBuild {
    pub module: String,
    pub version: String,
    pub sha256: String,
    pub image_size: u32,
    pub searchable_catalog: bool,
    register_binding: u32,
    construct_type: u32,
    required_bindings: Vec<RequiredBinding>,
    pub anchors: Vec<Value>,
    #[serde(default)]
    specialized_constructors: Vec<NamedConstructor>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct RequiredBinding {
    owner: String,
    name: String,
    wrapper_rva: u32,
    signature: Option<String>,
}
impl RequiredBinding {
    fn matches(&self, binding: &Value) -> bool {
        binding["declaringType"] == self.owner
            && binding["name"] == self.name
            && binding["wrapperRva"] == self.wrapper_rva
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct NamedConstructor {
    owner: String,
    function_rva: u32,
    constructor_rva: u32,
}
impl EnfusionBuild {
    fn constructs_type(&self, caller: u32, target: u32, name: &str) -> bool {
        target == self.construct_type
            || self.specialized_constructors.iter().any(|ctor| {
                ctor.function_rva == caller && ctor.constructor_rva == target && ctor.owner == name
            })
    }
}

static ENFUSION_BUILDS: LazyLock<Result<[EnfusionBuild; 2]>> = LazyLock::new(|| {
    let mut data = builds()?;
    let profile = |value: Value| serde_json::from_value(value).map_err(|e| e.to_string());
    Ok([
        profile(data["enfusion"].take())?,
        profile(data["enfusion19037"].take())?,
    ])
});

pub fn enfusion_build(sha256: &str) -> Result<Option<&'static EnfusionBuild>> {
    Ok(ENFUSION_BUILDS
        .as_ref()
        .map_err(Clone::clone)?
        .iter()
        .find(|b| b.sha256.eq_ignore_ascii_case(sha256)))
}

fn validate_image(image: &Image, size: u64, anchors: &[Value]) -> Result<()> {
    if !image.x64 || image.has_metadata() || u64::from(image.image_size) != size {
        return Err("The provider requires the qualified native x64 image layout.".into());
    }
    for anchor in anchors {
        let rva = anchor["rva"].as_u64().ok_or("Invalid anchor RVA")? as u32;
        let hex = anchor["bytesHex"].as_str().ok_or("Invalid anchor bytes")?;
        let expected: Vec<u8> = hex
            .as_bytes()
            .chunks_exact(2)
            .map(|b| {
                u8::from_str_radix(std::str::from_utf8(b).unwrap_or_default(), 16)
                    .map_err(|e| e.to_string())
            })
            .collect::<Result<_>>()?;
        let p = image.map(rva, expected.len() as u32)?;
        if !image
            .section(rva, expected.len() as u32)
            .is_some_and(|s| s.executable())
            || image.bytes[p..p + expected.len()] != expected
        {
            return Err(format!(
                "Native instruction evidence differs: {}",
                anchor["evidence"].as_str().unwrap_or_default()
            ));
        }
    }
    Ok(())
}
pub fn apex(path: &Path) -> Result<Value> {
    let data = builds()?;
    let build = &data["apex"];
    if !path
        .file_name()
        .unwrap_or_default()
        .to_string_lossy()
        .eq_ignore_ascii_case(build["module"].as_str().unwrap_or_default())
    {
        return Err("Select theHunterCotW_F.exe to create its qualified native helper.".into());
    }
    let image = Image::read(path, MAX_FILE)?;
    if image.hash() != build["sha256"].as_str().unwrap_or_default() {
        return Err("This executable build has not been qualified for automatic native fields. A new executable must be qualified before using this runtime; regenerating a helper cannot accept unknown native layouts; accepting an update cannot reuse old offsets.".into());
    }
    validate_image(
        &image,
        build["imageSize"]
            .as_u64()
            .ok_or("Missing Apex image size")?,
        build["anchors"]
            .as_array()
            .ok_or("Missing native qualification anchors")?,
    )?;
    let regex=regex::bytes::Regex::new(r"const class CRttiTypeId &__cdecl Rtti_GetTypeId<class ([A-Za-z_][A-Za-z0-9_:]{0,200})>\(const char \*\)").map_err(|e|e.to_string())?;
    let mut names = BTreeMap::new();
    let mut total = 0;
    for section in image
        .sections
        .iter()
        .filter(|s| s.readable() && !s.executable() && s.raw_size > 0)
    {
        let bytes = &image.bytes
            [section.raw_offset as usize..(section.raw_offset + section.raw_size) as usize];
        for captures in regex.captures_iter(bytes) {
            total += 1;
            if total > 4096 {
                return Err("The native type-name catalog exceeds its qualification limit.".into());
            }
            let name = String::from_utf8_lossy(&captures[1]).into_owned();
            let rva =
                section.rva + captures.get(0).ok_or("Missing diagnostic match")?.start() as u32;
            names
                .entry(name.clone())
                .or_insert_with(|| json!({"name":name,"diagnosticStringRva":rva}));
        }
    }
    Ok(
        json!({"executablePath":image.path,"module":image.path.file_name().unwrap_or_default().to_string_lossy(),"sha256":image.hash(),"imageSize":image.image_size,"typeNames":names.into_values().collect::<Vec<_>>(),"notes":["Nine read-only local-player values are mapped from this executable's resolver, HUD, getters and vtables.","Native mappings are qualified by static instruction evidence and owned-memory tests; this installed game's live acceptance remains pending.","Custom RTTI diagnostic names are included as evidence only. They do not expose arbitrary game methods or establish additional field layouts.","Player values are read through the memory broker with no injected runtime. Enter a reserve before reading; scene transitions can make the player unavailable.","Position values are the character location used by the HUD's positional wind query; coordinate units and origin have not been qualified.","HealTo and RestoreHealth use Trainer Studio's owned native runtime and the qualified CCharacter setter during the local character's update. Only healing a living player within current engine bounds is supported; damage, revival, maximum-health changes, position writes, money and progression are excluded.","Healing changes one qualified shared vtable slot for the process lifetime, preserves the original update, and needs enabled writes. No external SDK, mod loader or game-file changes are needed."]}),
    )
}
pub fn enfusion(path: &Path) -> Result<Value> {
    if !path
        .file_name()
        .unwrap_or_default()
        .to_string_lossy()
        .eq_ignore_ascii_case("ArmaReforgerSteam.exe")
    {
        return Err("Select ArmaReforgerSteam.exe to generate the Enfusion helper.".into());
    }
    let image = Image::read(path, MAX_FILE)?;
    let hash = image.hash();
    let build = enfusion_build(&hash)?.ok_or_else(|| format!("ArmaReforgerSteam.exe SHA-256 {hash} has no qualified registration layout. Regenerate after this build has been reviewed."))?;
    validate_image(&image, u64::from(build.image_size), &build.anchors)?;
    for marker in [
        "EnfusionBasedGame",
        "Enfusion.timestamps.v1",
        ".?AVEnforceScriptContext@enf@@",
    ] {
        let needle = format!("{marker}\0");
        if !image
            .sections
            .iter()
            .filter(|s| s.readable() && !s.executable())
            .any(|s| {
                image.bytes[s.raw_offset as usize..(s.raw_offset + s.raw_size) as usize]
                    .windows(needle.len())
                    .any(|b| b == needle.as_bytes())
            })
        {
            return Err("The executable lacks the qualified Enfusion data markers.".into());
        }
    }
    let metadata = registration(&image, build)?;
    let bindings = metadata["bindings"]
        .as_array()
        .ok_or("Missing Enfusion bindings")?;
    for expected in &build.required_bindings {
        if !bindings.iter().any(|binding| expected.matches(binding)) {
            return Err(format!(
                "Missing required Enfusion registration {}.{} in {}.",
                expected.owner, expected.name, build.version
            ));
        }
    }
    let notes = [
        "PlayerId, Name and Origin use this build's controlled-player resolver and engine getter. Live-game acceptance is pending.".into(),
        format!("Recovered {} native registration calls across {} named types; {} bindings retain an unresolved declaring type.", bindings.len(), metadata["types"].as_array().map_or(0,Vec::len), metadata["unresolvedOwnerCount"]),
        "Script-only classes loaded from game packages are outside this executable's registration catalog.".into(),
    ];
    Ok(
        json!({"executablePath":image.path,"module":image.path.file_name().unwrap_or_default().to_string_lossy(),"sha256":hash,"imageSize":image.image_size,"types":metadata["types"],"bindings":bindings,"notes":notes}),
    )
}
pub fn inspect(path: &Path) -> Result<Value> {
    let image = Image::read(path, MAX_FILE)?;
    // The standalone inspector also accepts synthetic fixtures using the original registration ABI.
    let build = enfusion_build(&image.hash())?
        .unwrap_or(&ENFUSION_BUILDS.as_ref().map_err(Clone::clone)?[0]);
    registration(&image, build)
}
fn registration(image: &Image, build: &EnfusionBuild) -> Result<Value> {
    if !image.x64 || image.has_metadata() {
        return Err("Native Enfusion registration inspection requires an x64 PE image.".into());
    }
    let (rva, size) = image.directory(3);
    if size == 0 || size % 12 != 0 || size / 12 > 100000 {
        return Err("The PE lacks a bounded native function table.".into());
    }
    let p = image.map(rva, size)?;
    let mut functions = BTreeMap::new();
    for i in 0..size / 12 {
        let begin = read32(&image.bytes, p + (i * 12) as usize)?;
        let end = read32(&image.bytes, p + (i * 12 + 4) as usize)?;
        if end <= begin
            || !image
                .section(begin, end - begin)
                .is_some_and(|s| s.executable())
            || image.map(begin, end - begin).is_err()
        {
            return Err("A PE function table entry exceeds executable bounds.".into());
        }
        functions.entry(begin).or_insert(end);
    }
    let containing = |rva: u32| {
        functions
            .range(..=rva)
            .next_back()
            .and_then(|(begin, end)| if rva < *end { Some(*begin) } else { None })
    };
    let mut branches = Vec::new();
    let mut candidates = HashSet::new();
    for section in image.sections.iter().filter(|s| s.executable()) {
        let bytes = &image.bytes
            [section.raw_offset as usize..(section.raw_offset + section.raw_size) as usize];
        for i in 0..bytes.len().saturating_sub(4) {
            if bytes[i] != 0xe8 && bytes[i] != 0xe9 {
                continue;
            }
            let site = section.rva + i as u32;
            let target = i64::from(site) + 5 + i64::from(read32(bytes, i + 1)? as i32);
            if target < 0 || target >= i64::from(image.image_size) {
                continue;
            }
            if branches.len() >= 2000000 {
                return Err(
                    "The PE exceeds the bounded registration branch-candidate capacity.".into(),
                );
            }
            branches.push((site, target as u32));
            if target == i64::from(build.register_binding)
                && let Some(f) = containing(site)
            {
                candidates.insert(f);
            }
        }
    }
    let mut to_decode = candidates.clone();
    for (site, target) in branches {
        if candidates.contains(&target)
            && let Some(caller) = containing(site)
        {
            to_decode.insert(caller);
        }
    }
    let mut decoded = Vec::new();
    let mut decoded_bytes = 0usize;
    for (begin, end) in &functions {
        if !to_decode.contains(begin) {
            continue;
        }
        let length = (end - begin) as usize;
        decoded_bytes += length;
        if length > 65536 || decoded_bytes > 32 * 1024 * 1024 {
            return Err("Native registration decoding exceeded its bounded budget.".into());
        }
        decoded.push(decode(image, *begin, *end, &candidates, build)?);
    }
    let mut owners: HashMap<u32, BTreeSet<String>> = HashMap::new();
    for f in &decoded {
        let names: BTreeSet<_> = f.types.iter().filter_map(|t| t["name"].as_str()).collect();
        if names.len() == 1 {
            owners
                .entry(f.begin)
                .or_default()
                .insert(names.first().copied().unwrap_or_default().to_string());
        }
        for (target, name) in &f.edges {
            if names.contains(name.as_str()) {
                owners.entry(*target).or_default().insert(name.clone());
            }
        }
    }
    let mut types = Vec::new();
    let mut seen = HashSet::new();
    let mut bindings = Vec::new();
    for f in decoded {
        for t in f.types {
            let key = (
                t["name"].as_str().unwrap_or_default().to_string(),
                t["registrationFunctionRva"].as_u64().unwrap_or_default(),
            );
            if seen.insert(key) {
                types.push(t);
            }
        }
        let owner = owners
            .get(&f.begin)
            .filter(|n| n.len() == 1)
            .and_then(|n| n.first());
        for mut binding in f.bindings {
            binding["declaringType"] = json!(owner);
            binding["scriptSignature"] = json!(
                build
                    .required_bindings
                    .iter()
                    .find(|expected| expected.matches(&binding))
                    .and_then(|expected| expected.signature.as_deref())
            );
            bindings.push(binding);
            if bindings.len() > 20000 {
                return Err("The native binding catalog exceeds its bounded capacity.".into());
            }
        }
    }
    types.sort_by_key(|t| t["name"].as_str().unwrap_or_default().to_string());
    bindings.sort_by_key(|b| {
        (
            b["declaringType"].as_str().map(str::to_string),
            b["name"].as_str().unwrap_or_default().to_string(),
            b["registrationRva"].as_u64().unwrap_or_default(),
        )
    });
    let unresolved = bindings
        .iter()
        .filter(|b| b["declaringType"].is_null())
        .count();
    Ok(json!({"types":types,"bindings":bindings,"unresolvedOwnerCount":unresolved}))
}
struct Registration {
    begin: u32,
    types: Vec<Value>,
    bindings: Vec<Value>,
    edges: Vec<(u32, String)>,
}
fn decode(
    image: &Image,
    begin: u32,
    end: u32,
    candidates: &HashSet<u32>,
    build: &EnfusionBuild,
) -> Result<Registration> {
    let p = image.map(begin, end - begin)?;
    let bytes = &image.bytes[p..p + (end - begin) as usize];
    let mut decoder = Decoder::with_ip(
        64,
        bytes,
        image.image_base + u64::from(begin),
        DecoderOptions::NONE,
    );
    let mut instructions = Vec::new();
    let mut incoming = HashSet::new();
    while decoder.can_decode() {
        let instruction = decoder.decode();
        if instruction.is_invalid() || instruction.len() == 0 {
            break;
        }
        if matches!(
            instruction.flow_control(),
            FlowControl::ConditionalBranch | FlowControl::UnconditionalBranch
        ) && matches!(
            instruction.op0_kind(),
            OpKind::NearBranch32 | OpKind::NearBranch64
        ) {
            incoming.insert(instruction.near_branch_target());
        }
        instructions.push(instruction);
    }
    let mut result = Registration {
        begin,
        types: Vec::new(),
        bindings: Vec::new(),
        edges: Vec::new(),
    };
    let (mut name_rva, mut wrapper_rva) = (None, None);
    let mut info = InstructionInfoFactory::new();
    for instruction in instructions {
        if incoming.contains(&instruction.ip()) {
            name_rva = None;
            wrapper_rva = None;
        }
        for register in info.info(&instruction).used_registers() {
            if !matches!(
                register.access(),
                OpAccess::Write
                    | OpAccess::CondWrite
                    | OpAccess::ReadWrite
                    | OpAccess::ReadCondWrite
            ) {
                continue;
            }
            match register.register() {
                Register::R8 | Register::R8D | Register::R8W | Register::R8L => name_rva = None,
                Register::R9 | Register::R9D | Register::R9W | Register::R9L => wrapper_rva = None,
                _ => {}
            }
        }
        if instruction.mnemonic() == Mnemonic::Lea
            && instruction.is_ip_rel_memory_operand()
            && let Some(address) = to_rva(image, instruction.ip_rel_memory_address())
        {
            if instruction.op0_register() == Register::R8 {
                name_rva = Some(address);
            }
            if instruction.op0_register() == Register::R9 {
                wrapper_rva = Some(address);
            }
        }
        if !matches!(
            instruction.flow_control(),
            FlowControl::Call | FlowControl::UnconditionalBranch
        ) {
            if instruction.flow_control() != FlowControl::Next {
                name_rva = None;
                wrapper_rva = None;
            }
            continue;
        }
        let target = if matches!(
            instruction.op0_kind(),
            OpKind::NearBranch64 | OpKind::NearBranch32
        ) {
            to_rva(image, instruction.near_branch_target())
        } else {
            None
        };
        if let Some(literal) = name_rva
            && let Some(name) = identifier(image, literal)
        {
            if target.is_some_and(|callee| build.constructs_type(begin, callee, &name)) {
                result
                    .types
                    .push(json!({"name":name,"nameRva":literal,"registrationFunctionRva":begin}));
            }
            if target == Some(build.register_binding)
                && let Some(wrapper) = wrapper_rva.filter(|r| {
                    image.section(*r, 1).is_some_and(|s| s.executable()) && image.map(*r, 1).is_ok()
                })
            {
                result.bindings.push(json!({"declaringType":null,"name":name,"nameRva":literal,"wrapperRva":wrapper,"registrationRva":instruction.ip()-image.image_base,"registrationFunctionRva":begin,"scriptSignature":null}));
            }
            if let Some(destination) = target.filter(|t| candidates.contains(t)) {
                result.edges.push((destination, name));
            }
        }
        name_rva = None;
        wrapper_rva = None;
    }
    Ok(result)
}
fn to_rva(image: &Image, address: u64) -> Option<u32> {
    address
        .checked_sub(image.image_base)
        .filter(|a| *a < u64::from(image.image_size))
        .map(|a| a as u32)
}
fn identifier(image: &Image, rva: u32) -> Option<String> {
    let section = image.section(rva, 1)?;
    if section.executable() || !section.readable() {
        return None;
    }
    let s = image.string(rva).ok()?;
    if s.is_empty()
        || s.len() > 200
        || !s.as_bytes()[0].is_ascii_alphabetic() && !s.starts_with('_')
        || !s
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || matches!(b, b'_' | b':' | b'~'))
    {
        return None;
    }
    Some(s)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn specialized_reforger_type_requires_matching_caller_callee_and_name() {
        let build = &ENFUSION_BUILDS.as_ref().unwrap()[1];
        assert!(build.constructs_type(0x2778a0, 0x277ef0, "PlayerController"));
        assert!(!build.constructs_type(0x2778a1, 0x277ef0, "PlayerController"));
        assert!(!build.constructs_type(0x2778a0, 0x277ef1, "PlayerController"));
        assert!(!build.constructs_type(0x2778a0, 0x277ef0, "ChimeraGame"));
        assert!(!ENFUSION_BUILDS.as_ref().unwrap()[0].constructs_type(
            0x2778a0,
            0x277ef0,
            "PlayerController"
        ));
    }
}
