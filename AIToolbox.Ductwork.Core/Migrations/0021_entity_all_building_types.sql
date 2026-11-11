-- An item can apply to every building type of the job, for example a dryer vent riser drawn once on a sheet that serves all three buildings.
-- Additive only: one new column with a default, so existing rows and the previous release keep working. An item either has one building type or applies to all of them, never both.
ALTER TABLE ductwork.Entity ADD AppliesToAllBuildingTypes BIT NOT NULL CONSTRAINT DF_Entity_AppliesToAllBuildingTypes DEFAULT (0);
GO

ALTER TABLE ductwork.Entity ADD CONSTRAINT CK_Entity_AllBuildingTypes_NoType CHECK (AppliesToAllBuildingTypes = 0 OR BuildingTypeId IS NULL);
GO
