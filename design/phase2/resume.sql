-- Run only after renewed authorization and explicit resume. Within a transaction
-- require one row, then change paused -> running with a conditional UPDATE.
SELECT j.scope_id, j.request_id, coalesce(
    (SELECT min(u.ordinal) FROM units u
     WHERE u.scope_id=j.scope_id AND u.request_id=j.request_id
     AND NOT EXISTS (SELECT 1 FROM checkpoints c WHERE c.scope_id=u.scope_id
         AND c.request_id=u.request_id AND c.ordinal=u.ordinal)),
    j.unit_count+1) AS next_ordinal
FROM sessions s JOIN jobs j ON s.scope_id=j.scope_id
WHERE s.caller_id=:caller AND s.principal_id=:principal AND s.workspace_id=:workspace
  AND s.project_id=:project AND s.domain_id=:domain AND s.subject_id=:subject
  AND s.build_id=:build AND s.agent_id=:agent AND s.permission_revision=:permissions
  AND s.session_id=:session AND s.expires_at>:now
  AND j.request_id=:request AND j.input_revision=:revision
  AND j.policy_version=:policy AND j.model_profile=:model AND j.state='paused';
