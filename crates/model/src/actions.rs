//! Declarative action sets, the action schema (0006 §4) and program-side validation
//! (0003 §2).
//!
//! The default schema is one flat object: `action` is an enum, every action's
//! parameters are optional properties, and only `action` is required. Which parameters
//! an action needs is checked here, after decoding; failures become structured errors
//! for L0. [`SchemaMode::OneOf`] (one object per action) and a per-call required action
//! are available through [`ActionSet::schema_with`].

use serde::{Deserialize, Serialize};
use serde_json::{Map, Value, json};

/// Notes attached to an action (0003 §2): at most this many, each this long.
pub const MAX_NOTES: usize = 3;
pub const MAX_NOTE_CHARS: usize = 300;
pub const MAX_REASON_CHARS: usize = 200;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum ParamType {
    String,
    Integer,
    Boolean,
    Enum(&'static [&'static str]),
    /// `"build"` or `"test:<filter>"` (`verify`, `step_done.check`).
    Check,
    StringArray { max_items: usize },
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct ParamDef {
    pub name: &'static str,
    pub ty: ParamType,
    pub required: bool,
    /// Whether a required string may be empty (`replace` deleting text).
    pub allow_empty: bool,
    pub max_chars: Option<usize>,
    pub description: &'static str,
}

impl ParamDef {
    pub const fn required(name: &'static str, ty: ParamType, description: &'static str) -> Self {
        Self {
            name,
            ty,
            required: true,
            allow_empty: false,
            max_chars: None,
            description,
        }
    }

    pub const fn optional(name: &'static str, ty: ParamType, description: &'static str) -> Self {
        Self {
            required: false,
            ..Self::required(name, ty, description)
        }
    }

    pub const fn allow_empty(mut self) -> Self {
        self.allow_empty = true;
        self
    }

