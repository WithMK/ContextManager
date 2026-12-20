-- Candidate storage contract for Phase 2-2. Never executed by the API.
-- Open each connection with foreign keys enabled. Store UTC epochs in seconds.
PRAGMA foreign_keys = ON;

CREATE TABLE sessions (
    scope_id TEXT PRIMARY KEY NOT NULL,
    caller_id TEXT NOT NULL, principal_id TEXT NOT NULL, workspace_id TEXT NOT NULL,
    project_id TEXT NOT NULL, domain_id TEXT NOT NULL, subject_id TEXT NOT NULL,
    build_id TEXT NOT NULL, agent_id TEXT NOT NULL, permission_revision TEXT NOT NULL,
    session_id TEXT NOT NULL, expires_at INTEGER NOT NULL,
    UNIQUE (caller_id, principal_id, workspace_id, project_id, domain_id, subject_id,
            build_id, agent_id, permission_revision, session_id),
    CHECK (min(length(scope_id), length(caller_id), length(principal_id), length(workspace_id),
        length(project_id), length(domain_id), length(subject_id), length(build_id),
        length(agent_id), length(permission_revision), length(session_id)) > 0)
) STRICT;

CREATE TRIGGER immutable_scope BEFORE UPDATE ON sessions
BEGIN SELECT RAISE(ABORT, 'scope is immutable'); END;

-- Only completed pairs. A corrected history creates a new scope/version.
CREATE TABLE turns (
    scope_id TEXT NOT NULL REFERENCES sessions ON DELETE CASCADE,
    seq INTEGER NOT NULL CHECK (seq > 0), turn_id TEXT NOT NULL,
    question TEXT NOT NULL CHECK (length(trim(question)) > 0),
    answer TEXT NOT NULL CHECK (length(trim(answer)) > 0),
    can_summarize INTEGER NOT NULL DEFAULT 0 CHECK (can_summarize IN (0,1)),
    PRIMARY KEY (scope_id, seq), UNIQUE (scope_id, turn_id)
) STRICT;
CREATE TRIGGER ordered_turns BEFORE INSERT ON turns
WHEN NEW.seq <> (SELECT coalesce(max(seq),0)+1 FROM turns WHERE scope_id=NEW.scope_id)
BEGIN SELECT RAISE(ABORT, 'turn sequence conflict'); END;
CREATE TRIGGER immutable_turn BEFORE UPDATE ON turns
BEGIN SELECT RAISE(ABORT, 'turns are immutable'); END;

-- Only cumulative, validated summaries are committed. Read the highest version.
CREATE TABLE summaries (
    scope_id TEXT NOT NULL, version INTEGER NOT NULL CHECK (version > 0),
    through_seq INTEGER NOT NULL, source_revision TEXT NOT NULL, policy_version TEXT NOT NULL,
    model_profile TEXT NOT NULL, summary TEXT NOT NULL CHECK (length(trim(summary)) > 0),
    finish_reason TEXT NOT NULL CHECK (finish_reason='stop'),
    validated INTEGER NOT NULL CHECK (validated=1),
    PRIMARY KEY (scope_id, version),
    FOREIGN KEY (scope_id, through_seq) REFERENCES turns ON DELETE CASCADE
) STRICT;
CREATE TRIGGER summary_guard BEFORE INSERT ON summaries
WHEN NEW.version <> (SELECT coalesce(max(version),0)+1 FROM summaries WHERE scope_id=NEW.scope_id)
  OR NEW.through_seq <= (SELECT coalesce(max(through_seq),0) FROM summaries WHERE scope_id=NEW.scope_id)
  OR NEW.through_seq <> (SELECT count(*) FROM turns WHERE scope_id=NEW.scope_id
                          AND seq<=NEW.through_seq AND can_summarize=1)
BEGIN SELECT RAISE(ABORT, 'invalid summary coverage or stale writer'); END;
CREATE TRIGGER immutable_summary BEFORE UPDATE ON summaries
BEGIN SELECT RAISE(ABORT, 'summaries are immutable'); END;

-- A job is one explicit request. Replaying the same key never starts another copy.
CREATE TABLE jobs (
    scope_id TEXT NOT NULL REFERENCES sessions ON DELETE CASCADE,
    request_id TEXT NOT NULL, input_revision TEXT NOT NULL,
    policy_version TEXT NOT NULL, model_profile TEXT NOT NULL,
    unit_count INTEGER NOT NULL CHECK (unit_count > 0),
    state TEXT NOT NULL DEFAULT 'planned' CHECK (state IN
        ('planned','running','paused','cancelled','failed','completed')),
    final_answer TEXT,
    PRIMARY KEY (scope_id, request_id),
    CHECK ((state='completed' AND final_answer IS NOT NULL AND length(trim(final_answer))>0)
        OR (state<>'completed' AND final_answer IS NULL))
) STRICT;
CREATE TRIGGER new_job BEFORE INSERT ON jobs WHEN NEW.state<>'planned'
BEGIN SELECT RAISE(ABORT, 'initial state must be planned'); END;
CREATE TRIGGER job_transition BEFORE UPDATE ON jobs
WHEN NEW.scope_id<>OLD.scope_id OR NEW.request_id<>OLD.request_id
  OR NEW.input_revision<>OLD.input_revision OR NEW.policy_version<>OLD.policy_version
  OR NEW.model_profile<>OLD.model_profile OR NEW.unit_count<>OLD.unit_count
  OR NOT ((OLD.state='planned' AND NEW.state IN ('running','cancelled','failed'))
       OR (OLD.state='running' AND NEW.state IN ('paused','cancelled','failed','completed'))
       OR (OLD.state='paused' AND NEW.state IN ('running','cancelled','failed')))
