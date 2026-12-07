//! Native-engine facade validation and result projection. Public CLR facade
//! types remain materialization adapters for existing scripts.
use crate::{
    Broker, Engine, Result, RuntimeError, cancel, context_id, native_contracts as contracts, text,
};
use serde_json::{Value, json};
pub fn execute(engine: &Engine, request: &Value, broker: &mut dyn Broker) -> Result<Value> {
    let operation = text(request, "op")?;
    match operation {
        "native.validate.request" => {
            contracts::validate(
                text(request, "family")?,
                &request["request"],
                request["qualified"] == true,
            )?;
            return Ok(Value::Null);
        }
        "native.validate.selector" => {
            contracts::selector(&request["selector"])?;
            return Ok(Value::Null);
        }
        "native.validate.transform" => {
            contracts::transform(&request["transform"])?;
            return Ok(Value::Null);
        }
        "native.validate.enfusion_player" => {
            contracts::enfusion_player(&request["player"])?;
            return Ok(Value::Null);
        }
        _ => {}
    }
    let config = engine.config(context_id(request)?)?;
    let family = text(&config, "family")?;
    let mut call = if request["request"].is_object() {
        request["request"].clone()
    } else {
        json!({"operation":"Describe"})
    };
    call["expectedModule"] = config["module"].clone();
    call["expectedSha256"] = config["sha256"].clone();
    if operation == "native.facade.init" {
        contracts::validate(family, &call, false)?;
        return Ok(Value::Null);
    }
    match operation {
        "native.facade.selector" => {
            contracts::selector(&request["selector"])?;
            return Ok(Value::Null);
        }
        "native.facade.entity" | "native.facade.transform" | "native.facade.property" => {
            call["operation"] = json!("GetEntity");
            call["entity"] = request["selector"].clone();
        }
        "native.facade.set_property" => {
            call["operation"] = json!("SetProperty");
            call["entity"] = request["selector"].clone();
            call["property"] = request["property"].clone();
            call["value"] = request["value"].clone();
        }
        "native.facade.enfusion_player" | "native.facade.enfusion_try" => {
            call["operation"] = json!("GetPlayer")
        }
        "native.facade.call" => {}
        _ => {
            return Err(RuntimeError::argument(
                "Unknown native helper facade operation.",
            ));
        }
    }
    cancel(broker)?;
    contracts::validate(family, &call, false)?;
    if family == "enfusion" {
        call["expectedModule"] = json!("ArmaReforgerSteam.exe");
        call["expectedSha256"] = json!(text(&config, "sha256")?.to_ascii_uppercase());
    }
    let result = broker.call(json!({"op":format!("native.{family}"),"request":call}))?;
    if family == "enfusion" {
        if result["ready"] != true || result["confirmed"] != true {
            return Err(RuntimeError::invalid(
                result["message"]
                    .as_str()
                    .filter(|message| !message.trim().is_empty())
                    .unwrap_or("The Enfusion runtime did not confirm a complete read."),
            ));
        }
        if !result["player"].is_null() {
            contracts::enfusion_player(&result["player"])?;
        }
    }
    match operation {
        "native.facade.entity" | "native.facade.transform" | "native.facade.property" => {
            let entity = &result["entity"];
            if entity.is_null() {
                return Err(RuntimeError::invalid("The game returned no entity."));
            }
            if operation == "native.facade.entity" {
                return Ok(entity.clone());
            }
            if operation == "native.facade.transform" {
                return entity
                    .get("transform")
                    .filter(|value| !value.is_null())
                    .cloned()
                    .ok_or_else(|| RuntimeError::invalid("This entity has no spatial transform."));
            }
            entity["properties"]
                .get(text(request, "property")?)
                .cloned()
                .ok_or_else(|| {
                    RuntimeError::new(
                        "key",
                        format!(
                            "The current entity has no reflected property named {}.",
                            text(request, "property").unwrap_or("")
                        ),
                    )
                })
        }
        "native.facade.set_property" => {
            let property = result["entity"]["properties"].get(text(request, "property")?);
            if result["confirmed"] != true || result["entity"].is_null() || property.is_none() {
                return Err(RuntimeError::invalid(
                    "The property write was not confirmed. Inspect before retrying.",
                ));
            }
            Ok(property.unwrap().clone())
        }
        "native.facade.enfusion_player" => result
            .get("player")
            .filter(|value| !value.is_null())
            .cloned()
            .ok_or_else(|| {
                RuntimeError::invalid(
                    result["message"]
                        .as_str()
                        .filter(|message| !message.trim().is_empty())
                        .unwrap_or("No local controlled player is available in the current world."),
                )
            }),
        "native.facade.enfusion_try" => Ok(
            json!({"success":!result["player"].is_null(),"player":result["player"],"reason":if result["player"].is_null(){result["message"].clone()}else{Value::Null}}),
        ),
        _ => Ok(result),
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    struct Reply(Value, usize);
    impl Broker for Reply {
        fn call(&mut self, request: Value) -> Result<Value> {
            if request["op"] == "cancel" {
                return Ok(Value::Null);
            }
            self.1 += 1;
            Ok(self.0.clone())
        }
    }
    #[test]
    fn reforger_player_request_keeps_the_selected_build_identity() {
        const HASH: &str = "E8774B0473D9C68BA99D1261CABAE7267661AEA51D8864D19AD8DF6D7319249E";
        struct PlayerBroker;
        impl Broker for PlayerBroker {
            fn call(&mut self, request: Value) -> Result<Value> {
                if request["op"] == "cancel" {
                    return Ok(Value::Null);
                }
                assert_eq!(request["op"], "native.enfusion");
                assert_eq!(request["request"]["expectedSha256"], HASH);
                assert_eq!(request["request"]["operation"], "GetPlayer");
                Ok(
                    json!({"ready":true,"confirmed":true,"player":{"playerId":7,"name":"Fixture","origin":{"x":1,"y":2,"z":3}}}),
                )
            }
        }
        let engine = Engine::default();
        let mut broker = PlayerBroker;
        let context = engine.dispatch(json!({"op":"context.create","config":{"family":"enfusion","module":"ArmaReforgerSteam.exe","sha256":HASH.to_ascii_lowercase()}}), &mut broker).unwrap();
        let sample = engine
            .dispatch(
                json!({"op":"native.facade.enfusion_player","context":context}),
                &mut broker,
            )
            .unwrap();
        assert_eq!(sample["playerId"], 7);
    }
    #[test]
    fn unconfirmed_property_writes_do_not_return_fabricated_values_or_retry() {
        let engine = Engine::default();
        let mut broker = Reply(
            json!({"ready":true,"confirmed":false,"entity":{"properties":{"Health":{"type":"int","data":99}}}}),
            0,
        );
        let id=engine.dispatch(json!({"op":"context.create","config":{"family":"glacier","module":"HITMAN3.exe","sha256":contracts::GLACIER[0]}}),&mut broker).unwrap();
        let request = json!({"op":"native.facade.set_property","context":id,"selector":{"kind":"Player"},"property":"Health","value":99});
        assert!(
            engine
                .dispatch(request, &mut broker)
                .unwrap_err()
                .message
                .contains("not confirmed")
        );
        assert_eq!(broker.1, 1);
    }
}
