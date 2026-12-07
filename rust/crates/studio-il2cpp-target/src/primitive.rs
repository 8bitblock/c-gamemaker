//! Direct IL2CPP C API marshalling. Member/path/handle/lease policy lives in studio-managed-target.
use crate::api::{Api, ts_il2cpp_invoke};
use serde_json::{Value, json};
use std::{
    collections::{HashMap, HashSet},
    ffi::{CString, c_void},
};
use studio_runtime::{Broker, Result, RuntimeError};
use studio_target_common::windows as mem;
use windows_sys::Win32::System::{
    Diagnostics::Debug::WriteProcessMemory, Threading::GetCurrentProcess,
};
fn error(message: impl Into<String>) -> RuntimeError {
    RuntimeError::invalid(message)
}
fn read<T: mem::Pod>(address: usize) -> Result<T> {
    mem::read(address).map_err(error)
}
fn bytes(address: usize, len: usize) -> Result<Vec<u8>> {
    mem::read_bytes(address, len).map_err(error)
}
fn string(address: usize) -> Result<String> {
    mem::c_string(address, 4096, false).map_err(error)
}
fn write(address: usize, value: &[u8]) -> Result<()> {
    if address < 0x10000 || value.len() > 64 {
        return Err(error("IL2CPP value storage is outside its bounds."));
    }
    let mut actual = 0;
    if unsafe {
        WriteProcessMemory(
            GetCurrentProcess(),
            address as *mut c_void,
            value.as_ptr().cast(),
            value.len(),
            &mut actual,
        )
    } == 0
        || actual != value.len()
    {
        return Err(error("The IL2CPP value storage changed or is unavailable."));
    }
    Ok(())
}
#[repr(C, align(16))]
#[derive(Clone)]
struct Slot([u8; 64]);
#[derive(Clone)]
enum Storage {
    Reference(usize),
    Value { bytes: Slot, len: usize },
}
#[derive(Clone)]
struct Object {
    ty: usize,
    storage: Storage,
}
pub struct Primitive {
    pub api: Api,
    types: HashSet<usize>,
    fields: HashSet<usize>,
    methods: HashMap<usize, usize>,
    objects: HashMap<u64, Object>,
    next: u64,
    names: HashMap<usize, String>,
}
type CollectionStorage = (usize, usize, usize, usize, Option<(usize, usize)>);
impl Primitive {
    pub fn new(api: Api) -> Self {
        Self {
            api,
            types: HashSet::new(),
            fields: HashSet::new(),
            methods: HashMap::new(),
            objects: HashMap::new(),
            next: 0,
            names: HashMap::new(),
        }
    }
    fn register(&mut self, ty: usize) -> Result<usize> {
        if ty == 0 {
            return Err(error("The IL2CPP type is unavailable."));
        }
        self.types.insert(ty);
        Ok(ty)
    }
    fn known_type(&self, id: u64) -> Result<usize> {
        let id = id as usize;
        if self.types.contains(&id) {
            Ok(id)
        } else {
            Err(error("Unknown IL2CPP metadata identity."))
        }
    }
    fn class(&self, ty: usize) -> Result<usize> {
        let class = unsafe { (self.api.class_from_type)(ty) };
        if class == 0 {
            return Err(error("The IL2CPP class is unavailable."));
        }
        Ok(class)
    }
    fn class_name(&self, class: usize) -> Result<String> {
        let mut current = class;
        let mut names = Vec::new();
        let mut seen = HashSet::new();
        for _ in 0..32 {
            if current == 0 || !seen.insert(current) {
                return Err(error("Invalid nested IL2CPP declaring type."));
            }
            names.push(string(unsafe { (self.api.class_get_name)(current) })?);
            let parent = unsafe { (self.api.class_get_declaring_type)(current) };
            if parent == 0 {
                let space = string(unsafe { (self.api.class_get_namespace)(current) })?;
                names.reverse();
                let name = names.join("+");
                return Ok(if space.is_empty() {
                    name
                } else {
                    format!("{space}.{name}")
                });
            }
            current = parent;
        }
        Err(error("Nested IL2CPP type exceeds its depth bound."))
    }
    fn generic_args(&mut self, ty: usize) -> Result<Vec<usize>> {
        let generic = read::<usize>(ty)?;
        let instance = read::<usize>(generic + 8)?;
        let count = read::<u32>(instance)? as usize;
        let arguments = read::<usize>(instance + 8)?;
        if count == 0 || count > 16 || arguments == 0 {
            return Err(error("The generic IL2CPP type layout is unsupported."));
        }
        let mut result = Vec::new();
        for i in 0..count {
            let ty = read(arguments + i * 8)?;
            result.push(self.register(ty)?);
        }
        Ok(result)
    }
    fn name(&mut self, ty: usize, depth: usize) -> Result<String> {
        if let Some(name) = self.names.get(&ty) {
            return Ok(name.clone());
        }
        if depth > 16 {
            return Err(error("The IL2CPP type nesting exceeds its bound."));
        }
        let kind = unsafe { (self.api.type_get_type)(ty) };
        let name = match kind {
            1 => "System.Void",
            2 => "System.Boolean",
            3 => "System.Char",
            4 => "System.SByte",
            5 => "System.Byte",
            6 => "System.Int16",
            7 => "System.UInt16",
            8 => "System.Int32",
            9 => "System.UInt32",
            10 => "System.Int64",
            11 => "System.UInt64",
            12 => "System.Single",
            13 => "System.Double",
            14 => "System.String",
            24 => "System.IntPtr",
            25 => "System.UIntPtr",
            28 => "System.Object",
            22 => "System.TypedReference",
            _ => "",
        };
        let mut name = if !name.is_empty() {
            name.into()
        } else {
            match kind {
                20 | 29 => {
                    let class = self.class(ty)?;
                    let element = unsafe { (self.api.class_get_element_class)(class) };
                    let ty = unsafe { (self.api.class_get_type)(element) };
                    self.register(ty)?;
                    format!("{}[]", self.name(ty, depth + 1)?)
                }
                15 => format!("{}*", self.name(read(ty)?, depth + 1)?),
                21 => {
                    let class = self.class(ty)?;
                    let args = self.generic_args(ty)?;
                    let names = args
                        .into_iter()
                        .map(|ty| self.name(ty, depth + 1))
                        .collect::<Result<Vec<_>>>()?;
                    format!("{}<{}>", self.class_name(class)?, names.join(","))
                }
                19 | 30 => {
                    let address = unsafe { (self.api.type_get_name)(ty) };
                    let name = string(address);
                    if address != 0 {
                        unsafe {
                            (self.api.free)(address);
                        }
                    }
                    name?
                }
                _ => self.class_name(self.class(ty)?)?,
            }
        };
        if unsafe { (self.api.type_is_byref)(ty) } {
            name.push('&');
        }
        self.names.insert(ty, name.clone());
        Ok(name)
    }
    fn summary(&mut self, ty: usize) -> Result<Value> {
        self.register(ty)?;
        let name = self.name(ty, 0)?;
        Ok(
            json!({"id":ty,"name":name,"isByRef":unsafe{(self.api.type_is_byref)(ty)},"isPointer":matches!(unsafe{(self.api.type_get_type)(ty)},15|27),"isTask":name.starts_with("System.Threading.Tasks."),"isEnumerator":name=="System.Collections.IEnumerator","isDelegate":name=="System.Delegate"||name=="System.MulticastDelegate"}),
        )
    }
    fn find(&mut self, module: &str, name: &str) -> Result<Value> {
        let domain = unsafe { (self.api.domain_get)() };
        if domain == 0 {
            return Err(error("The IL2CPP domain is unavailable."));
        }
        let mut count = 0;
        let assemblies = unsafe { (self.api.domain_get_assemblies)(domain, &mut count) };
        if count > 4096 || assemblies == 0 {
            return Err(error("The IL2CPP image inventory exceeds its bound."));
        }
        let stem = |name: &str| {
            name.strip_suffix(".dll")
                .or_else(|| name.strip_suffix(".exe"))
                .unwrap_or(name)
                .to_ascii_lowercase()
        };
        let mut found = Vec::new();
        for index in 0..count {
            let assembly = read::<usize>(assemblies + index * 8)?;
            let image = unsafe { (self.api.assembly_get_image)(assembly) };
            if image == 0
                || stem(&string(unsafe { (self.api.image_get_name)(image) })?) != stem(module)
            {
                continue;
            }
            let mut parts = name.split('+');
            let outer = parts.next().unwrap_or("");
            let (space, name) = outer.rsplit_once('.').unwrap_or(("", outer));
            let (space, name) = (
                CString::new(space).map_err(|_| error("Invalid namespace"))?,
                CString::new(name).map_err(|_| error("Invalid type name"))?,
            );
            let mut class = unsafe {
                (self.api.class_from_name)(image, space.as_ptr().cast(), name.as_ptr().cast())
            };
            for name in parts {
                if class == 0 {
                    break;
                }
                let mut iterator = 0;
                let mut nested = 0;
                for _ in 0..8192 {
                    let candidate =
                        unsafe { (self.api.class_get_nested_types)(class, &mut iterator) };
                    if candidate == 0 {
                        break;
                    }
                    if string(unsafe { (self.api.class_get_name)(candidate) })? == name {
                        if nested != 0 {
                            return Err(error("The nested type is ambiguous."));
                        }
                        nested = candidate;
                    }
                }
                class = nested;
            }
            if class != 0 {
                let ty = unsafe { (self.api.class_get_type)(class) };
                found.push(self.summary(ty)?);
            }
        }
        Ok(json!(found))
    }
    fn info(&mut self, ty: usize) -> Result<Value> {
        let class = self.class(ty)?;
        let mut result = self.summary(ty)?;
        let kind = unsafe { (self.api.type_get_type)(ty) };
        let is_enum = unsafe { (self.api.class_is_enum)(class) };
        let enum_type = if is_enum {
            self.summary(unsafe { (self.api.class_enum_basetype)(class) })?
        } else {
            Value::Null
        };
        let mut fields = Vec::new();
        let mut iterator = 0;
        for _ in 0..8192 {
            let field = unsafe { (self.api.class_get_fields)(class, &mut iterator) };
            if field == 0 {
                break;
            }
            let flags = unsafe { (self.api.field_get_flags)(field) };
            self.fields.insert(field);
            let type_info = self.summary(unsafe { (self.api.field_get_type)(field) })?;
            fields.push(json!({"kind":"field","id":field,"name":string(unsafe{(self.api.field_get_name)(field)})?,"type":type_info,"declaringType":ty,"isStatic":flags&16!=0,"isReadOnly":flags&32!=0,"isLiteral":flags&64!=0,"isThreadStatic":unsafe{(self.api.field_get_offset)(field)}==usize::MAX,"isPublic":flags&7==6,"token":0}));
        }
        let mut methods = Vec::new();
        let mut iterator = 0;
        for _ in 0..8192 {
            let method = unsafe { (self.api.class_get_methods)(class, &mut iterator) };
            if method == 0 {
                break;
            }
            let mut implementation = 0;
            let flags = unsafe { (self.api.method_get_flags)(method, &mut implementation) };
            let count = unsafe { (self.api.method_get_param_count)(method) };
            if count > 128 {
                continue;
            }
            let mut parameters = Vec::new();
            for index in 0..count {
                let parameter = unsafe { (self.api.method_get_param)(method, index) };
                parameters.push(json!({"type":self.summary(parameter)?,"isOut":unsafe{(self.api.type_is_byref)(parameter)}}));
            }
            self.methods.insert(method, class);
            methods.push(json!({"id":method,"name":string(unsafe{(self.api.method_get_name)(method)})?,"declaringType":ty,"isStatic":flags&16!=0,"isGeneric":unsafe{(self.api.method_is_generic)(method)},"isAbstract":flags&0x400!=0,"hasBody":read::<usize>(method).is_ok_and(|p|p!=0),"async":false,"token":0,"returnType":self.summary(unsafe{(self.api.method_get_return_type)(method)})?,"parameters":parameters}));
        }
        let rank = unsafe { (self.api.class_get_rank)(class) };
        let element = if rank > 0 {
            let element = unsafe { (self.api.class_get_element_class)(class) };
            self.register(unsafe { (self.api.class_get_type)(element) })?
        } else {
            0
        };
        let arguments = if kind == 21 {
            self.generic_args(ty)?
        } else {
            Vec::new()
        };
        let generic = if kind == 21 {
            self.class_name(class)?
        } else {
            String::new()
        };
        let object = result.as_object_mut().unwrap();
        object.extend(json!({"isValueType":unsafe{(self.api.class_is_valuetype)(class)},"isEnum":is_enum,"enumType":enum_type,"isPrimitive":(2..=13).contains(&kind),"isArray":rank>0,"rank":rank,"elementType":element,"genericDefinition":generic,"genericArguments":arguments,"baseNames":[],"fields":fields,"methods":methods,"properties":[]}).as_object().unwrap().clone());
        Ok(result)
    }
    fn reference(&self, ty: usize) -> Result<bool> {
        Ok(match unsafe { (self.api.type_get_type)(ty) } {
            14 | 18 | 20 | 28 | 29 => true,
            21 => !unsafe { (self.api.class_is_valuetype)(self.class(ty)?) },
            _ => false,
        })
    }
    fn size(&self, ty: usize) -> Result<usize> {
        let kind = unsafe { (self.api.type_get_type)(ty) };
        let size = match kind {
            2 | 4 | 5 => 1,
            3 | 6 | 7 => 2,
            8 | 9 | 12 => 4,
            10 | 11 | 13 | 24 | 25 => 8,
            _ => {
                let mut align = 0;
                let class = self.class(ty)?;
                let size = unsafe { (self.api.class_value_size)(class, &mut align) };
                if size <= 0 {
                    return Err(error("The IL2CPP value layout is unavailable."));
                }
                size as usize
            }
        };
        if size > 64 {
            return Err(error("The IL2CPP value exceeds the 64-byte ABI bound."));
        }
        Ok(size)
    }
    fn object(&self, id: u64) -> Result<&Object> {
        self.objects
            .get(&id)
            .ok_or_else(|| error("The IL2CPP object root is unavailable."))
    }
    fn pointer(&self, id: u64) -> Result<usize> {
        if id == 0 {
            return Ok(0);
        }
        match self.object(id)?.storage {
            Storage::Reference(handle) => {
                let pointer = unsafe { (self.api.gchandle_get_target)(handle) };
                if pointer == 0 {
                    return Err(error("The IL2CPP object was released."));
                }
                Ok(pointer)
            }
            _ => Err(error("This primitive requires an object reference.")),
        }
    }
    fn store(&mut self, object: Object) -> Result<Value> {
        if self.objects.len() >= 16384 {
            return Err(error("The IL2CPP temporary root table exceeded its bound."));
        }
        self.next = self
            .next
            .checked_add(1)
            .ok_or_else(|| error("IL2CPP object IDs exhausted"))?;
        let id = self.next;
        let ty = object.ty;
        self.objects.insert(id, object);
        Ok(json!({"id":id,"typeId":ty}))
    }
    fn root(&mut self, pointer: usize) -> Result<Value> {
        if pointer == 0 {
            return Ok(Value::Null);
        }
        let class = unsafe { (self.api.object_get_class)(pointer) };
        let ty = self.register(unsafe { (self.api.class_get_type)(class) })?;
        if !self.reference(ty)? {
            let value = unsafe { (self.api.object_unbox)(pointer) };
            return self.load(value, ty);
        }
        let handle = unsafe { (self.api.gchandle_new)(pointer, false) };
        if handle == 0 {
            return Err(error("IL2CPP could not root the returned object."));
        }
        self.store(Object {
            ty,
            storage: Storage::Reference(handle),
        })
    }
    fn load(&mut self, address: usize, ty: usize) -> Result<Value> {
        if self.reference(ty)? {
            return self.root(read(address)?);
        }
        let len = self.size(ty)?;
        let mut slot = Slot([0; 64]);
        slot.0[..len].copy_from_slice(&bytes(address, len)?);
        self.store(Object {
            ty,
            storage: Storage::Value { bytes: slot, len },
        })
    }
    fn field(&self, id: usize) -> Result<(usize, usize, i32, usize)> {
        if !self.fields.contains(&id) {
            return Err(error("Unknown IL2CPP field identity."));
        }
        let offset = unsafe { (self.api.field_get_offset)(id) };
        if offset > 16 * 1024 * 1024 {
            return Err(error(
                "IL2CPP field storage is unavailable or thread-local.",
            ));
        }
        Ok((
            unsafe { (self.api.field_get_parent)(id) },
            unsafe { (self.api.field_get_type)(id) },
            unsafe { (self.api.field_get_flags)(id) },
            offset,
        ))
    }
    fn field_get(&mut self, field: usize, target: u64) -> Result<Value> {
        let (owner, ty, flags, offset) = self.field(field)?;
        if flags & 16 != 0 {
            unsafe {
                (self.api.runtime_class_init)(owner);
            }
            let storage = unsafe { (self.api.class_get_static_field_data)(owner) };
            if storage == 0 {
                return Err(error("IL2CPP static storage is unavailable."));
            }
            return self.load(
                storage
                    .checked_add(offset)
                    .ok_or_else(|| error("Field address overflow"))?,
                ty,
            );
        }
        let object = self.object(target)?.clone();
        match object.storage {
            Storage::Reference(_) => {
                let pointer = self.pointer(target)?;
                self.load(pointer + offset, ty)
            }
            Storage::Value { bytes, len } => {
                let header = unsafe { (self.api.object_header_size)() } as usize;
                let offset = offset
                    .checked_sub(header)
                    .ok_or_else(|| error("Invalid value field offset"))?;
                let size = self.size(ty)?;
                if offset + size > len {
                    return Err(error("The value field exceeds its declared layout."));
                }
                self.load(bytes.0[offset..].as_ptr() as usize, ty)
            }
        }
    }
    fn write_value(&self, owner: usize, address: usize, ty: usize, value: u64) -> Result<()> {
        if self.reference(ty)? {
            let pointer = self.pointer(value)?;
            unsafe {
                (self.api.gc_wbarrier_set_field)(owner, address, pointer);
            }
            return Ok(());
        }
        let object = self.object(value)?;
        let Storage::Value { bytes, len } = &object.storage else {
            return Err(error("The value does not have native scalar storage."));
        };
        if *len != self.size(ty)? {
            return Err(error("The value size changed."));
        }
        write(address, &bytes.0[..*len])
    }
    fn field_set(&mut self, field: usize, target: u64, value: u64) -> Result<Value> {
        let (owner, ty, flags, offset) = self.field(field)?;
        if flags & (32 | 64) != 0 {
            return Err(error("The IL2CPP field is immutable."));
        }
        let pointer = if flags & 16 != 0 {
            unsafe {
                (self.api.runtime_class_init)(owner);
            }
            unsafe { (self.api.class_get_static_field_data)(owner) }
        } else {
            self.pointer(target)?
        };
        if pointer == 0 {
            return Err(error("IL2CPP field storage is unavailable."));
        }
        self.write_value(
            if flags & 16 == 0 { pointer } else { 0 },
            pointer + offset,
            ty,
            value,
        )?;
        Ok(Value::Null)
    }
    fn primitive_kind(&self, ty: usize) -> Result<i32> {
        let class = self.class(ty)?;
        Ok(if unsafe { (self.api.class_is_enum)(class) } {
            unsafe { (self.api.type_get_type)((self.api.class_enum_basetype)(class)) }
        } else {
            unsafe { (self.api.type_get_type)(ty) }
        })
    }
    fn scalar(&self, id: u64) -> Result<String> {
        let object = self.object(id)?;
        if unsafe { (self.api.type_get_type)(object.ty) } == 14 {
            let pointer = self.pointer(id)?;
            let len = unsafe { (self.api.string_length)(pointer) };
            if !(0..=4096).contains(&len) {
                return Err(error("The string exceeds 4096 characters."));
            }
            let data = bytes(
                unsafe { (self.api.string_chars)(pointer) },
                len as usize * 2,
            )?;
            let units = data
                .chunks_exact(2)
                .map(|pair| u16::from_le_bytes(pair.try_into().unwrap()))
                .collect::<Vec<_>>();
            return Ok(String::from_utf16_lossy(&units));
        }
        let Storage::Value { bytes, .. } = &object.storage else {
            return Err(error("The IL2CPP object is not a scalar."));
        };
        macro_rules! n {
            ($ty:ty,$n:expr) => {
                <$ty>::from_le_bytes(bytes.0[..$n].try_into().unwrap()).to_string()
            };
        }
        Ok(match self.primitive_kind(object.ty)? {
            2 => (bytes.0[0] != 0).to_string(),
            4 => (bytes.0[0] as i8).to_string(),
            5 => bytes.0[0].to_string(),
            6 => n!(i16, 2),
            7 => n!(u16, 2),
            8 => n!(i32, 4),
            9 => n!(u32, 4),
            10 => n!(i64, 8),
            11 => n!(u64, 8),
            12 => n!(f32, 4),
            13 => n!(f64, 8),
            _ => return Err(error("The IL2CPP value is not a supported scalar.")),
        })
    }
    fn create_scalar(&mut self, ty: usize, text: &str) -> Result<Value> {
        if unsafe { (self.api.type_get_type)(ty) } == 14 {
            let units = text.encode_utf16().collect::<Vec<_>>();
            if units.len() > 4096 {
                return Err(error("String argument exceeds its bound."));
            }
            let pointer =
                unsafe { (self.api.string_new_utf16)(units.as_ptr(), units.len() as i32) };
            if pointer == 0 {
                return Err(error("The IL2CPP string allocation failed."));
            }
            return self.root(pointer);
        }
        let mut slot = Slot([0; 64]);
        let len = self.size(ty)?;
        macro_rules! store {
            ($ty:ty) => {{
                let value = text
                    .parse::<$ty>()
                    .map_err(|_| error("Invalid scalar argument"))?;
                let bytes = value.to_le_bytes();
                slot.0[..bytes.len()].copy_from_slice(&bytes);
            }};
        }
        match self.primitive_kind(ty)? {
            2 => slot.0[0] = u8::from(text.parse::<bool>().map_err(|_| error("Invalid Boolean"))?),
            4 => store!(i8),
            5 => store!(u8),
            6 => store!(i16),
            7 => store!(u16),
            8 => store!(i32),
            9 => store!(u32),
            10 => store!(i64),
            11 => store!(u64),
            12 => store!(f32),
            13 => store!(f64),
            _ => return Err(error("Unsupported IL2CPP scalar argument.")),
        }
        self.store(Object {
            ty,
            storage: Storage::Value { bytes: slot, len },
        })
    }
    fn create_struct(&mut self, ty: usize, fields: &[Value]) -> Result<Value> {
        let mut slot = Slot([0; 64]);
        let len = self.size(ty)?;
        let header = usize::try_from(unsafe { (self.api.object_header_size)() })
            .map_err(|_| error("Invalid object header"))?;
        for field in fields {
            let id = field["field"]
                .as_u64()
                .ok_or_else(|| error("Missing field identity"))? as usize;
            let (owner, field_type, flags, offset) = self.field(id)?;
            if owner != self.class(ty)? || flags & 16 != 0 || self.reference(field_type)? {
                return Err(error("Invalid native value field."));
            }
            let offset = offset
                .checked_sub(header)
                .ok_or_else(|| error("Invalid value field offset"))?;
            let object = self.object(field["value"].as_u64().unwrap_or(0))?;
            let Storage::Value { bytes, len: part } = &object.storage else {
                return Err(error("A value field has no scalar data."));
            };
            if offset + part > len || *part != self.size(field_type)? {
                return Err(error("A value field exceeds its layout."));
            }
            slot.0[offset..offset + part].copy_from_slice(&bytes.0[..*part]);
        }
        self.store(Object {
            ty,
            storage: Storage::Value { bytes: slot, len },
        })
    }
    fn method(&mut self, id: usize, target: u64, arguments: &[Value]) -> Result<Value> {
        let owner = *self
            .methods
            .get(&id)
            .ok_or_else(|| error("Unknown IL2CPP method identity"))?;
        let mut impl_flags = 0;
        let flags = unsafe { (self.api.method_get_flags)(id, &mut impl_flags) };
        if flags & 16 == 0 && unsafe { (self.api.class_is_valuetype)(owner) } {
            return Err(RuntimeError::new(
                "notSupported",
                "Value-type instance calls are not supported by this IL2CPP ABI.",
            ));
        }
        let target = if flags & 16 != 0 {
            0
        } else {
            self.pointer(target)?
        };
        let method = if target != 0 && flags & 64 != 0 {
            unsafe { (self.api.object_get_virtual_method)(target, id) }
        } else {
            id
        };
        if method == 0 || read::<usize>(method)? == 0 {
            return Err(error("The method has no compiled body in the target."));
        }
        let count = unsafe { (self.api.method_get_param_count)(id) } as usize;
        if count != arguments.len() || count > 16 {
            return Err(error("IL2CPP method argument count changed."));
        }
        let mut stores = Vec::new();
        let mut pointers = Vec::new();
        for (index, arg) in arguments.iter().enumerate() {
            let ty = unsafe { (self.api.method_get_param)(id, index as u32) };
            let id = arg.as_u64().unwrap_or(0);
            if self.reference(ty)? {
                stores.push(None);
                pointers.push(self.pointer(id)?);
            } else {
                let object = self.object(id)?.clone();
                let Storage::Value { bytes, len } = object.storage else {
                    return Err(error("Method argument has no native value storage."));
                };
                if len != self.size(ty)? {
                    return Err(error("The method argument layout changed."));
                }
                stores.push(Some(bytes));
                pointers.push(0);
            }
        }
        for (i, slot) in stores.iter_mut().enumerate() {
            if let Some(slot) = slot {
                pointers[i] = slot.0.as_mut_ptr() as usize;
            }
        }
        let (mut exception, mut returned) = (0, 0);
        if unsafe {
            ts_il2cpp_invoke(
                self.api.runtime_invoke as *const () as usize,
                method,
                target,
                pointers.as_mut_ptr(),
                &mut exception,
                &mut returned,
            )
        } == 0
        {
            return Err(RuntimeError::new("invocation", "The game method faulted."));
        }
        if exception != 0 {
            let mut buffer = [0u8; 4096];
            unsafe {
                (self.api.format_exception)(exception, buffer.as_mut_ptr(), buffer.len() as i32);
            }
            let len = buffer.iter().position(|b| *b == 0).unwrap_or(buffer.len());
            return Err(RuntimeError::new(
                "invocation",
                String::from_utf8_lossy(&buffer[..len]).to_string(),
            ));
        }
        let ty = unsafe { (self.api.method_get_return_type)(id) };
        if unsafe { (self.api.type_get_type)(ty) } == 1 {
            return Ok(Value::Null);
        }
        if !self.reference(ty)? && returned == 0 {
            return Err(error("The method returned no value."));
        }
        self.root(returned)
    }
    fn instance_field(&self, class: usize, name: &str) -> Result<usize> {
        let mut iterator = 0;
        for _ in 0..8192 {
            let field = unsafe { (self.api.class_get_fields)(class, &mut iterator) };
            if field == 0 {
                break;
            }
            if unsafe { (self.api.field_get_flags)(field) } & 16 == 0
                && string(unsafe { (self.api.field_get_name)(field) })? == name
            {
                return Ok(field);
            }
        }
        Err(error(format!(
            "The collection storage field {name} is unavailable."
        )))
    }
    fn collection(&mut self, target: u64, mode: &str) -> Result<CollectionStorage> {
        let pointer = self.pointer(target)?;
        let class = unsafe { (self.api.object_get_class)(pointer) };
        let (array, count, list) = if mode == "list" {
            let items = self.instance_field(class, "_items")?;
            let size = self.instance_field(class, "_size")?;
            let version = self.instance_field(class, "_version").ok();
            let array = read::<usize>(pointer + unsafe { (self.api.field_get_offset)(items) })?;
            let count = read::<i32>(pointer + unsafe { (self.api.field_get_offset)(size) })?;
            if array == 0 || count < 0 || count as u32 > unsafe { (self.api.array_length)(array) } {
                return Err(error("The List storage changed."));
            }
            (
                array,
                count as usize,
                version.map(|field| (pointer, unsafe { (self.api.field_get_offset)(field) })),
            )
        } else if mode == "array" {
            if unsafe { (self.api.class_get_rank)(class) } != 1 {
                return Err(error("Only one-dimensional arrays are supported."));
            }
            (
                pointer,
                unsafe { (self.api.array_length)(pointer) } as usize,
                None,
            )
        } else {
            return Err(error("Unknown IL2CPP collection mechanism."));
        };
        let class = unsafe { (self.api.object_get_class)(array) };
        let element = unsafe { (self.api.class_get_element_class)(class) };
        let ty = self.register(unsafe { (self.api.class_get_type)(element) })?;
        let stride = usize::try_from(unsafe { (self.api.array_element_size)(class) })
            .map_err(|_| error("Invalid array element size"))?;
        if stride == 0
            || stride > 64
            || stride
                != if self.reference(ty)? {
                    8
                } else {
                    self.size(ty)?
                }
        {
            return Err(error("The array element layout changed."));
        }
        Ok((array, count, ty, stride, list))
    }
    fn release(&mut self, keep: &HashSet<u64>) {
        let api = self.api;
        self.objects.retain(|id, value| {
            if keep.contains(id) {
                return true;
            }
            if let Storage::Reference(handle) = value.storage {
                unsafe {
                    (api.gchandle_free)(handle);
                }
            }
            false
        });
    }
}
impl Broker for Primitive {
    fn call(&mut self, request: Value) -> Result<Value> {
        let op = request["op"].as_str().unwrap_or("");
        let id = |name: &str| request[name].as_u64().unwrap_or(0);
        match op {
            "scope.begin" | "check" | "context" => Ok(Value::Null),
            "scope.end" => {
                let keep = request["keep"]
                    .as_array()
                    .ok_or_else(|| error("Invalid root retention set"))?
                    .iter()
                    .filter_map(Value::as_u64)
                    .collect();
                self.release(&keep);
                Ok(Value::Null)
            }
            "type.find" => self.find(
                request["module"].as_str().unwrap_or(""),
                request["name"].as_str().unwrap_or(""),
            ),
            "type.info" => self.info(self.known_type(id("type"))?),
            "type.isInstance" => {
                let ty = self.known_type(id("type"))?;
                let object = self.object(id("object"))?;
                Ok(json!(unsafe {
                    (self.api.class_is_assignable_from)(self.class(ty)?, self.class(object.ty)?)
                }))
            }
            "field.get" => self.field_get(id("field") as usize, id("target")),
            "field.set" => self.field_set(id("field") as usize, id("target"), id("value")),
            "method.invoke" => self.method(
                id("method") as usize,
                id("target"),
                request["arguments"]
                    .as_array()
                    .ok_or_else(|| error("Invalid method arguments"))?,
            ),
            "object.scalar" => self.scalar(id("object")).map(Value::String),
            "object.createScalar" => self.create_scalar(
                self.known_type(id("type"))?,
                request["text"].as_str().unwrap_or(""),
            ),
            "object.createStruct" => self.create_struct(
                self.known_type(id("type"))?,
                request["fields"]
                    .as_array()
                    .ok_or_else(|| error("Invalid value fields"))?,
            ),
            "object.equals" | "object.referenceEquals" => {
                let (left, right) = (id("left"), id("right"));
                if left == 0 || right == 0 {
                    return Ok(json!(left == right));
                }
                let (a, b) = (self.object(left)?, self.object(right)?);
                let equal = if a.ty != b.ty {
                    false
                } else {
                    match (&a.storage, &b.storage) {
                        (
                            Storage::Value { bytes: a, len: x },
                            Storage::Value { bytes: b, len: y },
                        ) => x == y && a.0[..*x] == b.0[..*y],
                        (Storage::Reference(_), Storage::Reference(_)) => {
                            if op == "object.equals"
                                && unsafe { (self.api.type_get_type)(a.ty) } == 14
                            {
                                self.scalar(left)? == self.scalar(right)?
                            } else {
                                self.pointer(left)? == self.pointer(right)?
                            }
                        }
                        _ => false,
                    }
                };
                Ok(json!(equal))
            }
            "collection.count" | "collection.get" | "collection.set" => {
                let (array, count, ty, stride, version) =
                    self.collection(id("target"), request["mode"].as_str().unwrap_or(""))?;
                if op == "collection.count" {
                    return Ok(json!(count));
                }
                let index =
                    usize::try_from(id("index")).map_err(|_| error("Invalid array index"))?;
                if index >= count {
                    return Err(error("Collection index exceeds its current bounds."));
                }
                let header = usize::try_from(unsafe { (self.api.array_object_header_size)() })
                    .map_err(|_| error("Invalid array header"))?;
                let address = array
                    .checked_add(header)
                    .and_then(|base| {
                        index
                            .checked_mul(stride)
                            .and_then(|offset| base.checked_add(offset))
                    })
                    .ok_or_else(|| error("Array address overflow"))?;
                if op == "collection.get" {
                    self.load(address, ty)
                } else {
                    self.write_value(array, address, ty, id("value"))?;
                    if let Some((list, offset)) = version {
                        let version = read::<i32>(list + offset)?.wrapping_add(1);
                        write(list + offset, &version.to_le_bytes())?;
                    }
                    Ok(Value::Null)
                }
            }
            "hook.remove" => Ok(Value::Null),
            "hook.register" => Err(RuntimeError::new(
                "notSupported",
                "After-method rules are unavailable in the attached IL2CPP runtime.",
            )),
            _ => Err(error(format!("Unknown IL2CPP primitive: {op}."))),
        }
    }
}
impl Drop for Primitive {
    fn drop(&mut self) {
        self.release(&HashSet::new());
    }
}
