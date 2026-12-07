use crate::{Result, enfusion_resources, native, operation::checkpoint, providers};
use serde::Serialize;
use serde_json::{Value, json};
use std::path::Path;

#[derive(Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Serialize)]
#[serde(rename_all = "camelCase")]
enum Kind {
    PlayerArray,
    Item,
    Resource,
    Binding,
    Type,
}

impl Kind {
    fn from_category(category: &str) -> Result<Option<Self>> {
        Ok(Some(match category {
            "all" => return Ok(None),
            "players" => Self::PlayerArray,
            "items" => Self::Item,
            "resources" => Self::Resource,
            "types" => Self::Type,
            "bindings" => Self::Binding,
            _ => return Err("Choose a valid Arma game data category.".into()),
        }))
    }
    fn keywords(self) -> &'static str {
        match self {
            Self::PlayerArray => "player players array arrays roster lists player ids",
            Self::Item => "item items id ids prefab prefabs",
            Self::Resource => "resource resources id ids",
            Self::Type => "native types classes",
            Self::Binding => "native bindings methods",
        }
    }
}

#[derive(Serialize)]
struct Row {
    kind: Kind,
    name: String,
    value: String,
    path: String,
    source: String,
    detail: String,
}

impl Row {
    fn matches(&self, words: &[(String, Option<String>)]) -> bool {
        if words.is_empty() {
            return true;
        }
        // The canonical resource reference includes its name, GUID and path.
        let text = if matches!(self.kind, Kind::Item | Kind::Resource) {
            format!("{} {} {}", self.kind.keywords(), self.source, self.detail)
        } else {
            format!(
                "{} {} {} {} {}",
                self.kind.keywords(),
                self.value,
                self.path,
                self.source,
                self.detail
            )
        };
        let text = text.to_lowercase();
        words.iter().all(|(word, compact)| {
            text.contains(word) || compact.as_ref().is_some_and(|short| text.contains(short))
        })
    }
}

#[derive(Default, Serialize)]
struct Counts {
    items: usize,
    players: usize,
    resources: usize,
    bindings: usize,
    types: usize,
}

pub(super) struct GameData {
    rows: Vec<Row>,
    counts: Counts,
    warnings: Vec<String>,
}

impl GameData {
    pub fn open(executable: &Path) -> Result<Self> {
        if !executable
            .file_name()
            .is_some_and(|name| name.eq_ignore_ascii_case("ArmaReforgerSteam.exe"))
        {
            return Err(
                "Select ArmaReforgerSteam.exe to search the installed Arma game data.".into(),
            );
        }
        let identity = native::identity(executable)?;
        if identity["kind"] != "ArmaReforgerEnfusion" {
            return Err(
                "The selected executable does not contain the expected Enfusion game markers."
                    .into(),
            );
        }
        let mut rows = Vec::new();
        let mut warnings = Vec::new();
        let sha256 = identity["sha256"]
            .as_str()
            .ok_or("Missing Enfusion executable fingerprint.")?;
        if providers::enfusion_build(sha256)?.is_some() {
            let catalog = providers::enfusion(executable)?;
            if catalog["sha256"] != identity["sha256"] {
                return Err(
                    "Arma Reforger changed during discovery. Refresh after the update finishes."
                        .into(),
                );
            }
            native_rows(&catalog, &mut rows)?;
            if !rows.iter().any(|row| row.kind == Kind::PlayerArray) {
                warnings.push("This build has no verified PlayerManager array definitions.".into());
            }
        } else {
            warnings.push(format!("This Arma build ({sha256}) has no reviewed native registration layout. Only installed resource databases are searched."));
        }
        for addon in enfusion_resources::read_install(executable, &mut warnings)? {
            for resource in addon.resources {
                let value = format!("{:016X}", resource.guid);
                let name = Path::new(&resource.path)
                    .file_stem()
                    .and_then(|s| s.to_str())
                    .unwrap_or(&resource.path)
                    .to_owned();
                let kind = if resource.is_item() {
                    Kind::Item
                } else {
                    Kind::Resource
                };
                rows.push(Row {
                    kind,
                    name,
                    detail: format!("{{{value}}}{}", resource.path),
                    value,
                    path: resource.path,
                    source: addon.name.clone(),
                });
            }
        }
        checkpoint()?;
        Ok(Self::from_rows(rows, warnings))
    }

    fn from_rows(mut rows: Vec<Row>, warnings: Vec<String>) -> Self {
        // Stable ordering keeps equal names from separate add-ons reproducible across pages.
        rows.sort_by_cached_key(|r| {
            (
                r.kind,
                r.name.to_lowercase(),
                r.path.to_lowercase(),
                r.value.clone(),
                r.source.clone(),
            )
        });
        let mut counts = Counts::default();
        for row in &rows {
            match row.kind {
                Kind::PlayerArray => counts.players += 1,
                Kind::Item => counts.items += 1,
                Kind::Resource => counts.resources += 1,
                Kind::Binding => counts.bindings += 1,
                Kind::Type => counts.types += 1,
            }
        }
        Self {
            rows,
            counts,
            warnings,
        }
    }

