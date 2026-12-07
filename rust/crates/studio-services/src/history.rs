use crate::{Result, assets};
use serde_json::{Value, json};
use std::collections::{HashMap, VecDeque};

#[derive(Default)]
pub struct History {
    trainer: Option<String>,
    run: Option<Value>,
    logs: VecDeque<Value>,
    observations: HashMap<String, Value>,
    states: HashMap<String, Value>,
    pending: Option<(String, String, bool)>,
    sequence: u64,
    revision: u64,
    generation: u64,
}
impl History {
    pub fn reset(&mut self, trainer: Option<String>) {
        self.trainer = trainer;
        self.run = None;
        self.logs.clear();
        self.observations.clear();
        self.states.clear();
        self.pending = None;
        self.revision += 1;
        self.generation += 1;
    }
    pub fn snapshot(&self) -> Value {
        let mut observations = self.observations.values().cloned().collect::<Vec<_>>();
        observations.sort_by_key(|v| v["revision"].as_u64());
        json!({"run":self.run,"logs":self.logs,"observations":observations,"revision":self.revision,"generation":self.generation})
    }
    pub fn states(&self) -> Vec<Value> {
        self.states.values().cloned().collect()
    }
    pub fn desired(&self, id: &str, requested: Option<bool>) -> bool {
        requested.unwrap_or_else(|| {
            !self
                .states
                .get(id)
                .is_some_and(|s| s["stateKnown"] == true && s["enabled"] == true)
        })
    }
    pub fn busy(&self) -> bool {
        self.run
            .as_ref()
            .is_some_and(|r| r["status"]["running"] == true)
    }
    pub fn begin(
        &mut self,
        trainer: &str,
        control: &str,
        name: &str,
        toggle: Option<bool>,
    ) -> Result<Value> {
        if self.trainer.as_deref() != Some(trainer) {
            return Err("The attachment changed before its script could start.".into());
        }
        if self.busy() || self.pending.is_some() {
            return Err("A script is already running. Stop it before starting another.".into());
        }
        let id = uuid::Uuid::new_v4().to_string();
        self.revision += 1;
        let run = json!({"runId":id,"trainerId":trainer,"controlId":control,"controlName":name,"startedAt":assets::now(),"status":{"running":true,"state":"starting","runId":id,"error":null},"revision":self.revision,"generation":self.generation,"toggleEnabled":toggle});
        if let Some(desired) = toggle {
            self.pending = Some((control.into(), id, desired));
            let before=self.states.entry(control.into()).or_insert_with(||json!({"controlId":control,"enabled":false,"stateKnown":false,"busy":false,"error":null}));
            before["stateKnown"] = json!(false);
            before["busy"] = json!(true);
            before["error"] = Value::Null;
        }
        self.run = Some(run.clone());
        Ok(run)
    }
    fn accepts(&self, data: &Value) -> bool {
        self.trainer.is_some()
            && self
                .run
                .as_ref()
                .is_some_and(|r| r["status"]["running"] == true && r["runId"] == data["runId"])
    }
    pub fn event(&mut self, name: &str, data: &Value) -> Option<(String, Value)> {
        if !self.accepts(data) {
            return None;
        }
        match name {
            "script.state" => {
                let mut status = data.clone();
                if let Some(error) = data["error"].as_str() {
                    status["error"] = json!(bound_log(error));
                }
                self.revision += 1;
                let run = self.run.as_mut().unwrap();
                run["status"] = status.clone();
                run["revision"] = json!(self.revision);
                if status["running"] != true
                    && let Some((control, id, desired)) = self.pending.take()
                    && status["runId"] == id
                {
                    let state = self
                        .states
                        .entry(control.clone())
                        .or_insert_with(|| json!({"controlId":control,"enabled":false}));
                    state["busy"] = json!(false);
                    if status["state"] == "completed" && status["error"].is_null() {
                        state["enabled"] = json!(desired);
                        state["stateKnown"] = json!(true);
                        state["value"] = json!(if desired {
                            "On script completed"
                        } else {
                            "Off script completed"
                        });
                        state["appliedAt"] = json!(assets::now());
                        state["error"] = Value::Null;
                    } else {
                        state["stateKnown"] = json!(false);
                        state["error"] =
                            status["error"]
                                .as_str()
                                .map(|s| json!(s))
                                .unwrap_or_else(|| {
                                    json!("The script did not complete; its game state is unknown.")
                                });
                    }
                }
                Some(("launcher.scriptRun".into(), run.clone()))
            }
            "script.log" => {
                self.sequence += 1;
                self.revision += 1;
                let run = self.run.as_ref().unwrap();
                let entry = json!({"sequence":self.sequence,"runId":run["runId"],"trainerId":run["trainerId"],"controlId":run["controlId"],"controlName":run["controlName"],"timestamp":data["timestamp"],"message":bound_log(data["message"].as_str().unwrap_or_default()),"revision":self.revision,"generation":self.generation});
                self.logs.push_back(entry.clone());
                while self.logs.len() > 200 {
                    self.logs.pop_front();
                }
                Some(("launcher.scriptLog".into(), entry))
            }
            "script.observation" => {
                let key = data["key"].as_str()?;
                if key.trim().is_empty() || key.chars().count() > 64 {
                    return None;
                }
                self.revision += 1;
                let run = self.run.as_ref().unwrap();
                let item = json!({"runId":run["runId"],"trainerId":run["trainerId"],"controlId":run["controlId"],"controlName":run["controlName"],"key":key,"label":bound(data["label"].as_str().unwrap_or_default(),128),"value":bound(data["value"].as_str().unwrap_or_default(),256),"subject":data["subject"].as_str().map(|s|bound(s,256)),"timestamp":data["timestamp"],"revision":self.revision,"generation":self.generation});
                self.observations.insert(key.into(), item.clone());
                if self.observations.len() > 64
                    && let Some(key) = self
                        .observations
                        .iter()
                        .min_by_key(|(_, v)| v["revision"].as_u64())
                        .map(|(k, _)| k.clone())
                {
                    self.observations.remove(&key);
                }
                Some(("launcher.scriptObservation".into(), item))
            }
            _ => None,
        }
    }
    pub fn forget(&mut self, id: &str) {
        self.states.remove(id);
        if self
            .pending
            .as_ref()
            .is_some_and(|(control, _, _)| control == id)
        {
            self.pending = None;
        }
    }
}
fn bound(value: &str, length: usize) -> String {
    value.chars().take(length).collect()
}
fn bound_log(value: &str) -> String {
    if value.len() <= 4096 {
        return value.into();
    }
    let mut result = String::new();
    for ch in value.chars() {
        if result.len() + ch.len_utf8() > 4093 {
            break;
        }
        result.push(ch);
    }
    result.push('…');
    result
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn late_events_cannot_rewrite_a_completed_run_or_new_attachment() {
        let mut h = History::default();
        h.reset(Some("a".into()));
        let run = h.begin("a", "c", "Control", Some(true)).unwrap();
        assert!(
            h.event(
                "script.state",
                &json!({"runId":run["runId"],"running":false,"state":"completed","error":null})
            )
            .is_some()
        );
        let finished = h.snapshot();
        assert!(
            h.event(
                "script.state",
                &json!({"runId":run["runId"],"running":true,"state":"running"})
            )
            .is_none()
        );
        assert_eq!(finished, h.snapshot());
        assert!(h.states()[0]["enabled"] == true);
        h.reset(Some("b".into()));
        assert!(
            h.event(
                "script.log",
                &json!({"runId":run["runId"],"message":"late"})
            )
            .is_none()
        );
    }
    #[test]
    fn log_bound_preserves_unicode_scalar_boundaries() {
        let text = "🎮".repeat(2000);
        let bounded = bound_log(&text);
        assert!(bounded.len() <= 4096);
        assert!(bounded.ends_with('…'));
    }
}
