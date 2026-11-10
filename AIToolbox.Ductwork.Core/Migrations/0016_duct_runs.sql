-- Duct runs: an item can now be a traced line, not only a box. Additive only: three nullable columns, nothing existing changes.
--
--   PathJson     the traced points as a JSON array of [x, y] pairs in the same page space as boxes (points, after rotation, origin top-left).
--                The item's Quantity (in LF) is computed from it and the view's scale when it is saved; the box is its bounding box.
--   PacksOverride  how many packs a person chose for this run when they overrode the rounded-up default (used by the totals page).
--   PackFlagAck    the signature of a rounding flag a person has seen and accepted, so the flag stays quiet until something it depends on changes.

ALTER TABLE ductwork.Entity ADD PathJson NVARCHAR(MAX) NULL;
ALTER TABLE ductwork.Entity ADD PacksOverride INT NULL;
ALTER TABLE ductwork.Entity ADD PackFlagAck NVARCHAR(100) NULL;
GO

ALTER TABLE ductwork.Entity ADD CONSTRAINT CK_Entity_PathJson CHECK (PathJson IS NULL OR ISJSON(PathJson) = 1);
ALTER TABLE ductwork.Entity ADD CONSTRAINT CK_Entity_PacksOverride CHECK (PacksOverride IS NULL OR PacksOverride >= 0);
GO

-- A run whose view's scale changed is measured again, which is its own kind of revision. This only widens the allowed set, so every existing row stays valid.
ALTER TABLE ductwork.EntityRevision DROP CONSTRAINT CK_EntityRevision_Action;
ALTER TABLE ductwork.EntityRevision ADD CONSTRAINT CK_EntityRevision_Action CHECK (Action IN ('Added', 'Reviewed', 'Disposition', 'Edited', 'Rule', 'Undone', 'Rescaled'));
GO