    pub const fn max_chars(mut self, max: usize) -> Self {
        self.max_chars = Some(max);
        self
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct ActionDef {
    pub name: &'static str,
    pub description: &'static str,
    pub params: &'static [ParamDef],
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct ActionSet {
    /// Stage name, used as the schema name.
    pub name: &'static str,
    pub actions: &'static [ActionDef],
    /// Whether actions may carry `notes` (locate and execute, not clarify).
    pub notes: bool,
}

/// Which optional JSON-schema keywords go into the grammar; the limits are enforced by
/// `validate` either way. The defaults match the stage-1 probe schema, which llama.cpp
/// b11060 constrained strictly (0006 L3: `maxLength`, `maxItems`, `pattern`,
/// `additionalProperties:false`); without `maxLength` the model wrote over-long note
/// texts again and again in the stage-4 runs.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct SchemaOptions {
    pub max_length: bool,
    pub max_items: bool,
    pub additional_properties_false: bool,
}

impl Default for SchemaOptions {
    fn default() -> Self {
        Self {
            max_length: true,
            max_items: true,
            additional_properties_false: true,
        }
    }
}

/// Integer parameters (line numbers, counts, seconds) are 1..=this in the grammar, so a
/// runaway digit string cannot be decoded (seen in stage-4 runs: `start` =
/// 1000000000000000).
pub const INTEGER_MAX: u64 = 9_999_999;

/// How the action schema is shaped (0006 §4, D2). `Flat` (the MVP default, D5): one
/// object, `action` an enum, every parameter optional, required ones checked by
/// `validate`. `OneOf`: one object per action (`action` const, its required parameters
/// required), so constrained decoding enforces them (probe: strictly constrained on
/// llama.cpp b11060 + Qwythos-9B; enable per (service, model) only after that check).
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub enum SchemaMode {
    #[default]
    #[serde(rename = "flat")]
    Flat,
    #[serde(rename = "oneof")]
    OneOf,
}

impl SchemaMode {
    /// `flat` or `oneof` (case-insensitive; `oneOf`, `one_of` accepted).
    pub fn parse(text: &str) -> Option<Self> {
        match text.trim().to_ascii_lowercase().as_str() {
            "flat" => Some(Self::Flat),
            "oneof" | "one_of" | "one-of" => Some(Self::OneOf),
            _ => None,
        }
    }

    pub fn as_str(self) -> &'static str {
        match self {
            Self::Flat => "flat",
            Self::OneOf => "oneof",
        }
    }
}

fn param_schema(param: &ParamDef, options: SchemaOptions) -> Value {
    let mut prop = match param.ty {
        ParamType::String => json!({"type": "string"}),
        // The probe-validated grammar constraint (0006 L3): what `valid_check` accepts.
        Check => json!({"type": "string", "pattern": CHECK_PATTERN}),
        Integer => json!({"type": "integer", "minimum": 1, "maximum": INTEGER_MAX}),
        Boolean => json!({"type": "boolean"}),
        ParamType::Enum(values) => json!({"type": "string", "enum": values}),
        StringArray { max_items } => {
            let mut p = json!({"type": "array", "items": {"type": "string"}});
            if options.max_items {
                p["maxItems"] = json!(max_items);
            }
            p
        }
    };
    if options.max_length
        && let Some(max) = param.max_chars
    {
        prop["maxLength"] = json!(max);
    }
    prop
}

use ParamType::{Boolean, Check, Integer, StringArray};

const PATH: ParamDef = ParamDef::required("path", ParamType::String, "workspace-relative path");
const VERIFY: ParamDef = ParamDef::optional(
    "verify",
    Check,
    "\"build\" or \"test:<filter>\", run after the change applies",
);
const FINISH: ParamDef = ParamDef::optional(
    "finish",
    Boolean,
    "with verify: last change of this step",
);

const SEARCH: ActionDef = ActionDef {
    name: "search",
    description: "regex search in the workspace",
    params: &[
        ParamDef::required("pattern", ParamType::String, "regular expression"),
        ParamDef::optional("path", ParamType::String, "limit to this file or directory"),
        ParamDef::optional("glob", ParamType::String, "file name glob"),
        ParamDef::optional("files_only", Boolean, "list matching files only"),
    ],
};

const READ: ActionDef = ActionDef {
    name: "read",
    description: "read a line range of a file",
    params: &[
        PATH,
        ParamDef::optional("start", Integer, "first line, 1-based"),
        ParamDef::optional("lines", Integer, "number of lines"),
    ],
};

const NOTE: ActionDef = ActionDef {
    name: "note",
    description: "record one fact",
    params: &[
        ParamDef::required("text", ParamType::String, "the fact").max_chars(MAX_NOTE_CHARS),
        ParamDef::optional("file", ParamType::String, "file the fact is about"),
        ParamDef::optional("start", Integer, "first line"),
        ParamDef::optional("end", Integer, "last line"),
    ],
};

const DONE: ActionDef = ActionDef {
    name: "done",
    description: "finish locating; list the candidate files",
    params: &[ParamDef::required(
        "files",
        StringArray { max_items: 10 },
        "candidate files",
    ), ParamDef::optional(
        "behaviors",
        StringArray { max_items: 3 },
        "ordered milestones when requested: test_name | observable behavior",
    )],
};

const EDIT: ActionDef = ActionDef {
    name: "edit",
    description: "replace a unique snippet of a file",
    params: &[
        PATH,
        ParamDef::required("search", ParamType::String, "exact existing text"),
        ParamDef::required("replace", ParamType::String, "replacement text").allow_empty(),
        ParamDef::optional("all", Boolean, "replace every match"),
        VERIFY,
        FINISH,
    ],
};

const WRITE: ActionDef = ActionDef {
    name: "write",
    description: "create a new file",
    params: &[
        PATH,
        ParamDef::required("content", ParamType::String, "file content").allow_empty(),
        VERIFY,
        FINISH,
    ],
};

const REPLACE_LINES: ActionDef = ActionDef {
    name: "replace_lines",
    description: "replace lines start..end (numbers as last shown)",
    params: &[
        PATH,
        ParamDef::required("start", Integer, "first line to replace"),
        ParamDef::required("end", Integer, "last line to replace"),
        ParamDef::required("content", ParamType::String, "new lines; empty deletes").allow_empty(),
        VERIFY,
        FINISH,
    ],
};

const INSERT_LINES: ActionDef = ActionDef {
    name: "insert_lines",
    description: "insert lines after a line (number as last shown)",
    params: &[
        PATH,
        ParamDef::required("after", Integer, "insert after this line"),
        ParamDef::required("content", ParamType::String, "lines to insert"),
        VERIFY,
        FINISH,
    ],
};

const SHELL: ActionDef = ActionDef {
    name: "shell",
    description: "run a command in the workspace root",
    params: &[
        ParamDef::required("command", ParamType::String, "command line"),
        ParamDef::optional("timeout", Integer, "seconds"),
    ],
};

const STEP_DONE: ActionDef = ActionDef {
    name: "step_done",
    description: "declare the step complete",
    params: &[ParamDef::optional(
        "check",
        Check,
        "\"build\" or \"test:<filter>\"",
    )],
};

const DEFINE: ActionDef = ActionDef {
    name: "define",
    description: "define the task",
    params: &[
        ParamDef::required("goal", ParamType::String, "the goal").max_chars(300),
        ParamDef::required(
            "acceptance",
            StringArray { max_items: 5 },
            "checkable acceptance criteria",
        ),
        ParamDef::required("size", ParamType::Enum(&["trivial", "normal"]), "task size"),
        ParamDef::optional(
            "files_hint",
            StringArray { max_items: 10 },
            "files likely involved",
        ),
        ParamDef::optional(
            "questions",
            StringArray { max_items: 3 },
            "questions for the user",
        ),
    ],
};

/// MVP locate stage (0003 §3.2).
pub const LOCATE_ACTIONS: ActionSet = ActionSet {
    name: "locate",
    actions: &[SEARCH, READ, NOTE, DONE],
    notes: true,
};

/// MVP execute stage (0003 §3.4).
pub const EXECUTE_ACTIONS: ActionSet = ActionSet {
    name: "execute",
    // Flat-schema properties keep first-seen order, which is the order the model writes
    // them: NOTE brings `end` and INSERT_LINES `after` before any `content`.
    actions: &[READ, SEARCH, NOTE, EDIT, INSERT_LINES, REPLACE_LINES, WRITE, SHELL, STEP_DONE],
    notes: true,
};

/// Clarify stage (0003 §3.1).
pub const CLARIFY_ACTIONS: ActionSet = ActionSet {
    name: "clarify",
    actions: &[DEFINE],
    notes: false,
};

/// One structured validation failure, fed back to the model (L0).
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct ValidationError {
    /// `action`, a parameter name, or `notes[i]`.
    pub field: String,
    /// `not_object`, `missing_action`, `unknown_action`, `missing_param`,
    /// `empty_param`, `wrong_type`, `bad_value`, `too_long`, `too_many`.
    pub code: String,
    pub message: String,
}

impl ValidationError {
    fn new(field: impl Into<String>, code: &str, message: impl Into<String>) -> Self {
        Self {
            field: field.into(),
            code: code.into(),
            message: message.into(),
        }
    }
}

#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct Note {
    pub text: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub file: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub start: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub end: Option<u64>,
}

