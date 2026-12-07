use crate::{
    Result, abi,
    queue::{Job, Queue},
};
use serde_json::{Value, json};
use std::{
    cell::Cell,
    sync::{Arc, OnceLock, RwLock},
};
use studio_target_common::{Cancellation, windows as memory};
pub const APEX_HASH: &str = "33C8306E52C5541A5B87E4AF576F4149F3DA0C23B36775372EC6C41ADBAB73CA";
struct EnfusionLayout {
    hash: &'static str,
    anchors: &'static str,
    image_size: usize,
    root: usize,
    game_table: usize,
    controller_table: usize,
    character_table: usize,
    game_locator: usize,
    controller_locator: usize,
    character_locator: usize,
    controller_offset: usize,
    origin: usize,
    origin_leaf: usize,
    update: usize,
    update_return: usize,
}

const ENFUSION_BUILDS: [EnfusionLayout; 2] = [
    EnfusionLayout {
        hash: "1D221A990FA16C78FE02F685A7BA1330BE115CA93CD3B641E67E5D3F1B40D9C9",
        anchors: "Enfusion",
        image_size: 0x2506000,
        root: 0x22cc978,
        game_table: 0x1878960,
        controller_table: 0x18ad990,
        character_table: 0x18d1ad0,
        game_locator: 0x1cdb590,
        controller_locator: 0x1cf7548,
        character_locator: 0x1d0a050,
        controller_offset: 0x310,
        origin: 0x309620,
        origin_leaf: 0x7b5020,
        update: 0x1aed40,
        update_return: 0x10e0ce5,
    },
    EnfusionLayout {
        hash: "E8774B0473D9C68BA99D1261CABAE7267661AEA51D8864D19AD8DF6D7319249E",
        anchors: "Enfusion19037",
        image_size: 0x25ab000,
        root: 0x2368458,
        game_table: 0x18dd1e8,
        controller_table: 0x1912830,
        character_table: 0x19369a0,
        game_locator: 0x1d56370,
        controller_locator: 0x1d72378,
        character_locator: 0x1d84e20,
        controller_offset: 0x318,
        origin: 0x30a0c0,
        origin_leaf: 0x7d29c0,
        update: 0x1b2d10,
        update_return: 0x1124c65,
    },
];
pub struct Image {
    pub base: usize,
    pub size: usize,
    #[cfg(test)]
    pub fixture: bool,
}
impl Image {
    pub fn current(size: usize, provider: &str) -> Result<Self> {
        let (base, actual) = memory::module_image()?;
        if actual != size {
            return Err("The executable image does not match the qualified native build.".into());
        }
        let data: Value =
            serde_json::from_str(include_str!("qualification.json")).map_err(|e| e.to_string())?;
        for anchor in data[provider]
            .as_array()
            .ok_or("Missing provider anchors")?
        {
            memory::anchor(
                base,
                anchor["rva"].as_u64().ok_or("Invalid anchor")? as usize,
                anchor["bytes"].as_str().ok_or("Invalid anchor bytes")?,
            )?;
        }
        Ok(Self {
            base,
            size,
            #[cfg(test)]
            fixture: false,
        })
    }
    pub fn code(&self, address: usize) -> Result<()> {
        #[cfg(test)]
        if self.fixture {
            return Ok(());
        }
        memory::require_code(self.base, self.size, address)
    }
}
fn operation<'a>(
    request: &'a Value,
    module: &str,
    hash: &str,
    allowed: &[&str],
) -> Result<&'a str> {
    if !request["expectedModule"]
        .as_str()
        .is_some_and(|value| value.eq_ignore_ascii_case(module))
        || !request["expectedSha256"]
            .as_str()
            .is_some_and(|value| value.eq_ignore_ascii_case(hash))
    {
        return Err("This helper belongs to a different qualified executable. Regenerate it for this target.".into());
    }
    let op = request["operation"]
        .as_str()
        .ok_or("Native operations use named protocol values")?;
    if !allowed.contains(&op) {
        return Err("Unknown native engine operation.".into());
    }
    Ok(op)
}
fn finite(value: f32) -> Result<f32> {
    if value.is_finite() {
        Ok(value)
    } else {
        Err("The engine returned a non-finite value.".into())
    }
}
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
struct ApexPlayer {
    context: usize,
    owner: usize,
    interface: usize,
    object: usize,
    character: usize,
}
pub struct Apex {
    image: Image,
    root: usize,
    player_vtable: usize,
    interface_vtable: usize,
    virtual_base: usize,
    rtti_vtable: usize,
    character_vtable: usize,
    getter: usize,
    setter: usize,
    slot: usize,
    caller: usize,
    original: usize,
    queue: Queue,
    gate: RwLock<()>,
}
static APEX: OnceLock<Arc<Apex>> = OnceLock::new();
thread_local! {static APEX_DEPTH:Cell<u32>=const{Cell::new(0)};static ENFUSION_DEPTH:Cell<u32>=const{Cell::new(0)};}
struct Depth(&'static std::thread::LocalKey<Cell<u32>>);
impl Depth {
    fn enter(key: &'static std::thread::LocalKey<Cell<u32>>) -> Self {
        key.set(key.get() + 1);
        Self(key)
    }
}
impl Drop for Depth {
    fn drop(&mut self) {
        self.0.set(self.0.get() - 1);
    }
}
impl Apex {
    pub fn initialize() -> Result<Arc<Self>> {
        if let Some(value) = APEX.get() {
            return Ok(value.clone());
        }
        let image = Image::current(0x2a0e000, "Apex")?;
        let b = image.base;
        let value = Arc::new(Self {
            image,
            root: b + 0x27f1478,
            player_vtable: b + 0x1ee24a0,
            interface_vtable: b + 0x1ee24b0,
            virtual_base: b + 0x1ee25c8,
            rtti_vtable: b + 0x1ee25b0,
            character_vtable: b + 0x1a60028,
            getter: b + 0x67c5b0,
            setter: b + 0x746cd0,
            slot: b + 0x1ee24c0,
            caller: b + 0x6b41cf,
            original: b + 0xab8510,
            queue: Queue::default(),
            gate: RwLock::new(()),
        });
        value.image.code(value.setter)?;
        value.image.code(value.original)?;
        memory::expect(value.character_vtable + 0x90, value.setter)?;
        memory::expect(value.character_vtable + 0x98, value.getter)?;
        APEX.set(value.clone())
            .map_err(|_| "Apex initialization raced")?;
        memory::install_slot(
            value.slot,
            value.original,
            abi::ts_apex_hook as *const () as usize,
        )?;
        Ok(value)
    }
    fn resolve(&self) -> Result<ApexPlayer> {
        let context = memory::pointer(self.root, false)?;
        let owner = memory::pointer(context + 0x60, false)?;
        let interface = memory::pointer(owner + 0x160, false)?;
        let object = interface
            .checked_sub(0x10)
            .ok_or("Invalid player interface")?;
        memory::expect(object, self.player_vtable)?;
        memory::expect(interface, self.interface_vtable)?;
        memory::expect(object + 0x18, self.virtual_base)?;
        memory::expect(object + 0x2708, self.rtti_vtable)?;
        let character = memory::pointer(object + 0x68, false)?;
        memory::expect(character, self.character_vtable)?;
        memory::expect(character + 0x2400, interface)?;
        memory::expect(self.character_vtable + 0x90, self.setter)?;
        memory::expect(self.character_vtable + 0x98, self.getter)?;
        Ok(ApexPlayer {
            context,
            owner,
            interface,
            object,
            character,
        })
    }
    fn unchanged(&self, player: ApexPlayer) -> Result<()> {
        if self.resolve()? != player {
            return Err("The player identity changed during the operation.".into());
        }
        Ok(())
    }
    fn snapshot(&self, p: ApexPlayer) -> Result<Value> {
        let current = memory::read::<i16>(p.character + 0x220)?;
        let maximum = memory::read::<i16>(p.character + 0x1b8)?;
        if maximum <= 0 {
            return Err("The player has an invalid maximum health.".into());
        }
        Ok(
            json!({"health":current,"maxHealth":maximum,"healthRatio":(f32::from(current)/f32::from(maximum)).max(0.0),"visibility":finite(memory::read(p.object+0x24c0)?)?,"playerNoise":finite(memory::read(p.object+0x24d0)?)?,"backgroundNoise":finite(memory::read(p.object+0x24e0)?)?,"positionX":finite(memory::read(p.character+0x2294)?)?,"positionY":finite(memory::read(p.character+0x2298)?)?,"positionZ":finite(memory::read(p.character+0x229c)?)?}),
        )
    }
    fn run(&self, job: &Job, object: usize) -> Result<Value> {
        job.check()?;
        let op = operation(
            &job.request,
            "theHunterCotW_F.exe",
            APEX_HASH,
            &["Describe", "SetHealth", "RestoreHealth"],
        )?;
        if op != "SetHealth" && !job.request["health"].is_null() {
            return Err("Health is accepted only for SetHealth.".into());
        }
        memory::expect(self.slot, abi::ts_apex_hook as *const () as usize)?;
        let player = self.resolve()?;
        if player.interface != object {
            return Err("This update does not belong to the resolved local player.".into());
        }
        let mut snapshot = self.snapshot(player)?;
        if op != "Describe" {
            let current = memory::read::<i16>(player.character + 0x220)?;
            let minimum = memory::read::<i16>(player.character + 0x1ba)?;
            let maximum = memory::read::<i16>(player.character + 0x1b8)?;
            let dead = memory::read::<u8>(player.character + 0x21c)?;
            let desired = desired_health(&job.request, op, current, minimum, maximum, dead)?;
            if desired != current {
                self.image.code(self.setter)?;
                job.check()?;
                self.unchanged(player)?;
                if memory::read::<i16>(player.character + 0x220)? != current
                    || memory::read::<i16>(player.character + 0x1ba)? != minimum
                    || memory::read::<i16>(player.character + 0x1b8)? != maximum
                    || memory::read::<u8>(player.character + 0x21c)? != dead
                {
                    return Err("Health changed before the engine request.".into());
                }
                memory::expect(self.slot, abi::ts_apex_hook as *const () as usize)?;
                job.cancellation.before_mutation()?;
                if unsafe { abi::ts_health(self.setter, player.character, desired) } == 0 {
                    return Err("The qualified health setter faulted.".into());
                }
                job.check()?;
                self.unchanged(player)?;
                if memory::read::<i16>(player.character + 0x220)? != desired
                    || memory::read::<i16>(player.character + 0x222)? != current
                    || memory::read::<i16>(player.character + 0x1b8)? != maximum
                    || memory::read::<u8>(player.character + 0x21c)? != dead
                {
                    return Err(
                        "The requested health or engine bookkeeping did not read back.".into(),
                    );
                }
            }
            snapshot = self.snapshot(player)?;
            if snapshot["health"] != desired
                || snapshot["maxHealth"] != maximum
                || memory::read::<u8>(player.character + 0x21c)? != 0
            {
                return Err("Health changed during readback.".into());
            }
        }
        job.check()?;
        self.unchanged(player)?;
        Ok(
            json!({"ready":true,"confirmed":true,"player":snapshot,"message":if op=="Describe"{"Read the qualified local player on its game update."}else{"Native health change completed and read back; no mutation was replayed."}}),
        )
    }
    pub fn execute(&self, request: Value, cancellation: Arc<Cancellation>) -> Result<Value> {
        operation(
            &request,
            "theHunterCotW_F.exe",
            APEX_HASH,
            &["Describe", "SetHealth", "RestoreHealth"],
        )?;
        self.queue.submit(request, cancellation)
    }
    fn frame(&self, object: usize, delta: f32, caller: usize) {
        let _depth = Depth::enter(&APEX_DEPTH);
        if APEX_DEPTH.get() > 1 {
            unsafe {
                abi::ts_update(self.original, object, delta);
            }
            return;
        }
        {
            let _lock = self
                .gate
                .read()
                .unwrap_or_else(std::sync::PoisonError::into_inner);
            if unsafe { abi::ts_update(self.original, object, delta) } == 0 {
                return;
            }
        }
        if caller != self.caller || !delta.is_finite() || delta < 0.0 {
            return;
        }
        let Ok(_guard) = self.gate.try_write() else {
            return;
        };
        if !self.resolve().is_ok_and(|p| p.interface == object) {
            return;
        }
        if let Some(job) = self.queue.take() {
            job.finish(self.run(&job, object));
        }
    }
}
fn desired_health(
    request: &Value,
    op: &str,
    current: i16,
    minimum: i16,
    maximum: i16,
    dead: u8,
) -> Result<i16> {
    if current <= 0 || dead != 0 || maximum <= 0 || current > maximum || minimum > maximum {
        return Err("Only a living player with qualified health bounds can be healed; revival and damage are unsupported.".into());
    }
    let desired = if op == "RestoreHealth" {
        maximum
    } else {
        i16::try_from(
            request["health"]
                .as_i64()
                .ok_or("Health must be an integer")?,
        )
        .map_err(|_| "Health does not fit int16")?
    };
    if desired <= 0 || desired < current || desired > maximum || (minimum > 0 && desired < minimum)
    {
        return Err("The requested health must heal within the current player bounds.".into());
    }
    Ok(desired)
}
#[unsafe(no_mangle)]
pub extern "C" fn ts_apex_frame(object: usize, delta: f32, caller: usize) {
    let _ = std::panic::catch_unwind(|| {
        if let Some(state) = APEX.get() {
            state.frame(object, delta, caller);
        }
    });
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
struct EnfusionPlayer {
    game: usize,
    controller_handle: usize,
    controller_value: usize,
    controller: usize,
    entity_handle: usize,
    entity_value: usize,
    entity: usize,
}
pub struct Enfusion {
    layout: &'static EnfusionLayout,
    image: Image,
    root: usize,
    game_vtable: usize,
    controller_vtable: usize,
    character_vtable: usize,
    getter: usize,
    slot: usize,
    caller: usize,
    original: usize,
    queue: Queue,
    gate: RwLock<()>,
}
static ENFUSION: OnceLock<Arc<Enfusion>> = OnceLock::new();
impl Enfusion {
    pub fn initialize(hash: &str) -> Result<Arc<Self>> {
        let layout = ENFUSION_BUILDS
            .iter()
            .find(|layout| layout.hash == hash)
            .ok_or("This executable build has no qualified native Enfusion layout.")?;
        if let Some(value) = ENFUSION.get() {
            return Ok(value.clone());
        }
        let image = Image::current(layout.image_size, layout.anchors)?;
        let b = image.base;
        let value = Arc::new(Self {
            layout,
            image,
            root: b + layout.root,
            game_vtable: b + layout.game_table,
            controller_vtable: b + layout.controller_table,
            character_vtable: b + layout.character_table,
            getter: b + layout.origin,
            slot: b + layout.game_table + 0x70,
            caller: b + layout.update_return,
            original: b + layout.update,
            queue: Queue::default(),
            gate: RwLock::new(()),
        });
        value.image.code(value.getter)?;
        value.image.code(b + layout.origin_leaf)?;
        value.image.code(value.original)?;
        memory::expect(value.character_vtable + 0x70, value.getter)?;
        memory::expect(value.game_vtable - 8, b + layout.game_locator)?;
        memory::expect(value.controller_vtable - 8, b + layout.controller_locator)?;
        memory::expect(value.character_vtable - 8, b + layout.character_locator)?;
        ENFUSION
            .set(value.clone())
            .map_err(|_| "Enfusion initialization raced")?;
        memory::install_slot(
            value.slot,
            value.original,
            abi::ts_enfusion_hook as *const () as usize,
        )?;
        Ok(value)
    }
    fn resolve(&self, expected: usize) -> Result<Option<EnfusionPlayer>> {
        let game = memory::pointer(self.root, true)?;
        if game == 0 || game != expected {
            return Err("The active Enfusion game identity changed.".into());
        }
        memory::expect(game, self.game_vtable)?;
        let controller_handle = memory::pointer(game + self.layout.controller_offset, true)?;
        if controller_handle == 0 {
            return Ok(None);
        }
        let controller_value = memory::pointer(controller_handle, true)?;
        if controller_value == 0 {
            return Ok(None);
        }
        let controller = controller_value
            .checked_sub(0x10)
            .ok_or("Invalid controller handle")?;
        if memory::read::<usize>(controller)? != self.controller_vtable {
            return Err(
                "Unavailable: The current controller is not a qualified local player.".into(),
            );
        }
        let entity_handle = memory::pointer(controller + 0x120, true)?;
        if entity_handle == 0 {
            return Ok(None);
        }
        let entity_value = memory::pointer(entity_handle, true)?;
        if entity_value == 0 {
            return Ok(None);
        }
        let entity = entity_value
            .checked_sub(0x10)
            .ok_or("Invalid entity handle")?;
        if memory::read::<usize>(entity)? != self.character_vtable {
            return Err("Unavailable: The controlled entity is not a qualified character.".into());
        }
        memory::expect(self.character_vtable + 0x70, self.getter)?;
        Ok(Some(EnfusionPlayer {
            game,
            controller_handle,
            controller_value,
            controller,
            entity_handle,
            entity_value,
            entity,
        }))
    }
    fn unchanged(&self, p: EnfusionPlayer) -> Result<()> {
        if self.resolve(p.game)? != Some(p) {
            return Err("The controlled player identity changed while sampling.".into());
        }
        Ok(())
    }
    fn run(&self, job: &Job, object: usize) -> Result<Value> {
        job.check()?;
        operation(
            &job.request,
            "ArmaReforgerSteam.exe",
            self.layout.hash,
            &["Describe", "GetPlayer"],
        )?;
        memory::expect(self.slot, abi::ts_enfusion_hook as *const () as usize)?;
        let player = match self.resolve(object) {
            Ok(Some(p)) => p,
            Ok(None) => {
                return Ok(
                    json!({"ready":true,"confirmed":true,"player":null,"message":"Enter a loaded world with a controlled local character."}),
                );
            }
            Err(error) if error.starts_with("Unavailable:") => {
                return Ok(json!({"ready":true,"confirmed":false,"player":null,"message":error}));
            }
            Err(error) => return Err(error),
        };
        let id = memory::read::<i32>(player.controller + 0x110)?;
        let name_pointer = memory::read::<usize>(player.entity + 0xe0)?;
        let name = memory::c_string(name_pointer, 4096, false)?;
        self.image.code(self.getter)?;
        memory::expect(self.character_vtable + 0x70, self.getter)?;
        job.check()?;
        self.unchanged(player)?;
        let mut origin = 0usize;
        if unsafe { abi::ts_origin(self.getter, player.entity, &mut origin) } == 0 || origin == 0 {
            return Err("The qualified physics-origin getter failed.".into());
        }
        let xyz = memory::read::<[f32; 3]>(origin)?;
        for value in xyz {
            finite(value)?;
        }
        job.check()?;
        memory::expect(self.slot, abi::ts_enfusion_hook as *const () as usize)?;
        self.unchanged(player)?;
        if memory::read::<i32>(player.controller + 0x110)? != id
            || memory::read::<usize>(player.entity + 0xe0)? != name_pointer
        {
            return Err("The local player changed while sampling.".into());
        }
        Ok(
            json!({"ready":true,"confirmed":true,"player":{"playerId":id,"name":name,"origin":{"x":xyz[0],"y":xyz[1],"z":xyz[2]}},"message":"Read local player identity and actual physics origin on the qualified game update."}),
        )
    }
    pub fn execute(&self, request: Value, cancellation: Arc<Cancellation>) -> Result<Value> {
        let op = operation(
            &request,
            "ArmaReforgerSteam.exe",
            self.layout.hash,
            &["Describe", "GetPlayer"],
        )?;
        memory::expect(self.slot, abi::ts_enfusion_hook as *const () as usize)?;
        cancellation.check()?;
        if op == "Describe" {
            return Ok(
                json!({"ready":true,"confirmed":true,"player":null,"message":"The read-only Enfusion runtime is initialized. GetPlayer samples local ID, name and origin on a qualified game update."}),
            );
        }
        self.queue.submit(request, cancellation)
    }
    fn frame(&self, object: usize, delta: f32, caller: usize) {
        let _depth = Depth::enter(&ENFUSION_DEPTH);
        if ENFUSION_DEPTH.get() > 1 {
            unsafe {
                abi::ts_update(self.original, object, delta);
            }
            return;
        }
        {
            let _lock = self
                .gate
                .read()
                .unwrap_or_else(std::sync::PoisonError::into_inner);
            if unsafe { abi::ts_update(self.original, object, delta) } == 0 {
                return;
            }
        }
        if caller != self.caller || !delta.is_finite() || delta < 0.0 {
            return;
        }
        let Ok(_guard) = self.gate.try_write() else {
            return;
        };
        if !memory::pointer(self.root, true).is_ok_and(|game| game == object) {
            return;
        }
        if let Some(job) = self.queue.take() {
            job.finish(self.run(&job, object));
        }
    }
}
#[unsafe(no_mangle)]
pub extern "C" fn ts_enfusion_frame(object: usize, delta: f32, caller: usize) {
    let _ = std::panic::catch_unwind(|| {
        if let Some(state) = ENFUSION.get() {
            state.frame(object, delta, caller);
        }
    });
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::{AtomicUsize, Ordering};
    struct Memory(Vec<u64>);
    impl Memory {
        fn new(bytes: usize) -> Self {
            Self(vec![0; bytes.div_ceil(8)])
        }
        fn ptr(&self) -> usize {
            self.0.as_ptr() as usize
        }
        fn put<T: Copy>(&mut self, offset: usize, value: T) {
            assert!(offset + std::mem::size_of::<T>() <= self.0.len() * 8);
            unsafe {
                std::ptr::write_unaligned((self.ptr() + offset) as *mut T, value);
            }
        }
    }
    static HEALS: AtomicUsize = AtomicUsize::new(0);
    thread_local! {static CANCEL_AFTER:std::cell::RefCell<Option<Arc<Cancellation>>>=const{std::cell::RefCell::new(None)};}
    extern "C" fn health(object: usize, desired: i16, _: usize) {
        unsafe {
            let current = std::ptr::read_unaligned((object + 0x220) as *const i16);
            std::ptr::write_unaligned((object + 0x222) as *mut i16, current);
            std::ptr::write_unaligned((object + 0x220) as *mut i16, desired);
        }
        HEALS.fetch_add(1, Ordering::SeqCst);
        CANCEL_AFTER.with_borrow(|c| {
            if let Some(c) = c {
                c.cancelled.store(true, Ordering::Release)
            }
        });
    }
    extern "C" fn origin(object: usize) -> usize {
        object + 0x200
    }
    fn cancellation() -> Arc<Cancellation> {
        Arc::new(Cancellation::new(
            studio_target_common::now_ticks() + 100_000_000,
        ))
    }
    #[test]
    fn apex_owned_player_healing_guards_and_readback() {
        let mut root = Memory::new(8);
        let mut context = Memory::new(0x100);
        let mut owner = Memory::new(0x200);
        let mut player = Memory::new(0x2800);
        let mut character = Memory::new(0x2500);
        let mut vtable = Memory::new(0x100);
        let mut slot = Memory::new(8);
        root.put(0, context.ptr());
        context.put(0x60, owner.ptr());
        owner.put(0x160, player.ptr() + 0x10);
        player.put(0, 0x100000usize);
        player.put(0x10, 0x200000usize);
        player.put(0x18, 0x300000usize);
        player.put(0x2708, 0x400000usize);
        player.put(0x68, character.ptr());
        character.put(0, vtable.ptr());
        character.put(0x2400, player.ptr() + 0x10);
        character.put(0x220, 50i16);
        character.put(0x222, 47i16);
        character.put(0x1b8, 100i16);
        vtable.put(0x90, health as *const () as usize);
        vtable.put(0x98, 0x500000usize);
        slot.put(0, abi::ts_apex_hook as *const () as usize);
        let engine = Apex {
            image: Image {
                base: 0,
                size: usize::MAX,
                fixture: true,
            },
            root: root.ptr(),
            player_vtable: 0x100000,
            interface_vtable: 0x200000,
            virtual_base: 0x300000,
            rtti_vtable: 0x400000,
            character_vtable: vtable.ptr(),
            getter: 0x500000,
            setter: health as *const () as usize,
            slot: slot.ptr(),
            caller: 0,
            original: 0,
            queue: Queue::default(),
            gate: RwLock::new(()),
        };
        let request = |health: i64| json!({"operation":"SetHealth","health":health,"expectedModule":"theHunterCotW_F.exe","expectedSha256":APEX_HASH});
        let job = Job::new(request(75), cancellation());
        let result = engine.run(&job, player.ptr() + 0x10).unwrap();
        assert_eq!(result["player"]["health"], 75);
        assert_eq!(result["player"]["maxHealth"], 100);
        assert_eq!(memory::read::<i16>(character.ptr() + 0x222).unwrap(), 50);
        assert_eq!(HEALS.load(Ordering::SeqCst), 1);
        engine
            .run(&Job::new(request(75), cancellation()), player.ptr() + 0x10)
            .unwrap();
        assert_eq!(HEALS.load(Ordering::SeqCst), 1);
        for invalid in [74, 0, 101] {
            assert!(
                engine
                    .run(
                        &Job::new(request(invalid), cancellation()),
                        player.ptr() + 0x10
                    )
                    .is_err()
            );
        }
        character.put(0x21c, 1u8);
        assert!(
            engine
                .run(&Job::new(request(90), cancellation()), player.ptr() + 0x10)
                .is_err()
        );
        character.put(0x21c, 0u8);
        player.put(0x24c0, f32::NAN);
        assert!(
            engine
                .run(&Job::new(request(90), cancellation()), player.ptr() + 0x10)
                .is_err()
        );
        player.put(0x24c0, 0f32);
        let cancel = cancellation();
        cancel.cancelled.store(true, Ordering::Release);
        assert!(
            engine
                .run(&Job::new(request(90), cancel), player.ptr() + 0x10)
                .is_err()
        );
        assert_eq!(HEALS.load(Ordering::SeqCst), 1);
        let cancel = cancellation();
        CANCEL_AFTER.with_borrow_mut(|slot| *slot = Some(cancel.clone()));
        let error = engine
            .run(&Job::new(request(90), cancel.clone()), player.ptr() + 0x10)
            .unwrap_err();
        assert!(cancel.error(error).contains("may have started"));
        CANCEL_AFTER.with_borrow_mut(|slot| *slot = None);
        assert_eq!(memory::read::<i16>(character.ptr() + 0x220).unwrap(), 90);
        assert_eq!(HEALS.load(Ordering::SeqCst), 2);
    }
    #[test]
    fn enfusion_owned_handles_return_actual_origin_without_writes() {
        for (layout, offset) in [(&ENFUSION_BUILDS[0], 0x310), (&ENFUSION_BUILDS[1], 0x318)] {
            verify_enfusion_sample(layout, offset);
        }
    }
    fn verify_enfusion_sample(layout: &'static EnfusionLayout, offset: usize) {
        let mut root = Memory::new(8);
        let mut game = Memory::new(0x400);
        let mut controller = Memory::new(0x200);
        let mut character = Memory::new(0x300);
        let mut controller_handle = Memory::new(8);
        let mut entity_handle = Memory::new(8);
        let mut table = Memory::new(0x100);
        let mut slot = Memory::new(8);
        // Engine names are byte strings and may begin at any byte alignment.
        let mut name = [0u64; 3];
        let name_bytes = b"Owned fixture\0";
        let name_ptr = name.as_mut_ptr() as usize + 1;
        unsafe {
            std::ptr::copy_nonoverlapping(
                name_bytes.as_ptr(),
                name_ptr as *mut u8,
                name_bytes.len(),
            );
        }
        root.put(0, game.ptr());
        game.put(0, 0x100000usize);
        game.put(offset, controller_handle.ptr());
        controller_handle.put(0, controller.ptr() + 0x10);
        controller.put(0, 0x200000usize);
        controller.put(0x110, 7i32);
        controller.put(0x120, entity_handle.ptr());
        entity_handle.put(0, character.ptr() + 0x10);
        character.put(0, table.ptr());
        character.put(0xe0, name_ptr);
        character.put(0xa4, [99f32, 99.0, 99.0]);
        character.put(0x200, [1f32, 2.0, 3.0]);
        table.put(0x70, origin as *const () as usize);
        slot.put(0, abi::ts_enfusion_hook as *const () as usize);
        let engine = Enfusion {
            layout,
            image: Image {
                base: 0,
                size: usize::MAX,
                fixture: true,
            },
            root: root.ptr(),
            game_vtable: 0x100000,
            controller_vtable: 0x200000,
            character_vtable: table.ptr(),
            getter: origin as *const () as usize,
            slot: slot.ptr(),
            caller: 0,
            original: 0,
            queue: Queue::default(),
            gate: RwLock::new(()),
        };
        let request = json!({"operation":"GetPlayer","expectedModule":"ArmaReforgerSteam.exe","expectedSha256":layout.hash});
        let mut wrong_build = request.clone();
        wrong_build["expectedSha256"] = json!(
            ENFUSION_BUILDS
                .iter()
                .find(|b| b.hash != layout.hash)
                .unwrap()
                .hash
        );
        assert!(
            engine
                .run(&Job::new(wrong_build, cancellation()), game.ptr())
                .is_err()
        );
        let original = character.0.clone();
        let result = engine
            .run(&Job::new(request.clone(), cancellation()), game.ptr())
            .unwrap();
        assert_eq!(result["player"]["playerId"], 7);
        assert_eq!(result["player"]["name"], "Owned fixture");
        assert_eq!(result["player"]["origin"]["x"], 1.0);
        assert_eq!(character.0, original);
        character.put(0x200, f32::NAN);
        assert!(
            engine
                .run(&Job::new(request.clone(), cancellation()), game.ptr())
                .is_err()
        );
        character.put(0x200, 1f32);
        entity_handle.put(0, 0usize);
        assert!(
            engine
                .run(&Job::new(request.clone(), cancellation()), game.ptr())
                .unwrap()["player"]
                .is_null()
        );
        entity_handle.put(0, character.ptr() + 0x10);
        character.put(0, 0x300000usize);
        assert_eq!(
            engine
                .run(&Job::new(request, cancellation()), game.ptr())
                .unwrap()["confirmed"],
            false
        );
    }
}
