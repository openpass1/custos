-- NULL for older agents. The Linux package channel still comes from edition.
ALTER TABLE agents ADD COLUMN linux_client VARCHAR(16) CHARACTER SET ascii NULL;
