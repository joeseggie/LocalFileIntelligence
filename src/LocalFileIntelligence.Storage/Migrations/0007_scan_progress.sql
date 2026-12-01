ALTER TABLE scan_runs ADD COLUMN expected_policy_revision INTEGER
    CHECK (expected_policy_revision IS NULL OR expected_policy_revision > 0);
ALTER TABLE scan_runs ADD COLUMN correlation_id TEXT
    CHECK (correlation_id IS NULL OR length(correlation_id) = 36);
ALTER TABLE scan_runs ADD COLUMN verified_end INTEGER NOT NULL DEFAULT 0
    CHECK (verified_end IN (0, 1) AND (verified_end = 0 OR
        (status = 'completed' AND expected_policy_revision IS NOT NULL AND correlation_id IS NOT NULL)));
ALTER TABLE scan_runs ADD COLUMN reason_code TEXT
    CHECK (reason_code IS NULL OR (status IN ('incomplete', 'cancelled', 'failed') AND reason_code IN (
        'root_ineligible', 'root_not_found', 'root_missing', 'root_access_denied', 'root_replaced',
        'root_unsafe', 'volume_unavailable', 'unsupported_file_system', 'policy_changed', 'policy_read_failed',
        'deadline', 'cancelled', 'consumer_failed', 'native_protocol_error', 'native_io_failed',
        'scan_context_stale', 'scan_context_read_failed', 'exclusion_policy_mismatch',
        'coverage_gaps', 'write_failed', 'progress_mismatch', 'interrupted')));

CREATE TABLE scan_run_gaps (
    scan_run_id INTEGER NOT NULL REFERENCES scan_runs(id) ON DELETE CASCADE,
    reason_code TEXT NOT NULL CHECK (reason_code IN (
        'depth_limit', 'unsupported_name', 'unsupported_case_sensitivity', 'unsupported_entry_type',
        'reparse_not_followed', 'placeholder_skipped', 'child_denied', 'child_busy', 'child_replaced',
        'directory_vanished', 'file_vanished', 'invalid_metadata', 'normalized_path_conflict')),
    gap_count INTEGER NOT NULL CHECK (gap_count > 0),
    PRIMARY KEY (scan_run_id, reason_code)
) STRICT;
