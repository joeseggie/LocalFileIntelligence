CREATE INDEX jobs_root_pacing ON index_jobs(root_id, expected_policy_revision, next_attempt_at)
WHERE job_type = 'reconcile' AND dedupe_key = 'root-reconcile'
  AND file_id IS NULL AND expected_file_revision IS NULL
  AND (status = 'failed' AND error_message GLOB 'reconcile_failed:*'
       OR status = 'completed' AND error_message IN ('reconcile_completed', 'reconcile_coverage_only'));