/// An action that passed validation; only its own parameters are kept.
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct ValidatedAction {
    pub action: String,
    pub params: Map<String, Value>,
    pub reason: Option<String>,
    pub notes: Vec<Note>,
    /// Notes dropped individually; the main action is unaffected (0003 §2).
    pub note_errors: Vec<ValidationError>,
    /// Non-null fields that belong to no parameter of this action; ignored.
    pub ignored_fields: Vec<String>,
}

impl ValidatedAction {
    /// The normalized action object (as logged by the `action` event).
    pub fn to_value(&self) -> Value {
        let mut object = Map::new();
        object.insert("action".into(), json!(self.action));
        if let Some(reason) = &self.reason {
            object.insert("reason".into(), json!(reason));
        }
        object.extend(self.params.clone());
        if !self.notes.is_empty() {
            object.insert("notes".into(), json!(self.notes));
        }
        Value::Object(object)
    }

    pub fn str(&self, name: &str) -> Option<&str> {
        self.params.get(name).and_then(Value::as_str)
    }
}

impl ActionSet {
    pub fn get(&self, name: &str) -> Option<&'static ActionDef> {
        self.actions.iter().find(|a| a.name == name)
    }

    /// Parameters merged by name across actions, in first-seen order.
    fn merged_params(&self) -> Vec<&'static ParamDef> {
        let mut merged: Vec<&'static ParamDef> = Vec::new();
        for action in self.actions {
            for param in action.params {
                match merged.iter().find(|p| p.name == param.name) {
                    Some(existing) => debug_assert_eq!(
                        schema_type(existing.ty),
                        schema_type(param.ty),
                        "parameter `{}` has conflicting types",
                        param.name
                    ),
                    None => merged.push(param),
                }
            }
        }
        merged
    }

    /// The flat schema of 0006 §4.
    pub fn schema(&self, options: SchemaOptions) -> Value {
        let mut properties = Map::new();
        let names: Vec<&str> = self.actions.iter().map(|a| a.name).collect();
        properties.insert("action".into(), json!({"type": "string", "enum": names}));
        for param in self.merged_params() {
            properties.insert(param.name.into(), param_schema(param, options));
        }
        self.extras(&mut properties, options);
        let mut schema = json!({
            "type": "object",
            "properties": properties,
            "required": ["action"]
        });
        if options.additional_properties_false {
            schema["additionalProperties"] = json!(false);
        }
        schema
    }

    /// The schema for `mode` (0006 D2). `require` narrows it to that one action, with
    /// its required parameters required (e.g. a retry after a missing parameter); an
    /// unknown name is ignored.
    pub fn schema_with(
        &self,
        mode: SchemaMode,
        options: SchemaOptions,
        require: Option<&str>,
    ) -> Value {
        self.schema_requiring(mode, options, require, false)
    }

    /// [`Self::schema_with`]; `require_notes` additionally makes `notes` required with at
    /// least one item, each item with `text`, `file`, `start` and `end` (the forced
    /// wrap-up of locate, 0003 §6). Ignored when the set has no `notes`.
    pub fn schema_requiring(
        &self,
        mode: SchemaMode,
        options: SchemaOptions,
        require: Option<&str>,
        require_notes: bool,
    ) -> Value {
        let mut schema = self.schema_base(mode, options, require);
        if require_notes && self.notes {
            let objects: Vec<&mut Value> = if schema.get("oneOf").is_some() {
                schema["oneOf"]
                    .as_array_mut()
                    .map(|v| v.iter_mut().collect())
                    .unwrap_or_default()
            } else {
                vec![&mut schema]
            };
            for object in objects {
                let Some(notes) = object.pointer_mut("/properties/notes") else {
                    continue;
                };
                notes["minItems"] = json!(1);
                notes["items"]["required"] = json!(["text", "file", "start", "end"]);
                if let Some(Value::Array(required)) = object.get_mut("required")
                    && !required.contains(&json!("notes"))
                {
                    required.push(json!("notes"));
                }
            }
        }
        schema
    }

    fn schema_base(&self, mode: SchemaMode, options: SchemaOptions, require: Option<&str>) -> Value {
        if let Some(def) = require.and_then(|name| self.get(name)) {
            return self.variant(def, options);
        }
        match mode {
            SchemaMode::Flat => self.schema(options),
            SchemaMode::OneOf => json!({
                "oneOf": self
                    .actions
                    .iter()
                    .map(|def| self.variant(def, options))
                    .collect::<Vec<_>>()
            }),
        }
    }

    /// One action's object: `action` const, its parameters (required ones required),
    /// plus the optional `notes` / `reason`.
    fn variant(&self, def: &ActionDef, options: SchemaOptions) -> Value {
        let mut properties = Map::new();
        properties.insert("action".into(), json!({"const": def.name}));
        let mut required = vec![json!("action")];
        for param in def.params {
            properties.insert(param.name.into(), param_schema(param, options));
            if param.required {
                required.push(json!(param.name));
            }
        }
        self.extras(&mut properties, options);
        let mut schema = json!({
            "type": "object",
            "properties": properties,
            "required": required
        });
        if options.additional_properties_false {
            schema["additionalProperties"] = json!(false);
        }
        schema
    }

    /// `notes` (when the set allows them) and `reason`.
    fn extras(&self, properties: &mut Map<String, Value>, options: SchemaOptions) {
        if self.notes {
            let mut text = json!({"type": "string"});
            if options.max_length {
                text["maxLength"] = json!(MAX_NOTE_CHARS);
            }
            let mut item = json!({
                "type": "object",
                "properties": {
                    "text": text,
                    "file": {"type": "string"},
                    "start": {"type": "integer", "minimum": 1, "maximum": INTEGER_MAX},
                    "end": {"type": "integer", "minimum": 1, "maximum": INTEGER_MAX}
                },
                "required": ["text"]
            });
            if options.additional_properties_false {
                item["additionalProperties"] = json!(false);
            }
            let mut notes = json!({"type": "array", "items": item});
            if options.max_items {
                notes["maxItems"] = json!(MAX_NOTES);
            }
            properties.insert("notes".into(), notes);
        }
        let mut reason = json!({"type": "string"});
        if options.max_length {
            reason["maxLength"] = json!(MAX_REASON_CHARS);
        }
        properties.insert("reason".into(), reason);
    }

    /// A compact listing for the stage prompt: the schema itself only constrains
    /// decoding and is not shown to the model. `*` marks required parameters.
    pub fn describe(&self) -> String {
        let mut out = String::new();
        for action in self.actions {
            let params: Vec<String> = action
                .params
                .iter()
                .map(|p| {
                    let ty = match p.ty {
                        ParamType::String => String::new(),
                        Integer => ":int".into(),
                        Boolean => ":bool".into(),
                        ParamType::Enum(values) => format!(":{}", values.join("|")),
                        Check => ":build|test:<filter>".into(),
                        StringArray { max_items } => format!(":[string]<={max_items}"),
                    };
                    format!("{}{}{ty}", p.name, if p.required { "*" } else { "" })
                })
                .collect();
            out.push_str(&format!(
                "{}({}) - {}\n",
                action.name,
                params.join(", "),
                action.description
            ));
        }
        out
    }

    /// Program-side validation (0003 §2). Wrong notes are dropped one by one; anything
    /// wrong with the main action fails the whole action.
    pub fn validate(&self, value: &Value) -> Result<ValidatedAction, Vec<ValidationError>> {
        let Some(object) = value.as_object() else {
            return Err(vec![ValidationError::new(
                "action",
                "not_object",
                "the reply must be one JSON object",
            )]);
        };
        let allowed = || {
            self.actions
                .iter()
                .map(|a| a.name)
                .collect::<Vec<_>>()
                .join(", ")
        };
        let name = match object.get("action").and_then(Value::as_str) {
            Some(name) => name.trim(),
            None => {
                return Err(vec![ValidationError::new(
                    "action",
                    "missing_action",
                    format!("`action` is required; one of: {}", allowed()),
                )]);
            }
        };
        let Some(def) = self.get(name) else {
            return Err(vec![ValidationError::new(
                "action",
                "unknown_action",
                format!("action `{name}` is not available here; one of: {}", allowed()),
            )]);
        };
        let mut errors = Vec::new();
        let mut params = Map::new();
        for param in def.params {
            let value = object.get(param.name).filter(|v| !v.is_null());
            let Some(value) = value else {
                if param.required {
                    errors.push(ValidationError::new(
                        param.name,
                        "missing_param",
                        format!("`{}` needs `{}`", def.name, param.name),
                    ));
                }
                continue;
            };
            match check_param(param, value) {
                Ok(Value::Null) => {}
                Ok(normalized) => {
                    params.insert(param.name.into(), normalized);
                }
                Err(error) => errors.push(error),
            }
        }
        if !errors.is_empty() {
            return Err(errors);
        }
        let reason = object
            .get("reason")
            .and_then(Value::as_str)
            .map(|r| r.chars().take(MAX_REASON_CHARS).collect::<String>())
            .filter(|r| !r.trim().is_empty());
        let (notes, note_errors) = if self.notes {
            validate_notes(object.get("notes"))
        } else {
            (Vec::new(), Vec::new())
        };
        let ignored_fields = object
            .iter()
            .filter(|(key, v)| {
                !v.is_null()
                    && !matches!(key.as_str(), "action" | "reason")
                    && !(self.notes && key.as_str() == "notes")
                    && !def.params.iter().any(|p| p.name == key.as_str())
            })
            .map(|(key, _)| key.clone())
            .collect();
        Ok(ValidatedAction {
            action: def.name.into(),
            params,
            reason,
            notes,
            note_errors,
            ignored_fields,
        })
    }
}

