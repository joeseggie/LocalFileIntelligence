ALTER TABLE file_entries ADD COLUMN ntfs_change_time_ticks INTEGER
    CHECK (ntfs_change_time_ticks IS NULL OR (entry_type = 'file' AND ntfs_change_time_ticks >= 0));

-- A digest produced before tracking the marker cannot be matched to the next NTFS observation.
UPDATE index_roots SET index_revision = index_revision + 1
WHERE EXISTS (SELECT 1 FROM file_entries WHERE root_id = index_roots.id AND sha256 IS NOT NULL);

UPDATE file_entries SET sha256 = NULL WHERE sha256 IS NOT NULL;
