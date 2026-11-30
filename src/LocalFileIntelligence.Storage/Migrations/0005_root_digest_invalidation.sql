DROP TRIGGER root_content_disabled;

CREATE TRIGGER root_content_disabled
AFTER UPDATE OF enabled, status ON index_roots
WHEN NEW.enabled = 0 OR NEW.status IN ('offline', 'access_denied')
BEGIN
    DELETE FROM file_contents WHERE file_id IN (SELECT id FROM file_entries WHERE root_id = NEW.id);
    UPDATE file_entries SET extraction_status = 'pending'
    WHERE root_id = NEW.id AND extraction_status = 'extracted';
    UPDATE file_entries SET sha256 = NULL WHERE root_id = NEW.id AND sha256 IS NOT NULL;
    UPDATE index_jobs SET status = 'cancelled', completed_at = NEW.updated_at, lease_owner = NULL, lease_until = NULL
    WHERE root_id = NEW.id AND status IN ('queued', 'running');
END;

UPDATE index_roots SET index_revision = index_revision + 1
WHERE (enabled = 0 OR status IN ('offline', 'access_denied'))
  AND EXISTS (SELECT 1 FROM file_entries WHERE root_id = index_roots.id AND sha256 IS NOT NULL);

UPDATE file_entries SET sha256 = NULL
WHERE sha256 IS NOT NULL AND root_id IN (
    SELECT id FROM index_roots WHERE enabled = 0 OR status IN ('offline', 'access_denied')
);