fn schema_type(ty: ParamType) -> &'static str {
    match ty {
        ParamType::String | Check | ParamType::Enum(_) => "string",
        Integer => "integer",
        Boolean => "boolean",
        StringArray { .. } => "array",
    }
}

/// Checks one parameter. Text-mode replies get lenient coercion of `"40"` and
/// `"true"`; the normalized value is returned.
fn check_param(param: &ParamDef, value: &Value) -> Result<Value, ValidationError> {
    let wrong = |expected: &str| {
        ValidationError::new(
            param.name,
            "wrong_type",
            format!("`{}` must be {expected}", param.name),
        )
    };
    match param.ty {
        ParamType::String | Check | ParamType::Enum(_) => {
            let text = value.as_str().ok_or_else(|| wrong("a string"))?;
            if text.trim().is_empty() && !param.allow_empty {
                // Constrained decoding may fill optional strings with "": same as absent.
                if !param.required {
                    return Ok(Value::Null);
                }
                return Err(ValidationError::new(
                    param.name,
                    "empty_param",
                    format!("`{}` must not be empty", param.name),
                ));
            }
            if let Some(max) = param.max_chars
                && text.chars().count() > max
            {
                return Err(ValidationError::new(
                    param.name,
                    "too_long",
                    format!("`{}` is limited to {max} characters", param.name),
                ));
            }
            match param.ty {
                Check if !valid_check(text) => Err(ValidationError::new(
                    param.name,
                    "bad_value",
                    format!("`{}` must be \"build\" or \"test:<filter>\"", param.name),
                )),
                ParamType::Enum(values) if !values.contains(&text) => Err(ValidationError::new(
                    param.name,
                    "bad_value",
                    format!("`{}` must be one of: {}", param.name, values.join(", ")),
                )),
                _ => Ok(Value::String(text.to_owned())),
            }
        }
        Integer => match value {
            Value::Number(n) if n.as_i64().is_some() => Ok(value.clone()),
            Value::Number(n) if n.as_f64().is_some_and(|f| f.fract() == 0.0) => {
                Ok(json!(n.as_f64().unwrap_or_default() as i64))
            }
            Value::String(s) => s
                .trim()
                .parse::<i64>()
                .map(|n| json!(n))
                .map_err(|_| wrong("an integer")),
            _ => Err(wrong("an integer")),
        },
        Boolean => match value {
            Value::Bool(_) => Ok(value.clone()),
            Value::String(s) if s.eq_ignore_ascii_case("true") => Ok(json!(true)),
            Value::String(s) if s.eq_ignore_ascii_case("false") => Ok(json!(false)),
            _ => Err(wrong("true or false")),
        },
        StringArray { max_items } => {
            let items = value.as_array().ok_or_else(|| wrong("an array of strings"))?;
            if items.len() > max_items {
                return Err(ValidationError::new(
                    param.name,
                    "too_many",
                    format!("`{}` allows at most {max_items} items", param.name),
                ));
            }
            let strings: Option<Vec<&str>> = items.iter().map(Value::as_str).collect();
            let strings = strings.ok_or_else(|| wrong("an array of strings"))?;
            let kept: Vec<&str> = strings.into_iter().filter(|s| !s.trim().is_empty()).collect();
            if param.required && kept.is_empty() && !param.allow_empty {
                return Err(ValidationError::new(
                    param.name,
                    "empty_param",
                    format!("`{}` must list at least one item", param.name),
                ));
            }
            Ok(json!(kept))
        }
    }
}

