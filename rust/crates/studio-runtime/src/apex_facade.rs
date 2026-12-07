//! External theHunter projections. The CLR facade only marshals the public DTOs.
use crate::{Broker, Engine, Result, RuntimeError, cancel, context_id, text, unsigned};
use base64::{Engine as _, engine::general_purpose::STANDARD};
use serde_json::{Value, json};

fn unavailable(message: impl Into<String>) -> RuntimeError {
    RuntimeError::new("apex_unavailable", message)
}
fn add(address: u64, offset: u64) -> Result<u64> {
    address
        .checked_add(offset)
        .ok_or_else(|| RuntimeError::new("overflow", "Native address arithmetic overflowed."))
}
fn pointer(value: u64, label: &str) -> Result<u64> {
    if !(0x10000..0x0000_8000_0000_0000).contains(&value) || value & 7 != 0 {
        return Err(unavailable(format!(
            "The {label} address is not a valid aligned x64 object pointer."
        )));
    }
    Ok(value)
}
fn module(target: &Value, rva: u64) -> Result<u64> {
    if rva >= unsigned(&target["imageSize"])? {
        return Err(RuntimeError::invalid(
            "A native helper mapping is outside the qualified image.",
        ));
    }
    add(unsigned(&target["baseAddress"])?, rva)
}
fn read(broker: &mut dyn Broker, address: u64, kind: &str) -> Result<String> {
    broker
        .call(json!({"op":"read","address":address.to_string(),"type":kind}))?
        .as_str()
        .map(str::to_owned)
        .ok_or_else(|| RuntimeError::invalid("The memory broker returned an invalid scalar."))
}
fn bytes(broker: &mut dyn Broker, address: u64, length: usize) -> Result<Vec<u8>> {
    let value =
        broker.call(json!({"op":"read.bytes","address":address.to_string(),"length":length}))?;
    let data =
        STANDARD
            .decode(value.as_str().ok_or_else(|| {
                RuntimeError::invalid("The memory broker returned invalid bytes.")
            })?)
            .map_err(|_| RuntimeError::invalid("The memory broker returned invalid bytes."))?;
    if data.len() != length {
        return Err(RuntimeError::invalid(
            "The memory broker returned a partial read.",
        ));
    }
    Ok(data)
}
fn read_pointer(broker: &mut dyn Broker, address: u64, label: &str) -> Result<u64> {
    let value = read(broker, address, "System.UInt64")?
        .parse::<u64>()
        .map_err(|_| RuntimeError::invalid("The memory broker returned an invalid pointer."))?;
    if value == 0 {
        return Err(unavailable(format!(
            "The {label} is unavailable. Enter a reserve and wait for the local player to load."
        )));
    }
    pointer(value, label)
}
fn expect(broker: &mut dyn Broker, address: u64, expected: u64, label: &str) -> Result<()> {
    let value = read(broker, address, "System.UInt64")?
        .parse::<u64>()
        .map_err(|_| RuntimeError::invalid("The memory broker returned an invalid pointer."))?;
    if value != expected {
        return Err(unavailable(format!(
            "The local {label} does not match this helper's qualified native layout."
        )));
    }
    Ok(())
}
#[derive(PartialEq)]
struct Root {
    context: u64,
    owner: u64,
    interface: u64,
    player: u64,
    character: u64,
}
fn resolve(broker: &mut dyn Broker, target: &Value) -> Result<Root> {
    cancel(broker)?;
    let context = read_pointer(broker, module(target, 0x27F1478)?, "local game context")?;
    let owner = read_pointer(broker, add(context, 0x60)?, "local player owner")?;
    let interface = read_pointer(broker, add(owner, 0x160)?, "local player interface")?;
    if interface < 0x10010 {
        return Err(unavailable("The local player interface is invalid."));
    }
    let player = interface - 0x10;
    expect(broker, player, module(target, 0x1EE24A0)?, "CPlayer")?;
    expect(
        broker,
        interface,
        module(target, 0x1EE24B0)?,
        "CPlayer interface",
    )?;
    expect(
        broker,
        add(player, 0x18)?,
        module(target, 0x1EE25C8)?,
        "CPlayer virtual-base table",
    )?;
    expect(
        broker,
        add(player, 0x2708)?,
        module(target, 0x1EE25B0)?,
        "CPlayer virtual RTTI base",
    )?;
    let character = read_pointer(broker, add(player, 0x68)?, "local character")?;
    expect(broker, character, module(target, 0x1A60028)?, "CCharacter")?;
    expect(
        broker,
        module(target, 0x1A60028 + 0x98)?,
        module(target, 0x67C5B0)?,
        "CCharacter health getter",
    )?;
    Ok(Root {
        context,
        owner,
        interface,
        player,
        character,
    })
}
fn finite(value: f32, label: &str) -> Result<f32> {
    if !value.is_finite() {
        return Err(unavailable(format!(
            "The local player's {label} is not initialized."
        )));
    }
    Ok(value)
}
fn scalar(broker: &mut dyn Broker, address: u64, label: &str) -> Result<f32> {
    finite(
        read(broker, address, "System.Single")?
            .parse()
            .map_err(|_| RuntimeError::invalid("The memory broker returned an invalid float."))?,
        label,
    )
}
pub fn execute(engine: &Engine, request: &Value, broker: &mut dyn Broker) -> Result<Value> {
    let operation = text(request, "op")?;
    let id = context_id(request)?;
    if operation == "apex.init" {
        let target = engine.verify_native(id, broker)?;
        pointer(unsigned(&target["baseAddress"])?, "game module")?;
        let config = engine.config(id)?;
        for anchor in config["anchors"]
            .as_array()
            .ok_or_else(|| RuntimeError::invalid("Native code anchors are missing."))?
        {
            cancel(broker)?;
            let hex = text(anchor, "bytesHex")?;
            let expected = (0..hex.len())
                .step_by(2)
                .map(|offset| {
                    hex.get(offset..offset + 2)
                        .and_then(|v| u8::from_str_radix(v, 16).ok())
                        .ok_or_else(|| RuntimeError::invalid("Invalid native code anchor."))
                })
                .collect::<Result<Vec<_>>>()?;
            if bytes(
                broker,
                module(&target, unsigned(&anchor["rva"])?)?,
                expected.len(),
            )? != expected
            {
                return Err(RuntimeError::invalid(format!(
                    "The loaded theHunter code differs from this helper's verified mapping: {}.",
                    text(anchor, "evidence")?
                )));
            }
        }
        return Ok(target);
    }
    if operation == "apex.read" {
        let target = engine.verify_native(id, broker)?;
        let root = resolve(broker, &target)?;
        let health = read(broker, add(root.character, 0x220)?, "System.Int16")?
            .parse::<i16>()
            .map_err(|_| RuntimeError::invalid("Invalid character health."))?;
        let maximum = read(broker, add(root.character, 0x1B8)?, "System.Int16")?
            .parse::<i16>()
            .map_err(|_| RuntimeError::invalid("Invalid character maximum health."))?;
        if maximum <= 0 {
            return Err(unavailable(
                "The local character's maximum health is not initialized.",
            ));
        }
        let position = bytes(broker, add(root.character, 0x2294)?, 12)?;
        let value = json!({"health":health,"maxHealth":maximum,"healthRatio":(health as f32 / maximum as f32).max(0.0),
            "visibility":scalar(broker,add(root.player,0x24C0)?,"visibility")?,"playerNoise":scalar(broker,add(root.player,0x24D0)?,"player noise")?,"backgroundNoise":scalar(broker,add(root.player,0x24E0)?,"background noise")?,
            "positionX":finite(f32::from_le_bytes(position[0..4].try_into().unwrap()),"position X")?,"positionY":finite(f32::from_le_bytes(position[4..8].try_into().unwrap()),"position Y")?,"positionZ":finite(f32::from_le_bytes(position[8..12].try_into().unwrap()),"position Z")?});
        if resolve(broker, &target)? != root {
            return Err(unavailable(
                "The local player changed while its values were being read. Read it again after the scene settles.",
            ));
        }
        return Ok(value);
    }
    if operation == "apex.heal" {
        cancel(broker)?;
        let call = &request["request"];
        let config = engine.config(id)?;
        let kind = text(call, "operation")?;
        if !matches!(kind, "SetHealth" | "RestoreHealth")
            || call["expectedModule"] != config["module"]
            || call["expectedSha256"] != config["hash"]
        {
            return Err(RuntimeError::argument(
                "The theHunter helper requires its exact executable name and SHA-256 build identity.",
            ));
        }
        if kind == "SetHealth"
            && call["health"]
                .as_i64()
                .is_none_or(|v| !(1..=32767).contains(&v))
        {
            return Err(RuntimeError::new(
                "range",
                "HealTo requires positive health; damage, death and revival are unsupported.",
            ));
        }
        if kind != "SetHealth" && !call["health"].is_null() {
            return Err(RuntimeError::argument(
                "Only HealTo accepts a requested health value.",
            ));
        }
        engine.verify_native(id, broker)?;
        let result = broker.call(json!({"op":"native.apex","request":call}))?;
        if result["ready"] != true || result["confirmed"] != true || result["player"].is_null() {
            return Err(RuntimeError::invalid(format!(
                "The theHunter healing request was not confirmed. {} Inspect health before retrying; no mutation was replayed.",
                result["message"].as_str().unwrap_or_default()
            )));
        }
        let player = &result["player"];
        let health = player["health"].as_i64().unwrap_or(0);
        let maximum = player["maxHealth"].as_i64().unwrap_or(0);
        if health <= 0
            || maximum <= 0
            || health > maximum
            || (!call["health"].is_null() && call["health"].as_i64() != Some(health))
            || (kind == "RestoreHealth" && health != maximum)
        {
            return Err(RuntimeError::invalid(
                "The theHunter healing response did not match the requested living-player health. Inspect health before retrying; no mutation was replayed.",
            ));
        }
        return Ok(player.clone());
    }
    Err(RuntimeError::argument("Unknown Apex facade operation."))
}
