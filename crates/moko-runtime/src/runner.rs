use crate::{EffectExecutor, ExecutorError, PlatformAdapter};
use chrono::Utc;
use moko_protocol::{
    AdapterState, AuditEvent, AuditEventKind, Decision, PlatformDraft, PlatformId, TaskId,
    TaskResult, TaskStatus, ValidationIssue,
};
use serde::Serialize;
use serde_json::json;
use std::time::Duration;
use tokio::sync::Mutex;
use tokio_util::sync::CancellationToken;

#[derive(Debug, Clone)]
pub struct RunLimits {
    pub max_steps: u32,
    pub observation_timeout: Duration,
    pub default_action_timeout: Duration,
}

impl Default for RunLimits {
    fn default() -> Self {
        Self {
            max_steps: 100,
            observation_timeout: Duration::from_secs(25),
            default_action_timeout: Duration::from_secs(30),
        }
    }
}

/// Executes at most one OS-input task at a time. Queued tasks retain independent state.
pub struct SerialRunner {
    gate: Mutex<()>,
    limits: RunLimits,
}

impl SerialRunner {
    pub fn new(limits: RunLimits) -> Self {
        Self {
            gate: Mutex::new(()),
            limits,
        }
    }

    pub async fn run(
        &self,
        adapter: &dyn PlatformAdapter,
        executor: &dyn EffectExecutor,
        draft: PlatformDraft,
        cancellation: CancellationToken,
    ) -> TaskResult {
        let task_id = TaskId::new();
        let platform_id = draft.platform_id.clone();
        let initial_state = adapter.initial_state(&draft);
        let validation_issues = adapter.validate(&draft);
        let mut events = Vec::new();

        if !validation_issues.is_empty() {
            return result(
                task_id,
                platform_id,
                TaskStatus::Failed,
                initial_state,
                Some("Platform draft validation failed".to_owned()),
                validation_issues,
                events,
            );
        }

        let _gate = tokio::select! {
            guard = self.gate.lock() => guard,
            _ = cancellation.cancelled() => {
                events.push(event(0, AuditEventKind::Cancelled, json!({"stage": "queued"})));
                return result(
                    task_id,
                    platform_id,
                    TaskStatus::Cancelled,
                    initial_state,
                    Some("Task was cancelled before acquiring the input gate".to_owned()),
                    Vec::new(),
                    events,
                );
            }
        };

        let entry_url = adapter.entry_url(&initial_state);
        if let Err(error) = executor.before_task(entry_url.as_deref()).await {
            return executor_result(
                task_id,
                platform_id,
                initial_state,
                false,
                events,
                &error,
                "Task activation failed",
            );
        }

        let mut state = initial_state;
        let mut steps = 0;
        let mut commit_attempted = false;

        loop {
            if cancellation.is_cancelled() {
                return interrupted_result(
                    task_id,
                    platform_id,
                    state,
                    commit_attempted,
                    events,
                    "Task was cancelled before observation",
                );
            }

            let observation = {
                let query = adapter.observation_query(&state);
                let mut observation_future = executor.observe_with_query(&query);
                tokio::select! {
                    _ = cancellation.cancelled() => {
                        return interrupted_result(
                            task_id,
                            platform_id,
                            state,
                            commit_attempted,
                            events,
                            "Task was cancelled during observation",
                        );
                    }
                    observed = tokio::time::timeout(self.limits.observation_timeout, &mut observation_future) => {
                        match observed {
                            Ok(Ok(observation)) => observation,
                            Ok(Err(error)) => {
                                return executor_result(
                                    task_id,
                                    platform_id,
                                    state,
                                    commit_attempted,
                                    events,
                                    &error,
                                    "Observation failed",
                                );
                            }
                            Err(_) => {
                                return operational_result(
                                    task_id,
                                    platform_id,
                                    state,
                                    commit_attempted,
                                    events,
                                    "Observation timed out",
                                );
                            }
                        }
                    }
                }
            };

            events.push(event(
                events.len() as u64,
                AuditEventKind::Observation,
                &observation,
            ));

            let decision = match adapter.next(&state, &observation) {
                Ok(decision) => decision,
                Err(error) => {
                    return operational_result(
                        task_id,
                        platform_id,
                        state,
                        commit_attempted,
                        events,
                        format!("Adapter failed: {error}"),
                    );
                }
            };

            match decision {
                Decision::Succeeded { state, summary } => {
                    return result(
                        task_id,
                        platform_id,
                        TaskStatus::Succeeded,
                        state,
                        Some(summary),
                        Vec::new(),
                        events,
                    );
                }
                Decision::NeedsHuman { state, reason } => {
                    return result(
                        task_id,
                        platform_id,
                        TaskStatus::NeedsHuman,
                        state,
                        Some(reason),
                        Vec::new(),
                        events,
                    );
                }
                Decision::Failed { state, error } => {
                    return result(
                        task_id,
                        platform_id,
                        TaskStatus::Failed,
                        state,
                        Some(error),
                        Vec::new(),
                        events,
                    );
                }
                Decision::Act { next_state, action } => {
                    if steps >= self.limits.max_steps {
                        return operational_result(
                            task_id,
                            platform_id,
                            state,
                            commit_attempted,
                            events,
                            format!("Step limit ({}) exceeded", self.limits.max_steps),
                        );
                    }
                    steps += 1;

                    events.push(event(
                        events.len() as u64,
                        AuditEventKind::ActionStarted,
                        &action,
                    ));

                    commit_attempted |= action.committing;
                    let timeout = action
                        .timeout_ms
                        .map(Duration::from_millis)
                        .unwrap_or(self.limits.default_action_timeout);

                    let mut execution = executor.execute(&action, &observation);
                    let executed = tokio::select! {
                        _ = cancellation.cancelled() => {
                            events.push(event(
                                events.len() as u64,
                                AuditEventKind::Cancelled,
                                json!({"committing": action.committing}),
                            ));
                            drop(execution);
                            let _ = executor.after_action().await;
                            return interrupted_result(
                                task_id,
                                platform_id,
                                next_state,
                                commit_attempted,
                                events,
                                "Task was cancelled during an action",
                            );
                        }
                        executed = tokio::time::timeout(
                            timeout,
                            &mut execution,
                        ) => executed,
                    };

                    match executed {
                        Ok(Ok(())) => {
                            if let Err(error) = executor.after_action().await {
                                return executor_result(
                                    task_id,
                                    platform_id,
                                    next_state,
                                    commit_attempted,
                                    events,
                                    &error,
                                    "Post-action cleanup failed",
                                );
                            }
                            events.push(event(
                                events.len() as u64,
                                AuditEventKind::ActionSucceeded,
                                &action,
                            ));
                            state = next_state;
                        }
                        Ok(Err(error)) => {
                            events.push(event(
                                events.len() as u64,
                                AuditEventKind::ActionFailed,
                                json!({
                                    "action": action,
                                    "message": error.to_string(),
                                }),
                            ));
                            let _ = executor.after_action().await;
                            return executor_result(
                                task_id,
                                platform_id,
                                next_state,
                                commit_attempted,
                                events,
                                &error,
                                "Action failed",
                            );
                        }
                        Err(_) => {
                            events.push(event(
                                events.len() as u64,
                                AuditEventKind::ActionFailed,
                                json!({
                                    "action": action,
                                    "message": "Action timed out",
                                }),
                            ));
                            drop(execution);
                            let _ = executor.after_action().await;
                            return operational_result(
                                task_id,
                                platform_id,
                                next_state,
                                commit_attempted,
                                events,
                                "Action timed out",
                            );
                        }
                    }
                }
            }
        }
    }
}