/// The JSON-schema `pattern` of a `Check` parameter (as in the stage-1 probe schema).
pub const CHECK_PATTERN: &str = "^(build|test:.+)$";

/// `"build"` or `"test:<non-empty filter>"`.
pub fn valid_check(text: &str) -> bool {
    text == "build"
        || text
            .strip_prefix("test:")
            .is_some_and(|filter| !filter.trim().is_empty())
}

fn validate_notes(value: Option<&Value>) -> (Vec<Note>, Vec<ValidationError>) {
    let mut notes = Vec::new();
    let mut errors = Vec::new();
    let Some(value) = value.filter(|v| !v.is_null()) else {
        return (notes, errors);
    };
    let Some(items) = value.as_array() else {
        errors.push(ValidationError::new(
            "notes",
            "wrong_type",
            "`notes` must be an array; all notes dropped",
        ));
        return (notes, errors);
    };
    for (i, item) in items.iter().enumerate() {
        let field = format!("notes[{i}]");
        if i >= MAX_NOTES {
            errors.push(ValidationError::new(
                field,
                "too_many",
                format!("at most {MAX_NOTES} notes; this one was dropped"),
            ));
            continue;
        }
        match check_note(item) {
            Ok(note) => notes.push(note),
            Err(message) => errors.push(ValidationError::new(
                field,
                "bad_value",
                format!("{message}; this note was dropped"),
            )),
        }
    }
    (notes, errors)
}

