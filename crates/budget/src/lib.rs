//! Context budget and assembly (0002).
//!
//! Pure logic: budget formula, token counting/estimation, six-segment layout with a
//! step-frozen task card, priority slot filling, observation masking, tool-result
//! truncation and overflow decisions. No I/O; exact tokenization is injected via
//! [`Tokenizer`].

pub mod count;
pub mod estimate;
pub mod formula;
pub mod layout;
pub mod overflow;
pub mod slots;
pub mod taskcard;
pub mod text;
pub mod truncate;

pub use count::{CacheKey, CountEnv, CountParts, Counter, TokenCount, TokenizeError, Tokenizer};
pub use estimate::Estimator;
pub use formula::{Budget, BudgetParams, Tier, TierParams, WindowSource, select_window};
pub use layout::{
    Assembly, Diagnostic, EntryKind, FixedPrefix, LogEntry, MaskError, Message, ObservationInput,
    Role, StepContext, render_plain,
};
pub use overflow::{CallSignals, OverflowAction, decide};
pub use slots::{Fill, Priority, Slot, TaskTooLarge, fill};
pub use taskcard::{
    CardFact, CardFailure, CardPlanLine, CardStep, FactKind, FactLoc, TaskCard, TaskCardInput,
    build_task_card,
};
pub use truncate::{
    SearchHit, SearchLimits, Truncated, format_search, truncate_read, truncate_shell,
};
