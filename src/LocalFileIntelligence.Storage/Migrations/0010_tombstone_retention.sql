CREATE INDEX entries_by_tombstone_age ON file_entries(deleted_at, id) WHERE is_deleted = 1;
CREATE INDEX jobs_by_file ON index_jobs(root_id, file_id) WHERE file_id IS NOT NULL;
