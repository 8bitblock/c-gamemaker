use crate::{api::Api, primitive::Primitive};
use serde_json::{Value, json};
use std::cell::RefCell;
use studio_managed_target::ManagedTarget;
#[repr(C)]
struct Array {
    class: usize,
    monitor: usize,
    length: u64,
    values: [i32; 4],
}
#[repr(C)]
struct Boxed {
    class: usize,
    monitor: usize,
    value: i32,
}
#[repr(C)]
struct Statics {
    money: i32,
    padding: i32,
    array: usize,
}
#[allow(clippy::vec_box)] // IL2CPP mock objects must retain stable addresses across allocations.
struct Fixture {
    array: Box<Array>,
    statics: Box<Statics>,
    boxed: Vec<Box<Boxed>>,
    writes: usize,
    roots: usize,
}
thread_local! {static FIXTURE:RefCell<Fixture>=RefCell::new(Fixture::new());}
impl Fixture {
    fn new() -> Self {
        let array = Box::new(Array {
            class: 104,
            monitor: 0,
            length: 4,
            values: [10, 20, 30, 40],
        });
        let statics = Box::new(Statics {
            money: 100,
            padding: 0,
            array: (&*array as *const Array) as usize,
        });
        Self {
            array,
            statics,
            boxed: Vec::new(),
            writes: 0,
            roots: 0,
        }
    }
}
static ASSEMBLIES: [usize; 1] = [123];
static METHOD: [usize; 1] = [1];
unsafe extern "C" fn domain() -> usize {
    1
}
unsafe extern "C" fn assemblies(_: usize, count: *mut usize) -> usize {
    unsafe {
        *count = 1;
    }
    ASSEMBLIES.as_ptr() as usize
}
unsafe extern "C" fn image(_: usize) -> usize {
    1
}
unsafe extern "C" fn image_name(_: usize) -> usize {
    c"Fixture.dll".as_ptr() as usize
}
unsafe extern "C" fn find_class(_: usize, space: *const u8, name: *const u8) -> usize {
    let (space, name) = unsafe {
        (
            std::ffi::CStr::from_ptr(space.cast()).to_bytes(),
            std::ffi::CStr::from_ptr(name.cast()).to_bytes(),
        )
    };
    if space == b"Game" && name == b"Fixture" {
        102
    } else {
        0
    }
}
unsafe extern "C" fn class_name(class: usize) -> usize {
    match class {
        101 => c"Int32",
        102 => c"Fixture",
        103 => c"Void",
        104 => c"Int32[]",
        _ => c"?",
    }
    .as_ptr() as usize
}
unsafe extern "C" fn namespace(class: usize) -> usize {
    if class == 102 { c"Game" } else { c"System" }.as_ptr() as usize
}
unsafe extern "C" fn type_class(ty: usize) -> usize {
    ty + 100
}
unsafe extern "C" fn class_type(class: usize) -> usize {
    class - 100
}
unsafe extern "C" fn type_kind(ty: usize) -> i32 {
    match ty {
        1 => 8,
        2 => 18,
        3 => 1,
        4 => 29,
        _ => 0,
    }
}
unsafe extern "C" fn is_value(class: usize) -> bool {
    class == 101
}
unsafe extern "C" fn value_size(_: usize, _: *mut u32) -> i32 {
    4
}
unsafe extern "C" fn rank(class: usize) -> i32 {
    if class == 104 { 1 } else { 0 }
}
unsafe extern "C" fn element(_: usize) -> usize {
    101
}
unsafe extern "C" fn fields(class: usize, iterator: *mut usize) -> usize {
    if class != 102 {
        return 0;
    }
    let index = unsafe { *iterator };
    unsafe {
        *iterator = index + 1;
    }
    match index {
        0 => 1001,
        1 => 1002,
        _ => 0,
    }
}
unsafe extern "C" fn field_name(field: usize) -> usize {
    if field == 1001 { c"Money" } else { c"Items" }.as_ptr() as usize
}
unsafe extern "C" fn field_type(field: usize) -> usize {
    if field == 1001 { 1 } else { 4 }
}
unsafe extern "C" fn field_flags(_: usize) -> i32 {
    16 | 6
}
unsafe extern "C" fn field_owner(_: usize) -> usize {
    102
}
unsafe extern "C" fn field_offset(field: usize) -> usize {
    if field == 1001 { 0 } else { 8 }
}
unsafe extern "C" fn static_data(_: usize) -> usize {
    FIXTURE.with_borrow(|f| (&*f.statics as *const Statics) as usize)
}
unsafe extern "C" fn methods(class: usize, iterator: *mut usize) -> usize {
    if class != 102 || unsafe { *iterator } != 0 {
        return 0;
    }
    unsafe {
        *iterator = 1;
    }
    METHOD.as_ptr() as usize
}
unsafe extern "C" fn method_name(_: usize) -> usize {
    c"Add".as_ptr() as usize
}
unsafe extern "C" fn method_flags(_: usize, _: *mut u32) -> u32 {
    16
}
unsafe extern "C" fn param_count(_: usize) -> u32 {
    1
}
unsafe extern "C" fn param(_: usize, _: u32) -> usize {
    1
}
unsafe extern "C" fn result(_: usize) -> usize {
    1
}
unsafe extern "C" fn invoke(_: usize, _: usize, args: *mut usize, _: *mut usize) -> usize {
    let value = unsafe { *(*args as *const i32) };
    FIXTURE.with_borrow_mut(|f| {
        f.statics.money += value;
        f.writes += 1;
        let boxed = Box::new(Boxed {
            class: 101,
            monitor: 0,
            value: f.statics.money,
        });
        let pointer = (&*boxed as *const Boxed) as usize;
        f.boxed.push(boxed);
        pointer
    })
}
unsafe extern "C" fn object_class(pointer: usize) -> usize {
    unsafe { *(pointer as *const usize) }
}
unsafe extern "C" fn unbox(pointer: usize) -> usize {
    pointer + 16
}
unsafe extern "C" fn root(pointer: usize, _: bool) -> usize {
    FIXTURE.with_borrow_mut(|f| f.roots += 1);
    pointer
}
unsafe extern "C" fn root_target(pointer: usize) -> usize {
    pointer
}
unsafe extern "C" fn free_root(_: usize) {
    FIXTURE.with_borrow_mut(|f| f.roots -= 1);
}
unsafe extern "C" fn array_len(pointer: usize) -> u32 {
    unsafe { (*(pointer as *const Array)).length as u32 }
}
unsafe extern "C" fn array_header() -> i32 {
    24
}
unsafe extern "C" fn object_header() -> i32 {
    16
}
unsafe extern "C" fn array_size(_: usize) -> i32 {
    4
}
unsafe extern "C" fn assignable(a: usize, b: usize) -> bool {
    a == b
}
pub(crate) fn api() -> Api {
    let mut a = Api::fixture();
    a.domain_get = domain;
    a.thread_current = domain;
    a.domain_get_assemblies = assemblies;
    a.assembly_get_image = image;
    a.image_get_name = image_name;
    a.class_from_name = find_class;
    a.class_get_name = class_name;
    a.class_get_namespace = namespace;
    a.class_from_type = type_class;
    a.class_get_type = class_type;
    a.type_get_type = type_kind;
    a.class_is_valuetype = is_value;
    a.class_value_size = value_size;
    a.class_get_rank = rank;
    a.class_get_element_class = element;
    a.class_get_fields = fields;
    a.field_get_name = field_name;
    a.field_get_type = field_type;
    a.field_get_flags = field_flags;
    a.field_get_parent = field_owner;
    a.field_get_offset = field_offset;
    a.class_get_static_field_data = static_data;
    a.class_get_methods = methods;
    a.method_get_name = method_name;
    a.method_get_flags = method_flags;
    a.method_get_param_count = param_count;
    a.method_get_param = param;
    a.method_get_return_type = result;
    a.runtime_invoke = invoke;
    a.object_get_class = object_class;
    a.object_unbox = unbox;
    a.gchandle_new = root;
    a.gchandle_get_target = root_target;
    a.gchandle_free = free_root;
    a.array_length = array_len;
    a.array_object_header_size = array_header;
    a.object_header_size = object_header;
    a.array_element_size = array_size;
    a.class_is_assignable_from = assignable;
    a
}
pub(crate) fn member(name: &str, kind: &str, ty: &str, parameters: Value) -> Value {
    let mut value = json!({"module":"Fixture.dll","declaringType":"Game.Fixture","name":name,"kind":kind,"isStatic":true,"isReadOnly":false,"valueType":ty,"parameterTypes":parameters,"metadataToken":0});
    value["id"] = json!(studio_runtime::runtime_catalog::member_id(&value).unwrap());
    value
}
#[test]
fn actual_il2cpp_primitives_execute_rust_policy_on_owned_storage() {
    FIXTURE.with_borrow_mut(|f| *f = Fixture::new());
    let money = member("Money", "Field", "System.Int32", json!([]));
    let items = member("Items", "Field", "System.Int32[]", json!([]));
    let method = member("Add", "Method", "System.Int32", json!(["System.Int32"]));
    let mut catalog = json!({"protocol":1,"runtime":"UnityIl2Cpp","modules":[{"relativePath":"GameAssembly.dll","sha256":"A".repeat(64)}],"members":[money.clone(),items.clone(),method.clone()]});
    catalog["bindingId"] = json!(studio_runtime::runtime_catalog::binding_id(&catalog).unwrap());
    let target = ManagedTarget::default();
    let mut primitive = Primitive::new(api());
    let context = target
        .dispatch(
            json!({"op":"create","catalogs":[catalog.clone()],"hooks":false}),
            &mut primitive,
        )
        .unwrap()["context"]
        .as_u64()
        .unwrap();
    target
        .dispatch(
            json!({"op":"bind","context":context,"threadId":77}),
            &mut primitive,
        )
        .unwrap();
    let lease = uuid::Uuid::new_v4().to_string();
    let value = |text: &str| json!({"typeName":"System.Int32","text":text,"handle":"","isNull":false,"components":{}});
    let request = |operation: &str, member: &Value, args: Value, target: Value| json!({"bindingId":catalog["bindingId"],"operation":operation,"memberId":member["id"],"hookMemberId":"","arguments":args,"target":target,"offset":0,"count":64});
    let execute = |request: Value, primitive: &mut Primitive| {
        target.dispatch(
            json!({"op":"execute","context":context,"threadId":77,"lease":lease,"request":request}),
            primitive,
        )
    };
    let read = execute(
        request("ReadField", &money, json!([]), Value::Null),
        &mut primitive,
    )
    .unwrap();
    assert_eq!(read["value"]["text"], "100");
    let written = execute(
        request("WriteField", &money, json!([value("731")]), Value::Null),
        &mut primitive,
    )
    .unwrap();
    assert_eq!(written["value"]["text"], "731");
    FIXTURE.with_borrow(|f| assert_eq!(f.statics.money, 731));
    let called = execute(
        request("InvokeMethod", &method, json!([value("9")]), Value::Null),
        &mut primitive,
    )
    .unwrap();
    assert_eq!(called["value"]["text"], "740");
    FIXTURE.with_borrow(|f| {
        assert_eq!(f.statics.money, 740);
        assert_eq!(f.writes, 1);
    });
    let array = execute(
        request("ReadField", &items, json!([]), Value::Null),
        &mut primitive,
    )
    .unwrap();
    let handle = array["value"]["handle"].clone();
    assert!(handle.as_str().is_some_and(|s| !s.is_empty()));
    let selected = json!({"handle":handle,"path":[]});
    let mut browse = request(
        "BrowseCollection",
        &Value::Null,
        json!([]),
        selected.clone(),
    );
    browse["memberId"] = json!("");
    let page = execute(browse, &mut primitive).unwrap();
    assert_eq!(page["total"], 4);
    assert_eq!(page["items"][2]["text"], "30");
    let mut update = request(
        "WriteCollectionItem",
        &Value::Null,
        json!([value("99")]),
        selected,
    );
    update["memberId"] = json!("");
    update["offset"] = json!(2);
    let changed = execute(update, &mut primitive).unwrap();
    assert_eq!(changed["value"]["text"], "99");
    FIXTURE.with_borrow(|f| assert_eq!(f.array.values, [10, 20, 99, 40]));
    let mut invalid = request(
        "WriteField",
        &money,
        json!([value("2147483648")]),
        Value::Null,
    );
    assert!(execute(invalid.clone(), &mut primitive).is_err());
    invalid["arguments"] = json!([value("100")]);
    invalid["bindingId"] = json!("B".repeat(64));
    assert!(execute(invalid, &mut primitive).is_err());
    let mut release = request("ReleaseHandles", &Value::Null, json!([]), Value::Null);
    release["memberId"] = json!("");
    execute(release, &mut primitive).unwrap();
    FIXTURE.with_borrow(|f| assert_eq!(f.roots, 0));
    assert!(target.dispatch(json!({"op":"execute","context":context,"threadId":78,"lease":lease,"request":request("ReadField",&money,json!([]),Value::Null)}),&mut primitive).is_err());
}
