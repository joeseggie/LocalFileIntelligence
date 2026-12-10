ALTER TABLE index_roots ADD COLUMN cache_state TEXT NOT NULL DEFAULT 'current'
    CHECK (cache_state IN ('current', 'pending', 'invalidated'));
ALTER TABLE index_roots ADD COLUMN cache_fence_generation INTEGER
    CHECK ((cache_state = 'current' AND cache_fence_generation IS NULL)
        OR (cache_state <> 'current' AND cache_fence_generation IS NOT NULL
            AND cache_fence_generation BETWEEN 0 AND scan_generation));
ALTER TABLE index_roots ADD COLUMN visible_generation_floor INTEGER NOT NULL DEFAULT 0
    CHECK (visible_generation_floor BETWEEN 0 AND scan_generation);

CREATE INDEX entries_with_cached_data ON file_entries(root_id, id)
WHERE sha256 IS NOT NULL OR last_indexed_at IS NOT NULL
    OR (indexing_status = 'indexed' AND extraction_status = 'extracted');

DROP TRIGGER content_requires_current_file;
DROP TRIGGER content_update_requires_current_file;

CREATE TRIGGER content_requires_current_file
BEFORE INSERT ON file_contents
WHEN NOT EXISTS (
    SELECT 1 FROM file_entries f JOIN index_roots r ON r.id = f.root_id
    WHERE f.id = NEW.file_id AND f.revision = NEW.file_revision
      AND f.entry_type = 'file' AND f.is_deleted = 0
      AND f.indexing_status = 'indexed' AND f.extraction_status = 'extracted'
      AND r.enabled = 1 AND r.status NOT IN ('offline', 'access_denied')
      AND r.cache_state = 'current' AND f.last_seen_generation >= r.visible_generation_floor
)
BEGIN
    SELECT RAISE(ABORT, 'content requires a current authorized file revision');
END;

CREATE TRIGGER content_update_requires_current_file
BEFORE UPDATE ON file_contents
WHEN NOT EXISTS (
    SELECT 1 FROM file_entries f JOIN index_roots r ON r.id = f.root_id
    WHERE f.id = NEW.file_id AND f.revision = NEW.file_revision
      AND f.entry_type = 'file' AND f.is_deleted = 0
      AND f.indexing_status = 'indexed' AND f.extraction_status = 'extracted'
      AND r.enabled = 1 AND r.status NOT IN ('offline', 'access_denied')
      AND r.cache_state = 'current' AND f.last_seen_generation >= r.visible_generation_floor
)
BEGIN
    SELECT RAISE(ABORT, 'content requires a current authorized file revision');
END;