impl Default for SerialRunner {
    fn default() -> Self {
        Self::new(RunLimits::default())
    }
}

fn event(sequence: u64, kind: AuditEventKind, detail: impl Serialize) -> AuditEvent {
    AuditEvent {
        sequence,
        timestamp: Utc::now(),
        kind,
        detail: serde_json::to_value(detail)
            .unwrap_or_else(|error| json!({"serialization_error": error.to_string()})),
    }
}

fn interrupted_result(
    task_id: TaskId,
    platform_id: PlatformId,
    state: AdapterState,
    commit_attempted: bool,
    events: Vec<AuditEvent>,
    message: &str,
) -> TaskResult {
    let (status, message) = if commit_attempted {
        (
            TaskStatus::NeedsHuman,
            format!("{message}; a commit may already have occurred and requires review"),
        )
    } else {
        (TaskStatus::Cancelled, message.to_owned())
    };
    result(
        task_id,
        platform_id,
        status,
        state,
        Some(message),
        Vec::new(),
        events,
    )
}

fn operational_result(
    task_id: TaskId,
    platform_id: PlatformId,
    state: AdapterState,
    commit_attempted: bool,
    events: Vec<AuditEvent>,
    message: impl Into<String>,
) -> TaskResult {
    operational_result_with_human(
        task_id,
        platform_id,
        state,
        commit_attempted,
        false,
        events,
        message,
    )
}

fn executor_result(
    task_id: TaskId,
    platform_id: PlatformId,
    state: AdapterState,
    commit_attempted: bool,
    events: Vec<AuditEvent>,
    error: &ExecutorError,
    prefix: &str,
) -> TaskResult {
    operational_result_with_human(
        task_id,
        platform_id,
        state,
        commit_attempted,
        error.requires_human(),
        events,
        format!("{prefix}: {error}"),
    )
}

#[allow(clippy::too_many_arguments)]
fn operational_result_with_human(
    task_id: TaskId,
    platform_id: PlatformId,
    state: AdapterState,
    commit_attempted: bool,
    requires_human: bool,
    events: Vec<AuditEvent>,
    message: impl Into<String>,
) -> TaskResult {
    let message = message.into();
    let (status, message) = if commit_attempted {
        (
            TaskStatus::NeedsHuman,
            format!("{message}; a commit may already have occurred and requires review"),
        )
    } else if requires_human {
        (TaskStatus::NeedsHuman, message)
    } else {
        (TaskStatus::Failed, message)
    };
    result(
        task_id,
        platform_id,
        status,
        state,
        Some(message),
        Vec::new(),
        events,
    )
}

#[allow(clippy::too_many_arguments)]
fn result(
    task_id: TaskId,
    platform_id: PlatformId,
    status: TaskStatus,
    state: AdapterState,
    message: Option<String>,
    validation_issues: Vec<ValidationIssue>,
    events: Vec<AuditEvent>,
) -> TaskResult {
    TaskResult {
        task_id,
        platform_id,
        status,
        state,
        message,
        validation_issues,
        events,
    }
}
