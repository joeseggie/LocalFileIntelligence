CREATE TRIGGER content_insert_requires_absent_row
BEFORE INSERT ON file_contents
WHEN EXISTS (SELECT 1 FROM file_contents WHERE file_id = NEW.file_id)
BEGIN
    SELECT RAISE(ABORT, 'content replacement must update the existing row');
END;

CREATE TRIGGER content_file_id_immutable
BEFORE UPDATE ON file_contents
WHEN NEW.file_id IS NOT OLD.file_id
BEGIN
    SELECT RAISE(ABORT, 'content cannot move to another file');
END;

CREATE TRIGGER entry_root_id_immutable
BEFORE UPDATE OF root_id ON file_entries
WHEN NEW.root_id IS NOT OLD.root_id
BEGIN
    SELECT RAISE(ABORT, 'file entries cannot move between roots');
END;
