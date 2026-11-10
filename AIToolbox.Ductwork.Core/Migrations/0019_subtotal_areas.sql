-- Subtotal areas: a marked area on a sheet can now be a named subtotal ("Kitchen") as well as a left-out or count-only area.
-- Additive in effect: one new nullable column, and the allowed kinds are widened, so every existing row stays valid.
--
--   Kind   gains 'Subtotal' (the column is widened from 7 to 10 characters to hold it).
--   Label  the area's name, required for a subtotal area ("Kitchen", "Level 2 east").

ALTER TABLE ductwork.SheetRegion DROP CONSTRAINT CK_SheetRegion_Kind;
ALTER TABLE ductwork.SheetRegion DROP CONSTRAINT CK_SheetRegion_ExcludeReason;
GO

ALTER TABLE ductwork.SheetRegion ALTER COLUMN Kind VARCHAR(10) NOT NULL;
ALTER TABLE ductwork.SheetRegion ADD Label NVARCHAR(100) NULL;
GO

ALTER TABLE ductwork.SheetRegion ADD CONSTRAINT CK_SheetRegion_Kind CHECK (Kind IN ('Include', 'Exclude', 'Subtotal'));
-- Leaving something out of the count is a decision that needs its reason on record.
ALTER TABLE ductwork.SheetRegion ADD CONSTRAINT CK_SheetRegion_ExcludeReason CHECK (Kind <> 'Exclude' OR LEN(LTRIM(RTRIM(ISNULL(Reason, '')))) > 0);
-- A subtotal that has no name could not be told apart on the count sheet.
ALTER TABLE ductwork.SheetRegion ADD CONSTRAINT CK_SheetRegion_SubtotalLabel CHECK (Kind <> 'Subtotal' OR LEN(LTRIM(RTRIM(ISNULL(Label, '')))) > 0);
GO
