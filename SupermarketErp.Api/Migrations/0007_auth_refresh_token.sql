-- Refresh tokens let a client renew its short-lived access token without asking for the password again.
-- Only a SHA-256 hash of each token is stored. Tokens rotate on every use: the used token is revoked and
-- points at its replacement. Presenting an already-rotated token revokes the whole family (same login),
-- because it means the token was copied.
CREATE TABLE [dbo].[auth_refresh_token] (
    id UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    user_id UNIQUEIDENTIFIER NOT NULL REFERENCES [dbo].[app_user](id) ON DELETE CASCADE,
    family_id UNIQUEIDENTIFIER NOT NULL,
    token_hash CHAR(64) NOT NULL,
    created_at DATETIMEOFFSET NOT NULL,
    expires_at DATETIMEOFFSET NOT NULL,
    revoked_at DATETIMEOFFSET NULL,
    replaced_by_id UNIQUEIDENTIFIER NULL,
    CONSTRAINT ux_auth_refresh_token_hash UNIQUE (token_hash)
);

CREATE INDEX ix_auth_refresh_token_user ON [dbo].[auth_refresh_token](user_id);
CREATE INDEX ix_auth_refresh_token_family ON [dbo].[auth_refresh_token](family_id);