fn check_note(item: &Value) -> Result<Note, String> {
    let object = item.as_object().ok_or("a note must be an object")?;
    let text = object
        .get("text")
        .and_then(Value::as_str)
        .map(str::trim)
        .filter(|t| !t.is_empty())
        .ok_or("a note needs `text`")?;
    if text.chars().count() > MAX_NOTE_CHARS {
        return Err(format!("note text is limited to {MAX_NOTE_CHARS} characters"));
    }
    let line = |key: &str| -> Result<Option<u64>, String> {
        match object.get(key) {
            None | Some(Value::Null) => Ok(None),
            Some(Value::Number(n)) => n
                .as_u64()
                .filter(|n| *n >= 1)
                .map(Some)
                .ok_or_else(|| format!("`{key}` must be a positive line number")),
            Some(Value::String(s)) => s
                .trim()
                .parse::<u64>()
                .ok()
                .filter(|n| *n >= 1)
                .map(Some)
                .ok_or_else(|| format!("`{key}` must be a positive line number")),
            Some(_) => Err(format!("`{key}` must be a positive line number")),
        }
    };
    let start = line("start")?;
    let end = line("end")?;
    if let (Some(start), Some(end)) = (start, end)
        && end < start
    {
        return Err("`end` is before `start`".into());
    }
    let file = match object.get("file") {
        None | Some(Value::Null) => None,
        Some(Value::String(s)) if s.trim().is_empty() => None,
        Some(Value::String(s)) => Some(s.trim().to_owned()),
        Some(_) => return Err("`file` must be a string".into()),
    };
    Ok(Note {
        text: text.to_owned(),
        file,
        start,
        end,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn locate_schema_is_flat() {
        let schema = LOCATE_ACTIONS.schema(SchemaOptions::default());
        assert_eq!(schema["type"], "object");
        assert_eq!(schema["required"], json!(["action"]));
        assert_eq!(schema["additionalProperties"], json!(false));
        assert_eq!(
            schema["properties"]["action"]["enum"],
            json!(["search", "read", "note", "done"])
        );
        let props = schema["properties"].as_object().unwrap();
        let keys: Vec<&str> = props.keys().map(String::as_str).collect();
        // serde_json without preserve_order sorts keys; membership is what matters.
        for key in [
            "action", "pattern", "path", "glob", "files_only", "start", "lines", "text",
            "file", "end", "files", "behaviors", "notes", "reason",
        ] {
            assert!(keys.contains(&key), "missing {key}");
        }
        assert_eq!(props.len(), 14);
        assert_eq!(props["behaviors"]["maxItems"], 3);
        assert_eq!(props["start"]["type"], "integer");
        assert_eq!(
            (&props["start"]["minimum"], &props["start"]["maximum"]),
            (&json!(1), &json!(INTEGER_MAX))
        );
        assert_eq!(props["files"]["maxItems"], 10);
        assert_eq!(props["notes"]["maxItems"], 3);
        assert_eq!(props["notes"]["items"]["required"], json!(["text"]));
        // Defaults follow the probe schema: lengths are grammar-enforced.
        assert_eq!(props["text"]["maxLength"], MAX_NOTE_CHARS);
        assert_eq!(props["reason"]["maxLength"], MAX_REASON_CHARS);
        let off = SchemaOptions {
            max_length: false,
            ..SchemaOptions::default()
        };
        assert!(LOCATE_ACTIONS.schema(off)["properties"]["text"].get("maxLength").is_none());
    }

    #[test]
    fn schema_options_add_max_length() {
        let options = SchemaOptions {
            max_length: true,
            max_items: false,
            additional_properties_false: false,
        };
        let schema = EXECUTE_ACTIONS.schema(options);
        let props = &schema["properties"];
        assert_eq!(props["notes"]["items"]["properties"]["text"]["maxLength"], 300);
        assert_eq!(props["reason"]["maxLength"], 200);
        assert!(props["notes"].get("maxItems").is_none());
        assert!(schema.get("additionalProperties").is_none());
        assert_eq!(props["verify"]["type"], "string");
        // Grammar-enforced like `valid_check` (the probe-validated pattern).
        assert_eq!(props["verify"]["pattern"], CHECK_PATTERN);
        let re = regex::Regex::new(CHECK_PATTERN).unwrap();
        for (text, ok) in [("build", true), ("test:config", true), ("test:", false), ("build:x", false)] {
            assert_eq!(re.is_match(text), ok, "{text}");
            assert_eq!(valid_check(text), ok, "{text}");
        }
        assert_eq!(props["finish"]["type"], "boolean");
    }

    #[test]
    fn constant_sets_have_consistent_param_types() {
        for set in [LOCATE_ACTIONS, EXECUTE_ACTIONS, CLARIFY_ACTIONS] {
            let mut seen: Vec<(&str, &str)> = Vec::new();
            for action in set.actions {
                for p in action.params {
                    let ty = schema_type(p.ty);
                    if let Some((_, other)) = seen.iter().find(|(n, _)| *n == p.name) {
                        assert_eq!(*other, ty, "{} in {}", p.name, set.name);
                    } else {
                        seen.push((p.name, ty));
                    }
                }
            }
        }
        assert!(CLARIFY_ACTIONS.schema(SchemaOptions::default())["properties"]
            .get("notes")
            .is_none());
    }

    #[test]
    fn oneof_schema_and_required_action() {
        let options = SchemaOptions::default();
        // llama.cpp decodes object properties in schema order, so the serialized order
        // must be the declaration order (search before replace), not alphabetical.
        let flat = serde_json::to_string(&EXECUTE_ACTIONS.schema(options)).unwrap();
        let oneof =
            serde_json::to_string(&EXECUTE_ACTIONS.schema_with(SchemaMode::OneOf, options, None))
                .unwrap();
        for text in [&flat, &oneof] {
            let at = |key: &str| text.find(&format!("\"{key}\":")).unwrap();
            assert!(at("action") < at("path") && at("path") < at("search"));
            assert!(at("search") < at("replace") && at("replace") < at("verify"));
        }
        // Line numbers come before the new text, so they are decided first.
        let at = |key: &str| flat.find(&format!("\"{key}\":")).unwrap();
        assert!(at("start") < at("content") && at("end") < at("content") && at("after") < at("content"));
        assert_eq!(
            EXECUTE_ACTIONS.schema_with(SchemaMode::Flat, options, None),
            EXECUTE_ACTIONS.schema(options)
        );
        let schema = EXECUTE_ACTIONS.schema_with(SchemaMode::OneOf, options, None);
        let variants = schema["oneOf"].as_array().unwrap();
        assert_eq!(variants.len(), EXECUTE_ACTIONS.actions.len());
        let edit = variants
            .iter()
            .find(|v| v["properties"]["action"]["const"] == "edit")
            .unwrap();
        assert_eq!(edit["required"], json!(["action", "path", "search", "replace"]));
        assert_eq!(edit["additionalProperties"], json!(false));
        for key in ["notes", "reason", "verify", "finish", "all"] {
            assert!(edit["properties"].get(key).is_some(), "{key}");
        }
        assert!(edit["properties"].get("pattern").is_none());
        // `require` narrows either mode to that action's variant; unknown names are ignored.
        for mode in [SchemaMode::Flat, SchemaMode::OneOf] {
            assert_eq!(EXECUTE_ACTIONS.schema_with(mode, options, Some("edit")), *edit);
        }
        assert_eq!(
            EXECUTE_ACTIONS.schema_with(SchemaMode::Flat, options, Some("nope")),
            EXECUTE_ACTIONS.schema(options)
        );
        // Forced wrap-up: `done` with at least one located note.
        let forced = LOCATE_ACTIONS.schema_requiring(SchemaMode::Flat, options, Some("done"), true);
        assert_eq!(forced["properties"]["action"]["const"], "done");
        assert!(forced["required"].as_array().unwrap().contains(&json!("notes")));
        assert_eq!(forced["properties"]["notes"]["minItems"], 1);
        assert_eq!(
            forced["properties"]["notes"]["items"]["required"],
            json!(["text", "file", "start", "end"])
        );
        assert_eq!(
            LOCATE_ACTIONS.schema_requiring(SchemaMode::Flat, options, Some("done"), false),
            LOCATE_ACTIONS.schema_with(SchemaMode::Flat, options, Some("done"))
        );
        let clarify = CLARIFY_ACTIONS.schema_with(SchemaMode::OneOf, options, None);
        assert!(clarify["oneOf"][0]["properties"].get("notes").is_none());
        assert_eq!(SchemaMode::parse("oneOf"), Some(SchemaMode::OneOf));
        assert_eq!(SchemaMode::parse("FLAT"), Some(SchemaMode::Flat));
        assert_eq!(SchemaMode::parse("tools"), None);
    }

    #[test]
    fn validates_and_normalizes_an_edit() {
        let value = json!({
            "action": "edit", "path": "src/a.rs", "search": "x", "replace": "",
            "verify": "test:config", "finish": "true", "pattern": null,
            "lines": 5, "reason": "fix",
            "notes": [{"text": "F", "file": "src/a.rs", "start": "3", "end": 4}]
        });
        let action = EXECUTE_ACTIONS.validate(&value).unwrap();
        assert_eq!(action.action, "edit");
        assert_eq!(action.params["finish"], json!(true));
        assert_eq!(action.params["replace"], json!(""));
        assert!(!action.params.contains_key("lines"));
        assert_eq!(action.ignored_fields, vec!["lines".to_owned()]);
        assert_eq!(action.notes[0].start, Some(3));
        assert_eq!(action.reason.as_deref(), Some("fix"));
        assert_eq!(action.to_value()["verify"], "test:config");
    }

    #[test]
    fn missing_and_wrong_params_are_reported_together() {
        let value = json!({"action": "edit", "path": 3, "replace": "y", "verify": "lint"});
        let errors = EXECUTE_ACTIONS.validate(&value).unwrap_err();
        let codes: Vec<(&str, &str)> = errors
            .iter()
            .map(|e| (e.field.as_str(), e.code.as_str()))
            .collect();
        assert_eq!(
            codes,
            vec![
                ("path", "wrong_type"),
                ("search", "missing_param"),
                ("verify", "bad_value")
            ]
        );
    }

    #[test]
    fn unknown_and_missing_action() {
        let err = LOCATE_ACTIONS.validate(&json!({"action": "edit"})).unwrap_err();
        assert_eq!(err[0].code, "unknown_action");
        assert!(err[0].message.contains("search, read, note, done"));
        let err = LOCATE_ACTIONS.validate(&json!({"path": "a"})).unwrap_err();
        assert_eq!(err[0].code, "missing_action");
        let err = LOCATE_ACTIONS.validate(&json!([1])).unwrap_err();
        assert_eq!(err[0].code, "not_object");
        let err = LOCATE_ACTIONS
            .validate(&json!({"action": "done", "files": []}))
            .unwrap_err();
        assert_eq!(err[0].code, "empty_param");
    }

    #[test]
    fn bad_notes_are_dropped_individually() {
        let value = json!({
            "action": "search", "pattern": "fn main",
            "notes": [
                {"text": "ok"},
                {"text": ""},
                {"text": "x".repeat(301)},
                {"text": "fourth"}
            ]
        });
        let action = LOCATE_ACTIONS.validate(&value).unwrap();
        assert_eq!(action.notes.len(), 1);
        let fields: Vec<&str> = action.note_errors.iter().map(|e| e.field.as_str()).collect();
        assert_eq!(fields, vec!["notes[1]", "notes[2]", "notes[3]"]);
    }

    #[test]
    fn check_values() {
        assert!(valid_check("build"));
        assert!(valid_check("test:config::parse"));
        assert!(!valid_check("test:"));
        assert!(!valid_check("lint"));
        let ok = EXECUTE_ACTIONS.validate(&json!({"action": "step_done"})).unwrap();
        assert!(ok.params.is_empty());
    }

    #[test]
    fn describe_lists_required_params() {
        let text = LOCATE_ACTIONS.describe();
        assert!(text.contains("read(path*, start:int, lines:int)"));
        assert!(text.contains("done(files*:[string]<=10, behaviors:[string]<=3)"));
    }
}
