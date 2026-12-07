use crate::{
    Result, abi,
    qualified::Image,
    queue::{Job, Queue},
};
use serde_json::{Map, Value, json};
use std::{
    collections::{BTreeMap, HashMap, HashSet},
    ffi::c_void,
    sync::{Arc, Mutex, OnceLock},
    time::Instant,
};
use studio_target_common::{Cancellation, windows as mem};
const HASH: &str = "0E0DC96305BF26C2D9B1D3E65C31F549987A779901FA2750D2F93CB0D4A441EF";
const UPDATED: &str = "0A337C7979A48B1C2D2E4CF7E80A63BF634C527B6BD301DFE46DB8BB7F977B52";
const CAPABILITIES: &str = "Native HITMAN runtime ready. Player, Camera, logical entity IDs, reflected numeric/bool/ZString/vector/color values, rigid Position/rotation, and discovered no-payload pins are available. Strings use engine-owned storage. Pin dispatch does not confirm gameplay effects. General scale, matrices, arrays, pointers and other complex writes remain unqualified.";
pub fn qualified(hash: &str) -> bool {
    hash == HASH || hash == UPDATED
}
fn off(address: usize, offset: i64) -> Result<usize> {
    if !(0x10000..0x0000_8000_0000_0000).contains(&address)
        || !(-0x1000_0000..=0x1000_0000).contains(&offset)
    {
        return Err("Invalid Glacier metadata address or offset.".into());
    }
    let value = address as i64 + offset;
    if !(0x10000..0x0000_8000_0000_0000).contains(&value) {
        return Err("Glacier metadata address overflow.".into());
    }
    Ok(value as usize)
}
fn text<'a>(value: &'a Value, key: &str) -> Result<&'a str> {
    value[key]
        .as_str()
        .ok_or_else(|| format!("Missing or invalid HITMAN field: {key}."))
}
fn f32_value(value: &Value) -> Result<f32> {
    let value = value.as_f64().ok_or("A finite numeric value is required")? as f32;
    if !value.is_finite() {
        return Err("Value exceeds finite float32 bounds.".into());
    }
    Ok(value)
}
fn numeric(value: f64) -> Value {
    if value.is_finite() {
        json!(value)
    } else {
        json!({"unavailable":"The engine value is not finite."})
    }
}
fn array(address: usize, stride: usize, maximum: usize) -> Result<(usize, usize)> {
    if address == 0 {
        return Ok((0, 0));
    }
    let values = mem::read::<[usize; 3]>(address)?;
    if values[2] & (1usize << 62) != 0 {
        let count = values[2] & 255;
        if count > 16 / stride || count > maximum {
            return Err("Invalid inline Glacier array.".into());
        }
        return Ok((address, count));
    }
    if values[1] < values[0]
        || !(values[1] - values[0]).is_multiple_of(stride)
        || (values[1] - values[0]) / stride > maximum
    {
        return Err("A Glacier array exceeds its supported bounds.".into());
    }
    let count = (values[1] - values[0]) / stride;
    if count > 0 && values[0] < 0x10000 {
        return Err("Invalid Glacier array storage.".into());
    }
    Ok((values[0], count))
}
#[derive(Clone)]
struct Type {
    id: usize,
    metadata: usize,
    size: usize,
    name: String,
}
fn ty(id: usize) -> Result<Type> {
    let mut current = id;
    for _ in 0..4 {
        let flags = mem::read::<u16>(current)?;
        let metadata = mem::read::<usize>(off(current, 8)?)?;
        let source = mem::read::<usize>(off(current, 16)?)?;
        if (flags == 1 || metadata == 0) && source != 0 && source != current {
            current = source;
            continue;
        }
        if metadata == 0 {
            return Err("The reflected property has no native type information.".into());
        }
        return Ok(Type {
            id,
            metadata,
            size: usize::from(mem::read::<u16>(off(metadata, 8)?)?),
            name: mem::c_string(mem::read(off(metadata, 16)?)?, 256, true)?,
        });
    }
    Err("The native type alias is cyclic.".into())
}
fn normalize(mut reference: usize) -> Result<usize> {
    let mut seen = HashSet::new();
    for _ in 0..4 {
        let encoded = mem::read::<i64>(reference)?;
        if encoded & 1 == 0 {
            return Ok(reference);
        }
        if !seen.insert(reference) {
            return Err("Cyclic relative entity reference.".into());
        }
        reference = off(reference, encoded >> 1)?;
    }
    Err("Too many relative entity reference tags.".into())
}
#[derive(Clone, Copy)]
struct Entity {
    id: u64,
    reference: usize,
    ty: usize,
}
fn entity(reference: usize) -> Result<Entity> {
    let reference = normalize(reference)?;
    let ty = mem::read::<usize>(reference)?;
    if ty == 0 || mem::read::<u32>(off(reference, 12)?)? & 8 != 0 {
        return Err("The selected entity is absent or being deleted.".into());
    }
    Ok(Entity {
        id: mem::read(off(ty, 0x58)?)?,
        reference,
        ty,
    })
}
#[derive(Clone)]
struct Property {
    id: u32,
    name: String,
    ty: Type,
    address: usize,
    flags: u32,
    extra: u64,
    getter: usize,
}
fn properties(entity: Entity) -> Result<Vec<Property>> {
    let (data, count) = array(mem::read(off(entity.ty, 8)?)?, 40, 5000)?;
    let mut result = Vec::new();
    let mut names = HashSet::new();
    for index in 0..count {
        let item = off(data, (index * 40) as i64)?;
        let info = mem::read::<usize>(item)?;
        let id = mem::read::<u32>(off(item, 16)?)?;
        if info == 0 {
            continue;
        }
        let name = (|| {
            if mem::read::<u32>(off(info, -8)?)? != id {
                return Err("Dynamic property".to_string());
            }
            mem::c_string(mem::read(off(info, -16)?)?, 256, true)
        })()
        .ok()
        .filter(|name| !name.is_empty())
        .unwrap_or_else(|| format!("~{id:08x}"));
        if !names.insert(name.clone()) {
            continue;
        }
        result.push(Property {
            id,
            name,
            ty: ty(mem::read(info)?)?,
            address: off(entity.reference, mem::read(off(item, 8)?)?)?,
            flags: mem::read(off(info, 16)?)?,
            extra: mem::read(off(info, 8)?)?,
            getter: mem::read(off(info, 32)?)?,
        });
    }
    Ok(result)
}
fn interfaces(entity: Entity) -> Result<Vec<(String, usize)>> {
    let (data, count) = array(mem::read(off(entity.ty, 0x20)?)?, 16, 256)?;
    let mut result = Vec::new();
    for index in 0..count {
        let item = off(data, (index * 16) as i64)?;
        result.push((
            ty(mem::read(item)?)?.name,
            off(entity.reference, mem::read(off(item, 8)?)?)?,
        ));
    }
    Ok(result)
}
fn pin_id(name: &str) -> Result<u32> {
    if name.is_empty() || name.len() > 256 || name.bytes().any(|b| b < 0x20) {
        return Err("Choose a pin name or ~ID of 1 to 256 valid bytes.".into());
    }
    if let Some(id) = name.strip_prefix('~') {
        if id.len() != 8 {
            return Err("Pin IDs have eight hexadecimal digits.".into());
        }
        return u32::from_str_radix(id, 16).map_err(|_| "Invalid pin ID.".into());
    }
    let mut crc = u32::MAX;
    for b in name.bytes() {
        crc ^= u32::from(b);
        for _ in 0..8 {
            crc = (crc >> 1) ^ if crc & 1 != 0 { 0xedb88320 } else { 0 };
        }
    }
    Ok(!crc)
}
const CODECS: [(&str, usize, &[&str]); 5] = [
    ("SVector2", 0x22c6930, &["x", "y"]),
    ("SVector3", 0x22c69a0, &["x", "y", "z"]),
    ("SVector4", 0x22c66a0, &["x", "y", "z", "w"]),
    ("SColorRGB", 0x237ab80, &["r", "g", "b"]),
    ("SColorRGBA", 0x237ad90, &["r", "g", "b", "a"]),
];
#[repr(C, align(16))]
#[derive(Clone, Copy)]
struct Aligned([u8; 16]);
#[repr(C, align(16))]
#[derive(Clone, Copy)]
struct Matrix([f32; 16]);
#[repr(C)]
struct NativeValue {
    ty: usize,
    data: *const c_void,
}
#[repr(C)]
#[derive(Clone, Copy)]
struct NativeString {
    length: u32,
    reserved: u32,
    characters: usize,
}
unsafe impl mem::Pod for NativeString {}
struct OwnedString<'a> {
    engine: &'a Glacier,
    value: NativeString,
    owned: bool,
}
impl<'a> OwnedString<'a> {
    fn new(engine: &'a Glacier) -> Self {
        Self {
            engine,
            value: NativeString {
                length: 0x80000000,
                reserved: 0,
                characters: c"".as_ptr() as usize,
            },
            owned: true,
        }
    }
    fn release(&mut self) -> Result<()> {
        if self.owned {
            self.engine.image.code(self.engine.destroy)?;
            self.owned = false;
            if unsafe {
                abi::ts_destroy(
                    self.engine.destroy,
                    (&mut self.value as *mut NativeString).cast(),
                )
            } == 0
            {
                return Err("The engine string destructor faulted; ownership is uncertain.".into());
            }
        }
        Ok(())
    }
    fn allocate(&mut self, text: &str) -> Result<()> {
        if text.len() > 16000 || text.contains('\0') {
            return Err("ZString supports up to 16000 UTF8 bytes without embedded NUL.".into());
        }
        self.engine.image.code(self.engine.allocate)?;
        self.engine.image.code(self.engine.destroy)?;
        let mut pointer = 0;
        if unsafe {
            abi::ts_allocate(
                self.engine.allocate,
                text.as_ptr(),
                text.len(),
                &mut pointer,
            )
        } == 0
            || pointer == 0
        {
            return Err("The engine string allocation failed.".into());
        }
        if mem::read::<u32>(pointer)? as usize != text.len() + 1
            || mem::read::<i32>(pointer + 4)? <= 0
        {
            return Err("The engine string allocation has an unexpected ownership layout.".into());
        }
        self.value = NativeString {
            length: text.len() as u32,
            reserved: 0,
            characters: pointer + 16,
        };
        Ok(())
    }
}
impl Drop for OwnedString<'_> {
    fn drop(&mut self) {
        let _ = self.release();
    }
}
fn string_data(value: NativeString) -> Result<String> {
    let len = (value.length & 0x3fffffff) as usize;
    if len > 16000 {
        return Err("The string exceeds the 16000-byte bound.".into());
    }
    let bytes = if len == 0 {
        Vec::new()
    } else {
        mem::read_bytes(value.characters, len)?
    };
    String::from_utf8(bytes).map_err(|_| "The engine string is not valid UTF8.".into())
}
fn scalar_size(name: &str) -> usize {
    match name {
        "bool" | "int8" | "uint8" => 1,
        "int16" | "uint16" => 2,
        "int32" | "uint32" | "float32" => 4,
        "int64" | "uint64" | "float64" => 8,
        _ => 0,
    }
}
#[derive(Default)]
struct Scene {
    context: usize,
    reference: usize,
    resource: u64,
    stage: i32,
    serial: u64,
    generation: String,
}
pub struct Glacier {
    image: Image,
    hash: String,
    nonce: u64,
    manager: usize,
    players: usize,
    setter: usize,
    camera: usize,
    update_matrix: usize,
    spatial_thunk: usize,
    spatial_impl: usize,
    allocate: usize,
    destroy: usize,
    signal_input: usize,
    signal_output: usize,
    invoker: usize,
    void_type: usize,
    queue: Queue,
    scene: Mutex<Scene>,
}
static GLACIER: OnceLock<Arc<Glacier>> = OnceLock::new();
#[repr(C)]
struct FrameDelegate {
    member: usize,
    adjustment: i64,
    callback: extern "C" fn(*const c_void),
    instance: usize,
}
static FRAME: FrameDelegate = FrameDelegate {
    member: 0,
    adjustment: 0,
    callback: frame,
    instance: 0,
};
impl Glacier {
    pub fn initialize(hash: &str, session: &str) -> Result<Arc<Self>> {
        if !qualified(hash) {
            return Err("Unknown HITMAN executable identity.".into());
        }
        if let Some(state) = GLACIER.get() {
            if state.hash != hash {
                return Err("The runtime cannot switch executable identity.".into());
            }
            return Ok(state.clone());
        }
        let (base, size) = mem::module_image()?;
        let image = Image::current(size, "Glacier")?;
        let nonce = session.bytes().fold(1469598103934665603u64, |n, c| {
            (n ^ u64::from(c)).wrapping_mul(1099511628211)
        });
        let state = Arc::new(Self {
            image,
            hash: hash.into(),
            nonce,
            manager: base + 0x318b3a0,
            players: base + 0x315e420,
            setter: base + 0xf3ef70,
            camera: base + 0x143d9b0,
            update_matrix: base + 0xf412e0,
            spatial_thunk: base + 0xf41e20,
            spatial_impl: base + 0xf40750,
            allocate: base + 0x53f20,
            destroy: base + 0x54360,
            signal_input: base + 0xf3ebe0,
            signal_output: base + 0xf3eaf0,
            invoker: base + 0x907d0,
            void_type: base + 0x2379910,
            queue: Queue::default(),
            scene: Mutex::new(Scene::default()),
        });
        if mem::read::<usize>(base + 0x29a0170)? == 0 {
            return Err("The HITMAN type registry is not initialized; start a mission.".into());
        }
        let string = ty(base + 0x2379880)?;
        let void = ty(state.void_type)?;
        if !state.is_string(&string)
            || void.name != "void"
            || void.size != 0
            || void.metadata != base + 0x22c6798
        {
            return Err("The qualified string/void type identities differ.".into());
        }
        let functions = mem::read::<usize>(string.metadata)?;
        mem::expect(functions + 8, base + 0x76770)?;
        mem::expect(functions + 16, state.destroy)?;
        mem::expect(functions + 24, base + 0x76760)?;
        for (name, rva, fields) in CODECS {
            let metadata = base + rva;
            let funcs = mem::read::<usize>(metadata)?;
            if usize::from(mem::read::<u16>(metadata + 8)?) != fields.len() * 4
                || mem::c_string(mem::read(metadata + 16)?, 256, true)? != name
            {
                return Err("The qualified vector/color metadata differs.".into());
            }
            mem::expect(
                funcs + 8,
                base + match fields.len() {
                    2 => 0x76290,
                    3 => 0x76550,
                    _ => 0x76500,
                },
            )?;
            mem::expect(funcs + 16, base + 0x38980)?;
        }
        let container = mem::pointer(base + 0x318aff8, false)?;
        state.image.code(base + 0xf102c0)?;
        GLACIER
            .set(state.clone())
            .map_err(|_| "HITMAN initialization raced")?;
        if unsafe {
            abi::ts_register(
                base + 0xf102c0,
                container,
                (&FRAME as *const FrameDelegate).cast(),
                10000,
                2,
            )
        } == 0
        {
            return Err("The qualified frame registration failed.".into());
        }
        Ok(state)
    }
    fn sample(&self, scene: &mut Scene) -> Result<()> {
        let context = mem::read::<usize>(self.manager + 8)?;
        let (reference, resource, stage) = if context == 0 {
            (0, 0, -1)
        } else {
            (
                mem::read(context + 0xd8)?,
                mem::read(context + 0x60)?,
                mem::read(context + 0x178)?,
            )
        };
        if (context, reference, resource, stage)
            != (scene.context, scene.reference, scene.resource, scene.stage)
            || scene.generation.is_empty()
        {
            scene.context = context;
            scene.reference = reference;
            scene.resource = resource;
            scene.stage = stage;
            scene.serial = scene.serial.wrapping_add(1);
            scene.generation = format!(
                "{:016x}",
                self.nonce ^ scene.serial.wrapping_mul(0x9e3779b97f4a7c15)
            );
        }
        Ok(())
    }
    fn require_scene(&self, scene: &mut Scene) -> Result<()> {
        self.sample(scene)?;
        if scene.context == 0 || scene.reference == 0 || scene.stage != 8 {
            return Err(
                "Load a playable HITMAN mission; the scene is absent or transitioning.".into(),
            );
        }
        Ok(())
    }
    fn entries(&self) -> Result<Vec<(u64, usize)>> {
        let map = mem::read::<[u64; 4]>(self.manager + 0x28)?;
        let count = (map[0] as u32) as usize;
        let buckets = (map[1] as u32) as usize;
        if buckets > 250000 || count > buckets {
            return Err("The scene entity map exceeds its bounded capacity.".into());
        }
        if buckets == 0 {
            return Ok(Vec::new());
        }
        let heads = mem::read_bytes(map[2] as usize, buckets * 4)?;
        let nodes = mem::read_bytes(map[3] as usize, buckets * 24)?;
        let mut seen = HashSet::new();
        let mut result = Vec::with_capacity(count);
        for head in heads.chunks_exact(4) {
            let mut index = u32::from_le_bytes(head.try_into().unwrap());
            while index != u32::MAX {
                if index as usize >= buckets || !seen.insert(index) || result.len() >= count {
                    return Err("The scene entity map changed or contains an invalid chain.".into());
                }
                let node = &nodes[index as usize * 24..][..24];
                result.push((
                    u64::from_le_bytes(node[8..16].try_into().unwrap()),
                    u64::from_le_bytes(node[16..24].try_into().unwrap()) as usize,
                ));
                index = u32::from_le_bytes(node[..4].try_into().unwrap());
            }
        }
        if result.len() != count || mem::read::<[u64; 4]>(self.manager + 0x28)? != map {
            return Err("The scene entity map changed during inspection.".into());
        }
        Ok(result)
    }
    fn resolve(&self, selector: &Value, scene: &Scene) -> Result<Entity> {
        match selector["kind"].as_str().unwrap_or("Entity") {
            "Player" => {
                let (data, count) = array(self.players + 0x390, 8, 4)?;
                let mut selected = 0;
                for i in 0..count {
                    let record = mem::read::<usize>(data + i * 8)?;
                    if record == 0 {
                        continue;
                    }
                    let reference = mem::read::<usize>(record + 0xa8)?;
                    if reference != 0 {
                        if selected != 0 {
                            return Err("More than one local player is present.".into());
                        }
                        selected = reference;
                    }
                }
                entity(selected)
            }
            "Camera" => {
                self.image.code(self.camera)?;
                let mut camera = 0;
                if unsafe { abi::ts_call0(self.camera, &mut camera) } == 0 || camera == 0 {
                    return Err("The current camera query failed or no camera is active.".into());
                }
                entity(off(camera, 8)?)
            }
            "Entity" => {
                if selector["source"] != "native" || selector["sceneGeneration"] != scene.generation
                {
                    return Err("The entity selector belongs to another scene or runtime. Resolve it again.".into());
                }
                let id = text(selector, "id")?;
                if id.len() != 16 {
                    return Err("Entity IDs require sixteen hexadecimal digits.".into());
                }
                let id = u64::from_str_radix(id, 16).map_err(|_| "Invalid entity ID")?;
                let reference = self
                    .entries()?
                    .into_iter()
                    .find(|(key, _)| *key == id)
                    .map(|(_, r)| r)
                    .ok_or("The entity ID no longer exists in this scene")?;
                let found = entity(reference)?;
                if found.id != id {
                    return Err("The engine entity ID changed during resolution.".into());
                }
                Ok(found)
            }
            _ => Err("Unknown entity selector kind.".into()),
        }
    }
    fn codec(&self, ty: &Type) -> Option<&'static [&'static str]> {
        CODECS
            .iter()
            .find(|(name, rva, fields)| {
                ty.name == *name
                    && ty.metadata == self.image.base + rva
                    && ty.size == fields.len() * 4
            })
            .map(|(_, _, fields)| *fields)
    }
    fn is_string(&self, ty: &Type) -> bool {
        ty.name == "ZString" && ty.metadata == self.image.base + 0x22c6c68 && ty.size == 16
    }
    fn pins(&self, entity: Entity, output: bool) -> Result<BTreeMap<u32, bool>> {
        let (data, count) = array(
            mem::read(entity.ty + if output { 0x40 } else { 0x38 })?,
            40,
            4096,
        )?;
        let mut result = BTreeMap::new();
        for i in 0..count {
            let item = data + i * 40;
            let id = mem::read::<u32>(item + 32)?;
            let qualified = (|| {
                let info = mem::read::<usize>(item + 8)?;
                let invoker = mem::read::<usize>(info)?;
                if invoker != self.invoker {
                    return Err("Unqualified invoker".into());
                }
                self.image.code(invoker)?;
                self.image.code(mem::read(info + 8)?)?;
                let instance = off(
                    off(entity.reference, mem::read(item)?)?,
                    i64::from(mem::read::<i32>(info + 16)?),
                )?;
                mem::read::<u8>(instance)?;
                Ok::<(), String>(())
            })()
            .is_ok();
            result
                .entry(id)
                .and_modify(|value| *value &= qualified)
                .or_insert(qualified);
        }
        Ok(result)
    }
    fn scalar_bytes(&self, property: &Property) -> Result<Aligned> {
        let size = self
            .codec(&property.ty)
            .map(|fields| fields.len() * 4)
            .unwrap_or_else(|| scalar_size(&property.ty.name));
        if size == 0 || property.ty.size != size {
            return Err("This reflected scalar layout is not qualified.".into());
        }
        let mut data = Aligned([0; 16]);
        if property.flags & 16 != 0 {
            self.image.code(property.getter)?;
            if unsafe {
                abi::ts_getter(
                    property.getter,
                    property.address,
                    data.0.as_mut_ptr().cast(),
                    property.extra,
                )
            } == 0
            {
                return Err("The reflected scalar getter faulted.".into());
            }
        } else {
            data.0[..size].copy_from_slice(&mem::read_bytes(property.address, size)?);
        }
        Ok(data)
    }
    fn property_value(&self, p: &Property) -> Result<Value> {
        if scalar_size(&p.ty.name) > 0 {
            let b = self.scalar_bytes(p)?.0;
            macro_rules! n {
                ($t:ty,$len:expr) => {
                    <$t>::from_le_bytes(b[..$len].try_into().unwrap())
                };
            }
            return Ok(match p.ty.name.as_str() {
                "bool" => json!(b[0] != 0),
                "int8" => json!(b[0] as i8),
                "uint8" => json!(b[0]),
                "int16" => json!(n!(i16, 2)),
                "uint16" => json!(n!(u16, 2)),
                "int32" => json!(n!(i32, 4)),
                "uint32" => json!(n!(u32, 4)),
                "int64" => json!(n!(i64, 8)),
                "uint64" => json!(n!(u64, 8)),
                "float32" => numeric(f64::from(n!(f32, 4))),
                _ => numeric(n!(f64, 8)),
            });
        }
        if let Some(fields) = self.codec(&p.ty) {
            let data = self.scalar_bytes(p)?.0;
            return Ok(Value::Object(
                fields
                    .iter()
                    .enumerate()
                    .map(|(i, name)| {
                        (
                            (*name).into(),
                            numeric(f64::from(f32::from_le_bytes(
                                data[i * 4..i * 4 + 4].try_into().unwrap(),
                            ))),
                        )
                    })
                    .collect(),
            ));
        }
        if self.is_string(&p.ty) {
            if p.flags & 16 == 0 {
                return Ok(json!(string_data(mem::read(p.address)?)?));
            }
            self.image.code(self.destroy)?;
            self.image.code(p.getter)?;
            let mut value = OwnedString::new(self);
            if unsafe {
                abi::ts_getter(
                    p.getter,
                    p.address,
                    (&mut value.value as *mut NativeString).cast(),
                    p.extra,
                )
            } == 0
            {
                value.owned = false;
                return Err("The string getter faulted; partial ownership was not assumed.".into());
            }
            let result = string_data(value.value)?;
            value.release()?;
            return Ok(json!(result));
        }
        if p.flags & 16 != 0 {
            return Ok(
                json!({"unavailable":"This complex getter's layout and lifetime are not qualified; it was not invoked."}),
            );
        }
        if p.ty.name == "ZString" && p.ty.size == 16 {
            return Ok(json!(string_data(mem::read(p.address)?)?));
        }
        let length = p.ty.size.min(256);
        let bytes = if length == 0 {
            Vec::new()
        } else {
            mem::read_bytes(p.address, length)?
        };
        Ok(
            json!({"rawBytes":bytes.iter().map(|b|format!("{b:02x}")).collect::<String>(),"nativeSize":p.ty.size,"truncated":length!=p.ty.size,"interpreted":false}),
        )
    }
    fn encode(&self, p: &Property, value: &Value) -> Result<Aligned> {
        let mut b = Aligned([0; 16]);
        if let Some(fields) = self.codec(&p.ty) {
            let map = value
                .as_object()
                .filter(|m| {
                    m.len() == fields.len() && m.keys().all(|key| fields.contains(&key.as_str()))
                })
                .ok_or("The vector/color requires exactly its named components")?;
            for (i, name) in fields.iter().enumerate() {
                b.0[i * 4..i * 4 + 4].copy_from_slice(&f32_value(&map[*name])?.to_le_bytes());
            }
            return Ok(b);
        }
        let size = scalar_size(&p.ty.name);
        if size == 0 || size != p.ty.size {
            return Err("Complex native writes are not qualified.".into());
        }
        macro_rules! signed {
            ($t:ty) => {{
                let n = <$t>::try_from(value.as_i64().ok_or("An integer is required")?)
                    .map_err(|_| "Integer exceeds reflected type")?;
                b.0[..size].copy_from_slice(&n.to_le_bytes());
            }};
        }
        macro_rules! unsigned {
            ($t:ty) => {{
                let n = <$t>::try_from(value.as_u64().ok_or("An unsigned integer is required")?)
                    .map_err(|_| "Integer exceeds reflected type")?;
                b.0[..size].copy_from_slice(&n.to_le_bytes());
            }};
        }
        match p.ty.name.as_str() {
            "bool" => b.0[0] = u8::from(value.as_bool().ok_or("A bool requires true or false")?),
            "int8" => signed!(i8),
            "uint8" => unsigned!(u8),
            "int16" => signed!(i16),
            "uint16" => unsigned!(u16),
            "int32" => signed!(i32),
            "uint32" => unsigned!(u32),
            "int64" => signed!(i64),
            "uint64" => unsigned!(u64),
            "float32" => b.0[..4].copy_from_slice(&f32_value(value)?.to_le_bytes()),
            _ => {
                let number = value
                    .as_f64()
                    .filter(|n| n.is_finite())
                    .ok_or("A finite double is required")?;
                b.0[..8].copy_from_slice(&number.to_le_bytes());
            }
        }
        Ok(b)
    }
    fn world(&self, spatial: usize) -> Result<Matrix> {
        if spatial == 0 {
            return Err("This entity has no qualified spatial interface.".into());
        }
        if mem::read::<u32>(off(spatial, 0x6c)?)? & 0x80000 != 0 {
            self.image.code(self.update_matrix)?;
            if unsafe { abi::ts_object_call(self.update_matrix, spatial) } == 0 {
                return Err("The engine transform refresh faulted.".into());
            }
        }
        let packed = mem::read::<[f32; 12]>(spatial + 0x20)?;
        let mut matrix = Matrix([0.0; 16]);
        for row in 0..4 {
            for col in 0..3 {
                let n = packed[row * 3 + col];
                if !n.is_finite() {
                    return Err("The entity has a non-finite transform.".into());
                }
                matrix.0[row * 4 + col] = n;
            }
        }
        matrix.0[15] = 1.0;
        Ok(matrix)
    }
    fn snapshot(&self, entity: Entity, details: bool, scene: &Scene) -> Result<Value> {
        let interfaces = interfaces(entity)?;
        let name = interfaces
            .iter()
            .find(|(name, _)| name.len() > 1 && name.starts_with('Z'))
            .map(|(name, _)| name.as_str())
            .unwrap_or("GlacierEntity");
        let mut result = json!({"id":format!("{:016x}",entity.id),"source":"native","tblu":"","sceneGeneration":scene.generation,"name":format!("{name} [{:016x}]",entity.id),"type":name,"interfaces":interfaces.iter().map(|(name,_)|name).collect::<Vec<_>>()});
        if details {
            for (output, key) in [(false, "inputPins"), (true, "outputPins")] {
                result[key] = json!(
                    self.pins(entity, output)?
                        .into_iter()
                        .filter(|(_, ok)| *ok)
                        .map(|(id, _)| format!("~{id:08x}"))
                        .collect::<Vec<_>>()
                );
            }
            let mut values = Map::new();
            for property in properties(entity)? {
                values.insert(
                    property.name.clone(),
                    json!({"type":property.ty.name,"data":self.property_value(&property)?}),
                );
            }
            result["properties"] = Value::Object(values);
            if let Some((_, spatial)) = interfaces.iter().find(|(name, _)| name == "ZSpatialEntity")
            {
                result["transform"] = transform(&self.world(*spatial)?)?;
            }
        }
        Ok(result)
    }
    fn before(&self, job: &Job, entity: Entity, generation: &str, scene: &mut Scene) -> Result<()> {
        job.check()?;
        self.require_scene(scene)?;
        let fresh = crate::glacier::entity(entity.reference)?;
        if scene.generation != generation || fresh.ty != entity.ty || fresh.id != entity.id {
            return Err("The scene or entity changed before the mutation.".into());
        }
        job.cancellation.before_mutation()
    }
    fn operation<'a>(&self, request: &'a Value) -> Result<&'a str> {
        if request["expectedModule"] != "HITMAN3.exe"
            || !request["expectedSha256"]
                .as_str()
                .is_some_and(|hash| hash.eq_ignore_ascii_case(&self.hash))
        {
            return Err("This helper belongs to a different HITMAN build.".into());
        }
        let operation = text(request, "operation")?;
        if ![
            "Describe",
            "ListEntities",
            "GetEntity",
            "SetProperty",
            "SetTransform",
            "SetPosition",
            "SignalInput",
            "SignalOutput",
        ]
        .contains(&operation)
        {
            return Err("Unknown native HITMAN operation.".into());
        }
        Ok(operation)
    }
    pub fn execute(&self, request: Value, cancellation: Arc<Cancellation>) -> Result<Value> {
        self.operation(&request)?;
        self.queue.submit(request, cancellation)
    }
    fn run(&self, job: &Job, scene: &mut Scene) -> Result<Option<Value>> {
        job.check()?;
        let operation = self.operation(&job.request)?;
        if operation == "Describe" {
            return Ok(Some(
                json!({"ready":true,"confirmed":true,"message":CAPABILITIES}),
            ));
        }
        self.require_scene(scene)?;
        let generation = scene.generation.clone();
        if operation == "ListEntities" {
            return self.page(job, scene, &generation);
        }
        let entity = self.resolve(&job.request["entity"], scene)?;
        if operation == "SignalInput" || operation == "SignalOutput" {
            if !job.request["value"].is_null() {
                return Err("Only no-payload pins are qualified; no value may be supplied.".into());
            }
            let output = operation == "SignalOutput";
            let id = pin_id(text(&job.request, "property")?)?;
            if self.pins(entity, output)?.get(&id) != Some(&true) {
                return Err("This pin is absent or has an unqualified payload/invoker.".into());
            }
            let function = if output {
                self.signal_output
            } else {
                self.signal_input
            };
            let empty = NativeValue {
                ty: self.void_type,
                data: std::ptr::null(),
            };
            self.image.code(function)?;
            self.before(job, entity, &generation, scene)?;
            if unsafe {
                abi::ts_pin(
                    function,
                    entity.reference,
                    id,
                    (&empty as *const NativeValue).cast(),
                )
            } == 0
            {
                return Err(
                    "The pin dispatcher faulted; connected actions may have started.".into(),
                );
            }
            job.check()?;
            return Ok(Some(
                json!({"ready":true,"confirmed":false,"dispatchCompleted":true,"message":"Qualified no-payload pin dispatch completed once. Gameplay effects are not confirmed; the entity or scene may have changed. No mutation was replayed."}),
            ));
        }
        if operation == "SetProperty" {
            let name = text(&job.request, "property")?;
            if name.is_empty() || name.len() > 256 {
                return Err("Choose a reflected property name of 1 to 256 bytes.".into());
            }
            let p = properties(entity)?
                .into_iter()
                .find(|p| p.name == name)
                .ok_or("The entity has no reflected property with this name")?;
            if p.flags & 2 != 0 {
                return Err("The engine property is constant after startup.".into());
            }
            let mut submit = |data: *const c_void| -> Result<()> {
                let value = NativeValue { ty: p.ty.id, data };
                self.image.code(self.setter)?;
                self.before(job, entity, &generation, scene)?;
                let mut accepted = 0;
                if unsafe {
                    abi::ts_setter(
                        self.setter,
                        entity.reference,
                        p.id,
                        (&value as *const NativeValue).cast(),
                        &mut accepted,
                    )
                } == 0
                {
                    return Err("The engine property setter faulted.".into());
                }
                if accepted == 0 {
                    return Err("The engine rejected the property update.".into());
                }
                job.check()?;
                self.require_scene(scene)?;
                if scene.generation != generation
                    || crate::glacier::entity(entity.reference)?.ty != entity.ty
                {
                    return Err("The scene or entity changed after the property request.".into());
                }
                Ok(())
            };
            if self.is_string(&p.ty) {
                let desired = text(&job.request, "value")?;
                if desired.len() > 16000 || desired.contains('\0') {
                    return Err("ZString supports at most 16000 UTF8 bytes without NUL.".into());
                }
                if self.property_value(&p)? != desired {
                    job.check()?;
                    let mut owned = OwnedString::new(self);
                    owned.allocate(desired)?;
                    submit((&owned.value as *const NativeString).cast())?;
                    if self.property_value(&p)? != desired {
                        return Err("The string property did not read back.".into());
                    }
                    owned.release()?;
                }
            } else {
                let desired = self.encode(&p, &job.request["value"])?;
                if self.scalar_bytes(&p)?.0 != desired.0 {
                    submit(desired.0.as_ptr().cast())?;
                    if self.scalar_bytes(&p)?.0 != desired.0 {
                        return Err("The typed property did not read back.".into());
                    }
                }
            }
        } else if operation == "SetTransform" || operation == "SetPosition" {
            let spatial = interfaces(entity)?
                .into_iter()
                .find(|(name, _)| name == "ZSpatialEntity")
                .map(|(_, address)| address)
                .unwrap_or(0);
            let current = self.world(spatial)?;
            if !rigid(&current) {
                return Err(
                    "Scaled, mirrored and sheared transforms are not qualified for mutation."
                        .into(),
                );
            }
            let desired = if operation == "SetPosition" {
                let mut desired = current;
                for (i, name) in ["x", "y", "z"].iter().enumerate() {
                    desired.0[12 + i] = f32_value(&job.request["position"][*name])?;
                }
                desired
            } else {
                requested_transform(&job.request["transform"])?
            };
            if current.0 != desired.0 {
                let function = mem::read::<usize>(off(mem::read(spatial)?, 31 * 8)?)?;
                if function != self.spatial_thunk && function != self.spatial_impl {
                    return Err("This entity overrides the spatial setter with an unqualified implementation.".into());
                }
                self.image.code(function)?;
                self.before(job, entity, &generation, scene)?;
                if unsafe {
                    abi::ts_matrix_setter(function, spatial, (&desired as *const Matrix).cast())
                } == 0
                {
                    return Err("The qualified spatial setter faulted.".into());
                }
                job.check()?;
                self.require_scene(scene)?;
                if scene.generation != generation
                    || crate::glacier::entity(entity.reference)?.ty != entity.ty
                {
                    return Err("The scene or entity changed after the transform request.".into());
                }
                if !same_matrix(&self.world(spatial)?, &desired) {
                    return Err("The requested transform did not read back.".into());
                }
            }
        }
        let snapshot = self.snapshot(entity, true, scene)?;
        job.check()?;
        self.require_scene(scene)?;
        if scene.generation != generation {
            return Err("The scene changed during the operation.".into());
        }
        Ok(Some(
            json!({"ready":true,"confirmed":true,"entity":snapshot,"message":if operation=="GetEntity"{"Read current native entity metadata."}else{"Native change completed and read back; no mutation was replayed."}}),
        ))
    }
    fn page(&self, job: &Job, scene: &mut Scene, generation: &str) -> Result<Option<Value>> {
        let entries = self.entries()?;
        let fingerprint = entries.iter().fold(0u64, |hash, (id, _)| {
            hash ^ id
                .wrapping_add(0x9e3779b97f4a7c15)
                .wrapping_mul(0xbf58476d1ce4e5b9)
        });
        let current: HashMap<_, _> = entries.iter().copied().collect();
        let mut state = job.state.lock().map_err(|_| "Page state lock failed")?;
        if state.is_null() {
            let filter = job.request["filter"]
                .as_str()
                .unwrap_or("")
                .to_ascii_lowercase();
            if filter.len() > 256 {
                return Err("The entity filter exceeds 256 bytes.".into());
            }
            let page = |name: &str, default: u64, max: u64| -> Result<u64> {
                if job.request.get(name).is_none() {
                    return Ok(default);
                }
                job.request[name]
                    .as_f64()
                    .filter(|n| n.is_finite() && *n >= 0.0 && *n <= max as f64 && n.fract() == 0.0)
                    .map(|n| n as u64)
                    .ok_or("Entity page exceeds its bounds".into())
            };
            let offset = page("offset", 0, 100000)? as usize;
            let count = page("count", 100, 200)? as usize;
            if count == 0 {
                return Err("Request a page of 1 to 200 entities.".into());
            }
            let ids = if filter.is_empty() {
                entries
                    .iter()
                    .skip(offset)
                    .take(count)
                    .map(|(id, _)| *id)
                    .collect::<Vec<_>>()
            } else {
                entries.iter().map(|(id, _)| *id).collect()
            };
            *state = json!({"ids":ids,"fingerprint":fingerprint,"generation":generation,"filter":filter,"offset":offset,"count":count,"cursor":0,"total":if filter.is_empty(){entries.len()}else{0},"entities":[]});
        }
        if state["generation"] != generation || state["fingerprint"] != fingerprint {
            return Err(
                "The scene entity set changed during enumeration. Request a fresh page.".into(),
            );
        }
        let started = Instant::now();
        for _ in 0..64 {
            let cursor = state["cursor"].as_u64().unwrap() as usize;
            let Some(id) = state["ids"].get(cursor).and_then(Value::as_u64) else {
                break;
            };
            job.check()?;
            state["cursor"] = json!(cursor + 1);
            let entity = entity(
                *current
                    .get(&id)
                    .ok_or("An enumerated entity no longer exists")?,
            )?;
            if entity.id != id {
                return Err("Entity map IDs disagree with reflected IDs.".into());
            }
            let snapshot = self.snapshot(entity, false, scene)?;
            let filter = state["filter"].as_str().unwrap();
            let matches = filter.is_empty()
                || snapshot["name"]
                    .as_str()
                    .unwrap()
                    .to_ascii_lowercase()
                    .contains(filter)
                || snapshot["type"]
                    .as_str()
                    .unwrap()
                    .to_ascii_lowercase()
                    .contains(filter);
            let selected = if filter.is_empty() {
                matches
            } else if matches {
                let total = state["total"].as_u64().unwrap();
                state["total"] = json!(total + 1);
                total >= state["offset"].as_u64().unwrap()
            } else {
                false
            };
            if selected
                && state["entities"].as_array().unwrap().len()
                    < state["count"].as_u64().unwrap() as usize
            {
                state["entities"].as_array_mut().unwrap().push(snapshot);
            }
            if started.elapsed().as_millis() >= 4 {
                break;
            }
        }
        self.require_scene(scene)?;
        if scene.generation != generation {
            return Err("The scene changed during enumeration.".into());
        }
        if (state["cursor"].as_u64().unwrap() as usize) < state["ids"].as_array().unwrap().len() {
            return Ok(None);
        }
        Ok(Some(
            json!({"ready":true,"confirmed":true,"message":"Read current engine entity IDs and interface names.","entities":state["entities"],"total":state["total"]}),
        ))
    }
}
extern "C" fn frame(_: *const c_void) {
    let _ = std::panic::catch_unwind(|| {
        let Some(engine) = GLACIER.get() else {
            return;
        };
        let Ok(mut scene) = engine.scene.try_lock() else {
            return;
        };
        let error = engine.sample(&mut scene).err();
        let Some(job) = engine.queue.take() else {
            return;
        };
        let result = if let Some(error) = error {
            Err(error)
        } else {
            engine.run(&job, &mut scene)
        };
        match result {
            Ok(Some(result)) => job.finish(Ok(result)),
            Ok(None) => engine.queue.requeue(job),
            Err(error) => job.finish(Err(error)),
        }
    });
}
fn rigid(matrix: &Matrix) -> bool {
    let m = &matrix.0;
    for row in 0..3 {
        for other in row..3 {
            let dot = (0..3)
                .map(|axis| f64::from(m[row * 4 + axis]) * f64::from(m[other * 4 + axis]))
                .sum::<f64>();
            if !dot.is_finite() || (dot - if row == other { 1.0 } else { 0.0 }).abs() > 0.0001 {
                return false;
            }
        }
    }
    (determinant(m) - 1.0).abs() <= 0.0001
}
fn determinant(m: &[f32; 16]) -> f64 {
    f64::from(m[0]) * (f64::from(m[5]) * f64::from(m[10]) - f64::from(m[6]) * f64::from(m[9]))
        - f64::from(m[1]) * (f64::from(m[4]) * f64::from(m[10]) - f64::from(m[6]) * f64::from(m[8]))
        + f64::from(m[2]) * (f64::from(m[4]) * f64::from(m[9]) - f64::from(m[5]) * f64::from(m[8]))
}
fn same_matrix(a: &Matrix, b: &Matrix) -> bool {
    a.0.iter()
        .zip(b.0)
        .all(|(a, b)| a.is_finite() && b.is_finite() && (*a - b).abs() <= 0.0001)
}
fn requested_transform(value: &Value) -> Result<Matrix> {
    for axis in ["x", "y", "z"] {
        if f32_value(&value["scale"][axis])? != 1.0 {
            return Err("The qualified spatial setter supports unit scale only.".into());
        }
    }
    let (pitch, yaw, roll) = (
        f32_value(&value["rotation"]["pitch"])? / 2.0,
        f32_value(&value["rotation"]["yaw"])? / 2.0,
        f32_value(&value["rotation"]["roll"])? / 2.0,
    );
    let (sp, cp) = pitch.sin_cos();
    let (sy, cy) = yaw.sin_cos();
    let (sr, cr) = roll.sin_cos();
    let (x, y, z, w) = (
        cy * sp * cr + sy * cp * sr,
        sy * cp * cr - cy * sp * sr,
        cy * cp * sr - sy * sp * cr,
        cy * cp * cr + sy * sp * sr,
    );
    let mut m = Matrix([
        1.0 - 2.0 * (y * y + z * z),
        2.0 * (x * y + w * z),
        2.0 * (x * z - w * y),
        0.0,
        2.0 * (x * y - w * z),
        1.0 - 2.0 * (x * x + z * z),
        2.0 * (y * z + w * x),
        0.0,
        2.0 * (x * z + w * y),
        2.0 * (y * z - w * x),
        1.0 - 2.0 * (x * x + y * y),
        0.0,
        0.0,
        0.0,
        0.0,
        1.0,
    ]);
    for (i, axis) in ["x", "y", "z"].iter().enumerate() {
        m.0[12 + i] = f32_value(&value["position"][*axis])?;
    }
    Ok(m)
}
fn transform(matrix: &Matrix) -> Result<Value> {
    let mut m = matrix.0;
    let mut scale = [0.0f32; 3];
    for row in 0..3 {
        scale[row] = (m[row * 4].powi(2) + m[row * 4 + 1].powi(2) + m[row * 4 + 2].powi(2)).sqrt();
        if scale[row] <= f32::EPSILON || !scale[row].is_finite() {
            return Err("The transform cannot be decomposed.".into());
        }
    }
    if determinant(&m) < 0.0 {
        let index = (0..3)
            .max_by(|a, b| scale[*a].total_cmp(&scale[*b]))
            .unwrap();
        scale[index] = -scale[index];
    }
    for row in 0..3 {
        for col in 0..3 {
            m[row * 4 + col] /= scale[row];
        }
    }
    if !rigid(&Matrix(m)) {
        return Err("The transform contains shear and cannot be decomposed.".into());
    }
    let trace = m[0] + m[5] + m[10];
    let (x, y, z, w) = if trace > 0.0 {
        let s = (trace + 1.0).sqrt() * 2.0;
        (
            (m[6] - m[9]) / s,
            (m[8] - m[2]) / s,
            (m[1] - m[4]) / s,
            s / 4.0,
        )
    } else if m[0] > m[5] && m[0] > m[10] {
        let s = (1.0 + m[0] - m[5] - m[10]).sqrt() * 2.0;
        (
            s / 4.0,
            (m[1] + m[4]) / s,
            (m[2] + m[8]) / s,
            (m[6] - m[9]) / s,
        )
    } else if m[5] > m[10] {
        let s = (1.0 + m[5] - m[0] - m[10]).sqrt() * 2.0;
        (
            (m[1] + m[4]) / s,
            s / 4.0,
            (m[6] + m[9]) / s,
            (m[8] - m[2]) / s,
        )
    } else {
        let s = (1.0 + m[10] - m[0] - m[5]).sqrt() * 2.0;
        (
            (m[2] + m[8]) / s,
            (m[6] + m[9]) / s,
            s / 4.0,
            (m[1] - m[4]) / s,
        )
    };
    let norm = (x * x + y * y + z * z + w * w).sqrt();
    let (x, y, z, w) = (x / norm, y / norm, z / norm, w / norm);
    let pitch = (2.0 * (w * x - y * z)).clamp(-1.0, 1.0).asin();
    let yaw = (2.0 * (w * y + x * z)).atan2(1.0 - 2.0 * (x * x + y * y));
    let roll = (2.0 * (w * z + x * y)).atan2(1.0 - 2.0 * (x * x + z * z));
    if rigid(matrix) {
        scale = [1.0; 3];
    }
    Ok(
        json!({"position":{"x":matrix.0[12],"y":matrix.0[13],"z":matrix.0[14]},"rotation":{"yaw":yaw,"pitch":pitch,"roll":roll},"scale":{"x":scale[0],"y":scale[1],"z":scale[2]}}),
    )
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::cell::RefCell;
    use std::sync::atomic::{AtomicUsize, Ordering};
    struct Memory(Vec<u64>);
    impl Memory {
        fn new() -> Self {
            Self(vec![0; 0x10000 / 8])
        }
        fn at(&self, n: usize) -> usize {
            self.0.as_ptr() as usize + n
        }
        fn put<T: Copy>(&mut self, n: usize, v: T) {
            assert!(n + std::mem::size_of::<T>() <= self.0.len() * 8);
            unsafe {
                std::ptr::write_unaligned(self.at(n) as *mut T, v);
            }
        }
    }
    static WRITES: AtomicUsize = AtomicUsize::new(0);
    static PINS: AtomicUsize = AtomicUsize::new(0);
    extern "C" fn setter(reference: usize, id: u32, value: *const NativeValue, _: u8) -> u8 {
        if id != 42 {
            return 0;
        }
        unsafe {
            let data = (*value).data.cast::<i32>();
            std::ptr::write_unaligned((reference + 0x100) as *mut i32, *data);
        }
        WRITES.fetch_add(1, Ordering::SeqCst);
        1
    }
    extern "C" fn pin(_: usize, _: u32, _: *const NativeValue) {
        PINS.fetch_add(1, Ordering::SeqCst);
    }
    fn fixture(memory: &Memory) -> Glacier {
        Glacier {
            image: Image {
                base: 0,
                size: usize::MAX,
                fixture: true,
            },
            hash: HASH.into(),
            nonce: 123,
            manager: memory.at(0),
            players: memory.at(0x2000),
            setter: setter as *const () as usize,
            camera: 0,
            update_matrix: 0,
            spatial_thunk: 0,
            spatial_impl: 0,
            allocate: 0,
            destroy: 0,
            signal_input: pin as *const () as usize,
            signal_output: pin as *const () as usize,
            invoker: 0x123456,
            void_type: 0,
            queue: Queue::default(),
            scene: Mutex::new(Scene::default()),
        }
    }
    fn job(request: Value) -> Job {
        Job::new(
            request,
            Arc::new(Cancellation::new(
                studio_target_common::now_ticks() + 100_000_000,
            )),
        )
    }
    #[test]
    fn glacier_owned_reflection_writes_paging_scene_and_no_payload_dispatch() {
        let mut memory = Memory::new();
        let at = |n| memory.at(n);
        let (context, reference, entity_type, array_info, item, info, type_id, metadata, record) = (
            at(0x1000),
            at(0x200),
            at(0x400),
            at(0x600),
            at(0x700),
            at(0x800),
            at(0x900),
            at(0xa00),
            at(0x2200),
        );
        memory.put(8, context);
        memory.put(0x1000 + 0xd8, reference);
        memory.put(0x1000 + 0x178, 8i32);
        memory.put(0x200, entity_type);
        memory.put(0x300, 100i32);
        memory.put(0x400 + 8, array_info);
        memory.put(0x400 + 0x58, 9u64);
        memory.put(0x600, [item, item + 40, 0usize]);
        memory.put(0x700, info);
        memory.put(0x708, 0x100i64);
        memory.put(0x710, 42u32);
        memory.put(0x800, type_id);
        memory.put(0x900 + 8, metadata);
        memory.put(0xa00 + 8, 4u16);
        memory.put(0xa00 + 16, c"int32".as_ptr() as usize);
        memory.put(0x2390, [memory.at(0x2100), memory.at(0x2108), 0usize]);
        memory.put(0x2100, record);
        memory.put(0x2200 + 0xa8, reference);
        memory.put(
            0x28,
            [1u64, 1, memory.at(0xb00) as u64, memory.at(0xc00) as u64],
        );
        memory.put(0xb00, 0u32);
        memory.put(0xc00, u32::MAX);
        memory.put(0xc08, 9u64);
        memory.put(0xc10, reference);
        let engine = fixture(&memory);
        let mut scene = Scene::default();
        let request = |op: &str| json!({"operation":op,"expectedModule":"HITMAN3.exe","expectedSha256":HASH,"entity":{"kind":"Player"},"property":"~0000002a","value":731});
        let result = engine
            .run(&job(request("SetProperty")), &mut scene)
            .unwrap()
            .unwrap();
        assert_eq!(result["entity"]["properties"]["~0000002a"]["data"], 731);
        assert_eq!(mem::read::<i32>(reference + 0x100).unwrap(), 731);
        assert_eq!(WRITES.load(Ordering::SeqCst), 1);
        engine
            .run(&job(request("SetProperty")), &mut scene)
            .unwrap();
        assert_eq!(WRITES.load(Ordering::SeqCst), 1);
        memory.put(0x810, 2u32);
        assert!(
            engine
                .run(&job(request("SetProperty")), &mut scene)
                .is_err()
        );
        memory.put(0x810, 0u32);
        let page = engine
            .run(&job(request("ListEntities")), &mut scene)
            .unwrap()
            .unwrap();
        assert_eq!(page["total"], 1);
        assert_eq!(page["entities"][0]["id"], "0000000000000009");
        let old_generation = scene.generation.clone();
        memory.put(0x1060, 1u64);
        engine.require_scene(&mut scene).unwrap();
        assert_ne!(scene.generation, old_generation);
        assert!(engine.resolve(&json!({"kind":"Entity","source":"native","id":"0000000000000009","sceneGeneration":old_generation}),&scene).is_err());
        memory.put(0x438, memory.at(0xd00));
        memory.put(0xd00, [memory.at(0xe00), memory.at(0xe28), 0usize]);
        memory.put(0xe00, 0i64);
        memory.put(0xe08, memory.at(0xf00));
        memory.put(0xe20, 7u32);
        memory.put(0xf00, engine.invoker);
        memory.put(0xf08, pin as *const () as usize);
        let mut signal = request("SignalInput");
        signal["property"] = json!("~00000007");
        signal["value"] = Value::Null;
        let result = engine
            .run(&job(signal.clone()), &mut scene)
            .unwrap()
            .unwrap();
        assert_eq!(result["dispatchCompleted"], true);
        assert_eq!(result["confirmed"], false);
        assert_eq!(PINS.load(Ordering::SeqCst), 1);
        signal["value"] = json!(1);
        assert!(engine.run(&job(signal), &mut scene).is_err());
        assert_eq!(PINS.load(Ordering::SeqCst), 1);
        memory.put(0x20c, 8u32);
        assert!(engine.run(&job(request("GetEntity")), &mut scene).is_err());
    }
    thread_local! {static STRINGS:RefCell<Vec<Box<[u8]>>>=const{RefCell::new(Vec::new())};static DESTROYS:Cell<usize>=const{Cell::new(0)};}
    use std::cell::Cell;
    extern "C" fn allocate(text: *const u8, length: usize) -> usize {
        let mut bytes = vec![0u8; 17 + length].into_boxed_slice();
        bytes[..4].copy_from_slice(&((length + 1) as u32).to_le_bytes());
        bytes[4..8].copy_from_slice(&1i32.to_le_bytes());
        unsafe {
            bytes[16..16 + length].copy_from_slice(std::slice::from_raw_parts(text, length));
        }
        let pointer = bytes.as_ptr() as usize;
        STRINGS.with_borrow_mut(|all| all.push(bytes));
        pointer
    }
    extern "C" fn destroy(value: *mut NativeString) {
        unsafe {
            (*value).length = 0x80000000;
            (*value).characters = c"".as_ptr() as usize;
        }
        DESTROYS.set(DESTROYS.get() + 1);
    }
    #[test]
    fn engine_owned_strings_and_rigid_transform_math() {
        let memory = Memory::new();
        let mut engine = fixture(&memory);
        engine.allocate = allocate as *const () as usize;
        engine.destroy = destroy as *const () as usize;
        {
            let mut text = OwnedString::new(&engine);
            text.allocate("Rust café").unwrap();
            assert_eq!(string_data(text.value).unwrap(), "Rust café");
            text.release().unwrap();
            text.release().unwrap();
        }
        assert_eq!(DESTROYS.get(), 1);
        STRINGS.with_borrow_mut(Vec::clear);
        let value = json!({"position":{"x":1.0,"y":2.0,"z":3.0},"rotation":{"pitch":0.4,"yaw":0.7,"roll":-0.3},"scale":{"x":1.0,"y":1.0,"z":1.0}});
        let matrix = requested_transform(&value).unwrap();
        assert!(rigid(&matrix));
        let back = transform(&matrix).unwrap();
        assert!(same_matrix(&matrix, &requested_transform(&back).unwrap()));
        let mut scaled = value;
        scaled["scale"]["x"] = json!(2.0);
        assert!(requested_transform(&scaled).is_err());
        let mut mirrored = matrix;
        for c in 0..3 {
            mirrored.0[c] = -mirrored.0[c];
        }
        assert!(!rigid(&mirrored));
        assert!(transform(&mirrored).is_ok());
        assert_eq!(pin_id("test").unwrap(), 0xd87f7e0c);
        assert!(pin_id("~zzzzzzzz").is_err());
    }
}