    pub fn search(
        &self,
        snapshot: &str,
        query: &str,
        category: &str,
        offset: usize,
    ) -> Result<Value> {
        if query.encode_utf16().count() > 256 {
            return Err("Search with up to 256 characters.".into());
        }
        let kind = Kind::from_category(category)?;
        let terms: Vec<_> = query
            .split_whitespace()
            .map(|term| {
                let word = term.to_lowercase();
                let compact = word
                    .contains('-')
                    .then(|| word.replace('-', ""))
                    .filter(|v| !v.is_empty());
                (word, compact)
            })
            .collect();
        let mut items = Vec::new();
        let mut total = 0;
        for (index, row) in self.rows.iter().enumerate() {
            if index.is_multiple_of(1024) {
                checkpoint()?;
            }
            if kind.is_none_or(|wanted| row.kind == wanted) && row.matches(&terms) {
                if total >= offset && items.len() < 100 {
                    items.push(row);
                }
                total += 1;
            }
        }
        let offset = offset.min(total);
        Ok(
            json!({"snapshotId":snapshot,"offset":offset,"total":total,"items":items,"warnings":self.warnings,"counts":self.counts}),
        )
    }
}

fn native_rows(catalog: &Value, rows: &mut Vec<Row>) -> Result<()> {
    let module = catalog["module"]
        .as_str()
        .ok_or("The Enfusion catalog lacks its source module.")?;
    for ty in catalog["types"]
        .as_array()
        .ok_or("Missing Enfusion registered types.")?
    {
        let name = ty["name"].as_str().ok_or("Missing registered type name.")?;
        let address = ty["registrationFunctionRva"]
            .as_u64()
            .ok_or("Missing type registration RVA.")?;
        rows.push(Row {
            kind: Kind::Type,
            name: name.into(),
            value: name.into(),
            path: name.into(),
            source: module.into(),
            detail: format!("Type registration at RVA 0x{address:X}"),
        });
    }
    for binding in catalog["bindings"]
        .as_array()
        .ok_or("Missing Enfusion registered bindings.")?
    {
        let name = binding["name"]
            .as_str()
            .ok_or("Missing registered binding name.")?;
        let owner = binding["declaringType"].as_str().unwrap_or_default();
        let signature = binding["scriptSignature"].as_str();
        let wrapper = binding["wrapperRva"]
            .as_u64()
            .ok_or("Missing wrapper RVA.")?;
        let population = match (owner, name, signature.is_some()) {
            ("PlayerManager", "GetPlayers", true) => Some("Connected player IDs."),
            ("PlayerManager", "GetAllPlayers", true) => {
                Some("All connected and disconnected player IDs.")
            }
            ("PlayerManager", "GetDisconnectedPlayers", true) => Some("Disconnected player IDs."),
            _ => None,
        };
        let kind = if population.is_some() {
            Kind::PlayerArray
        } else {
            Kind::Binding
        };
        let mut detail = format!(
            "{} · wrapper RVA 0x{wrapper:X}",
            signature.unwrap_or("Native registration")
        );
        if let Some(description) = population {
            detail = format!("{description} {detail}");
        }
        rows.push(Row {
            kind,
            name: name.into(),
            value: if owner.is_empty() {
                name.into()
            } else {
                format!("{owner}.{name}")
            },
            path: owner.into(),
            source: module.into(),
            detail,
        });
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    fn resource(i: usize) -> Row {
        let path = format!("Prefabs/Weapons/Rifle_AK74_{i:03}.et");
        let value = format!("{i:016X}");
        Row {
            kind: Kind::Item,
            name: format!("Rifle_AK74_{i:03}"),
            detail: format!("{{{value}}}{path}"),
            path,
            value,
            source: "data".into(),
        }
    }

    #[test]
    fn word_search_separates_player_definitions_and_finds_exact_canonical_resource_references() {
        let mut rows: Vec<_> = (1..=110).map(resource).collect();
        let bindings = json!({"module":"ArmaReforgerSteam.exe","types": [{"name":"PlayerManager","registrationFunctionRva":3}], "bindings":[
            {"declaringType":"PlayerManager","name":"GetPlayers","wrapperRva":1,"registrationRva":2,"scriptSignature":"int GetPlayers(out notnull array<int> outPlayers)"},
            {"declaringType":null,"name":"GetPlayers","wrapperRva":1,"registrationRva":3,"scriptSignature":null}
        ]});
        native_rows(&bindings, &mut rows).unwrap();
        let data = GameData::from_rows(rows, vec![]);
        let query = |category: &str, term: &str, offset| {
            data.search("sample", term, category, offset).unwrap()
        };
        let page = query("all", "", 0);
        assert_eq!(page["items"][0]["value"], "PlayerManager.GetPlayers");
        assert_eq!(page["counts"]["players"], 1);
        assert_eq!(page["counts"]["bindings"], 1);
        assert_eq!(page["items"].as_array().unwrap().len(), 100);
        assert_eq!(query("all", "  ARRAY  ROSTER ", 0)["total"], 1);
        assert_eq!(query("bindings", "GetPlayers", 0)["items"][0]["path"], "");
        assert_eq!(
            query("items", "item ID AK-74", 100)["items"]
                .as_array()
                .unwrap()
                .len(),
            10
        );
        assert_eq!(
            query(
                "items",
                "{0000000000000001}Prefabs/Weapons/Rifle_AK74_001.et",
                0
            )["total"],
            1
        );
        assert_eq!(query("items", "AK74", 999)["offset"], 110);
        assert_eq!(query("resources", "AK74", 0)["total"], 0);
        assert!(data.search("sample", "", "unrecognized", 0).is_err());
    }
}
