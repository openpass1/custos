-- A destination ID can be reused after a change of folder or storage. Existing inventories have no key.
ALTER TABLE storage_space ADD COLUMN location_key CHAR(64) CHARACTER SET ascii NULL;
ALTER TABLE storage_sets ADD COLUMN location_key CHAR(64) CHARACTER SET ascii NULL;
ALTER TABLE storage_forecasts ADD COLUMN location_key CHAR(64) CHARACTER SET ascii NULL;