BEGIN SELECT RAISE(ABORT, 'invalid state transition'); END;

CREATE TABLE units (
    scope_id TEXT NOT NULL, request_id TEXT NOT NULL, ordinal INTEGER NOT NULL CHECK (ordinal>0),
    item_id TEXT NOT NULL, input_revision TEXT NOT NULL,
    PRIMARY KEY (scope_id, request_id, ordinal), UNIQUE (scope_id, request_id, item_id),
    FOREIGN KEY (scope_id, request_id) REFERENCES jobs ON DELETE CASCADE
) STRICT;
CREATE TABLE evidence (
    scope_id TEXT NOT NULL, request_id TEXT NOT NULL, source_id TEXT NOT NULL,
    source_revision TEXT NOT NULL,
    PRIMARY KEY (scope_id, request_id, source_id),
    FOREIGN KEY (scope_id, request_id) REFERENCES jobs ON DELETE CASCADE
) STRICT;
CREATE TABLE checkpoints (
    scope_id TEXT NOT NULL, request_id TEXT NOT NULL, ordinal INTEGER NOT NULL,
    output TEXT NOT NULL CHECK (length(trim(output))>0),
    finish_reason TEXT NOT NULL CHECK (finish_reason='stop'),
    validated INTEGER NOT NULL CHECK (validated=1),
    PRIMARY KEY (scope_id, request_id, ordinal),
    FOREIGN KEY (scope_id, request_id, ordinal) REFERENCES units ON DELETE CASCADE
) STRICT;
CREATE TABLE citations (
    scope_id TEXT NOT NULL, request_id TEXT NOT NULL,
    ordinal INTEGER NOT NULL, source_id TEXT NOT NULL,
    PRIMARY KEY (scope_id, request_id, ordinal, source_id),
    FOREIGN KEY (scope_id, request_id, ordinal) REFERENCES checkpoints ON DELETE CASCADE,
    FOREIGN KEY (scope_id, request_id, source_id) REFERENCES evidence ON DELETE CASCADE
) STRICT;

CREATE TRIGGER unit_guard BEFORE INSERT ON units
WHEN NOT EXISTS (SELECT 1 FROM jobs WHERE scope_id=NEW.scope_id AND request_id=NEW.request_id
                 AND state='planned' AND NEW.ordinal<=unit_count)
BEGIN SELECT RAISE(ABORT, 'invalid unit'); END;
CREATE TRIGGER evidence_guard BEFORE INSERT ON evidence
WHEN NOT EXISTS (SELECT 1 FROM jobs WHERE scope_id=NEW.scope_id AND request_id=NEW.request_id AND state='planned')
BEGIN SELECT RAISE(ABORT, 'evidence snapshot is closed'); END;
CREATE TRIGGER start_guard BEFORE UPDATE OF state ON jobs
WHEN NEW.state='running' AND NEW.unit_count<>(SELECT count(*) FROM units
    WHERE scope_id=NEW.scope_id AND request_id=NEW.request_id)
BEGIN SELECT RAISE(ABORT, 'incomplete work list'); END;
CREATE TRIGGER step_guard BEFORE INSERT ON checkpoints
WHEN NOT EXISTS (SELECT 1 FROM jobs WHERE scope_id=NEW.scope_id AND request_id=NEW.request_id AND state='running')
  OR NEW.ordinal<>(SELECT count(*)+1 FROM checkpoints WHERE scope_id=NEW.scope_id AND request_id=NEW.request_id)
BEGIN SELECT RAISE(ABORT, 'out of order or inactive'); END;
CREATE TRIGGER finish_guard BEFORE UPDATE OF state ON jobs
WHEN NEW.state='completed' AND NEW.unit_count<>(SELECT count(*) FROM checkpoints
    WHERE scope_id=NEW.scope_id AND request_id=NEW.request_id)
BEGIN SELECT RAISE(ABORT, 'incomplete work'); END;
CREATE TRIGGER immutable_unit BEFORE UPDATE ON units
BEGIN SELECT RAISE(ABORT, 'units are immutable'); END;
CREATE TRIGGER immutable_evidence BEFORE UPDATE ON evidence
BEGIN SELECT RAISE(ABORT, 'evidence is immutable'); END;
CREATE TRIGGER immutable_checkpoint BEFORE UPDATE ON checkpoints
BEGIN SELECT RAISE(ABORT, 'checkpoints are immutable'); END;
CREATE TRIGGER immutable_citation BEFORE UPDATE ON citations
BEGIN SELECT RAISE(ABORT, 'citations are immutable'); END;
CREATE TRIGGER citation_guard BEFORE INSERT ON citations
WHEN NOT EXISTS (SELECT 1 FROM jobs WHERE scope_id=NEW.scope_id AND request_id=NEW.request_id AND state='running')
BEGIN SELECT RAISE(ABORT, 'citation snapshot is closed'); END;
