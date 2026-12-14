ALTER TABLE mcp_clients ADD COLUMN ipc_endpoint TEXT NOT NULL DEFAULT 'query'
    CHECK (ipc_endpoint IN ('query', 'control') AND (ipc_endpoint = 'query' OR locality = 'unknown'));
ALTER TABLE mcp_clients ADD COLUMN credential_generation INTEGER NOT NULL DEFAULT 1
    CHECK (credential_generation > 0);

CREATE TRIGGER ipc_endpoint_immutable
BEFORE UPDATE OF ipc_endpoint ON mcp_clients
WHEN NEW.ipc_endpoint IS NOT OLD.ipc_endpoint
BEGIN
    SELECT RAISE(ABORT, 'IPC credential endpoint is immutable');
END;

CREATE TRIGGER ipc_credential_generation_increases
BEFORE UPDATE OF credential_generation ON mcp_clients
WHEN NEW.credential_generation <= OLD.credential_generation
BEGIN
    SELECT RAISE(ABORT, 'IPC credential generation must increase');
END;

CREATE TRIGGER ipc_credential_changed
AFTER UPDATE OF capability_sha256, enabled ON mcp_clients
WHEN NEW.capability_sha256 IS NOT OLD.capability_sha256 OR NEW.enabled IS NOT OLD.enabled
BEGIN
    UPDATE mcp_clients SET credential_generation = credential_generation + 1 WHERE id = NEW.id;
END;

CREATE TRIGGER ipc_query_grants_insert
BEFORE INSERT ON client_root_grants
WHEN (SELECT ipc_endpoint FROM mcp_clients WHERE id = NEW.client_id) = 'control'
BEGIN
    SELECT RAISE(ABORT, 'Control credentials do not have query grants');
END;

CREATE TRIGGER ipc_query_grants_update
BEFORE UPDATE OF client_id ON client_root_grants
WHEN (SELECT ipc_endpoint FROM mcp_clients WHERE id = NEW.client_id) = 'control'
BEGIN
    SELECT RAISE(ABORT, 'Control credentials do not have query grants');
END;
