//! Native application services. All storage mutations use bounded inputs and atomic replacement.
pub mod archive;
pub mod assets;
pub mod drafts;
pub mod files;
pub mod helper_assets;
pub mod helpers;
pub mod history;
pub mod host;
pub mod io;
pub mod package;
pub mod platform;
pub mod portable;
pub mod publication;
pub mod server;
pub mod settings;
pub mod storage;
pub mod validation;

use serde_json::{Value, json};

pub type Result<T> = std::result::Result<T, String>;

pub fn string<'a>(value: &'a Value, name: &str) -> Result<&'a str> {
    value
        .get(name)
        .and_then(Value::as_str)
        .ok_or_else(|| format!("Missing string: {name}"))
}

pub fn array<'a>(value: &'a Value, name: &str) -> Result<&'a Vec<Value>> {
    value
        .get(name)
        .and_then(Value::as_array)
        .ok_or_else(|| format!("Missing array: {name}"))
}

pub fn dispatch(request: &Value) -> Result<Value> {
    if request["schemaVersion"].as_u64() != Some(1) {
        return Err("Unsupported native services protocol.".into());
    }
    let args = &request["parameters"];
    match string(request, "operation")? {
        "backend.info" => Ok(json!({"implementation":"rust-native","protocol":1})),
        "library.load" => storage::load(args),
        "library.save" => storage::save(args),
        "library.backup" => storage::backup(args),
        "library.restore" => storage::restore(args),
        "library.validate" => {
            validation::document(&args["document"])?;
            Ok(Value::Null)
        }
        "publication.publish" => publication::publish(args),
        "publication.load" => publication::load(args),
        "publication.list" => publication::list(args),
        "publication.unpublish" => publication::unpublish(args),
        "publication.validate" => {
            validation::profile(&args["profile"], true)?;
            Ok(Value::Null)
        }
        "package.export" => package::export(args),
        "package.import" => package::import(args),
        "package.duplicate" => package::duplicate(args),
        "portable.validate" => portable::validate(args, &mut portable::NoCompiler),
        "portable.build" => portable::build(args, &mut portable::NoCompiler),
        "portable.manifest" => portable::manifest(args),
        "portable.extract" => portable::extract(args),
        name if name.starts_with("portable.settings.") => settings::dispatch(name, args),
        name if name.starts_with("drafts.") => drafts::dispatch(name, args),
        "helper.register" => helper_assets::register(args),
        "files.validate" => {
            files::validate(array(args, "files")?)?;
            Ok(Value::Null)
        }
        "files.verify" => {
            for file in array(args, "files")? {
                files::verify(file)?;
            }
            Ok(Value::Null)
        }
        "files.import" => files::import(args),
        "files.copy" => files::copy(
            array(args, "files")?,
            std::path::Path::new(string(args, "destination")?),
        ),
        "files.find" => files::find(args),
        "files.safeRelative" => Ok(Value::Bool(io::safe_relative(string(args, "path")?))),
        "fingerprint" => Ok(Value::String(io::file_hash(
            std::path::Path::new(string(args, "path")?),
            u64::MAX,
        )?)),
        name => Err(format!("Unknown native service operation: {name}")),
    }
}
